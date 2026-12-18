using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>M25: the Vite HMR WebSocket proxy, through the real kernel, against a fake dev server.</summary>
public sealed class ViteHmrProxyM25Tests : IDisposable
{
    private readonly string _public = Directory.CreateTempSubdirectory("laranet-m25-vite-").FullName;

    public void Dispose() => Directory.Delete(_public, recursive: true);

    /// <summary>A dev server that accepts one HMR WebSocket, sends "hello", and records what it receives.</summary>
    private sealed class FakeDevServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public FakeDevServer()
        {
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections;

        public TaskCompletionSource<string> Handshake { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref Connections);
                var stream = client.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, _stop.Token) == 0)
                        return;
                    head.Append((char)one[0]);
                }
                var text = head.ToString();
                Handshake.TrySetResult(text);
                var key = text.Split("\r\n").First(static l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))[18..].Trim();
                var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: vite-hmr\r\n\r\n"), _stop.Token);
                await stream.WriteAsync(new byte[] { 0x81, 5, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' }, _stop.Token);

                // One masked client frame (short text).
                var header = new byte[2];
                await stream.ReadExactlyAsync(header, _stop.Token);
                var length = header[1] & 0x7F;
                var mask = new byte[4];
                await stream.ReadExactlyAsync(mask, _stop.Token);
                var payload = new byte[length];
                await stream.ReadExactlyAsync(payload, _stop.Token);
                for (var i = 0; i < payload.Length; i++)
                    payload[i] ^= mask[i % 4];
                Received.TrySetResult(Encoding.UTF8.GetString(payload));
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }

    private Application App(string devServer, string? environment = "local", TimeSpan? idle = null, TimeSpan? lifetime = null)
        => Application.Configure()
            .WithServices(s =>
            {
                if (environment is not null)
                    s.AddSingleton(new ApplicationEnvironment(environment));
                s.AddVite(new ViteOptions { PublicPath = _public, DevServerUrl = devServer, HmrIdleTimeout = idle ?? TimeSpan.FromHours(1), HmrMaxLifetime = lifetime ?? TimeSpan.FromHours(12) });
            })
            .WithRoutes(static r => r.Map(static router => router.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("ok")))))
            .Build();

    private static async Task WaitUntilUp(int port)
    {
        using var http = new HttpClient();
        for (var i = 0; ; i++)
        {
            try
            {
                await http.GetStringAsync($"http://127.0.0.1:{port}/health");
                return;
            }
            catch (HttpRequestException) when (i < 80)
            {
                await Task.Delay(25);
            }
        }
    }

    [Fact]
    public async Task TheHmrSocketIsProxiedToTheDevServerOnlyForItsOwnOrigin()
    {
        await using var dev = new FakeDevServer();
        await using var app = App($"http://127.0.0.1:{dev.Port}");
        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var server = app.RunAsync(port, cts.Token);
        try
        {
            await WaitUntilUp(port);

            // Another site's page cannot open it: no connection reaches the dev server.
            using (var evil = new ClientWebSocket())
            {
                evil.Options.AddSubProtocol("vite-hmr");
                evil.Options.SetRequestHeader("Origin", "http://evil.test");
                await Assert.ThrowsAsync<WebSocketException>(() => evil.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/?token=x"), CancellationToken.None));
            }
            // Nor can a page that sends no Origin.
            using (var bare = new ClientWebSocket())
            {
                bare.Options.AddSubProtocol("vite-hmr");
                await Assert.ThrowsAsync<WebSocketException>(() => bare.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/?token=x"), CancellationToken.None));
            }
            // Nor a sandboxed page or file, whose Origin is "null", nor another app on another port of this host, nor
            // the same host and port over another scheme.
            foreach (var origin in new[] { "null", $"http://127.0.0.1:{port + 1}", "http://127.0.0.1", $"https://127.0.0.1:{port}" })
            {
                using var other = new ClientWebSocket();
                other.Options.AddSubProtocol("vite-hmr");
                other.Options.SetRequestHeader("Origin", origin);
                await Assert.ThrowsAsync<WebSocketException>(() => other.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/?token=x"), CancellationToken.None));
            }
            Assert.Equal(0, Volatile.Read(ref dev.Connections));

            using var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol("vite-hmr");
            socket.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/?token=x"), CancellationToken.None);
            Assert.Equal("vite-hmr", socket.SubProtocol);

            var handshake = await dev.Handshake.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.StartsWith("GET /?token=x HTTP/1.1\r\n", handshake, StringComparison.Ordinal);
            Assert.Contains($"Host: 127.0.0.1:{dev.Port}\r\n", handshake, StringComparison.Ordinal);
            Assert.Contains($"Origin: http://127.0.0.1:{dev.Port}\r\n", handshake, StringComparison.Ordinal);
            Assert.Contains("Sec-WebSocket-Protocol: vite-hmr\r\n", handshake, StringComparison.Ordinal);

            var buffer = new byte[64];
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, received.Count));
            await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.Equal("ping", await dev.Received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await cts.CancelAsync();
            await server;
        }
    }

    // CancelAfter and Task.Delay refuse more than about 49.7 days; "practically unlimited" must mean no limit, not an
    // exception on every socket.
    [Fact]
    public async Task AnHmrTimeLimitOfAYearMeansNoLimitAndTheSocketStillWorks()
    {
        await using var dev = new FakeDevServer();
        await using var app = App($"http://127.0.0.1:{dev.Port}", idle: TimeSpan.FromDays(365), lifetime: TimeSpan.FromDays(365));
        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var server = app.RunAsync(port, cts.Token);
        try
        {
            await WaitUntilUp(port);
            using var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol("vite-hmr");
            socket.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);
            var buffer = new byte[64];
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, received.Count));
            await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.Equal("ping", await dev.Received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            // Still open a moment later: neither limit fired.
            await Task.Delay(300);
            Assert.Equal(WebSocketState.Open, socket.State);
        }
        finally
        {
            await cts.CancelAsync();
            await server;
        }
    }

    [Fact]
    public async Task AnIdleHmrSocketIsClosed()
    {
        await using var dev = new FakeDevServer();
        await using var app = App($"http://127.0.0.1:{dev.Port}", idle: TimeSpan.FromMilliseconds(500));
        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var server = app.RunAsync(port, cts.Token);
        try
        {
            await WaitUntilUp(port);
            using var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol("vite-hmr");
            socket.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);
            var buffer = new byte[64];
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, received.Count));

            // Nothing more either way: the proxy drops the connection after the idle timeout.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var closed = await Record.ExceptionAsync(async () =>
            {
                var next = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(WebSocketMessageType.Close, next.MessageType);
            });
            Assert.True(closed is null or WebSocketException, closed?.ToString());
            Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(15));
        }
        finally
        {
            await cts.CancelAsync();
            await server;
        }
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("development", true)]
    [InlineData("staging", false)]
    [InlineData("testing", false)]
    [InlineData("production", false)]
    [InlineData(null, false)]
    public void TheHmrProxyExistsOnlyInLocalOrDevelopment(string? environment, bool registered)
    {
        var services = new ServiceCollection();
        if (environment is not null)
            services.AddSingleton(new ApplicationEnvironment(environment));
        services.AddVite(new ViteOptions { PublicPath = _public, DevServerUrl = "http://127.0.0.1:5173" });
        using var provider = services.BuildServiceProvider();
        Assert.Equal(registered, provider.GetService<ViteHmrProxy>() is not null);
    }

    [Fact]
    public void NeitherViteProxyExistsInProduction()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("production"));
        services.AddVite(new ViteOptions { PublicPath = _public, DevServerUrl = "http://127.0.0.1:5173" });
        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<ViteHmrProxy>());
        Assert.IsNotType<ViteDevProxy>(provider.GetRequiredService<IUnmatchedRequestHandler>());

        var local = new ServiceCollection();
        local.AddSingleton(new ApplicationEnvironment("local"));
        local.AddVite(new ViteOptions { PublicPath = _public, DevServerUrl = "http://127.0.0.1:5173" });
        using var development = local.BuildServiceProvider();
        Assert.NotNull(development.GetService<ViteHmrProxy>());
        Assert.IsType<ViteDevProxy>(development.GetRequiredService<IUnmatchedRequestHandler>());
    }

    [Fact]
    public void OnlyViteProtocolsAreHmrRequests()
    {
        static Microsoft.AspNetCore.Http.HttpRequest Upgrade(string method, string? protocol)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Headers.Upgrade = "websocket";
            if (protocol is not null)
                context.Request.Headers.SecWebSocketProtocol = protocol;
            return context.Request;
        }

        Assert.True(ViteHmrProxy.IsHmrRequest(Upgrade("GET", "vite-hmr")));
        Assert.True(ViteHmrProxy.IsHmrRequest(Upgrade("GET", "other, vite-ping")));
        Assert.False(ViteHmrProxy.IsHmrRequest(Upgrade("GET", "pusher")));
        Assert.False(ViteHmrProxy.IsHmrRequest(Upgrade("GET", null)));
        Assert.False(ViteHmrProxy.IsHmrRequest(Upgrade("POST", "vite-hmr")));
    }
}
