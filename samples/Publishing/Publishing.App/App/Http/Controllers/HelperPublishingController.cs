using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Data;
using Microsoft.EntityFrameworkCore;
using Publishing.App.App.Data;
using Publishing.App.App.Models;
using Publishing.App.App.Services;
using Publishing.Data;

namespace Publishing.App.App.Http.Controllers;

// This sample selects either direct or helper implementations at startup.
[ExplicitRoutes]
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
        ITransactionRunner<PublishingDbContext> transactions,
        IPublishFailureInjector faults,
        NotificationWorkerSignal workerSignal,
        TimeProvider timeProvider,
        PublishedPostsCache postsCache,
        CancellationToken ct)
    {
        var result = await transactions.ExecuteAsync<PublicationResult>(async (ctx, token) =>
        {
            var publication = await PostPublication.PublishInTransactionAsync(ctx, slug, faults, timeProvider, token)
                .ConfigureAwait(false);
            return new TransactionOutcome<PublicationResult>(publication, publication.Payload is not null);
        }, ct).ConfigureAwait(false);
        if (result.Payload is null)
            return result.Found ? ConflictResponse : NotFoundResponse;

        await postsCache.InvalidateAsync(CancellationToken.None).ConfigureAwait(false);
        workerSignal.Notify();
        return Response.Json(result.Payload, AppJsonContext.Default.PublishPostResponse);
    }
}
