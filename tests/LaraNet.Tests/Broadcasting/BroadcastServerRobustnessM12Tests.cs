using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>A clock tests move by hand (the server reads seconds from it for activity and rate limits).</summary>
public sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class BroadcastServerRobustnessM12Tests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task Protocol_messages_match_the_recorded_reverb_frames()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var client = await server.ConnectAsync();
        await client.SendAsync("""{"event":"pusher:ping","data":{}}""");
        Assert.Equal("""{"event":"pusher:pong"}""", await client.ReceiveTextAsync());
        await client.SendAsync("not json");
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4200,\"message\":\"Invalid message format\"}"}""", await client.ReceiveTextAsync());
        await client.SubscribeAsync(new string('x', 165));
        Assert.Contains("\"Channel name is too long\"", (await client.ReceiveTextAsync()).Replace("\\", ""));
        await client.SubscribeAsync("private-orders");
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4009,\"message\":\"Connection is unauthorized\"}"}""", await client.ReceiveTextAsync());
        await client.SubscribeAsync("presence-room", server.Auth(client.SocketId, "presence-room"));
        Assert.Equal("""{"event":"pusher_internal:subscription_succeeded","data":"{\"presence\":{\"count\":0,\"ids\":[],\"hash\":[]}}","channel":"presence-room"}""", await client.ReceiveTextAsync());
    }

    [Fact]
    public async Task Presence_members_are_added_listed_and_removed()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var a = await server.ConnectAsync();
        await using var b = await server.ConnectAsync();
        var dataA = """{"user_id":"1","user_info":{"name":"Ada"}}""";
        var dataB = """{"user_id":2,"user_info":{"name":"Bob/é"}}""";
        await a.SubscribeAsync("presence-room", server.Auth(a.SocketId, "presence-room", dataA), dataA);
        Assert.Equal("""{"event":"pusher_internal:subscription_succeeded","data":"{\"presence\":{\"count\":1,\"ids\":[\"1\"],\"hash\":{\"1\":{\"name\":\"Ada\"}}}}","channel":"presence-room"}""", await a.ReceiveTextAsync());
        await b.SubscribeAsync("presence-room", server.Auth(b.SocketId, "presence-room", dataB), dataB);
        Assert.Equal("""{"event":"pusher_internal:member_added","data":"{\"user_id\":2,\"user_info\":{\"name\":\"Bob\\\/\\u00e9\"}}","channel":"presence-room"}""", await a.ReceiveTextAsync());
        Assert.Equal("""{"event":"pusher_internal:subscription_succeeded","data":"{\"presence\":{\"count\":2,\"ids\":[\"1\",2],\"hash\":{\"1\":{\"name\":\"Ada\"},\"2\":{\"name\":\"Bob\\\/\\u00e9\"}}}}","channel":"presence-room"}""", await b.ReceiveTextAsync());

        var users = await server.ApiAsync(HttpMethod.Get, $"/apps/{TestBroadcastServer.AppId}/channels/presence-room/users");
        Assert.Equal("""{"users":[{"id":"1"},{"id":2}]}""", await users.Content.ReadAsStringAsync());

        await b.DisposeAsync();
        Assert.Equal("""{"event":"pusher_internal:member_removed","data":"{\"user_id\":2}","channel":"presence-room"}""", await a.ReceiveTextAsync());
    }

    [Fact]
    public async Task Presence_member_limit_refuses_the_next_user_but_not_a_second_socket_of_a_member()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => Copy(app, maxPresenceMembers: 1));
        await using var a = await server.ConnectAsync();
        await using var a2 = await server.ConnectAsync();
        await using var b = await server.ConnectAsync();
        var dataA = """{"user_id":"1"}""";
        var dataB = """{"user_id":"2"}""";
        await a.SubscribeAsync("presence-room", server.Auth(a.SocketId, "presence-room", dataA), dataA);
        await a.ReceiveTextAsync();
        await a2.SubscribeAsync("presence-room", server.Auth(a2.SocketId, "presence-room", dataA), dataA);
        Assert.Contains("subscription_succeeded", await a2.ReceiveTextAsync());
        await b.SubscribeAsync("presence-room", server.Auth(b.SocketId, "presence-room", dataB), dataB);
        Assert.Equal("""{"event":"pusher:subscription_error","data":"{\"type\":\"LimitReached\",\"error\":\"Presence channel is over member quota\",\"status\":4300}","channel":"presence-room"}""", await b.ReceiveTextAsync());
        Assert.True(await a.NothingWithinAsync(Quiet), "no member_added for a second socket of the same user nor for a refused user");
    }

    [Fact]
    public async Task Client_events_reach_other_members_only()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var a = await server.ConnectAsync();
        await using var b = await server.ConnectAsync();
        await a.SubscribeAsync("private-chat", server.Auth(a.SocketId, "private-chat"));
        await a.ReceiveTextAsync();
        await b.SubscribeAsync("private-chat", server.Auth(b.SocketId, "private-chat"));
        await b.ReceiveTextAsync();
        await a.SendAsync("""{"event":"client-typing","channel":"private-chat","data":{"who":"a"}}""");
        Assert.Equal("""{"event":"client-typing","channel":"private-chat","data":{"who":"a"}}""", await b.ReceiveTextAsync());
        Assert.True(await a.NothingWithinAsync(Quiet), "the sender does not get its own client event");
        await a.SendAsync("""{"event":"client-typing","channel":"private-other","data":{}}""");
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4009,\"message\":\"The client is not a member of the specified channel.\"}"}""", await a.ReceiveTextAsync());
    }

    [Fact]
    public async Task Toothers_skips_the_socket_that_sent_the_request()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var a = await server.ConnectAsync();
        await using var b = await server.ConnectAsync();
        foreach (var c in new[] { a, b })
        {
            await c.SubscribeAsync("orders");
            await c.ReceiveTextAsync();
        }
        await server.TriggerAsync("orders", "Shipped", "{}", a.SocketId);
        Assert.Contains("Shipped", await b.ReceiveTextAsync());
        Assert.True(await a.NothingWithinAsync(Quiet));
    }

    [Fact]
    public async Task Messages_on_a_channel_arrive_in_trigger_order()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var client = await server.ConnectAsync();
        await client.SubscribeAsync("orders");
        await client.ReceiveTextAsync();
        const int count = 500;
        for (var i = 0; i < count; i++)
            await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["orders"], "Tick", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        for (var i = 0; i < count; i++)
            Assert.Equal(i.ToString(System.Globalization.CultureInfo.InvariantCulture), (string?)(await client.ReceiveAsync())["data"]);
    }

    [Fact]
    public async Task Reconnecting_client_gets_a_new_socket_and_resubscribes()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        var first = await server.ConnectAsync();
        var firstId = first.SocketId;
        await first.SubscribeAsync("orders");
        await first.ReceiveTextAsync();
        first.Socket.Abort(); // A dropped connection, as when the network goes away.
        first.Socket.Dispose();
        await WaitUntilAsync(() => !server.Server.LocalConnections(TestBroadcastServer.AppId).Any());

        await using var second = await server.ConnectAsync();
        Assert.NotEqual(firstId, second.SocketId);
        await second.SubscribeAsync("orders");
        await second.ReceiveTextAsync();
        await server.TriggerAsync("orders", "Back", "{}");
        Assert.Contains("Back", await second.ReceiveTextAsync());
    }

    [Fact]
    public async Task Slow_consumer_is_disconnected_with_4100_and_memory_stays_bounded()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => Copy(app, maxSendQueueBytes: 64 * 1024, maxSendQueueMessages: 100));
        // A raw socket that really stops reading once subscribed. PusherTestClient reads in the background into an
        // unbounded channel, so it never stops: with large kernel buffers it could keep up and never overflow the
        // queue, which made this test fail now and then under full-suite load. Never reading, the kernel's receive
        // window stays small (autotuning grows it only for a reader), so 20 MB cannot fit.
        using var raw = new ClientWebSocket();
        await raw.ConnectAsync(server.SocketUri, CancellationToken.None);
        Assert.Contains("connection_established", await ReceiveRawAsync(raw));
        await raw.SendAsync(Encoding.UTF8.GetBytes("""{"event":"pusher:subscribe","data":{"channel":"firehose"}}"""), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Contains("subscription_succeeded", await ReceiveRawAsync(raw));

        var payload = new string('x', 8 * 1024);
        for (var i = 0; i < 2500 && server.Server.Diagnostics.OverCapacityDisconnects == 0; i++)
            await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["firehose"], "Big", payload);
        Assert.Equal(1, server.Server.Diagnostics.OverCapacityDisconnects);

        // Draining what the socket buffered ends with the 4100 error and a 4100 close.
        string? last = null;
        try
        {
            while (await ReceiveRawAsync(raw) is { } message)
                last = message;
            Assert.Equal(4100, (int?)raw.CloseStatus);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException)
        {
            // The server aborts the socket if the close frame cannot be sent within the grace period.
        }
        if (last is not null && last.Contains("pusher:error", StringComparison.Ordinal))
            Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4100,\"message\":\"Over capacity\"}"}""", last);
        await WaitUntilAsync(() => !server.Server.LocalConnections(TestBroadcastServer.AppId).Any());
    }

    /// <summary>One whole text message, or null when the server closed (10 s timeout).</summary>
    private static async Task<string?> ReceiveRawAsync(ClientWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    [Fact]
    public async Task Oversized_message_closes_with_1009_before_buffering_it()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => Copy(app, maxMessageSize: 200));
        await using var client = await server.ConnectAsync();
        await client.SendAsync("{\"event\":\"pusher:ping\",\"data\":{\"pad\":\"" + new string('x', 300) + "\"}}");
        Assert.Equal(1009, await client.ReceiveCloseAsync());
    }

    [Fact]
    public async Task Invalid_utf8_closes_with_1007()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var raw = await RawSocket.ConnectAsync(server.Port, TestBroadcastServer.Key);
        await raw.ReadFrameAsync(); // connection_established
        await raw.SendFrameAsync(0x1, [0x7b, 0xff, 0xfe, 0x7d]);
        var (opcode, payload) = await raw.ReadFrameAsync();
        Assert.Equal(0x8, opcode);
        Assert.Equal(1007, payload[0] << 8 | payload[1]);
    }

    [Fact]
    public async Task Control_frames_and_protocol_errors()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var raw = await RawSocket.ConnectAsync(server.Port, TestBroadcastServer.Key);
        await raw.ReadFrameAsync();
        await raw.SendFrameAsync(0x9, "hi"u8.ToArray());
        var (opcode, payload) = await raw.ReadFrameAsync();
        Assert.Equal(0xA, opcode);
        Assert.Equal("hi", Encoding.UTF8.GetString(payload));

        // Binary messages are read as text, as Reverb does.
        await raw.SendFrameAsync(0x2, """{"event":"pusher:ping","data":{}}"""u8.ToArray());
        Assert.Equal("""{"event":"pusher:pong"}""", Encoding.UTF8.GetString((await raw.ReadFrameAsync()).Payload));

        // An unmasked client frame is a protocol error.
        await raw.SendFrameAsync(0x1, "{}"u8.ToArray(), mask: false);
        (opcode, payload) = await raw.ReadFrameAsync();
        Assert.Equal(0x8, opcode);
        Assert.Equal(1002, payload[0] << 8 | payload[1]);
    }

    [Fact]
    public async Task Inactive_connection_is_pinged_then_pruned_with_4201()
    {
        var time = new ManualTime();
        await using var server = await TestBroadcastServer.StartAsync(options: o => o.Time = time);
        await using var client = await server.ConnectAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await server.Server.RunMaintenanceAsync();
        Assert.Equal("""{"event":"pusher:ping"}""", await client.ReceiveTextAsync());
        time.Advance(TimeSpan.FromSeconds(61));
        await server.Server.RunMaintenanceAsync();
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4201,\"message\":\"Pong reply not received in time\"}"}""", await client.ReceiveTextAsync());
        Assert.Equal(4201, await client.ReceiveCloseAsync());
        Assert.Equal(1, server.Server.Diagnostics.PrunedConnections);
    }

    [Fact]
    public async Task A_pong_keeps_the_connection()
    {
        var time = new ManualTime();
        await using var server = await TestBroadcastServer.StartAsync(options: o => o.Time = time);
        await using var client = await server.ConnectAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await server.Server.RunMaintenanceAsync();
        await client.ReceiveTextAsync();
        await client.SendAsync("""{"event":"pusher:pong"}""");
        await Task.Delay(100);
        time.Advance(TimeSpan.FromSeconds(30));
        await server.Server.RunMaintenanceAsync();
        Assert.True(await client.NothingWithinAsync(Quiet));
        Assert.Equal(0, server.Server.Diagnostics.PrunedConnections);
    }

    [Fact]
    public async Task Shutdown_closes_every_socket_with_1001_and_refuses_new_ones()
    {
        var server = await TestBroadcastServer.StartAsync();
        var clients = new List<PusherTestClient>();
        for (var i = 0; i < 5; i++)
            clients.Add(await server.ConnectAsync());
        var stopping = server.Server.StopAsync();
        foreach (var client in clients)
            Assert.Equal(1001, await client.ReceiveCloseAsync());
        await stopping;
        Assert.Empty(server.Server.LocalConnections(TestBroadcastServer.AppId));
        await server.DisposeAsync();
        foreach (var client in clients)
            await client.DisposeAsync();
    }

    [Fact]
    public async Task Rate_limit_answers_4301_and_terminates_with_a_code_pusher_js_retries()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => Copy(app, rateLimiting: new RateLimiting { Enabled = true, MaxAttempts = 2, TerminateOnLimit = true }));
        await using var client = await server.ConnectAsync();
        await client.SendAsync("""{"event":"pusher:ping"}""");
        await client.SendAsync("""{"event":"pusher:ping"}""");
        await client.ReceiveTextAsync();
        await client.ReceiveTextAsync();
        await client.SendAsync("""{"event":"pusher:ping"}""");
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4301,\"message\":\"Rate limit exceeded\"}"}""", await client.ReceiveTextAsync());
        // 4100-4199 means "back off and reconnect" to pusher-js; 4300 and above would stop it reconnecting (MIN-3).
        Assert.Equal(4100, await client.ReceiveCloseAsync());
    }

    [Fact]
    public async Task Origins_quota_and_unknown_apps_are_refused_with_their_codes()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => Copy(app, allowedOrigins: ["*.allowed.test"], maxConnections: 1));
        var refused = await PusherTestClient.ConnectAsync(server.SocketUri, "http://evil.test", expectEstablished: false);
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4009,\"message\":\"Origin not allowed\"}"}""", await refused.ReceiveTextAsync());
        Assert.Equal(4009, await refused.ReceiveCloseAsync());
        await using var allowed = await server.ConnectAsync("https://app.allowed.test");
        var over = await PusherTestClient.ConnectAsync(server.SocketUri, "https://app.allowed.test", expectEstablished: false);
        Assert.Contains("4004", await over.ReceiveTextAsync());
        Assert.Equal(4004, await over.ReceiveCloseAsync());

        var unknown = await PusherTestClient.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/app/nope"), expectEstablished: false);
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4001,\"message\":\"Application does not exist\"}"}""", await unknown.ReceiveTextAsync());
        Assert.Equal(4001, await unknown.ReceiveCloseAsync());
    }

    // The differential's privateChannel[2] and origins[0] (Reverb 1.15.0 answers 4009 to both). A Reverb started without
    // its cache database answered 4200 there, because PHP deprecations were then thrown (see conformance/broadcast/run.sh).
    [Fact]
    public async Task Private_and_presence_subscribes_without_auth_are_refused_with_4009_and_the_connection_stays_usable()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var client = await server.ConnectAsync();
        const string unauthorized = """{"event":"pusher:error","data":"{\"code\":4009,\"message\":\"Connection is unauthorized\"}"}""";
        await client.SubscribeAsync("private-orders.1");
        Assert.Equal(unauthorized, await client.ReceiveTextAsync());
        await client.SubscribeAsync("private-orders.1", auth: "");
        Assert.Equal(unauthorized, await client.ReceiveTextAsync());
        await client.SubscribeAsync("presence-room");
        Assert.Equal(unauthorized, await client.ReceiveTextAsync());

        // Reverb does not close the connection after a refused subscription, and a signed one then succeeds.
        await client.SendAsync("""{"event":"pusher:ping","data":{}}""");
        Assert.Equal("""{"event":"pusher:pong"}""", await client.ReceiveTextAsync());
        await client.SubscribeAsync("private-orders.1", server.Auth(client.SocketId, "private-orders.1"));
        Assert.Equal("""{"event":"pusher_internal:subscription_succeeded","data":"{}","channel":"private-orders.1"}""", await client.ReceiveTextAsync());
    }

    [Fact]
    public async Task A_connection_without_an_origin_header_is_refused_with_4009_when_origins_are_restricted()
    {
        await using (var restricted = await TestBroadcastServer.StartAsync(app => Copy(app, allowedOrigins: ["allowed.test", "*.allowed.test"])))
        {
            var none = await PusherTestClient.ConnectAsync(restricted.SocketUri, origin: null, expectEstablished: false);
            Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4009,\"message\":\"Origin not allowed\"}"}""", await none.ReceiveTextAsync());
            // Reverb drops the TCP connection here (1006); LaraNet sends the close frame with the code (D1).
            Assert.Equal(4009, await none.ReceiveCloseAsync());
            await using var right = await restricted.ConnectAsync("http://allowed.test");
            Assert.NotNull(right.SocketId);
        }

        // With "*" (the default), the origin is not checked at all, so a client without one connects.
        await using var open = await TestBroadcastServer.StartAsync();
        await using var client = await open.ConnectAsync();
        Assert.NotNull(client.SocketId);
    }

    [Fact]
    public async Task Cache_channels_replay_the_last_event()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var a = await server.ConnectAsync();
        await a.SubscribeAsync("cache-prices");
        await a.ReceiveTextAsync();
        Assert.Equal("""{"event":"pusher:cache_miss","channel":"cache-prices"}""", await a.ReceiveTextAsync());
        await server.TriggerAsync("cache-prices", "Price", """{"p":1}""");
        await a.ReceiveTextAsync();
        await using var b = await server.ConnectAsync();
        await b.SubscribeAsync("cache-prices");
        await b.ReceiveTextAsync();
        Assert.Equal("""{"event":"Price","data":"{\"p\":1}","channel":"cache-prices"}""", await b.ReceiveTextAsync());
    }

    [Fact]
    public async Task Http_api_validates_signatures_and_payloads_like_reverb()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        var path = $"/apps/{TestBroadcastServer.AppId}/events";
        var bad = await server.ApiAsync(HttpMethod.Post, path, """{"name":"X","data":"{}","channel":"orders"}""", secret: "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal("Authentication signature invalid.", await bad.Content.ReadAsStringAsync());
        var old = await server.ApiAsync(HttpMethod.Post, path, """{"name":"X","data":"{}","channel":"orders"}""", timestamp: 1000);
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        var invalid = await server.ApiAsync(HttpMethod.Post, path, """{"data":"{}"}""");
        Assert.Equal((HttpStatusCode)422, invalid.StatusCode);
        Assert.Equal("""{"name":["The name field is required."],"channels":["The channels field is required when channel is not present."],"channel":["The channel field is required when channels is not present."]}""", await invalid.Content.ReadAsStringAsync());
        var notJson = await server.ApiAsync(HttpMethod.Post, path, "not json");
        Assert.Equal(HttpStatusCode.InternalServerError, notJson.StatusCode);
        var unknown = await server.ApiAsync(HttpMethod.Post, "/apps/9999/events", "{}");
        Assert.Equal("No matching application for ID [9999].", await unknown.Content.ReadAsStringAsync());
        var method = await server.ApiAsync(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, method.StatusCode);
        using var http = new HttpClient();
        Assert.Equal("""{"health":"OK"}""", await http.GetStringAsync(new Uri(server.HttpBase, "/up")));
    }

    [Fact]
    public async Task Http_api_reports_channels_connections_and_terminates_users()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var client = await server.ConnectAsync();
        await client.SubscribeAsync("orders");
        await client.ReceiveTextAsync();
        var data = """{"user_id":"42","user_info":{}}""";
        await client.SubscribeAsync("presence-x", server.Auth(client.SocketId, "presence-x", data), data);
        Assert.Contains("\"hash\":{\"42\":[]}", (await client.ReceiveTextAsync()).Replace("\\", ""));
        var app = TestBroadcastServer.AppId;
        Assert.Equal("""{"channels":{"orders":{},"presence-x":{}}}""", await (await server.ApiAsync(HttpMethod.Get, $"/apps/{app}/channels")).Content.ReadAsStringAsync());
        Assert.Equal("""{"occupied":true,"subscription_count":1}""", await (await server.ApiAsync(HttpMethod.Get, $"/apps/{app}/channels/orders", extra: [new("info", "subscription_count")])).Content.ReadAsStringAsync());
        Assert.Equal("""{"connections":1}""", await (await server.ApiAsync(HttpMethod.Get, $"/apps/{app}/connections")).Content.ReadAsStringAsync());
        var batch = await server.ApiAsync(HttpMethod.Post, $"/apps/{app}/batch_events", """{"batch":[{"name":"B1","data":"{}","channel":"orders"},{"name":"B2","data":"{}","channel":"orders","info":"subscription_count"}]}""");
        Assert.Equal("""{"batch":[{},{"subscription_count":1}]}""", await batch.Content.ReadAsStringAsync());
        Assert.Equal("""{"event":"B1","channel":"orders","data":"{}"}""", await client.ReceiveTextAsync());
        await client.ReceiveTextAsync();
        var terminate = await server.ApiAsync(HttpMethod.Post, $"/apps/{app}/users/42/terminate_connections", "{}");
        Assert.Equal("{}", await terminate.Content.ReadAsStringAsync());
        Assert.Equal(1000, await client.ReceiveCloseAsync());
    }

    internal static BroadcastApplication Copy(
        BroadcastApplication app,
        int? maxPresenceMembers = null,
        int? maxSendQueueBytes = null,
        int? maxSendQueueMessages = null,
        int? maxMessageSize = null,
        RateLimiting? rateLimiting = null,
        IReadOnlyList<string>? allowedOrigins = null,
        int? maxConnections = null)
        => new()
        {
            Id = app.Id,
            Key = app.Key,
            Secret = app.Secret,
            MaxPresenceMembers = maxPresenceMembers ?? app.MaxPresenceMembers,
            MaxSendQueueBytes = maxSendQueueBytes ?? app.MaxSendQueueBytes,
            MaxSendQueueMessages = maxSendQueueMessages ?? app.MaxSendQueueMessages,
            MaxMessageSize = maxMessageSize ?? app.MaxMessageSize,
            RateLimiting = rateLimiting ?? app.RateLimiting,
            AllowedOrigins = allowedOrigins ?? app.AllowedOrigins,
            MaxConnections = maxConnections ?? app.MaxConnections,
        };

    internal static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("The condition did not become true in time.");
            await Task.Delay(20);
        }
    }
}

/// <summary>A websocket client that writes and reads raw frames, for protocol-level tests.</summary>
internal sealed class RawSocket : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;

    private RawSocket(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public static async Task<RawSocket> ConnectAsync(int port, string key)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var socket = new RawSocket(tcp);
        var handshake = $"GET /app/{key}?protocol=7 HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n";
        await socket._stream.WriteAsync(Encoding.ASCII.GetBytes(handshake));
        var response = new StringBuilder();
        var one = new byte[1];
        while (!response.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await socket._stream.ReadAsync(one) == 0)
                throw new IOException("closed during handshake");
            response.Append((char)one[0]);
        }
        Assert.StartsWith("HTTP/1.1 101", response.ToString());
        return socket;
    }

    public async Task SendFrameAsync(int opcode, byte[] payload, bool mask = true)
    {
        var frame = new List<byte> { (byte)(0x80 | opcode) };
        var maskBit = mask ? 0x80 : 0;
        if (payload.Length < 126)
            frame.Add((byte)(maskBit | payload.Length));
        else
        {
            frame.Add((byte)(maskBit | 126));
            frame.Add((byte)(payload.Length >> 8));
            frame.Add((byte)payload.Length);
        }
        byte[] key = [1, 2, 3, 4];
        if (mask)
            frame.AddRange(key);
        for (var i = 0; i < payload.Length; i++)
            frame.Add(mask ? (byte)(payload[i] ^ key[i % 4]) : payload[i]);
        await _stream.WriteAsync(frame.ToArray());
    }

    public ValueTask WriteRawAsync(ReadOnlyMemory<byte> bytes) => _stream.WriteAsync(bytes);

    public async Task<(int Opcode, byte[] Payload)> ReadFrameAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var header = new byte[2];
        await _stream.ReadExactlyAsync(header, timeout.Token);
        long length = header[1] & 0x7f;
        if (length == 126)
        {
            var ext = new byte[2];
            await _stream.ReadExactlyAsync(ext, timeout.Token);
            length = ext[0] << 8 | ext[1];
        }
        else if (length == 127)
        {
            var ext = new byte[8];
            await _stream.ReadExactlyAsync(ext, timeout.Token);
            length = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(ext);
        }
        var payload = new byte[length];
        await _stream.ReadExactlyAsync(payload, timeout.Token);
        return (header[0] & 0x0f, payload);
    }

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
