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

                RecordHandledRequest(telescope, e, opts, reqOpts, path);
            }
            finally
            {
                TelescopeBatchContext.CompleteCurrentBatch();
            }
        });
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
