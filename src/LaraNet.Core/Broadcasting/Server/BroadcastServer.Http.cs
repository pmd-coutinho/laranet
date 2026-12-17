// Follows Laravel Reverb (laravel/reverb), MIT License, Copyright (c) Taylor Otwell: the HTTP API controllers.
// See THIRD-PARTY-NOTICES.md.
using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Broadcasting.Server;

public sealed partial class BroadcastServer
{
    private const int SignatureTolerance = 600;

    /// <summary>
    /// Handles one HTTP request to the server's routes (the websocket path, the HTTP API, <c>/up</c>), as Reverb's
    /// router does. False when the path is not one of them (a standalone host answers 404 itself).
    /// </summary>
    /// <remarks>
    /// Not an async method itself: a websocket request goes straight to <see cref="HandleWebSocketRouteAsync"/>, so
    /// the open connection does not keep this method's state (the split path, the routing) alive for its lifetime.
    /// </remarks>
    public Task<bool> HandleHttpAsync(HttpContext context)
    {
        var path = RawPath(context);
        var prefix = Options.NormalizedPath;
        if (prefix.Length > 0)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                return Task.FromResult(false);
            path = path[prefix.Length..];
            if (path.Length == 0)
                path = "/";
        }
        // "/app/{key}": the websocket. Same match as the split below (three segments, the last not empty).
        if (path.StartsWith("/app/", StringComparison.Ordinal) && path.Length > 5 && path.IndexOf('/', 5) < 0)
            return HandleWebSocketRouteAsync(context, path[5..]);
        return HandleApiAsync(context, path);
    }

    private async Task<bool> HandleWebSocketRouteAsync(HttpContext context, string appKey)
    {
        try
        {
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                await WriteTextAsync(context, 405, "Method not allowed.", allow: "GET").ConfigureAwait(false);
                return true;
            }
            await HandleWebSocketAsync(context, Uri.UnescapeDataString(appKey)).ConfigureAwait(false);
            return true;
        }
        catch (HttpApiException error)
        {
            await WriteTextAsync(context, error.Status, error.Message).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidCastException)
        {
            await WriteTextAsync(context, 500, "Internal server error.").ConfigureAwait(false);
            return true;
        }
    }

    private async Task<bool> HandleApiAsync(HttpContext context, string path)
    {
        var segments = path.Split('/', StringSplitOptions.None);
        // segments[0] is empty (leading slash)
        try
        {
            switch (segments.Length)
            {
                case 2 when segments[1] == "up":
                    if (await MethodAllowedAsync(context, "GET").ConfigureAwait(false))
                        await WriteJsonAsync(context, 200, Obj(("health", "OK"))).ConfigureAwait(false);
                    return true;
                case 4 when segments[1] == "apps" && segments[3] == "events":
                    if (await MethodAllowedAsync(context, "POST").ConfigureAwait(false))
                        await EventsAsync(context, segments[2]).ConfigureAwait(false);
                    return true;
                case 4 when segments[1] == "apps" && segments[3] == "batch_events":
                    if (await MethodAllowedAsync(context, "POST").ConfigureAwait(false))
                        await BatchEventsAsync(context, segments[2]).ConfigureAwait(false);
                    return true;
                case 4 when segments[1] == "apps" && segments[3] == "connections":
                    if (await MethodAllowedAsync(context, "GET").ConfigureAwait(false))
                        await ConnectionsAsync(context, segments[2]).ConfigureAwait(false);
                    return true;
                case 4 when segments[1] == "apps" && segments[3] == "channels":
                    if (await MethodAllowedAsync(context, "GET").ConfigureAwait(false))
                        await ChannelsAsync(context, segments[2]).ConfigureAwait(false);
                    return true;
                case 5 when segments[1] == "apps" && segments[3] == "channels" && segments[4].Length > 0:
                    if (await MethodAllowedAsync(context, "GET").ConfigureAwait(false))
                        await ChannelAsync(context, segments[2], Uri.UnescapeDataString(segments[4])).ConfigureAwait(false);
                    return true;
                case 6 when segments[1] == "apps" && segments[3] == "channels" && segments[5] == "users" && segments[4].Length > 0:
                    if (await MethodAllowedAsync(context, "GET").ConfigureAwait(false))
                        await ChannelUsersAsync(context, segments[2], Uri.UnescapeDataString(segments[4])).ConfigureAwait(false);
                    return true;
                case 6 when segments[1] == "apps" && segments[3] == "users" && segments[5] == "terminate_connections" && segments[4].Length > 0:
                    if (await MethodAllowedAsync(context, "POST").ConfigureAwait(false))
                        await TerminateAsync(context, segments[2], Uri.UnescapeDataString(segments[4])).ConfigureAwait(false);
                    return true;
                default:
                    return false;
            }
        }
        catch (HttpApiException error)
        {
            await WriteTextAsync(context, error.Status, error.Message).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidCastException)
        {
            await WriteTextAsync(context, 500, "Internal server error.").ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>True when the request uses <paramref name="method"/>; otherwise answers 405 and returns false.</summary>
    private static async ValueTask<bool> MethodAllowedAsync(HttpContext context, string method)
    {
        if (string.Equals(context.Request.Method, method, StringComparison.OrdinalIgnoreCase))
            return true;
        await WriteTextAsync(context, 405, "Method not allowed.", allow: method).ConfigureAwait(false);
        return false;
    }

    private static string RawPath(HttpContext context)
    {
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (target is { Length: > 0 } && target[0] == '/')
        {
            var q = target.IndexOf('?');
            return q >= 0 ? target[..q] : target;
        }
        return context.Request.PathBase.Value + context.Request.Path.Value;
    }

    // ---------------------------------------------------------------- websocket

    /// <summary>Upgrades the request and runs the connection until it closes (Reverb's <c>PusherController</c>).</summary>
    public async Task HandleWebSocketAsync(HttpContext context, string appKey)
    {
        var upgrade = context.Features.Get<IHttpUpgradeFeature>();
        var status = WebSocketProtocol.CheckHandshake(context.Request, out var key);
        if (upgrade is not { IsUpgradableRequest: true } || status is not null || key is null)
        {
            // Reverb hands a plain HTTP request on this route to the websocket controller, which fails.
            if (status is null or 400 && !context.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase))
                await WriteTextAsync(context, 500, "Internal server error.").ConfigureAwait(false);
            else if (status == 426)
            {
                context.Response.Headers["Sec-WebSocket-Version"] = "13";
                await WriteTextAsync(context, 426, string.Empty).ConfigureAwait(false);
            }
            else
                await WriteTextAsync(context, status ?? 400, string.Empty).ConfigureAwait(false);
            return;
        }

        context.Response.Headers["Upgrade"] = "websocket";
        context.Response.Headers["Connection"] = "Upgrade";
        context.Response.Headers["Sec-WebSocket-Accept"] = WebSocketProtocol.ComputeAccept(key);
        context.Response.Headers["X-Powered-By"] = "LaraNet";
        var stream = await upgrade.UpgradeAsync().ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var app = FindAppByKey(appKey);
            if (app is null)
            {
                // Reverb: send the error and close (it drops the TCP connection; LaraNet closes with 4001).
                var bytes = WebSocketProtocol.TextFrame(ErrorMessage(4001, "Application does not exist"));
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.WriteAsync(WebSocketProtocol.CloseFrame(4001)).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                await DrainCloseAsync(stream).ConfigureAwait(false);
                return;
            }
            var origin = context.Request.Headers.Origin.ToString();
            var connection = new ServerConnection(this, app, origin.Length > 0 ? origin : null, stream, context.Abort);
            Open(connection);
            await connection.RunAsync().ConfigureAwait(false);
        }
    }

    // Waits briefly for the client's close frame after the server closed, then returns so the TCP connection closes
    // (the client waits for the server to close it after the close handshake).
    private static async Task DrainCloseAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var buffer = ArrayPool<byte>.Shared.Rent(256);
        try
        {
            await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---------------------------------------------------------------- HTTP API (Reverb's Http\Controllers)

    private sealed class HttpApiException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private sealed record VerifiedRequest(BroadcastApplication App, Dictionary<string, string> Query, byte[] Body);

    /// <summary>Reverb's <c>Controller::verify</c>: the body (bounded), the application and the signature.</summary>
    private async Task<VerifiedRequest> VerifyAsync(HttpContext context, string appId)
    {
        var body = await ReadBodyAsync(context).ConfigureAwait(false);
        var query = ParseQuery(context.Request.QueryString.Value);
        if (appId.Length == 0)
            throw new HttpApiException(400, "Application ID not provided.");
        var app = FindAppById(Uri.UnescapeDataString(appId)) ?? throw new HttpApiException(404, $"No matching application for ID [{Uri.UnescapeDataString(appId)}].");

        var parameters = new List<KeyValuePair<string, string>>(query.Count + 1);
        foreach (var parameter in query)
        {
            if (parameter.Key is not ("auth_signature" or "body_md5" or "appId" or "appKey" or "channelName"))
                parameters.Add(parameter);
        }
        if (body.Length > 0)
            parameters.Add(new("body_md5", BroadcastSignatures.Md5Hex(body)));
        var path = RawPath(context);
        if (Options.NormalizedPath.Length > 0)
            path = "/" + path[Options.NormalizedPath.Length..].TrimStart('/');
        var given = query.GetValueOrDefault("auth_signature") ?? string.Empty;
        if (!BroadcastSignatures.RequestSignatureMatches(app.Secret, context.Request.Method.ToUpperInvariant(), path, parameters, given))
            throw new HttpApiException(401, "Authentication signature invalid.");
        if (!long.TryParse(query.GetValueOrDefault("auth_timestamp"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp)
            || Math.Abs(NowSeconds - timestamp) > SignatureTolerance)
            throw new HttpApiException(401, "Authentication signature invalid.");
        return new VerifiedRequest(app, query, body);
    }

    // The largest claimed Content-Length read into one array allocated up front (the soak's trigger is about 200 B).
    private const int MaxPreallocatedBody = 16 * 1024;

    private async Task<byte[]> ReadBodyAsync(HttpContext context)
    {
        var limit = Options.MaxRequestSize;
        if (context.Request.ContentLength > limit)
            throw new HttpApiException(413, "Payload too large.");
        if (context.Request.ContentLength is { } length && length <= MaxPreallocatedBody)
        {
            // The usual case, a small body of known length: read straight into the result. Only up to a small size,
            // because the length is the client's claim, made before the request is authenticated: a larger body is
            // buffered as it arrives, so memory follows the bytes really received. A body shorter than claimed is
            // returned as read, as the loop below does.
            if (length == 0)
                return [];
            var exact = new byte[length];
            var read = await context.Request.Body.ReadAtLeastAsync(exact, exact.Length, throwOnEndOfStream: false, context.RequestAborted).ConfigureAwait(false);
            return read == exact.Length ? exact : exact[..read];
        }
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                    throw new HttpApiException(413, "Payload too large.");
                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        return buffer.ToArray();
    }

    /// <summary>PHP's <c>parse_str</c> for flat keys: <c>+</c> is a space, later keys win.</summary>
    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
            return result;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = WebUtility.UrlDecode(eq >= 0 ? part[..eq] : part);
            var value = eq >= 0 ? WebUtility.UrlDecode(part[(eq + 1)..]) : string.Empty;
            result[key] = value;
        }
        return result;
    }

    private async Task EventsAsync(HttpContext context, string appId)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        if (PhpJson.Decode(request.Body) is not PhpArray payload)
            throw new FormatException("The body must be an object.");
        var errors = ValidateEvent(payload, prefix: null, requireChannelsOrChannel: true);
        if (errors.Count > 0)
        {
            await WriteJsonAsync(context, 422, errors).ConfigureAwait(false);
            return;
        }
        var channels = new PhpArray();
        switch (payload["channels"] ?? payload["channel"])
        {
            case PhpArray list:
                channels = list;
                break;
            case { } single:
                channels.Add(single);
                break;
        }
        var socketId = payload["socket_id"] as string;
        await DispatchAsync(request.App, Obj(("event", payload["name"]), ("channels", channels), ("data", payload["data"])), socketId).ConfigureAwait(false);

        if (payload["info"] is string info)
        {
            var names = channels.Items.Select(i => PhpJson.ToPhpString(i.Value) ?? string.Empty).ToList();
            var result = new PhpArray();
            var counts = await SubscriptionCountsAsync(request.App).ConfigureAwait(false);
            foreach (var name in names)
                result.Set(name, ForceObject(await InfoAsync(request.App, name, info, counts).ConfigureAwait(false)));
            await WriteJsonAsync(context, 200, Obj(("channels", result))).ConfigureAwait(false);
            return;
        }
        await WriteJsonAsync(context, 200, new PhpArray { ForceObject = true }).ConfigureAwait(false);
    }

    private async Task BatchEventsAsync(HttpContext context, string appId)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        if (PhpJson.Decode(request.Body) is not PhpArray payload)
            throw new FormatException("The body must be an object.");
        var errors = new PhpArray();
        var batch = payload["batch"];
        if (batch is null || batch is string text && text.Trim().Length == 0 || batch is PhpArray { Count: 0 })
            AddError(errors, "batch", "The batch field is required.");
        else if (batch is not PhpArray)
            AddError(errors, "batch", "The batch field must be an array.");
        if (batch is PhpArray items)
        {
            // batch.*.channel is required_without:channels, a top-level field.
            var channelsPresent = IsPresent(payload["channels"]);
            foreach (var (index, item) in items.Items)
            {
                var itemArray = item as PhpArray ?? new PhpArray();
                foreach (var (key, value) in ValidateEvent(itemArray, prefix: $"batch.{index}", requireChannelsOrChannel: false, channelsPresent).Items)
                    errors.Set(key, value);
            }
        }
        if (errors.Count > 0)
        {
            await WriteJsonAsync(context, 422, errors).ConfigureAwait(false);
            return;
        }

        var results = new List<PhpArray>();
        var anyInfo = false;
        foreach (var (_, value) in ((PhpArray)batch!).Items)
        {
            var item = (PhpArray)value!;
            var socketId = item["socket_id"] as string;
            await DispatchAsync(request.App, Obj(("event", item["name"]), ("channel", item["channel"]), ("data", item["data"])), socketId).ConfigureAwait(false);
            if (item["info"] is string info && item["channel"] is string channel)
            {
                anyInfo = true;
                results.Add(await InfoAsync(request.App, channel, info).ConfigureAwait(false));
            }
            else
            {
                results.Add(new PhpArray());
            }
        }
        if (anyInfo)
        {
            var list = new PhpArray();
            foreach (var r in results)
                list.Add(ForceObject(r));
            await WriteJsonAsync(context, 200, Obj(("batch", list))).ConfigureAwait(false);
            return;
        }
        await WriteJsonAsync(context, 200, Obj(("batch", new PhpArray { ForceObject = true }))).ConfigureAwait(false);
    }

    /// <summary>Laravel's validator for the event fields, with its English messages.</summary>
    private static bool IsPresent(object? value) => value is not null && !(value is string s && s.Trim().Length == 0) && value is not PhpArray { Count: 0 };

    private static PhpArray ValidateEvent(PhpArray payload, string? prefix, bool requireChannelsOrChannel, bool batchChannelsPresent = false)
    {
        var errors = new PhpArray();
        string Key(string field) => prefix is null ? field : prefix + "." + field;
        string Label(string field) => Key(field).Replace('_', ' ');

        void RequiredString(string field)
        {
            var value = payload[field];
            if (value is null || value is string { Length: 0 } || value is string s && s.Trim().Length == 0 || value is PhpArray { Count: 0 })
                AddError(errors, Key(field), $"The {Label(field)} field is required.");
            else if (value is not string)
                AddError(errors, Key(field), $"The {Label(field)} field must be a string.");
        }

        void OptionalString(string field)
        {
            var value = payload[field];
            if (value is null || value is string)
                return;
            AddError(errors, Key(field), $"The {Label(field)} field must be a string.");
        }

        bool Present(string field) => IsPresent(payload[field]);

        RequiredString("name");
        RequiredString("data");
        if (requireChannelsOrChannel)
        {
            if (!Present("channel") && !Present("channels"))
                AddError(errors, Key("channels"), $"The {Label("channels")} field is required when channel is not present.");
            else if (payload["channels"] is { } channels && channels is not PhpArray)
                AddError(errors, Key("channels"), $"The {Label("channels")} field must be an array.");
        }
        var channelsPresent = requireChannelsOrChannel ? Present("channels") : batchChannelsPresent;
        if (!channelsPresent && !Present("channel"))
            AddError(errors, Key("channel"), $"The {Label("channel")} field is required when channels is not present.");
        else if (payload["channel"] is { } channel && channel is not string)
            AddError(errors, Key("channel"), $"The {Label("channel")} field must be a string.");
        OptionalString("socket_id");
        OptionalString("info");
        return errors;
    }

    private static void AddError(PhpArray errors, string key, string message)
    {
        if (errors[key] is PhpArray list)
            list.Add(message);
        else
        {
            var messages = new PhpArray();
            messages.Add(message);
            errors.Set(key, messages);
        }
    }

    private async Task ConnectionsAsync(HttpContext context, string appId)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        long count = Scaling.IsDistributed
            ? await Scaling.ConnectionCountAsync(request.App.Id, _stopping.Token).ConfigureAwait(false)
            : SubscribedLocalConnections(request.App.Id);
        await WriteJsonAsync(context, 200, Obj(("connections", count))).ConfigureAwait(false);
    }

    /// <summary>Reverb counts the connections subscribed to at least one channel.</summary>
    private long SubscribedLocalConnections(string appId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in ChannelsOf(appId).Values)
        {
            foreach (var subscription in channel.Subscriptions)
                seen.Add(subscription.Connection.Id);
        }
        return seen.Count;
    }

    private async Task ChannelsAsync(HttpContext context, string appId)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        var filter = request.Query.GetValueOrDefault("filter_by_prefix");
        var info = request.Query.GetValueOrDefault("info") ?? string.Empty;
        var counts = await SubscriptionCountsAsync(request.App).ConfigureAwait(false);
        var result = new PhpArray { ForceObject = true };
        // Sorted by name: the counts come from unordered shared state (Reverb lists them in subscription order).
        foreach (var (name, count) in counts.OrderBy(static c => c.Key, StringComparer.Ordinal))
        {
            if (count <= 0 || (!string.IsNullOrEmpty(filter) && !name.StartsWith(filter, StringComparison.Ordinal)))
                continue;
            // The counts are read once for the whole list (MIN-8 of the M12 review: once per channel was quadratic).
            result.Set(name, ForceObject(await InfoAsync(request.App, name, info, counts).ConfigureAwait(false)));
        }
        await WriteJsonAsync(context, 200, Obj(("channels", result))).ConfigureAwait(false);
    }

    private async Task ChannelAsync(HttpContext context, string appId, string channel)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        var info = request.Query.TryGetValue("info", out var requested) ? requested + ",occupied" : "occupied";
        await WriteJsonAsync(context, 200, ForceObject(await InfoAsync(request.App, channel, info).ConfigureAwait(false))).ConfigureAwait(false);
    }

    private async Task ChannelUsersAsync(HttpContext context, string appId, string channel)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        var counts = await SubscriptionCountsAsync(request.App).ConfigureAwait(false);
        if (counts.GetValueOrDefault(channel) <= 0)
        {
            await WriteJsonAsync(context, 404, new PhpArray { ForceObject = true }).ConfigureAwait(false);
            return;
        }
        if (ServerChannel.KindOf(channel) is not (ServerChannelKind.Presence or ServerChannelKind.PresenceCache))
        {
            await WriteJsonAsync(context, 400, new PhpArray { ForceObject = true }).ConfigureAwait(false);
            return;
        }
        var users = new PhpArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in await Scaling.PresenceAsync(request.App.Id, channel, _stopping.Token).ConfigureAwait(false))
        {
            var userId = (PhpJson.Decode(entry.MemberJson) as PhpArray)?["user_id"];
            if (!seen.Add(PhpJson.ToPhpString(userId) ?? string.Empty))
                continue;
            users.Add(Obj(("id", userId)));
        }
        await WriteJsonAsync(context, 200, Obj(("users", users))).ConfigureAwait(false);
    }

    private async Task TerminateAsync(HttpContext context, string appId, string userId)
    {
        var request = await VerifyAsync(context, appId).ConfigureAwait(false);
        await TerminateUserAsync(request.App, userId).ConfigureAwait(false);
        await WriteJsonAsync(context, 200, new PhpArray { ForceObject = true }).ConfigureAwait(false);
    }

    /// <summary>Subscription counts per channel: this node's, or every live node's when clustered.</summary>
    private async Task<IReadOnlyDictionary<string, long>> SubscriptionCountsAsync(BroadcastApplication app)
    {
        if (Scaling.IsDistributed)
            return await Scaling.ChannelCountsAsync(app.Id, _stopping.Token).ConfigureAwait(false);
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var channel in ChannelsOf(app.Id).Values)
            result[channel.Name] = channel.Subscriptions.Length;
        return result;
    }

    /// <summary>Reverb's <c>InteractsWithChannelInformation::info</c>.</summary>
    private async Task<PhpArray> InfoAsync(BroadcastApplication app, string channel, string info, IReadOnlyDictionary<string, long>? counts = null)
    {
        var wanted = info.Split(',');
        counts ??= await SubscriptionCountsAsync(app).ConfigureAwait(false);
        var count = counts.GetValueOrDefault(channel);
        var result = new PhpArray();
        if (count <= 0)
        {
            if (wanted.Contains("occupied"))
                result.Set("occupied", false);
            return result;
        }
        var isPresence = ServerChannel.KindOf(channel) is ServerChannelKind.Presence or ServerChannelKind.PresenceCache;
        if (wanted.Contains("occupied"))
            result.Set("occupied", true);
        if (wanted.Contains("user_count") && isPresence)
        {
            var users = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in await Scaling.PresenceAsync(app.Id, channel, _stopping.Token).ConfigureAwait(false))
                users.Add(PhpJson.ToPhpString((PhpJson.Decode(entry.MemberJson) as PhpArray)?["user_id"]) ?? string.Empty);
            result.Set("user_count", (long)users.Count);
        }
        if (wanted.Contains("subscription_count") && !isPresence)
            result.Set("subscription_count", count);
        if (wanted.Contains("cache") && ServerChannel.KindOf(channel) is ServerChannelKind.Cache or ServerChannelKind.PrivateCache or ServerChannelKind.PresenceCache
            && ChannelsOf(app.Id).TryGetValue(channel, out var local) && local.CachedPayload is { } cached)
            result.Set("cache", cached);
        return result;
    }

    // ---------------------------------------------------------------- responses

    private static async Task WriteJsonAsync(HttpContext context, int status, PhpArray body)
    {
        var bytes = Encoding.ASCII.GetBytes(PhpJson.EncodeForResponse(body));
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteTextAsync(HttpContext context, int status, string message, string? allow = null)
    {
        context.Response.StatusCode = status;
        if (allow is not null)
            context.Response.Headers.Allow = allow;
        var bytes = Encoding.UTF8.GetBytes(message);
        context.Response.ContentLength = bytes.Length;
        if (bytes.Length > 0)
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }
}
