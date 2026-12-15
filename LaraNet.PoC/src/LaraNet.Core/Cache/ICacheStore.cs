namespace LaraNet.Core.Cache;

/// <summary>
/// A cache store: Laravel's <c>Illuminate\Contracts\Cache\Store</c>. Values are the serialized payloads (UTF-8 JSON
/// produced by <see cref="CacheSerializer"/>); <see cref="CacheRepository"/> turns them into typed values. Keys are
/// unprefixed: a store that has a prefix applies it itself, as Laravel's stores do. TTLs are whole seconds.
/// </summary>
public interface ICacheStore
{
    /// <summary>The key prefix this store adds (empty for stores without one, like Laravel's array and file stores).</summary>
    string Prefix { get; }

    /// <summary>The payload, or null when the key is missing or expired.</summary>
    ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default);

    /// <summary>One payload or null per key, in the order of <paramref name="keys"/>.</summary>
    ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default);

    ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default);

    ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default);

    /// <summary>The new value, or null where Laravel returns <c>false</c> (the store cannot increment this key).</summary>
    ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default);

    ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default);

    ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default);

    ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default);

    ValueTask<bool> FlushAsync(CancellationToken ct = default);
}

/// <summary>
/// A store with an atomic "add if missing" (Laravel checks <c>method_exists($store, 'add')</c>). Without it,
/// <see cref="CacheRepository.AddAsync{T}"/> reads, then writes.
/// </summary>
public interface ICacheStoreWithAdd : ICacheStore
{
    /// <summary>Stores the value only when the key is missing or expired. True when it was stored.</summary>
    ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default);
}

/// <summary>A store with atomic locks: Laravel's <c>LockProvider</c>.</summary>
public interface ILockProvider
{
    /// <summary>A lock named <paramref name="name"/> held for <paramref name="seconds"/> (0: until released).</summary>
    AtomicLock Lock(string name, int seconds = 0, string? owner = null);

    /// <summary>The lock <paramref name="name"/> as held by <paramref name="owner"/>, to release it from another process.</summary>
    AtomicLock RestoreLock(string name, string owner);
}

/// <summary>A store that supports cache tags (Laravel's <c>TaggableStore</c>).</summary>
public interface ITaggableStore : ICacheStore
{
    /// <summary>A repository over this store whose keys are scoped to <paramref name="names"/>.</summary>
    TaggedCache CreateTaggedCache(CacheRepository parent, IReadOnlyList<string> names);
}

/// <summary>
/// A store that adds to a counter and creates it with an expiry in one atomic step. The rate limiter uses it, so a
/// burst of concurrent hits is counted exactly (Laravel's non-Redis rate limiter reads, then writes).
/// </summary>
public interface ICounterStore
{
    /// <summary>
    /// Adds <paramref name="amount"/> to the live value at <paramref name="key"/>, keeping its expiry; or, when the key
    /// is missing or expired, stores <paramref name="amount"/> expiring in <paramref name="seconds"/>. Returns the new value.
    /// A live value that was 0 (the new value equals <paramref name="amount"/>) also gets the new expiry: Laravel's
    /// repair of a count that outlived its window (<c>RateLimiter::increment</c>'s <c>put</c>).
    /// </summary>
    ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default);

    /// <summary>
    /// Adds <paramref name="amount"/> to the live value at <paramref name="key"/>, keeping its expiry, and returns the
    /// new value; does nothing and returns null when the key is missing or expired. The rate limiter takes a hit back
    /// with it, so a take-back that lands after its window has ended never opens a new window at -1.
    /// </summary>
    ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default);
}
