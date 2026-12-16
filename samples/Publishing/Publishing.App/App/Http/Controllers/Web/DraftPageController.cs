using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Publishing.App.App.Http.Requests;
using Publishing.App.App.Http.Views;
using Publishing.App.App.Services;
using Publishing.Data;

namespace Publishing.App.App.Http.Controllers.Web;

/// <summary>
/// The browser UI for drafts (PostgreSQL host). The same request types, policy and current user as the JSON API:
/// forms bind CreateDraftRequest and UpdateDraftRequest, [Can] runs DraftEditPolicy, and [CurrentUser] reads the
/// session user. Failed validation redirects back with errors and old input; denials render HTML error pages.
/// </summary>
public sealed class DraftPageController
{
    /// <summary>The newest published posts (<c>?size=</c> from 1 to 100, 20 by default) and the author's drafts.</summary>
    [Get("/posts")]
    public async Task<Response> Index(Request request, PublishingDbContext db, PublishedPostsCache postsCache, CancellationToken ct)
    {
        var size = int.TryParse(request.Query("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 100 ? n : 20;
        // M13: the published list comes from the cache; publish and edit forget it.
        var published = await postsCache.GetAsync(db, size, ct).ConfigureAwait(false);

        List<DraftRow>? drafts = null;
        if (request.GetUser<AuthenticatedAuthor>() is { } author)
        {
            drafts = await db.Posts.AsNoTracking()
                .Where(p => p.AuthorId == author.Id && p.Status == PostStatus.Draft)
                .OrderBy(p => p.Id)
                .Select(p => new DraftRow(p.Slug, p.Title))
                .ToListAsync(ct).ConfigureAwait(false);
        }
        return Views_Pages_Posts_Index.Render(request, new PostListPage(published, drafts));
    }

    [Get("/posts/create")]
    public Response Create([CurrentUser] AuthenticatedAuthor author, Request request) => Views_Pages_Posts_Create.Render(request);

    [Post("/posts")]
    public async Task<Response> Store(
        [CurrentUser] AuthenticatedAuthor author,
        [FromBody] CreateDraftRequest form,
        Request request,
        PublishingDbContext db,
        UrlGenerator urls,
        CancellationToken ct)
    {
        var entity = new PostEntity
        {
            Slug = form.Slug,
            Title = form.Title,
            Body = form.Body,
            Status = PostStatus.Draft,
            AuthorId = author.Id,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Posts.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(entity).State = EntityState.Detached;
            return await Redirect.Back(request)
                .WithErrors(request, new() { ["slug"] = [ValidationMessages.For(request).Get("unique", "slug")] })
                .WithInputAsync(request).ConfigureAwait(false);
        }

        return Response.Redirect(urls.Route("posts.edit", ("post", entity.Slug))).With(request, "status", request.Trans("messages.status.draft_created"));
    }

    [Get("/posts/{post}/edit")]
    [Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
    public Response Edit(EditablePost post, Request request) => Views_Pages_Posts_Edit.Render(request, post);

    [Put("/posts/{post}")]
    [Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
    public async Task<Response> Update(
        [CurrentUser] AuthenticatedAuthor author,
        [FromBody] UpdateDraftRequest form,
        EditablePost post,
        Request request,
        PublishingDbContext db,
        PublishedPostsCache postsCache,
        CancellationToken ct)
    {
        var updated = await db.Posts
            .Where(p => p.Id == post.Id && p.AuthorId == author.Id && p.Status == PostStatus.Draft)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Title, form.Title).SetProperty(p => p.Body, form.Body), ct)
            .ConfigureAwait(false);
        if (updated == 0)
            return Response.Error(Policies.DraftEditPolicy.AlreadyPublishedReason, 409);

        await postsCache.InvalidateAsync(CancellationToken.None).ConfigureAwait(false);
        return Redirect.Route(request, "posts.edit", ("post", post.Slug)).With(request, "status", request.Trans("messages.status.draft_saved"));
    }

    [Post("/posts/{post}/publish")]
    [Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
    public async Task<Response> Publish(
        EditablePost post,
        Request request,
        PublishingDbContext db,
        IPublishFailureInjector faults,
        NotificationWorkerSignal workerSignal,
        TimeProvider time,
        PublishedPostsCache postsCache,
        CancellationToken ct)
    {
        var result = await PostPublication.PublishAsync(db, post.Slug, faults, time, ct).ConfigureAwait(false);
        if (result.Payload is null)
            return Response.Error(Policies.DraftEditPolicy.AlreadyPublishedReason, 409);

        await postsCache.InvalidateAsync(CancellationToken.None).ConfigureAwait(false);
        workerSignal.Notify();
        return Redirect.Route(request, "posts.index").With(request, "status", request.Trans("messages.status.published", ("title", post.Title)));
    }
}
