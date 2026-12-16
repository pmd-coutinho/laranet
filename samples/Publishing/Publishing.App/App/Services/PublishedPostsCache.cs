using System.Text.Json.Serialization;
using LaraNet.Core.Cache;
using Microsoft.EntityFrameworkCore;
using Publishing.App.App.Http.Views;
using Publishing.Data;

namespace Publishing.App.App.Services;

/// <summary>
/// M13: the published-post list on the posts page, cached in the default cache store under a versioned key,
/// <c>posts:published:v{version}</c>. Every publish and every draft edit (web and API) replaces the version after its
/// commit with a new random one, stored forever. A reader reads the version before it queries and stores its list
/// under that version, so a reader whose query ran before a publish stores under a version that nobody reads again: no
/// page view after the publish returns serves a list without the post (forgetting one key could not promise that: the
/// reader stored after the forget). A version is never reused, so no expiry or restart can bring an old list back.
/// The newest <see cref="MaxRows"/> rows are cached once; each request takes the size it asked for.
/// </summary>
public sealed class PublishedPostsCache(CacheRepository cache)
{
    /// <summary>The prefix of the list keys, under the store's prefix: <c>posts:published:v{version}</c>.</summary>
    public const string Key = "posts:published";

    /// <summary>The current version, a random 128-bit value that publish and edit replace; stored without an expiry.</summary>
    public const string VersionKey = "posts:published:version";

    /// <summary>The most rows the posts page shows (<c>?size=</c> goes up to 100).</summary>
    public const int MaxRows = 100;

    /// <summary>How long a cached list lives if nothing invalidates it first.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public CacheRepository Cache => cache;

    /// <summary>The newest published posts, at most <paramref name="size"/>, from the cache or the database.</summary>
    public ValueTask<IReadOnlyList<PublishedPostRow>> GetAsync(PublishingDbContext db, int size, CancellationToken ct)
        => GetAsync(async token => await db.Posts.AsNoTracking()
            .Where(p => p.Status == PostStatus.Published)
            .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
            .Take(MaxRows)
            .Select(p => new PublishedPostRow(p.Slug, p.Title, p.Author.Name))
            .ToListAsync(token).ConfigureAwait(false), size, ct);

    /// <summary>The same, with the database query given: reads the version first, then the list stored under it.</summary>
    public async ValueTask<IReadOnlyList<PublishedPostRow>> GetAsync(Func<CancellationToken, Task<List<PublishedPostRow>>> load, int size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(load);
        var version = await cache.GetAsync(VersionKey, "0", ct).ConfigureAwait(false);
        var rows = await cache.RememberAsync<List<PublishedPostRow>>(ListKey(version), Lifetime,
            async token => await load(token).ConfigureAwait(false), ct).ConfigureAwait(false);
        return rows.Count <= size ? rows : rows.GetRange(0, size);
    }

    /// <summary>The key a list read at <paramref name="version"/> is stored under.</summary>
    public static string ListKey(string version) => Key + ":v" + version;

    /// <summary>
    /// Replaces the version after a publish or an edit has committed, and returns the new one. Concurrent
    /// invalidations need no counter: whichever write lands last, its value is new and was written after every one of
    /// their commits, so a reader that reads it queries after all of them.
    /// </summary>
    public async ValueTask<string> InvalidateAsync(CancellationToken ct = default)
    {
        var version = Guid.NewGuid().ToString("N");
        await cache.ForeverAsync(VersionKey, version, ct).ConfigureAwait(false);
        return version;
    }
}

/// <summary>The source-generated JSON metadata for what the PoC app caches.</summary>
[JsonSerializable(typeof(List<PublishedPostRow>))]
public sealed partial class PublishedPostsCacheJsonContext : JsonSerializerContext;
