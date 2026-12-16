// Cases ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: tests/Cache.
// See THIRD-PARTY-NOTICES.md.
using LaraNet.Core.Cache;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// The repository, ported from Laravel 12's <c>tests/Cache/CacheRepositoryTest.php</c>, <c>CacheEventsTest.php</c>,
/// <c>CacheTaggedCacheTest.php</c>, <c>tests/Integration/Cache/RepositoryTest.php</c> (flexible),
/// <c>MemoizedStoreTest.php</c> and <c>FailoverStoreTest.php</c>. Behaviour, not mocks: each test runs on the array store
/// with a fake clock unless the Laravel test was about another store.
/// </summary>
public sealed class RepositoryParityTests
{
    private readonly TestClock _clock = TestClock.Fake(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly EventDispatcher _events = new();
    private readonly CacheRefreshes _refreshes = new(deferred: true);
    private readonly CacheRepository _cache;

    public RepositoryParityTests()
    {
        _cache = NewCache(new ArrayStore(_clock));
    }

    private CacheRepository NewCache(ICacheStore store, string name = "array")
        => new(store, name, new CacheContext(_clock, new CacheSerializer([CacheTestJsonContext.Default]), _events, _refreshes));

    // ---- CacheRepositoryTest --------------------------------------------------------------------------------

    [Fact]
    public async Task PutWithNullTtl_RemembersForever_ForPutPutManyAndAdd()
    {
        await _cache.PutAsync("foo", "bar");
        await _cache.PutManyAsync(new Dictionary<string, string> { ["a"] = "1" });
        Assert.True(await _cache.AddAsync("b", "2"));
        await _clock.AdvanceAsync(TimeSpan.FromDays(3650));
        Assert.Equal(("bar", "1", "2"), (await _cache.GetAsync<string>("foo"), await _cache.GetAsync<string>("a"), await _cache.GetAsync<string>("b")));
    }

    [Fact]
    public async Task AddWithAPastOrZeroTtl_ReturnsImmediately()
    {
        Assert.False(await _cache.AddAsync("foo", "bar", 0));
        Assert.False(await _cache.AddAsync("foo", "bar", _clock.GetUtcNow().AddSeconds(-1)));
        Assert.True(await _cache.AddAsync("foo", "bar", TimeSpan.FromMinutes(1)));
        Assert.False(await _cache.HasAsync("missing"));
    }

    [Fact]
    public async Task RemovingMultipleKeys_FailsIfOneFails()
    {
        await _cache.PutAsync("a", 1, 60);
        await _cache.PutAsync("b", 2, 60);
        Assert.True(await _cache.DeleteMultipleAsync(["a", "b"]));
        await _cache.PutAsync("a", 1, 60);
        Assert.False(await _cache.DeleteMultipleAsync(["a", "missing"]));
        Assert.False(await _cache.HasAsync("a"));
    }

    [Fact]
    public async Task GetMultiple_AndManyWithOneTwoThreeKeys()
    {
        await _cache.PutManyAsync(new Dictionary<string, string> { ["foo"] = "bar", ["baz"] = "qux" }, 60);
        var values = await _cache.GetMultipleAsync(["foo", "baz", "missing"], "default");
        Assert.Equal(["bar", "qux", "default"], new[] { values["foo"], values["baz"], values["missing"] });
        Assert.Equal(["foo", "baz", "missing"], values.Keys);
    }

    [Fact]
    public async Task TypedGetters_ReturnOrThrowLikeLaravel()
    {
        await _cache.PutAsync("string", "hello", 60);
        await _cache.PutAsync("int", 42, 60);
        await _cache.PutAsync("numeric", "42", 60);
        await _cache.PutAsync("float-text", "3.5", 60);
        await _cache.PutAsync("float", 3.5, 60);
        await _cache.PutAsync("bool", true, 60);
        await _cache.PutAsync("list", new List<int> { 1 }, 60);

        Assert.Equal("hello", await _cache.StringAsync("string"));
        Assert.Equal("default", await _cache.StringAsync("missing", "default"));
        Assert.Equal("Cache value for key [int] must be a string, number given.",
            (await Assert.ThrowsAsync<InvalidOperationException>(async () => await _cache.StringAsync("int"))).Message);

        Assert.Equal(42, await _cache.IntegerAsync("int"));
        Assert.Equal(42, await _cache.IntegerAsync("numeric"));
        Assert.Equal(7, await _cache.IntegerAsync("missing", 7));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _cache.IntegerAsync("float-text"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _cache.IntegerAsync("string"));

        Assert.Equal(3.5, await _cache.FloatAsync("float"));
        Assert.Equal(3.5, await _cache.FloatAsync("float-text"));
        Assert.Equal(42.0, await _cache.FloatAsync("int"));
        Assert.Equal(1.5, await _cache.FloatAsync("missing", 1.5));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _cache.FloatAsync("string"));

        Assert.True(await _cache.BooleanAsync("bool"));
        Assert.False(await _cache.BooleanAsync("missing", false));
        Assert.Equal("Cache value for key [list] must be a boolean, array given.",
            (await Assert.ThrowsAsync<InvalidOperationException>(async () => await _cache.BooleanAsync("list"))).Message);
    }

    [Fact]
    public async Task Get_OfAnUnregisteredType_ExplainsHowToRegisterIt()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(async () => await _cache.PutAsync("x", new Uri("https://example.com"), 60));
        Assert.Contains(nameof(Uri), error.Message);
        Assert.Contains("AddJsonContext", error.Message);
    }

    [Fact]
    public async Task WithoutOverlapping_ExecutesTheCallbackUnderTheLock_AndThrowsOnTimeout()
    {
        Assert.Equal("result", await _cache.WithoutOverlappingAsync("job", async _ =>
        {
            Assert.False(await _cache.Lock("job").GetAsync());
            return "result";
        }, lockFor: 10, waitFor: 1));

        var held = _cache.Lock("busy", 10);
        Assert.True(await held.GetAsync());
        await Assert.ThrowsAsync<LockTimeoutException>(async () =>
            await _cache.WithoutOverlappingAsync("busy", _ => new ValueTask<int>(1), lockFor: 10, waitFor: 1));
        // The owner is passed to the lock: the callback runs as that owner, so it can hand the lock on.
        await held.ReleaseAsync();
        Assert.Equal(2, await _cache.WithoutOverlappingAsync("busy", async _ =>
        {
            Assert.True(await _cache.RestoreLock("busy", "worker-7").IsOwnedByCurrentProcessAsync());
            return 2;
        }, lockFor: 10, waitFor: 1, owner: "worker-7"));
    }

    // ---- CacheTaggedCacheTest --------------------------------------------------------------------------------

    [Fact]
    public async Task TaggedCache_SavesFlushesIncrementsAndReadsMany()
    {
        var tagged = _cache.Tags("bop", "zap");
        await tagged.PutAsync("foo", "bar", _clock.GetUtcNow().AddMinutes(10));
        Assert.Equal("bar", await tagged.GetAsync<string>("foo"));
        Assert.Null(await _cache.Tags("zap", "bop").GetAsync<string>("foo")); // the order of tags matters

        await tagged.ForeverAsync("forever", 1);
        Assert.Equal(6, await tagged.IncrementAsync("forever", 5));
        Assert.Equal(4, await tagged.DecrementAsync("forever", 2));
        var many = await tagged.ManyAsync(new Dictionary<string, string> { ["foo"] = "x", ["missing"] = "default" });
        Assert.Equal(("bar", "default"), (many["foo"], many["missing"]));

        await _cache.Tags("bop").FlushAsync();
        Assert.Null(await tagged.GetAsync<string>("foo"));
        Assert.Null(await tagged.GetAsync<int?>("forever"));
        Assert.Equal(1, await _cache.Tags("bop", "zap").IncrementAsync("forever"));
    }

    // ---- CacheEventsTest -------------------------------------------------------------------------------------

    [Fact]
    public async Task Events_ForEveryOperation_IncludeTheTags()
    {
        var recorded = new List<object>();
        _events.ListenToAll(recorded.Add);

        await _cache.HasAsync("foo");
        Assert.IsType<CacheMissed>(recorded[^1]);
        await _cache.Tags("taylor").PutAsync("foo", "bar", 99);
        var written = Assert.IsType<KeyWritten>(recorded[^1]);
        Assert.Equal(("foo", "\"bar\"", 99), (written.Key, written.Value, written.Seconds));
        Assert.Equal(["taylor"], written.Tags);
        Assert.Equal("bar", await _cache.Tags("taylor").PullAsync<string>("foo"));
        Assert.IsType<KeyForgotten>(recorded[^1]);
        Assert.IsType<CacheHit>(recorded[^3]);

        recorded.Clear();
        await _cache.RememberForeverAsync("forever", () => "value");
        Assert.Equal(["RetrievingKey", "CacheMissed", "WritingKey", "KeyWritten"], recorded.Select(static e => e.GetType().Name));
        Assert.Null(((KeyWritten)recorded[^1]).Seconds);

        recorded.Clear();
        await _cache.ForgetAsync("missing");
        Assert.Equal(["ForgettingKey", "KeyForgetFailed"], recorded.Select(static e => e.GetType().Name));

        recorded.Clear();
        await _cache.FlushAsync();
        Assert.Equal(["CacheFlushing", "CacheFlushed"], recorded.Select(static e => e.GetType().Name));
        Assert.All(recorded.Cast<CacheEvent>(), e => Assert.Equal("array", e.StoreName));
    }

    [Fact]
    public async Task Events_FlushFailure_DispatchesCacheFlushFailed()
    {
        var cache = NewCache(new FileStore(Path.Combine(Path.GetTempPath(), "laranet-missing-" + Guid.NewGuid().ToString("N"))), "file");
        var recorded = new List<object>();
        _events.ListenToAll(recorded.Add);
        Assert.False(await cache.FlushAsync());
        Assert.Equal(["CacheFlushing", "CacheFlushFailed"], recorded.Select(static e => e.GetType().Name));
    }

    [Fact]
    public async Task Events_AreNotBuiltWithoutListeners()
    {
        // Nothing listens: no payload is turned into event text (the hot path stays allocation-light).
        Assert.False(_events.HasListeners<CacheHit>());
        await _cache.PutAsync("foo", "bar", 60);
        Assert.Equal("bar", await _cache.GetAsync<string>("foo"));
    }

    // ---- flexible (tests/Integration/Cache/RepositoryTest.php) -----------------------------------------------

    [Fact]
    public async Task StaleWhileRevalidate()
    {
        var count = 0;
        ValueTask<int> Next(CancellationToken _) => new(++count);
        const string Created = CacheRepository.FlexibleCreatedPrefix + "foo";

        // Empty: the value is computed and stored, with its creation time.
        Assert.Equal(1, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(0, _refreshes.Count);
        Assert.Equal(1, await _cache.GetAsync<int>("foo"));
        Assert.Equal(946684800, await _cache.GetAsync<long>(Created));

        // Fresh: served from the cache.
        Assert.Equal(1, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(0, _refreshes.Count);

        // Stale: the old value, and one refresh is queued; a second call queues no other.
        await _clock.AdvanceAsync(11);
        Assert.Equal(1, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(1, _refreshes.Count);
        Assert.Equal(1, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(1, _refreshes.Count);
        Assert.Equal(946684800, await _cache.GetAsync<long>(Created));

        // The end of the request runs it.
        await _refreshes.RunPendingAsync();
        Assert.Equal(0, _refreshes.Count);
        Assert.Equal(2, await _cache.GetAsync<int>("foo"));
        Assert.Equal(946684811, await _cache.GetAsync<long>(Created));
        Assert.Equal(2, await _cache.FlexibleAsync("foo", 10, 20, Next));

        // Past the stale time the value is gone and computed inline.
        await _clock.AdvanceAsync(21);
        Assert.Equal(3, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(0, _refreshes.Count);
        Assert.Equal(946684832, await _cache.GetAsync<long>(Created));

        // Another process holds the refresh lock: the queued refresh does nothing.
        await _clock.AdvanceAsync(11);
        Assert.Equal(3, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(1, _refreshes.Count);
        var gate = _cache.Lock(CacheRepository.FlexibleLockPrefix + "foo");
        Assert.True(await gate.AcquireAsync());
        await _refreshes.RunAsync(_refreshes.Ids.Single());
        Assert.Equal(1, _refreshes.Count);
        Assert.Equal(3, await _cache.GetAsync<int>("foo"));
        Assert.Equal(946684832, await _cache.GetAsync<long>(Created));
        Assert.True(await gate.ReleaseAsync());

        // Free again: the refresh runs.
        await _refreshes.RunPendingAsync();
        Assert.Equal(4, await _cache.GetAsync<int>("foo"));
        Assert.Equal(946684843, await _cache.GetAsync<long>(Created));

        // Someone else refreshed first: the queued refresh leaves their value alone.
        await _clock.AdvanceAsync(11);
        Assert.Equal(4, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(1, _refreshes.Count);
        await _cache.PutManyAsync(new Dictionary<string, long> { ["foo"] = 99, [Created] = 946684863 });
        await _refreshes.RunPendingAsync();
        Assert.Equal(99, await _cache.FlexibleAsync("foo", 10, 20, Next));
        Assert.Equal(0, _refreshes.Count);
        Assert.Equal(946684863, await _cache.GetAsync<long>(Created));
        Assert.Equal(4, count);
    }

    [Fact]
    public async Task Flexible_HandlesAStrayCreatedKeyAfterTheMainKeyIsForgotten()
    {
        var cache = NewCache(new ArrayStore(_clock));
        Assert.Equal(1, await cache.FlexibleAsync("count", 5, 10, _ => new ValueTask<int>(1)));
        await cache.ForgetAsync("count");
        Assert.Equal(2, await cache.FlexibleAsync("count", 5, 10, _ => new ValueTask<int>(2)));
    }

    [Fact]
    public async Task Flexible_FileStore_ClearsTheCreatedKeyOnForgetAndOnExpiry()
    {
        var directory = Path.Combine(Path.GetTempPath(), "laranet-cache-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var files = new FileStore(directory, time: _clock);
            var cache = NewCache(files, "file");
            const string Created = CacheRepository.FlexibleCreatedPrefix + "count";
            await cache.FlexibleAsync("count", 5, 10, _ => new ValueTask<int>(1));
            Assert.True(await cache.HasAsync(Created));
            await cache.ForgetAsync("count");
            Assert.False(File.Exists(files.PathFor(Created)));

            await cache.FlexibleAsync("count", 5, 10, _ => new ValueTask<int>(1));
            await _clock.AdvanceAsync(20);
            Assert.True(await cache.MissingAsync("count"));
            Assert.False(File.Exists(files.PathFor("count")));
            Assert.True(await cache.MissingAsync(Created));
            Assert.False(File.Exists(files.PathFor(Created)));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Flexible_RoundsAbsoluteTimesDown()
    {
        // Laravel: DateTime TTLs are measured from "now", so the stale time already includes the time passed.
        await _cache.FlexibleAsync("foo", _clock.GetUtcNow().AddSeconds(10), _clock.GetUtcNow().AddSeconds(20), _ => new ValueTask<int>(1));
        await _clock.AdvanceAsync(19);
        Assert.True(await _cache.HasAsync("foo"));
        await _clock.AdvanceAsync(1);
        Assert.False(await _cache.HasAsync("foo"));
    }

    [Fact]
    public async Task Flexible_ScopedCallback_RunsInANewScope()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddCache(options => options.AddArray());
        services.AddSingleton<TimeProvider>(_clock);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<ScopedCounter>(services);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var cache = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<CacheRepository>(provider);
        var refreshes = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<CacheRefreshes>(provider);

        var scopes = new List<ScopedCounter>();
        ValueTask<int> Load(IServiceProvider scoped, CancellationToken _)
        {
            var counter = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ScopedCounter>(scoped);
            scopes.Add(counter);
            return new(scopes.Count);
        }

        Assert.Equal(1, await cache.FlexibleAsync<int>("scoped", 1, 10, Load));
        await _clock.AdvanceAsync(2);
        Assert.Equal(1, await cache.FlexibleAsync<int>("scoped", 1, 10, Load));
        await refreshes.WhenIdleAsync();
        Assert.Equal(2, await cache.GetAsync<int>("scoped"));
        Assert.Equal(2, scopes.Distinct().Count());
    }

    private sealed class ScopedCounter;

    // ---- MemoizedStoreTest -----------------------------------------------------------------------------------

    [Fact]
    public async Task Memo_MemoizesValuesAndNulls_AndWritesForgetTheMemo()
    {
        var store = new ArrayStore(_clock);
        var underlying = NewCache(store);
        var memo = new CacheRepository(new MemoizedStore(underlying), "array", underlying.Context) { Events = null };

        await underlying.PutAsync("name", "Tim", 60);
        Assert.Equal("Tim", await memo.GetAsync<string>("name"));
        await store.PutAsync("name", CacheSerializer.Default.Serialize("Taylor"), 60);
        Assert.Equal("Tim", await memo.GetAsync<string>("name")); // memoized
        Assert.Null(await memo.GetAsync<string>("missing"));
        await underlying.PutAsync("missing", "now here", 60);
        Assert.Null(await memo.GetAsync<string>("missing")); // nulls are memoized too

        var many = await memo.ManyAsync<string>(["name", "other"]);
        Assert.Equal(("Tim", null), (many["name"], many["other"]));

        await memo.PutAsync("name", "Nuno", 60);
        Assert.Equal("Nuno", await memo.GetAsync<string>("name"));
        await memo.ForeverAsync("name", "Jess");
        Assert.Equal("Jess", await memo.GetAsync<string>("name"));
        await memo.ForgetAsync("missing");
        Assert.Null(await memo.GetAsync<string>("missing"));
        await memo.PutAsync("n", 1, 60);
        Assert.Equal(1, await memo.GetAsync<int>("n"));
        await memo.IncrementAsync("n");
        Assert.Equal(2, await memo.GetAsync<int>("n"));
        await memo.DecrementAsync("n", 2);
        Assert.Equal(0, await memo.GetAsync<int>("n"));
        await memo.FlushAsync();
        Assert.Null(await memo.GetAsync<string>("name"));
        Assert.Equal(underlying.Prefix, memo.Prefix);
    }

    [Fact]
    public async Task Memo_DispatchesOnlyTheDecoratedStoresEvents_AndSupportsLocksAndFlexible()
    {
        var underlying = NewCache(new ArrayStore(_clock));
        var memo = new CacheRepository(new MemoizedStore(underlying), "array", underlying.Context) { Events = null };
        var recorded = new List<object>();
        _events.ListenToAll(recorded.Add);
        await memo.GetAsync<string>("foo");
        await memo.GetAsync<string>("foo");
        Assert.Equal(["RetrievingKey", "CacheMissed"], recorded.Select(static e => e.GetType().Name));

        var held = memo.Lock("lock", 10);
        Assert.True(await held.GetAsync());
        Assert.True(await memo.RestoreLock("lock", held.Owner).ReleaseAsync());
        Assert.Equal(5, await memo.FlexibleAsync("flex", 10, 20, _ => new ValueTask<int>(5)));
        Assert.Equal(5, await underlying.GetAsync<int>("flex"));
    }

    // ---- FailoverStoreTest -----------------------------------------------------------------------------------

    [Fact]
    public async Task Failover_UsesTheNextStoreWhenOneThrows_AndReportsTheFailureOnce()
    {
        var healthy = NewCache(new ArrayStore(_clock), "array");
        var broken = NewCache(new BrokenStore(), "broken");
        var failover = NewCache(new FailoverStore(name => name == "broken" ? broken : healthy, ["broken", "array"], _events), "failover");
        var failures = new List<CacheFailedOver>();
        _events.Listen<CacheFailedOver>(failures.Add);

        Assert.True(await failover.PutAsync("foo", "bar", 60));
        Assert.Equal("bar", await failover.GetAsync<string>("foo"));
        Assert.Equal("bar", await healthy.GetAsync<string>("foo"));
        Assert.True(await failover.Lock("job", 10).GetAsync());
        Assert.Single(failures);
        Assert.Equal("broken", failures[0].StoreName);

        var all = NewCache(new FailoverStore(_ => broken, ["broken"]), "failover");
        await Assert.ThrowsAsync<IOException>(async () => await all.GetAsync<string>("foo"));
    }

    // ---- CacheManagerTest ------------------------------------------------------------------------------------

    [Fact]
    public void Manager_ResolvesConfiguredStoresOnce_AndRejectsUnknownOnes()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddCache(options =>
        {
            options.AddArray().AddArray("second").AddNull();
            options.Default = "second";
            options.Extend("custom", static _ => new NullStore());
            options.AddStore("mine", "custom", prefix: "p_");
        });
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var manager = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<CacheManager>(provider);

        Assert.Same(manager.Store(), manager.Store("second"));
        Assert.NotSame(manager.Store("array"), manager.Store("second"));
        Assert.Same(manager.Store(), Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<CacheRepository>(provider));
        Assert.IsType<NullStore>(manager.Store("mine").Store);
        Assert.Equal("Cache store [nope] is not defined.", Assert.Throws<InvalidOperationException>(() => manager.Store("nope")).Message);

        var before = manager.Store("array");
        manager.ForgetDriver("array");
        Assert.NotSame(before, manager.Store("array"));
        Assert.Equal("ondemand", manager.Build(new CacheStoreDefinition("array", static c => new ArrayStore(c.Time))).Name);
    }

    [Fact]
    public async Task Manager_PrefixesDatabaseAndRedisStyleStores_WithTheConfiguredPrefix()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddCache(options =>
        {
            options.Prefix = "app_";
            options.Extend("probe", static c => new PrefixProbe(c.Prefix));
            options.AddStore("default-prefix", "probe");
            options.AddStore("own-prefix", "probe", prefix: "mine_");
        });
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var manager = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<CacheManager>(provider);
        Assert.Equal("app_", manager.Store("default-prefix").Prefix);
        Assert.Equal("mine_", manager.Store("own-prefix").Prefix);
    }

    private sealed class PrefixProbe(string prefix) : ICacheStore
    {
        private readonly NullStore _inner = new();
        public string Prefix => prefix;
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

    private sealed class BrokenStore : ICacheStore, ILockProvider
    {
        public string Prefix => string.Empty;
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => throw new IOException("down");
        public ValueTask<bool> FlushAsync(CancellationToken ct = default) => throw new IOException("down");
        public AtomicLock Lock(string name, int seconds = 0, string? owner = null) => throw new IOException("down");
        public AtomicLock RestoreLock(string name, string owner) => throw new IOException("down");
    }
}
