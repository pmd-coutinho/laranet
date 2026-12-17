using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Core.Cache;

/// <summary>
/// The tags of a <see cref="TaggedCache"/> (Laravel's <c>TagSet</c>). Each tag has a random ID kept forever under
/// <c>tag:{name}:key</c>; the tagged keys live under <c>sha1(ids joined by |):key</c>. Flushing a tag gives it a new
/// ID, so the old entries become unreachable and expire on their own.
/// </summary>
public class TagSet
{
    public TagSet(ICacheStore store, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(names);
        Store = store;
        Names = [.. names];
    }

    protected ICacheStore Store { get; }

    public IReadOnlyList<string> Names { get; }

    /// <summary>Gives every tag a new ID.</summary>
    public async ValueTask ResetAsync(CancellationToken ct = default)
    {
        foreach (var name in Names)
            await ResetTagAsync(name, ct).ConfigureAwait(false);
    }

    public virtual async ValueTask<string> ResetTagAsync(string name, CancellationToken ct = default)
    {
        var id = Guid.NewGuid().ToString("N");
        await Store.ForeverAsync(TagKey(name), CacheSerializer.Default.Serialize(id), ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Forgets every tag's ID.</summary>
    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        foreach (var name in Names)
            await FlushTagAsync(name, ct).ConfigureAwait(false);
    }

    public virtual async ValueTask FlushTagAsync(string name, CancellationToken ct = default)
        => await Store.ForgetAsync(TagKey(name), ct).ConfigureAwait(false);

    /// <summary>The tags' IDs joined by <c>|</c>.</summary>
    public async ValueTask<string> GetNamespaceAsync(CancellationToken ct = default)
    {
        var ids = new string[Names.Count];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = await TagIdAsync(Names[i], ct).ConfigureAwait(false);
        return string.Join('|', ids);
    }

    public virtual async ValueTask<string> TagIdAsync(string name, CancellationToken ct = default)
    {
        var payload = await Store.GetAsync(TagKey(name), ct).ConfigureAwait(false);
        var id = CacheSerializer.IsMissing(payload) ? null : CacheSerializer.Default.Deserialize<string>(payload!);
        return string.IsNullOrEmpty(id) ? await ResetTagAsync(name, ct).ConfigureAwait(false) : id;
    }

    public virtual string TagKey(string name) => "tag:" + name + ":key";
}

/// <summary>
/// A repository whose keys are scoped to a set of tags (Laravel's <c>TaggedCache</c>). Every
/// <see cref="CacheRepository"/> method works; <see cref="FlushAsync"/> flushes only these tags.
/// </summary>
public class TaggedCache : CacheRepository
{
    public TaggedCache(CacheRepository parent, TagSet tags)
        : base(parent.Store, parent.Name, parent.Context)
    {
        ArgumentNullException.ThrowIfNull(tags);
        TagSet = tags;
        Events = parent.Events;
        DefaultCacheTime = parent.DefaultCacheTime;
    }

    public TagSet TagSet { get; }

    protected override IReadOnlyList<string> EventTags => TagSet.Names;

    /// <summary>The store key for <paramref name="key"/> under these tags (Laravel's <c>taggedItemKey</c>).</summary>
    public async ValueTask<string> TaggedItemKeyAsync(string key, CancellationToken ct = default)
        => Sha1(await TagSet.GetNamespaceAsync(ct).ConfigureAwait(false)) + ":" + key;

    protected override ValueTask<string> ItemKeyAsync(string key, CancellationToken ct) => TaggedItemKeyAsync(key, ct);

    protected override string RefreshScope => _refreshScope ??= string.Join('|', TagSet.Names);

    private string? _refreshScope;

    /// <summary>Resets the tags. Entries under other tags are untouched.</summary>
    public override async ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        if (Listening<Events.CacheFlushing>())
            Events!.Dispatch(new Events.CacheFlushing(Name) { Tags = EventTags });
        await TagSet.ResetAsync(ct).ConfigureAwait(false);
        if (Listening<Events.CacheFlushed>())
            Events!.Dispatch(new Events.CacheFlushed(Name) { Tags = EventTags });
        return true;
    }

    internal static string Sha1(string value)
        => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(value)));
}
