using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Inertia;
using Microsoft.EntityFrameworkCore;
using Publishing.App.App.Http.Views;
using Publishing.Data;

namespace Publishing.App.App.Broadcasting;

// M12: what the publishing app broadcasts (Laravel's app/Events and routes/channels.php). The websocket server runs
// in the app's own process, on its port (Reverb's role); Echo in the Vue pages listens, and the /inertia/live page
// declares Inertia live props on these events.

/// <summary>
/// A post was published: on the public <c>posts</c> channel as <c>PostPublished</c>. The payload carries the Inertia
/// live-props envelope (<c>__inertia.props.latest</c>), so the live page applies the new list without a request.
/// </summary>
public sealed class PostPublished(string slug, string title, string author) : IShouldBroadcast, IInteractsWithSockets
{
    public const string Name = "PostPublished";

    public string Slug { get; } = slug;

    public string Title { get; } = title;

    public string Author { get; } = author;

    /// <summary>The <c>{"__inertia":{"props":...}}</c> envelope from <see cref="Inertia.BroadcastPropsAsync"/>.</summary>
    public JsonObject? Live { get; init; }

    public string? Socket { get; set; }

    public IReadOnlyList<Channel> BroadcastOn() => [new Channel("posts")];

    public string? BroadcastAs() => Name;

    public JsonObject? BroadcastWith()
    {
        var payload = Live?.DeepClone().AsObject() ?? [];
        payload["slug"] = Slug;
        payload["title"] = Title;
        payload["author"] = Author;
        return payload;
    }
}

/// <summary>
/// A draft changed: on the author's private <c>drafts.{id}</c> channel. No props in the payload, so the live page
/// reloads its <c>drafts</c> prop (a partial reload).
/// </summary>
public sealed class DraftSaved(int authorId, string slug) : IShouldBroadcast, IInteractsWithSockets
{
    public const string Name = "DraftSaved";

    public int AuthorId { get; } = authorId;

    public string Slug { get; } = slug;

    public string? Socket { get; set; }

    public IReadOnlyList<Channel> BroadcastOn() => [new PrivateChannel(DraftsChannel.For(AuthorId))];

    public string? BroadcastAs() => Name;

    public JsonObject? BroadcastWith() => new() { ["slug"] = Slug };
}

/// <summary><c>Broadcast::channel('drafts.{author}', ...)</c>: only the author hears about their drafts.</summary>
[BroadcastChannel("drafts.{author:int}")]
public static class DraftsChannel
{
    public static string For(int authorId) => "drafts." + authorId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static bool Join(AuthenticatedAuthor user, int author) => user.Id == author;
}

/// <summary>The presence channel of the live page: every signed-in author, shown by name.</summary>
[BroadcastChannel("posts.live")]
public static class LiveReadersChannel
{
    public static LiveReader Join(AuthenticatedAuthor user) => new(user.Id, user.Name);
}

public sealed record LiveReader(int Id, string Name);

/// <summary>The live page's queries, shared by the page and the broadcast.</summary>
public static class LivePosts
{
    public const int Count = 5;

    public static async Task<IReadOnlyList<PublishedPostRow>> LatestAsync(PublishingDbContext db, CancellationToken ct)
        => await db.Posts.AsNoTracking()
            .Where(p => p.Status == PostStatus.Published)
            .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
            .Take(Count)
            .Select(p => new PublishedPostRow(p.Slug, p.Title, p.Author.Name))
            .ToListAsync(ct).ConfigureAwait(false);

    public static async Task<IReadOnlyList<DraftRow>> DraftsAsync(PublishingDbContext db, int authorId, CancellationToken ct)
        => await db.Posts.AsNoTracking()
            .Where(p => p.AuthorId == authorId && p.Status == PostStatus.Draft)
            .OrderBy(p => p.Id)
            .Select(p => new DraftRow(p.Slug, p.Title))
            .ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The <c>latest</c> prop as a broadcast envelope (Laravel's <c>Inertia::broadcastProps()</c>).</summary>
    public static async Task<JsonObject> LatestEnvelopeAsync(IServiceProvider services, PublishingDbContext db, CancellationToken ct)
    {
        var latest = await LatestAsync(db, ct).ConfigureAwait(false);
        return await Inertia.BroadcastPropsAsync(services, new InertiaProps().Add("latest", latest), ct).ConfigureAwait(false);
    }
}

/// <summary>The presence member info, for AOT-safe serialization.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LiveReader))]
public sealed partial class LiveBroadcastJsonContext : JsonSerializerContext;
