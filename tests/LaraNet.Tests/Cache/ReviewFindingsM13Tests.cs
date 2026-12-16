extern alias Sample;

using System.Text.Json;
using LaraNet.Core.Cache;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using PublishedPostRow = Sample::Publishing.App.App.Http.Views.PublishedPostRow;
using PublishedPostsCache = Sample::Publishing.App.App.Services.PublishedPostsCache;
using PublishedPostsCacheJsonContext = Sample::Publishing.App.App.Services.PublishedPostsCacheJsonContext;

namespace LaraNet.Tests.Cache;

/// <summary>
/// M13 review (docs/evidence/m13-review/findings.md): one test per finding, each of which fails on the code the
/// review found. The finding number is in each test's name.
/// </summary>
public sealed class ReviewFindingsM13Tests(CacheStoreFixture fixture) : IClassFixture<CacheStoreFixture>
{
    private const int RedisDatabase = 4;

    public static TheoryData<string> Stores => StoreUnderTest.ContractStores;

    // ---- 1. The post list after a publish (cache-aside race) ----------------------------------------------------

    [Theory]
    [InlineData("array")]
    [InlineData("database")]
    public async Task F1_AReaderThatQueriedBeforeAPublish_CannotHideThePublishedPost(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var context = new CacheContext(s.Clock, new CacheSerializer([PublishedPostsCacheJsonContext.Default]));
        var posts = new PublishedPostsCache(new CacheRepository(s.Store, kind, context));
        var database = new List<PublishedPostRow> { new("old", "Old", "Ada") };
        var queried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The reviewer's reproduction: the reader's query runs before the publish commits, and it stores afterwards.
        var reader = Task.Run(async () => await posts.GetAsync(async _ =>
        {
            var snapshot = new List<PublishedPostRow>(database);
            queried.SetResult();
            await published.Task;
            return snapshot;
        }, PublishedPostsCache.MaxRows, default));
        await queried.Task;
        database.Insert(0, new("new", "New", "Ada")); // the publish commits
        await posts.InvalidateAsync();                // then the controller invalidates
        published.SetResult();
        Assert.Equal(["old"], (await reader).Select(static r => r.Slug)); // that reader saw its own snapshot

        // Every page view after the publish returned reads a list with the post.
        var after = await posts.GetAsync(_ => Task.FromResult(new List<PublishedPostRow>(database)), PublishedPostsCache.MaxRows, default);
        Assert.Equal(["new", "old"], after.Select(static r => r.Slug));
        Assert.Equal(["new"], (await posts.GetAsync(_ => throw new InvalidOperationException("cached"), 1, default)).Select(static r => r.Slug));
    }

    // ---- 2. The rate limiter is atomic on every store ---------------------------------------------------------

    [Theory, MemberData(nameof(Stores))]
    public async Task F2_ConcurrentAttempts_AllowExactlyTheLimit(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var limiter = new RateLimiter(s.Cache);
        var ran = 0;
        var results = await RunTogetherAsync(64, () => limiter.AttemptAsync("login", 10, _ =>
        {
            Interlocked.Increment(ref ran);
            return new ValueTask<bool>(true);
        }, 60).AsTask());
        Assert.Equal(10, results.Count(static r => r.Allowed));
        Assert.Equal(10, ran);
        Assert.Equal(10, await limiter.AttemptsAsync("login")); // refused attempts are not counted, as in Laravel
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task F2_ConcurrentHits_AreAllCounted(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var limiter = new RateLimiter(s.Cache);
        var counts = await RunTogetherAsync(64, () => limiter.HitAsync("burst", 60).AsTask());
        Assert.Equal(64, await limiter.AttemptsAsync("burst"));
        Assert.Equal(Enumerable.Range(1, 64).Select(static i => (long)i), counts.Order()); // each hit saw its own count
        Assert.True(await limiter.AvailableInAsync("burst") is > 0 and <= 60);
    }

    [Fact]
    public async Task F2_AnAttemptWhoseCallbackThrows_IsNotCounted()
    {
        var clock = TestClock.Fake();
        var limiter = new RateLimiter(new CacheRepository(new ArrayStore(clock), "array", new CacheContext(clock)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await limiter.AttemptAsync<bool>("job", 1, _ => throw new InvalidOperationException("failed")));
        Assert.Equal(0, await limiter.AttemptsAsync("job"));
        Assert.True((await limiter.AttemptAsync("job", 1, _ => new ValueTask<int>(1))).Allowed);
    }

    [Fact]
    public async Task F2_TheThrottleMiddleware_LetsExactlyTheLimitThroughABurst()
    {
        var clock = TestClock.Fake();
        await using var app = Application.Configure()
            .WithServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddCache();
            })
            .WithRoutes(r => r.Map(router => router.Get("/limited", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.With(10, 1))))
            .Build();
        var responses = await RunTogetherAsync(64, () => app.Kernel.HandleAsync(Request.Create("GET", "/limited"), default).AsTask());
        Assert.Equal(10, responses.Count(static r => r.StatusCode == 200));
        Assert.Equal(54, responses.Count(static r => r.StatusCode == 429));
        var next = await app.Kernel.HandleAsync(Request.Create("GET", "/limited"), default);
        Assert.Equal((429, "0"), (next.StatusCode, next.GetHeader("X-RateLimit-Remaining")));
    }

    // ---- 3. The array store sweeps expired entries -------------------------------------------------------------

    [Fact]
    public async Task F3_TheArrayStore_RemovesExpiredEntriesThatNobodyReads()
    {
        var clock = TestClock.Fake();
        var store = new ArrayStore(clock);
        var limiter = new RateLimiter(new CacheRepository(store, "array", new CacheContext(clock)));
        for (var i = 0; i < 100_000; i++)
            await limiter.HitAsync("throttle|10.0." + (i >> 8) + "." + (i & 255), 60);
        Assert.Equal(200_000, store.Count);

        await store.PutAsync("live", "1"u8.ToArray(), 7200);
        await clock.AdvanceAsync(TimeSpan.FromHours(1));
        await store.PutAsync("next", "2"u8.ToArray(), 60); // any write after the sweep interval sweeps
        Assert.Equal(2, store.Count);
        Assert.NotNull(await store.GetAsync("live"));
    }

    [Fact]
    public async Task F3_TheSweep_RunsAtMostOncePerInterval()
    {
        var clock = TestClock.Fake();
        var store = new ArrayStore(clock, TimeSpan.FromMinutes(5));
        await store.PutAsync("a", "1"u8.ToArray(), 1);
        await clock.AdvanceAsync(60);
        await store.PutAsync("b", "1"u8.ToArray(), 60);
        Assert.Equal(2, store.Count); // the first interval has not ended
        await clock.AdvanceAsync(TimeSpan.FromMinutes(5));
        await store.PutAsync("c", "1"u8.ToArray(), 600);
        Assert.Equal(1, store.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayStore(clock, TimeSpan.Zero));
    }

    // ---- 4. One callback per node on a missing key (single-flight) --------------------------------------------

    [Theory]
    [InlineData("array")]
    [InlineData("database")]
    [InlineData("redis")]
    public async Task F4_RememberAsync_RunsTheCallbackOnceFor32ConcurrentCallers(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var calls = 0;
        var values = await RunTogetherAsync(32, () => s.Cache.RememberAsync("cold", 60, async _ =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(200);
            return 7;
        }).AsTask());
        Assert.Equal(1, calls);
        Assert.All(values, static v => Assert.Equal(7, v));
        Assert.Equal(7, await s.Cache.GetAsync<int?>("cold"));
    }

    [Theory]
    [InlineData("array")]
    [InlineData("database")]
    public async Task F4_FlexibleAsync_RunsTheCallbackOnceFor32ConcurrentCallersOnAMissingKey(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var calls = 0;
        var values = await RunTogetherAsync(32, () => s.Cache.FlexibleAsync("cold", 10, 60, async _ =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(200);
            return "fresh";
        }).AsTask());
        Assert.Equal(1, calls);
        Assert.All(values, static v => Assert.Equal("fresh", v));
    }

    [Fact]
    public async Task F4_AFailingCallback_FailsEveryWaiter_AndCachesNothing()
    {
        await using var s = await StoreUnderTest.CreateAsync("array", fixture, RedisDatabase);
        var calls = 0;
        var outcomes = await RunTogetherAsync(32, async () =>
        {
            try
            {
                await s.Cache.RememberAsync<int>("broken", 60, async _ =>
                {
                    Interlocked.Increment(ref calls);
                    await Task.Delay(300);
                    throw new InvalidOperationException("factory failed");
                });
                return "returned";
            }
            catch (InvalidOperationException e)
            {
                return e.Message;
            }
        });
        Assert.Equal(1, calls);
        Assert.All(outcomes, static o => Assert.Equal("factory failed", o));
        Assert.False(await s.Cache.HasAsync("broken"));
        Assert.Equal(3, await s.Cache.RememberAsync("broken", 60, static () => 3)); // the next caller runs it again
    }

    [Fact]
    public async Task F4_ACancelledLeader_DoesNotCancelItsWaiters()
    {
        await using var s = await StoreUnderTest.CreateAsync("array", fixture, RedisDatabase);
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leader = s.Cache.RememberAsync("key", 60, async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 1;
        }, cancel.Token).AsTask();
        await started.Task;
        var waiter = s.Cache.RememberAsync("key", 60, static _ => new ValueTask<int>(2)).AsTask();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        Assert.Equal(2, await waiter.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- 5. CacheRefreshes registers before it runs, and WhenIdleAsync waits ----------------------------------

    [Fact]
    public async Task F5_FinishedRefreshesLeaveNothingBehind_AndWhenIdleAsyncReturns()
    {
        var refreshes = new CacheRefreshes();
        for (var i = 0; i < 20_000; i++)
            refreshes.TrySchedule("k" + i, static () => Task.CompletedTask);
        await Task.Run(refreshes.WhenIdleAsync).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, refreshes.Running);
        Assert.Equal(0, refreshes.Count);
    }

    [Fact]
    public async Task F5_WhenIdleAsync_WaitsForRunningWork_WithoutSpinning()
    {
        var refreshes = new CacheRefreshes();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(refreshes.TrySchedule("slow", () => release.Task));
        var idle = refreshes.WhenIdleAsync();
        await Task.Delay(100);
        Assert.False(idle.IsCompleted);
        Assert.Equal(1, refreshes.Running);
        release.SetResult();
        await idle.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, refreshes.Running);
        Assert.True(refreshes.WhenIdleAsync().IsCompleted);
    }

    // ---- 6. A Limit::response() callback's response is returned unchanged --------------------------------------

    [Fact]
    public async Task F6_TheThrottle_ReturnsACustomResponseAsItIs()
    {
        var clock = TestClock.Fake();
        await using var app = Application.Configure()
            .WithServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddCache();
            })
            .WithRoutes(r => r.Map(router => router.Get("/custom", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.Using("custom"))))
            .Build();
        app.Services.GetRequiredService<RateLimiter>().For("custom", static _ => RateLimit.PerMinute(1)
            .Response(static (_, _) => Response.Text("busy", 429).WithHeader("Retry-After", "999")));
        Assert.Equal(200, (await app.Kernel.HandleAsync(Request.Create("GET", "/custom"), default)).StatusCode);
        var limited = await app.Kernel.HandleAsync(Request.Create("GET", "/custom"), default);
        Assert.Equal((429, "busy", "999"), (limited.StatusCode, limited.TextBody, limited.GetHeader("Retry-After")));
        Assert.Null(limited.GetHeader("X-RateLimit-Limit"));
        Assert.Null(limited.GetHeader("X-RateLimit-Remaining"));
        Assert.Null(limited.GetHeader("X-RateLimit-Reset"));
    }

    // ---- 7. The file store's lock files are a fixed set -------------------------------------------------------

    [Fact]
    public async Task F7_TheFileStore_KeepsAtMost256LockFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "laranet-cache-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = TestClock.Fake();
            var cache = new CacheRepository(new FileStore(directory, time: clock), "file", new CacheContext(clock));
            var limiter = new RateLimiter(cache);
            for (var i = 0; i < 2_000; i++)
            {
                await limiter.HitAsync("ip" + i, 60);
                Assert.True(await cache.AddAsync("added" + i, i, 60));
                await cache.ForgetAsync("added" + i);
            }
            var locks = Directory.GetFiles(directory, "*.lock", SearchOption.AllDirectories);
            Assert.InRange(locks.Length, 1, 256);
            Assert.All(locks, static path => Assert.Equal(".lock", Path.GetFileName(path)));
            Assert.Equal(1, await limiter.AttemptsAsync("ip1999"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    // ---- 8. The database store prunes expired rows ------------------------------------------------------------

    [Fact]
    public async Task F8_PruneExpiredAsync_DeletesEveryExpiredRow_AndKeepsLiveOnes()
    {
        var clock = TestClock.Fake();
        var store = new DatabaseStore(fixture.DataSource, prefix: "prune_all_", time: clock, pruneLottery: (0, 1));
        await store.FlushAsync();
        var payload = "1"u8.ToArray();
        for (var i = 0; i < 1_500; i++)
            await store.PutAsync("gone" + i, payload, 1);
        await store.PutAsync("live", payload, 7200);
        await clock.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Equal(1_500, await CountExpiredAsync(clock));
        Assert.Equal(1_500, await store.PruneExpiredAsync()); // two batches
        Assert.Equal(0, await CountExpiredAsync(clock));
        Assert.NotNull(await store.GetAsync("live"));
    }

    [Fact]
    public async Task F8_ALotteryWin_OnAWrite_PrunesExpiredRows()
    {
        var clock = TestClock.Fake();
        var quiet = new DatabaseStore(fixture.DataSource, prefix: "prune_lottery_", time: clock, pruneLottery: (0, 1));
        await quiet.FlushAsync();
        for (var i = 0; i < 500; i++)
            await quiet.PutAsync("gone" + i, "1"u8.ToArray(), 1);
        await clock.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Equal(500, await CountExpiredAsync(clock));

        var always = new DatabaseStore(fixture.DataSource, prefix: "prune_lottery_", time: clock, pruneLottery: (1, 1));
        await always.PutAsync("write", "1"u8.ToArray(), 60);
        Assert.Equal(0, await CountExpiredAsync(clock));
        Assert.Equal((1, 1000), new DatabaseStore(fixture.DataSource).PruneLottery);
    }

    // ---- 9. A RememberAsync hit builds no delegate ------------------------------------------------------------

    [ReleaseOnlyFact]
    public async Task F9_RememberAsyncHits_DoNotAllocate()
    {
        var cache = new CacheRepository(new ArrayStore(), "array");
        await cache.PutAsync("hit", 5, 60);
        const int Calls = 20_000;
        for (var i = 0; i < 1_000; i++)
        {
            await cache.RememberAsync("hit", 60, static _ => new ValueTask<int>(1));
            await cache.RememberAsync("hit", 60, static () => 1);
        }

        // No assertion inside the measured loop: xunit's Assert allocates.
        var sum = 0L;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Calls; i++)
        {
            sum += await cache.RememberAsync("hit", 60, static _ => new ValueTask<int>(1));
            sum += await cache.RememberAsync("hit", 60, static () => 1);
        }
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)(2 * Calls);
        Assert.Equal(10L * Calls, sum);
        Assert.True(perCall < 1, $"{perCall:F1} bytes per RememberAsync hit"); // 128 and 200 bytes before the fix
    }

    // ---- 10. A value of the wrong type names the key ----------------------------------------------------------

    [Fact]
    public async Task F10_ReadingAValueAsTheWrongType_ThrowsInvalidOperationNamingTheKey()
    {
        var cache = new CacheRepository(new ArrayStore(), "array");
        await cache.PutAsync("k", "text", 60);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await cache.GetAsync<int?>("k"));
        Assert.Contains("[k]", error.Message);
        Assert.IsType<JsonException>(error.InnerException, exactMatch: false);

        await cache.PutAsync("login", "app value", 60);
        var limiterError = await Assert.ThrowsAsync<InvalidOperationException>(async () => await new RateLimiter(cache).AttemptsAsync("login"));
        Assert.Contains("[login]", limiterError.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await cache.RememberAsync("k", 60, static () => 1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await cache.ManyAsync<int>(["k"]));
    }

    // ---- Verification 1 ---------------------------------------------------------------------------------------

    [Fact]
    public async Task V1_1_TwoUnnamedRepositoriesOnOneContext_NeverShareAFlight()
    {
        // The reviewer's reproduction: same name (none) and prefix, different stores, one context.
        var context = new CacheContext();
        var storeA = new ArrayStore();
        var storeB = new ArrayStore();
        var a = new CacheRepository(storeA, null, context);
        var b = new CacheRepository(storeB, null, context);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ta = a.RememberAsync<string>("k", 60, async _ =>
        {
            entered.SetResult();
            await gate.Task;
            return "from A";
        }).AsTask();
        await entered.Task;
        var tb = b.RememberAsync<string>("k", 60, static _ => new ValueTask<string>("from B")).AsTask();
        Assert.Equal("from B", await tb.WaitAsync(TimeSpan.FromSeconds(10))); // B does not wait for A's flight
        gate.SetResult();
        Assert.Equal("from A", await ta);
        Assert.Equal("from A", await a.GetAsync<string>("k"));
        Assert.Equal("from B", await b.GetAsync<string>("k"));

        // The same for flexible's cold branch, and for two unnamed repositories built by one manager.
        var c = new CacheRepository(new ArrayStore(), null, context);
        var d = new CacheRepository(new ArrayStore(), null, context);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tc = c.FlexibleAsync("f", 10, 60, async _ =>
        {
            started.SetResult();
            await hold.Task;
            return "from C";
        }).AsTask();
        await started.Task;
        Assert.Equal("from D", await d.FlexibleAsync("f", 10, 60, static _ => new ValueTask<string>("from D")).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        hold.SetResult();
        Assert.Equal("from C", await tc);
    }

    [Theory]
    [InlineData("array")]
    [InlineData("file")]
    [InlineData("database")]
    public async Task V1_2_ThePostListVersion_NeverRestarts_SoAnOldListCannotComeBack(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var context = new CacheContext(s.Clock, new CacheSerializer([PublishedPostsCacheJsonContext.Default]));
        var posts = new PublishedPostsCache(new CacheRepository(s.Store, kind, context));
        var database = new List<PublishedPostRow> { new("old", "Old", "Ada") };
        Task<List<PublishedPostRow>> Load(CancellationToken _) => Task.FromResult(new List<PublishedPostRow>(database));

        // The reviewer's scenario: an edit on day 0, a view caching the list five minutes before day 30, a publish
        // just after day 30. With a 30-day counter the version restarted at 1 and the view served the day-30 list.
        var first = await posts.InvalidateAsync();
        await s.Clock.AdvanceAsync(TimeSpan.FromDays(30) - TimeSpan.FromMinutes(5));
        Assert.Equal(["old"], (await posts.GetAsync(Load, PublishedPostsCache.MaxRows, default)).Select(static r => r.Slug));
        await s.Clock.AdvanceAsync(TimeSpan.FromMinutes(6));
        Assert.Equal(first, await posts.Cache.GetAsync<string>(PublishedPostsCache.VersionKey)); // still there, no expiry
        database.Insert(0, new("new", "New", "Ada"));
        var second = await posts.InvalidateAsync();
        Assert.NotEqual(first, second);
        Assert.Equal(["new", "old"], (await posts.GetAsync(Load, PublishedPostsCache.MaxRows, default)).Select(static r => r.Slug));

        // A year on, the version is still the last one written.
        await s.Clock.AdvanceAsync(TimeSpan.FromDays(365));
        Assert.Equal(second, await posts.Cache.GetAsync<string>(PublishedPostsCache.VersionKey));
    }

    [Theory]
    [InlineData("array")]
    [InlineData("file")]
    [InlineData("database")]
    [InlineData("failover")]
    public async Task V1_3_ATakeBackAfterTheWindowEnded_DoesNotOpenAWindowAtMinusOne(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var limiter = new RateLimiter(s.Cache);
        for (var i = 0; i < 3; i++)
            await limiter.HitAsync("login", 60);
        await s.Clock.AdvanceAsync(61);
        await limiter.TakeBackHitAsync("login"); // the take-back of a refused request, landing after the window
        Assert.False(await s.Cache.HasAsync("login"));
        var allowed = 0;
        for (var i = 0; i < 5; i++)
        {
            if ((await limiter.AttemptAsync("login", 2, static _ => new ValueTask<bool>(true), 60)).Allowed)
                allowed++;
        }
        Assert.Equal(2, allowed); // 3 when the take-back created the count at -1
        Assert.Equal(2, await limiter.AttemptsAsync("login"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task V1_3_IncrementIfLive_ChangesOnlyALiveCount(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        Assert.Null(await s.Cache.IncrementIfLiveAsync("missing", -1));
        Assert.False(await s.Cache.HasAsync("missing"));
        Assert.Equal(3, await s.Cache.IncrementOrCreateAsync("live", 3, 60));
        Assert.Equal(2, await s.Cache.IncrementIfLiveAsync("live", -1));
        Assert.Equal(2, await s.Cache.GetAsync<long?>("live"));
    }

    [Fact]
    public async Task N1_AFailedLotteryPrune_DoesNotFailTheWrite_AndIsLogged()
    {
        await using (var setup = fixture.DataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS cache_prune_fails (key text PRIMARY KEY, value text NOT NULL, expiration bigint NOT NULL);
            CREATE OR REPLACE FUNCTION refuse_cache_delete() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'no deletes'; END $$;
            DROP TRIGGER IF EXISTS refuse_delete ON cache_prune_fails;
            CREATE TRIGGER refuse_delete BEFORE DELETE ON cache_prune_fails FOR EACH ROW EXECUTE FUNCTION refuse_cache_delete();
            """))
            await setup.ExecuteNonQueryAsync();
        var clock = TestClock.Fake();
        var logger = new RecordingLogger();
        var store = new DatabaseStore(fixture.DataSource, table: "cache_prune_fails", time: clock, pruneLottery: (0, 1));
        await store.PutAsync("gone", "1"u8.ToArray(), 1);
        await clock.AdvanceAsync(60);

        var always = new DatabaseStore(fixture.DataSource, table: "cache_prune_fails", time: clock, pruneLottery: (1, 1), logger: logger);
        Assert.True(await always.PutAsync("write", "2"u8.ToArray(), 60));
        Assert.Equal(1, await always.IncrementOrCreateAsync("count", 1, 60));
        Assert.True(await always.AddAsync("added", "3"u8.ToArray(), 60));
        Assert.Equal(3, logger.Warnings);
        Assert.NotNull(await always.GetAsync("write"));
    }

    // ---- Verification 2 ---------------------------------------------------------------------------------------

    [Fact]
    public async Task V2_1_OnTheFileStore_AClearThatRacesAHitOrATakeBack_IsNeverLost()
    {
        var directory = Path.Combine(Path.GetTempPath(), "laranet-cache-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = TestClock.Fake();
            var cache = new CacheRepository(new FileStore(directory, time: clock), "file", new CacheContext(clock));
            var limiter = new RateLimiter(cache);
            int lostToHit = 0, lostToTakeBack = 0, lostToFlush = 0;
            for (var round = 0; round < 200; round++)
            {
                // A clear against a hit on a count of 5: afterwards the count is 1 (clear first) or gone (hit first).
                await limiter.ClearAsync("login");
                for (var i = 0; i < 5; i++)
                    await limiter.HitAsync("login", 60);
                await RunTogetherAsync(2, i => i == 0 ? limiter.ClearAsync("login").AsTask() : limiter.HitAsync("login", 60).AsTask());
                if (await limiter.AttemptsAsync("login") > 1)
                    lostToHit++;

                // A clear against a take-back on a count of 2: either order leaves nothing.
                await limiter.ClearAsync("login");
                await limiter.HitAsync("login", 60);
                await limiter.HitAsync("login", 60);
                await RunTogetherAsync(2, i => i == 0 ? limiter.ClearAsync("login").AsTask() : limiter.TakeBackHitAsync("login").AsTask());
                if (await limiter.AttemptsAsync("login") != 0)
                    lostToTakeBack++;

                // A flush against a hit on a count of 5.
                for (var i = 0; i < 5; i++)
                    await limiter.HitAsync("login", 60);
                await RunTogetherAsync(2, i => i == 0 ? cache.FlushAsync().AsTask() : limiter.HitAsync("login", 60).AsTask());
                if (await limiter.AttemptsAsync("login") > 1)
                    lostToFlush++;
            }
            Assert.Equal((0, 0, 0), (lostToHit, lostToTakeBack, lostToFlush));
            Assert.InRange(Directory.GetFiles(directory, "*.lock", SearchOption.AllDirectories).Length, 1, 256); // flush keeps the stripes
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task V2_2_AMemoRepository_SharesAFlightWithTheStoreItWraps_ButNotATaggedOne()
    {
        var context = new CacheContext();
        var store = new ArrayStore();
        var base_ = new CacheRepository(store, "array", context);
        var memo = new CacheRepository(new MemoizedStore(base_), "array", context);
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leader = base_.RememberAsync<string>("k", 60, async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.SetResult();
            await gate.Task;
            return "shared";
        }).AsTask();
        await entered.Task;
        var waiter = memo.RememberAsync<string>("k", 60, _ =>
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<string>("memo ran");
        }).AsTask();
        await Task.Delay(100);
        Assert.False(waiter.IsCompleted); // it joined the base flight
        gate.SetResult();
        Assert.Equal(("shared", "shared", 1), (await leader, await waiter, calls));

        // A memo over a tagged repository reads other entries, so it never joins the untagged flight.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var untagged = base_.RememberAsync<string>("t", 60, async _ =>
        {
            started.SetResult();
            await hold.Task;
            return "untagged";
        }).AsTask();
        await started.Task;
        var taggedMemo = new CacheRepository(new MemoizedStore(base_.Tags("people")), "array", context);
        Assert.Equal("tagged", await taggedMemo.RememberAsync<string>("t", 60, static _ => new ValueTask<string>("tagged")).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        hold.SetResult();
        Assert.Equal("untagged", await untagged);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------

    private static Task RunTogetherAsync(int count, Func<int, Task> call)
    {
        var index = -1;
        return RunTogetherAsync(count, async () =>
        {
            await call(Interlocked.Increment(ref index));
            return true;
        });
    }

    /// <summary>Starts <paramref name="count"/> calls on pool threads, released together.</summary>
    private static async Task<T[]> RunTogetherAsync<T>(int count, Func<Task<T>> call)
    {
        using var ready = new CountdownEvent(count);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            ready.Signal();
            await go.Task;
            return await call();
        })).ToArray();
        ready.Wait(TimeSpan.FromSeconds(30));
        go.SetResult();
        return await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private async Task<long> CountExpiredAsync(TestClock clock)
    {
        await using var command = fixture.DataSource.CreateCommand("SELECT count(*) FROM cache WHERE expiration <= @now");
        command.Parameters.Add(new Npgsql.NpgsqlParameter("now", clock.GetUtcNow().ToUnixTimeSeconds()));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        private int _warnings;

        public int Warnings => Volatile.Read(ref _warnings);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning && exception is not null)
                Interlocked.Increment(ref _warnings);
        }
    }
}
