using LaraNet.Core.Cache;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// P4 (M13 revise item): a <c>remember</c> miss reads the store once and writes once, as HybridCache's
/// <c>GetOrCreateAsync</c> does, while the single-flight leader still rereads the store when a previous flight on the
/// key may have stored it since the caller's own read (review finding 4).
/// </summary>
public sealed class P4RememberMissTests(CacheStoreFixture fixture) : IClassFixture<CacheStoreFixture>
{
    private const int RedisDatabase = 4;

    public static TheoryData<string> Stores => StoreUnderTest.ContractStores;

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task P4_ARememberMiss_ReadsTheStoreOnce_AndWritesOnce(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var counting = new CountingStore(s.Store);
        var cache = new CacheRepository(counting, kind, s.Context);

        Assert.Equal(7, await cache.RememberAsync("p4-miss", 60, static () => 7));
        Assert.Equal((1, 0, 1), (counting.Gets, counting.Manys, counting.Writes));

        Assert.Equal(7, await cache.RememberAsync("p4-miss", 60, static () => 8)); // a hit: one read, no write
        Assert.Equal((2, 0, 1), (counting.Gets, counting.Manys, counting.Writes));

        // The same after a flight on the key has ended: the next caller reads after it, so it needs no recheck.
        await cache.ForgetAsync("p4-miss");
        Assert.Equal(9, await cache.RememberAsync("p4-miss", 60, static () => 9));
        Assert.Equal((3, 0, 2), (counting.Gets, counting.Manys, counting.Writes));
    }

    [Theory]
    [InlineData("array")]
    [InlineData("database")]
    public async Task P4_AFlexibleColdMiss_ReadsTheStoreOnce_AndWritesOnce(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var counting = new CountingStore(s.Store);
        var cache = new CacheRepository(counting, kind, s.Context);

        Assert.Equal("fresh", await cache.FlexibleAsync("p4-cold", 10, 60, static _ => new ValueTask<string>("fresh")));
        Assert.Equal((0, 1, 1), (counting.Gets, counting.Manys, counting.Writes));
    }

    /// <summary>
    /// The condition the recheck is still for: this caller misses, then a previous flight on the key stores the value
    /// and ends before this caller looks for a flight to join. The caller leads a new flight, so it must read the
    /// store again rather than run its callback a second time.
    /// </summary>
    [Theory]
    [InlineData("array")]
    [InlineData("database")]
    [InlineData("redis")]
    public async Task P4_AMissThatAFinishedFlightOvertook_RechecksTheStore_AndDoesNotRunTheCallbackAgain(string kind)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var gated = new CountingStore(s.Store);
        var cache = new CacheRepository(gated, kind, s.Context);
        var late = gated.HoldNextGet();

        var lateCalls = 0;
        var lateCaller = cache.RememberAsync("p4-raced", 60, () =>
        {
            Interlocked.Increment(ref lateCalls);
            return "late";
        }).AsTask();
        await late.Read.Task.WaitAsync(TimeSpan.FromSeconds(10)); // it has read the store and missed

        Assert.Equal("first", await cache.RememberAsync("p4-raced", 60, static () => "first")); // a whole flight
        late.Release.SetResult();

        Assert.Equal("first", await lateCaller.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, lateCalls);
        Assert.Equal(3, gated.Gets); // the late read, the first caller's read, the late caller's recheck
        Assert.Equal("first", await cache.GetAsync<string>("p4-raced"));
    }

    /// <summary>The same race on <c>flexible</c>'s cold path, overtaken by a <c>remember</c> flight on the key.</summary>
    [Fact]
    public async Task P4_AFlexibleColdMissThatAFinishedFlightOvertook_RechecksTheStore()
    {
        await using var s = await StoreUnderTest.CreateAsync("array", fixture, RedisDatabase);
        var gated = new CountingStore(s.Store);
        var cache = new CacheRepository(gated, "array", s.Context);
        var late = gated.HoldNextMany();

        var lateCalls = 0;
        var lateCaller = cache.FlexibleAsync("p4-flex-raced", 10, 60, _ =>
        {
            Interlocked.Increment(ref lateCalls);
            return new ValueTask<string>("late");
        }).AsTask();
        await late.Read.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("first", await cache.FlexibleAsync("p4-flex-raced", 10, 60, static _ => new ValueTask<string>("first")));
        late.Release.SetResult();

        Assert.Equal("first", await lateCaller.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, lateCalls);
    }

    /// <summary>
    /// Review of P4: a local write that lands after a caller missed, but before that caller leads its flight, is found
    /// by the leader, as the unconditional recheck found it, instead of being overwritten by the callback's value.
    /// Every write path through the repository marks its key, including the atomic add and the counters.
    /// </summary>
    [Theory]
    [InlineData("array", "put")]
    [InlineData("array", "forever")]
    [InlineData("array", "add")]
    [InlineData("array", "atomic-add")]
    [InlineData("array", "increment")]
    [InlineData("array", "decrement")]
    [InlineData("array", "increment-or-create")]
    [InlineData("array", "put-many")]
    [InlineData("database", "put")]
    [InlineData("database", "atomic-add")]
    [InlineData("redis", "put")]
    [InlineData("redis", "increment-or-create")]
    public async Task P4_ALocalWriteBetweenTheMissAndTheFlight_IsReturned_NotOverwritten(string kind, string write)
    {
        await using var s = await StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);
        var gated = write is "atomic-add" or "increment-or-create" ? new CountingAtomicStore(s.Store) : new CountingStore(s.Store);
        var cache = new CacheRepository(gated, kind, s.Context);
        var key = "p4-write-raced:" + write;
        await cache.ForgetAsync(key);
        var late = gated.HoldNextGet();

        var lateCalls = 0;
        var lateCaller = cache.RememberAsync(key, 60, () =>
        {
            Interlocked.Increment(ref lateCalls);
            return 99L;
        }).AsTask();
        await late.Read.Task.WaitAsync(TimeSpan.FromSeconds(10)); // it has read the store and missed

        switch (write)
        {
            case "put": await cache.PutAsync(key, 5L, 60); break;
            case "forever": await cache.ForeverAsync(key, 5L); break;
            case "add" or "atomic-add": Assert.True(await cache.AddAsync(key, 5L, 60)); break;
            case "increment": Assert.Equal(5, await cache.IncrementAsync(key, 5)); break;
            case "decrement": Assert.Equal(5, await cache.DecrementAsync(key, -5)); break;
            case "increment-or-create": Assert.Equal(5, await cache.IncrementOrCreateAsync(key, 5, 60)); break;
            case "put-many": await cache.PutManyAsync([new KeyValuePair<string, long>(key, 5L)], 60); break;
        }
        late.Release.SetResult();

        var result = await lateCaller.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, lateCalls);
        Assert.Equal(5L, result);
        Assert.Equal(5L, await cache.GetAsync<long>(key));
    }

    /// <summary>
    /// A stress probe of finding 4 on keys that share one counter stripe: waves of callers on fresh keys, through a
    /// store that yields at random around every call so the reads, writes and flight table interleave. Each key's
    /// callback runs once, and every caller gets its value.
    /// </summary>
    [Fact]
    public async Task P4_Stress_CollidingStripes_RunEachCallbackOncePerKey()
    {
        var context = new CacheContext(serializer: new CacheSerializer([CacheTestJsonContext.Default]));
        var cache = new CacheRepository(new JitterStore(new ArrayStore()), "array", context);
        const int Rounds = 60, KeysPerRound = 6, CallersPerKey = 24;
        var keyIndex = 0;
        for (var round = 0; round < Rounds; round++)
        {
            // Keys in one stripe: the counter moves for every one of them, so some leaders recheck and some do not.
            var keys = new List<string>();
            int? stripe = null;
            while (keys.Count < KeysPerRound)
            {
                var candidate = $"p4-stress:{round}:{keyIndex++}";
                var s = candidate.GetHashCode() & 255;
                stripe ??= s;
                if (s == stripe)
                    keys.Add(candidate);
            }
            var runs = new int[KeysPerRound];
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callers = new List<Task<string>>();
            for (var k = 0; k < KeysPerRound; k++)
            {
                for (var c = 0; c < CallersPerKey; c++)
                {
                    var index = k;
                    callers.Add(Task.Run(async () =>
                    {
                        await start.Task;
                        if (Random.Shared.Next(3) == 0)
                            await Task.Yield();
                        return await cache.RememberAsync(keys[index], 60, async _ =>
                        {
                            Interlocked.Increment(ref runs[index]);
                            await Task.Yield();
                            return keys[index];
                        });
                    }));
                }
            }
            start.SetResult();
            var results = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(30));
            for (var k = 0; k < KeysPerRound; k++)
            {
                Assert.Equal(1, runs[k]);
                Assert.All(results.Skip(k * CallersPerKey).Take(CallersPerKey), r => Assert.Equal(keys[k], r));
            }
        }
    }

    /// <summary>Yields at random before and after every call, so concurrent callers interleave.</summary>
    private sealed class JitterStore(ICacheStore inner) : ICacheStore
    {
        private static async ValueTask JitterAsync()
        {
            if (Random.Shared.Next(2) == 0)
                await Task.Yield();
        }

        public string Prefix => inner.Prefix;

        public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
        {
            await JitterAsync();
            var value = await inner.GetAsync(key, ct);
            await JitterAsync();
            return value;
        }

        public async ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            await JitterAsync();
            var values = await inner.ManyAsync(keys, ct);
            await JitterAsync();
            return values;
        }

        public async ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
        {
            await JitterAsync();
            var written = await inner.PutAsync(key, value, seconds, ct);
            await JitterAsync();
            return written;
        }

        public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default) => inner.PutManyAsync(values, seconds, ct);

        public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => inner.ForeverAsync(key, value, ct);

        public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default) => inner.IncrementAsync(key, value, ct);

        public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => inner.DecrementAsync(key, value, ct);

        public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => inner.ForgetAsync(key, ct);

        public ValueTask<bool> FlushAsync(CancellationToken ct = default) => inner.FlushAsync(ct);
    }

    /// <summary>A <see cref="CountingStore"/> with the atomic add and counters of the store it wraps.</summary>
    private sealed class CountingAtomicStore(ICacheStore inner) : CountingStore(inner), ICacheStoreWithAdd, ICounterStore
    {
        private readonly ICacheStore _inner = inner;

        public ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
            => ((ICacheStoreWithAdd)_inner).AddAsync(key, value, seconds, ct);

        public ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
            => ((ICounterStore)_inner).IncrementOrCreateAsync(key, amount, seconds, ct);

        public ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
            => ((ICounterStore)_inner).IncrementIfLiveAsync(key, amount, ct);
    }

    /// <summary>Counts the store calls a repository makes, and can hold one read after it has been answered.</summary>
    private class CountingStore(ICacheStore inner) : ICacheStore
    {
        private Hold? _nextGet;
        private Hold? _nextMany;

        public int Gets;
        public int Manys;
        public int Writes;

        public sealed record Hold(TaskCompletionSource Read, TaskCompletionSource Release);

        public Hold HoldNextGet() => _nextGet = NewHold();

        public Hold HoldNextMany() => _nextMany = NewHold();

        private static Hold NewHold() => new(
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public string Prefix => inner.Prefix;

        public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Gets);
            var value = await inner.GetAsync(key, ct);
            if (Interlocked.Exchange(ref _nextGet, null) is { } hold)
            {
                hold.Read.SetResult();
                await hold.Release.Task;
            }
            return value;
        }

        public async ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Manys);
            var values = await inner.ManyAsync(keys, ct);
            if (Interlocked.Exchange(ref _nextMany, null) is { } hold)
            {
                hold.Read.SetResult();
                await hold.Release.Task;
            }
            return values;
        }

        public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Writes);
            return inner.PutAsync(key, value, seconds, ct);
        }

        public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Writes);
            return inner.PutManyAsync(values, seconds, ct);
        }

        public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Writes);
            return inner.ForeverAsync(key, value, ct);
        }

        public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default) => inner.IncrementAsync(key, value, ct);

        public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => inner.DecrementAsync(key, value, ct);

        public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => inner.ForgetAsync(key, ct);

        public ValueTask<bool> FlushAsync(CancellationToken ct = default) => inner.FlushAsync(ct);
    }
}
