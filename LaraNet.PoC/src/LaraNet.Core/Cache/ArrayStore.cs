using System.Collections.Concurrent;

namespace LaraNet.Core.Cache;

/// <summary>
/// Laravel's <c>array</c> store: entries in process memory, lost on restart and not shared between processes.
/// Unlike PHP's per-request array, one instance serves every request at once, so each operation is atomic
/// (compare-and-swap on a concurrent dictionary). Values are stored serialized, as Laravel does with
/// <c>'serialize' => true</c>: a cached object is never shared by reference between callers. Expiry has millisecond
/// precision, as in Laravel. No key prefix, as in Laravel.
/// <para>
/// PHP's array store dies with the request; this one lives as long as the process. Expired entries are removed when
/// read, and every <see cref="SweepInterval"/> (by the store's <see cref="TimeProvider"/>) the next write sweeps out
/// every expired entry and lock, so memory is bounded by the live entries. It is still per process and has no size
/// limit: with several app processes, or for per-client rate limits and sessions in production, prefer the database
/// or redis store.
/// </para>
/// </summary>
public sealed class ArrayStore : ICacheStoreWithAdd, ILockProvider, ITaggableStore, ICounterStore
{
    private sealed class Entry(byte[] value, long expiresAtMs)
    {
        public byte[] Value { get; } = value;

        /// <summary>Unix milliseconds; 0 is forever.</summary>
        public long ExpiresAtMs { get; } = expiresAtMs;
    }

    internal sealed class LockEntry(string owner, DateTimeOffset? expiresAt)
    {
        public string Owner { get; } = owner;
        public DateTimeOffset? ExpiresAt { get; } = expiresAt;
    }

    private readonly ConcurrentDictionary<string, Entry> _storage = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly long _sweepIntervalMs;
    private long _nextSweepMs;
    private int _sweeping;

    /// <param name="time">The clock for expiry and sweeps.</param>
    /// <param name="sweepInterval">How often a write sweeps out expired entries; one minute by default.</param>
    public ArrayStore(TimeProvider? time = null, TimeSpan? sweepInterval = null)
    {
        _time = time ?? TimeProvider.System;
        SweepInterval = sweepInterval ?? TimeSpan.FromMinutes(1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SweepInterval, TimeSpan.Zero, nameof(sweepInterval));
        _sweepIntervalMs = (long)SweepInterval.TotalMilliseconds;
    }

    /// <summary>How often a write sweeps out expired entries.</summary>
    public TimeSpan SweepInterval { get; }

    /// <summary>Entries held, live or expired but not yet swept.</summary>
    public int Count => _storage.Count;

    internal ConcurrentDictionary<string, LockEntry> Locks { get; } = new(StringComparer.Ordinal);

    internal TimeProvider Time => _time;

    public string Prefix => string.Empty;

    /// <summary>Every live entry with its expiry (null: forever). Laravel's <c>all()</c>, for tests.</summary>
    public IReadOnlyDictionary<string, (byte[] Value, DateTimeOffset? ExpiresAt)> All()
    {
        var now = NowMs;
        var result = new Dictionary<string, (byte[], DateTimeOffset?)>(StringComparer.Ordinal);
        foreach (var (key, entry) in _storage)
        {
            if (!IsExpired(entry, now))
                result[key] = (entry.Value, entry.ExpiresAtMs == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(entry.ExpiresAtMs));
        }
        return result;
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default) => new(Get(key));

    public ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var values = new byte[]?[keys.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = Get(keys[i]);
        return new(values);
    }

    public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        MaybeSweep();
        _storage[key] = new Entry(value, ExpiresAt(seconds));
        return new(true);
    }

    public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
    {
        MaybeSweep();
        var expiresAt = ExpiresAt(seconds);
        foreach (var (key, value) in values)
            _storage[key] = new Entry(value, expiresAt);
        return new(true);
    }

    public ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        MaybeSweep();
        var entry = new Entry(value, ExpiresAt(seconds));
        while (true)
        {
            if (_storage.TryGetValue(key, out var existing))
            {
                if (!IsExpired(existing, NowMs))
                    return new(false);
                if (_storage.TryUpdate(key, entry, existing))
                    return new(true);
            }
            else if (_storage.TryAdd(key, entry))
            {
                return new(true);
            }
        }
    }

    /// <summary>
    /// Laravel's array increment: an existing value is cast like PHP's <c>(int)</c> and keeps its expiry; a missing or
    /// expired key starts at <paramref name="value"/> and never expires.
    /// </summary>
    public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        MaybeSweep();
        while (true)
        {
            if (_storage.TryGetValue(key, out var existing) && !IsExpired(existing, NowMs))
            {
                var next = CacheSerializer.PhpIntegerCast(existing.Value) + value;
                if (_storage.TryUpdate(key, new Entry(CacheSerializer.Integer(next), existing.ExpiresAtMs), existing))
                    return new(next);
                continue;
            }

            var fresh = new Entry(CacheSerializer.Integer(value), 0);
            if (existing is not null ? _storage.TryUpdate(key, fresh, existing) : _storage.TryAdd(key, fresh))
                return new(value);
        }
    }

    public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default)
        => IncrementAsync(key, -value, ct);

    public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => PutAsync(key, value, 0, ct);

    public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => new(_storage.TryRemove(key, out _));

    /// <summary>
    /// Adds <paramref name="amount"/> to a live counter, keeping its expiry, or starts it at <paramref name="amount"/>
    /// expiring in <paramref name="seconds"/>, in one compare-and-swap.
    /// </summary>
    public ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
    {
        MaybeSweep();
        while (true)
        {
            var now = NowMs;
            if (_storage.TryGetValue(key, out var existing) && !IsExpired(existing, now))
            {
                var next = CacheSerializer.PhpIntegerCast(existing.Value) + amount;
                var expiresAt = next == amount ? (seconds > 0 ? now + seconds * 1000L : 0) : existing.ExpiresAtMs;
                if (_storage.TryUpdate(key, new Entry(CacheSerializer.Integer(next), expiresAt), existing))
                    return new(next);
                continue;
            }

            var fresh = new Entry(CacheSerializer.Integer(amount), seconds > 0 ? now + seconds * 1000L : 0);
            if (existing is not null ? _storage.TryUpdate(key, fresh, existing) : _storage.TryAdd(key, fresh))
                return new(amount);
        }
    }

    public ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
    {
        while (true)
        {
            if (!_storage.TryGetValue(key, out var existing) || IsExpired(existing, NowMs))
                return new((long?)null);
            var next = CacheSerializer.PhpIntegerCast(existing.Value) + amount;
            if (_storage.TryUpdate(key, new Entry(CacheSerializer.Integer(next), existing.ExpiresAtMs), existing))
                return new(next);
        }
    }

    /// <summary>Removes every expired entry and lock now. Returns how many entries it removed.</summary>
    public int PruneExpired() => PruneExpired(NowMs);

    private int PruneExpired(long now)
    {
        var removed = 0;
        foreach (var pair in _storage)
        {
            // Remove only this entry: a concurrent put of a new value must survive.
            if (IsExpired(pair.Value, now) && _storage.TryRemove(pair))
                removed++;
        }
        var cutoff = DateTimeOffset.FromUnixTimeMilliseconds(now);
        foreach (var pair in Locks)
        {
            if (pair.Value.ExpiresAt is { } expiresAt && expiresAt <= cutoff)
                Locks.TryRemove(pair);
        }
        return removed;
    }

    /// <summary>Sweeps once per <see cref="SweepInterval"/>, on the writing thread; one sweep at a time.</summary>
    private void MaybeSweep()
    {
        var now = NowMs;
        if (now < Volatile.Read(ref _nextSweepMs) || Interlocked.Exchange(ref _sweeping, 1) == 1)
            return;
        try
        {
            Volatile.Write(ref _nextSweepMs, now + _sweepIntervalMs);
            PruneExpired(now);
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    public ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        _storage.Clear();
        return new(true);
    }

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null) => new ArrayLock(this, name, seconds, owner);

    public AtomicLock RestoreLock(string name, string owner) => Lock(name, 0, owner);

    public TaggedCache CreateTaggedCache(CacheRepository parent, IReadOnlyList<string> names)
        => new(parent, new TagSet(this, names));

    private byte[]? Get(string key)
    {
        if (!_storage.TryGetValue(key, out var entry))
            return null;
        if (IsExpired(entry, NowMs))
        {
            // Remove only this entry: a concurrent put of a new value must survive.
            _storage.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            return null;
        }
        return entry.Value;
    }

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private long ExpiresAt(int seconds) => seconds > 0 ? NowMs + seconds * 1000L : 0;

    private static bool IsExpired(Entry entry, long nowMs) => entry.ExpiresAtMs != 0 && nowMs >= entry.ExpiresAtMs;
}

/// <summary>Laravel's <c>ArrayLock</c>: the lock lives in the array store's own table, with an optional expiry.</summary>
public sealed class ArrayLock : AtomicLock
{
    private readonly ArrayStore _store;

    public ArrayLock(ArrayStore store, string name, int seconds, string? owner = null)
        : base(name, seconds, owner, store.Time)
    {
        _store = store;
    }

    public override ValueTask<bool> AcquireAsync(CancellationToken ct = default)
    {
        var entry = new ArrayStore.LockEntry(Owner, Seconds == 0 ? null : Time.GetUtcNow().AddSeconds(Seconds));
        while (true)
        {
            if (_store.Locks.TryGetValue(Name, out var existing))
            {
                // A lock without an expiry counts as expiring a second from now: it is never free (Laravel).
                if (existing.ExpiresAt is null || existing.ExpiresAt > Time.GetUtcNow())
                    return new(false);
                if (_store.Locks.TryUpdate(Name, entry, existing))
                    return new(true);
            }
            else if (_store.Locks.TryAdd(Name, entry))
            {
                return new(true);
            }
        }
    }

    public override ValueTask<bool> RefreshAsync(int? seconds = null, CancellationToken ct = default)
    {
        while (true)
        {
            if (!_store.Locks.TryGetValue(Name, out var existing) || existing.Owner != Owner)
                return new(false);
            if (existing.ExpiresAt is { } expiresAt && expiresAt <= Time.GetUtcNow())
                return new(false);
            var span = seconds ?? Seconds;
            var refreshed = new ArrayStore.LockEntry(Owner, span == 0 ? null : Time.GetUtcNow().AddSeconds(span));
            if (_store.Locks.TryUpdate(Name, refreshed, existing))
                return new(true);
        }
    }

    public override ValueTask<bool> ReleaseAsync(CancellationToken ct = default)
    {
        if (!_store.Locks.TryGetValue(Name, out var existing) || existing.Owner != Owner)
            return new(false);
        return new(_store.Locks.TryRemove(new KeyValuePair<string, ArrayStore.LockEntry>(Name, existing)));
    }

    public override ValueTask ForceReleaseAsync(CancellationToken ct = default)
    {
        _store.Locks.TryRemove(Name, out _);
        return ValueTask.CompletedTask;
    }

    protected override ValueTask<string?> GetCurrentOwnerAsync(CancellationToken ct)
        => new(_store.Locks.TryGetValue(Name, out var existing) ? existing.Owner : null);
}
