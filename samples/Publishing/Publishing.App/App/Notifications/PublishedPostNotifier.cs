using LaraNet.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;

namespace Publishing.App.App.Notifications;

/// <summary>
/// M18: M5's publication receiver made real. The queued <c>DeliverPublicationNotification</c> job (M16) hands each
/// publication here; the post's author is notified by mail and in the database (<see cref="PostPublished"/>), then
/// the delivery is recorded as before for <c>/_diagnostics/notifications</c>.
/// </summary>
public sealed class PublishedPostNotifier(IServiceScopeFactory scopes, INotificationDispatcher notifications, DeduplicatingNotificationReceiver record, AppUrl url)
    : INotificationReceiver
{
    public async ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
    {
        Author? author;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            author = await db.Posts.AsNoTracking().Where(p => p.Id == message.PostId)
                .Select(static p => new Author(p.Author.Id, p.Author.Name, p.Author.Email))
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }
        if (author is not null)
        {
            var notification = new PostPublished(message.PostId, message.PostSlug, message.PostTitle, url.Value + "/api/v1/published-posts/" + Uri.EscapeDataString(message.PostSlug))
            {
                Id = message.EventId.ToString(),
            };
            await notifications.SendNowAsync([author], notification, cancellationToken: ct).ConfigureAwait(false);
            LaraNet.Core.Diagnostics.LaraNetMetrics.RecordNotificationDeliveryDelay(
                "mail",
                (DateTimeOffset.UtcNow - message.CreatedAtUtc).TotalMilliseconds);
        }
        await record.DeliverAsync(message, ct).ConfigureAwait(false);
    }
}

/// <summary>The app's URL (APP_URL), for links in notifications.</summary>
public sealed record AppUrl(string Value);
