using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Web;

/// <summary>
/// M25: forwards Vite's hot-module-replacement WebSocket (<c>vite-hmr</c>, and the <c>vite-ping</c> liveness check)
/// from the application's origin to the Vite dev server, so a page served by LaraNet gets live updates while
/// <c>vite dev</c> runs, as with Laravel and laravel-vite-plugin.
/// </summary>
/// <remarks>
/// <para>Security: registered only when the application environment is <c>local</c> or <c>development</c>
/// (<c>AddVite</c> leaves it out everywhere else, and when no environment is registered, whatever a <c>public/hot</c>
/// file says), and active only while <see cref="Vite.DevServerUrl"/> is set. It connects only to that dev server,
/// whatever the request says. It takes only connections from a loopback address (unless
/// <see cref="ViteOptions.ProxyAllowRemoteClients"/>), for an allowed host (as the HTTP proxy), and only when the
/// WebSocket's <c>Origin</c> has the request's scheme and port and its own host or an allowed host: another site,
/// or another app on another port, cannot open it. A connection is closed after
/// <see cref="ViteOptions.HmrIdleTimeout"/> without traffic and after <see cref="ViteOptions.HmrMaxLifetime"/>.</para>
/// <para>The handshake is forwarded with the dev server's own <c>Host</c> and <c>Origin</c> (after the checks above),
/// the client's key, and only the <c>vite-hmr</c> or <c>vite-ping</c> subprotocol; then bytes are copied both ways
/// until either side closes.</para>
/// </remarks>
public sealed class ViteHmrProxy(Vite vite)
{
    private static readonly string[] Protocols = ["vite-hmr", "vite-ping"];

    /// <summary>True for a WebSocket upgrade that asks for Vite's HMR protocol.</summary>
    public static bool IsHmrRequest(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
            return false;
        var upgrade = request.Headers.Upgrade.ToString();
        if (!upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
            return false;
        return RequestedProtocol(request) is not null;
    }

    private static string? RequestedProtocol(HttpRequest request)
    {
        foreach (var value in request.Headers.SecWebSocketProtocol)
        {
            if (value is null)
                continue;
            foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (Array.IndexOf(Protocols, part) >= 0)
                    return part;
            }
        }
        return null;
    }

    /// <summary>Handles the upgrade: proxies it, or answers 403, 426 or 502.</summary>
    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        if (vite.DevServerUrl is not { } server || !Uri.TryCreate(server, UriKind.Absolute, out var target) ||
            target.Scheme is not ("http" or "https"))
        {
            await WriteAsync(context, 404, "Not Found").ConfigureAwait(false);
            return;
        }
        if (!IsAllowed(context))
        {
            await WriteAsync(context, 403, "This WebSocket cannot be proxied to the Vite dev server.").ConfigureAwait(false);
            return;
        }
        var upgrade = context.Features.Get<IHttpUpgradeFeature>();
        var status = Broadcasting.Server.WebSocketProtocol.CheckHandshake(request, out var key);
        if (upgrade is not { IsUpgradableRequest: true } || status is not null || key is null)
        {
            if (status == 426)
                context.Response.Headers["Sec-WebSocket-Version"] = "13";
            await WriteAsync(context, status ?? 400, string.Empty).ConfigureAwait(false);
            return;
        }
        var protocol = RequestedProtocol(request)!;

        Stream? upstream = null;
        TcpClient? tcp = null;
        try
        {
            tcp = new TcpClient();
            await tcp.ConnectAsync(target.Host, target.Port, context.RequestAborted).ConfigureAwait(false);
            upstream = tcp.GetStream();
            if (target.Scheme == "https")
            {
                var tls = new SslStream(upstream, leaveInnerStreamOpen: false);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = target.Host }, context.RequestAborted).ConfigureAwait(false);
                upstream = tls;
            }

            var path = request.Path.ToUriComponent();
            if (path.Length == 0)
                path = "/";
            var authority = target.IsDefaultPort ? target.Host : target.Host + ":" + target.Port;
            var handshake = new StringBuilder()
                .Append("GET ").Append(path).Append(request.QueryString.ToUriComponent()).Append(" HTTP/1.1\r\n")
                .Append("Host: ").Append(authority).Append("\r\n")
                .Append("Upgrade: websocket\r\nConnection: Upgrade\r\n")
                .Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n")
                .Append("Sec-WebSocket-Version: 13\r\n")
                .Append("Sec-WebSocket-Protocol: ").Append(protocol).Append("\r\n")
                .Append("Origin: ").Append(target.Scheme).Append("://").Append(authority).Append("\r\n\r\n")
                .ToString();
            await upstream.WriteAsync(Encoding.ASCII.GetBytes(handshake), context.RequestAborted).ConfigureAwait(false);

            var (head, rest) = await ReadHeadAsync(upstream, context.RequestAborted).ConfigureAwait(false);
            if (head is null || !head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
            {
                await WriteAsync(context, 502, "The Vite dev server refused the HMR WebSocket.").ConfigureAwait(false);
                return;
            }

            context.Response.Headers["Upgrade"] = "websocket";
            context.Response.Headers["Connection"] = "Upgrade";
            context.Response.Headers["Sec-WebSocket-Accept"] = Broadcasting.Server.WebSocketProtocol.ComputeAccept(key);
            if (HeaderValue(head, "Sec-WebSocket-Protocol") is { } accepted && Array.IndexOf(Protocols, accepted) >= 0)
                context.Response.Headers["Sec-WebSocket-Protocol"] = accepted;
            var client = await upgrade.UpgradeAsync().ConfigureAwait(false);
            await using (client.ConfigureAwait(false))
            {
                if (rest.Length > 0)
                    await client.WriteAsync(rest, context.RequestAborted).ConfigureAwait(false);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                if (vite.Options.HmrMaxLifetime is { } lifetime && lifetime > TimeSpan.Zero && lifetime <= MaxTimer)
                    stop.CancelAfter(lifetime);
                var activity = new Activity();
                var down = PumpAsync(upstream, client, activity, stop.Token);
                var up = PumpAsync(client, upstream, activity, stop.Token);
                var idle = WatchIdleAsync(activity, vite.Options.HmrIdleTimeout, stop.Token);
                await Task.WhenAny(down, up, idle).ConfigureAwait(false);
                await stop.CancelAsync().ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(down, up, idle).ConfigureAwait(false);
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
                {
                    // One side closed; the other is done too.
                }
            }
        }
        catch (Exception error) when (error is SocketException or IOException or System.Security.Authentication.AuthenticationException)
        {
            if (!context.Response.HasStarted)
                await WriteAsync(context, 502, "The Vite dev server is not reachable at " + server + ".").ConfigureAwait(false);
        }
        finally
        {
            if (upstream is not null)
                await upstream.DisposeAsync().ConfigureAwait(false);
            tcp?.Dispose();
        }
    }

    /// <summary>The longest a timer takes (about 49.7 days); a longer limit is treated as none.</summary>
    private static readonly TimeSpan MaxTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 2);

    private sealed class Activity
    {
        public long Last = Environment.TickCount64;
    }

    private static async Task PumpAsync(Stream from, Stream to, Activity activity, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                Volatile.Write(ref activity.Last, Environment.TickCount64);
                await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Ends when neither side has sent a byte for the idle timeout (never, when it is null).
    private static async Task WatchIdleAsync(Activity activity, TimeSpan? timeout, CancellationToken ct)
    {
        if (timeout is not { } limit || limit <= TimeSpan.Zero || limit > MaxTimer)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return;
        }
        var window = (long)limit.TotalMilliseconds;
        while (true)
        {
            var quiet = Environment.TickCount64 - Volatile.Read(ref activity.Last);
            if (quiet >= window)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(window - quiet), ct).ConfigureAwait(false);
        }
    }

    private bool IsAllowed(HttpContext context)
    {
        var options = vite.Options;
        if (!options.ProxyAllowRemoteClients &&
            (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote)))
            return false;
        var host = context.Request.Host.Host;
        if (!IsAllowedHost(options, host))
            return false;
        // The Origin check: a page on another site can open a WebSocket to localhost, and browsers send its Origin.
        if (context.Request.Headers.Origin.ToString() is not { Length: > 0 } origin ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var originUri) || originUri.Scheme is not ("http" or "https"))
            return false;
        // The whole origin must match: scheme, host and port. A page on another port of the same host is another
        // origin (another local app), so it is refused like any other site.
        var scheme = context.Request.Scheme;
        if (!string.Equals(originUri.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        var port = context.Request.Host.Port ?? (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        if (originUri.Port != port)
            return false;
        if (string.Equals(originUri.Host, host, StringComparison.OrdinalIgnoreCase))
            return true;
        return options.ProxyAllowedHosts.Count > 0 && options.ProxyAllowedHosts.Contains(originUri.Host, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsAllowedHost(ViteOptions options, string? host)
    {
        if (string.IsNullOrEmpty(host))
            return false;
        if (options.ProxyAllowedHosts.Count > 0)
            return options.ProxyAllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase);
        return host is "localhost" or "127.0.0.1" or "[::1]" or "::1" || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(string? Head, byte[] Remainder)> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
                return (null, []);
            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return (Encoding.ASCII.GetString(buffer, 0, end), buffer[(end + 4)..length]);
        }
        return (null, []);
    }

    private static string? HeaderValue(string head, string name)
    {
        foreach (var line in head.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line.AsSpan(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return line[(colon + 1)..].Trim();
        }
        return null;
    }

    private static async Task WriteAsync(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(text).ConfigureAwait(false);
    }
}
