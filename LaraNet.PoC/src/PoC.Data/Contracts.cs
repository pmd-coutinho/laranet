namespace PoC.Data;

public static class PostStatus
{
    public const string Draft = "draft";
    public const string Published = "published";
}

public static class PostEventTypes
{
    public const string Published = "post.published";
}

public static class PostAbilities
{
    public const string EditDraft = "post.edit-draft";
}

public sealed record Post(int Id, string Slug, string Title, string Body, string Status = PostStatus.Draft);

public sealed record EditablePost(int Id, string Slug, string Title, string Body, string Status, int AuthorId);

public sealed record PublishedPost(
    int Id,
    string Slug,
    string Title,
    string Body,
    string Status,
    string AuthorName,
    DateTimeOffset? PublishedAtUtc);

public sealed record PostSummary(
    int Id,
    string Slug,
    string Title,
    string Status,
    string AuthorName,
    DateTimeOffset CreatedAtUtc);

public sealed record PostPage(
    IReadOnlyList<PostSummary> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    bool HasPrevious,
    bool HasNext);

public sealed record PublishedEvent(
    int Id,
    int PostId,
    string EventType,
    DateTimeOffset OccurredAtUtc);

public sealed record PublishPostResponse(Post Post, PublishedEvent Event);

public interface IPublishFailureInjector
{
    void AfterPostUpdated(int postId, string slug);
    void AfterEventInserted(int postId, string slug);
}

public sealed class NoOpPublishFailureInjector : IPublishFailureInjector
{
    public static readonly NoOpPublishFailureInjector Instance = new();

    private NoOpPublishFailureInjector() { }

    public void AfterPostUpdated(int postId, string slug) { }
    public void AfterEventInserted(int postId, string slug) { }
}

public record CreatePostRequest(string Slug, string Title, string Body)
{
    // Both hosts run these rules on deserialized input, where a missing property
    // can still be null regardless of its C# nullability annotation.
    public Dictionary<string, string[]>? Validate()
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Title))
            (errors ??= [])["title"] = ["A title is required."];
        else if (Title.Contains('\0'))
            (errors ??= [])["title"] = ["A title cannot contain a null character."];
        // PostgreSQL counts Unicode characters, whereas string.Length counts UTF-16 code units.
        else if (Title.Length > 200 && (Title.Length > 400 || Title.EnumerateRunes().Count() > 200))
            (errors ??= [])["title"] = ["A title cannot exceed 200 characters."];

        if (string.IsNullOrWhiteSpace(Slug))
            (errors ??= [])["slug"] = ["A slug is required."];
        else if (Slug.Length > 160)
            (errors ??= [])["slug"] = ["A slug cannot exceed 160 characters."];
        else if (!IsValidSlug(Slug))
            (errors ??= [])["slug"] = ["Use lowercase letters, digits and single hyphens."];

        if (Body is null)
            (errors ??= [])["body"] = ["A body is required."];
        else if (Body.Contains('\0'))
            (errors ??= [])["body"] = ["A body cannot contain a null character."];
        return errors;
    }

    private static bool IsValidSlug(string slug)
    {
        var previousHyphen = true;
        foreach (var c in slug)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                previousHyphen = false;
            else if (c == '-' && !previousHyphen)
                previousHyphen = true;
            else
                return false;
        }
        return !previousHyphen;
    }
}

public record UpdatePostRequest(string Title, string Body)
{
    // Shares the exact Title and Body rules with CreatePostRequest.
    public Dictionary<string, string[]>? Validate()
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Title))
            (errors ??= [])["title"] = ["A title is required."];
        else if (Title.Contains('\0'))
            (errors ??= [])["title"] = ["A title cannot contain a null character."];
        else if (Title.Length > 200 && (Title.Length > 400 || Title.EnumerateRunes().Count() > 200))
            (errors ??= [])["title"] = ["A title cannot exceed 200 characters."];

        if (Body is null)
            (errors ??= [])["body"] = ["A body is required."];
        else if (Body.Contains('\0'))
            (errors ??= [])["body"] = ["A body cannot contain a null character."];
        return errors;
    }
}

public sealed record ErrorResponse(string Error);

public readonly record struct CreatePostResult(Post? Post, bool IsConflict, string? ConflictSlug = null)
{
    public static CreatePostResult Created(Post post) => new(post, false);
    public static CreatePostResult Conflict(string slug) => new(null, true, slug);
}

public sealed record DbDiagnosticsSnapshot(
    bool Enabled,
    int MaxPoolSize,
    long CommandsExecuted,
    double TotalCommandDurationMs,
    long PoolWaits,
    double TotalPoolWaitDurationMs,
    long ConnectionTimeouts,
    long ActiveConnections,
    long IdleConnections,
    long PendingRequests,
    int ProcessId);
