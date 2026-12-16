// Cases ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: tests/Cache.
// See THIRD-PARTY-NOTICES.md.
using System.Text;
using LaraNet.Core.Cache;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>Ported from Laravel 12's <c>tests/Cache/CacheArrayStoreTest.php</c> (array-specific behaviour).</summary>
public sealed class ArrayStoreParityTests
{
    private readonly TestClock _clock = TestClock.Fake();
    private readonly ArrayStore _store;
    private readonly CacheRepository _cache;

    public ArrayStoreParityTests()
    {
        _store = new ArrayStore(_clock);
        _cache = new CacheRepository(_store, "array", new CacheContext(_clock, new CacheSerializer([CacheTestJsonContext.Default])));
    }

    [Fact]
    public async Task ItemsCanBeSetAndRetrieved_AndTheTtlIsKept()
    {
        Assert.True(await _cache.PutAsync("foo", "bar", 10));
        Assert.Equal("bar", await _cache.GetAsync<string>("foo"));
        var (_, expiresAt) = _store.All()["foo"];
        Assert.Equal(_clock.GetUtcNow().AddSeconds(10), expiresAt);
    }

    [Fact]
    public async Task ItemsCanExpire_AtExactlyTheirSeconds()
    {
        await _cache.PutAsync("foo", "bar", 10);
        await _clock.AdvanceAsync(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        Assert.Equal("bar", await _cache.GetAsync<string>("foo"));
        await _clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        Assert.Null(await _cache.GetAsync<string>("foo"));
    }

    [Fact]
    public async Task StoreItemForever_HasNoExpiry()
    {
        await _cache.ForeverAsync("foo", "bar");
        Assert.Null(_store.All()["foo"].ExpiresAt);
    }

    [Fact]
    public async Task ValuesGetCastedByIncrementOrDecrement_LikePhpInt()
    {
        await _cache.PutAsync("foo", "1", 10);
        Assert.Equal(2, await _cache.IncrementAsync("foo"));
        Assert.Equal(2, await _cache.GetAsync<int>("foo"));
        await _cache.PutAsync("bar", "1", 10);
        Assert.Equal(0, await _cache.DecrementAsync("bar"));
        Assert.Equal(-2, await _cache.DecrementAsync("bar", 2));

        // A non-numeric value counts as 0, as PHP's (int) cast does.
        await _cache.PutAsync("text", "I am string", 10);
        Assert.Equal(1, await _cache.IncrementAsync("text"));
        Assert.Equal(1, await _cache.GetAsync<int>("text"));
    }

    [Fact]
    public async Task NonExistingAndExpiredKeys_AreIncrementedFromZero_AndNeverExpire()
    {
        Assert.Equal(1, await _cache.IncrementAsync("foo"));
        await _clock.AdvanceAsync(TimeSpan.FromDays(3650));
        Assert.Equal(1, await _cache.GetAsync<int>("foo"));

        await _cache.PutAsync("bar", 999, 10);
        await _clock.AdvanceAsync(11);
        Assert.Equal(1, await _cache.IncrementAsync("bar"));
    }

    [Fact]
    public async Task ValuesAreNotStoredByReference()
    {
        var list = new List<string> { "a" };
        await _cache.PutAsync("list", list, 10);
        list.Add("b");
        Assert.Equal(["a"], (await _cache.GetAsync<List<string>>("list"))!);
    }

    [Fact]
    public async Task CanGetAll_AsSerializedPayloads()
    {
        await _cache.PutAsync("foo", "bar", 10);
        await _cache.ForeverAsync("n", 3);
        var all = _store.All();
        Assert.Equal(2, all.Count);
        Assert.Equal("\"bar\"", Encoding.UTF8.GetString(all["foo"].Value));
        Assert.Equal("3", Encoding.UTF8.GetString(all["n"].Value));
    }

    [Fact]
    public async Task Locks_FollowLaravelsArrayLock()
    {
        var owner = _store.Lock("foo", 10);
        Assert.True(await owner.GetAsync());
        Assert.False(await _store.Lock("foo", 10).GetAsync());

        // testLockExpirationLowerBoundary / testCanAcquireLockAgainAfterExpiry
        await _clock.AdvanceAsync(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        Assert.False(await _store.Lock("foo", 10).GetAsync());
        await _clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        Assert.True(await _store.Lock("foo", 10).GetAsync());
        // testExpiredLockCannotBeRefreshedByPreviousOwner
        Assert.False(await owner.RefreshAsync(20));
    }

    [Fact]
    public async Task LockWithNoExpiration_NeverExpires()
    {
        Assert.True(await _store.Lock("foo").GetAsync());
        await _clock.AdvanceAsync(TimeSpan.FromDays(3650));
        Assert.False(await _store.Lock("foo").GetAsync());
    }

    [Fact]
    public async Task ReleasingAfterAnotherOwnerForceReleased_Fails()
    {
        var owner = _store.Lock("foo", 10);
        var wannabe = _store.Lock("foo", 10);
        Assert.True(await owner.GetAsync());
        await wannabe.ForceReleaseAsync();
        Assert.False(await wannabe.ReleaseAsync());
        Assert.False(await owner.ReleaseAsync());
    }

    [Fact]
    public async Task RestoredLocks_KnowTheirOwner()
    {
        var first = _store.Lock("foo", 10);
        Assert.True(await first.GetAsync());
        Assert.True(await _store.RestoreLock("foo", first.Owner).IsOwnedByCurrentProcessAsync());
        Assert.False(await _store.RestoreLock("foo", "other_owner").IsOwnedByCurrentProcessAsync());
        Assert.False(await _store.RestoreLock("bar", "owner").IsOwnedByCurrentProcessAsync());
    }

    [Fact]
    public async Task OwnerCanRefreshALock()
    {
        var owner = _store.Lock("foo", 10);
        Assert.True(await owner.GetAsync());
        await _clock.AdvanceAsync(8);
        Assert.True(await owner.RefreshAsync(20));
        Assert.False(await _store.Lock("foo", 10).RefreshAsync());
        await _clock.AdvanceAsync(15);
        Assert.False(await _store.Lock("foo", 10).GetAsync());
        await _clock.AdvanceAsync(5);
        Assert.True(await _store.Lock("foo", 10).GetAsync());
    }
}
