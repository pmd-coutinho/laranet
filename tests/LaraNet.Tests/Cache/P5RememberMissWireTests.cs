using System.Diagnostics;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using StackExchange.Redis;
using StackExchange.Redis.Profiling;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// P5 (M13 revise item, round 2): what a <c>remember</c> miss sends to Redis and PostgreSQL, counted on the wire
/// rather than at the store interface (P4's <c>CountingStore</c>). A miss is one read and one write, each one command
/// in its own round trip; a hit is the read alone. Nothing else may ride along: no second read, no lock, no version
/// or tag lookup, no separate EXPIRE, no prune. These are the round trips that remain once the write is awaited, as
/// Laravel's <c>remember</c> awaits it; see the P5 section of docs/decisions/2026-12-15-m13-cache.md.
/// </summary>
public sealed class P5RememberMissWireTests(CacheStoreFixture fixture) : IClassFixture<CacheStoreFixture>
{
    private const int RedisDatabase = 4;

    [Fact]
    public async Task P5_ARememberMissOnRedis_SendsOneGetAndOneSetex()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration + ",connectTimeout=2000");
        var current = new AsyncLocal<ProfilingSession?>();
        redis.RegisterProfiler(() => current.Value);
        var clock = TestClock.Real();
        var store = new RedisStore(redis, CacheStoreFixture.RedisPrefix + "p5_", RedisDatabase, time: clock);
        var cache = new CacheRepository(store, "redis", Context(clock));
        try
        {
            await cache.ForgetAsync("wire");
            Assert.Equal(["GET", "SETEX"], await CommandsAsync(current, () => cache.RememberAsync("wire", 60, static () => 7).AsTask()));
            Assert.Equal(["GET"], await CommandsAsync(current, () => cache.RememberAsync("wire", 60, static () => 8).AsTask()));
            Assert.Equal(7, await cache.GetAsync<int>("wire"));
        }
        finally
        {
            await cache.ForgetAsync("wire");
        }
    }

    [Fact]
    public async Task P5_ARememberMissOnPostgres_SendsOneSelectAndOneUpsert()
    {
        // The prune lottery is off: one write in a thousand would otherwise add its DELETE at random.
        var clock = TestClock.Fake();
        var store = new DatabaseStore(fixture.DataSource, prefix: "laranet_cache_p5_", time: clock, pruneLottery: (0, 1000));
        var cache = new CacheRepository(store, "database", Context(clock));
        await cache.ForgetAsync("wire");

        var miss = await StatementsAsync(() => cache.RememberAsync("wire", 60, static () => 7).AsTask());
        Assert.Collection(
            miss,
            static sql => Assert.StartsWith("SELECT ", sql, StringComparison.Ordinal),
            static sql => Assert.Contains("ON CONFLICT", sql, StringComparison.Ordinal));
        var hit = await StatementsAsync(() => cache.RememberAsync("wire", 60, static () => 8).AsTask());
        Assert.Collection(hit, static sql => Assert.StartsWith("SELECT ", sql, StringComparison.Ordinal));
        Assert.Equal(7, await cache.GetAsync<int>("wire"));
        await cache.ForgetAsync("wire");
    }

    private static CacheContext Context(TestClock clock)
        => new(clock, new CacheSerializer([CacheTestJsonContext.Default]), new EventDispatcher(), new CacheRefreshes());

    /// <summary>The Redis commands <paramref name="run"/> sends, in order, from its own async flow only.</summary>
    private static async Task<string[]> CommandsAsync(AsyncLocal<ProfilingSession?> current, Func<Task> run)
    {
        var session = new ProfilingSession();
        current.Value = session;
        try
        {
            await run();
        }
        finally
        {
            current.Value = null;
        }
        return session.FinishProfiling().Where(static c => c.Db == RedisDatabase).Select(static c => c.Command).ToArray();
    }

    /// <summary>
    /// The SQL of every Npgsql command <paramref name="run"/> executes, in order. Npgsql starts an activity per command
    /// under the current one, so commands from tests running alongside (another parent) are left out.
    /// </summary>
    private static async Task<string[]> StatementsAsync(Func<Task> run)
    {
        var statements = new List<string>();
        using var parent = new Activity("p5-wire");
        using var listener = new ActivityListener
        {
            ShouldListenTo = static s => s.Name is "Npgsql",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a =>
            {
                if (a.ParentSpanId == parent.SpanId && a.TraceId == parent.TraceId)
                    lock (statements)
                        statements.Add(a.GetTagItem("db.query.text") as string ?? a.DisplayName);
            },
        };
        ActivitySource.AddActivityListener(listener);
        parent.SetIdFormat(ActivityIdFormat.W3C);
        parent.Start();
        try
        {
            await run();
        }
        finally
        {
            parent.Stop();
        }
        lock (statements)
            return [.. statements];
    }
}
