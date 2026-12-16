using LaraNet.Core.Cache;
using LaraNet.Core.Cache.Events;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// M13: one contract suite, run unchanged against every store (array, file, database, redis and failover). It covers
/// the repository operations, typed values, expiry on the test clock, atomic locks under real contention, tags (or
/// their clear rejection), events, and flexible's one refresh per key.
/// </summary>
public sealed class CacheStoreContractTests(CacheStoreFixture fixture) : IClassFixture<CacheStoreFixture>
{
    private const int RedisDatabase = 1;

    private Task<StoreUnderTest> StoreAsync(string kind, CacheRefreshes? refreshes = null)
        => StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase, refreshes);

    // ---- Reading and writing ---------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Stores))]
    public async Task Get_Missing_ReturnsNullOrTheDefault(string kind)
    {
        await using var s = await StoreAsync(kind);
        Assert.Null(await s.Cache.GetAsync<string>("missing"));
        Assert.Equal("fallback", await s.Cache.GetAsync("missing", "fallback"));
        Assert.Equal(42, await s.Cache.GetAsync("missing", () => 42));
        Assert.False(await s.Cache.HasAsync("missing"));
        Assert.True(await s.Cache.MissingAsync("missing"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Put_StoresTypedValues(string kind)
    {
        await using var s = await StoreAsync(kind);
        var post = new CachedPost("hello", "Hello <world>", 7, ["a", "b"]);
        Assert.True(await s.Cache.PutAsync("string", "value", 60));
        Assert.True(await s.Cache.PutAsync("int", 12, 60));
        Assert.True(await s.Cache.PutAsync("long", long.MaxValue, 60));
        Assert.True(await s.Cache.PutAsync("double", 1.5, 60));
        Assert.True(await s.Cache.PutAsync("bool", false, 60));
        Assert.True(await s.Cache.PutAsync("list", new List<string> { "x", "y" }, 60));
        Assert.True(await s.Cache.PutAsync("map", new Dictionary<string, int> { ["a"] = 1 }, 60));
        Assert.True(await s.Cache.PutAsync("post", post, 60));
        Assert.True(await s.Cache.PutAsync("unicode", "çà ☃ 𝄞", 60));

        Assert.Equal("value", await s.Cache.GetAsync<string>("string"));
        Assert.Equal(12, await s.Cache.GetAsync<int>("int"));
        Assert.Equal(long.MaxValue, await s.Cache.GetAsync<long>("long"));
        Assert.Equal(1.5, await s.Cache.GetAsync<double>("double"));
        Assert.False(await s.Cache.GetAsync("bool", true));
        Assert.True(await s.Cache.HasAsync("bool"));
        Assert.Equal(["x", "y"], (await s.Cache.GetAsync<List<string>>("list"))!);
        Assert.Equal(1, (await s.Cache.GetAsync<Dictionary<string, int>>("map"))!["a"]);
        var read = await s.Cache.GetAsync<CachedPost>("post");
        Assert.Equal((post.Slug, post.Title, post.Views), (read!.Slug, read.Title, read.Views));
        Assert.Equal(post.Tags, read.Tags);
        Assert.Equal("çà ☃ 𝄞", await s.Cache.GetAsync<string>("unicode"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Put_OverwritesAndNullIsAMiss(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.PutAsync("key", "one", 60);
        await s.Cache.PutAsync("key", "two", 60);
        Assert.Equal("two", await s.Cache.GetAsync<string>("key"));

        // Like Laravel, a cached null is indistinguishable from a miss.
        await s.Cache.PutAsync<string?>("null", null, 60);
        Assert.False(await s.Cache.HasAsync("null"));
        Assert.Equal("default", await s.Cache.GetAsync("null", "default"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Put_ExpiresAfterItsSeconds(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.PutAsync("key", "value", 2);
        if (!s.Clock.IsReal)
        {
            await s.Clock.AdvanceAsync(1);
            Assert.Equal("value", await s.Cache.GetAsync<string>("key"));
            await s.Clock.AdvanceAsync(1);
        }
        else
        {
            Assert.Equal("value", await s.Cache.GetAsync<string>("key"));
            await s.Clock.AdvanceAsync(2);
        }
        Assert.Null(await s.Cache.GetAsync<string>("key"));
        Assert.False(await s.Cache.HasAsync("key"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Put_TakesTimeSpansAndAbsoluteTimes(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.PutAsync("span", 1, TimeSpan.FromSeconds(1));
        await s.Cache.PutAsync("until", 2, s.Clock.GetUtcNow().AddSeconds(1));
        await s.Cache.PutAsync("later", 3, s.Clock.GetUtcNow().AddMinutes(10));
        Assert.Equal(1, await s.Cache.GetAsync<int>("span"));
        Assert.Equal(2, await s.Cache.GetAsync<int>("until"));
        await s.Clock.AdvanceAsync(TimeSpan.FromSeconds(1.5));
        Assert.False(await s.Cache.HasAsync("span"));
        Assert.False(await s.Cache.HasAsync("until"));
        Assert.Equal(3, await s.Cache.GetAsync<int>("later"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Put_WithAZeroOrPastTtl_ForgetsTheKey(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.PutAsync("key", "value", 60);
        Assert.True(await s.Cache.PutAsync("key", "other", 0));
        Assert.False(await s.Cache.HasAsync("key"));

        await s.Cache.PutAsync("key", "value", 60);
        await s.Cache.PutAsync("key", "other", s.Clock.GetUtcNow().AddSeconds(-5));
        Assert.False(await s.Cache.HasAsync("key"));
        // Forgetting a missing key: false, except on the database store, whose forget is always true in Laravel.
        Assert.Equal(kind == "database", await s.Cache.PutAsync("never-there", "x", -1));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Add_WritesOnlyWhenMissingOrExpired(string kind)
    {
        await using var s = await StoreAsync(kind);
        Assert.True(await s.Cache.AddAsync("key", "first", 1));
        Assert.False(await s.Cache.AddAsync("key", "second", 1));
        Assert.Equal("first", await s.Cache.GetAsync<string>("key"));
        await s.Clock.AdvanceAsync(1);
        Assert.True(await s.Cache.AddAsync("key", "third", 60));
        Assert.Equal("third", await s.Cache.GetAsync<string>("key"));
        Assert.False(await s.Cache.AddAsync("zero", "x", 0));
        Assert.True(await s.Cache.AddAsync("forever", "x"));
        Assert.False(await s.Cache.AddAsync("forever", "y"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Add_UnderRealContention_HasOneWinner(string kind)
    {
        await using var s = await StoreAsync(kind);
        using var start = new ManualResetEventSlim();
        var attempts = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            start.Wait();
            return await s.Cache.AddAsync("contended", i, 60);
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(attempts);
        Assert.Equal(1, results.Count(static won => won));
        Assert.Equal(Array.IndexOf(results, true), await s.Cache.GetAsync<int>("contended"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Forever_DoesNotExpire(string kind)
    {
        await using var s = await StoreAsync(kind);
        Assert.True(await s.Cache.ForeverAsync("key", "value"));
        Assert.True(await s.Cache.PutAsync("null-ttl", "value"));
        if (!s.Clock.IsReal)
            await s.Clock.AdvanceAsync(TimeSpan.FromDays(365)); // the database store's forever is Laravel's ten years
        Assert.Equal("value", await s.Cache.GetAsync<string>("key"));
        Assert.Equal("value", await s.Cache.GetAsync<string>("null-ttl"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task ForgetPullAndFlush(string kind)
    {
        // A Redis flush is FLUSHDB: only in the database kept for it, and only while no other test run uses it.
        await using var flushLock = kind == "redis" ? await fixture.TakeRedisFlushLockAsync() : null;
        await using var s = kind == "redis"
            ? await StoreUnderTest.CreateAsync(kind, fixture, CacheStoreFixture.RedisFlushDatabase)
            : await StoreAsync(kind);
        await s.Cache.PutAsync("a", 1, 60);
        await s.Cache.PutAsync("b", 2, 60);
        await s.Cache.PutAsync("c", 3, 60);
        Assert.True(await s.Cache.ForgetAsync("a"));
        Assert.False(await s.Cache.HasAsync("a"));
        Assert.Equal(2, await s.Cache.PullAsync<int>("b"));
        Assert.False(await s.Cache.HasAsync("b"));
        Assert.Equal(9, await s.Cache.PullAsync("b", 9));
        Assert.True(await s.Cache.FlushAsync());
        Assert.False(await s.Cache.HasAsync("c"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task ManyAndPutMany(string kind)
    {
        await using var s = await StoreAsync(kind);
        Assert.True(await s.Cache.PutManyAsync(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }, 1));
        var many = await s.Cache.ManyAsync<int?>(["a", "b", "missing"]);
        Assert.Equal([1, 2, null], new[] { many["a"], many["b"], many["missing"] });
        var withDefaults = await s.Cache.ManyAsync(new Dictionary<string, int> { ["a"] = 0, ["missing"] = 5 });
        Assert.Equal((1, 5), (withDefaults["a"], withDefaults["missing"]));
        await s.Clock.AdvanceAsync(1);
        Assert.Null((await s.Cache.ManyAsync<int?>(["a"]))["a"]);
        Assert.True(await s.Cache.PutManyAsync(new Dictionary<string, string> { ["x"] = "1" }));
        Assert.Equal("1", await s.Cache.GetAsync<string>("x"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task IncrementAndDecrement_KeepTheExpiry(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.PutAsync("counter", 5, 2);
        Assert.Equal(6, await s.Cache.IncrementAsync("counter"));
        Assert.Equal(10, await s.Cache.IncrementAsync("counter", 4));
        Assert.Equal(7, await s.Cache.DecrementAsync("counter", 3));
        Assert.Equal(7, await s.Cache.GetAsync<int>("counter"));
        Assert.Equal(7, await s.Cache.IntegerAsync("counter"));
        await s.Clock.AdvanceAsync(2);
        Assert.False(await s.Cache.HasAsync("counter"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Increment_UnderRealConcurrency_LosesNoUpdate(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.ForeverAsync("counter", 0);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
                await s.Cache.IncrementAsync("counter");
        })));
        Assert.Equal(200, await s.Cache.GetAsync<int>("counter"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Remember_RunsTheCallbackOnlyOnAMiss(string kind)
    {
        await using var s = await StoreAsync(kind);
        var calls = 0;
        Assert.Equal("v1", await s.Cache.RememberAsync("key", 1, () => $"v{++calls}"));
        Assert.Equal("v1", await s.Cache.RememberAsync("key", 1, () => $"v{++calls}"));
        await s.Clock.AdvanceAsync(1);
        Assert.Equal("v2", await s.Cache.RememberAsync("key", 1, async _ => { await Task.Yield(); return $"v{++calls}"; }));
        Assert.Equal("f3", await s.Cache.RememberForeverAsync("forever", () => $"f{++calls}"));
        Assert.Equal("f3", await s.Cache.SearAsync("forever", _ => new ValueTask<string>($"f{++calls}")));
        Assert.Equal(3, calls);
    }

    // ---- Locks -----------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Stores))]
    public async Task Lock_IsExclusive_AndOnlyTheOwnerReleasesIt(string kind)
    {
        await using var s = await StoreAsync(kind);
        var first = s.Cache.Lock("report", 10);
        var second = s.Cache.Lock("report", 10);
        Assert.NotEqual(first.Owner, second.Owner);
        Assert.Equal(16, first.Owner.Length);

        Assert.True(await first.GetAsync());
        Assert.False(await second.GetAsync());
        Assert.True(await first.IsOwnedByCurrentProcessAsync());
        Assert.False(await second.IsOwnedByCurrentProcessAsync());

        // Release by a non-owner does nothing.
        Assert.False(await second.ReleaseAsync());
        Assert.False(await s.Cache.Lock("report", 10, "someone-else").ReleaseAsync());
        Assert.False(await second.GetAsync());

        Assert.True(await first.ReleaseAsync());
        Assert.False(await first.ReleaseAsync());
        Assert.True(await second.GetAsync());

        // forceRelease ignores the owner.
        await first.ForceReleaseAsync();
        Assert.True(await first.GetAsync());
        await first.ReleaseAsync();
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task RestoreLock_ReleasesWithTheOwnerToken(string kind)
    {
        await using var s = await StoreAsync(kind);
        var held = s.Cache.Lock("job", 30);
        Assert.True(await held.GetAsync());

        var restored = s.Cache.RestoreLock("job", held.Owner);
        Assert.Equal(held.Owner, restored.Owner);
        Assert.True(await restored.IsOwnedByCurrentProcessAsync());
        Assert.True(await restored.ReleaseAsync());
        Assert.True(await s.Cache.Lock("job", 30).GetAsync());
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Lock_ExpiresAfterItsSeconds(string kind)
    {
        await using var s = await StoreAsync(kind);
        var held = s.Cache.Lock("expiring", 1);
        Assert.True(await held.GetAsync());
        Assert.False(await s.Cache.Lock("expiring", 1).GetAsync());
        await s.Clock.AdvanceAsync(1);
        var next = s.Cache.Lock("expiring", 1);
        Assert.True(await next.GetAsync());
        // The first owner's late release must not free the new owner's lock.
        Assert.False(await held.ReleaseAsync());
        Assert.True(await next.IsOwnedByCurrentProcessAsync());
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task LockGet_WithCallback_ReleasesAfterwards(string kind)
    {
        await using var s = await StoreAsync(kind);
        var result = await s.Cache.Lock("callback", 10).GetAsync(async _ =>
        {
            Assert.False(await s.Cache.Lock("callback", 10).GetAsync());
            return "done";
        });
        Assert.Equal((true, "done"), (result.Acquired, result.Value));
        Assert.True(await s.Cache.Lock("callback", 10).GetAsync());
        Assert.False((await s.Cache.Lock("callback", 10).GetAsync(_ => new ValueTask<int>(1))).Acquired);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task LockBlock_TimesOutWhileHeld_AndRunsOnceFree(string kind)
    {
        await using var s = await StoreAsync(kind);
        var held = s.Cache.Lock("blocked", 10);
        Assert.True(await held.GetAsync());
        await Assert.ThrowsAsync<LockTimeoutException>(async () =>
            await s.Cache.Lock("blocked", 10).BetweenBlockedAttemptsSleepFor(50).BlockAsync(1));

        var waiter = s.Cache.Lock("blocked", 10).BetweenBlockedAttemptsSleepFor(20).BlockAsync(5, _ => new ValueTask<string>("ran")).AsTask();
        await Task.Delay(100);
        Assert.False(waiter.IsCompleted);
        await held.ReleaseAsync();
        Assert.Equal("ran", await waiter);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Lock_UnderRealContention_LetsOneHolderInAtATime(string kind)
    {
        await using var s = await StoreAsync(kind);
        const int Workers = 8;
        var inside = 0;
        var maxInside = 0;
        var runs = 0;
        using var start = new ManualResetEventSlim();
        var workers = Enumerable.Range(0, Workers).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            await s.Cache.Lock("contended", 30).BetweenBlockedAttemptsSleepFor(5).BlockAsync(30, async _ =>
            {
                var now = Interlocked.Increment(ref inside);
                InterlockedMax(ref maxInside, now);
                await Task.Delay(10);
                Interlocked.Increment(ref runs);
                Interlocked.Decrement(ref inside);
            });
        })).ToArray();
        start.Set();
        await Task.WhenAll(workers);
        Assert.Equal(Workers, runs);
        Assert.Equal(1, maxInside);
        Assert.True(await s.Cache.Lock("contended", 30).GetAsync());
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task LockGet_UnderRealContention_HasOneWinner(string kind)
    {
        await using var s = await StoreAsync(kind);
        using var start = new ManualResetEventSlim();
        var attempts = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await s.Cache.Lock("race", 30).GetAsync();
        })).ToArray();
        start.Set();
        Assert.Equal(1, (await Task.WhenAll(attempts)).Count(static won => won));
    }

    // ---- Tags ------------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Stores))]
    public async Task Tags_WorkWhereLaravelSupportsThem_AndAreRejectedElsewhere(string kind)
    {
        await using var s = await StoreAsync(kind);
        var taggable = kind is "array" or "redis" or "failover";
        Assert.Equal(taggable, s.Cache.SupportsTags);
        if (!taggable)
        {
            var error = Assert.Throws<NotSupportedException>(() => s.Cache.Tags("people"));
            Assert.Equal("This cache store does not support tagging.", error.Message);
            return;
        }

        await s.Cache.Tags("people", "artists").PutAsync("john", "Doe", 60);
        await s.Cache.Tags("people").PutAsync("anne", "Smith", 60);
        Assert.Equal("Doe", await s.Cache.Tags("people", "artists").GetAsync<string>("john"));
        Assert.Null(await s.Cache.GetAsync<string>("john"));

        await s.Cache.Tags("artists").FlushAsync();
        Assert.Null(await s.Cache.Tags("people", "artists").GetAsync<string>("john"));
        Assert.Equal("Smith", await s.Cache.Tags("people").GetAsync<string>("anne"));
    }

    // ---- Events ----------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Stores))]
    public async Task Events_AreDispatchedWithTheStoreName(string kind)
    {
        await using var s = await StoreAsync(kind);
        var events = s.RecordEvents();
        await s.Cache.GetAsync<string>("key");
        await s.Cache.PutAsync("key", "value", 60);
        await s.Cache.GetAsync<string>("key");
        await s.Cache.ForgetAsync("key");

        Assert.Equal(
            ["RetrievingKey", "CacheMissed", "WritingKey", "KeyWritten", "RetrievingKey", "CacheHit", "ForgettingKey", "KeyForgotten"],
            events.Select(static e => e.GetType().Name));
        Assert.All(events.Cast<CacheEvent>(), e => Assert.Equal((kind, "key"), (e.StoreName, e.Key)));
        Assert.Equal("\"value\"", events.OfType<CacheHit>().Single().Value);
        Assert.Equal(60, events.OfType<KeyWritten>().Single().Seconds);
    }

    // ---- flexible --------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Stores))]
    public async Task Flexible_StaleValue_RefreshesOncePerKey_NotOncePerCaller(string kind)
    {
        await using var s = await StoreAsync(kind);
        var calls = 0;
        using var release = new SemaphoreSlim(0);
        async ValueTask<int> Load(CancellationToken _)
        {
            var call = Interlocked.Increment(ref calls);
            if (call > 1)
                await release.WaitAsync();
            return call;
        }

        Assert.Equal(1, await s.Cache.FlexibleAsync("flex", 1, 30, Load));
        await s.Clock.AdvanceAsync(1);

        // Stale: 24 concurrent callers all get the old value at once; one refresh runs in the background.
        using var start = new ManualResetEventSlim();
        var readers = Enumerable.Range(0, 24).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await s.Cache.FlexibleAsync("flex", 1, 30, Load);
        })).ToArray();
        start.Set();
        Assert.All(await Task.WhenAll(readers), value => Assert.Equal(1, value));
        release.Release(100);
        await s.Context.Refreshes.WhenIdleAsync();
        Assert.Equal(2, calls);
        Assert.Equal(2, await s.Cache.GetAsync<int>("flex"));
    }

    public static TheoryData<string> Stores => StoreUnderTest.ContractStores;

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
