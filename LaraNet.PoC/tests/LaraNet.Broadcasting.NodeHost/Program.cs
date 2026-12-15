using System.Net;
using System.Runtime.InteropServices;
using LaraNet.Broadcasting.PostgreSql;
using LaraNet.Broadcasting.Redis;
using LaraNet.Core.Broadcasting.Server;
using Npgsql;
using StackExchange.Redis;

// dotnet LaraNet.Broadcasting.NodeHost.dll <port> <redis|postgres> <connection> <prefix> <node id>
// stdin: "stop" stops gracefully; "pause" stops heartbeats (and reaping) until "resume".
var port = int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture);
var kind = args[1];
var connection = args[2];
var prefix = args[3];
var node = args[4];

IBroadcastScaling scaling;
IAsyncDisposable? resource = null;
if (kind == "redis")
{
    var redis = await ConnectionMultiplexer.ConnectAsync(connection);
    resource = redis;
    scaling = new RedisBroadcastScaling(redis, new RedisBroadcastScalingOptions
    {
        Channel = prefix, Prefix = prefix, Database = 6, NodeId = node, NodeTimeToLive = TimeSpan.FromSeconds(2),
    });
}
else
{
    var dataSource = NpgsqlDataSource.Create(connection);
    resource = dataSource;
    scaling = new PostgresBroadcastScaling(dataSource, new PostgresBroadcastScalingOptions
    {
        Channel = prefix, NodeId = node, NodeTimeToLive = TimeSpan.FromSeconds(2), MaxNotifyPayload = 200,
    });
}

var options = new BroadcastServerOptions { HeartbeatInterval = TimeSpan.FromMilliseconds(500), ShutdownTimeout = TimeSpan.FromSeconds(2) };
options.Apps.Add(new BroadcastApplication { Id = "1001", Key = "test-key", Secret = "test-secret", MaxPresenceMembers = 3 });
var pausable = new PausableScaling(scaling);
var server = new BroadcastServer(options, pausable);
await using var host = new BroadcastServerHost(server);
await host.StartAsync(port, IPAddress.Loopback);
Console.WriteLine($"ready {host.Port}");

var stop = new TaskCompletionSource();
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
_ = Task.Run(async () =>
{
    while (await Console.In.ReadLineAsync() is { } line)
    {
        switch (line)
        {
            case "stop":
                stop.TrySetResult();
                break;
            case "pause":
                pausable.Pause();
                Console.WriteLine("paused");
                break;
            case "resume":
                pausable.Resume();
                Console.WriteLine("resumed");
                break;
        }
    }
    stop.TrySetResult();
});
await stop.Task;
await host.StopAsync();
Console.WriteLine("stopped");
if (resource is not null)
    await resource.DisposeAsync();
