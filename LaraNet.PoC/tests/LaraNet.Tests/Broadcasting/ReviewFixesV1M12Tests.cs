using System.Text.Json.Nodes;
using LaraNet.Broadcasting.PostgreSql;
using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>A point a call stops at until the test lets it go: armed once, then entered and released.</summary>
public sealed class CallGate
{
    private volatile bool _armed;

    public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The next call that passes stops.</summary>
    public void Arm()
    {
        Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _armed = true;
    }

    public async Task PassAsync()
    {
        if (!_armed)
            return;
        _armed = false;
        Entered.TrySetResult();
        await Release.Task.ConfigureAwait(false);
    }
}

/// <summary>
/// Wraps a real scaling: joins and leaves can fail, a join can stop after its write (before its reply), and a restore
/// can stop before it writes (the windows of V1-MIN-9 and V1-NIT-4).
/// </summary>
public sealed class GatedScaling(IBroadcastScaling inner) : IBroadcastScaling
{
    public volatile bool FailPresence;

    /// <summary>Stops a join after the store wrote it, before the server hears back.</summary>
    public CallGate AfterJoinWrite { get; } = new();

    /// <summary>Stops a restore before it writes anything.</summary>
    public CallGate BeforeRestore { get; } = new();

    public string NodeId => inner.NodeId;
    public bool IsDistributed => inner.IsDistributed;
    public Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken) => inner.StartAsync(onMessage, cancellationToken);
    public Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) => inner.PublishAsync(message, cancellationToken);
    public async Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken)
    {
        if (FailPresence)
            throw new SimulatedOutageException();
        var result = await inner.JoinPresenceAsync(appId, channel, entry, maxMembers, cancellationToken);
        await AfterJoinWrite.PassAsync();
        return result;
    }
    public Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken)
        => FailPresence ? throw new SimulatedOutageException() : inner.LeavePresenceAsync(appId, channel, socketId, userKey, at, cancellationToken);
    public Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken) => inner.PresenceAsync(appId, channel, cancellationToken);
    public void AdjustChannel(string appId, string channel, int delta) => inner.AdjustChannel(appId, channel, delta);
    public void AdjustConnections(string appId, int delta) => inner.AdjustConnections(appId, delta);
    public Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken) => inner.ChannelCountsAsync(appId, cancellationToken);
    public Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken) => inner.ConnectionCountAsync(appId, cancellationToken);
    public Task<bool> HeartbeatAsync(CancellationToken cancellationToken) => inner.HeartbeatAsync(cancellationToken);
    public async Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken)
    {
        await BeforeRestore.PassAsync();
        return await inner.RestorePresenceAsync(presence, cancellationToken);
    }
    public void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections) => inner.RestoreCounts(channels, connections);
    public Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken) => inner.ReapDeadNodesAsync(cancellationToken);
    public Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken) => inner.LeaveClusterAsync(cancellationToken);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>
/// One test per finding of the M12 review's Verification 1 (docs/evidence/m12-review/findings.md); each fails on the
/// code as verified. V1-MIN-11 is the MIN-4 test in <see cref="ReviewFixesM12Tests"/>, now with long node TTLs.
/// </summary>
public sealed class ReviewFixesV1M12Tests
{
    private const string App = TestBroadcastServer.AppId;
    private const string Room = "presence-room";

    public static TheoryData<string> Stores => new() { "local", "redis", "postgres" };

    public static TheoryData<string> SharedStores => new() { "redis", "postgres" };

    /// <summary>No timer runs a retry, a heartbeat or a reap during the test: the test runs them itself.</summary>
    private static void NoTimers(BroadcastServerOptions options)
    {
        options.MaintenanceInterval = TimeSpan.FromMinutes(10);
        options.HeartbeatInterval = TimeSpan.FromMinutes(10);
    }

    private static async Task JoinAsync(TestBroadcastServer server, PusherTestClient client, string userId)
    {
        var data = $$"""{"user_id":"{{userId}}"}""";
        await client.SubscribeAsync(Room, server.Auth(client.SocketId, Room, data), data);
        Assert.Contains("subscription_succeeded", await client.ReceiveTextAsync());
    }

    private static async Task<string[]> UsersAsync(IBroadcastScaling scaling)
        => (await scaling.PresenceAsync(App, Room, CancellationToken.None)).Select(e => e.UserKey).Order(StringComparer.Ordinal).ToArray();

    private static string Removed(string userId)
        => $$"""{"event":"pusher_internal:member_removed","data":"{\"user_id\":\"{{userId}}\"}","channel":"{{Room}}"}""";

    // ------------------------------------------------------------------ V1-MIN-9

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task V1_MIN9_a_retried_leave_spares_the_socket_that_subscribed_again_while_it_ran(string kind)
    {
        await using var store = await ScalingStore.CreateAsync(kind);
        var inner = store.Create();
        var gated = new GatedScaling(inner);
        await using var server = await TestBroadcastServer.StartAsync(options: NoTimers, scaling: gated);
        await using var b = await server.ConnectAsync();
        await JoinAsync(server, b, "2");
        await Task.Delay(300); // b's own member_added comes back through a real pub/sub: let it pass
        await using var a = await server.ConnectAsync();
        await JoinAsync(server, a, "1");
        Assert.Contains("member_added", await b.ReceiveTextAsync());

        // The store is down while a unsubscribes: the leave waits for a retry.
        gated.FailPresence = true;
        await a.SendAsync("""{"event":"pusher:unsubscribe","data":{"channel":"presence-room"}}""");
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.PendingRetries == 1);
        gated.FailPresence = false;

        // a subscribes again; the retry runs after its join is written, before the server has added it locally.
        gated.AfterJoinWrite.Arm();
        var data = """{"user_id":"1"}""";
        await a.SubscribeAsync(Room, server.Auth(a.SocketId, Room, data), data);
        await gated.AfterJoinWrite.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await server.Server.RetryPendingAsync();
        gated.AfterJoinWrite.Release.TrySetResult();
        Assert.Contains("subscription_succeeded", await a.ReceiveTextAsync());

        // The retry named the old subscription only: a's new row stays, and nobody heard a departure.
        Assert.Equal(["1", "2"], await UsersAsync(inner));
        Assert.True(await b.NothingWithinAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(0, server.Server.PendingRetries);

        // a's real leave removes that row and is announced.
        await a.SendAsync("""{"event":"pusher:unsubscribe","data":{"channel":"presence-room"}}""");
        Assert.Equal(Removed("1"), await b.ReceiveTextAsync());
        Assert.Equal(["2"], await UsersAsync(inner));
    }

    // ------------------------------------------------------------------ V1-MIN-10

    [Fact]
    public async Task V1_MIN10_a_retried_member_removed_is_dropped_once_the_user_has_joined_again()
    {
        var local = new LocalBroadcastScaling();
        var faulty = new FaultyScaling(local) { ForceDistributed = true };
        await using var server = await TestBroadcastServer.StartAsync(options: NoTimers, scaling: faulty);
        await using var b = await server.ConnectAsync();
        await JoinAsync(server, b, "2");
        var a = await server.ConnectAsync();
        await JoinAsync(server, a, "1");
        Assert.Contains("member_added", await b.ReceiveTextAsync());

        // The pub/sub is down while a closes: the leave is stored, its member_removed waits for a retry.
        faulty.FailPublish = true;
        await a.DisposeAsync();
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.PendingRetries == 1);
        faulty.FailPublish = false;

        // User 1 is back (a reload) before the retry runs.
        await using var again = await server.ConnectAsync();
        await JoinAsync(server, again, "1");
        Assert.Contains("member_added", await b.ReceiveTextAsync());
        await server.Server.RetryPendingAsync();
        Assert.True(await b.NothingWithinAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(0, server.Server.PendingRetries);

        // A departure that is still true when its retry runs is sent.
        faulty.FailPublish = true;
        await again.DisposeAsync();
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.PendingRetries == 1);
        faulty.FailPublish = false;
        await server.Server.RetryPendingAsync();
        Assert.Equal(Removed("1"), await b.ReceiveTextAsync());
    }

    // ------------------------------------------------------------------ V1-NIT-3

    /// <summary>
    /// Two dead nodes, on presence-z and presence-a. A restore queues on presence-a (held by an outside transaction),
    /// then the reaper starts. Locking per dead node, the reaper took presence-z and waited for presence-a while the
    /// restore, once it had presence-a, waited for presence-z: PostgreSQL aborted one of them with 40P01.
    /// </summary>
    [Fact]
    public async Task V1_NIT3_the_postgres_reaper_of_two_nodes_and_a_restore_do_not_deadlock()
    {
        await using var store = await ScalingStore.CreateAsync("postgres");
        await store.EnsureTablesAsync();
        foreach (var (node, channel) in new[] { ("d1", "presence-z"), ("d2", "presence-a") })
        {
            var dead = store.Create(node, TimeSpan.FromSeconds(-10));
            await dead.HeartbeatAsync(CancellationToken.None);
            await dead.JoinPresenceAsync(App, channel, new PresenceEntry(node, "1." + node[1], "u" + node, $$"""{"user_id":"u{{node}}"}""", 1), 0, CancellationToken.None);
        }
        var restorer = store.Create("x", TimeSpan.FromMinutes(5));
        var reaper = store.Create("reaper", TimeSpan.FromMinutes(5));
        await restorer.HeartbeatAsync(CancellationToken.None);
        await reaper.HeartbeatAsync(CancellationToken.None);
        var lockKey = new PostgresBroadcastScalingOptions().TablePrefix + ":" + App + "\npresence-a";

        await using var outside = await store.OpenConnectionAsync();
        await using var hold = await outside.BeginTransactionAsync();
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext(current_schema() || ':' || $1))", outside, hold))
        {
            take.Parameters.Add(new NpgsqlParameter<string> { TypedValue = lockKey });
            await take.ExecuteNonQueryAsync();
        }

        var restore = Task.Run(() => restorer.RestorePresenceAsync(
            [new NodePresence(App, "presence-a", new PresenceEntry("x", "9.1", "v", """{"user_id":"v"}""", 5)),
             new NodePresence(App, "presence-z", new PresenceEntry("x", "9.1", "v", """{"user_id":"v"}""", 6))], CancellationToken.None));
        await WaitForWaitersAsync(store, lockKey, 1);
        var reap = Task.Run(() => reaper.ReapDeadNodesAsync(CancellationToken.None));
        await WaitForWaitersAsync(store, lockKey, 2);
        await hold.CommitAsync();

        var restored = await restore.WaitAsync(TimeSpan.FromSeconds(20));
        var orphans = await reap.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, restored.Count);
        Assert.Equal(["presence-a", "presence-z"], orphans.Select(o => o.Channel).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>Waits until <paramref name="count"/> transactions wait for the advisory lock named by <paramref name="key"/>.</summary>
    private static async Task WaitForWaitersAsync(ScalingStore store, string key, int count)
    {
        await using var connection = await store.OpenConnectionAsync();
        await using var query = new NpgsqlCommand("""
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND objid = (hashtext(current_schema() || ':' || $1)::bigint & 4294967295)::oid
            """, connection);
        query.Parameters.Add(new NpgsqlParameter<string> { TypedValue = key });
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while ((long)(await query.ExecuteScalarAsync())! < count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"fewer than {count} transactions wait for the lock");
            await Task.Delay(20);
        }
    }

    // ------------------------------------------------------------------ V1-NIT-4

    [Theory]
    [MemberData(nameof(SharedStores))]
    public async Task V1_NIT4_a_socket_that_leaves_during_a_restore_is_not_announced_twice(string kind)
    {
        await using var store = await ScalingStore.CreateAsync(kind);
        await store.EnsureTablesAsync();
        // The server's node always counts as expired, so an outside reaper can remove it.
        var inner = store.Create("srv", TimeSpan.FromSeconds(-10));
        var gated = new GatedScaling(inner);
        await using var server = await TestBroadcastServer.StartAsync(options: NoTimers, scaling: gated);
        await using var b = await server.ConnectAsync();
        await JoinAsync(server, b, "2");
        await Task.Delay(300);
        var a = await server.ConnectAsync();
        await JoinAsync(server, a, "1");
        Assert.Contains("member_added", await b.ReceiveTextAsync());

        // Another node reaps this one (and announces both users there; nobody is connected to it here).
        Assert.Equal(2, (await store.Create("reaper", TimeSpan.FromMinutes(5)).ReapDeadNodesAsync(CancellationToken.None)).Count);

        // The restore takes its snapshot (a and b), then a leaves before the restore writes.
        gated.BeforeRestore.Arm();
        var restore = server.Server.RestoreNodeAsync();
        await gated.BeforeRestore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await a.DisposeAsync();
        await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => server.Server.LocalConnectionCount(App) == 1);
        gated.BeforeRestore.Release.TrySetResult();
        await restore.WaitAsync(TimeSpan.FromSeconds(10));

        // b is announced again; a, whose departure the reaper already announced, is not announced a second time.
        Assert.Contains("member_added", await b.ReceiveTextAsync());
        Assert.True(await b.NothingWithinAsync(TimeSpan.FromMilliseconds(600)));
        Assert.Equal(["2"], await UsersAsync(inner));
    }

    // ------------------------------------------------------------------ V1-NIT-5

    [Fact]
    public async Task V1_NIT5_the_public_AuthorizeAsync_denies_an_empty_record_as_the_endpoint_does()
    {
        var services = new ServiceCollection();
        services.AddBroadcasting(o =>
        {
            o.JsonTypeInfoResolver = ReviewFixesJsonContext.Default;
            o.Channels(c => c.Channel<ApiUser>("room.{kind}", (user, ctx) => ctx["kind"] == "record"
                ? ChannelAuthorization.Member(new ReviewFixesM12Tests.EmptyMember())
                : ChannelAuthorization.Member("ok")));
        });
        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<IBroadcastManager>();
        var request = Request.Create("POST", "/broadcasting/auth", "", []);
        request.SetItem(AuthRequestExtensions.UserItemKey, new ApiUser(7, "ada"));
        var user = new ApiUser(7, "ada");

        Assert.False((await manager.Channels.AuthorizeAsync(user, "room.record", request)).IsAllowed);
        Assert.True((await manager.Channels.AuthorizeAsync(user, "room.ok", request)).IsAllowed);
    }
}
