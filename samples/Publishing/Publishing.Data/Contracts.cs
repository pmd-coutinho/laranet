namespace Publishing.Data;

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

public sealed record PublishedNotification(
    int Id,
    Guid EventId,
    int PostId,
    string NotificationType,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset CreatedAtUtc);

public sealed record PublishPostResponse(
    Post Post,
    PublishedEvent Event,
    PublishedNotification? Notification = null);

public sealed record NotificationRecord(
    int Id,
    Guid EventId,
    int PostId,
    string PostSlug,
    string PostTitle,
    string NotificationType,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset NextAttemptAtUtc,
    DateTimeOffset? LockedUntilUtc,
    string? LastError,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? DeliveredAtUtc);

public sealed record NotificationListResponse(
    IReadOnlyList<NotificationRecord> Items,
    int Count);

public sealed record NotificationDiagnosticsSnapshot(
    bool WorkerEnabled,
    long RawDeliveries,
    int UniqueEffects,
    long DuplicateDeliveries);

public interface IPublishFailureInjector
{
    void AfterPostUpdated(int postId, string slug);
    void AfterEventInserted(int postId, string slug);
    void AfterNotificationInserted(int postId, string slug, Guid eventId) { }
}

public sealed class NoOpPublishFailureInjector : IPublishFailureInjector
{
    public static readonly NoOpPublishFailureInjector Instance = new();

    private NoOpPublishFailureInjector() { }

    public void AfterPostUpdated(int postId, string slug) { }
    public void AfterEventInserted(int postId, string slug) { }
    public void AfterNotificationInserted(int postId, string slug, Guid eventId) { }
}

public record CreatePostRequest(string Slug, string Title, string Body)
{
    // Both hosts run these rules on deserialized input, where a missing property
    // can still be null regardless of its C# nullability annotation.
    public Dictionary<string, string[]>? Validate() => Validate(null);

    /// <summary>
    /// The same rules with each message from <paramref name="message"/> (field, rule, English text), so a host can
    /// translate them; null keeps the English text.
    /// </summary>
    public Dictionary<string, string[]>? Validate(Func<string, string, string, string>? message)
    {
        var errors = DraftValidation.ValidateContent(Title, Body, message);
        if (string.IsNullOrWhiteSpace(Slug))
            (errors ??= [])["slug"] = [DraftValidation.Message(message, "slug", "required", "A slug is required.")];
        else if (Slug.Length > 160)
            (errors ??= [])["slug"] = [DraftValidation.Message(message, "slug", "max", "A slug cannot exceed 160 characters.")];
        else if (!IsValidSlug(Slug))
            (errors ??= [])["slug"] = [DraftValidation.Message(message, "slug", "format", "Use lowercase letters, digits and single hyphens.")];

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
        => DraftValidation.ValidateContent(Title, Body, null);

    /// <inheritdoc cref="CreatePostRequest.Validate(Func{string, string, string, string})"/>
    public Dictionary<string, string[]>? Validate(Func<string, string, string, string>? message)
        => DraftValidation.ValidateContent(Title, Body, message);
}

internal static class DraftValidation
{
    internal static Dictionary<string, string[]>? ValidateContent(string? title, string? body, Func<string, string, string, string>? message)
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(title))
            (errors ??= [])["title"] = [Message(message, "title", "required", "A title is required.")];
        else if (title.Contains('\0'))
            (errors ??= [])["title"] = [Message(message, "title", "null_character", "A title cannot contain a null character.")];
        // PostgreSQL counts Unicode characters, whereas string.Length counts UTF-16 code units.
        else if (title.Length > 200 && (title.Length > 400 || title.EnumerateRunes().Count() > 200))
            (errors ??= [])["title"] = [Message(message, "title", "max", "A title cannot exceed 200 characters.")];

        if (body is null)
            (errors ??= [])["body"] = [Message(message, "body", "required", "A body is required.")];
        else if (body.Contains('\0'))
            (errors ??= [])["body"] = [Message(message, "body", "null_character", "A body cannot contain a null character.")];
        return errors;
    }

    internal static string Message(Func<string, string, string, string>? message, string field, string rule, string english)
        => message is null ? english : message(field, rule, english);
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
