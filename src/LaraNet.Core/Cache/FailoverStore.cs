using LaraNet.Core.Cache.Events;
using LaraNet.Core.Events;

namespace LaraNet.Core.Cache;

/// <summary>
/// Laravel's <c>failover</c> store: each operation goes to the first named store that does not throw. A store that
/// throws fires <see cref="CacheFailedOver"/> once per failing streak. Operations go through each store's
/// repository, so that store's own events fire too, as in Laravel.
/// </summary>
public sealed class FailoverStore : ICacheStoreWithAdd, ILockProvider, ITaggableStore, ICounterStore
{
    private readonly Func<string, CacheRepository> _resolve;
    private readonly IReadOnlyList<string> _stores;
    private readonly IEventDispatcher? _events;
    private readonly Lock _gate = new();
    private string[] _failing = [];

    /// <param name="resolve">Returns the repository for a store name, normally <see cref="CacheManager.Store"/>.</param>
    /// <param name="stores">The store names, tried in order.</param>
    /// <param name="events">Receives <see cref="CacheFailedOver"/>.</param>
    public FailoverStore(Func<string, CacheRepository> resolve, IReadOnlyList<string> stores, IEventDispatcher? events = null)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(stores);
        if (stores.Count == 0)
            throw new ArgumentException("A failover store needs at least one store.", nameof(stores));
        _resolve = resolve;
        _stores = stores;
        _events = events;
    }

    public IReadOnlyList<string> Stores => _stores;

    public string Prefix => Attempt(static repository => repository.Prefix);

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
        => AttemptAsync(repository => repository.GetPayloadAsync(key, ct));

    public ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
        => AttemptAsync(repository => repository.ManyPayloadsAsync(keys, ct));

    public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
        => AttemptAsync(repository => repository.PutPayloadAsync(key, value, seconds, ct));

    public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
        => AttemptAsync(repository => repository.PutManyPayloadsAsync(values, seconds, ct));

    public ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
        => AttemptAsync(repository => repository.AddPayloadAsync(key, value, seconds, ct));

    public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
        => AttemptAsync(repository => repository.IncrementAsync(key, value, ct));

    public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default)
        => AttemptAsync(repository => repository.DecrementAsync(key, value, ct));

    public ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
        => AttemptAsync(repository => repository.IncrementOrCreateAsync(key, amount, seconds, ct));

    public ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
        => AttemptAsync(repository => repository.IncrementIfLiveAsync(key, amount, ct));

    public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default)
        => AttemptAsync(repository => repository.ForeverPayloadAsync(key, value, ct));

    public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default)
        => AttemptAsync(repository => repository.ForgetAsync(key, ct));

    public ValueTask<bool> FlushAsync(CancellationToken ct = default)
        => AttemptAsync(repository => repository.FlushAsync(ct));

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null)
        => Attempt(repository => repository.Lock(name, seconds, owner));

    public AtomicLock RestoreLock(string name, string owner)
        => Attempt(repository => repository.RestoreLock(name, owner));

    public TaggedCache CreateTaggedCache(CacheRepository parent, IReadOnlyList<string> names) => new(parent, new TagSet(this, names));

    private async ValueTask<T> AttemptAsync<T>(Func<CacheRepository, ValueTask<T>> operation)
    {
        Exception? last = null;
        var failed = new List<string>();
        try
        {
            foreach (var name in _stores)
            {
                try
                {
                    return await operation(_resolve(name)).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    last = error;
                    Failed(name, error, failed);
                }
            }
        }
        finally
        {
            Remember(failed);
        }
        throw last ?? new InvalidOperationException("All failover cache stores failed.");
    }

    private T Attempt<T>(Func<CacheRepository, T> operation)
    {
        Exception? last = null;
        var failed = new List<string>();
        try
        {
            foreach (var name in _stores)
            {
                try
                {
                    return operation(_resolve(name));
                }
                catch (Exception error)
                {
                    last = error;
                    Failed(name, error, failed);
                }
            }
        }
        finally
        {
            Remember(failed);
        }
        throw last ?? new InvalidOperationException("All failover cache stores failed.");
    }

    private void Failed(string name, Exception error, List<string> failed)
    {
        failed.Add(name);
        if (Array.IndexOf(Volatile.Read(ref _failing), name) < 0 && _events?.HasListeners<CacheFailedOver>() == true)
            _events.Dispatch(new CacheFailedOver(name, error));
    }

    private void Remember(List<string> failed)
    {
        lock (_gate)
            _failing = [.. failed];
    }
}
