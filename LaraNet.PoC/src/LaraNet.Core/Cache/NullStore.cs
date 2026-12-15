namespace LaraNet.Core.Cache;

/// <summary>Laravel's <c>null</c> store: never keeps anything. Writes fail, reads miss, locks always succeed.</summary>
public sealed class NullStore : ICacheStore, ILockProvider, ITaggableStore
{
    public string Prefix => string.Empty;

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default) => new((byte[]?)null);

    public ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default) => new(new byte[]?[keys.Count]);

    public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default) => new(false);

    public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
        => new(false);

    public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default) => new((long?)null);

    public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => new((long?)null);

    public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => new(false);

    public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => new(true);

    public ValueTask<bool> FlushAsync(CancellationToken ct = default) => new(true);

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null) => new NoLock(name, seconds, owner);

    public AtomicLock RestoreLock(string name, string owner) => Lock(name, 0, owner);

    public TaggedCache CreateTaggedCache(CacheRepository parent, IReadOnlyList<string> names) => new(parent, new TagSet(this, names));
}
