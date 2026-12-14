using System.Globalization;
using System.Linq.Expressions;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.EntityFrameworkCore;
using PoC.App.App.Http.Requests;
using PoC.App.App.Models;
using PoC.App.App.Policies;
using PoC.Data;

namespace PoC.App.App.Http.Controllers;

public sealed class DirectPublishingController
{
    private static readonly ErrorResponse AlreadyPublishedError = new("Post is already published.");
    private static readonly Response NotFoundResponse = Response.NotFound("Not Found").Freeze();
    private static readonly Response ConflictResponse = Response.Json(
        AlreadyPublishedError,
        AppJsonContext.Default.ErrorResponse,
        statusCode: 409).Freeze();
    private static readonly Response MissingAuthResponse = Response.Json(
        new ErrorResponse("Authentication required."),
        AppJsonContext.Default.ErrorResponse,
        statusCode: 401)
        .WithHeader("WWW-Authenticate", "Bearer")
        .Freeze();
    private static readonly Response ForbiddenEditResponse = Response.Json(
        new ErrorResponse(DraftEditPolicy.NotOwnerReason),
        AppJsonContext.Default.ErrorResponse,
        statusCode: 403).Freeze();
    private static readonly Response CannotEditPublishedResponse = Response.Json(
        new ErrorResponse(DraftEditPolicy.AlreadyPublishedReason),
        AppJsonContext.Default.ErrorResponse,
        statusCode: 409).Freeze();
    private static readonly Response InvalidNotificationStatusResponse = Response.Json(
        new ErrorResponse("Invalid notification status filter."),
        AppJsonContext.Default.ErrorResponse,
        statusCode: 400).Freeze();

    private static readonly Expression<Func<PostEntity, bool>> IsPublished =
        static p => p.Status == PostStatus.Published;

    private static readonly Expression<Func<PostEntity, EditablePost>> ToEditablePost =
        static p => new EditablePost(p.Id, p.Slug, p.Title, p.Body, p.Status, p.AuthorId);

    private static readonly Expression<Func<PostEntity, PublishedPost>> ToPublishedPost =
        static p => new PublishedPost(
            p.Id,
            p.Slug,
            p.Title,
            p.Body,
            p.Status,
            p.Author.Name,
            p.PublishedAtUtc);

    private static readonly Expression<Func<PostEntity, PostSummary>> ToSummary =
        static p => new PostSummary(
            p.Id,
            p.Slug,
            p.Title,
            p.Status,
            p.Author.Name,
            p.CreatedAtUtc);

    private static readonly Expression<Func<PostNotificationEntity, NotificationRecord>> ToNotificationRecord =
        static n => new NotificationRecord(
            n.Id,
            n.EventId,
            n.PostId,
            n.PostSlug,
            n.PostTitle,
            n.NotificationType,
            n.Status,
            n.AttemptCount,
            n.MaxAttempts,
            n.NextAttemptAtUtc,
            n.LockedUntilUtc,
            n.LastError,
            n.CreatedAtUtc,
            n.DeliveredAtUtc);

    [Get("/api/v1/published-posts/{slug}")]
    public async Task<Response> ShowPublished(string slug, PublishingDbContext db, CancellationToken ct)
    {
        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Status == PostStatus.Published && p.Slug == slug)
            .Select(ToPublishedPost)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return post is null
            ? NotFoundResponse
            : Response.Json(post, AppJsonContext.Default.PublishedPost);
    }

    [Get("/api/v1/posts")]
    public async Task<Response> Index(Request request, PublishingDbContext db, CancellationToken ct)
    {
        var page = int.TryParse(request.Query("page"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPage) && parsedPage > 0
            ? parsedPage
            : 1;
        var rawSize = int.TryParse(request.Query("pageSize"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize)
            ? parsedSize
            : 20;
        var pageSize = rawSize < 1 ? 20 : Math.Min(rawSize, 100);

        var query = db.Posts
            .AsNoTracking()
            .Where(IsPublished)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ThenByDescending(p => p.Id);

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var totalPages = totalCount == 0
            ? 0
            : (int)Math.Ceiling(totalCount / (double)pageSize);

        IReadOnlyList<PostSummary> items;
        if (totalCount == 0 || page > totalPages)
        {
            items = [];
        }
        else
        {
            var offset = (int)((long)(page - 1) * pageSize);
            items = await query
                .Skip(offset)
                .Take(pageSize)
                .Select(ToSummary)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var result = new PostPage(
            Items: items,
            Page: page,
            PageSize: pageSize,
            TotalCount: totalCount,
            TotalPages: totalPages,
            HasPrevious: page > 1 && totalPages > 0,
            HasNext: page < totalPages);

        return Response.Json(result, AppJsonContext.Default.PostPage);
    }

    [Post("/api/v1/posts/{slug}/publish")]
    public async Task<Response> Publish(
        string slug,
        PublishingDbContext db,
        IPublishFailureInjector faults,
        NotificationWorkerSignal workerSignal,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var result = await PostPublication.PublishAsync(db, slug, faults, timeProvider, ct).ConfigureAwait(false);
        if (result.Payload is null)
            return result.Found ? ConflictResponse : NotFoundResponse;

        workerSignal.Notify();
        return Response.Json(result.Payload, AppJsonContext.Default.PublishPostResponse);
    }

    [Get("/api/v1/notifications")]
    public async Task<Response> ListNotifications(Request request, PublishingDbContext db, CancellationToken ct)
    {
        var status = request.Query("status");
        if (!string.IsNullOrEmpty(status) && !NotificationStatus.IsValid(status))
            return InvalidNotificationStatusResponse;

        var rawLimit = int.TryParse(request.Query("limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLimit)
            ? parsedLimit
            : 50;
        var limit = rawLimit < 1 ? 50 : Math.Min(rawLimit, 200);

        IQueryable<PostNotificationEntity> query = db.PostNotifications.AsNoTracking();
        if (!string.IsNullOrEmpty(status))
            query = query.Where(n => n.Status == status);

        var items = await query
            .OrderByDescending(n => n.Id)
            .Take(limit)
            .Select(ToNotificationRecord)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return Response.Json(new NotificationListResponse(items, items.Count), AppJsonContext.Default.NotificationListResponse);
    }

    [Get("/api/v1/notifications/{eventId}")]
    public async Task<Response> ShowNotification(string eventId, PublishingDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(eventId, out var parsedEventId))
            return NotFoundResponse;

        var item = await db.PostNotifications
            .AsNoTracking()
            .Where(n => n.EventId == parsedEventId)
            .Select(ToNotificationRecord)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return item is null
            ? NotFoundResponse
            : Response.Json(item, AppJsonContext.Default.NotificationRecord);
    }

    [Put("/api/v1/posts/{slug}")]
    public async Task<Response> UpdateDraft(
        string slug,
        [FromBody] UpdateDraftRequest payload,
        Request request,
        PublishingDbContext db,
        IResourcePolicy<AuthenticatedAuthor, EditablePost> policy,
        CancellationToken ct)
    {
        if (!request.TryGetUser<AuthenticatedAuthor>(out var author))
            return MissingAuthResponse;

        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(ToEditablePost)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (post is null)
            return NotFoundResponse;

        var decision = policy.Authorize(author, post, PostAbilities.EditDraft);
        if (!decision.IsAllowed)
        {
            return decision.StatusCode switch
            {
                403 => ForbiddenEditResponse,
                409 => CannotEditPublishedResponse,
                _ => Response.Json(
                    new ErrorResponse(decision.Reason ?? "Forbidden"),
                    AppJsonContext.Default.ErrorResponse,
                    decision.StatusCode)
            };
        }

        var updated = await db.Posts
            .Where(p => p.Id == post.Id && p.AuthorId == author.Id && p.Status == PostStatus.Draft)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Title, payload.Title)
                .SetProperty(p => p.Body, payload.Body), ct)
            .ConfigureAwait(false);

        if (updated == 0)
            return CannotEditPublishedResponse;

        var result = new Post(post.Id, post.Slug, payload.Title, payload.Body, PostStatus.Draft);
        return Response.Json(result, AppJsonContext.Default.Post);
    }
}
