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

namespace LaraNet.Tests;

/// <summary>
/// Ports for test servers. A server that can bind port 0 itself and report the port it got should do that; this is for
/// the hosts that cannot (the raw Kestrel host binds the port it is given, and some apps must know their URL before
/// they start). The OS picks the port, so two test runs at the same time never pick the same one.
/// </summary>
public static class TestPorts
{
    /// <summary>A port that is free now: bound to port 0 on every interface, read, and released.</summary>
    public static int Free()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Any, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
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
            // The same bridge as src/PoC.App/AspNetHost.cs.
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
