using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PoC.App.App.Http.Requests;
using PoC.App.App.Http.Views;
using PoC.Data;

namespace PoC.App.App.Http.Controllers.Web;

/// <summary>
/// The browser UI for drafts (PostgreSQL host). The same request types, policy and current user as the JSON API:
/// forms bind CreateDraftRequest and UpdateDraftRequest, [Can] runs DraftEditPolicy, and [CurrentUser] reads the
/// session user. Failed validation redirects back with errors and old input; denials render HTML error pages.
/// </summary>
public sealed class DraftPageController
{
    [Get("/posts")]
    public async Task<Response> Index(Request request, PublishingDbContext db, CancellationToken ct)
    {
        var html = new StringBuilder("<h2>Published</h2><ul class=\"published\">");
        var published = await db.Posts.AsNoTracking()
            .Where(p => p.Status == PostStatus.Published)
            .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
            .Take(20)
            .Select(p => new { p.Slug, p.Title, Author = p.Author.Name })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var post in published)
            html.Append("<li>").Append(Html.Encode(post.Title)).Append(" by ").Append(Html.Encode(post.Author)).Append("</li>");
        html.Append("</ul>");

        if (request.GetUser<AuthenticatedAuthor>() is { } author)
        {
            html.Append("<h2>Your drafts</h2><ul class=\"drafts\">");
            var drafts = await db.Posts.AsNoTracking()
                .Where(p => p.AuthorId == author.Id && p.Status == PostStatus.Draft)
                .OrderBy(p => p.Id)
                .Select(p => new { p.Slug, p.Title })
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var draft in drafts)
            {
                html.Append("<li><a href=\"/posts/").Append(Html.Encode(Uri.EscapeDataString(draft.Slug))).Append("/edit\">")
                    .Append(Html.Encode(draft.Title)).Append("</a></li>");
            }
            html.Append("</ul>");
        }
        return Pages.Layout(request, "Posts", html.ToString());
    }

    [Get("/posts/create")]
    public Response Create([CurrentUser] AuthenticatedAuthor author, Request request)
        => Pages.Layout(request, "New draft",
            "<form method=\"post\" action=\"/posts\">" + Html.CsrfField(request) +
            Pages.Field(request, "slug", "Slug", null) +
            Pages.Field(request, "title", "Title", null) +
            Pages.TextArea(request, "body", "Body", null) +
            "<button type=\"submit\">Create draft</button></form>");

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
                .WithErrors(request, new() { ["slug"] = ["That slug is already taken."] })
                .WithInputAsync(request).ConfigureAwait(false);
        }

        return Response.Redirect(urls.Route("posts.edit", ("post", entity.Slug))).With(request, "status", "Draft created.");
    }

    [Get("/posts/{post}/edit")]
    [Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
    public Response Edit(EditablePost post, Request request, UrlGenerator urls)
        => Pages.Layout(request, "Edit draft",
            $"<form method=\"post\" action=\"{Html.Encode(urls.Route("posts.update", ("post", post.Slug)))}\">" +
            Html.CsrfField(request) + Html.MethodField("PUT") +
            Pages.Field(request, "title", "Title", post.Title) +
            Pages.TextArea(request, "body", "Body", post.Body) +
            "<button type=\"submit\">Save draft</button></form>" +
            $"<form method=\"post\" action=\"{Html.Encode(urls.Route("posts.publish", ("post", post.Slug)))}\">" +
            Html.CsrfField(request) + "<button type=\"submit\">Publish</button></form>");

    [Put("/posts/{post}")]
    [Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
    public async Task<Response> Update(
        [CurrentUser] AuthenticatedAuthor author,
        [FromBody] UpdateDraftRequest form,
        EditablePost post,
        Request request,
        PublishingDbContext db,
        CancellationToken ct)
    {
        var updated = await db.Posts
            .Where(p => p.Id == post.Id && p.AuthorId == author.Id && p.Status == PostStatus.Draft)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Title, form.Title).SetProperty(p => p.Body, form.Body), ct)
            .ConfigureAwait(false);
        if (updated == 0)
            return Response.Error(Policies.DraftEditPolicy.AlreadyPublishedReason, 409);

        return Redirect.Route(request, "posts.edit", ("post", post.Slug)).With(request, "status", "Draft saved.");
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
        CancellationToken ct)
    {
        var result = await PostPublication.PublishAsync(db, post.Slug, faults, time, ct).ConfigureAwait(false);
        if (result.Payload is null)
            return Response.Error(Policies.DraftEditPolicy.AlreadyPublishedReason, 409);

        workerSignal.Notify();
        return Redirect.Route(request, "posts.index").With(request, "status", $"Published \"{post.Title}\".");
    }
}
