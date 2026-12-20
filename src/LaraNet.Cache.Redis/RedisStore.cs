using System.Diagnostics;
using LaraNet.Core.Cache;
using LaraNet.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace LaraNet.Cache.Redis;

/// <summary>
/// Laravel's <c>redis</c> cache store on StackExchange.Redis. The same commands as Laravel's <c>RedisStore</c>:
/// <c>GET</c>/<c>MGET</c>, <c>SETEX</c> (at least one second), <c>MULTI</c> for many keys, a Lua script for an atomic
/// <c>add</c>, <c>INCRBY</c>/<c>DECRBY</c>, <c>SET</c> for forever, <c>DEL</c>, and <c>FLUSHDB</c> for flush. Integers are
/// stored as plain numbers, so <c>INCRBY</c> works on values written by <c>PutAsync</c>. Supports tags (Laravel 12's
/// sorted-set entries) and locks.
/// </summary>
/// <remarks>
/// <see cref="FlushAsync"/> empties the whole Redis database, as Laravel's does: give the cache its own database.
/// Redis Cluster connections get no special handling.
/// </remarks>
public sealed class RedisStore : ICacheStoreWithAdd, ILockProvider, ITaggableStore, ICounterStore
{
    /// <summary>
    /// <c>INCRBY</c>, then the window's expiry when the key is new or the count was 0 (Laravel's repair put): one
    /// script, so a counter the rate limiter creates never lives without its window. A key that already holds a count
    /// without an expiry keeps none, as on the array, file and database stores.
    /// </summary>
    private const string IncrementOrCreateScript = """
        local value = redis.call('incrby', KEYS[1], ARGV[1])
        if value == tonumber(ARGV[1]) then
            redis.call('expire', KEYS[1], ARGV[2])
        end
        return value
        """;

    /// <summary><c>INCRBY</c> only when the key exists, so it never creates a key without an expiry.</summary>
    private const string IncrementIfLiveScript = """
        if redis.call('exists', KEYS[1]) == 1 then
            return redis.call('incrby', KEYS[1], ARGV[1])
        end
        return false
        """;

    private const string AddScript = "return redis.call('exists',KEYS[1])<1 and redis.call('setex',KEYS[1],ARGV[2],ARGV[1])";

    private readonly IConnectionMultiplexer _redis;
    private readonly IConnectionMultiplexer _lockRedis;
    private readonly int _database;
    private readonly int _lockDatabase;

    /// <param name="redis">The connection (Laravel's <c>connection</c>, <c>cache</c> by default).</param>
    /// <param name="prefix">Prepended to every key.</param>
    /// <param name="database">The Redis database number; the connection's default when -1.</param>
    /// <param name="lockRedis">Laravel's <c>lock_connection</c>; <paramref name="redis"/> when null.</param>
    /// <param name="lockDatabase">The lock connection's database; <paramref name="database"/> when null.</param>
    /// <param name="time">The clock for tag entry expiries.</param>
    public RedisStore(IConnectionMultiplexer redis, string prefix = "", int database = -1, IConnectionMultiplexer? lockRedis = null, int? lockDatabase = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(redis);
        _redis = redis;
        _lockRedis = lockRedis ?? redis;
        _database = database;
        _lockDatabase = lockDatabase ?? database;
        Prefix = prefix ?? string.Empty;
        Time = time ?? TimeProvider.System;
    }

    public string Prefix { get; }

    internal TimeProvider Time { get; }

    /// <summary>The database the cache uses.</summary>
    public IDatabase Connection => _redis.GetDatabase(_database);

    public IDatabase LockConnection => _lockRedis.GetDatabase(_lockDatabase);

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var ts = RedisCommandObserver.HasObservers ? Stopwatch.GetTimestamp() : 0;
        var value = await Connection.StringGetAsync(Prefix + key).ConfigureAwait(false);
        if (ts != 0)
            RedisCommandObserver.Record("cache", $"GET {Prefix}{key}", Stopwatch.GetElapsedTime(ts));
        return value.IsNull ? null : (byte[])value!;
    }

    public async ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];
        var redisKeys = new RedisKey[keys.Count];
        for (var i = 0; i < redisKeys.Length; i++)
            redisKeys[i] = Prefix + keys[i];
        var ts = RedisCommandObserver.HasObservers ? Stopwatch.GetTimestamp() : 0;
        var values = await Connection.StringGetAsync(redisKeys).ConfigureAwait(false);
        if (ts != 0)
            RedisCommandObserver.Record("cache", $"MGET ({keys.Count} keys)", Stopwatch.GetElapsedTime(ts));
        var result = new byte[]?[values.Length];
        for (var i = 0; i < values.Length; i++)
            result[i] = values[i].IsNull ? null : (byte[])values[i]!;
        return result;
    }

    public async ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        var ts = RedisCommandObserver.HasObservers ? Stopwatch.GetTimestamp() : 0;
        var ok = await Connection.StringSetAsync(Prefix + key, value, TimeSpan.FromSeconds(Math.Max(1, seconds))).ConfigureAwait(false);
        if (ts != 0)
            RedisCommandObserver.Record("cache", $"SETEX {Prefix}{key} {Math.Max(1, seconds)}", Stopwatch.GetElapsedTime(ts));
        return ok;
    }

    public async ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
    {
        if (values.Count == 0)
            return false;
        var transaction = Connection.CreateTransaction();
        var writes = new Task<bool>[values.Count];
        for (var i = 0; i < writes.Length; i++)
            writes[i] = transaction.StringSetAsync(Prefix + values[i].Key, values[i].Value, TimeSpan.FromSeconds(Math.Max(1, seconds)));
        if (!await transaction.ExecuteAsync().ConfigureAwait(false))
            return false;
        var all = true;
        foreach (var write in writes)
            all &= await write.ConfigureAwait(false);
        return all;
    }

    public async ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        var result = await Connection.ScriptEvaluateAsync(AddScript, [Prefix + key], [value, Math.Max(1, seconds)]).ConfigureAwait(false);
        return !result.IsNull;
    }

    /// <summary><c>INCRBY</c>: a missing key starts at 0; a value that is not an integer makes Redis throw, as in Laravel.</summary>
    public async ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
        => await Connection.StringIncrementAsync(Prefix + key, value).ConfigureAwait(false);

    public async ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
        => (long)await Connection.ScriptEvaluateAsync(IncrementOrCreateScript, [Prefix + key], [amount, Math.Max(1, seconds)]).ConfigureAwait(false);

    public async ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
    {
        var result = await Connection.ScriptEvaluateAsync(IncrementIfLiveScript, [Prefix + key], [amount]).ConfigureAwait(false);
        return result.IsNull ? null : (long)result;
    }

    public async ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default)
        => await Connection.StringDecrementAsync(Prefix + key, value).ConfigureAwait(false);

    public async ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default)
    {
        var ts = RedisCommandObserver.HasObservers ? Stopwatch.GetTimestamp() : 0;
        var ok = await Connection.StringSetAsync(Prefix + key, value).ConfigureAwait(false);
        if (ts != 0)
            RedisCommandObserver.Record("cache", $"SET {Prefix}{key}", Stopwatch.GetElapsedTime(ts));
        return ok;
    }

    public async ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default)
    {
        var ts = RedisCommandObserver.HasObservers ? Stopwatch.GetTimestamp() : 0;
        var ok = await Connection.KeyDeleteAsync(Prefix + key).ConfigureAwait(false);
        if (ts != 0)
            RedisCommandObserver.Record("cache", $"DEL {Prefix}{key}", Stopwatch.GetElapsedTime(ts));
        return ok;
    }

    /// <summary><c>FLUSHDB</c>: deletes every key in the cache's database, as Laravel does.</summary>
    public async ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        var ts = RedisCommandObserver.HasObservers ? Stopwatch.GetTimestamp() : 0;
        await Connection.ExecuteAsync("FLUSHDB").ConfigureAwait(false);
        if (ts != 0)
            RedisCommandObserver.Record("cache", "FLUSHDB", Stopwatch.GetElapsedTime(ts));
        return true;
    }

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null)
        => new RedisLock(LockConnection, Prefix + name, seconds, owner);

    public AtomicLock RestoreLock(string name, string owner) => Lock(name, 0, owner);

    public TaggedCache CreateTaggedCache(CacheRepository parent, IReadOnlyList<string> names)
        => new RedisTaggedCache(parent, new RedisTagSet(this, names));

    /// <summary>Removes expired entries from every tag's sorted set (Laravel's <c>cache:prune-stale-tags</c>).</summary>
    public async Task FlushStaleTagsAsync(CancellationToken ct = default)
    {
        var pattern = Prefix + "tag:*:entries";
        foreach (var endpoint in _redis.GetEndPoints())
        {
            var server = _redis.GetServer(endpoint);
            if (server.IsReplica)
                continue;
            var tags = new List<string>();
            await foreach (var key in server.KeysAsync(Connection.Database, pattern, 1000).WithCancellation(ct).ConfigureAwait(false))
            {
                var name = key.ToString()[Prefix.Length..];
                tags.Add(name["tag:".Length..^":entries".Length]);
            }
            foreach (var chunk in tags.Chunk(1000))
                await new RedisTagSet(this, chunk).FlushStaleEntriesAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Laravel's <c>RedisLock</c>: <c>SET NX EX</c> to acquire (<c>SETNX</c> without a duration), and Lua scripts that
/// release or refresh only when the stored owner matches.
/// </summary>
public sealed class RedisLock(IDatabase redis, string name, int seconds, string? owner = null) : AtomicLock(name, seconds, owner)
{
    private const string ReleaseScript = """
        if redis.call("get",KEYS[1]) == ARGV[1] then
            return redis.call("del",KEYS[1])
        else
            return 0
        end
        """;

    private const string RefreshScript = """
        if redis.call("get",KEYS[1]) == ARGV[1] then
            if tonumber(ARGV[2]) > 0 then
                return redis.call("expire",KEYS[1],ARGV[2])
            end
            redis.call("persist",KEYS[1])
            return 1
        else
            return 0
        end
        """;

    public override async ValueTask<bool> AcquireAsync(CancellationToken ct = default)
        => Seconds > 0
            ? await redis.StringSetAsync(Name, Owner, TimeSpan.FromSeconds(Seconds), When.NotExists).ConfigureAwait(false)
            : await redis.StringSetAsync(Name, Owner, when: When.NotExists).ConfigureAwait(false);

    public override async ValueTask<bool> RefreshAsync(int? seconds = null, CancellationToken ct = default)
        => (long)await redis.ScriptEvaluateAsync(RefreshScript, [Name], [Owner, seconds ?? Seconds]).ConfigureAwait(false) > 0;

    public override async ValueTask<bool> ReleaseAsync(CancellationToken ct = default)
        => (long)await redis.ScriptEvaluateAsync(ReleaseScript, [Name], [Owner]).ConfigureAwait(false) > 0;

    public override async ValueTask ForceReleaseAsync(CancellationToken ct = default)
        => await redis.KeyDeleteAsync(Name).ConfigureAwait(false);

    protected override async ValueTask<string?> GetCurrentOwnerAsync(CancellationToken ct)
        => await redis.StringGetAsync(Name).ConfigureAwait(false) is { IsNull: false } value ? value.ToString() : null;
}

public static class RedisCacheOptionsExtensions
{
    /// <summary>
    /// Adds a <c>redis</c> store (Laravel's <c>redis</c> driver) on the registered <see cref="IConnectionMultiplexer"/>,
    /// or the one <paramref name="connection"/> returns.
    /// </summary>
    public static CacheOptions AddRedis(
        this CacheOptions options,
        string name = "redis",
        Func<IServiceProvider, IConnectionMultiplexer>? connection = null,
        int database = -1,
        string? prefix = null,
        Func<IServiceProvider, IConnectionMultiplexer>? lockConnection = null)
        => options.AddStore(name, new CacheStoreDefinition("redis", c => new RedisStore(
            connection?.Invoke(c.Services) ?? c.Services.GetRequiredService<IConnectionMultiplexer>(),
            c.Prefix,
            database,
            lockConnection?.Invoke(c.Services),
            null,
            c.Time), prefix));
}
