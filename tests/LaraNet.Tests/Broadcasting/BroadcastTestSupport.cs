using Xunit;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;

namespace LaraNet.Tests.Broadcasting;

/// <summary>A standalone broadcast server on a free port, for one test.</summary>
public sealed class TestBroadcastServer : IAsyncDisposable
{
    public const string AppId = "1001";
    public const string Key = "test-key";
    public const string Secret = "test-secret";

    private TestBroadcastServer(BroadcastServerHost host) => Host = host;

    public BroadcastServerHost Host { get; }
    public BroadcastServer Server => Host.Server;
    public int Port => Host.Port;
    public Uri SocketUri => new($"ws://127.0.0.1:{Port}/app/{Key}?protocol=7&client=js&version=8.6.0&flash=false");
    public Uri HttpBase => new($"http://127.0.0.1:{Port}");

    public static async Task<TestBroadcastServer> StartAsync(
        Func<BroadcastApplication, BroadcastApplication>? configure = null,
        Action<BroadcastServerOptions>? options = null,
        IBroadcastScaling? scaling = null)
    {
        var app = new BroadcastApplication { Id = AppId, Key = Key, Secret = Secret };
        app = configure?.Invoke(app) ?? app;
        var serverOptions = new BroadcastServerOptions();
        serverOptions.Apps.Add(app);
        options?.Invoke(serverOptions);
        var host = new BroadcastServerHost(new BroadcastServer(serverOptions, scaling));
        await host.StartAsync(0, IPAddress.Loopback);
        return new TestBroadcastServer(host);
    }

    public async Task<PusherTestClient> ConnectAsync(string? origin = null)
    {
        var client = await PusherTestClient.ConnectAsync(SocketUri, origin);
        return client;
    }

    /// <summary>A signed HTTP API request, as pusher-php-server sends it.</summary>
    public async Task<HttpResponseMessage> ApiAsync(HttpMethod method, string path, string? body = null, IEnumerable<KeyValuePair<string, string>>? extra = null, string? secret = null, long? timestamp = null)
    {
        using var http = new HttpClient { BaseAddress = HttpBase };
        var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var parameters = BroadcastSignatures.SignRequest(Key, secret ?? Secret, method.Method, path, bytes,
            timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), extra);
        var query = string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        var request = new HttpRequestMessage(method, path + "?" + query);
        if (body is not null)
            request.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
        return await http.SendAsync(request);
    }

    public Task<HttpResponseMessage> TriggerAsync(string channel, string name, string data, string? socketId = null)
    {
        var body = new JsonObject { ["name"] = name, ["data"] = data, ["channel"] = channel };
        if (socketId is not null)
            body["socket_id"] = socketId;
        return ApiAsync(HttpMethod.Post, $"/apps/{AppId}/events", body.ToJsonString());
    }

    public string Auth(string socketId, string channel, string? channelData = null)
        => BroadcastSignatures.ChannelAuth(Key, Secret, socketId, channel, channelData);

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

/// <summary>
/// A minimal Pusher protocol client over ClientWebSocket. A background pump reads every message into a queue, so
/// waiting for "nothing" never cancels a receive (which would abort the socket).
/// </summary>
public sealed class PusherTestClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly System.Threading.Channels.Channel<string> _messages = System.Threading.Channels.Channel.CreateUnbounded<string>();
    private int _closeCode = -1;

    private PusherTestClient(ClientWebSocket socket)
    {
        _socket = socket;
        _ = PumpAsync();
    }

    public ClientWebSocket Socket => _socket;
    public string SocketId { get; private set; } = string.Empty;
    public JsonObject? Established { get; private set; }

    public static async Task<PusherTestClient> ConnectAsync(Uri uri, string? origin = null, bool expectEstablished = true)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        if (origin is not null)
            socket.Options.SetRequestHeader("Origin", origin);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(uri, timeout.Token);
        var client = new PusherTestClient(socket);
        if (expectEstablished)
        {
            var first = await client.ReceiveAsync();
            Assert.Equal("pusher:connection_established", (string?)first["event"]);
            client.Established = first;
            client.SocketId = (string)JsonNode.Parse((string)first["data"]!)!["socket_id"]!;
        }
        return client;
    }

    private async Task PumpAsync()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _closeCode = _socket.CloseStatus is { } s ? (int)s : 0;
                    break;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;
                _messages.Writer.TryWrite(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (Exception)
        {
            _closeCode = _closeCode < 0 ? 1006 : _closeCode;
        }
        finally
        {
            _messages.Writer.TryComplete();
        }
    }

    public async Task SendAsync(string text)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token);
    }

    public Task SendAsync(JsonObject message) => SendAsync(message.ToJsonString());

    public Task SubscribeAsync(string channel, string? auth = null, string? channelData = null)
    {
        var data = new JsonObject { ["channel"] = channel };
        if (auth is not null)
            data["auth"] = auth;
        if (channelData is not null)
            data["channel_data"] = channelData;
        return SendAsync(new JsonObject { ["event"] = "pusher:subscribe", ["data"] = data });
    }

    /// <summary>The next text message, raw; a closed socket throws <see cref="WebSocketClosedException"/>.</summary>
    public async Task<string> ReceiveTextAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            if (await _messages.Reader.WaitToReadAsync(cts.Token) && _messages.Reader.TryRead(out var text))
                return text;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException("No message within the timeout.");
        }
        throw new WebSocketClosedException(_closeCode);
    }

    public async Task<JsonObject> ReceiveAsync(TimeSpan? timeout = null)
        => (JsonObject)JsonNode.Parse(await ReceiveTextAsync(timeout))!;

    /// <summary>Waits for the server's close frame (skipping messages before it) and returns its code.</summary>
    public async Task<int> ReceiveCloseAsync(TimeSpan? timeout = null)
    {
        try
        {
            while (true)
                await ReceiveTextAsync(timeout);
        }
        catch (WebSocketClosedException closed)
        {
            return closed.Code;
        }
    }

    /// <summary>True when no message arrives within <paramref name="wait"/>.</summary>
    public async Task<bool> NothingWithinAsync(TimeSpan wait)
    {
        try
        {
            await ReceiveTextAsync(wait);
            return false;
        }
        catch (TimeoutException)
        {
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch
        {
        }
        _socket.Dispose();
    }
}

public sealed class WebSocketClosedException(int code) : Exception($"closed {code}")
{
    public int Code { get; } = code;
}
