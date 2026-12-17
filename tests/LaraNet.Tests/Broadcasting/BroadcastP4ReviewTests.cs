using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// The P4 review's probes: the send queue under racing writers, completion and closes; the HTTP API's signature
/// check against the previous implementation and a published Pusher signature; the body read before the request is
/// authenticated; the websocket route split out of the router; zero-byte reads with control frames between
/// fragments; and the per-thread JSON builder.
/// </summary>
public sealed partial class BroadcastP4ReviewTests
{
    // ---- SendQueue

    [Fact]
    public async Task SendQueue_loses_no_wakeup_and_no_frame_when_writers_race_completion()
    {
        const int Iterations = 2_000;
        const int Writers = 3;
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var queue = new SendQueue();
            var accepted = new List<byte[]>[Writers];
            using var start = new Barrier(Writers + 1);
            var reader = Task.Run(async () =>
            {
                var got = new List<byte[]>();
                while (await queue.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (queue.TryRead(out var frame))
                        got.Add(frame);
                }
                return got;
            });
            var writers = Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
            {
                var mine = accepted[w] = [];
                start.SignalAndWait();
                for (var i = 0; i < 200; i++)
                {
                    var frame = new byte[] { (byte)w, (byte)i };
                    if (!queue.TryWrite(frame))
                        break;
                    mine.Add(frame);
                    if ((i & 15) == 0)
                        Thread.Yield();
                }
            })).ToArray();
            var spins = iteration % 64 * 50;
            start.SignalAndWait();
            Thread.SpinWait(spins);
            queue.TryComplete();
            await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(10));
            // A lost wakeup leaves the reader waiting forever on a completed queue.
            var got = await reader.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(accepted.Sum(a => a.Count), got.Count);
            Assert.Equal(got.Count, got.Distinct(ReferenceEqualityComparer.Instance).Count());
            for (var w = 0; w < Writers; w++)
                Assert.Equal(accepted[w], got.Where(f => f[0] == w).ToList());
            Assert.False(queue.TryWrite([9]));
            Assert.Equal(0, queue.Count);
        }
    }

    [Fact]
    public async Task Concurrent_publishers_reach_every_live_subscriber_in_order_while_others_close_at_random()
    {
        const int Publishers = 4;
        const int PerPublisher = 1_500;
        const int Subscribers = 24;
        var logger = new ErrorLogger();
        var options = new BroadcastServerOptions();
        options.Apps.Add(new BroadcastApplication
        {
            Id = TestBroadcastServer.AppId,
            Key = TestBroadcastServer.Key,
            Secret = TestBroadcastServer.Secret,
            MaxSendQueueBytes = 256 * 1024 * 1024,
            MaxSendQueueMessages = 1_000_000,
        });
        await using var host = new BroadcastServerHost(new BroadcastServer(options, null, logger));
        await host.StartAsync(0, IPAddress.Loopback);
        var server = host.Server;
        var app = server.FindAppById(TestBroadcastServer.AppId)!;

        // Subscribers 0-7 stay; 8-13 are closed by the server (close handshake), 14-18 aborted by it, 19-23 drop
        // their own socket.
        var subscribers = new List<StressSubscriber>();
        for (var i = 0; i < Subscribers; i++)
            subscribers.Add(await StressSubscriber.ConnectAsync(host.Port, "stress"));
        var connections = server.LocalConnections(TestBroadcastServer.AppId).ToDictionary(c => c.Id);

        var random = new Random(4);
        var closeAt = Enumerable.Range(0, Subscribers).Select(_ => random.Next(50, PerPublisher - 50)).ToArray();
        var progress = 0;
        using var go = new ManualResetEventSlim();
        var publishers = Enumerable.Range(0, Publishers).Select(p => Task.Factory.StartNew(() =>
        {
            go.Wait();
            for (var s = 0; s < PerPublisher; s++)
            {
                server.DispatchLocally(app, BroadcastServer.Obj(("event", "tick"), ("data", $"{p},{s}"), ("channel", "stress")), null);
                if (p == 0)
                    Volatile.Write(ref progress, s);
                if ((s & 63) == 0)
                    Thread.Sleep(1);
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        var closer = Task.Run(async () =>
        {
            go.Wait();
            var pending = Enumerable.Range(8, Subscribers - 8).ToList();
            while (pending.Count > 0)
            {
                // Once the publishers are done (a slow machine), the rest are closed at once.
                var now = publishers.All(t => t.IsCompleted) ? int.MaxValue : Volatile.Read(ref progress);
                foreach (var i in pending.Where(i => closeAt[i] <= now).ToList())
                {
                    pending.Remove(i);
                    var connection = connections[subscribers[i].SocketId];
                    if (i < 14)
                        connection.Close(4009);
                    else if (i < 19)
                        connection.Abort();
                    else
                        await subscribers[i].DisposeAsync();
                }
                await Task.Delay(1);
            }
        });
        go.Set();
        await Task.WhenAll(publishers).WaitAsync(TimeSpan.FromSeconds(60));
        await closer.WaitAsync(TimeSpan.FromSeconds(60));

        for (var i = 0; i < 8; i++)
        {
            var subscriber = subscribers[i];
            await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => subscriber.Count >= Publishers * PerPublisher);
            var events = subscriber.Snapshot();
            Assert.Equal(Publishers * PerPublisher, events.Count);
            for (var p = 0; p < Publishers; p++)
                Assert.Equal(Enumerable.Range(0, PerPublisher), events.Where(e => e.Publisher == p).Select(e => e.Seq));
            Assert.False(subscriber.Closed);
        }
        for (var i = 8; i < 19; i++)
        {
            var subscriber = subscribers[i];
            // The server closed it: it reads up to the end of the stream.
            var deadline = Environment.TickCount64 + 30_000;
            while (!subscriber.Ended && Environment.TickCount64 < deadline)
                await Task.Delay(20);
            Assert.True(subscriber.Ended, $"subscriber {i} (server {(i < 14 ? "close" : "abort")}) did not end: close code {subscriber.CloseCode}, {subscriber.Count} events, connection open {connections[subscriber.SocketId].IsOpen}, {connections[subscriber.SocketId].QueuedBytes} B queued");
            var events = subscriber.Snapshot();
            for (var p = 0; p < Publishers; p++)
            {
                // What it got before the close is each publisher's events from the first, with no gap.
                var seqs = events.Where(e => e.Publisher == p).Select(e => e.Seq).ToList();
                Assert.Equal(Enumerable.Range(0, seqs.Count), seqs);
            }
            if (i < 14)
            {
                Assert.Equal(4009, subscriber.CloseCode);
                Assert.Equal(0, subscriber.FramesAfterClose);
            }
        }

        foreach (var subscriber in subscribers)
            await subscriber.DisposeAsync();
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => !server.LocalConnections(TestBroadcastServer.AppId).Any()
            && server.ChannelsOf(TestBroadcastServer.AppId).IsEmpty);
        // Every frame left the queue's accounting, including one whose write failed when the socket went away.
        Assert.All(connections.Values, c => Assert.Equal(0, c.QueuedBytes));
        Assert.Empty(logger.Errors);
    }

    // ---- the HTTP API's signature

    [Fact]
    public void Request_signature_check_gives_the_previous_implementations_answer()
    {
        var random = new Random(12);
        string[] pieces = ["a", "Z", "0", "_", "-", ".", "&", "=", "%", "+", " ", "/", "?", "é", "ß", "é", "😀", "\ud800", "\0", "\n", "AUTH_KEY", "auth_key"];
        string Text(int max)
        {
            var builder = new StringBuilder();
            for (var i = random.Next(max + 1); i > 0; i--)
                builder.Append(pieces[random.Next(pieces.Length)]);
            return builder.ToString();
        }

        var checkedCount = 0;
        for (var round = 0; round < 3_000; round++)
        {
            var secret = random.Next(4) == 0 ? Text(6) : "secret-" + round.ToString(CultureInfo.InvariantCulture);
            var method = random.Next(2) == 0 ? "POST" : "GET";
            var path = "/apps/" + Text(3) + "/events";
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = random.Next(7); i > 0; i--)
                query[Text(4)] = Text(8);
            var parameters = query.ToList();

            var expected = BroadcastSignatures.HmacSha256Hex(secret, BroadcastSignatures.StringToSign(method, path, parameters));
            string[] candidates =
            [
                expected,
                expected.ToUpperInvariant(),
                expected[..^1],
                expected + "0",
                expected[..^1] + (expected[^1] == '0' ? '1' : '0'),
                string.Empty,
                expected[..^1] + "٠",
                expected + "\ud800",
                "０" + expected[1..],
                BroadcastSignatures.HmacSha256Hex(secret + "x", BroadcastSignatures.StringToSign(method, path, parameters)),
                Text(70),
            ];
            foreach (var given in candidates)
            {
                // The comparison the server made before P4.
                var before = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.UTF8.GetBytes(given));
                var shuffled = parameters.OrderBy(_ => random.Next()).ToList();
                Assert.Equal(before, BroadcastSignatures.RequestSignatureMatches(secret, method, path, shuffled, given));
                checkedCount++;
            }
        }
        Assert.Equal(3_000 * 11, checkedCount);
    }

    [Fact]
    public void Request_signature_check_accepts_the_published_pusher_example()
    {
        // Pusher's HTTP API reference, "Generating authentication signatures".
        var body = """{"name":"foo","channels":["project-3"],"data":"{\"some\":\"data\"}"}"""u8;
        Assert.Equal("ec365a775a4cd0599faeb73354201b6f", BroadcastSignatures.Md5Hex(body));
        List<KeyValuePair<string, string>> parameters =
        [
            new("auth_key", "278d425bdf160c739803"),
            new("auth_timestamp", "1353088179"),
            new("auth_version", "1.0"),
            new("body_md5", "ec365a775a4cd0599faeb73354201b6f"),
        ];
        const string Signature = "da454824c97ba181a32ccc17a72625ba02771f50b50e1e7430e47a1f3f457e6c";
        Assert.True(BroadcastSignatures.RequestSignatureMatches("7ad3773142a6692b25b8", "POST", "/apps/3/events", [.. parameters], Signature));
        Assert.False(BroadcastSignatures.RequestSignatureMatches("7ad3773142a6692b25b9", "POST", "/apps/3/events", [.. parameters], Signature));
        Assert.False(BroadcastSignatures.RequestSignatureMatches("7ad3773142a6692b25b8", "POST", "/apps/3/events", [.. parameters], Signature.ToUpperInvariant()));
        Assert.False(BroadcastSignatures.RequestSignatureMatches("7ad3773142a6692b25b8", "POST", "/apps/4/events", [.. parameters], Signature));
    }

    [Fact]
    public async Task The_http_api_rejects_every_tampered_request()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        const string Body = """{"name":"Tick","channel":"t","data":"{}"}""";
        var path = $"/apps/{TestBroadcastServer.AppId}/events";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        async Task<HttpStatusCode> SendAsync(Func<List<KeyValuePair<string, string>>, List<KeyValuePair<string, string>>> tamper, string body = Body, string? signedBody = null, long? timestamp = null, string secret = TestBroadcastServer.Secret)
        {
            var parameters = tamper(BroadcastSignatures.SignRequest(TestBroadcastServer.Key, secret, "POST", path,
                Encoding.UTF8.GetBytes(signedBody ?? body), timestamp ?? now));
            var query = string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
            using var http = new HttpClient { BaseAddress = server.HttpBase };
            using var response = await http.PostAsync(path + "?" + query, new StringContent(body, Encoding.UTF8, "application/json"));
            return response.StatusCode;
        }
        static List<KeyValuePair<string, string>> Same(List<KeyValuePair<string, string>> p) => p;
        static List<KeyValuePair<string, string>> Replace(List<KeyValuePair<string, string>> p, string key, string value)
            => [.. p.Select(kv => kv.Key == key ? new KeyValuePair<string, string>(key, value) : kv)];

        Assert.Equal(HttpStatusCode.OK, await SendAsync(Same));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Same, secret: "wrong-secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Same, body: Body.Replace("Tick", "Tock", StringComparison.Ordinal), signedBody: Body));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Same, timestamp: now - 700));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Same, timestamp: now + 700));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => Replace(p, "auth_signature", p.Single(kv => kv.Key == "auth_signature").Value.ToUpperInvariant())));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => Replace(p, "auth_signature", p.Single(kv => kv.Key == "auth_signature").Value + "0")));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => [.. p.Where(kv => kv.Key != "auth_signature")]));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => Replace(p, "auth_key", "other-key")));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => Replace(p, "auth_version", "2.0")));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => [.. p, new("extra", "1")]));
        // A parameter given twice: the last one counts (PHP's parse_str), so a second auth_key changes what is signed.
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(p => [.. p, new("auth_key", "other-key")]));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(p => [new("auth_signature", new string('0', 64)), .. p]));
    }

    [Fact]
    public async Task A_claimed_content_length_is_not_allocated_before_the_body_arrives()
    {
        // The client's Content-Length comes before any authentication: memory must follow the bytes really sent,
        // not the claim (the limit can be configured high).
        var options = new BroadcastServerOptions { MaxRequestSize = 100_000_000 };
        options.Apps.Add(new BroadcastApplication { Id = TestBroadcastServer.AppId, Key = TestBroadcastServer.Key, Secret = TestBroadcastServer.Secret });
        var server = new BroadcastServer(options);
        try
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = $"/apps/{TestBroadcastServer.AppId}/events";
            context.Request.ContentLength = 50_000_000;
            context.Request.Body = new MemoryStream("{}"u8.ToArray());
            context.Response.Body = new MemoryStream();

            var before = GC.GetAllocatedBytesForCurrentThread();
            var handled = server.HandleHttpAsync(context);
            // Everything completes synchronously over in-memory streams, so the allocation is this thread's.
            Assert.True(handled.IsCompleted);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(await handled);
            Assert.Equal(401, context.Response.StatusCode);
            Assert.True(allocated < 1_000_000, $"allocated {allocated:N0} B for a 2-byte body that claimed 50 MB");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_small_body_shorter_than_its_content_length_is_read_as_sent()
    {
        var options = new BroadcastServerOptions();
        options.Apps.Add(new BroadcastApplication { Id = TestBroadcastServer.AppId, Key = TestBroadcastServer.Key, Secret = TestBroadcastServer.Secret });
        var server = new BroadcastServer(options);
        try
        {
            // Signed for the two bytes really sent; the header claims more (a host that does not enforce it).
            var parameters = BroadcastSignatures.SignRequest(TestBroadcastServer.Key, TestBroadcastServer.Secret, "POST",
                $"/apps/{TestBroadcastServer.AppId}/events", "{}"u8, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = $"/apps/{TestBroadcastServer.AppId}/events";
            context.Request.QueryString = new QueryString("?" + string.Join('&', parameters.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value))));
            context.Request.ContentLength = 100;
            context.Request.Body = new MemoryStream("{}"u8.ToArray());
            context.Response.Body = new MemoryStream();

            Assert.True(await server.HandleHttpAsync(context));
            // The body was read whole and verified; the event itself is invalid (no name).
            Assert.NotEqual(401, context.Response.StatusCode);
            Assert.NotEqual(500, context.Response.StatusCode);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ---- the websocket route

    [Theory]
    [InlineData("", "GET", "/app/test-key", "101")]
    [InlineData("", "POST", "/app/test-key", "405 GET")]
    [InlineData("", "PUT", "/app/test-key?protocol=7", "405 GET")]
    [InlineData("", "GET", "/app/", "404")]
    [InlineData("", "GET", "/app/test-key/", "404")]
    [InlineData("", "GET", "/App/test-key", "404")]
    [InlineData("", "GET", "/app/unknown-key", "101 4001")]
    [InlineData("", "GET", "/app/test%2Dkey", "101")]
    [InlineData("/ws", "GET", "/ws/app/test-key", "101")]
    [InlineData("/ws", "GET", "/app/test-key", "404")]
    [InlineData("/ws", "GET", "/wsapp/test-key", "404")]
    [InlineData("/ws", "POST", "/ws/app/test-key", "405 GET")]
    public async Task The_websocket_route_answers_as_before(string prefix, string method, string target, string expected)
    {
        await using var server = await TestBroadcastServer.StartAsync(options: o => o.Path = prefix);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = tcp.GetStream();
        var request = $"{method} {target} HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nContent-Length: 0\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var head = await ReadHeadAsync(stream);
        var status = head.Split(' ', 3)[1];
        var actual = status;
        if (status == "405")
            actual += " " + AllowHeader().Match(head).Groups[1].Value.Trim();
        if (status == "101")
        {
            var socket = new RawFrames(stream);
            var (_, payload) = await socket.ReadFrameAsync();
            var text = Encoding.UTF8.GetString(payload);
            if (text.Contains("Application does not exist", StringComparison.Ordinal))
                actual += " 4001";
            else
                Assert.Contains("connection_established", text);
        }
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task A_plain_get_on_the_websocket_path_gets_the_same_answer_as_before()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        using var http = new HttpClient { BaseAddress = server.HttpBase };
        using var response = await http.GetAsync("/app/test-key");
        // Not an upgrade: Reverb hands it to its websocket controller, which fails (a 500), and so did the router
        // before P4.
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("Internal server error.", await response.Content.ReadAsStringAsync());
    }

    // ---- zero-byte reads

    [Fact]
    public async Task Control_frames_between_fragments_trickled_byte_by_byte_are_handled()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var raw = await RawSocket.ConnectAsync(server.Port, TestBroadcastServer.Key);
        var (_, established) = await raw.ReadFrameAsync();
        Assert.Contains("connection_established", Encoding.UTF8.GetString(established));

        var message = """{"event":"pusher:subscribe","data":{"channel":"trickle"}}"""u8.ToArray();
        var bytes = new List<byte>();
        bytes.AddRange(Masked(0x01, message[..10]));        // text, not final
        bytes.AddRange(Masked(0x89, "p1"u8.ToArray()));     // ping
        bytes.AddRange(Masked(0x00, message[10..30]));      // continuation
        bytes.AddRange(Masked(0x8A, []));                   // pong
        bytes.AddRange(Masked(0x89, "p2"u8.ToArray()));     // ping
        bytes.AddRange(Masked(0x80, message[30..]));        // continuation, final
        foreach (var b in bytes)
        {
            await raw.WriteRawAsync(new[] { b });
            await Task.Delay(2);
        }
        var (op1, pong1) = await raw.ReadFrameAsync();
        var (op2, pong2) = await raw.ReadFrameAsync();
        var (op3, succeeded) = await raw.ReadFrameAsync();
        Assert.Equal((0xA, "p1"), (op1, Encoding.UTF8.GetString(pong1)));
        Assert.Equal((0xA, "p2"), (op2, Encoding.UTF8.GetString(pong2)));
        Assert.Equal(1, op3);
        Assert.Contains("subscription_succeeded", Encoding.UTF8.GetString(succeeded));

        // A large message in many writes, after an idle pause.
        await Task.Delay(200);
        var data = new string('x', 9_000);
        var big = Encoding.UTF8.GetBytes($$$"""{"event":"pusher:ping","data":{"x":"{{{data}}}"}}""");
        var frame = Masked(0x81, big);
        for (var offset = 0; offset < frame.Length; offset += 700)
            await raw.WriteRawAsync(frame.AsMemory(offset, Math.Min(700, frame.Length - offset)));
        // The pong proves the whole message was assembled and parsed.
        var (op4, pong) = await raw.ReadFrameAsync();
        Assert.Equal(1, op4);
        Assert.Contains("pusher:pong", Encoding.UTF8.GetString(pong));
    }

    // ---- the per-thread JSON builder

    [Fact]
    public async Task The_json_builder_is_per_thread_and_never_keeps_a_large_one()
    {
        var field = typeof(PhpJson).GetField("t_builder", BindingFlags.NonPublic | BindingFlags.Static)!;
        await Task.Run(() =>
        {
            Assert.Equal("\"" + new string('a', 100_000) + "\"", PhpJson.Encode(new string('a', 100_000)));
            Assert.True(field.GetValue(null) is not StringBuilder { Capacity: > 4096 });
            Assert.Equal("\"b\"", PhpJson.Encode("b"));
            Assert.True(field.GetValue(null) is StringBuilder { Capacity: <= 4096 });
        });

        var failures = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 20_000; i++)
            {
                var value = BroadcastServer.Obj(("t", (long)t), ("i", (long)i), ("s", new string((char)('a' + t), i % 300)));
                var expected = $$"""{"t":{{t}},"i":{{i}},"s":"{{new string((char)('a' + t), i % 300)}}"}""";
                if (PhpJson.Encode(value) != expected)
                    Interlocked.Increment(ref failures);
            }
        })));
        Assert.Equal(0, failures);
    }

    // ---- helpers

    [GeneratedRegex(@"\r\nAllow: ([^\r]*)", RegexOptions.IgnoreCase)]
    private static partial Regex AllowHeader();

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, timeout.Token) == 0)
                break;
            head.Append((char)one[0]);
        }
        return head.ToString();
    }

    private static byte[] Masked(int first, byte[] payload)
    {
        byte[] key = [3, 1, 4, 1];
        var frame = new List<byte> { (byte)first };
        if (payload.Length < 126)
            frame.Add((byte)(0x80 | payload.Length));
        else
        {
            frame.Add(0x80 | 126);
            frame.Add((byte)(payload.Length >> 8));
            frame.Add((byte)payload.Length);
        }
        frame.AddRange(key);
        for (var i = 0; i < payload.Length; i++)
            frame.Add((byte)(payload[i] ^ key[i % 4]));
        return [.. frame];
    }

    private sealed class RawFrames(Stream stream)
    {
        public async Task<(int Opcode, byte[] Payload)> ReadFrameAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var header = new byte[2];
            await stream.ReadExactlyAsync(header, timeout.Token);
            long length = header[1] & 0x7f;
            if (length == 126)
            {
                var ext = new byte[2];
                await stream.ReadExactlyAsync(ext, timeout.Token);
                length = ext[0] << 8 | ext[1];
            }
            var payload = new byte[length];
            await stream.ReadExactlyAsync(payload, timeout.Token);
            return (header[0] & 0x0f, payload);
        }
    }

    private sealed class ErrorLogger : ILogger
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Enqueue(formatter(state, exception) + ": " + exception);
        }
    }

    /// <summary>A subscriber on a raw socket that records every event's publisher and sequence, and the close.</summary>
    private sealed partial class StressSubscriber : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpClient _tcp;
        private readonly Stream _stream;
        private readonly List<(int Publisher, int Seq)> _events = [];
        private readonly Task _pump;
        private int _closeCode = -1;
        private int _afterClose;
        private volatile bool _ended;

        private StressSubscriber(System.Net.Sockets.TcpClient tcp, string socketId)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
            SocketId = socketId;
            _pump = Task.Run(PumpAsync);
        }

        public string SocketId { get; }

        public int Count
        {
            get
            {
                lock (_events)
                    return _events.Count;
            }
        }

        public bool Ended => _ended;

        public bool Closed => Volatile.Read(ref _closeCode) >= 0 || _ended;

        public int CloseCode => Volatile.Read(ref _closeCode);

        public int FramesAfterClose => Volatile.Read(ref _afterClose);

        public List<(int Publisher, int Seq)> Snapshot()
        {
            lock (_events)
                return [.. _events];
        }

        public static async Task<StressSubscriber> ConnectAsync(int port, string channel)
        {
            var tcp = new System.Net.Sockets.TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /app/{TestBroadcastServer.Key}?protocol=7 HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n"));
            Assert.StartsWith("HTTP/1.1 101", await ReadHeadAsync(stream));
            var frames = new RawFrames(stream);
            var (_, established) = await frames.ReadFrameAsync();
            var socketId = SocketIdPattern().Match(Encoding.UTF8.GetString(established)).Groups[1].Value;
            await stream.WriteAsync(Masked(0x81, Encoding.UTF8.GetBytes($$$"""{"event":"pusher:subscribe","data":{"channel":"{{{channel}}}"}}""")));
            var (_, succeeded) = await frames.ReadFrameAsync();
            Assert.Contains("subscription_succeeded", Encoding.UTF8.GetString(succeeded));
            return new StressSubscriber(tcp, socketId);
        }

        private async Task PumpAsync()
        {
            var header = new byte[2];
            var ext = new byte[8];
            var payload = new byte[256];
            try
            {
                while (true)
                {
                    await _stream.ReadExactlyAsync(header);
                    var length = header[1] & 0x7f;
                    if (length == 126)
                    {
                        await _stream.ReadExactlyAsync(ext.AsMemory(0, 2));
                        length = ext[0] << 8 | ext[1];
                    }
                    if (payload.Length < length)
                        payload = new byte[length];
                    await _stream.ReadExactlyAsync(payload.AsMemory(0, length));
                    var opcode = header[0] & 0x0f;
                    if (Volatile.Read(ref _closeCode) >= 0)
                    {
                        Interlocked.Increment(ref _afterClose);
                        continue;
                    }
                    if (opcode == 8)
                    {
                        Volatile.Write(ref _closeCode, length >= 2 ? payload[0] << 8 | payload[1] : 1005);
                        // Answer the close handshake as a client does, so the server ends the connection now.
                        await _stream.WriteAsync(Masked(0x88, payload[..Math.Min(length, 2)]));
                        continue;
                    }
                    var match = EventPattern().Match(Encoding.UTF8.GetString(payload, 0, length));
                    if (!match.Success)
                        continue; // a ping, or the error before an over-capacity close
                    lock (_events)
                        _events.Add((int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)));
                }
            }
            catch (Exception error) when (error is IOException or EndOfStreamException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
            }
            finally
            {
                _ended = true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _tcp.Dispose();
            try
            {
                await _pump;
            }
            catch
            {
            }
        }

        [GeneratedRegex("\"socket_id\\\\\":\\\\\"([0-9.]+)")]
        private static partial Regex SocketIdPattern();

        [GeneratedRegex("\"data\":\"(\\d+),(\\d+)\"")]
        private static partial Regex EventPattern();
    }
}
