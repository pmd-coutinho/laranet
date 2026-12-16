using System.Collections.Concurrent;

namespace LaraNet.Core.Cache;

/// <summary>
/// Laravel's <c>MemoizedStore</c> behind <c>Cache::memo()</c>: remembers each value read through it, including
/// misses, so repeated reads in one request reach the underlying store once. Writes, increments, forgets and flushes
/// drop the memoized value and go through. Reads and writes use the underlying repository, so its events fire (the
/// memo repository itself fires none). Keep one per request: <c>request.CacheMemo()</c>.
/// </summary>
public sealed class MemoizedStore : ICacheStore, ILockProvider, ICounterStore
{
    private readonly ConcurrentDictionary<string, byte[]?> _memo = new(StringComparer.Ordinal);
    private readonly CacheRepository _repository;

    public MemoizedStore(CacheRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    /// <summary>The repository this store decorates.</summary>
    public CacheRepository Repository => _repository;

    public string Prefix => _repository.Prefix;

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var memoKey = Prefix + key;
        if (_memo.TryGetValue(memoKey, out var memoized))
            return memoized;
        var value = await _repository.GetPayloadAsync(key, ct).ConfigureAwait(false);
        _memo[memoKey] = value;
        return value;
    }

    public async ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var result = new byte[]?[keys.Count];
        var missing = new List<string>();
        var positions = new List<int>();
        for (var i = 0; i < keys.Count; i++)
        {
            if (_memo.TryGetValue(Prefix + keys[i], out var memoized))
            {
                result[i] = memoized;
            }
            else
            {
                missing.Add(keys[i]);
                positions.Add(i);
            }
        }

        if (missing.Count > 0)
        {
            var retrieved = await _repository.ManyPayloadsAsync(missing, ct).ConfigureAwait(false);
            for (var i = 0; i < missing.Count; i++)
            {
                _memo[Prefix + missing[i]] = retrieved[i];
                result[positions[i]] = retrieved[i];
            }
        }
        return result;
    }

    public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.PutPayloadAsync(key, value, seconds, ct);
    }

    public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
    {
        foreach (var (key, _) in values)
            Drop(key);
        return _repository.PutManyPayloadsAsync(values, seconds, ct);
    }

    public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.IncrementAsync(key, value, ct);
    }

    public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.DecrementAsync(key, value, ct);
    }

    public ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.IncrementOrCreateAsync(key, amount, seconds, ct);
    }

    public ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.IncrementIfLiveAsync(key, amount, ct);
    }

    public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.ForeverPayloadAsync(key, value, ct);
    }

    public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default)
    {
        Drop(key);
        return _repository.ForgetAsync(key, ct);
    }

    public ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        _memo.Clear();
        return _repository.FlushAsync(ct);
    }

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null) => _repository.Lock(name, seconds, owner);

    public AtomicLock RestoreLock(string name, string owner) => _repository.RestoreLock(name, owner);

    private void Drop(string key) => _memo.TryRemove(Prefix + key, out _);
}
