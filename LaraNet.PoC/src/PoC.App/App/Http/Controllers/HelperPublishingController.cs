using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Data;
using Microsoft.EntityFrameworkCore;
using PoC.App.App.Data;
using PoC.App.App.Models;
using PoC.Data;

namespace PoC.App.App.Http.Controllers;

public sealed class HelperPublishingController
{
    private static readonly ErrorResponse AlreadyPublishedError = new("Post is already published.");
    private static readonly Response NotFoundResponse = Response.NotFound("Not Found").Freeze();
    private static readonly Response ConflictResponse = Response.Json(
        AlreadyPublishedError,
        AppJsonContext.Default.ErrorResponse,
        statusCode: 409).Freeze();

    [Get("/api/v1/published-posts/{slug}")]
    public Task<Response> ShowPublished(string slug, PublishingDbContext db, CancellationToken ct)
        => db.Posts
            .AsNoTracking()
            .PublishedBySlug(slug)
            .Select(PostScopes.ToPublishedPost)
            .FirstOrNotFoundAsync(AppJsonContext.Default.PublishedPost, ct);

    [Get("/api/v1/posts")]
    public async Task<Response> Index(Request request, PublishingDbContext db, CancellationToken ct)
    {
        var pageRequest = PageRequest.FromQuery(request.Query("page"), request.Query("pageSize"));

        var page = await db.Posts
            .AsNoTracking()
            .Apply(PostScopes.Published)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ThenByDescending(p => p.Id)
            .ToPageAsync(PostScopes.ToSummary, pageRequest, ct)
            .ConfigureAwait(false);

        return Response.Json(page, AppJsonContext.Default.PostSummaryPage);
    }

    [Post("/api/v1/posts/{slug}/publish")]
    public async Task<Response> Publish(
        string slug,
        PublishingDbContext db,
        ITransactionRunner<PublishingDbContext> transactions,
        IPublishFailureInjector faults,
        CancellationToken ct)
    {
        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(PostScopes.ToPost)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (post is null)
            return NotFoundResponse;

        if (post.Status == PostStatus.Published)
            return ConflictResponse;

        return await transactions.ExecuteAsync(async (ctx, token) =>
        {
            var now = DateTimeOffset.UtcNow;
            var updated = await ctx.Posts
                .Where(p => p.Id == post.Id && p.Status == PostStatus.Draft)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, PostStatus.Published)
                    .SetProperty(p => p.PublishedAtUtc, now), token)
                .ConfigureAwait(false);

            if (updated == 0)
                return TransactionOutcome<Response>.Rollback(ConflictResponse);

            faults.AfterPostUpdated(post.Id, post.Slug);

            var evt = new PostEventEntity
            {
                PostId = post.Id,
                EventType = PostEventTypes.Published,
                OccurredAtUtc = now
            };
            ctx.PostEvents.Add(evt);
            await ctx.SaveChangesAsync(token).ConfigureAwait(false);

            faults.AfterEventInserted(post.Id, post.Slug);

            var payload = new PublishPostResponse(
                post with { Status = PostStatus.Published },
                new PublishedEvent(evt.Id, evt.PostId, evt.EventType, evt.OccurredAtUtc));

            return TransactionOutcome<Response>.Commit(
                Response.Json(payload, AppJsonContext.Default.PublishPostResponse));
        }, ct).ConfigureAwait(false);
    }
}
