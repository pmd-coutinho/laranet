using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Broadcasting.PostgreSql;
using LaraNet.Broadcasting.Redis;
using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Publishing.Data;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>Thrown by <see cref="FaultyScaling"/>: a Redis or PostgreSQL outage.</summary>
public sealed class SimulatedOutageException() : Exception("simulated outage");

/// <summary>Wraps a real scaling and fails its calls on demand (fault injection for the M12 review fixes).</summary>
public sealed class FaultyScaling(IBroadcastScaling inner) : IBroadcastScaling
{
    /// <summary>Joins and leaves throw.</summary>
    public volatile bool FailPresence;

    /// <summary>Publishes throw.</summary>
    public volatile bool FailPublish;

    /// <summary>Reports itself as distributed though the inner scaling is not (a local scaling then acts as the pub/sub).</summary>
    public bool ForceDistributed { get; init; }

    /// <summary>How many times the channel counts were read.</summary>
    public int CountReads;

    public string NodeId => inner.NodeId;
    public bool IsDistributed => ForceDistributed || inner.IsDistributed;
    public Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken) => inner.StartAsync(onMessage, cancellationToken);
    public Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        => FailPublish ? throw new SimulatedOutageException() : inner.PublishAsync(message, cancellationToken);
    public Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken)
        => FailPresence ? throw new SimulatedOutageException() : inner.JoinPresenceAsync(appId, channel, entry, maxMembers, cancellationToken);
    public Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken)
        => FailPresence ? throw new SimulatedOutageException() : inner.LeavePresenceAsync(appId, channel, socketId, userKey, at, cancellationToken);
    public Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken) => inner.PresenceAsync(appId, channel, cancellationToken);
    public void AdjustChannel(string appId, string channel, int delta) => inner.AdjustChannel(appId, channel, delta);
    public void AdjustConnections(string appId, int delta) => inner.AdjustConnections(appId, delta);
    public Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref CountReads);
        return inner.ChannelCountsAsync(appId, cancellationToken);
    }
    public Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken) => inner.ConnectionCountAsync(appId, cancellationToken);
    public Task<bool> HeartbeatAsync(CancellationToken cancellationToken) => inner.HeartbeatAsync(cancellationToken);
    public Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken) => inner.RestorePresenceAsync(presence, cancellationToken);
    public void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections) => inner.RestoreCounts(channels, connections);
    public Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken) => inner.ReapDeadNodesAsync(cancellationToken);
    public Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken) => inner.LeaveClusterAsync(cancellationToken);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>
/// Forwards a Redis connection, and parks any caller right after an <c>HGETALL</c> until released: a reaper that
/// reads a presence hash, then deletes from it in a second call, is held between the two (MIN-4). A removal done in
/// one Lua script never parks.
/// </summary>
public class PausingRedis : System.Reflection.DispatchProxy
{
    private object _inner = null!;
    private PausingRedis _owner = null!;

    /// <summary>Set when a caller is parked after an HGETALL.</summary>
    public TaskCompletionSource Parked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed to let the parked caller go on.</summary>
    public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Reset()
    {
        Parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static (IConnectionMultiplexer Connection, PausingRedis Control) Wrap(IConnectionMultiplexer inner)
    {
        var proxy = Create<IConnectionMultiplexer, PausingRedis>();
        var control = (PausingRedis)(object)proxy;
        control._inner = inner;
        control._owner = control;
        return (proxy, control);
    }

    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        try
        {
            var result = method!.Invoke(_inner, args);
            if (method.Name == nameof(IConnectionMultiplexer.GetDatabase) && result is IDatabase database)
            {
                var proxy = Create<IDatabase, PausingRedis>();
                var forward = (PausingRedis)(object)proxy;
                forward._inner = database;
                forward._owner = _owner;
                return proxy;
            }
            if (method.Name == nameof(IDatabase.HashGetAllAsync) && result is Task<HashEntry[]> read)
                return ParkAfter(read);
            return result;
        }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
        {
            throw error.InnerException;
        }
    }

    private async Task<HashEntry[]> ParkAfter(Task<HashEntry[]> read)
    {
        var entries = await read.ConfigureAwait(false);
        _owner.Parked.TrySetResult();
        await _owner.Release.Task.ConfigureAwait(false);
        return entries;
    }
}

/// <summary>A shared store for in-process tests: in memory, Redis (database 6, a unique prefix) or a PostgreSQL schema.</summary>
internal sealed class ScalingStore : IAsyncDisposable
{
    private readonly List<Func<ValueTask>> _cleanup = [];
    private ConnectionMultiplexer? _redis;
    private NpgsqlDataSource? _dataSource;

    public string Kind { get; private init; } = "";
    public string Prefix { get; } = "m12r_" + Guid.NewGuid().ToString("N")[..10];

    public static async Task<ScalingStore> CreateAsync(string kind)
    {
        var store = new ScalingStore { Kind = kind };
        if (kind == "redis")
        {
            store._redis = await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration + ",allowAdmin=true");
        }
        else if (kind == "postgres")
        {
            var schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
            store._cleanup.Add(() => schema.DisposeAsync());
            store._dataSource = NpgsqlDataSource.Create(schema.ConnectionString);
        }
        return store;
    }

    /// <summary>Set by <see cref="Create"/> with <c>pausing</c>: holds that node's Redis calls after an HGETALL.</summary>
    public PausingRedis? Pausing { get; private set; }

    /// <summary>A scaling for one node of this store.</summary>
    public IBroadcastScaling Create(string node = "n1", TimeSpan? ttl = null, bool pausing = false) => Kind switch
    {
        "redis" => new RedisBroadcastScaling(pausing ? PausingConnection() : _redis!, new RedisBroadcastScalingOptions
        {
            Channel = Prefix, Prefix = Prefix, Database = 6, NodeId = node, NodeTimeToLive = ttl ?? TimeSpan.FromSeconds(15),
        }),
        "postgres" => new PostgresBroadcastScaling(_dataSource!, new PostgresBroadcastScalingOptions
        {
            Channel = Prefix, NodeId = node, NodeTimeToLive = ttl ?? TimeSpan.FromSeconds(15),
        }),
        _ => new LocalBroadcastScaling(),
    };

    private IConnectionMultiplexer PausingConnection()
    {
        var (connection, control) = PausingRedis.Wrap(_redis!);
        Pausing = control;
        return connection;
    }

    /// <summary>A connection to this store's PostgreSQL schema.</summary>
    public async Task<NpgsqlConnection> OpenConnectionAsync() => await _dataSource!.OpenConnectionAsync();

    public async Task EnsureTablesAsync()
    {
        if (Kind == "postgres")
            await ((PostgresBroadcastScaling)Create()).EnsureTablesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            var keys = new List<RedisKey>();
            foreach (var endpoint in _redis.GetEndPoints())
                await foreach (var key in _redis.GetServer(endpoint).KeysAsync(6, Prefix + "*"))
                    keys.Add(key);
            if (keys.Count > 0)
                await _redis.GetDatabase(6).KeyDeleteAsync([.. keys]);
            await _redis.DisposeAsync();
        }
        if (_dataSource is not null)
            await _dataSource.DisposeAsync();
        foreach (var cleanup in _cleanup)
            await cleanup();
    }
}

/// <summary>Records log entries (for the startup and drop warnings).</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
            Entries.Add((logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// One test (or more) per finding of the M12 adversarial review (docs/evidence/m12-review/findings.md); each fails
/// on the code as reviewed. The paused-node tests (MAJ-2) are in <see cref="MultiNodeM12Tests"/>.
/// </summary>
public sealed class ReviewFixesM12Tests
{
    private const string App = TestBroadcastServer.AppId;

    public static TheoryData<string> Stores => new() { "local", "redis", "postgres" };

    public static TheoryData<string> SharedStores => new() { "redis", "postgres" };

    private static void FastTimers(BroadcastServerOptions options)
    {
        options.MaintenanceInterval = TimeSpan.FromMilliseconds(200);
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
    }

    private static string Auth(TestBroadcastServer server, PusherTestClient client, string channel, string? data = null)
        => server.Auth(client.SocketId, channel, data);

    private static bool HoldsSubscription(TestBroadcastServer server, string socketId)
        => server.Server.ChannelsOf(App).Values.Any(c => c.Subscriptions.Any(s => s.Connection.Id == socketId));

    // ------------------------------------------------------------------ MAJ-1

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task MAJ1_closing_cleans_up_locally_when_the_store_fails_and_the_leave_is_retried(string kind)
    {
        await using var store = await ScalingStore.CreateAsync(kind);
        var inner = store.Create();
        var faulty = new FaultyScaling(inner);
        await using var server = await TestBroadcastServer.StartAsync(options: FastTimers, scaling: faulty);
        await using var watcher = await server.ConnectAsync();
        const string watcherData = """{"user_id":"2"}""";
        await watcher.SubscribeAsync("presence-room", Auth(server, watcher, "presence-room", watcherData), watcherData);
        await watcher.ReceiveTextAsync();
        // The watcher's member_added comes back through the pub/sub after its subscription succeeds: let it pass.
        await Task.Delay(300);
        var target = await server.ConnectAsync();
        const string targetData = """{"user_id":"1"}""";
        await target.SubscribeAsync("presence-room", Auth(server, target, "presence-room", targetData), targetData);
        Assert.Contains("subscription_succeeded", await target.ReceiveTextAsync());
        Assert.Contains("member_added", await watcher.ReceiveTextAsync());
        foreach (var channel in new[] { "pub-a", "pub-b", "pub-c" })
        {
            await target.SubscribeAsync(channel);
            Assert.Contains("subscription_succeeded", await target.ReceiveTextAsync());
        }

        // The store goes down and the socket closes: every local subscription goes anyway.
        faulty.FailPresence = true;
        var targetId = target.SocketId;
        await target.DisposeAsync();
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() =>
            server.Server.LocalConnectionCount(App) == 1 && !HoldsSubscription(server, targetId));
        Assert.Equal(["presence-room"], server.Server.ChannelsOf(App).Keys.Order().ToArray());

        // The shared presence row stays until the store answers; the leave waits for a retry.
        Assert.True(await watcher.NothingWithinAsync(TimeSpan.FromMilliseconds(400)));
        Assert.Equal(2, (await inner.PresenceAsync(App, "presence-room", CancellationToken.None)).Count);

        // The store is back: the retried leave removes the row and announces the departure, once.
        faulty.FailPresence = false;
        Assert.Equal("""{"event":"pusher_internal:member_removed","data":"{\"user_id\":\"1\"}","channel":"presence-room"}""",
            await watcher.ReceiveTextAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(await inner.PresenceAsync(App, "presence-room", CancellationToken.None));
        Assert.True(await watcher.NothingWithinAsync(TimeSpan.FromMilliseconds(600)));
        Assert.Equal(0, server.Server.PendingRetries);
        Assert.Equal("""{"channels":{"presence-room":{}}}""",
            await (await server.ApiAsync(HttpMethod.Get, $"/apps/{App}/channels")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MAJ1_a_failed_publish_answers_4200_and_the_connection_stays_open()
    {
        var faulty = new FaultyScaling(new LocalBroadcastScaling()) { ForceDistributed = true };
        await using var server = await TestBroadcastServer.StartAsync(scaling: faulty);
        await using var a = await server.ConnectAsync();
        await using var b = await server.ConnectAsync();
        foreach (var client in new[] { a, b })
        {
            await client.SubscribeAsync("private-chat", Auth(server, client, "private-chat"));
            Assert.Contains("subscription_succeeded", await client.ReceiveTextAsync());
        }

        faulty.FailPublish = true;
        await a.SendAsync("""{"event":"client-typing","channel":"private-chat","data":{"n":1}}""");
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4200,\"message\":\"Invalid message format\"}"}""", await a.ReceiveTextAsync());
        await a.SendAsync("""{"event":"pusher:ping"}""");
        Assert.Equal("""{"event":"pusher:pong"}""", await a.ReceiveTextAsync());

        faulty.FailPublish = false;
        await a.SendAsync("""{"event":"client-typing","channel":"private-chat","data":{"n":2}}""");
        Assert.Equal("""{"event":"client-typing","channel":"private-chat","data":{"n":2}}""", await b.ReceiveTextAsync());
    }

    [Fact]
    public async Task MAJ1_a_failed_join_answers_4200_and_leaves_no_ghost_member()
    {
        var local = new LocalBroadcastScaling();
        var faulty = new FaultyScaling(local);
        await using var server = await TestBroadcastServer.StartAsync(options: FastTimers, scaling: faulty);
        await using var a = await server.ConnectAsync();
        const string data = """{"user_id":"1"}""";
        faulty.FailPresence = true;
        await a.SubscribeAsync("presence-room", Auth(server, a, "presence-room", data), data);
        Assert.Equal("""{"event":"pusher:error","data":"{\"code\":4200,\"message\":\"Invalid message format\"}"}""", await a.ReceiveTextAsync());
        Assert.False(HoldsSubscription(server, a.SocketId));
        await a.SendAsync("""{"event":"pusher:ping"}""");
        Assert.Equal("""{"event":"pusher:pong"}""", await a.ReceiveTextAsync());

        // Subscribing again once the store is back works; the retried leave of the failed join spares the new row.
        faulty.FailPresence = false;
        await a.SubscribeAsync("presence-room", Auth(server, a, "presence-room", data), data);
        Assert.Contains("\"count\\\":1", await a.ReceiveTextAsync());
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.PendingRetries == 0);
        await Task.Delay(400);
        Assert.Single(await local.PresenceAsync(App, "presence-room", CancellationToken.None));
    }

    // ------------------------------------------------------------------ MAJ-2 (store level; the paused nodes are in MultiNodeM12Tests)

    [Theory]
    [MemberData(nameof(SharedStores))]
    public async Task MAJ2_the_heartbeat_tells_a_reaped_node_and_the_restore_announces_only_missing_users(string kind)
    {
        await using var store = await ScalingStore.CreateAsync(kind);
        await store.EnsureTablesAsync();
        var lapsed = store.Create("lapsed", TimeSpan.FromSeconds(-10));
        var live = store.Create("live");
        Assert.True(await live.HeartbeatAsync(CancellationToken.None));   // new
        Assert.False(await live.HeartbeatAsync(CancellationToken.None));  // still registered
        Assert.True(await lapsed.HeartbeatAsync(CancellationToken.None));
        var ada = new PresenceEntry("lapsed", "1.1", "1", """{"user_id":"1"}""", 1);
        var bob = new PresenceEntry("lapsed", "2.2", "2", """{"user_id":"2"}""", 2);
        var bobElsewhere = new PresenceEntry("live", "3.3", "2", """{"user_id":"2"}""", 3);
        await lapsed.JoinPresenceAsync(App, "presence-room", ada, 0, CancellationToken.None);
        await lapsed.JoinPresenceAsync(App, "presence-room", bob, 0, CancellationToken.None);
        await live.JoinPresenceAsync(App, "presence-room", bobElsewhere, 0, CancellationToken.None);

        // The reaper removes the lapsed node: only Ada is orphaned (Bob has another socket).
        var orphans = await live.ReapDeadNodesAsync(CancellationToken.None);
        Assert.Equal(["""{"user_id":"1"}"""], orphans.Select(o => o.MemberJson).ToArray());
        Assert.Empty(await live.ReapDeadNodesAsync(CancellationToken.None));

        // Its own socket leaving afterwards is not announced again: the reaper already did.
        Assert.False(await lapsed.LeavePresenceAsync(App, "presence-room", "2.2", "2", 2, CancellationToken.None));

        // It beats again (TTL back to normal) and learns it was reaped; the restore re-adds Ada and announces her.
        var back = store.Create("lapsed");
        Assert.True(await back.HeartbeatAsync(CancellationToken.None));
        var added = await back.RestorePresenceAsync([new NodePresence(App, "presence-room", ada)], CancellationToken.None);
        Assert.Equal("1.1", Assert.Single(added).Entry.SocketId);
        Assert.Empty(await back.RestorePresenceAsync([new NodePresence(App, "presence-room", ada)], CancellationToken.None));
        var members = await live.PresenceAsync(App, "presence-room", CancellationToken.None);
        Assert.Equal(["3.3", "1.1"], members.Select(m => m.SocketId).ToArray());
    }

    // ------------------------------------------------------------------ MAJ-3

    [Fact]
    public async Task MAJ3_two_hundred_concurrent_opens_admit_exactly_max_connections()
    {
        // 200 opens in concurrent waves of 50, below macOS's default listen backlog (kern.ipc.somaxconn = 128), which
        // resets the connections beyond it. Admitted connections stay open across waves, so every later open is refused.
        const int totalOpens = 200;
        const int waveSize = 50;
        await using var server = await TestBroadcastServer.StartAsync(app => new BroadcastApplication { Id = app.Id, Key = app.Key, Secret = app.Secret, MaxConnections = 10 });
        var results = new List<(PusherTestClient Client, string First)>(totalOpens);
        try
        {
            for (var opened = 0; opened < totalOpens; opened += waveSize)
                results.AddRange(await OpenWaveAsync(server, Math.Min(waveSize, totalOpens - opened)));

            Assert.Equal(10, results.Count(r => IsEstablished(r.First)));
            Assert.Equal(190, results.Count(r => r.First == """{"event":"pusher:error","data":"{\"code\":4004,\"message\":\"Application is over connection quota\"}"}"""));
            Assert.Equal(10, server.Server.LocalConnectionCount(App));
            var refused = results.First(r => r.First.Contains("4004", StringComparison.Ordinal)).Client;
            Assert.Equal(4004, await refused.ReceiveCloseAsync());
        }
        finally
        {
            foreach (var (client, _) in results)
                await client.DisposeAsync();
        }
        // Closed connections give their slots back.
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.LocalConnectionCount(App) == 0);

        // Only the first wave races for the slots, and one race rarely exposes a check-then-increment that is not
        // atomic (on Linux, 0 of 40 runs caught one). So race again: in each round a full wave contends for the 10
        // slots and holds what it gets until it is counted (100 rounds caught that mutant in 16 of 20 runs).
        for (var round = 0; round < 100; round++)
        {
            var wave = await OpenWaveAsync(server, waveSize);
            try
            {
                Assert.Equal(10, wave.Count(r => IsEstablished(r.First)));
            }
            finally
            {
                foreach (var (client, _) in wave)
                    await client.DisposeAsync();
            }
            await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.LocalConnectionCount(App) == 0);
        }
        await using var again = await server.ConnectAsync();
        Assert.NotEmpty(again.SocketId);

        static bool IsEstablished(string first) => first.Contains("connection_established", StringComparison.Ordinal);
    }

    /// <summary>Opens <paramref name="count"/> connections at once and reads each one's first message.</summary>
    private static Task<(PusherTestClient Client, string First)[]> OpenWaveAsync(TestBroadcastServer server, int count)
        => Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            var client = await PusherTestClient.ConnectAsync(server.SocketUri, expectEstablished: false);
            return (Client: client, First: await client.ReceiveTextAsync());
        })));

    // ------------------------------------------------------------------ MIN-1

    public sealed record EmptyMember;

    private static ServiceProvider FalsyServices()
    {
        var services = new ServiceCollection();
        services.AddBroadcasting(o =>
        {
            o.JsonTypeInfoResolver = ReviewFixesJsonContext.Default;
            o.Extend("test", _ => new RecordingBroadcaster(), new BroadcastCredentials("test-key", "test-secret"));
            o.Default = "test";
            o.Channels(c => c
                .Channel<ApiUser>("falsy.{kind}", (user, ctx) => ctx["kind"] switch
                {
                    "object" or "next" => ChannelAuthorization.Member(new JsonObject()),
                    "array" => ChannelAuthorization.Member(new JsonArray()),
                    "empty" => ChannelAuthorization.Member(""),
                    "zero" => ChannelAuthorization.Member(0),
                    "zero-string" => ChannelAuthorization.Member("0"),
                    "false" => ChannelAuthorization.Member(JsonValue.Create(false)),
                    "record" => ChannelAuthorization.Member(new EmptyMember()),
                    _ => ChannelAuthorization.Member("ok"),
                })
                // Laravel tries the next matching rule after a falsy result.
                .Channel<ApiUser>("falsy.{kind}", (user, ctx) => ctx["kind"] == "next" ? ChannelAuthorization.Allow : ChannelAuthorization.Pass)
                .Map());
        });
        services.AddSingleton<IRouteModelBinder<ApiNote, int>, ApiNoteBinder>();
        return services.BuildServiceProvider();
    }

    private static async Task<(int Status, string Body)> AuthAsync(IServiceProvider services, string channel)
    {
        var request = Request.Create("POST", "/broadcasting/auth", $"socket_id=123.456&channel_name={Uri.EscapeDataString(channel)}",
            new() { ["Content-Type"] = "application/x-www-form-urlencoded" });
        request.Services = services;
        request.SetItem(AuthRequestExtensions.UserItemKey, new ApiUser(7, "ada"));
        var response = await BroadcastingAuthRoutes.AuthenticateAsync(request);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Theory]
    [InlineData("object")]
    [InlineData("array")]
    [InlineData("empty")]
    [InlineData("zero")]
    [InlineData("zero-string")]
    [InlineData("false")]
    [InlineData("record")]
    public async Task MIN1_falsy_member_info_denies_like_laravel(string kind)
    {
        await using var services = FalsyServices();
        Assert.Equal(403, (await AuthAsync(services, "presence-falsy." + kind)).Status);
    }

    [Fact]
    public async Task MIN1_truthy_member_info_allows_and_a_falsy_result_falls_through_to_the_next_rule()
    {
        await using var services = FalsyServices();
        var ok = await AuthAsync(services, "presence-falsy.ok");
        Assert.Equal(200, ok.Status);
        Assert.Contains("""\"user_info\":\"ok\" """.TrimEnd(), ok.Body);
        var next = await AuthAsync(services, "presence-falsy.next");
        Assert.Equal(200, next.Status);
        Assert.Contains("""\"user_info\":true""", next.Body);
    }

    // ------------------------------------------------------------------ NIT-1

    [Fact]
    public async Task NIT1_a_generated_Can_rule_without_a_registered_policy_denies_with_403()
    {
        await using var services = FalsyServices();
        Assert.Equal(403, (await AuthAsync(services, "private-notes.1")).Status);
    }

    // ------------------------------------------------------------------ MIN-2

    [Fact]
    public async Task MIN2_channel_data_on_a_public_channel_is_ignored_so_client_events_carry_no_forged_user_id()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var a = await server.ConnectAsync();
        await using var b = await server.ConnectAsync();
        await a.SubscribeAsync("public", channelData: """{"user_id":"admin"}""");
        Assert.Contains("subscription_succeeded", await a.ReceiveTextAsync());
        await b.SubscribeAsync("public");
        Assert.Contains("subscription_succeeded", await b.ReceiveTextAsync());
        // Client events on public channels are relayed, as Reverb 1.15.0 does, but without a user_id.
        await a.SendAsync("""{"event":"client-msg","channel":"public","data":{"text":"hi"}}""");
        Assert.Equal("""{"event":"client-msg","channel":"public","data":{"text":"hi"}}""", await b.ReceiveTextAsync());
        Assert.Null(server.Server.ChannelsOf(App)["public"].Find(a.SocketId)!.UserId);
    }

    // ------------------------------------------------------------------ MIN-3

    [InertiaPageGeneratorM11Tests.NodeFact]
    public async Task MIN3_pusher_js_reconnects_after_a_rate_limit_termination()
    {
        await using var server = await TestBroadcastServer.StartAsync(app => new BroadcastApplication
        {
            Id = app.Id, Key = app.Key, Secret = app.Secret,
            RateLimiting = new RateLimiting { Enabled = true, MaxAttempts = 2, TerminateOnLimit = true },
        });
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
            directory = directory.Parent;
        var modules = Path.Combine(directory!.FullName, "samples", "Publishing", "Publishing.App", "node_modules");
        var script = Path.Combine(directory.FullName, "tests", "LaraNet.Tests", "Broadcasting", "pusher-reconnect.mjs");
        using var node = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("LARANET_NODE") ?? "node")
        {
            ArgumentList = { script, modules, server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), TestBroadcastServer.Key },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = await node.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await node.WaitForExitAsync();
        var result = JsonNode.Parse(output.Trim().Split('\n')[^1])!;
        Assert.True((bool)result["reconnected"]!, output + await node.StandardError.ReadToEndAsync());
        Assert.Contains("4301", result["errors"]!.ToJsonString());
    }

    // ------------------------------------------------------------------ MIN-4

    /// <summary>
    /// A user on a dead node and on a live one: the live socket leaves (or joins) while the reaper runs. Exactly one
    /// of the two may announce the change, whatever the interleaving (the reaper used to work from a stale snapshot,
    /// and on PostgreSQL without the channel locks). On PostgreSQL the two run at once, many times; on Redis the
    /// reaper is parked after any HGETALL, which puts the other call inside a read-then-delete window if there is one.
    /// </summary>
    [Theory]
    [MemberData(nameof(SharedStores))]
    public async Task MIN4_the_reaper_and_a_concurrent_leave_or_join_announce_a_change_exactly_once(string kind)
    {
        await using var store = await ScalingStore.CreateAsync(kind);
        await store.EnsureTablesAsync();
        // Long TTLs: the live nodes beat once, and must stay alive however long the loop takes under load (V1-MIN-11:
        // with the default 15 s, a slow full-suite run legitimately reaped the live node too).
        var live = store.Create("live", TimeSpan.FromMinutes(10));
        var reaper = store.Create("reaper", TimeSpan.FromMinutes(10), pausing: kind == "redis");
        await live.HeartbeatAsync(CancellationToken.None);
        await reaper.HeartbeatAsync(CancellationToken.None);
        var failures = new List<string>();
        for (var i = 0; i < (kind == "redis" ? 20 : 80); i++)
        {
            var channel = "presence-race-" + i;
            // And they beat every iteration, so liveness never depends on how long the loop has run.
            await live.HeartbeatAsync(CancellationToken.None);
            await reaper.HeartbeatAsync(CancellationToken.None);
            var dead = store.Create("dead" + i, TimeSpan.FromSeconds(-10));
            await dead.HeartbeatAsync(CancellationToken.None);
            await dead.JoinPresenceAsync(App, channel, new PresenceEntry("dead" + i, "1.1", "u", """{"user_id":"u"}""", 1), 0, CancellationToken.None);
            var leaving = i % 2 == 0;
            if (leaving)
                await live.JoinPresenceAsync(App, channel, new PresenceEntry("live", "2.2", "u", """{"user_id":"u"}""", 2), 0, CancellationToken.None);
            store.Pausing?.Reset();

            // The reaper starts; the other call runs as soon as the reaper is parked, or at once (PostgreSQL).
            using var go = new Barrier(2);
            var reap = Task.Run(() => { go.SignalAndWait(); return reaper.ReapDeadNodesAsync(CancellationToken.None); });
            var other = Task.Run(async () =>
            {
                go.SignalAndWait();
                if (store.Pausing is { } pausing)
                    await Task.WhenAny(pausing.Parked.Task, reap);
                try
                {
                    return leaving
                        ? await live.LeavePresenceAsync(App, channel, "2.2", "u", 2, CancellationToken.None) ? 1 : 0
                        : (await live.JoinPresenceAsync(App, channel, new PresenceEntry("live", "2.2", "u", """{"user_id":"u"}""", 2), 0, CancellationToken.None)).UserWasPresent ? 0 : 1;
                }
                finally
                {
                    store.Pausing?.Release.TrySetResult();
                }
            });
            var announced = await other;
            var removed = (await reap).Count(o => o.Channel == channel);
            if (leaving && announced + removed != 1)
                failures.Add($"{channel}: the leave and the reaper announced {announced + removed} departures");
            if (!leaving && removed != announced)
                failures.Add($"{channel}: the reaper announced {removed} departures, the join {announced} arrivals");
        }
        Assert.Empty(failures);
    }

    // ------------------------------------------------------------------ MIN-5

    [Fact]
    public async Task MIN5_a_body_that_differs_from_the_signed_one_is_refused()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var client = await server.ConnectAsync();
        await client.SubscribeAsync("orders");
        await client.ReceiveTextAsync();
        var path = $"/apps/{App}/events";
        var signed = Encoding.UTF8.GetBytes("""{"name":"Paid","data":"{}","channel":"orders"}""");
        var tampered = Encoding.UTF8.GetBytes("""{"name":"Refunded","data":"{}","channel":"orders"}""");
        var parameters = BroadcastSignatures.SignRequest(TestBroadcastServer.Key, TestBroadcastServer.Secret, "POST", path, signed, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var http = new HttpClient { BaseAddress = server.HttpBase };
        var query = string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        var response = await http.PostAsync(path + "?" + query, new ByteArrayContent(tampered) { Headers = { ContentType = new("application/json") } });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Authentication signature invalid.", await response.Content.ReadAsStringAsync());
        Assert.True(await client.NothingWithinAsync(TimeSpan.FromMilliseconds(300)));
        // The signed body itself goes through.
        response = await http.PostAsync(path + "?" + query, new ByteArrayContent(signed) { Headers = { ContentType = new("application/json") } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ------------------------------------------------------------------ MIN-7

    [Fact]
    public async Task MIN7_the_in_memory_queue_warns_at_startup_and_a_custom_queue_does_not()
    {
        var options = new BroadcastingOptions();
        var queue = new BackgroundBroadcastQueue(options);
        var logger = new ListLogger<BroadcastQueueWorker>();
        var worker = new BroadcastQueueWorker(queue, new NullManager(), logger, queue);
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("lost if the process stops or crashes", StringComparison.Ordinal));

        var quiet = new ListLogger<BroadcastQueueWorker>();
        var durable = new BroadcastQueueWorker(new BackgroundBroadcastQueue(options), new NullManager(), quiet, new DurableQueue());
        await durable.StartAsync(CancellationToken.None);
        await durable.StopAsync(CancellationToken.None);
        Assert.DoesNotContain(quiet.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task MIN7_a_full_queue_drops_the_broadcast_after_a_bounded_wait_instead_of_blocking()
    {
        var logger = new ListLogger<BackgroundBroadcastQueue>();
        var queue = new BackgroundBroadcastQueue(new BroadcastingOptions { QueueCapacity = 1, QueueFullWait = TimeSpan.FromMilliseconds(100) }, logger);
        await queue.EnqueueAsync(new QueuedBroadcast(new OrderShippedQueued(1), null, null));
        await queue.EnqueueAsync(new QueuedBroadcast(new OrderShippedQueued(2), null, null)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, queue.Dropped);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("dropped", StringComparison.Ordinal));
    }

    private sealed class DurableQueue : IBroadcastQueue
    {
        public ValueTask EnqueueAsync(QueuedBroadcast broadcast, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class NullManager : IBroadcastManager
    {
        public BroadcastChannels Channels { get; } = new();
        public BroadcastingOptions Options { get; } = new();
        public IBroadcaster Connection(string? name = null) => throw new NotSupportedException();
        public PendingBroadcast Event(IShouldBroadcast @event) => throw new NotSupportedException();
        public Task QueueAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task BroadcastNowAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public AnonymousEvent On(params Channel[] channels) => throw new NotSupportedException();
        public AnonymousEvent Private(string channel) => throw new NotSupportedException();
        public AnonymousEvent Presence(string channel) => throw new NotSupportedException();
        public string? Socket(Request request) => null;
    }

    // ------------------------------------------------------------------ MIN-8

    [Fact]
    public async Task MIN8_the_channel_list_reads_the_counts_once()
    {
        var faulty = new FaultyScaling(new LocalBroadcastScaling()) { ForceDistributed = true };
        await using var server = await TestBroadcastServer.StartAsync(scaling: faulty);
        await using var client = await server.ConnectAsync();
        for (var i = 0; i < 5; i++)
        {
            await client.SubscribeAsync("room-" + i);
            await client.ReceiveTextAsync();
        }
        Volatile.Write(ref faulty.CountReads, 0);
        var body = await (await server.ApiAsync(HttpMethod.Get, $"/apps/{App}/channels", extra: [new("info", "subscription_count")])).Content.ReadAsStringAsync();
        Assert.Equal("""{"channels":{"room-0":{"subscription_count":1},"room-1":{"subscription_count":1},"room-2":{"subscription_count":1},"room-3":{"subscription_count":1},"room-4":{"subscription_count":1}}}""", body);
        Assert.Equal(1, Volatile.Read(ref faulty.CountReads));
    }
}

// ------------------------------------------------------------------ fixtures

public sealed record ApiNote(int Id);

public sealed class ApiNoteBinder : IRouteModelBinder<ApiNote, int>
{
    public ValueTask<ApiNote?> BindAsync(int key, CancellationToken ct = default) => ValueTask.FromResult<ApiNote?>(new ApiNote(key));
}

/// <summary>A [Can] rule on a model with no registered policy (NIT-1).</summary>
[BroadcastChannel("notes.{note:int}")]
public sealed class NoteChannel
{
    [Can<ApiUser>("view", nameof(note))]
    public bool Join(ApiUser user, ApiNote note) => true;
}

[JsonSerializable(typeof(ReviewFixesM12Tests.EmptyMember))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
internal sealed partial class ReviewFixesJsonContext : JsonSerializerContext;
