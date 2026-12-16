using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Publishing.Data;

// Keep the LINQ, projection and transaction boundaries aligned with DirectPublishingController.
// These handlers depend only on ASP.NET Core, EF Core and the shared Publishing.Data contracts.
internal static class PublishingEndpoints
{
    public static void MapPublishingEndpoints(this WebApplication app)
    {
        var authenticator = app.Services.GetRequiredService<AuthorTokenAuthenticator>();

        app.MapGet("/api/v1/published-posts/{slug}", ShowPublished);
        app.MapGet("/api/v1/posts", Index);
        app.MapPost("/api/v1/posts/{slug}/publish", Publish);
        app.MapGet("/api/v1/notifications", ListNotifications);
        app.MapGet("/api/v1/notifications/{eventId}", ShowNotification);
        app.MapPut("/api/v1/posts/{slug}", UpdateDraft)
            .AddEndpointFilter(async (ctx, next) =>
            {
                var httpContext = ctx.HttpContext;
                var ct = httpContext.RequestAborted;
                var rawCorrelationId = httpContext.Request.Headers.TryGetValue("X-Correlation-Id", out var val)
                    ? val.ToString()
                    : null;
                var isValidCorrelationId = !string.IsNullOrEmpty(rawCorrelationId) &&
                    rawCorrelationId.Length <= 128 &&
                    !rawCorrelationId.AsSpan().ContainsAnyExceptInRange('!', '~');
                var correlationId = isValidCorrelationId ? rawCorrelationId! : "req-default";
                httpContext.Items["CorrelationId"] = correlationId;

                try
                {
                    var result = await next(ctx);
                    httpContext.Response.Headers["X-Correlation-Id"] = correlationId;
                    return result;
                }
                catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    var errorCorrelationId = isValidCorrelationId ? rawCorrelationId! : httpContext.TraceIdentifier;
                    Console.Error.WriteLine($"Unhandled request failure {errorCorrelationId} {error}");
                    httpContext.Response.Headers["X-Correlation-Id"] = errorCorrelationId;
                    return InternalErrorResponse;
                }
            })
            .AddEndpointFilter(async (ctx, next) =>
            {
                var authHeader = ctx.HttpContext.Request.Headers.TryGetValue("Authorization", out var headerVal)
                    ? headerVal.ToString()
                    : null;
                var auth = authenticator.Authenticate(authHeader);
                if (!auth.IsAuthenticated)
                {
                    ctx.HttpContext.Response.Headers["WWW-Authenticate"] = "Bearer";
                    return auth.Failure == AuthorAuthFailure.Missing
                        ? MissingAuthResponse
                        : InvalidAuthResponse;
                }

                var author = auth.Author!;
                ctx.HttpContext.Items["LaraNet.Auth.User"] = author;
                var result = await next(ctx);
                ctx.HttpContext.Response.Headers["X-Author-Id"] = author.IdText;
                return result;
            });
    }

    private static readonly ErrorResponse AlreadyPublishedError = new("Post is already published.");
    private static readonly IResult NotFoundResponse = Results.Text("Not Found", "text/plain; charset=utf-8", statusCode: 404);
    private static readonly IResult ConflictResponse = Results.Json(
        AlreadyPublishedError,
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 409);
    private static readonly IResult MissingAuthResponse = Results.Json(
        new ErrorResponse("Authentication required."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 401);
    private static readonly IResult InvalidAuthResponse = Results.Json(
        new ErrorResponse("Invalid authentication token."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 401);
    private static readonly IResult InvalidJsonResponse = Results.Json(
        new ErrorResponse("Invalid JSON request payload."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 400);
    private static readonly IResult UnsupportedMediaResponse = Results.Json(
        new ErrorResponse("Expected a JSON content type."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 415);
    private static readonly IResult ForbiddenEditResponse = Results.Json(
        new ErrorResponse("Only the post author can edit this draft."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 403);
    private static readonly IResult CannotEditPublishedResponse = Results.Json(
        new ErrorResponse("Published posts cannot be edited."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 409);
    private static readonly IResult InternalErrorResponse = Results.Json(
        new ErrorResponse("Internal Server Error"),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 500);
    private static readonly IResult InvalidNotificationStatusResponse = Results.Json(
        new ErrorResponse("Invalid notification status filter."),
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 400);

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

    private static async Task<IResult> ShowPublished(string slug, PublishingDbContext db, CancellationToken ct)
    {
        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Status == PostStatus.Published && p.Slug == slug)
            .Select(ToPublishedPost)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return post is null
            ? NotFoundResponse
            : Results.Json(post, PublishingJsonContext.Default.PublishedPost);
    }

    private static async Task<IResult> Index(HttpRequest request, PublishingDbContext db, CancellationToken ct)
    {
        var page = int.TryParse(request.Query["page"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPage) && parsedPage > 0
            ? parsedPage
            : 1;
        var rawSize = int.TryParse(request.Query["pageSize"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize)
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

        return Results.Json(result, PublishingJsonContext.Default.PostPage);
    }

    private static async Task<IResult> Publish(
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
        return Results.Json(result.Payload, PublishingJsonContext.Default.PublishPostResponse);
    }

    private static async Task<IResult> ListNotifications(HttpRequest request, PublishingDbContext db, CancellationToken ct)
    {
        var status = request.Query["status"].ToString();
        if (!string.IsNullOrEmpty(status) && !NotificationStatus.IsValid(status))
            return InvalidNotificationStatusResponse;

        var rawLimit = int.TryParse(request.Query["limit"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLimit)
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

        return Results.Json(new NotificationListResponse(items, items.Count), PublishingJsonContext.Default.NotificationListResponse);
    }

    private static async Task<IResult> ShowNotification(string eventId, PublishingDbContext db, CancellationToken ct)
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
            : Results.Json(item, PublishingJsonContext.Default.NotificationRecord);
    }

    private static async Task<IResult> UpdateDraft(string slug, HttpContext context, CancellationToken ct)
    {
        if (!context.Items.TryGetValue("LaraNet.Auth.User", out var userObj) || userObj is not AuthenticatedAuthor author)
        {
            context.Response.Headers["WWW-Authenticate"] = "Bearer";
            return MissingAuthResponse;
        }

        if (!context.Request.HasJsonContentType())
            return context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false
                ? InvalidJsonResponse
                : UnsupportedMediaResponse;

        UpdatePostRequest? payload;
        try
        {
            payload = await JsonSerializer.DeserializeAsync(context.Request.Body, PublishingJsonContext.Default.UpdatePostRequest, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return InvalidJsonResponse;
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            return Results.Json(
                new ErrorResponse("Unable to read request body."),
                PublishingJsonContext.Default.ErrorResponse,
                statusCode: ex.StatusCode);
        }

        if (payload is null)
            return InvalidJsonResponse;
        if (payload.Validate() is { Count: > 0 } errors)
            return Results.Json(new FormErrors(errors), BaselineJsonContext.Default.FormErrors, statusCode: 422);

        var db = context.RequestServices.GetRequiredService<PublishingDbContext>();
        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(ToEditablePost)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (post is null)
            return NotFoundResponse;

        if (post.AuthorId != author.Id)
            return ForbiddenEditResponse;

        if (!string.Equals(post.Status, PostStatus.Draft, StringComparison.Ordinal))
            return CannotEditPublishedResponse;

        var updated = await db.Posts
            .Where(p => p.Id == post.Id && p.AuthorId == author.Id && p.Status == PostStatus.Draft)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Title, payload.Title)
                .SetProperty(p => p.Body, payload.Body), ct)
            .ConfigureAwait(false);

        if (updated == 0)
            return CannotEditPublishedResponse;

        var result = new Post(post.Id, post.Slug, payload.Title, payload.Body, PostStatus.Draft);
        return Results.Json(result, PublishingJsonContext.Default.Post);
    }
}
