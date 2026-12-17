using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using LaraNet.Core.Broadcasting.Server;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// P4 (M12 memory): the send queue that replaced the connection's <c>Channel</c>, the zero-byte reads of the read
/// loop, and the fan-out behaviour that must not change with them: frame bytes, order per channel, private and
/// presence channels, a slow subscriber next to fast ones, and the clean-up after a close.
/// </summary>
public sealed class BroadcastFanOutP4Tests
{
    // ---- SendQueue

    [Fact]
    public void SendQueue_keeps_order_across_growth_wrap_and_drain()
    {
        var queue = new SendQueue();
        var frames = Enumerable.Range(0, 64).Select(i => new[] { (byte)i }).ToArray();
        var next = 0;
        var expected = 0;
        // Interleave writes and reads so the ring wraps, grows while wrapped, drains and starts again.
        foreach (var (writes, reads) in new[] { (3, 2), (4, 1), (9, 5), (1, 9), (20, 7), (2, 15), (25, 25) })
        {
            for (var i = 0; i < writes; i++)
                Assert.True(queue.TryWrite(frames[next++ % frames.Length]));
            for (var i = 0; i < reads; i++)
            {
                Assert.True(queue.TryRead(out var frame));
                Assert.Same(frames[expected++ % frames.Length], frame);
            }
        }
        Assert.Equal(next - expected, queue.Count);
        while (queue.TryRead(out var frame))
            Assert.Same(frames[expected++ % frames.Length], frame);
        Assert.Equal(next, expected);
        Assert.False(queue.TryRead(out _));
    }

    [Fact]
    public async Task SendQueue_completion_keeps_queued_frames_and_refuses_new_ones()
    {
        var queue = new SendQueue();
        byte[] a = [1], b = [2], c = [3];
        Assert.True(queue.TryWrite(a));
        Assert.True(queue.TryWrite(b));
        Assert.True(queue.TryComplete());
        Assert.False(queue.TryComplete());
        Assert.False(queue.TryWrite(c));
        Assert.True(await queue.WaitToReadAsync());
        Assert.True(queue.TryRead(out var first));
        Assert.Same(a, first);
        Assert.True(await queue.WaitToReadAsync());
        Assert.True(queue.TryRead(out var second));
        Assert.Same(b, second);
        Assert.False(await queue.WaitToReadAsync());
        Assert.False(await queue.WaitToReadAsync());
    }

    [Fact]
    public async Task SendQueue_wakes_a_waiting_reader_on_write_and_on_completion()
    {
        var queue = new SendQueue();
        for (var i = 0; i < 3; i++)
        {
            var wait = queue.WaitToReadAsync().AsTask();
            Assert.False(wait.IsCompleted);
            queue.TryWrite([(byte)i]);
            Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(queue.TryRead(out var frame));
            Assert.Equal(i, frame[0]);
        }
        var last = queue.WaitToReadAsync().AsTask();
        queue.TryComplete();
        Assert.False(await last.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SendQueue_never_runs_the_reader_inline_in_a_writer()
    {
        var queue = new SendQueue();
        using var release = new ManualResetEventSlim();
        var reader = Task.Run(async () =>
        {
            Assert.True(await queue.WaitToReadAsync().ConfigureAwait(false));
            // A reader resumed inline would block the writer here until the test gives up.
            release.Wait(TimeSpan.FromSeconds(5));
        });
        await WaitForWaiterAsync(queue);
        var written = Task.Run(() =>
        {
            var started = Environment.TickCount64;
            queue.TryWrite([1]);
            return Environment.TickCount64 - started;
        });
        Assert.True(await written.WaitAsync(TimeSpan.FromSeconds(10)) < 2_000, "TryWrite ran the reader's continuation inline.");
        release.Set();
        await reader.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SendQueue_delivers_every_frame_once_in_each_writers_order_under_contention()
    {
        const int Writers = 8;
        const int PerWriter = 20_000;
        var queue = new SendQueue();
        var lastSeen = Enumerable.Repeat(-1, Writers).ToArray();
        var received = 0;
        var reader = Task.Run(async () =>
        {
            while (await queue.WaitToReadAsync().ConfigureAwait(false))
            {
                while (queue.TryRead(out var frame))
                {
                    var writer = frame[0];
                    var seq = BitConverter.ToInt32(frame, 1);
                    Assert.Equal(lastSeen[writer] + 1, seq);
                    lastSeen[writer] = seq;
                    received++;
                }
            }
        });
        var writers = Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < PerWriter; i++)
            {
                var frame = new byte[5];
                frame[0] = (byte)w;
                BitConverter.TryWriteBytes(frame.AsSpan(1), i);
                Assert.True(queue.TryWrite(frame));
            }
        })).ToArray();
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(60));
        queue.TryComplete();
        await reader.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(Writers * PerWriter, received);
        Assert.All(lastSeen, seen => Assert.Equal(PerWriter - 1, seen));
    }

    private static async Task WaitForWaiterAsync(SendQueue queue)
    {
        // The reader task registers its wait shortly after it starts; a write before that is still delivered, but the
        // inline check needs the reader to be suspended first.
        await Task.Delay(100);
        Assert.Equal(0, queue.Count);
    }

    // ---- fan-out over real sockets

    [Fact]
    public async Task Every_subscriber_gets_every_event_in_order_with_the_same_bytes_on_public_private_and_presence_channels()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        var clients = new List<PusherTestClient>();
        try
        {
            string[] channels = ["fanout", "private-fanout", "presence-fanout"];
            for (var i = 0; i < 9; i++)
            {
                var client = await server.ConnectAsync();
                clients.Add(client);
                var channel = channels[i % 3];
                if (channel.StartsWith("presence-", StringComparison.Ordinal))
                {
                    var data = $$$"""{"user_id":"{{{i}}}","user_info":{"n":{{{i}}}}}""";
                    await client.SubscribeAsync(channel, server.Auth(client.SocketId, channel, data), data);
                }
                else if (channel.StartsWith("private-", StringComparison.Ordinal))
                    await client.SubscribeAsync(channel, server.Auth(client.SocketId, channel));
                else
                    await client.SubscribeAsync(channel);
                Assert.Contains("subscription_succeeded", await client.ReceiveTextAsync());
            }
            // Presence members see the later members join; read those first.
            for (var i = 0; i < 9; i += 3)
            {
                var presence = clients[i + 2];
                for (var later = i + 5; later < 9; later += 3)
                    Assert.Contains("member_added", await presence.ReceiveTextAsync());
            }

            const int Events = 300;
            for (var e = 0; e < Events; e++)
            {
                var data = $$"""{"seq":{{e}},"text":"é / café"}""";
                await server.Server.TriggerAsync(TestBroadcastServer.AppId, channels, "tick", data);
            }
            for (var i = 0; i < clients.Count; i++)
            {
                var channel = channels[i % 3];
                for (var e = 0; e < Events; e++)
                {
                    var expected = $$"""{"event":"tick","data":"{\"seq\":{{e}},\"text\":\"\u00e9 \/ caf\u00e9\"}","channel":"{{channel}}"}""";
                    Assert.Equal(expected, await clients[i].ReceiveTextAsync());
                }
            }
        }
        finally
        {
            foreach (var client in clients)
                await client.DisposeAsync();
        }
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => !server.Server.LocalConnections(TestBroadcastServer.AppId).Any()
            && server.Server.ChannelsOf(TestBroadcastServer.AppId).IsEmpty);
    }

    [Fact]
    public async Task A_slow_subscriber_is_closed_with_4100_while_the_others_on_its_channel_get_every_event()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => BroadcastServerRobustnessM12Tests.Copy(app, maxSendQueueBytes: 64 * 1024, maxSendQueueMessages: 100));
        // A raw socket that stops reading once subscribed (see Slow_consumer_is_disconnected_with_4100_and_memory_stays_bounded).
        using var slow = new ClientWebSocket();
        await slow.ConnectAsync(server.SocketUri, CancellationToken.None);
        var buffer = new byte[4096];
        await slow.ReceiveAsync(buffer, CancellationToken.None);
        await slow.SendAsync(Encoding.UTF8.GetBytes("""{"event":"pusher:subscribe","data":{"channel":"firehose"}}"""), WebSocketMessageType.Text, true, CancellationToken.None);
        await slow.ReceiveAsync(buffer, CancellationToken.None);
        await using var fast = await server.ConnectAsync();
        await fast.SubscribeAsync("firehose");
        Assert.Contains("subscription_succeeded", await fast.ReceiveTextAsync());

        var payload = new string('x', 8 * 1024);
        var sent = 0;
        for (; sent < 2500 && server.Server.Diagnostics.OverCapacityDisconnects == 0; sent++)
        {
            await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["firehose"], "Big" + sent.ToString(CultureInfo.InvariantCulture), payload);
            // The fast subscriber takes each event before the next is sent, so its own queue (8 of these frames fit
            // in 64 KB) never fills.
            Assert.Contains("\"event\":\"Big" + sent.ToString(CultureInfo.InvariantCulture) + "\"", await fast.ReceiveTextAsync());
        }
        Assert.Equal(1, server.Server.Diagnostics.OverCapacityDisconnects);
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.LocalConnections(TestBroadcastServer.AppId).Count() == 1);

        // The fast one keeps its subscription and gets the next event.
        await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["firehose"], "After", "{}");
        Assert.Contains("\"After\"", await fast.ReceiveTextAsync());
        Assert.Single(server.Server.ChannelsOf(TestBroadcastServer.AppId)["firehose"].Subscriptions);
    }

    [Fact]
    public async Task A_client_message_split_across_slow_writes_is_read_whole()
    {
        // The read loop waits with zero-byte reads between messages: a frame that arrives in pieces, with pauses, must
        // still be assembled.
        await using var server = await TestBroadcastServer.StartAsync();
        await using var raw = await RawSocket.ConnectAsync(server.Port, TestBroadcastServer.Key);
        var (_, established) = await raw.ReadFrameAsync();
        Assert.Contains("connection_established", Encoding.UTF8.GetString(established));
        var subscribe = Encoding.UTF8.GetBytes("""{"event":"pusher:subscribe","data":{"channel":"pieces"}}""");
        var frame = new List<byte> { 0x81, (byte)(0x80 | subscribe.Length), 9, 8, 7, 6 };
        byte[] key = [9, 8, 7, 6];
        for (var i = 0; i < subscribe.Length; i++)
            frame.Add((byte)(subscribe[i] ^ key[i % 4]));
        var bytes = frame.ToArray();
        foreach (var (start, length) in new[] { (0, 1), (1, 3), (4, 10), (14, bytes.Length - 14) })
        {
            await raw.WriteRawAsync(bytes.AsMemory(start, length));
            await Task.Delay(50);
        }
        var (_, succeeded) = await raw.ReadFrameAsync();
        Assert.Equal("""{"event":"pusher_internal:subscription_succeeded","data":"{}","channel":"pieces"}""", Encoding.UTF8.GetString(succeeded));
    }
}
