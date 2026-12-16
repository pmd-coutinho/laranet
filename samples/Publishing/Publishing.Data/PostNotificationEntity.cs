namespace Publishing.Data;

public static class NotificationStatus
{
    public const string Pending = "pending";
    public const string Processing = "processing";
    public const string Delivered = "delivered";
    public const string Failed = "failed";

    public static bool IsValid(string? status)
        => status is Pending or Processing or Delivered or Failed;
}

public static class NotificationDefaults
{
    public const int MaxAttempts = 5;
}

public sealed class PostNotificationEntity
{
    public int Id { get; set; }
    public Guid EventId { get; set; }
    public int PostId { get; set; }
    public string NotificationType { get; set; } = string.Empty;
    public string PostSlug { get; set; } = string.Empty;
    public string PostTitle { get; set; } = string.Empty;
    public string Status { get; set; } = NotificationStatus.Pending;
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = NotificationDefaults.MaxAttempts;
    public DateTimeOffset NextAttemptAtUtc { get; set; }
    public DateTimeOffset? LockedUntilUtc { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? DeliveredAtUtc { get; set; }
    public PostEntity Post { get; set; } = null!;
}
