// Cases ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: tests/Cache.
// See THIRD-PARTY-NOTICES.md.
using System.Text;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// Store-specific behaviour ported from Laravel 12: <c>CacheFileStoreTest</c>, <c>CacheDatabaseStoreTest</c>,
/// <c>FileCacheLockTest</c>, <c>RedisCacheLockTest</c>, <c>RedisStoreTest</c> and <c>CacheNullStoreTest</c>. Where stores
/// differ in Laravel (increment of a missing key, forget's result, lock refresh), they differ here the same way.
/// </summary>
public sealed class StoreParityTests(CacheStoreFixture fixture) : IClassFixture<CacheStoreFixture>
{
    private const int RedisDatabase = 2;

    /// <summary>This test run's Redis key prefix (see <see cref="CacheStoreFixture.RedisPrefix"/>).</summary>
    private static string Prefix => CacheStoreFixture.RedisPrefix;

    private Task<StoreUnderTest> StoreAsync(string kind) => StoreUnderTest.CreateAsync(kind, fixture, RedisDatabase);

    // ---- Increment of missing and non-numeric values ------------------------------------------------------

    [Theory]
    [InlineData("array", 1L)]
    [InlineData("file", 1L)]
    [InlineData("redis", 1L)]
    [InlineData("database", null)] // Laravel's DatabaseStore returns false for a missing key.
    public async Task IncrementOfAMissingKey(string kind, long? expected)
    {
        await using var s = await StoreAsync(kind);
        Assert.Equal(expected, await s.Cache.IncrementAsync("missing"));
        Assert.Equal(expected is not null, await s.Cache.HasAsync("missing"));
    }

    [Theory]
    [InlineData("array")]
    [InlineData("file")]
    [InlineData("database")]
    public async Task IncrementOfANumericString_CastsIt(string kind)
    {
        await using var s = await StoreAsync(kind);
        await s.Cache.PutAsync("n", "41", 60);
        Assert.Equal(42, await s.Cache.IncrementAsync("n"));
        Assert.Equal(42, await s.Cache.GetAsync<long>("n"));
    }

    [Fact]
    public async Task Database_IncrementOfANonNumericValue_ReturnsNull()
    {
        // Laravel: "if (! is_numeric($current)) return false;"
        await using var s = await StoreAsync("database");
        await s.Cache.PutAsync("text", "I am string", 60);
        Assert.Null(await s.Cache.IncrementAsync("text"));
        Assert.Equal("I am string", await s.Cache.GetAsync<string>("text"));
    }

    [Fact]
    public async Task Database_ExpiredRowsReadAsMissing_AndAreDeleted()
    {
        await using var s = await StoreAsync("database");
        await s.Cache.PutAsync("old", "value", 5);
        await s.Clock.AdvanceAsync(5);
        Assert.Null(await s.Cache.GetAsync<string>("old"));
        Assert.Equal(0L, await CountRowsAsync("laranet_cache_old"));
        Assert.Null(await s.Cache.IncrementAsync("old"));
    }

    [Fact]
    public async Task Database_StoresTheValueAsTextWithItsPrefixAndExpiration()
    {
        await using var s = await StoreAsync("database");
        await s.Cache.PutAsync("post", new CachedPost("a", "A", 1, []), 60);
        await using var command = fixture.DataSource.CreateCommand("SELECT value, expiration FROM cache WHERE key = 'laranet_cache_post'");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("""{"Slug":"a","Title":"A","Views":1,"Tags":[]}""", reader.GetString(0));
        Assert.Equal(s.Clock.GetUtcNow().ToUnixTimeSeconds() + 60, reader.GetInt64(1));
    }

    [Fact]
    public async Task Database_ForeverUsesTenYears()
    {
        await using var s = await StoreAsync("database");
        await s.Cache.ForeverAsync("forever", 1);
        await using var command = fixture.DataSource.CreateCommand("SELECT expiration FROM cache WHERE key = 'laranet_cache_forever'");
        Assert.Equal(s.Clock.GetUtcNow().ToUnixTimeSeconds() + DatabaseStore.ForeverSeconds, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Database_LockOwnerMayAcquireAgain_AndTheLotteryPrunesExpiredLocks()
    {
        await using var s = await StoreAsync("database");
        var owner = s.Cache.Lock("job", 10);
        Assert.True(await owner.GetAsync());
        // Laravel's DatabaseLock updates the row when the owner matches: the same owner acquires again.
        Assert.True(await s.Cache.RestoreLock("job", owner.Owner).GetAsync());
        Assert.False(await s.Cache.Lock("job", 10).GetAsync());

        var store = new DatabaseStore(fixture.DataSource, prefix: "laranet_cache_", lockLottery: (1, 1), time: s.Clock);
        Assert.True(await store.Lock("stale", 1).GetAsync());
        await s.Clock.AdvanceAsync(2);
        Assert.True(await store.Lock("other", 1).GetAsync());
        await using var command = fixture.DataSource.CreateCommand("SELECT count(*) FROM cache_locks WHERE key = 'laranet_cache_stale'");
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Database_LockWithoutSecondsUsesTheDefaultTimeout()
    {
        await using var s = await StoreAsync("database");
        Assert.True(await s.Cache.Lock("long").GetAsync());
        await s.Clock.AdvanceAsync(TimeSpan.FromSeconds(86399));
        Assert.False(await s.Cache.Lock("long").GetAsync());
        await s.Clock.AdvanceAsync(1);
        Assert.True(await s.Cache.Lock("long").GetAsync());
    }

    // ---- File store ---------------------------------------------------------------------------------------

    [Fact]
    public async Task File_UsesLaravelsLayout_ExpiryHeaderAndSha1Path()
    {
        await using var s = await StoreAsync("file");
        var files = (FileStore)s.Store;
        await s.Cache.PutAsync("foo", "bar", 10);
        await s.Cache.ForeverAsync("forever", "x");
        var path = files.PathFor("foo");
        Assert.Matches("/[0-9a-f]{2}/[0-9a-f]{2}/0beec7b5ea3f0fdbc95d0dd47f3c5bc275da8a33$", path); // sha1("foo")
        var expires = s.Clock.GetUtcNow().ToUnixTimeSeconds() + 10;
        Assert.Equal($"{expires}\"bar\"", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)));
        Assert.StartsWith("9999999999", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(files.PathFor("forever"))));
    }

    [Fact]
    public async Task File_ExpiredItemsReturnNull_AndGetDeleted()
    {
        await using var s = await StoreAsync("file");
        var files = (FileStore)s.Store;
        await s.Cache.PutAsync("foo", "bar", 10);
        await s.Clock.AdvanceAsync(10);
        Assert.Null(await s.Cache.GetAsync<string>("foo"));
        Assert.False(File.Exists(files.PathFor("foo")));
    }

    [Fact]
    public async Task File_IncrementDoesNotExtendTheLife_AndForeversStayForever()
    {
        await using var s = await StoreAsync("file");
        var files = (FileStore)s.Store;
        await s.Cache.PutAsync("foo", 1, 50);
        var before = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(files.PathFor("foo")))[..10];
        await s.Clock.AdvanceAsync(20);
        Assert.Equal(2, await s.Cache.IncrementAsync("foo"));
        Assert.Equal(before + "2", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(files.PathFor("foo"))));

        await s.Cache.ForeverAsync("bar", 1);
        await s.Cache.IncrementAsync("bar");
        Assert.StartsWith("9999999999", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(files.PathFor("bar"))));
    }

    [Fact]
    public async Task File_ForgetRemovesTheFlexibleTimestamp_AndFlushIgnoresAMissingDirectory()
    {
        await using var s = await StoreAsync("file");
        var files = (FileStore)s.Store;
        await s.Cache.FlexibleAsync("flex", 5, 10, _ => new ValueTask<int>(1));
        Assert.True(File.Exists(files.PathFor(CacheRepository.FlexibleCreatedPrefix + "flex")));
        Assert.True(await s.Cache.ForgetAsync("flex"));
        Assert.False(File.Exists(files.PathFor(CacheRepository.FlexibleCreatedPrefix + "flex")));
        Assert.False(await s.Cache.ForgetAsync("flex"));

        Assert.False(await new FileStore(Path.Combine(Path.GetTempPath(), "laranet-missing-" + Guid.NewGuid().ToString("N"))).FlushAsync());
    }

    [Fact]
    public async Task File_StoresWithTheConfiguredPermission()
    {
        if (OperatingSystem.IsWindows())
            return;
        var directory = Path.Combine(Path.GetTempPath(), "laranet-cache-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileStore(directory, filePermission: UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await store.PutAsync("foo", "1"u8.ToArray(), 10);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.PathFor("foo")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FileLocks_UseASeparateLockDirectory_WhenConfigured()
    {
        var root = Path.Combine(Path.GetTempPath(), "laranet-cache-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileStore(Path.Combine(root, "data"), Path.Combine(root, "locks"));
            var held = store.Lock("foo", 10);
            Assert.True(await held.GetAsync());
            Assert.False(await store.Lock("foo", 10).GetAsync());
            Assert.True(Directory.Exists(Path.Combine(root, "locks")));
            // Flushing the cache does not free the lock (Laravel's lock_path).
            await store.FlushAsync();
            Assert.False(await store.Lock("foo", 10).GetAsync());
            Assert.True(await held.ReleaseAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- Lock refresh (FileCacheLockTest, RedisCacheLockTest) ---------------------------------------------

    [Theory]
    [InlineData("array")]
    [InlineData("file")]
    [InlineData("database")]
    [InlineData("redis")]
    public async Task Lock_CanBeRefreshedByItsOwnerOnly(string kind)
    {
        await using var s = await StoreAsync(kind);
        var held = s.Cache.Lock("refresh", 2);
        Assert.True(await held.GetAsync());
        Assert.False(await s.Cache.Lock("refresh", 10).RefreshAsync());
        Assert.True(await held.RefreshAsync(30));
        await s.Clock.AdvanceAsync(2);
        Assert.False(await s.Cache.Lock("refresh", 2).GetAsync());
        Assert.True(await held.ReleaseAsync());
    }

    [Fact]
    public async Task RedisLock_RefreshWithZeroSeconds_RemovesTheExpiryWithoutReleasing()
    {
        await using var s = await StoreAsync("redis");
        var held = s.Cache.Lock("persist", 10);
        Assert.True(await held.GetAsync());
        Assert.True(await held.RefreshAsync(0));
        var redis = fixture.Redis.GetDatabase(RedisDatabase);
        Assert.Null(await redis.KeyTimeToLiveAsync(Prefix + "persist"));
        Assert.Equal(held.Owner, (string?)await redis.StringGetAsync(Prefix + "persist"));
        await held.ReleaseAsync();
    }

    [Fact]
    public async Task RedisLocks_CanUseASeparateConnection()
    {
        await using var s = await StoreAsync("redis");
        var store = new RedisStore(fixture.Redis, Prefix, RedisDatabase, fixture.Redis, lockDatabase: RedisDatabase + 1);
        var held = store.Lock("separate", 10);
        Assert.True(await held.GetAsync());
        Assert.True(await fixture.Redis.GetDatabase(RedisDatabase + 1).KeyExistsAsync(Prefix + "separate"));
        Assert.False(await fixture.Redis.GetDatabase(RedisDatabase).KeyExistsAsync(Prefix + "separate"));
        Assert.True(await held.ReleaseAsync());
    }

    // ---- Redis store (RedisStoreTest) -----------------------------------------------------------------------

    [Fact]
    public async Task Redis_TtlIsSetOnTheKey_AndInfiniteAndNaNDoublesRoundTrip()
    {
        await using var s = await StoreAsync("redis");
        await s.Cache.PutAsync("ttl", "value", 60);
        var ttl = await fixture.Redis.GetDatabase(RedisDatabase).KeyTimeToLiveAsync(Prefix + "ttl");
        Assert.InRange(ttl!.Value.TotalSeconds, 55, 60);
        await s.Cache.PutAsync("inf", double.PositiveInfinity, 60);
        await s.Cache.PutAsync("nan", double.NaN, 60);
        Assert.Equal(double.PositiveInfinity, await s.Cache.GetAsync<double>("inf"));
        Assert.True(double.IsNaN(await s.Cache.GetAsync<double>("nan")));
    }

    [Fact]
    public async Task Redis_TagEntriesAreTrackedInSortedSets_AndFlushedByTag()
    {
        await using var s = await StoreAsync("redis");
        var redis = fixture.Redis.GetDatabase(RedisDatabase);
        await s.Cache.Tags("people", "author").PutAsync("name", "Sally", 5);
        await s.Cache.Tags("people", "author").ForeverAsync("age", 30);
        await s.Cache.Tags("people").IncrementAsync("visits");

        Assert.Equal(2, await redis.SortedSetLengthAsync(Prefix + "tag:author:entries"));
        Assert.Equal(3, await redis.SortedSetLengthAsync(Prefix + "tag:people:entries"));
        Assert.Equal(-1, (await redis.SortedSetScoreAsync(Prefix + "tag:author:entries", TaggedKey("people|author", "age")))!.Value);

        Assert.Equal("Sally", await s.Cache.Tags("people", "author").GetAsync<string>("name"));
        await s.Cache.Tags("author").FlushAsync();
        Assert.Null(await s.Cache.Tags("people", "author").GetAsync<string>("name"));
        Assert.Null(await s.Cache.Tags("people", "author").GetAsync<int?>("age"));
        Assert.Equal(1, await s.Cache.Tags("people").GetAsync<int>("visits"));
        Assert.False(await redis.KeyExistsAsync(Prefix + "tag:author:entries"));
    }

    [Fact]
    public async Task Redis_PastTtlTagEntriesAreNotAdded_AndStaleEntriesCanBeFlushed()
    {
        await using var s = await StoreAsync("redis");
        var redis = fixture.Redis.GetDatabase(RedisDatabase);
        await s.Cache.Tags("votes").PutAsync("past", 1, -1);
        Assert.False(await redis.KeyExistsAsync(Prefix + "tag:votes:entries"));

        await s.Cache.Tags("votes").PutAsync("short", 1, 1);
        await s.Cache.Tags("votes").PutAsync("long", 2, 60);
        await s.Clock.AdvanceAsync(1);
        await ((RedisStore)s.Store).FlushStaleTagsAsync();
        Assert.Equal(1, await redis.SortedSetLengthAsync(Prefix + "tag:votes:entries"));
        Assert.Equal(2, await s.Cache.Tags("votes").GetAsync<int>("long"));
    }

    [Fact]
    public async Task Redis_TagsCanBeFlushedWithALargeNumberOfKeys()
    {
        await using var s = await StoreAsync("redis");
        var tagged = s.Cache.Tags("bulk");
        for (var i = 0; i < 2500; i += 500)
            await tagged.PutManyAsync(Enumerable.Range(i, 500).Select(n => new KeyValuePair<string, int>($"k{n}", n)), 60);
        Assert.Equal(1234, await tagged.GetAsync<int>("k1234"));
        await tagged.FlushAsync();
        Assert.Null(await s.Cache.Tags("bulk").GetAsync<int?>("k1234"));
        Assert.Empty(await fixture.Redis.GetServers()[0].KeysAsync(RedisDatabase, Prefix + "*").ToListAsync());
    }

    // ---- Null store (CacheNullStoreTest) and NoLock (NoLockTest) ------------------------------------------

    [Fact]
    public async Task NullStore_StoresNothing_AndItsLocksAlwaysSucceed()
    {
        var cache = new CacheRepository(new NullStore(), "null");
        Assert.False(await cache.PutAsync("foo", "bar", 60));
        Assert.Null(await cache.GetAsync<string>("foo"));
        Assert.False(await cache.ForeverAsync("foo", "bar"));
        Assert.Null(await cache.IncrementAsync("foo"));
        Assert.True(await cache.FlushAsync());
        Assert.True(cache.SupportsTags);

        var first = cache.Lock("foo", 10);
        Assert.IsType<NoLock>(first);
        Assert.True(await first.GetAsync());
        Assert.True(await cache.Lock("foo", 10).GetAsync());
        Assert.True(await first.ReleaseAsync());
    }

    private async Task<long> CountRowsAsync(string key)
    {
        await using var command = fixture.DataSource.CreateCommand("SELECT count(*) FROM cache WHERE key = @key");
        command.Parameters.Add(new NpgsqlParameter("key", key));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static string TaggedKey(string tagNames, string key)
    {
        // The entry is the tagged item key without the store prefix: sha1 of the tag ids joined with "|", ":" and the key.
        var ids = string.Join("|", tagNames.Split('|').Select(static name => "tag:" + name + ":entries"));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(ids))) + ":" + key;
    }
}

internal static class AsyncEnumerableTestExtensions
{
    public static async Task<List<T>> ToListAsync<T>(this IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
            list.Add(item);
        return list;
    }
}
