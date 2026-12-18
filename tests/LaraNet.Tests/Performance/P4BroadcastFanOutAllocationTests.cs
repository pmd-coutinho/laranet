using System.Net;
using System.Net.Sockets;
using System.Text;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Tests.Broadcasting;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// P4 (M12 revise item): memory of the broadcasting server, in Release, alone in the allocation collection.
/// <list type="bullet">
/// <item>Bytes per delivery on the websocket fan-out path. The subscribers are raw sockets whose receive loops
/// allocate nothing in steady state, and each event goes straight to the server's local dispatch, so the
/// process-wide figure (<see cref="GC.GetTotalAllocatedBytes(bool)"/>) is the server's own: the frame encoding once
/// per event, the send queue and socket write once per delivery. Each event reaches every subscriber before the
/// next is sent, as in the soak (one event per connection a second), so every delivery wakes its connection's
/// writer.</item>
/// <item>Bytes per HTTP API trigger (the soak's <c>POST /apps/{id}/events</c>).</item>
/// <item>Managed bytes a settled connection keeps, and nothing kept after it closes.</item>
/// </list>
/// Each figure is the minimum of warmed-up rounds. With <c>P4_TICKS=1</c> the first two also print the types the
/// runtime's allocation sampling saw most (<c>GCAllocationTick</c>), to find what a regression allocates.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P4BroadcastFanOutAllocationTests(ITestOutputHelper output)
{
    private const int Subscribers = 64;
    private const int Warmup = 300;
    private const int Events = 300;
    private const int Rounds = 5;

    [ReleaseOnlyFact]
    public async Task Broadcast_FanOut_Allocates_Little_Per_Delivery()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        var app = server.Server.FindAppById(TestBroadcastServer.AppId)!;
        var clients = new List<RawSubscriber>(Subscribers);
        try
        {
            for (var i = 0; i < Subscribers; i++)
                clients.Add(await RawSubscriber.ConnectAsync(server.Port, "p4-fanout"));
            var payload = BroadcastServer.Obj(("event", "tick"), ("channel", "p4-fanout"), ("data", "{\"seq\":12345,\"text\":\"a broadcast of about one hundred bytes\"}"));
            var frameLength = WebSocketProtocol.TextFrame(PhpJson.Encode(BroadcastServer.Obj(
                ("event", "tick"), ("data", payload["data"]), ("channel", "p4-fanout")))).Length;

            var targets = new long[clients.Count];
            void Run(int events)
            {
                for (var e = 0; e < events; e++)
                {
                    for (var i = 0; i < clients.Count; i++)
                        targets[i] = clients[i].Received + frameLength;
                    server.Server.DispatchLocally(app, payload, null);
                    for (var i = 0; i < clients.Count; i++)
                    {
                        var spin = new SpinWait();
                        var deadline = Environment.TickCount64 + 10_000;
                        while (clients[i].Received < targets[i])
                        {
                            if (Environment.TickCount64 > deadline)
                                throw new TimeoutException($"Subscriber {i} got {clients[i].Received} of {targets[i]} bytes.");
                            spin.SpinOnce();
                        }
                    }
                }
            }

            Run(Warmup);
            if (Environment.GetEnvironmentVariable("P4_TICKS") is not null)
            {
                using var listener = new TickListener();
                Run(5000);
                foreach (var (type, count) in listener.Counts.OrderByDescending(p => p.Value).Take(25))
                    output.WriteLine($"TICK {count,5} {type}");
            }
            var best = long.MaxValue;
            for (var round = 0; round < Rounds; round++)
            {
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                Run(Events);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                best = Math.Min(best, allocated);
                // The time is indicative only (dispatch until every subscriber has the frame, loopback, one machine).
                output.WriteLine($"round {round}: {allocated / (double)Events:F0} B per event, {allocated / (double)(Events * Subscribers):F1} B per delivery, " +
                    $"{elapsed.TotalMicroseconds / Events:F0} µs per event");
            }
            var perDelivery = best / (double)(Events * Subscribers);
            output.WriteLine($"best: {best / (double)Events:F0} B per event, {perDelivery:F1} B per delivery ({Subscribers} subscribers, frame {frameLength} B)");
            // 113.5 B per delivery before P4 (a Channel waiter per wake-up, 7.3 KB per event), 11.2 B after.
            Assert.True(perDelivery < 40, $"{perDelivery:F1} B per delivery (bound 40)");
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
        }
    }

    /// <summary>
    /// Bytes per <c>POST /apps/{id}/events</c> (the soak's trigger) to a channel nobody is on: Kestrel's request, the
    /// signature check, the body's decoding and the dispatch. The client resends one pre-signed request over a raw
    /// keep-alive socket, so it allocates nothing itself.
    /// </summary>
    [ReleaseOnlyFact]
    public async Task Http_Trigger_Allocation_Per_Event()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        var body = "{\"name\":\"soak\",\"channels\":[\"p4-nobody\"],\"data\":\"{\\\"seq\\\":12345}\"}";
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var path = $"/apps/{TestBroadcastServer.AppId}/events";
        var parameters = LaraNet.Core.Broadcasting.BroadcastSignatures.SignRequest(TestBroadcastServer.Key, TestBroadcastServer.Secret, "POST", path, bodyBytes,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), null);
        var query = string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        var request = Encoding.ASCII.GetBytes($"POST {path}?{query} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n" +
            $"Content-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\n\r\n{body}");
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, server.Port);
        var buffer = new byte[4096];

        async Task RunAsync(int events)
        {
            for (var e = 0; e < events; e++)
            {
                await socket.SendAsync(request.AsMemory(), SocketFlags.None);
                // The response ends with its 2-byte body "{}".
                var tail = 0;
                while (true)
                {
                    var n = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
                    if (n == 0)
                        throw new IOException("closed");
                    if (buffer[n - 1] == (byte)'}' && (n >= 2 ? buffer[n - 2] == (byte)'{' : tail == '{'))
                        break;
                    tail = buffer[n - 1];
                }
            }
        }

        await RunAsync(Warmup);
        if (Environment.GetEnvironmentVariable("P4_TICKS") is not null)
        {
            using var listener = new TickListener();
            await RunAsync(5000);
            foreach (var (type, count) in listener.Counts.OrderByDescending(p => p.Value).Take(30))
                output.WriteLine($"TICK {count,5} {type}");
        }
        var best = long.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await RunAsync(Events);
            best = Math.Min(best, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
        output.WriteLine($"trigger: {best / (double)Events:F0} B per event");
        // 7,520 B per event before P4 (LINQ and intermediate strings in the signature check, a MemoryStream for the
        // body), 5,416 B after.
        Assert.True(best / (double)Events < 6_400, $"{best / (double)Events:F0} B per event (bound 6,400)");
    }

    /// <summary>
    /// Managed bytes a settled subscriber keeps alive, server and client side together (the client's share is its raw
    /// socket, about half a kilobyte), after a full collection. Closing the sockets must leave no connection or
    /// subscription behind.
    /// </summary>
    [ReleaseOnlyFact]
    public async Task Settled_Connection_Retains_Little_And_Close_Leaves_Nothing()
    {
        const int Connections = 300;
        await using var server = await TestBroadcastServer.StartAsync();
        // Warm up the paths and pools with a first set, closed again.
        var warm = new List<RawSubscriber>();
        for (var i = 0; i < 20; i++)
            warm.Add(await RawSubscriber.ConnectAsync(server.Port, "p4-settled-" + (i % 10), drain: false));
        foreach (var client in warm)
            client.Dispose();
        await WaitForAsync(() => server.Server.LocalConnectionCount(TestBroadcastServer.AppId) == 0);

        // P5: the minimum of three rounds (connect, measure, close), so a stray retained object in one round does not
        // decide the figure.
        var best = double.MaxValue;
        for (var round = 0; round < 3; round++)
        {
            var before = SettledHeap();
            var clients = new List<RawSubscriber>(Connections);
            for (var i = 0; i < Connections; i++)
                clients.Add(await RawSubscriber.ConnectAsync(server.Port, "p4-settled-" + (i % 10), drain: false));
            await Task.Delay(200);
            var after = SettledHeap();
            var perConnection = (after - before) / (double)Connections;
            best = Math.Min(best, perConnection);
            output.WriteLine($"round {round}: {perConnection:F0} B per settled connection ({Connections} connections, 10 channels)");
            Assert.Equal(Connections, server.Server.LocalConnectionCount(TestBroadcastServer.AppId));

            foreach (var client in clients)
                client.Dispose();
            await WaitForAsync(() => server.Server.LocalConnectionCount(TestBroadcastServer.AppId) == 0
                && server.Server.ChannelsOf(TestBroadcastServer.AppId).IsEmpty);
            Assert.Empty(server.Server.LocalConnections(TestBroadcastServer.AppId));
            GC.KeepAlive(clients);
        }
        output.WriteLine($"retained: {best:F0} B per settled connection (best of 3 rounds)");
        // 17.4 KB per connection before P4 (the Channel, a 1 KB read buffer held while idle, the routing state kept
        // alive by the open request), 14.9 KB after; most of what is left is Kestrel's own. P5 took about 0.3 KB more
        // off (the send timeout's linked CancellationTokenSource and timer, and Task.Run's wrapper around the writer
        // loop): best of 3 rounds, 14,526-14,556 B before and 14,220-14,350 B after on Linux, but a round can come out
        // 800 B low either way, so this end-to-end figure cannot tell the two apart. The bound catches a regression of
        // a kilobyte or so; P5ServerConnectionRetentionTests measures the connection's own state to a few bytes.
        Assert.True(best < 15_000, $"{best:F0} B per connection (bound 15,000)");
    }

    private static long SettledHeap()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("The server did not clean up the closed connections.");
            await Task.Delay(20);
        }
    }

    private sealed class TickListener : System.Diagnostics.Tracing.EventListener
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Counts = new();
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (e.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) == true)
            {
                var i = e.PayloadNames!.IndexOf("TypeName");
                Counts.AddOrUpdate((string)e.Payload![i]!, 1, (_, c) => c + 1);
            }
        }
    }

    /// <summary>A subscriber over a raw socket: the handshake, one subscription, then a receive loop that only counts bytes.</summary>
    private sealed class RawSubscriber : IDisposable
    {
        private readonly Socket _socket;
        // One buffer for every subscriber: connects run one at a time, and the drain loops only count bytes.
        private static readonly byte[] SharedBuffer = new byte[16 * 1024];
        private readonly byte[] _buffer = SharedBuffer;
        private long _received;

        private RawSubscriber(Socket socket) => _socket = socket;

        public long Received => Interlocked.Read(ref _received);

        public static async Task<RawSubscriber> ConnectAsync(int port, string channel, bool drain = true)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, port);
            var request = $"GET /app/{TestBroadcastServer.Key}?protocol=7&client=js&version=8.6.0&flash=false HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n";
            await socket.SendAsync(Encoding.ASCII.GetBytes(request));
            var subscriber = new RawSubscriber(socket);
            var text = await subscriber.ReadUntilAsync("connection_established");
            Assert.Contains("101", text, StringComparison.Ordinal);
            await socket.SendAsync(MaskedTextFrame($"{{\"event\":\"pusher:subscribe\",\"data\":{{\"channel\":\"{channel}\"}}}}"));
            await subscriber.ReadUntilAsync("subscription_succeeded");
            if (drain)
                _ = subscriber.DrainAsync();
            return subscriber;
        }

        private async Task<string> ReadUntilAsync(string marker)
        {
            var text = new StringBuilder();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!text.ToString().Contains(marker, StringComparison.Ordinal))
            {
                var n = await _socket.ReceiveAsync(_buffer.AsMemory(), SocketFlags.None, timeout.Token);
                if (n == 0)
                    throw new IOException("Closed before " + marker);
                text.Append(Encoding.Latin1.GetString(_buffer, 0, n));
            }
            return text.ToString();
        }

        private async Task DrainAsync()
        {
            try
            {
                while (true)
                {
                    var n = await _socket.ReceiveAsync(_buffer.AsMemory(), SocketFlags.None);
                    if (n == 0)
                        return;
                    Interlocked.Add(ref _received, n);
                }
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
            }
        }

        private static byte[] MaskedTextFrame(string text)
        {
            var payload = Encoding.UTF8.GetBytes(text);
            Assert.True(payload.Length < 126);
            var frame = new byte[6 + payload.Length];
            frame[0] = 0x81;
            frame[1] = (byte)(0x80 | payload.Length);
            byte[] mask = [1, 2, 3, 4];
            mask.CopyTo(frame, 2);
            for (var i = 0; i < payload.Length; i++)
                frame[6 + i] = (byte)(payload[i] ^ mask[i % 4]);
            return frame;
        }

        public void Dispose() => _socket.Dispose();
    }
}
