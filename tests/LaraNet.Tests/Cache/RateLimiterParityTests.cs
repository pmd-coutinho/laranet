// Cases ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: tests/Cache.
// See THIRD-PARTY-NOTICES.md.
using LaraNet.Core.Cache;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// The rate limiter and the <c>throttle</c> middleware, ported from Laravel 12's <c>tests/Cache/CacheRateLimiterTest.php</c>,
/// <c>RateLimiterTest.php</c>, <c>LimitTest.php</c>, <c>ConcurrencyLimiterTest.php</c> and the <c>ThrottleRequests</c>
/// integration tests; plus the cache-backed session store.
/// </summary>
public sealed class RateLimiterParityTests
{
    private readonly TestClock _clock = TestClock.Fake();
    private readonly CacheRepository _cache;
    private readonly RateLimiter _limiter;

    public RateLimiterParityTests()
    {
        _cache = new CacheRepository(new ArrayStore(_clock), "array", new CacheContext(_clock));
        _limiter = new RateLimiter(_cache);
    }

    // ---- CacheRateLimiterTest ------------------------------------------------------------------------------

    [Fact]
    public async Task HitTooManyAttemptsAndAvailableIn()
    {
        Assert.False(await _limiter.TooManyAttemptsAsync("key", 2));
        Assert.Equal(1, await _limiter.HitAsync("key", 60));
        Assert.Equal(2, await _limiter.HitAsync("key", 60));
        Assert.True(await _limiter.TooManyAttemptsAsync("key", 2));
        Assert.Equal(60, await _limiter.AvailableInAsync("key"));
        await _clock.AdvanceAsync(20);
        Assert.Equal(40, await _limiter.AvailableInAsync("key"));
        await _clock.AdvanceAsync(40);
        Assert.Equal(0, await _limiter.AvailableInAsync("key"));
        Assert.False(await _limiter.TooManyAttemptsAsync("key", 2));
        Assert.Equal(0, await _limiter.AttemptsAsync("key"));
    }

    [Fact]
    public async Task IncrementAndDecrement_ByCustomAmounts()
    {
        Assert.Equal(5, await _limiter.IncrementAsync("key", 1, 5));
        Assert.Equal(3, await _limiter.DecrementAsync("key", 1, 2));
        Assert.Equal(3, await _limiter.AttemptsAsync("key"));
        await _clock.AdvanceAsync(1);
        Assert.Equal(0, await _limiter.AttemptsAsync("key"));
    }

    [Fact]
    public async Task Hit_RepairsACountThatOutlivedItsWindow()
    {
        // testHitHasNoMemoryLeak: the count exists without a timer; the hit gives it the window's expiry again.
        await _cache.ForeverAsync("key", 0L);
        Assert.Equal(1, await _limiter.HitAsync("key", 10));
        await _clock.AdvanceAsync(10);
        Assert.False(await _cache.HasAsync("key"));
    }

    [Fact]
    public async Task RemainingAndRetriesLeft_AreNeverNegative()
    {
        await _limiter.HitAsync("key");
        await _limiter.HitAsync("key");
        await _limiter.HitAsync("key");
        Assert.Equal(2, await _limiter.RetriesLeftAsync("key", 5));
        Assert.Equal(0, await _limiter.RemainingAsync("key", 1));
    }

    [Fact]
    public async Task Clear_ForgetsTheCountAndTheTimer()
    {
        await _limiter.HitAsync("key");
        await _limiter.ClearAsync("key");
        Assert.False(await _cache.HasAsync("key"));
        Assert.False(await _cache.HasAsync("key:timer"));
    }

    [Fact]
    public async Task Attempt_RunsTheCallbackUntilTheLimit()
    {
        var first = await _limiter.AttemptAsync("key", 1, _ => new ValueTask<string>("ran"));
        Assert.Equal((true, "ran"), (first.Allowed, first.Value));
        var second = await _limiter.AttemptAsync("key", 1, _ => new ValueTask<string>("ran again"));
        Assert.False(second.Allowed);
        Assert.Null(second.Value);
        var falseResult = await _limiter.AttemptAsync("other", 1, _ => new ValueTask<bool>(false));
        Assert.Equal((true, false), (falseResult.Allowed, falseResult.Value));
    }

    [Theory]
    [InlineData("jôhn", "john")]
    [InlineData("john'doe", "john&#039;doe")]
    [InlineData("Ærøskøbing", "Aroskobing")] // &AElig; keeps its first letter only
    [InlineData("<b>", "lbg")] // &lt;b&gt;, reduced the same way
    public void Keys_AreCleanedOfHtmlEntitiesOnce(string key, string cleaned)
        => Assert.Equal(cleaned, RateLimiter.CleanRateLimiterKey(key));

    [Fact]
    public async Task UnicodeKeys_ShareTheirCleanedCount()
    {
        await _limiter.HitAsync("jôhn");
        Assert.True(await _limiter.TooManyAttemptsAsync("john", 1));
        Assert.True(await _cache.HasAsync("john:timer"));
    }

    // ---- RateLimiterTest and LimitTest ---------------------------------------------------------------------

    [Fact]
    public void NamedLimiters_AreRegisteredAndResolved()
    {
        _limiter.For("test", _ => RateLimit.PerMinute(10).By("x"));
        var limits = _limiter.Limiter("test")!(Request.Create("GET", "/"));
        Assert.Equal(("x", 10, 60), (limits[0].Key, limits[0].MaxAttempts, limits[0].DecaySeconds));
        Assert.Null(_limiter.Limiter("missing"));
    }

    [Fact]
    public async Task LimitsSharingAKey_UseTheirFallbackKeys()
    {
        _limiter.For("user_limiter", request => [RateLimit.PerSecond(3).By(request.Header("X-User")!), RateLimit.PerMinute(5).By(request.Header("X-User")!)]);
        var user1 = _limiter.Limiter("user_limiter")!(Request.Create("GET", "/", headers: new() { ["X-User"] = "123" }));
        var user2 = _limiter.Limiter("user_limiter")!(Request.Create("GET", "/", headers: new() { ["X-User"] = "456" }));
        Assert.Equal("123:attempts:3:decay:1", user1[0].Key);
        Assert.Equal("123:attempts:5:decay:60", user1[1].Key);
        for (var i = 0; i < 3; i++)
        {
            Assert.False(await _limiter.TooManyAttemptsAsync(user1[0].Key, user1[0].MaxAttempts));
            Assert.False(await _limiter.TooManyAttemptsAsync(user2[0].Key, user2[0].MaxAttempts));
            await _limiter.HitAsync(user1[0].Key, user1[0].DecaySeconds);
            await _limiter.HitAsync(user2[0].Key, user2[0].DecaySeconds);
        }
        Assert.NotEqual(user1[1].Key, user2[1].Key);
    }

    [Fact]
    public void Limit_ConstructorsMatchLaravel()
    {
        Assert.Equal((3, 1), (RateLimit.PerSecond(3).MaxAttempts, RateLimit.PerSecond(3).DecaySeconds));
        Assert.Equal(120, RateLimit.PerMinute(3, 2).DecaySeconds);
        Assert.Equal((4, 300), (RateLimit.PerMinutes(5, 4).MaxAttempts, RateLimit.PerMinutes(5, 4).DecaySeconds));
        Assert.Equal(7200, RateLimit.PerHour(3, 2).DecaySeconds);
        Assert.Equal(86400, RateLimit.PerDay(3).DecaySeconds);
        Assert.Equal(("", 60), (RateLimit.Global(5).Key, RateLimit.Global(5).DecaySeconds));
        Assert.True(RateLimit.None.IsUnlimited);
        Assert.Equal("attempts:3:decay:1", RateLimit.PerSecond(3).FallbackKey());
    }

    // ---- ConcurrencyLimiterTest ----------------------------------------------------------------------------

    [Fact]
    public async Task Funnel_LimitsConcurrentHolders_AndReleasesAfterEachTask()
    {
        var inside = 0;
        var maxInside = 0;
        using var start = new ManualResetEventSlim();
        var workers = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await _cache.Funnel("reports").Limit(2).ReleaseAfter(60).Block(10).Sleep(5).ThenAsync(async _ =>
            {
                var now = Interlocked.Increment(ref inside);
                int seen;
                while ((seen = Volatile.Read(ref maxInside)) < now && Interlocked.CompareExchange(ref maxInside, now, seen) != seen)
                {
                }
                await Task.Delay(20);
                Interlocked.Decrement(ref inside);
                return true;
            });
        })).ToArray();
        start.Set();
        Assert.All(await Task.WhenAll(workers), Assert.True);
        Assert.Equal(2, maxInside);
    }

    [Fact]
    public async Task Funnel_FailsImmediatelyWhenFull_AndReleasesIfTheTaskThrows()
    {
        var holders = new[] { _cache.Lock("reports1", 60), _cache.Lock("reports2", 60) };
        foreach (var holder in holders)
            Assert.True(await holder.GetAsync());

        await Assert.ThrowsAsync<LimiterTimeoutException>(async () =>
            await _cache.Funnel("reports").Limit(2).Block(0).ThenAsync(_ => new ValueTask<int>(1)));
        Assert.Equal("failed", await _cache.Funnel("reports").Limit(2).Block(0).ThenAsync(_ => new ValueTask<string>("ran"), _ => new ValueTask<string>("failed")));

        await holders[0].ReleaseAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _cache.Funnel("reports").Limit(2).Block(0).ThenAsync<int>(_ => throw new InvalidOperationException("boom")));
        Assert.Equal(1, await _cache.Funnel("reports").Limit(2).Block(0).ThenAsync(_ => new ValueTask<int>(1)));
    }

    [Fact]
    public async Task Funnel_ReleasesASlotWhoseTaskTookTooLong()
    {
        Assert.True(await _cache.Lock("slow1", 5).GetAsync());
        await Assert.ThrowsAsync<LimiterTimeoutException>(async () =>
            await _cache.Funnel("slow").Limit(1).ReleaseAfter(5).Block(0).ThenAsync(_ => new ValueTask<int>(1)));
        await _clock.AdvanceAsync(5);
        Assert.Equal(1, await _cache.Funnel("slow").Limit(1).ReleaseAfter(5).Block(0).ThenAsync(_ => new ValueTask<int>(1)));
    }

    [Fact]
    public void Funnel_ThrowsWhenTheStoreHasNoLocks()
    {
        var cache = new CacheRepository(new LocklessStore(), "lockless");
        Assert.Throws<NotSupportedException>(() => cache.Funnel("x"));
    }

    // ---- throttle middleware -------------------------------------------------------------------------------

    [Fact]
    public async Task Throttle_With_CountsPerClient_AndAnswers429WithHeaders()
    {
        await using var app = BuildApp(router => router.Get("/limited", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.With(2, 1)));

        var first = await app.Kernel.HandleAsync(Request.Create("GET", "/limited"), default);
        Assert.Equal((200, "2", "1"), (first.StatusCode, first.GetHeader("X-RateLimit-Limit"), first.GetHeader("X-RateLimit-Remaining")));
        var second = await app.Kernel.HandleAsync(Request.Create("GET", "/limited"), default);
        Assert.Equal("0", second.GetHeader("X-RateLimit-Remaining"));

        await _clock.AdvanceAsync(15);
        var limited = await app.Kernel.HandleAsync(Request.Create("GET", "/limited"), default);
        Assert.Equal(429, limited.StatusCode);
        Assert.Equal("45", limited.GetHeader("Retry-After"));
        Assert.Equal((_clock.GetUtcNow().ToUnixTimeSeconds() + 45).ToString(), limited.GetHeader("X-RateLimit-Reset"));
        Assert.Equal(("2", "0"), (limited.GetHeader("X-RateLimit-Limit"), limited.GetHeader("X-RateLimit-Remaining")));

        await _clock.AdvanceAsync(45);
        Assert.Equal(200, (await app.Kernel.HandleAsync(Request.Create("GET", "/limited"), default)).StatusCode);
    }

    [Fact]
    public async Task Throttle_Using_ANamedLimiter_WithACustomResponseAndAfterCallback()
    {
        await using var app = BuildApp(router =>
        {
            router.Get("/named", static (_, request) => ValueTask.FromResult(request.Query("fail") is null ? Response.Text("ok") : Response.Error("bad", 422)), Throttle.Using("named"));
            router.Get("/unlimited", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.Using("open"));
            router.Get("/undefined", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.Using("nope"));
        });
        var limiter = app.Services.GetRequiredService<RateLimiter>();
        limiter.For("named", static request => RateLimit.PerMinute(1).By(request.Header("X-Key") ?? "anon")
            .After(static response => response.StatusCode >= 400)
            .Response(static (_, headers) => Response.Text("slow down: " + headers["Retry-After"], 429)));
        limiter.For("open", static _ => RateLimit.None);

        // Only failed responses count (the After callback): successes are free.
        for (var i = 0; i < 3; i++)
            Assert.Equal(200, (await app.Kernel.HandleAsync(Request.Create("GET", "/named"), default)).StatusCode);
        Assert.Equal(422, (await app.Kernel.HandleAsync(Request.Create("GET", "/named", query: new() { ["fail"] = "1" }), default)).StatusCode);
        var limited = await app.Kernel.HandleAsync(Request.Create("GET", "/named"), default);
        Assert.Equal((429, "slow down: 60"), (limited.StatusCode, limited.TextBody));
        Assert.Null(limited.GetHeader("Retry-After")); // the callback's response is returned as it is, as in Laravel
        // Another key is counted apart.
        Assert.Equal(200, (await app.Kernel.HandleAsync(Request.Create("GET", "/named", headers: new() { ["X-Key"] = "other" }), default)).StatusCode);

        var unlimited = await app.Kernel.HandleAsync(Request.Create("GET", "/unlimited"), default);
        Assert.Equal(200, unlimited.StatusCode);
        Assert.Null(unlimited.GetHeader("X-RateLimit-Limit"));
        // Laravel throws MissingRateLimiterException; the kernel turns it into a 500.
        Assert.Equal(500, (await app.Kernel.HandleAsync(Request.Create("GET", "/undefined"), default)).StatusCode);
    }

    [Fact]
    public async Task Throttle_WithSeveralLimits_ReportsTheMostRestrictive()
    {
        await using var app = BuildApp(router => router.Get("/multi", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.Using("multi")));
        app.Services.GetRequiredService<RateLimiter>().For("multi", static _ => [RateLimit.PerMinute(10).By("a"), RateLimit.PerMinute(3).By("b")]);
        var response = await app.Kernel.HandleAsync(Request.Create("GET", "/multi"), default);
        Assert.Equal(("3", "2"), (response.GetHeader("X-RateLimit-Limit"), response.GetHeader("X-RateLimit-Remaining")));
    }

    private Application BuildApp(Action<LaraNet.Core.Routing.IRouter> routes)
        => Application.Configure()
            .WithServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddCache();
            })
            .WithRoutes(r => r.Map(routes))
            .Build();

    // ---- Cache-backed sessions (CacheSessionStoreTest) ------------------------------------------------------

    [Fact]
    public async Task CacheSessionStore_SavesLoadsExpiresAndDestroys()
    {
        var store = new CacheSessionStore(_cache, _clock, "sessions:");
        var state = new SessionState(System.Buffers.Text.Base64Url.EncodeToString(new byte[32]), new Dictionary<string, string> { ["user"] = "1" }, [], [], 0, 0);
        var id = await store.SaveAsync(state, _clock.GetUtcNow().AddMinutes(2), exists: false, default);
        Assert.Equal(state.Id, id);
        Assert.True(await _cache.HasAsync("sessions:" + state.Id));

        var loaded = await store.LoadAsync(id!, default);
        Assert.Equal("1", loaded!.Data["user"]);

        // An update of a session that expired in the meantime is not written back.
        await _clock.AdvanceAsync(TimeSpan.FromMinutes(2));
        Assert.Null(await store.LoadAsync(id!, default));
        await store.SaveAsync(state, _clock.GetUtcNow().AddMinutes(2), exists: true, default);
        Assert.Null(await store.LoadAsync(id!, default));

        await store.SaveAsync(state, _clock.GetUtcNow().AddMinutes(2), exists: false, default);
        await store.DestroyAsync(state.Id, default);
        Assert.Null(await store.LoadAsync(id!, default));
    }

    private sealed class LocklessStore : ICacheStore
    {
        private readonly NullStore _inner = new();
        public string Prefix => string.Empty;
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default) => _inner.GetAsync(key, ct);
        public ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default) => _inner.ManyAsync(keys, ct);
        public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default) => _inner.PutAsync(key, value, seconds, ct);
        public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default) => _inner.PutManyAsync(values, seconds, ct);
        public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default) => _inner.IncrementAsync(key, value, ct);
        public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => _inner.DecrementAsync(key, value, ct);
        public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => _inner.ForeverAsync(key, value, ct);
        public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => _inner.ForgetAsync(key, ct);
        public ValueTask<bool> FlushAsync(CancellationToken ct = default) => _inner.FlushAsync(ct);
    }
}
