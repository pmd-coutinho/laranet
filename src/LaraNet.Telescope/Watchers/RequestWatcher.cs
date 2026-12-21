using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using LaraNet.Telescope.Recording;

namespace LaraNet.Telescope.Watchers;

/// <summary>
/// Watches incoming HTTP requests via <see cref="RequestStarting"/> and <see cref="RequestHandled"/>.
/// Scrubs hidden parameters, hidden headers, cookies, session values, and truncates large responses before storage.
/// </summary>
public sealed class RequestWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Request.Enabled)
            return;

        events.Listen<RequestStarting>(e =>
        {
            if (!telescope.IsRecording)
                return;
            if (telescope.Buffer.IsFull && !telescope.HasSynchronousEntryCallbacks)
                return;
            if (e.Request.Raw is { ContentType: { } ct } raw &&
                ct.Contains("json", StringComparison.OrdinalIgnoreCase) &&
                raw.Body is { CanSeek: false } &&
                (raw.ContentLength is null || raw.ContentLength <= Math.Max(1, telescope.Options.Watchers.Request.SizeLimitKb) * 1024L))
            {
                try { Microsoft.AspNetCore.Http.HttpRequestRewindExtensions.EnableBuffering(raw); } catch { }
            }
            TelescopeBatchContext.StartBatch();
        });

        events.Listen<RequestHandled>(e =>
        {
            try
            {
                if (!telescope.IsRecording)
                    return;

                var opts = telescope.Options;
                var reqOpts = opts.Watchers.Request;
                var path = e.Request.Path ?? "/";
                var trimmedPath = path.TrimStart('/');

                // Always ignore Telescope's own dashboard/API routes.
                var telescopePrefix = opts.Path.Trim('/');
                if (!string.IsNullOrEmpty(telescopePrefix) &&
                    (trimmedPath.Equals(telescopePrefix, StringComparison.OrdinalIgnoreCase) ||
                     trimmedPath.StartsWith(telescopePrefix + "/", StringComparison.OrdinalIgnoreCase)))
                    return;

                if (opts.OnlyPaths.Count > 0 && !GlobMatcher.MatchesAny(opts.OnlyPaths, trimmedPath))
                    return;
                if (GlobMatcher.MatchesAny(opts.IgnorePaths, trimmedPath))
                    return;
                if (reqOpts.IgnoreHttpMethods.Contains(e.Request.Method))
                    return;
                if (reqOpts.IgnoreStatusCodes.Contains(e.Response.StatusCode))
                    return;

                // Check buffer capacity BEFORE reading headers/bodies or building JSON so dropped entries pay zero capture cost.
                if (telescope.Buffer.IsFull)
                {
                    telescope.Buffer.RecordDrop();
                    return;
                }

                if (!telescope.HasSynchronousEntryCallbacks)
                {
                    EnqueueRawRequestSnapshot(telescope, e, reqOpts, path);
                    return;
                }

                RecordHandledRequest(telescope, e, opts, reqOpts, path);
            }
            finally
            {
                TelescopeBatchContext.CompleteCurrentBatch();
            }
        });
    }

    private static void EnqueueRawRequestSnapshot(Telescope telescope, RequestHandled e, RequestWatcherOptions reqOpts, string path)
    {
        var maxBytes = Math.Max(1, reqOpts.SizeLimitKb) * 1024;
        var raw = e.Request.Raw;

        KeyValuePair<string, string>[] reqHeaders;
        if (raw is not null && raw.Headers.Count > 0)
        {
            reqHeaders = new KeyValuePair<string, string>[raw.Headers.Count];
            var idx = 0;
            foreach (var h in raw.Headers)
                reqHeaders[idx++] = new KeyValuePair<string, string>(h.Key, h.Value.ToString());
        }
        else
        {
            reqHeaders = [];
        }

        KeyValuePair<string, string>[]? queryParams = null;
        if (raw?.Query is { Count: > 0 } query)
        {
            queryParams = new KeyValuePair<string, string>[query.Count];
            var idx = 0;
            foreach (var kv in query)
                queryParams[idx++] = new KeyValuePair<string, string>(kv.Key, kv.Value.ToString());
        }

        KeyValuePair<string, string>[]? formParams = null;
        byte[]? reqJsonBytes = null;
        var reqBodyExceededLimit = false;
        if (raw is { HasFormContentType: true })
        {
            try
            {
                if (raw.Form is { Count: > 0 } form)
                {
                    formParams = new KeyValuePair<string, string>[form.Count];
                    var idx = 0;
                    foreach (var kv in form)
                        formParams[idx++] = new KeyValuePair<string, string>(kv.Key, kv.Value.ToString());
                }
            }
            catch
            {
                // Form body may not be readable after handler consumed it.
            }
        }
        else if (raw is { ContentType: { } ct } && ct.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            reqJsonBytes = TryReadSeekableBodyBytes(raw, maxBytes, out reqBodyExceededLimit);
        }

        string[]? sessionKeys = null;
        if (e.Request.IsWeb())
        {
            try
            {
                var all = e.Request.Session().All();
                if (all.Count > 0)
                {
                    sessionKeys = new string[all.Count];
                    var idx = 0;
                    foreach (var key in all.Keys)
                        sessionKeys[idx++] = key;
                }
            }
            catch
            {
                // Session may not be started.
            }
        }

        var respHeadersList = new List<KeyValuePair<string, string>>(4);
        foreach (var kv in e.Response.GetHeaders())
            respHeadersList.Add(kv);

        var userId = TryGetUserId(e.Request);
        var userAvatar = !string.IsNullOrEmpty(userId) ? telescope.ResolveAvatar(userId) : null;
        var batchId = TelescopeBatchContext.Active?.BatchId ?? TelescopeBatchContext.CurrentOrCreate();

        var snapshot = new RawRequestSnapshot
        {
            Uuid = Guid.NewGuid(),
            BatchId = batchId,
            CreatedAt = DateTimeOffset.UtcNow,
            Method = e.Request.Method,
            RawUri = raw?.QueryString.HasValue == true ? path + raw.QueryString.Value : path,
            IpAddress = raw?.HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
            ControllerAction = e.ControllerAction ?? e.RouteTemplate ?? "Closure",
            ResponseStatus = e.Response.StatusCode,
            DurationMs = Math.Round(e.Duration.TotalMilliseconds, 2),
            MemoryMb = Math.Round(e.MemoryBytes / (1024.0 * 1024.0), 2),
            MaxBytes = maxBytes,
            RequestHeaders = reqHeaders,
            QueryParams = queryParams,
            FormParams = formParams,
            RequestJsonBytes = reqJsonBytes,
            RequestBodyExceededLimit = reqBodyExceededLimit,
            SessionKeys = sessionKeys,
            ResponseHeaders = respHeadersList.Count == 0 ? [] : respHeadersList.ToArray(),
            ResponseContentType = e.Response.ContentType,
            ResponseBodyPreview = e.Response.TryGetBodyPreview(maxBytes),
            UserId = userId,
            UserAvatar = userAvatar,
        };

        telescope.TryEnqueueRawRequest(snapshot);
    }

    private static byte[]? TryReadSeekableBodyBytes(Microsoft.AspNetCore.Http.HttpRequest raw, int maxBytes, out bool exceededLimit)
    {
        exceededLimit = false;
        try
        {
            var body = raw.Body;
            if (body is null || !body.CanRead || !body.CanSeek)
                return null;
            var savedPos = body.Position;
            body.Position = 0;
            try
            {
                if (body.Length == 0)
                    return null;
                if (body.Length > maxBytes)
                {
                    exceededLimit = true;
                    return null;
                }
                var len = (int)body.Length;
                var buffer = new byte[len];
                var total = 0;
                while (total < len)
                {
                    var read = body.Read(buffer, total, len - total);
                    if (read == 0) break;
                    total += read;
                }
                return total == len ? buffer : buffer[..total];
            }
            finally
            {
                body.Position = savedPos;
            }
        }
        catch
        {
            return null;
        }
    }

    private static void RecordHandledRequest(Telescope telescope, RequestHandled e, TelescopeOptions opts, RequestWatcherOptions reqOpts, string path)
    {
            var scrubber = telescope.Scrubber;
            var maxBytes = Math.Max(1, reqOpts.SizeLimitKb) * 1024;

            // Request headers
            var reqHeaders = new List<KeyValuePair<string, string>>();
            if (e.Request.Raw is { } raw)
            {
                foreach (var h in raw.Headers)
                    reqHeaders.Add(new KeyValuePair<string, string>(h.Key, h.Value.ToString()));
            }
            var scrubbedReqHeaders = scrubber.ScrubHeaders(reqHeaders);

            // Request payload (query + form + JSON body if readable)
            JsonNode payloadNode = new JsonObject();
            var payloadObj = (JsonObject)payloadNode;
            if (e.Request.Raw?.Query is { Count: > 0 } query)
            {
                foreach (var kv in query)
                {
                    if (opts.HiddenRequestParameters.Contains(kv.Key))
                        payloadObj[kv.Key] = TelescopeScrubber.Mask;
                    else
                        payloadObj[kv.Key] = scrubber.ScrubString(kv.Value.ToString());
                }
            }
            if (e.Request.Raw is { HasFormContentType: true } rawForm)
            {
                try
                {
                    if (rawForm.Form is { Count: > 0 } form)
                    {
                        foreach (var kv in form)
                        {
                            if (opts.HiddenRequestParameters.Contains(kv.Key))
                                payloadObj[kv.Key] = TelescopeScrubber.Mask;
                            else
                                payloadObj[kv.Key] = scrubber.ScrubString(kv.Value.ToString());
                        }
                    }
                }
                catch
                {
                    // Form body may not be readable after handler consumed it.
                }
            }
            else if (e.Request.Raw is { ContentType: { } ct } rawJson &&
                     ct.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var rawBody = TryReadSeekableBody(rawJson, maxBytes);
                if (!string.IsNullOrEmpty(rawBody))
                {
                    var scrubbedJson = scrubber.ScrubJsonPayload(rawBody, maxBytes, isResponse: false);
                    if (scrubbedJson is JsonObject jsonObj && payloadObj.Count == 0)
                    {
                        payloadNode = jsonObj;
                    }
                    else if (scrubbedJson is JsonObject jsonObj2)
                    {
                        foreach (var kv in jsonObj2)
                            payloadObj[kv.Key] = kv.Value?.DeepClone();
                    }
                    else if (scrubbedJson is not null)
                    {
                        payloadNode = scrubbedJson;
                    }
                }
            }

            // Session keys only (values NEVER stored in clear).
            var sessionObj = new JsonObject();
            if (e.Request.IsWeb())
            {
                try
                {
                    var session = e.Request.Session();
                    sessionObj = scrubber.ScrubSession(session.All().Keys);
                }
                catch
                {
                    // Session may not be started.
                }
            }

            // Response headers & bounded body preview.
            var scrubbedRespHeaders = scrubber.ScrubHeaders(e.Response.GetHeaders());
            var bodyPreview = e.Response.TryGetBodyPreview(maxBytes);
            JsonNode? responseBodyNode;
            if (bodyPreview is not null && e.Response.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                responseBodyNode = scrubber.ScrubJsonPayload(bodyPreview, maxBytes, isResponse: true);
            else
                responseBodyNode = bodyPreview is null ? null : JsonValue.Create(TelescopeScrubber.TruncateString(scrubber.ScrubString(bodyPreview), maxBytes));

            var rawUri = path + (e.Request.Raw?.QueryString.Value ?? string.Empty);
            var uri = scrubber.ScrubUri(rawUri);
            var ip = e.Request.Raw?.HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;

            var content = new JsonObject
            {
                ["ip_address"] = ip,
                ["uri"] = uri,
                ["method"] = e.Request.Method,
                ["controller_action"] = e.ControllerAction ?? e.RouteTemplate ?? "Closure",
                ["headers"] = scrubbedReqHeaders,
                ["payload"] = payloadNode,
                ["session"] = sessionObj,
                ["response_headers"] = scrubbedRespHeaders,
                ["response_status"] = e.Response.StatusCode,
                ["response"] = responseBodyNode,
                ["duration"] = Math.Round(e.Duration.TotalMilliseconds, 2),
                ["memory"] = Math.Round(e.MemoryBytes / (1024.0 * 1024.0), 2),
                ["hostname"] = Environment.MachineName,
            };

            var entry = IncomingEntry.Make(EntryType.Request, content);
            var userId = TryGetUserId(e.Request);
            if (!string.IsNullOrEmpty(userId))
            {
                entry.WithTag($"Auth:{userId}");
                var userObj = new JsonObject { ["id"] = userId };
                var avatar = telescope.ResolveAvatar(userId);
                if (!string.IsNullOrEmpty(avatar))
                    userObj["avatar"] = avatar;
                content["user"] = userObj;
            }

            telescope.Record(entry);
    }

    private static string? TryReadSeekableBody(Microsoft.AspNetCore.Http.HttpRequest raw, int maxBytes)
    {
        try
        {
            var body = raw.Body;
            if (body is null || !body.CanRead || !body.CanSeek)
                return null;
            var savedPos = body.Position;
            body.Position = 0;
            try
            {
                if (body.Length == 0)
                    return null;
                if (body.Length > maxBytes)
                    return $"Payload exceeded size limit ({maxBytes / 1024} KB).";
                var len = (int)body.Length;
                var buffer = new byte[len];
                var total = 0;
                while (total < len)
                {
                    var read = body.Read(buffer, total, len - total);
                    if (read == 0) break;
                    total += read;
                }
                return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
            }
            finally
            {
                body.Position = savedPos;
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetUserId(Request request)
    {
        try
        {
            if (request.Services?.GetService(typeof(AuthManager)) is AuthManager auth)
            {
                var task = auth.UserAsync();
                var user = task.IsCompletedSuccessfully ? task.Result : null;
                if (user is IAuthenticatable authenticatable)
                    return authenticatable.GetAuthIdentifier();
            }
        }
        catch
        {
            // Auth may not be configured.
        }
        return null;
    }

    public void Dispose() { }
}
