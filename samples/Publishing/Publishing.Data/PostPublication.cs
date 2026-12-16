using Microsoft.EntityFrameworkCore;

namespace Publishing.Data;

public readonly record struct PublicationResult(bool Found, PublishPostResponse? Payload);

public static class PostPublication
{
    public static async Task<PublicationResult> PublishAsync(
        PublishingDbContext db, string slug, IPublishFailureInjector faults, TimeProvider clock, CancellationToken ct)
    {
        // Disposing an uncommitted transaction rolls it back, including on cancellation.
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await PublishInTransactionAsync(db, slug, faults, clock, ct).ConfigureAwait(false);
            if (result.Payload is not null)
                await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public static async Task<PublicationResult> PublishInTransactionAsync(
        PublishingDbContext db, string slug, IPublishFailureInjector faults, TimeProvider clock, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Publication requires a transaction.");

        // Take the row lock before reading content. An edit that wins the race must
        // appear in both the response and the durable notification snapshot.
        var now = clock.GetUtcNow();
        var updated = await db.Posts
            .Where(p => p.Slug == slug && p.Status == PostStatus.Draft)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, PostStatus.Published)
                .SetProperty(p => p.PublishedAtUtc, now), ct)
            .ConfigureAwait(false);

        if (updated == 0)
            return new(await db.Posts.AnyAsync(p => p.Slug == slug, ct).ConfigureAwait(false), null);

        var post = await db.Posts.AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(p => new Post(p.Id, p.Slug, p.Title, p.Body, p.Status))
            .FirstAsync(ct).ConfigureAwait(false);
        faults.AfterPostUpdated(post.Id, post.Slug);

        var evt = new PostEventEntity
        {
            PostId = post.Id,
            EventType = PostEventTypes.Published,
            OccurredAtUtc = now
        };
        var notification = new PostNotificationEntity
        {
            EventId = Guid.NewGuid(),
            PostId = post.Id,
            NotificationType = evt.EventType,
            PostSlug = post.Slug,
            PostTitle = post.Title,
            NextAttemptAtUtc = now,
            CreatedAtUtc = now
        };
        db.PostEvents.Add(evt);
        db.PostNotifications.Add(notification);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        faults.AfterEventInserted(post.Id, post.Slug);
        faults.AfterNotificationInserted(post.Id, post.Slug, notification.EventId);

        return new(true, new PublishPostResponse(
            post,
            new PublishedEvent(evt.Id, evt.PostId, evt.EventType, evt.OccurredAtUtc),
            new PublishedNotification(
                notification.Id, notification.EventId, notification.PostId, notification.NotificationType,
                notification.Status, notification.AttemptCount, notification.MaxAttempts, notification.CreatedAtUtc)));
    }
}
