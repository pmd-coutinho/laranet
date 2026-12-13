using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using PoC.Data;

// Keep the LINQ, projection and transaction boundaries aligned with DirectPublishingController.
// These handlers depend only on ASP.NET Core, EF Core and the shared PoC.Data contracts.
internal static class PublishingEndpoints
{
    public static void MapPublishingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/published-posts/{slug}", ShowPublished);
        app.MapGet("/api/v1/posts", Index);
        app.MapPost("/api/v1/posts/{slug}/publish", Publish);
    }

    private static readonly ErrorResponse AlreadyPublishedError = new("Post is already published.");
    private static readonly IResult NotFoundResponse = Results.Text("Not Found", "text/plain; charset=utf-8", statusCode: 404);
    private static readonly IResult ConflictResponse = Results.Json(
        AlreadyPublishedError,
        PublishingJsonContext.Default.ErrorResponse,
        statusCode: 409);

    private static readonly Expression<Func<PostEntity, bool>> IsPublished =
        static p => p.Status == PostStatus.Published;

    private static readonly Expression<Func<PostEntity, Post>> ToPost =
        static p => new Post(p.Id, p.Slug, p.Title, p.Body, p.Status);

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
        CancellationToken ct)
    {
        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(ToPost)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (post is null)
            return NotFoundResponse;

        if (post.Status == PostStatus.Published)
            return ConflictResponse;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var updated = await db.Posts
                .Where(p => p.Id == post.Id && p.Status == PostStatus.Draft)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, PostStatus.Published)
                    .SetProperty(p => p.PublishedAtUtc, now), ct)
                .ConfigureAwait(false);

            if (updated == 0)
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                return ConflictResponse;
            }

            faults.AfterPostUpdated(post.Id, post.Slug);

            var evt = new PostEventEntity
            {
                PostId = post.Id,
                EventType = PostEventTypes.Published,
                OccurredAtUtc = now
            };
            db.PostEvents.Add(evt);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            faults.AfterEventInserted(post.Id, post.Slug);

            await tx.CommitAsync(ct).ConfigureAwait(false);

            var payload = new PublishPostResponse(
                post with { Status = PostStatus.Published },
                new PublishedEvent(evt.Id, evt.PostId, evt.EventType, evt.OccurredAtUtc));

            return Results.Json(payload, PublishingJsonContext.Default.PublishPostResponse);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original failure (e.g., cancellation or broken connection).
            }
            finally
            {
                db.ChangeTracker.Clear();
            }

            throw;
        }
    }
}
