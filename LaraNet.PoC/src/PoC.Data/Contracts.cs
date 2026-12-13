namespace PoC.Data;

public static class PostStatus
{
    public const string Draft = "draft";
    public const string Published = "published";
}

public sealed record Post(int Id, string Slug, string Title, string Body, string Status = PostStatus.Draft);

public sealed record CreatePostRequest(string Slug, string Title, string Body);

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
    long PendingRequests);
