using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// Ports for test servers. A server that can bind port 0 itself and report the port it got should do that; this is for
/// the hosts that cannot (the raw Kestrel host binds the port it is given, and some apps must know their URL before
/// they start).
/// </summary>
/// <remarks>
/// A port from port 0 is not safe here: the OS hands it out from the ephemeral range (32768 to 60999 on Linux), and
/// between reading it and the host binding it, one of the test process's own outbound connections (HTTP, PostgreSQL,
/// Redis) can take it. Ports below that range are never given to outbound connections, so this picks a random one
/// there, checks that it can be bound, and never hands out the same port twice in a run. Two runs at the same time
/// pick at random from 12,000 ports, and a host that cannot bind retries on a new one
/// (<see cref="BrowserHost.StartAsync(Application, BrowserHostKind)"/>).
/// </remarks>
public static class TestPorts
{
    private const int First = 20000;
    private const int Last = 31999; // below the ephemeral range
    private static readonly HashSet<int> Given = [];

    /// <summary>A port that is free now and that this run has not handed out before.</summary>
    public static int Free()
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var port = Random.Shared.Next(First, Last + 1);
            lock (Given)
            {
                if (!Given.Add(port))
                    continue;
            }
            try
            {
                using var listener = new System.Net.Sockets.TcpListener(IPAddress.Any, port);
                listener.Start();
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
            }
        }
        throw new InvalidOperationException($"No free port between {First} and {Last}.");
    }

    /// <summary>Whether a start failed because another process took the port first.</summary>
    public static bool IsAddressInUse(Exception e)
        => e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
           || e.InnerException is { } inner && IsAddressInUse(inner);
}

/// <summary>Which transport serves the app: raw Kestrel (the default host) or the ASP.NET Core adapter (--aspnet-host).</summary>
public enum BrowserHostKind { RawKestrel, AspNetCore }

/// <summary>Runs an application on a port for a test, on either host, and stops it on dispose.</summary>
public sealed class BrowserHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private readonly WebApplication? _aspNet;

    private BrowserHost(int port, Task server, WebApplication? aspNet)
    {
        Port = port;
        _server = server;
        _aspNet = aspNet;
    }

    public int Port { get; }
    public Uri BaseAddress => new($"http://127.0.0.1:{Port}");

    /// <summary>
    /// Runs the app on a free port it picks. A port from <see cref="TestPorts.Free"/> is free when it is read, but another
    /// test run can take it before the host binds it, so a bind that fails with "address already in use" is retried on
    /// a new port. For an app that must know its port before it starts, pick one and pass it instead.
    /// </summary>
    public static async Task<BrowserHost> StartAsync(Application app, BrowserHostKind kind = BrowserHostKind.RawKestrel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await StartAsync(app, TestPorts.Free(), kind);
            }
            catch (Exception e) when (attempt < 5 && TestPorts.IsAddressInUse(e))
            {
            }
        }
    }

    public static async Task<BrowserHost> StartAsync(Application app, int port, BrowserHostKind kind = BrowserHostKind.RawKestrel)
    {
        BrowserHost host;
        if (kind == BrowserHostKind.RawKestrel)
        {
            var stop = new CancellationTokenSource();
            host = new BrowserHost(port, app.RunAsync(port, stop.Token), null);
            host._stop.Token.Register(stop.Cancel);
        }
        else
        {
            // The same bridge as samples/Publishing/Publishing.App/AspNetHost.cs.
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            var web = builder.Build();
            var bridge = new FrameworkHttpApplication(app.Kernel);
            web.Run(context => bridge.ProcessRequestAsync((DefaultHttpContext)context));
            await web.StartAsync();
            host = new BrowserHost(port, Task.CompletedTask, web);
        }

        using var probe = new HttpClient();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (host._server.IsFaulted)
                await host._server;
            try
            {
                using var response = await probe.GetAsync(new Uri(host.BaseAddress, "/__probe"));
                return host;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException($"The test host on port {port} did not start.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_aspNet is not null)
        {
            await _aspNet.StopAsync();
            await _aspNet.DisposeAsync();
        }
        _stop.Cancel();
        try { await _server; } catch (OperationCanceledException) { }
    }
}

/// <summary>
/// A browser: keeps its own cookies (applied from Set-Cookie, sent as one Cookie header), never follows redirects
/// automatically, and remembers the CSRF token of the last page it loaded. Several browsers can share one
/// <see cref="HttpClient"/>, and so its keep-alive connections, because cookies are per browser, not per handler.
/// </summary>
public sealed partial class Browser(HttpClient client)
{
    public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);
    public string? Token { get; private set; }
    public string? LastBody { get; private set; }

    public static HttpClient CreateClient(Uri baseAddress, int maxConnections = 8)
        => new(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = maxConnections,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        { BaseAddress = baseAddress };

    public Task<HttpResponseMessage> GetAsync(string path, Action<HttpRequestMessage>? configure = null)
        => SendAsync(new HttpRequestMessage(HttpMethod.Get, path), configure);

    /// <summary>Posts a urlencoded form. Adds <c>_token</c> from the last page unless <paramref name="withToken"/> is false.</summary>
    public Task<HttpResponseMessage> PostFormAsync(
        string path,
        IEnumerable<KeyValuePair<string, string>>? fields = null,
        bool withToken = true,
        Action<HttpRequestMessage>? configure = null)
    {
        var all = new List<KeyValuePair<string, string>>(fields ?? []);
        if (withToken && Token is not null)
            all.Add(new("_token", Token));
        return SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(all) }, configure);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, Action<HttpRequestMessage>? configure = null)
    {
        if (!message.Headers.Contains("Accept"))
            message.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
        if (Cookies.Count > 0)
            message.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", Cookies.Select(static c => $"{c.Key}={c.Value}")));
        configure?.Invoke(message);
        var response = await client.SendAsync(message);
        Apply(response);
        LastBody = await response.Content.ReadAsStringAsync();
        if (TokenPattern().Match(LastBody) is { Success: true } match)
            Token = WebUtility.HtmlDecode(match.Groups[1].Value);
        return response;
    }

    /// <summary>GET the path, then follow redirects (GET) up to five times. Returns the final response.</summary>
    public async Task<HttpResponseMessage> FollowAsync(HttpResponseMessage response)
    {
        for (var i = 0; i < 5 && (int)response.StatusCode is >= 300 and < 400; i++)
            response = await GetAsync(response.Headers.Location!.OriginalString);
        return response;
    }

    public string? Cookie(string name) => Cookies.TryGetValue(name, out var value) ? value : null;

    public void Apply(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return;
        foreach (var header in values)
        {
            var pair = header.Split(';', 2)[0];
            var eq = pair.IndexOf('=');
            var name = pair[..eq];
            var value = pair[(eq + 1)..];
            if (header.Contains("max-age=0", StringComparison.OrdinalIgnoreCase) || value.Length == 0)
                Cookies.Remove(name);
            else
                Cookies[name] = value;
        }
    }

    [GeneratedRegex("name=\"_token\" value=\"([^\"]*)\"")]
    private static partial Regex TokenPattern();
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A multipart body of a given size, for upload limit tests.</summary>
public static class Uploads
{
    public static MultipartFormDataContent File(int bytes, string? token, string fieldName = "attachment")
    {
        var content = new MultipartFormDataContent();
        if (token is not null)
            content.Add(new StringContent(token, Encoding.UTF8), "_token");
        var data = new byte[bytes];
        Random.Shared.NextBytes(data);
        content.Add(new ByteArrayContent(data), fieldName, "upload.bin");
        return content;
    }
}

/// <summary>
/// Sends one HTTP/1.1 request over a plain socket and returns the response the server wrote, even when the server
/// closed the connection before reading the whole body.
/// </summary>
/// <remarks>
/// For a body over the request limit, Kestrel answers 413 and closes the connection without reading the rest. The
/// client's next writes then fail (EPIPE, or a reset). <see cref="HttpClient"/> throws that write error instead of
/// returning the response whenever the failed write finishes before it has read the response. With two CPUs that is
/// common (R1 saw <c>BrowserM9Tests.OversizedUploads_Get413_AndValidOnesStreamThrough</c> fail with "Broken pipe").
/// Here the body is written in the background, a failed write after the server stopped reading is expected, and the
/// result is what the server sent. On Linux the bytes that arrived before a reset stay readable.
/// </remarks>
public static class RawHttp
{
    public sealed record Result(int Status, string Body);

    /// <summary>Posts <paramref name="content"/> to <paramref name="path"/> with the browser's cookies. With
    /// <paramref name="chunked"/> the body goes out with <c>Transfer-Encoding: chunked</c> and no length.</summary>
    public static async Task<Result> PostAsync(Uri baseAddress, string path, Browser browser, HttpContent content, bool chunked = false)
    {
        var body = await content.ReadAsByteArrayAsync();
        var head = new StringBuilder()
            .Append($"POST {path} HTTP/1.1\r\n")
            .Append($"Host: {baseAddress.Authority}\r\n")
            .Append("Accept: text/html,application/xhtml+xml\r\n")
            .Append($"Content-Type: {content.Headers.ContentType}\r\n")
            .Append(chunked ? "Transfer-Encoding: chunked\r\n" : $"Content-Length: {body.Length}\r\n")
            .Append("Connection: close\r\n");
        if (browser.Cookies.Count > 0)
            head.Append("Cookie: ").Append(string.Join("; ", browser.Cookies.Select(static c => $"{c.Key}={c.Value}"))).Append("\r\n");
        head.Append("\r\n");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port, timeout.Token);
        var stream = tcp.GetStream();
        var send = SendAsync(stream, Encoding.ASCII.GetBytes(head.ToString()), body, chunked, timeout.Token);

        var received = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                received.Write(buffer, 0, read);
        }
        catch (IOException)
        {
            // A reset after the response: what arrived before it is the answer.
        }
        finally
        {
            // Always observed, also when the read timed out (the same token then cancels the send).
            try { await send; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
        return Parse(received.ToArray());
    }

    private static async Task SendAsync(Stream stream, byte[] head, byte[] body, bool chunked, CancellationToken ct)
    {
        try
        {
            await stream.WriteAsync(head, ct);
            const int piece = 8 * 1024;
            for (var offset = 0; offset < body.Length; offset += piece)
            {
                var part = body.AsMemory(offset, Math.Min(piece, body.Length - offset));
                if (chunked)
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"{part.Length:x}\r\n"), ct);
                await stream.WriteAsync(part, ct);
                if (chunked)
                    await stream.WriteAsync("\r\n"u8.ToArray(), ct);
            }
            if (chunked)
                await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct);
        }
        catch (IOException)
        {
            // The server stopped reading the body and closed the connection: expected for a body it refuses.
        }
    }

    private static Result Parse(byte[] response)
    {
        var split = response.AsSpan().IndexOf("\r\n\r\n"u8);
        Assert.True(split > 0, $"No complete response head in {response.Length} bytes: {Encoding.UTF8.GetString(response)}");
        var lines = Encoding.ASCII.GetString(response, 0, split).Split("\r\n");
        var status = int.Parse(lines[0].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        string? Header(string name) => lines.Skip(1)
            .Select(static l => l.Split(':', 2))
            .Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(static p => p[1].Trim())
            .FirstOrDefault();
        var rest = response.AsSpan(split + 4);
        if (!string.Equals(Header("Transfer-Encoding"), "chunked", StringComparison.OrdinalIgnoreCase))
        {
            if (Header("Content-Length") is { } length)
            {
                var size = int.Parse(length, System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(rest.Length >= size, $"Truncated response: {rest.Length} of {size} bytes.");
                rest = rest[..size];
            }
            return new Result(status, Encoding.UTF8.GetString(rest));
        }
        var body = new MemoryStream();
        while (true)
        {
            var end = rest.IndexOf("\r\n"u8);
            Assert.True(end > 0, "Truncated chunked response.");
            var size = Convert.ToInt32(Encoding.ASCII.GetString(rest[..end]).Split(';')[0], 16);
            if (size == 0)
                break;
            Assert.True(rest.Length >= end + 2 + size, "Truncated chunk.");
            body.Write(rest.Slice(end + 2, size));
            rest = rest[Math.Min(rest.Length, end + 2 + size + 2)..];
        }
        return new Result(status, Encoding.UTF8.GetString(body.ToArray()));
    }
}
