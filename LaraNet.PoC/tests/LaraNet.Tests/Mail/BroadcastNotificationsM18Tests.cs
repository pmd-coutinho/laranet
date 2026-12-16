using System.Net;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Mail;
using LaraNet.Notifications;
using LaraNet.Tests.Broadcasting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>
/// M18: the broadcast channel end to end. The app sends through the <c>pusher</c> broadcaster (HTTP API, as Laravel
/// sends to Reverb) to M12's WebSocket server; a Pusher-protocol client subscribed to the user's private channel
/// receives Laravel's <c>BroadcastNotificationCreated</c> event, as Echo's <c>.notification()</c> does.
/// </summary>
public sealed class BroadcastNotificationsM18Tests
{
    private static async Task<BroadcastServerHost> StartServerAsync()
    {
        var options = new BroadcastServerOptions();
        options.Apps.Add(new BroadcastApplication { Id = TestBroadcastServer.AppId, Key = TestBroadcastServer.Key, Secret = TestBroadcastServer.Secret });
        var host = new BroadcastServerHost(new BroadcastServer(options));
        await host.StartAsync(0, IPAddress.Loopback); // port 0: the OS picks a free one, so overlapping runs never collide
        return host;
    }

    private static ServiceProvider Services(int port) => MailTestServices.Build(more: s =>
    {
        s.AddBroadcasting(o =>
        {
            o.Extend("reverb", _ => new PusherBroadcaster(new PusherConnectionOptions
            {
                AppId = TestBroadcastServer.AppId,
                Key = TestBroadcastServer.Key,
                Secret = TestBroadcastServer.Secret,
                Port = port,
            }, new HttpClient()), new BroadcastCredentials(TestBroadcastServer.Key, TestBroadcastServer.Secret));
            o.Default = "reverb";
        });
        s.AddSingleton<IBroadcastQueue, NowQueue>();
        s.AddNotifications();
    });

    [Fact]
    public async Task A_broadcast_notification_reaches_the_users_private_channel_over_websocket()
    {
        await using var server = await StartServerAsync();
        await using var client = await PusherTestClient.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/app/{TestBroadcastServer.Key}?protocol=7&client=js&version=8.6.0&flash=false"));
        const string channel = "private-LaraNet.Tests.Mail.TestUser.5";
        await client.SubscribeAsync(channel, BroadcastSignatures.ChannelAuth(TestBroadcastServer.Key, TestBroadcastServer.Secret, client.SocketId, channel, null));
        var subscribed = await client.ReceiveAsync();
        Assert.Equal("pusher_internal:subscription_succeeded", (string)subscribed["event"]!);

        await using var services = Services(server.Port);
        var user = new TestUser(5, "Ana", "ana@example.com");
        await services.GetRequiredService<INotificationDispatcher>()
            .SendAsync(user, new PostPublishedNotice("Live", "https://example.com/p/5") { Channels = ["broadcast"] });

        var received = await client.ReceiveAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(@"Illuminate\Notifications\Events\BroadcastNotificationCreated", (string)received["event"]!);
        Assert.Equal(channel, (string)received["channel"]!);
        var data = JsonNode.Parse((string)received["data"]!)!.AsObject();
        Assert.Equal("Live", (string)data["title"]!);
        Assert.Equal(@"LaraNet\Tests\Mail\PostPublishedNotice", (string)data["type"]!);
        Assert.True(Guid.TryParse((string)data["id"]!, out _));
        Assert.Equal(["title", "id", "type"], data.Select(static p => p.Key));
    }

    [Fact]
    public async Task The_notification_and_the_notifiable_can_name_the_channels_and_the_type()
    {
        var user = new TestUser(5, "Ana", "a@example.com");
        var own = new ChannelNotice();
        var created = new NotificationBroadcastCreated(user, own, new BroadcastMessage(new JsonObject()).OnQueue("broadcasts"));
        Assert.Equal("private-orders", Assert.Single(created.BroadcastOn()).Name);
        Assert.Equal("order.shipped", (string)created.BroadcastWith()!["type"]!);
        Assert.Equal("broadcasts", ((IShouldBroadcast)created).BroadcastQueue);
        Assert.Equal(BroadcastNotificationCreated.DefaultName, created.BroadcastAs());
    }

    [Fact]
    public async Task M7_an_on_demand_broadcast_goes_to_its_route_over_websocket()
    {
        await using var server = await StartServerAsync();
        await using var client = await PusherTestClient.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/app/{TestBroadcastServer.Key}?protocol=7&client=js&version=8.6.0&flash=false"));
        await client.SubscribeAsync("orders.42");
        Assert.Equal("pusher_internal:subscription_succeeded", (string)(await client.ReceiveAsync())["event"]!);

        await using var services = Services(server.Port);
        await services.GetRequiredService<INotificationDispatcher>()
            .Route("broadcast", "orders.42")
            .NotifyAsync(new PostPublishedNotice("Guest", "u") { Channels = ["broadcast"] });

        var received = await client.ReceiveAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("orders.42", (string)received["channel"]!);
        Assert.Equal("Guest", (string)JsonNode.Parse((string)received["data"]!)!["title"]!);
    }

    [Fact]
    public void M7_an_on_demand_route_wins_as_laravel_arr_wrap_does()
    {
        using var services = Services(port: 1); // nothing is broadcast here, so no server is needed
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        var message = new BroadcastMessage(new JsonObject());
        string[] Names(object route, Notification notification)
            => [.. new NotificationBroadcastCreated(dispatcher.Route("broadcast", route), notification, message).BroadcastOn().Select(static c => c.Name)];

        Assert.Equal(["orders.42"], Names("orders.42", new PostPublishedNotice("x", "u")));
        Assert.Equal(["private-orders.1", "presence-room"], Names(new Channel[] { new PrivateChannel("orders.1"), new PresenceChannel("room") }, new PostPublishedNotice("x", "u")));
        Assert.Equal(["a", "b"], Names(new[] { "a", "b" }, new PostPublishedNotice("x", "u")));
        // The route wins over the notification's own channels, as in Laravel.
        Assert.Equal(["orders.42"], Names("orders.42", new ChannelNotice()));
        // Without a broadcast route the notification's channels are used.
        var mailOnly = dispatcher.Route("mail", "a@example.com");
        Assert.Equal("private-orders", Assert.Single(new NotificationBroadcastCreated(mailOnly, new ChannelNotice(), message).BroadcastOn()).Name);
    }

    [Fact]
    public void The_notification_can_set_broadcast_with_and_broadcast_as()
    {
        var created = new NotificationBroadcastCreated(new TestUser(5, "Ana", "a@example.com"), new ShapedNotice(), new BroadcastMessage(new JsonObject { ["ignored"] = true }));
        Assert.Equal("order.updated", created.BroadcastAs());
        Assert.Equal("{\"only\":1}", created.BroadcastWith()!.ToJsonString());
    }

    private sealed class ShapedNotice : Notification, IArrayNotification
    {
        public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Broadcast];

        public override string? BroadcastAs() => "order.updated";

        public override JsonObject? BroadcastWith() => new() { ["only"] = 1 };

        public JsonObject ToArray(INotifiable notifiable) => [];
    }

    private sealed class ChannelNotice : Notification, IArrayNotification
    {
        public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Broadcast];

        public override IReadOnlyList<Channel>? BroadcastOn() => [new PrivateChannel("orders")];

        public override string? BroadcastType() => "order.shipped";

        public JsonObject ToArray(INotifiable notifiable) => [];
    }

    private sealed class NowQueue(IServiceProvider services) : IBroadcastQueue
    {
        public async ValueTask EnqueueAsync(QueuedBroadcast broadcast, CancellationToken cancellationToken = default)
            => await services.GetRequiredService<IBroadcastManager>().BroadcastNowAsync(broadcast.Event, broadcast.Connections, cancellationToken);
    }
}
