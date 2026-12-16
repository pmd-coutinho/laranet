using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Tests.Cache;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>One websocket server node in its own process (tests/hosts/LaraNet.Broadcasting.NodeHost).</summary>
internal sealed class NodeProcess : IAsyncDisposable
{
    private readonly Process _process;

    private NodeProcess(Process process, int port, string node)
    {
        _process = process;
        Port = port;
        Node = node;
    }

    public int Port { get; }
    public string Node { get; }
    public Uri SocketUri => new($"ws://127.0.0.1:{Port}/app/{TestBroadcastServer.Key}?protocol=7&client=js&version=8.6.0");

    private static string HostDll
    {
        get
        {
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name; // bin/<Configuration>/net10.0
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
                directory = directory.Parent;
            return Path.Combine(directory!.FullName, "tests", "hosts", "LaraNet.Broadcasting.NodeHost", "bin", configuration, "net10.0", "LaraNet.Broadcasting.NodeHost.dll");
        }
    }

    public static async Task<NodeProcess> StartAsync(string kind, string connection, string prefix, string node, int port = 0)
    {
        port = port == 0 ? FreePort() : port;
        var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { HostDll, port.ToString(System.Globalization.CultureInfo.InvariantCulture), kind, connection, prefix, node },
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        })!;
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (line is null || !line.StartsWith("ready", StringComparison.Ordinal))
            throw new InvalidOperationException($"Node {node} did not start: {line}\n{await process.StandardError.ReadToEndAsync()}");
        var log = Environment.GetEnvironmentVariable("LARANET_NODE_LOG");
        _ = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } error)
            {
                if (log is not null)
                    await File.AppendAllTextAsync(log, $"[{node}] {error}\n");
            }
        });
        return new NodeProcess(process, port, node);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public Task<PusherTestClient> ConnectAsync() => PusherTestClient.ConnectAsync(SocketUri);

    public async Task<HttpResponseMessage> ApiAsync(HttpMethod method, string path, string? body = null, IEnumerable<KeyValuePair<string, string>>? extra = null)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Port}") };
        var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var parameters = BroadcastSignatures.SignRequest(TestBroadcastServer.Key, TestBroadcastServer.Secret, method.Method, path, bytes, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), extra);
        var request = new HttpRequestMessage(method, path + "?" + string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));
        if (body is not null)
            request.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
        return await http.SendAsync(request);
    }

    public Task<HttpResponseMessage> TriggerAsync(string channel, string name, string data)
        => ApiAsync(HttpMethod.Post, $"/apps/{TestBroadcastServer.AppId}/events", new JsonObject { ["name"] = name, ["data"] = data, ["channel"] = channel }.ToJsonString());

    /// <summary>A graceful stop: sockets get 1001 and the node leaves the cluster.</summary>
    public async Task StopAsync()
    {
        if (_process.HasExited)
            return;
        await _process.StandardInput.WriteLineAsync("stop");
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>Stops the node's heartbeats (and its reaper) while its sockets stay open: its liveness lapses.</summary>
    public Task PauseAsync() => _process.StandardInput.WriteLineAsync("pause");

    /// <summary>Heartbeats again.</summary>
    public Task ResumeAsync() => _process.StandardInput.WriteLineAsync("resume");

    /// <summary>A crash: the process dies without leaving the cluster.</summary>
    public void Kill() => _process.Kill(entireProcessTree: true);

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
    }
}

/// <summary>
/// Two and three server processes on different ports sharing Redis (the <c>laranet-redis</c> container, database 6)
/// or PostgreSQL (a schema of <c>laranet_test</c>): fan-out, presence across nodes, a crashed node's members, a
/// graceful leave and a node restart while events keep flowing.
/// </summary>
public sealed class MultiNodeM12Tests
{
    public static TheoryData<string> Kinds => new() { "redis", "postgres" };

    private sealed class Cluster : IAsyncDisposable
    {
        private readonly List<NodeProcess> _nodes = [];
        private PostTestSchema? _schema;

        public string Kind { get; private init; } = "";
        public string Connection { get; private set; } = "";
        public string Prefix { get; } = "m12_" + Guid.NewGuid().ToString("N")[..10];

        public static async Task<Cluster> CreateAsync(string kind)
        {
            var cluster = new Cluster { Kind = kind };
            if (kind == "redis")
            {
                cluster.Connection = CacheStoreFixture.RedisConfiguration;
            }
            else
            {
                cluster._schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
                cluster.Connection = cluster._schema.ConnectionString;
            }
            return cluster;
        }

        public async Task<NodeProcess> StartAsync(string node, int port = 0)
        {
            var process = await NodeProcess.StartAsync(Kind, Connection, Prefix, node, port);
            _nodes.Add(process);
            return process;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var node in _nodes)
                await node.DisposeAsync();
            if (_schema is not null)
                await _schema.DisposeAsync();
            if (Kind == "redis")
            {
                // The nodes' keys (database 6, this cluster's prefix) go with the cluster.
                await using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(Connection);
                var keys = new List<StackExchange.Redis.RedisKey>();
                foreach (var endpoint in redis.GetEndPoints())
                    await foreach (var key in redis.GetServer(endpoint).KeysAsync(6, Prefix + "*"))
                        keys.Add(key);
                if (keys.Count > 0)
                    await redis.GetDatabase(6).KeyDeleteAsync([.. keys]);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Events_and_client_events_fan_out_to_every_node(string kind)
    {
        await using var cluster = await Cluster.CreateAsync(kind);
        var nodes = new[] { await cluster.StartAsync("a"), await cluster.StartAsync("b"), await cluster.StartAsync("c") };
        var clients = new List<PusherTestClient>();
        foreach (var node in nodes)
        {
            var client = await node.ConnectAsync();
            await client.SubscribeAsync("private-orders", BroadcastSignatures.ChannelAuth(TestBroadcastServer.Key, TestBroadcastServer.Secret, client.SocketId, "private-orders"));
            Assert.Contains("subscription_succeeded", await client.ReceiveTextAsync());
            clients.Add(client);
        }
        Assert.Equal("{}", await (await nodes[0].TriggerAsync("private-orders", "Shipped", """{"id":1}""")).Content.ReadAsStringAsync());
        foreach (var client in clients)
            Assert.Equal("""{"event":"Shipped","data":"{\"id\":1}","channel":"private-orders"}""", await client.ReceiveTextAsync());

        // A payload over PostgreSQL's NOTIFY limit (the node host sets 200 bytes) goes through the messages table.
        var big = new string('x', 5000);
        await nodes[2].TriggerAsync("private-orders", "Big", big);
        foreach (var client in clients)
            Assert.Equal(big, (string?)(await client.ReceiveAsync())["data"]);

        await clients[1].SendAsync("""{"event":"client-typing","channel":"private-orders","data":{"who":"b"}}""");
        Assert.Contains("client-typing", await clients[0].ReceiveTextAsync());
        Assert.Contains("client-typing", await clients[2].ReceiveTextAsync());
        Assert.True(await clients[1].NothingWithinAsync(TimeSpan.FromMilliseconds(300)));

        var counts = await (await nodes[1].ApiAsync(HttpMethod.Get, $"/apps/{TestBroadcastServer.AppId}/channels/private-orders", extra: [new("info", "subscription_count")])).Content.ReadAsStringAsync();
        Assert.Equal("""{"occupied":true,"subscription_count":3}""", counts);
        Assert.Equal("""{"connections":3}""", await (await nodes[2].ApiAsync(HttpMethod.Get, $"/apps/{TestBroadcastServer.AppId}/connections")).Content.ReadAsStringAsync());
        foreach (var client in clients)
            await client.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Presence_is_shared_and_a_crashed_nodes_members_are_removed(string kind)
    {
        await using var cluster = await Cluster.CreateAsync(kind);
        var a = await cluster.StartAsync("a");
        var b = await cluster.StartAsync("b");
        await using var ada = await a.ConnectAsync();
        var bob = await b.ConnectAsync();
        var adaData = """{"user_id":"1","user_info":{"name":"Ada"}}""";
        var bobData = """{"user_id":"2","user_info":{"name":"Bob"}}""";
        await ada.SubscribeAsync("presence-room", Auth(ada, "presence-room", adaData), adaData);
        await ada.ReceiveTextAsync();
        await bob.SubscribeAsync("presence-room", Auth(bob, "presence-room", bobData), bobData);
        Assert.Equal("""{"event":"pusher_internal:member_added","data":"{\"user_id\":\"2\",\"user_info\":{\"name\":\"Bob\"}}","channel":"presence-room"}""", await ada.ReceiveTextAsync());
        Assert.Contains("""\"ids\":[\"1\",\"2\"]""", await bob.ReceiveTextAsync());
        Assert.Equal("""{"users":[{"id":"1"},{"id":"2"}]}""",
            await (await a.ApiAsync(HttpMethod.Get, $"/apps/{TestBroadcastServer.AppId}/channels/presence-room/users")).Content.ReadAsStringAsync());

        // The member limit (3 users in the node host) holds across nodes.
        await using var carl = await a.ConnectAsync();
        await using var dan = await b.ConnectAsync();
        var carlData = """{"user_id":"3"}""";
        var danData = """{"user_id":"4"}""";
        await carl.SubscribeAsync("presence-room", Auth(carl, "presence-room", carlData), carlData);
        await carl.ReceiveTextAsync();
        await ada.ReceiveTextAsync();
        await bob.ReceiveTextAsync();
        await dan.SubscribeAsync("presence-room", Auth(dan, "presence-room", danData), danData);
        Assert.Contains("over member quota", await dan.ReceiveTextAsync());

        // Node b dies without leaving: once its liveness expires (2 s), a reaps it and announces bob's departure.
        b.Kill();
        Assert.Equal("""{"event":"pusher_internal:member_removed","data":"{\"user_id\":\"2\"}","channel":"presence-room"}""", await ada.ReceiveTextAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("""{"users":[{"id":"1"},{"id":"3"}]}""",
            await (await a.ApiAsync(HttpMethod.Get, $"/apps/{TestBroadcastServer.AppId}/channels/presence-room/users")).Content.ReadAsStringAsync());
        Assert.Equal("""{"connections":2}""", await (await a.ApiAsync(HttpMethod.Get, $"/apps/{TestBroadcastServer.AppId}/connections")).Content.ReadAsStringAsync());
        await bob.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_graceful_stop_closes_with_1001_and_announces_departures_at_once(string kind)
    {
        await using var cluster = await Cluster.CreateAsync(kind);
        var a = await cluster.StartAsync("a");
        var b = await cluster.StartAsync("b");
        await using var ada = await a.ConnectAsync();
        await using var bob = await b.ConnectAsync();
        var adaData = """{"user_id":"1"}""";
        var bobData = """{"user_id":"2"}""";
        await ada.SubscribeAsync("presence-room", Auth(ada, "presence-room", adaData), adaData);
        await ada.ReceiveTextAsync();
        await bob.SubscribeAsync("presence-room", Auth(bob, "presence-room", bobData), bobData);
        await ada.ReceiveTextAsync();
        await bob.ReceiveTextAsync();
        var stopping = b.StopAsync();
        Assert.Equal(1001, await bob.ReceiveCloseAsync());
        Assert.Equal("""{"event":"pusher_internal:member_removed","data":"{\"user_id\":\"2\"}","channel":"presence-room"}""", await ada.ReceiveTextAsync(TimeSpan.FromSeconds(5)));
        await stopping;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_node_restart_under_load_loses_nothing_on_the_other_nodes(string kind)
    {
        await using var cluster = await Cluster.CreateAsync(kind);
        var a = await cluster.StartAsync("a");
        var b = await cluster.StartAsync("b");
        await using var watcher = await a.ConnectAsync();
        await watcher.SubscribeAsync("ticks");
        await watcher.ReceiveTextAsync();
        var onB = await b.ConnectAsync();
        await onB.SubscribeAsync("ticks");
        await onB.ReceiveTextAsync();

        // Events keep coming through node a while node b crashes and comes back on the same port.
        using var stop = new CancellationTokenSource();
        var sent = 0;
        var publisher = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await a.TriggerAsync("ticks", "Tick", sent.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sent++;
            }
        });
        await Task.Delay(300);
        b.Kill();
        await onB.DisposeAsync();
        var restarted = await cluster.StartAsync("b2", b.Port);
        await using var reconnected = await restarted.ConnectAsync();
        await reconnected.SubscribeAsync("ticks");
        Assert.Contains("subscription_succeeded", await reconnected.ReceiveTextAsync());
        await Task.Delay(300);
        await stop.CancelAsync();
        await publisher;

        // Node a's subscriber saw every event, in order; the reconnected client gets new events again.
        for (var i = 0; i < sent; i++)
            Assert.Equal(i.ToString(System.Globalization.CultureInfo.InvariantCulture), (string?)(await watcher.ReceiveAsync())["data"]);
        await a.TriggerAsync("ticks", "Tick", "after");
        string? last;
        do
            last = (string?)(await reconnected.ReceiveAsync())["data"];
        while (last != "after");
        Assert.True(sent > 10, $"only {sent} events were sent during the restart");
    }

    /// <summary>
    /// MAJ-2 of the M12 review: a node whose heartbeat lapses past the TTL is reaped while its sockets stay open.
    /// When it heartbeats again it puts its members and counts back and announces its users again, and when its
    /// socket really leaves, the departure is announced once.
    /// </summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_paused_node_restores_its_members_and_counts_when_it_heartbeats_again(string kind)
    {
        await using var cluster = await Cluster.CreateAsync(kind);
        var a = await cluster.StartAsync("a");
        var b = await cluster.StartAsync("b");
        var ada = await a.ConnectAsync();
        await using var bob = await b.ConnectAsync();
        var adaData = """{"user_id":"1","user_info":{"name":"Ada"}}""";
        var bobData = """{"user_id":"2"}""";
        await ada.SubscribeAsync("presence-room", Auth(ada, "presence-room", adaData), adaData);
        await ada.ReceiveTextAsync();
        await bob.SubscribeAsync("presence-room", Auth(bob, "presence-room", bobData), bobData);
        await bob.ReceiveTextAsync();
        await ada.ReceiveTextAsync();
        var app = TestBroadcastServer.AppId;
        async Task<string> Get(NodeProcess node, string path, params KeyValuePair<string, string>[] extra)
            => await (await node.ApiAsync(HttpMethod.Get, $"/apps/{app}/{path}", extra: extra)).Content.ReadAsStringAsync();

        // a stops heartbeating: after the 2 s TTL, b reaps it and announces Ada's departure, though Ada is connected.
        await a.PauseAsync();
        const string removed = """{"event":"pusher_internal:member_removed","data":"{\"user_id\":\"1\"}","channel":"presence-room"}""";
        Assert.Equal(removed, await bob.ReceiveTextAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(removed, await ada.ReceiveTextAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("""{"users":[{"id":"2"}]}""", await Get(b, "channels/presence-room/users"));
        Assert.Equal("""{"connections":1}""", await Get(b, "connections"));

        // a beats again: it finds it was reaped, restores its state and announces Ada again, to everyone.
        await a.ResumeAsync();
        const string added = """{"event":"pusher_internal:member_added","data":"{\"user_id\":\"1\",\"user_info\":{\"name\":\"Ada\"}}","channel":"presence-room"}""";
        Assert.Equal(added, await bob.ReceiveTextAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(added, await ada.ReceiveTextAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("""{"users":[{"id":"2"},{"id":"1"}]}""", await Get(b, "channels/presence-room/users"));
        Assert.Equal("""{"connections":2}""", await Get(b, "connections"));
        Assert.Equal("""{"occupied":true,"user_count":2}""", await Get(b, "channels/presence-room", new KeyValuePair<string, string>("info", "user_count")));
        Assert.Equal("""{"channels":{"presence-room":{}}}""", await Get(b, "channels"));
        Assert.Equal("""{"connections":2}""", await Get(a, "connections"));

        // Ada really leaves: one member_removed, and nothing more over several heartbeats and reaper runs.
        await ada.DisposeAsync();
        Assert.Equal(removed, await bob.ReceiveTextAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await bob.NothingWithinAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("""{"users":[{"id":"2"}]}""", await Get(b, "channels/presence-room/users"));
        Assert.Equal("""{"connections":1}""", await Get(a, "connections"));
    }

    private static string Auth(PusherTestClient client, string channel, string data)
        => BroadcastSignatures.ChannelAuth(TestBroadcastServer.Key, TestBroadcastServer.Secret, client.SocketId, channel, data);
}
