using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using Microsoft.Extensions.DependencyInjection;
using Proof;

if (args is ["serve", var portText])
{
    // The apps of conformance/laravel-reverb/config/reverb.php.
    var options = new BroadcastServerOptions();
    options.Apps.Add(new BroadcastApplication { Id = "1001", Key = "test-key", Secret = "test-secret" });
    options.Apps.Add(new BroadcastApplication
    {
        Id = "1002", Key = "all-key", Secret = "all-secret",
        AcceptClientEventsFrom = "all", MaxConnections = 2, MaxMessageSize = 200, MaxChannelsPerConnection = 2,
    });
    options.Apps.Add(new BroadcastApplication
    {
        Id = "1003", Key = "origin-key", Secret = "origin-secret",
        AllowedOrigins = ["allowed.test"], RateLimiting = new RateLimiting { Enabled = true, MaxAttempts = 3 },
    });
    options.Apps.Add(new BroadcastApplication
    {
        Id = "1004", Key = "none-key", Secret = "none-secret",
        AcceptClientEventsFrom = "none", RateLimiting = new RateLimiting { Enabled = true, MaxAttempts = 2, TerminateOnLimit = true },
    });
    await using var serving = new BroadcastServerHost(new BroadcastServer(options));
    await serving.StartAsync(int.Parse(portText, System.Globalization.CultureInfo.InvariantCulture), IPAddress.Loopback);
    Console.WriteLine($"LaraNet broadcast server on 127.0.0.1:{serving.Port}");
    var stop = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.TrySetResult();
    using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
    await stop.Task;
    return 0;
}

// M12 AOT proof.
var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

var masterKey = Enumerable.Repeat((byte)7, 32).ToArray();
var app = new BroadcastApplication { Id = "1", Key = "proof-key", Secret = "proof-secret" };
var serverOptions = new BroadcastServerOptions();
serverOptions.Apps.Add(app);

var services = new ServiceCollection();
services.AddBroadcastServer(o => o.Apps.Add(app));
services.AddBroadcasting(o =>
{
    o.JsonTypeInfoResolver = ProofJsonContext.Default;
    o.AddServer("laranet", app, masterKey);
    o.Default = "laranet";
});
await using var provider = services.BuildServiceProvider();
var server = provider.GetRequiredService<BroadcastServer>();
await using var host = new BroadcastServerHost(server);
await host.StartAsync(0, IPAddress.Loopback);
var broadcast = provider.GetRequiredService<IBroadcastManager>();
var worker = provider.GetRequiredService<BroadcastQueueWorker>();
await worker.StartAsync(CancellationToken.None); // Queued broadcasts run on the background worker.

using var socket = new ClientWebSocket();
await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/app/proof-key?protocol=7"), CancellationToken.None);
var established = await Receive(socket);
var socketId = JsonNode.Parse((string)established["data"]!)!["socket_id"]!.GetValue<string>();
Check((string?)established["event"] == "pusher:connection_established", "connection_established");

// Public channel, event through the manager with a source-generated payload.
await Send(socket, """{"event":"pusher:subscribe","data":{"channel":"orders"}}""");
Check((string?)(await Receive(socket))["event"] == "pusher_internal:subscription_succeeded", "public subscription");
await broadcast.Event(new OrderShipped(42, "https://example.test/é")).SendAsync();
var shipped = await Receive(socket);
Check((string?)shipped["event"] == "Proof\\OrderShipped", "event name " + shipped["event"]);
Check((string?)shipped["data"] == """{"orderId":42,"url":"https:\/\/example.test\/\u00e9"}""", "payload " + shipped["data"]);

// Private channel with a signed auth.
await Send(socket, new JsonObject
{
    ["event"] = "pusher:subscribe",
    ["data"] = new JsonObject { ["channel"] = "private-orders.1", ["auth"] = BroadcastSignatures.ChannelAuth(app.Key, app.Secret, socketId, "private-orders.1") },
}.ToJsonString());
Check((string?)(await Receive(socket))["event"] == "pusher_internal:subscription_succeeded", "private subscription");
await broadcast.On(new PrivateChannel("orders.1")).As("Updated").With(new JsonObject { ["n"] = 1 }).SendNowAsync();
Check((string?)(await Receive(socket))["data"] == """{"n":1}""", "anonymous event");

// Presence channel.
var channelData = """{"user_id":"7","user_info":{"name":"Ada"}}""";
await Send(socket, new JsonObject
{
    ["event"] = "pusher:subscribe",
    ["data"] = new JsonObject
    {
        ["channel"] = "presence-room",
        ["auth"] = BroadcastSignatures.ChannelAuth(app.Key, app.Secret, socketId, "presence-room", channelData),
        ["channel_data"] = channelData,
    },
}.ToJsonString());
var presence = await Receive(socket);
Check(((string?)presence["data"])?.Contains("\"ids\":[\"7\"]", StringComparison.Ordinal) == true, "presence " + presence["data"]);

// Encrypted channel: the payload is sealed with the channel's shared secret.
await Send(socket, new JsonObject
{
    ["event"] = "pusher:subscribe",
    ["data"] = new JsonObject { ["channel"] = "private-encrypted-vault", ["auth"] = BroadcastSignatures.ChannelAuth(app.Key, app.Secret, socketId, "private-encrypted-vault") },
}.ToJsonString());
await Receive(socket);
await broadcast.On(new EncryptedPrivateChannel("vault")).As("Secret").With(new JsonObject { ["code"] = "1234" }).SendNowAsync();
var sealedEvent = JsonNode.Parse((string)(await Receive(socket))["data"]!)!;
var opened = SecretBox.Open(
    Convert.FromBase64String((string)sealedEvent["ciphertext"]!),
    Convert.FromBase64String((string)sealedEvent["nonce"]!),
    BroadcastPayload.SharedSecret("private-encrypted-vault", masterKey));
Check(opened is not null && Encoding.UTF8.GetString(opened) == """{"code":"1234"}""", "encrypted payload");

// The Pusher HTTP API driver against the same server.
var pusher = new PusherBroadcaster(new PusherConnectionOptions { AppId = app.Id, Key = app.Key, Secret = app.Secret, Port = host.Port }, new HttpClient());
await pusher.BroadcastAsync(["orders"], "ViaHttp", new JsonObject { ["ok"] = true }, socketId: null);
Check((string?)(await Receive(socket))["event"] == "ViaHttp", "pusher driver");

await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
await worker.StopAsync(CancellationToken.None);
await host.StopAsync();

if (failures.Count > 0)
{
    Console.Error.WriteLine("M12 AOT proof FAILED:");
    foreach (var failure in failures)
        Console.Error.WriteLine(" - " + failure);
    return 1;
}
Console.WriteLine("M12 AOT proof passed: server, socket, public/private/presence/encrypted channels, manager and Pusher driver.");
return 0;

static async Task Send(ClientWebSocket socket, string text)
    => await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

static async Task<JsonObject> Receive(ClientWebSocket socket)
{
    var buffer = new byte[16 * 1024];
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await socket.ReceiveAsync(buffer, timeout.Token);
    return (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count))!;
}

namespace Proof
{
    public sealed record OrderShipped(int OrderId, string Url) : IShouldBroadcast
    {
        public IReadOnlyList<Channel> BroadcastOn() => [new Channel("orders")];
    }
}

[JsonSerializable(typeof(Proof.OrderShipped))]
internal sealed partial class ProofJsonContext : JsonSerializerContext;
