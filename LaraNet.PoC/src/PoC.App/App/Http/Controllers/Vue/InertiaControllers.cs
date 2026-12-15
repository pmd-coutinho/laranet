using System.Globalization;
using System.Security.Cryptography;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PoC.App.App.Http.InertiaPages;
using PoC.App.App.Http.Requests;
using PoC.App.App.Http.Views;
using PoC.App.App.Services;
using PoC.Data;

namespace PoC.App.App.Http.Controllers.Vue;

// M11: the Inertia (Vue 3) version of the publishing app's browser UI, under /inertia. The same forms, request
// types, policy, session user and database as the Blade pages; the pages are Vue components that get their props
// from these actions. Redirects go to the /inertia routes; flash messages are Inertia flash data.

/// <summary>The home page and the streamed upload.</summary>
public sealed class InertiaHomeController
{
    [Get("/inertia")]
    public ValueTask<Response> Index(Request request, UrlGenerator urls)
        => Inertia.Render(request, new HomePage { Framework = "LaraNet", HasPosts = urls.Has("inertia.posts.index") });

    [Get("/inertia/uploads")]
    public ValueTask<Response> CreateUpload(Request request, WebOptions options)
        => Inertia.Render(request, new UploadsCreatePage { MaxUploadBytes = options.MaxFileBytes });

    /// <summary>Reads the multipart body within the web limits (413 past them) and reports the file without keeping it.</summary>
    [Post("/inertia/uploads")]
    public async Task<Response> StoreUpload(Request request, TimeProvider time)
    {
        var read = await FormBinding.ReadAsync(request).ConfigureAwait(false);
        if (read.Error is { } error)
            return error;

        if (read.Form!.Files.GetFile("attachment") is not { Length: > 0 } file)
        {
            return await Redirect.Back(request)
                .WithErrors(request, new() { ["attachment"] = ["Choose a file to upload."] })
                .WithInputAsync(request).ConfigureAwait(false);
        }

        string sha256;
        await using (var stream = file.OpenReadStream())
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, request.Aborted).ConfigureAwait(false));

        return await Inertia.Render(request, new UploadsShowPage
        {
            File = new UploadedFilePage(file.FileName, file.Length, sha256, read.Form["note"].ToString(), time.GetUtcNow())
        }).ConfigureAwait(false);
    }
}

/// <summary>Cookie sign-in and sign-out for the Vue pages.</summary>
public sealed class InertiaSessionController
{
    private static readonly Dictionary<string, string[]> BadCredentials = new()
    {
        ["email"] = ["These credentials do not match our records."]
    };

    [Get("/inertia/login")]
    public ValueTask<Response> Create(Request request)
        => Inertia.Render(request, new LoginPage { DemoPassword = SessionAuthors.DemoPassword });

    // A failed Validate() never reaches here: the Inertia middleware redirects back with the errors and the email.
    [Post("/inertia/login")]
    public async Task<Response> Store([FromBody] LoginRequest form, Request request, UrlGenerator urls)
    {
        if (SessionAuthors.Attempt(form.Email, form.Password) is not { } author)
            return await Redirect.Back(request).WithErrors(request, BadCredentials).WithInputAsync(request).ConfigureAwait(false);

        request.Login(author, author.IdText);
        var home = urls.Has("inertia.posts.index") ? urls.Route("inertia.posts.index") : urls.Route("inertia.home");
        return Redirect.Intended(request, home).InertiaFlash(request, "status", $"Welcome back, {author.Name}.");
    }

    /// <summary>
    /// Signs out and clears the browser's encrypted history (<c>clearHistory</c>: the client drops its history key), so
    /// Back cannot show the editor's draft to the next person at this browser. Laravel's docs pair encryptHistory with
    /// <c>Inertia::clearHistory()</c> on logout.
    /// </summary>
    [Post("/inertia/logout")]
    public Response Destroy(Request request)
    {
        request.Logout();
        Inertia.ClearHistory(request);
        return Redirect.To("/inertia").InertiaFlash(request, "status", "You have been signed out.");
    }
}

/// <summary>Drafts and published posts (PostgreSQL host).</summary>
public sealed class InertiaPostController
{
    private const int PageSize = 10;

    /// <summary>
    /// Published posts ten at a time (<c>?page=</c>; the client merges each page into the list), the author's drafts
    /// as a deferred prop, the authors once per visit history, and counts the page polls.
    /// </summary>
    [Get("/inertia/posts")]
    public ValueTask<Response> Index(Request request, PublishingDbContext db, TimeProvider time)
    {
        var page = int.TryParse(request.Query("page"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 ? n : 1;
        var author = request.GetUser<AuthenticatedAuthor>();
        return Inertia.Render(request, new PostsIndexPage
        {
            Published = Inertia.Scroll(async () =>
            {
                var rows = await db.Posts.AsNoTracking()
                    .Where(p => p.Status == PostStatus.Published)
                    .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
                    .Skip((page - 1) * PageSize).Take(PageSize + 1)
                    .Select(p => new PublishedPostRow(p.Slug, p.Title, p.Author.Name))
                    .ToListAsync(request.Aborted).ConfigureAwait(false);
                return new ScrollPage<PublishedPostRow>(rows.Take(PageSize).ToList(), page, rows.Count > PageSize);
            }),
            Drafts = Inertia.Defer<IReadOnlyList<DraftRow>?>(async ct =>
            {
                if (author is null)
                    return null;
                return await db.Posts.AsNoTracking()
                    .Where(p => p.AuthorId == author.Id && p.Status == PostStatus.Draft)
                    .OrderBy(p => p.Id)
                    .Select(p => new DraftRow(p.Slug, p.Title))
                    .ToListAsync(ct).ConfigureAwait(false);
            }),
            Authors = Inertia.Once<IReadOnlyList<AuthorRow>>(static () =>
                PostDatabaseInitializer.CanonicalSeedAuthors.Select(static a => new AuthorRow(a.Id, a.Name)).ToList()),
            Stats = Inertia.Lazy(async ct => new PostStats(
                await db.Posts.CountAsync(p => p.Status == PostStatus.Published, ct).ConfigureAwait(false),
                await db.Posts.CountAsync(p => p.Status == PostStatus.Draft, ct).ConfigureAwait(false),
                time.GetUtcNow())),
        });
    }

    [Get("/inertia/posts/create")]
    public ValueTask<Response> Create([CurrentUser] AuthenticatedAuthor author, Request request)
        => Inertia.Render(request, new PostsCreatePage { MaxTitleLength = 200 });

    /// <summary>Creates a draft. A precognitive request (live validation) stops after validation with 204.</summary>
    [Post("/inertia/posts")]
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

        return Response.Redirect(urls.Route("inertia.posts.edit", ("post", entity.Slug))).InertiaFlash(request, "status", "Draft created.");
    }

    /// <summary>The editor. Its browser history entries are encrypted; sign-out clears the history key (see Destroy), so Back cannot show the draft afterwards.</summary>
    [Get("/inertia/posts/{post}/edit")]
    [Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
    public ValueTask<Response> Edit(EditablePost post, Request request)
    {
        Inertia.EncryptHistory(request);
        return Inertia.Render(request, new PostsEditPage
        {
            Post = new EditableDraft(post.Slug, post.Title, post.Body),
            CanPublish = post.Status == PostStatus.Draft,
        });
    }

    [Put("/inertia/posts/{post}")]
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

        return Redirect.Route(request, "inertia.posts.edit", ("post", post.Slug)).InertiaFlash(request, "status", "Draft saved.");
    }

    /// <summary>Publishes the draft.</summary>
    [Post("/inertia/posts/{post}/publish")]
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
        return Redirect.Route(request, "inertia.posts.index").InertiaFlash(request, "status", $"Published \"{post.Title}\".");
    }
}

/// <summary>The Vue error page for the /inertia routes: the same titles and messages as the Blade error page.</summary>
public static class InertiaErrors
{
    public static InertiaErrorPage? Render(int statusCode, Request request, string? message)
    {
        var page = ErrorPage.For(statusCode, message);
        var props = new InertiaProps();
        props.Merge(new ErrorPageProps { Status = statusCode, Title = page.Title, Message = page.Message });
        return new InertiaErrorPage("Error", props);
    }
}
