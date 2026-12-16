using LaraNet.Core.Cache;
using LaraNet.Core.Cache.Events;
using StackExchange.Redis;

namespace LaraNet.Cache.Redis;

/// <summary>
/// Laravel 12's <c>RedisTagSet</c>: each tag is a sorted set <c>tag:{name}:entries</c> of the tagged keys, scored by
/// their expiry (Unix seconds, -1 for forever). The tag IDs are fixed, so flushing deletes the listed entries
/// instead of changing the namespace.
/// </summary>
public sealed class RedisTagSet : TagSet
{
    private readonly RedisStore _redis;

    public RedisTagSet(RedisStore store, IReadOnlyList<string> names) : base(store, names)
    {
        _redis = store;
    }

    /// <summary>Records <paramref name="key"/> in every tag's set. <paramref name="onlyIfNew"/> is Laravel's <c>NX</c>.</summary>
    public async Task AddEntryAsync(string key, int? ttl = null, bool onlyIfNew = false)
    {
        double score = ttl is null ? -1 : _redis.Time.GetUtcNow().ToUnixTimeSeconds() + ttl.Value;
        foreach (var name in Names)
        {
            await _redis.Connection.SortedSetAddAsync(
                _redis.Prefix + TagKey(name), key, score, onlyIfNew ? SortedSetWhen.NotExists : SortedSetWhen.Always).ConfigureAwait(false);
        }
    }

    /// <summary>Every key recorded under these tags (duplicates possible across tags).</summary>
    public async IAsyncEnumerable<string> EntriesAsync()
    {
        foreach (var name in Names)
        {
            await foreach (var entry in _redis.Connection.SortedSetScanAsync(_redis.Prefix + TagKey(name), pageSize: 1000).ConfigureAwait(false))
                yield return entry.Element.ToString();
        }
    }

    /// <summary>Removes the entries whose expiry has passed.</summary>
    public async Task FlushStaleEntriesAsync()
    {
        var now = _redis.Time.GetUtcNow().ToUnixTimeSeconds();
        foreach (var name in Names)
            await _redis.Connection.SortedSetRemoveRangeByScoreAsync(_redis.Prefix + TagKey(name), 0, now).ConfigureAwait(false);
    }

    public override async ValueTask FlushTagAsync(string name, CancellationToken ct = default)
        => await ResetTagAsync(name, ct).ConfigureAwait(false);

    public override async ValueTask<string> ResetTagAsync(string name, CancellationToken ct = default)
    {
        await _redis.ForgetAsync(TagKey(name), ct).ConfigureAwait(false);
        return await TagIdAsync(name, ct).ConfigureAwait(false);
    }

    public override ValueTask<string> TagIdAsync(string name, CancellationToken ct = default) => new(TagKey(name));

    public override string TagKey(string name) => "tag:" + name + ":entries";
}

/// <summary>Laravel 12's <c>RedisTaggedCache</c>: records each tagged write in the tags' sets so a flush can delete it.</summary>
public sealed class RedisTaggedCache : TaggedCache
{
    private readonly RedisTagSet _tags;
    private readonly RedisStore _redis;

    public RedisTaggedCache(CacheRepository parent, RedisTagSet tags) : base(parent, tags)
    {
        _tags = tags;
        _redis = (RedisStore)parent.Store;
    }

    protected override async ValueTask<bool> AddPayloadAsync(string key, byte[] payload, Ttl? ttl, CancellationToken ct)
    {
        if (ttl is { } lifetime && lifetime.ToSeconds(Time) is var seconds and > 0)
            await _tags.AddEntryAsync(await TaggedItemKeyAsync(key, ct).ConfigureAwait(false), seconds).ConfigureAwait(false);
        return await base.AddPayloadAsync(key, payload, ttl, ct).ConfigureAwait(false);
    }

    protected override async ValueTask<bool> PutPayloadAsync(string key, byte[] payload, Ttl? ttl, CancellationToken ct)
    {
        if (ttl is null)
            return await ForeverPayloadAsync(key, payload, ct).ConfigureAwait(false);
        var seconds = ttl.Value.ToSeconds(Time);
        if (seconds > 0)
            await _tags.AddEntryAsync(await TaggedItemKeyAsync(key, ct).ConfigureAwait(false), seconds).ConfigureAwait(false);
        return await base.PutPayloadAsync(key, payload, ttl, ct).ConfigureAwait(false);
    }

    /// <summary>Laravel's tagged <c>putMany</c> puts each key, so each one is recorded.</summary>
    protected override async ValueTask<bool> PutManyPayloadsAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, Ttl? ttl, CancellationToken ct)
    {
        var all = true;
        foreach (var (key, payload) in values)
        {
            if (!await PutPayloadAsync(key, payload, ttl, ct).ConfigureAwait(false))
                all = false;
        }
        return all;
    }

    public override async ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        await _tags.AddEntryAsync(await TaggedItemKeyAsync(key, ct).ConfigureAwait(false), onlyIfNew: true).ConfigureAwait(false);
        return await base.IncrementAsync(key, value, ct).ConfigureAwait(false);
    }

    public override async ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        await _tags.AddEntryAsync(await TaggedItemKeyAsync(key, ct).ConfigureAwait(false), onlyIfNew: true).ConfigureAwait(false);
        return await base.DecrementAsync(key, value, ct).ConfigureAwait(false);
    }

    protected override async ValueTask<bool> ForeverPayloadAsync(string key, byte[] payload, CancellationToken ct)
    {
        await _tags.AddEntryAsync(await TaggedItemKeyAsync(key, ct).ConfigureAwait(false)).ConfigureAwait(false);
        return await base.ForeverPayloadAsync(key, payload, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes every entry recorded under these tags and removes it from each tag's set.</summary>
    public override async ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        if (Listening<CacheFlushing>())
            Events!.Dispatch(new CacheFlushing(Name) { Tags = EventTags });

        var tagKeys = _tags.Names.Select(name => (RedisKey)(_redis.Prefix + _tags.TagKey(name))).ToArray();
        // Read every entry first: removing members while ZSCAN pages through a set can skip some.
        var entries = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var entry in _tags.EntriesAsync().WithCancellation(ct).ConfigureAwait(false))
            entries.Add(entry);
        foreach (var chunk in entries.Chunk(1000))
            await DeleteAsync(chunk, tagKeys).ConfigureAwait(false);

        if (Listening<CacheFlushed>())
            Events!.Dispatch(new CacheFlushed(Name) { Tags = EventTags });
        return true;
    }

    /// <summary>Removes expired entries from these tags' sets (Laravel's <c>flushStale</c>).</summary>
    public async ValueTask<bool> FlushStaleAsync()
    {
        await _tags.FlushStaleEntriesAsync().ConfigureAwait(false);
        return true;
    }

    private async Task DeleteAsync(string[] entries, RedisKey[] tagKeys)
    {
        var keys = entries.Select(entry => (RedisKey)(_redis.Prefix + entry)).ToArray();
        var members = entries.Select(static entry => (RedisValue)entry).ToArray();
        await _redis.Connection.KeyDeleteAsync(keys).ConfigureAwait(false);
        foreach (var tagKey in tagKeys)
            await _redis.Connection.SortedSetRemoveAsync(tagKey, members).ConfigureAwait(false);
    }
}
