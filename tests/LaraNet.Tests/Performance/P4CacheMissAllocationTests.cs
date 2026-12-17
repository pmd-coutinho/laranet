using LaraNet.Core.Cache;
using LaraNet.Tests.Cache;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// P4 (M13 revise item): what a <c>remember</c> miss allocates in the repository, measured on the array store, whose
/// calls complete synchronously, so the current thread's allocation counter sees the whole miss. The figure is the
/// benchmark's miss row (forget, then remember) without the network client: the single-flight id, its
/// <see cref="TaskCompletionSource{TResult}"/>, the callback wrappers and the serialized value.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P4CacheMissAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 200;
    private const int Iterations = 2_000;
    private const int Rounds = 5;

    // Before P4: 632 B per forget-and-remember on Linux x64 (the joined flight id string, the recheck delegate).
    // After: 456 B. The bound sits between.
    private const long MaxBytesPerMiss = 540;

    [ReleaseOnlyFact]
    public async Task ARememberMiss_OnTheArrayStore_AllocatesNoMoreThanTheBound()
    {
        var context = new CacheContext(serializer: new CacheSerializer([CacheTestJsonContext.Default]));
        var cache = new CacheRepository(new ArrayStore(), "array", context);
        const string key = "p4-alloc-miss:0123456789abcdef0123456789abcdef";

        async ValueTask<int> MissAsync()
        {
            await cache.ForgetAsync(key);
            return await cache.RememberAsync(key, 600, static () => 42);
        }

        for (var i = 0; i < Warmup; i++)
            Assert.Equal(42, await MissAsync());

        var best = long.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++)
            {
                var pending = MissAsync();
                Assert.True(pending.IsCompletedSuccessfully); // the array store never yields: one thread did all of it
                _ = pending.Result;
            }
            best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / Iterations);
        }

        output.WriteLine($"remember miss (forget + remember), array store: {best} B/op (bound {MaxBytesPerMiss})");
        Assert.True(best <= MaxBytesPerMiss, $"A remember miss allocated {best} B, over the {MaxBytesPerMiss} B bound.");
    }
}
