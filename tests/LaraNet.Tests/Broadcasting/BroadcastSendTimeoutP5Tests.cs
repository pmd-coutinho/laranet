using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using LaraNet.Core.Broadcasting.Server;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// P5 (M12 memory): a connection's send timeout is armed only while a socket write is pending, by one timer the
/// connection creates on its first such write, instead of a linked <see cref="CancellationTokenSource"/> and timer
/// every connection kept, re-armed on every delivery. The behaviour must not change: a subscriber that stops reading
/// is dropped once a write has waited longer than <see cref="BroadcastApplication.SendTimeout"/>, counted once as a
/// send timeout, while the others on its channel get every event; and writes that complete are never counted.
/// </summary>
public sealed class BroadcastSendTimeoutP5Tests
{
    private static BroadcastApplication App(TimeSpan sendTimeout) => new()
    {
        Id = TestBroadcastServer.AppId,
        Key = TestBroadcastServer.Key,
        Secret = TestBroadcastServer.Secret,
        SendTimeout = sendTimeout,
        // Large enough that the stalled socket times out before its queue is over capacity.
        MaxSendQueueBytes = 256 * 1024 * 1024,
        MaxSendQueueMessages = 1_000_000,
    };

    [Fact]
    public async Task A_subscriber_that_stops_reading_is_dropped_after_the_send_timeout_and_counted_once()
    {
        await using var server = await TestBroadcastServer.StartAsync(_ => App(TimeSpan.FromMilliseconds(500)));
        // A socket that stops reading once subscribed: the server's writes to it pend once the socket buffers are full.
        using var stalled = new ClientWebSocket();
        await stalled.ConnectAsync(server.SocketUri, CancellationToken.None);
        var buffer = new byte[4096];
        await stalled.ReceiveAsync(buffer, CancellationToken.None);
        await stalled.SendAsync(Encoding.UTF8.GetBytes("""{"event":"pusher:subscribe","data":{"channel":"stall"}}"""), WebSocketMessageType.Text, true, CancellationToken.None);
        await stalled.ReceiveAsync(buffer, CancellationToken.None);
        await using var reader = await server.ConnectAsync();
        await reader.SubscribeAsync("stall");
        Assert.Contains("subscription_succeeded", await reader.ReceiveTextAsync());

        var payload = new string('x', 64 * 1024);
        var deadline = Environment.TickCount64 + 30_000;
        var sent = 0;
        while (server.Server.Diagnostics.SendTimeouts == 0)
        {
            Assert.True(Environment.TickCount64 < deadline, $"No send timeout after {sent} events of 64 KB.");
            await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["stall"], "Big" + sent.ToString(CultureInfo.InvariantCulture), payload);
            Assert.Contains("\"event\":\"Big" + sent.ToString(CultureInfo.InvariantCulture) + "\"", await reader.ReceiveTextAsync());
            sent++;
        }

        // The stalled connection is gone; the reader is still subscribed and gets the next event.
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.LocalConnections(TestBroadcastServer.AppId).Count() == 1);
        Assert.Equal(1, server.Server.Diagnostics.SendTimeouts);
        Assert.Equal(0, server.Server.Diagnostics.OverCapacityDisconnects);
        await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["stall"], "After", "{}");
        Assert.Contains("\"After\"", await reader.ReceiveTextAsync());
        Assert.Single(server.Server.ChannelsOf(TestBroadcastServer.AppId)["stall"].Subscriptions);
        Assert.Equal(1, server.Server.Diagnostics.SendTimeouts);
    }

    [Fact]
    public async Task Subscribers_that_keep_reading_are_never_counted_as_send_timeouts()
    {
        // A short timeout, so a timer left armed after a completed write would fire within the test.
        await using var server = await TestBroadcastServer.StartAsync(_ => App(TimeSpan.FromMilliseconds(100)));
        var clients = new List<PusherTestClient>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var client = await server.ConnectAsync();
                await client.SubscribeAsync("steady");
                Assert.Contains("subscription_succeeded", await client.ReceiveTextAsync());
                clients.Add(client);
            }
            var payload = new string('y', 16 * 1024);
            for (var e = 0; e < 200; e++)
            {
                await server.Server.TriggerAsync(TestBroadcastServer.AppId, ["steady"], "Tick" + e.ToString(CultureInfo.InvariantCulture), payload);
                foreach (var client in clients)
                    Assert.Contains("\"event\":\"Tick" + e.ToString(CultureInfo.InvariantCulture) + "\"", await client.ReceiveTextAsync());
                if (e % 50 == 0)
                    await Task.Delay(250);
            }
            await Task.Delay(300);
            Assert.Equal(0, server.Server.Diagnostics.SendTimeouts);
            Assert.Equal(8, server.Server.LocalConnections(TestBroadcastServer.AppId).Count());
        }
        finally
        {
            foreach (var client in clients)
                await client.DisposeAsync();
        }
    }
}
