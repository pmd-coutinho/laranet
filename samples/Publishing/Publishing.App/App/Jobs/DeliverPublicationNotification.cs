using LaraNet.Core.Queue;
using LaraNet.Data.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;

namespace Publishing.App.App.Jobs;

/// <summary>
/// M16: M5's publication notification as a queued job (Laravel's <c>ShouldQueue</c> job). Publishing a post inserts
/// its <c>post_notifications</c> row; <see cref="PublicationNotificationObserver"/> dispatches this job from the row's
/// <c>created</c> model event, inside the publish transaction, so the job exists exactly when the publication
/// commits. The row stays the notification's record (status, attempts, last error), shown by
/// <c>/api/v1/notifications</c>. Delivery is at least once; the receiver deduplicates by event id, so a retry after a
/// crash between sending and acknowledging produces one visible effect.
/// </summary>
public sealed class DeliverPublicationNotification(Guid eventId) : Job, IShouldQueue
{
    /// <summary>The queue the notifications go on (<c>queue:work --queue=notifications</c>).</summary>
    public const string Queue = "notifications";

    public Guid EventId { get; } = eventId;

    /// <summary>The row's <c>max_attempts</c> (M5's default 5).</summary>
    public int MaxAttempts { get; set; } = NotificationDefaults.MaxAttempts;

    public override int? Tries => MaxAttempts;

    /// <summary>Seconds before each retry, from M5's <c>BaseRetryDelay</c> doubling (set when dispatched).</summary>
    public int[]? RetryBackoff { get; set; }

    public override int[]? Backoff => RetryBackoff;

    public async Task Handle(
        PublishingDbContext db,
        INotificationReceiver receiver,
        INotificationWorkerFailureInjector faults,
        TimeProvider clock,
        CancellationToken ct)
    {
        var row = await db.PostNotifications.AsNoTracking().FirstOrDefaultAsync(n => n.EventId == EventId, ct).ConfigureAwait(false);
        // Delivered already (a retry after a crash past the acknowledgement): nothing to do. A failed row runs again
        // when its job is retried from failed_jobs (queue:retry).
        if (row is null || row.Status is NotificationStatus.Delivered)
            return;
        var attempt = Attempts();
        // M5's lease fence, on the job's attempt: claim the row only if no later attempt has claimed it (a worker whose
        // reservation expired while it was slow must not take the row back), and write the outcome only while the row
        // is still this attempt's. Attempts only grow, except that a shutdown puts a job back without counting its
        // attempt, which then runs again under the same number after the earlier run has returned, and that
        // queue:retry starts a dead-lettered (failed) row's job again from attempt 1.
        var claimed = await db.PostNotifications
            .Where(n => n.Id == row.Id && n.Status != NotificationStatus.Delivered
                && (n.AttemptCount <= attempt || n.Status == NotificationStatus.Failed))
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.Status, NotificationStatus.Processing)
                .SetProperty(n => n.AttemptCount, attempt), ct)
            .ConfigureAwait(false);
        if (claimed == 0)
            return;
        try
        {
            await receiver.DeliverAsync(new PublicationNotificationMessage(
                row.EventId, row.PostId, row.PostSlug, row.PostTitle, row.NotificationType, row.CreatedAtUtc, attempt), ct).ConfigureAwait(false);
            faults.BeforeAcknowledge(row.EventId, attempt);
        }
        catch (Exception error)
        {
            await Owned(db, row.Id, attempt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.Status, NotificationStatus.Pending)
                    .SetProperty(n => n.LastError, Truncate($"{error.GetType().Name}: {error.Message}")), CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        var now = clock.GetUtcNow();
        await Owned(db, row.Id, attempt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.Status, NotificationStatus.Delivered)
                .SetProperty(n => n.DeliveredAtUtc, now)
                .SetProperty(n => n.LastError, (string?)null), CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>The row while this attempt holds it: claimed by this attempt and not finished since.</summary>
    private static IQueryable<PostNotificationEntity> Owned(PublishingDbContext db, int id, int attempt)
        => db.PostNotifications.Where(n => n.Id == id && n.AttemptCount == attempt && n.Status == NotificationStatus.Processing);

    /// <summary>The last try failed: the row is dead-lettered (M5's <c>failed</c> status), and the job is in failed_jobs.</summary>
    public async Task Failed(Exception exception, PublishingDbContext db)
        => await db.PostNotifications.Where(n => n.EventId == EventId && n.Status != NotificationStatus.Delivered)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.Status, NotificationStatus.Failed)
                .SetProperty(n => n.LastError, Truncate($"{exception.GetType().Name}: {exception.Message}")))
            .ConfigureAwait(false);

    /// <summary>M5's error text rules: no NUL characters, at most 1,000 characters, never half a surrogate pair.</summary>
    private static string Truncate(string message)
    {
        message = message.Replace("\0", string.Empty, StringComparison.Ordinal);
        if (message.Length <= 1000)
            return message;
        var length = char.IsHighSurrogate(message[999]) ? 999 : 1000;
        return message[..length];
    }
}

/// <summary>Queues <see cref="DeliverPublicationNotification"/> when a notification row is created (Laravel's model observer).</summary>
public sealed class PublicationNotificationObserver : ModelObserver<PostNotificationEntity>
{
    public override async ValueTask Created(PostNotificationEntity model, CancellationToken ct)
        => await Services.GetRequiredService<IBus>()
            .Dispatch(new DeliverPublicationNotification(model.EventId)
            {
                MaxAttempts = model.MaxAttempts,
                RetryBackoff = Backoff(Services.GetService<NotificationWorkerOptions>()?.BaseRetryDelay ?? TimeSpan.FromMilliseconds(250), model.MaxAttempts),
            })
            .OnQueue(DeliverPublicationNotification.Queue)
            .WithCancellation(ct);

    /// <summary>M5's exponential backoff in whole seconds: base, 2 × base, 4 × base, ...</summary>
    public static int[] Backoff(TimeSpan baseDelay, int maxAttempts)
        => [.. Enumerable.Range(0, Math.Max(1, maxAttempts - 1)).Select(i => (int)Math.Ceiling(baseDelay.TotalSeconds * Math.Pow(2, i)))];
}
