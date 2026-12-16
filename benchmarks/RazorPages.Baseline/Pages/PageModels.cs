using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Publishing.Data;

namespace RazorPages.Baseline.Pages;

public sealed record FieldModel(string Name, string Label, string? Value = null, string Type = "text");

public sealed record PublishedPostRow(string Slug, string Title, string Author);

public sealed record DraftRow(string Slug, string Title);

/// <summary>The posts page: published posts and the signed-in author's drafts. Same queries as Publishing.App's DraftPageController.Index.</summary>
public sealed class PostsIndexModel(PublishingDbContext db) : PageModel
{
    public IReadOnlyList<PublishedPostRow> Published { get; private set; } = [];
    public IReadOnlyList<DraftRow>? Drafts { get; private set; }

    public async Task OnGetAsync(string? size, CancellationToken ct)
    {
        var take = DraftPages.PageSize(size);
        Published = await db.Posts.AsNoTracking()
            .Where(p => p.Status == PostStatus.Published)
            .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
            .Take(take)
            .Select(p => new PublishedPostRow(p.Slug, p.Title, p.Author.Name))
            .ToListAsync(ct);

        if (User.Identity?.IsAuthenticated == true)
        {
            var authorId = Authors.Id(User);
            Drafts = await db.Posts.AsNoTracking()
                .Where(p => p.AuthorId == authorId && p.Status == PostStatus.Draft)
                .OrderBy(p => p.Id)
                .Select(p => new DraftRow(p.Slug, p.Title))
                .ToListAsync(ct);
        }
    }
}

[Authorize]
public sealed class EditModel(PublishingDbContext db, IAuthorizationService authorization) : PageModel
{
    public EditablePost Post { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(string slug, CancellationToken ct)
    {
        if (await DraftPages.FindAsync(db, slug, ct) is not { } post)
            return NotFound();
        if (await DraftPages.DenyAsync(authorization, this, post) is { } denied)
            return denied;

        FormFlash.Restore(TempData, ModelState);
        Post = post;
        return Page();
    }
}

[Authorize]
public sealed class UpdateModel(PublishingDbContext db, IAuthorizationService authorization) : PageModel
{
    public async Task<IActionResult> OnPutAsync(string slug, string? title, string? body, CancellationToken ct)
    {
        if (await DraftPages.FindAsync(db, slug, ct) is not { } post)
            return NotFound();
        if (await DraftPages.DenyAsync(authorization, this, post) is { } denied)
            return denied;

        if (new UpdatePostRequest(title!, body!).Validate() is { } errors)
        {
            FormFlash.Save(TempData, errors, ("title", title ?? ""), ("body", body ?? ""));
            return RedirectToPage("/Posts/Edit", new { slug });
        }

        var authorId = Authors.Id(User);
        var updated = await db.Posts
            .Where(p => p.Id == post.Id && p.AuthorId == authorId && p.Status == PostStatus.Draft)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Title, title!).SetProperty(p => p.Body, body!), ct);
        if (updated == 0)
            return DraftPages.Error(HttpContext, 409, DraftEditRequirement.AlreadyPublishedReason);

        TempData["status"] = "Draft saved.";
        return RedirectToPage("/Posts/Edit", new { slug = post.Slug });
    }
}

[Authorize]
public sealed class PublishModel(PublishingDbContext db, IAuthorizationService authorization) : PageModel
{
    public async Task<IActionResult> OnPostAsync(string slug, IPublishFailureInjector faults, TimeProvider time, CancellationToken ct)
    {
        if (await DraftPages.FindAsync(db, slug, ct) is not { } post)
            return NotFound();
        if (await DraftPages.DenyAsync(authorization, this, post) is { } denied)
            return denied;

        var result = await PostPublication.PublishAsync(db, post.Slug, faults, time, ct);
        if (result.Payload is null)
            return DraftPages.Error(HttpContext, 409, DraftEditRequirement.AlreadyPublishedReason);

        TempData["status"] = $"Published \"{post.Title}\".";
        return RedirectToPage("/Posts/Index");
    }
}

public sealed class LoginModel : PageModel
{
    public void OnGet() => FormFlash.Restore(TempData, ModelState);

    // The rules of Publishing.App's LoginRequest; a failure redirects back with the errors and the email, as LaraNet does.
    public async Task<IActionResult> OnPostAsync(string? email, string? password, string? returnUrl)
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(email))
            (errors ??= new())["email"] = ["The email field is required."];
        else if (email.Length > 254 || !email.Contains('@'))
            (errors ??= new())["email"] = ["The email field must be a valid email address."];
        if (string.IsNullOrEmpty(password))
            (errors ??= new())["password"] = ["The password field is required."];

        if (errors is null && Authors.Attempt(email!, password!) is { } author)
        {
            await HttpContext.SignInAsync(Authors.Principal(author));
            TempData["status"] = $"Welcome back, {author.Name}.";
            return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/posts");
        }

        FormFlash.Save(TempData, errors ?? new() { ["email"] = ["These credentials do not match our records."] }, ("email", email ?? ""));
        return RedirectToPage("/Login", new { returnUrl });
    }
}

public sealed class LogoutModel : PageModel
{
    public async Task<IActionResult> OnPostAsync()
    {
        await HttpContext.SignOutAsync();
        TempData["status"] = "You have been signed out.";
        return Redirect("/");
    }
}

/// <summary>Every status code page. The message comes from the handler that failed, as with LaraNet's Response.Error.</summary>
[IgnoreAntiforgeryToken]
public sealed class ErrorModel : PageModel
{
    [BindProperty(SupportsGet = true)]
    public int Code { get; set; }

    public string Title => Code switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        419 => "Page Expired",
        422 => "Unprocessable Content",
        429 => "Too Many Requests",
        503 => "Service Unavailable",
        >= 500 => "Server Error",
        _ => "Error"
    };

    public string Message => Code >= 500
        ? "Something went wrong on our side."
        : HttpContext.Items[DraftPages.MessageKey] as string ?? Code switch
        {
            401 => "Please sign in to continue.",
            403 => "You are not allowed to do that.",
            404 => "The page you are looking for could not be found.",
            413 => "The submitted data is too large.",
            419 => "The page expired. Go back, reload it and try again.",
            _ => "The request could not be completed."
        };
}

/// <summary>Draft lookups and denials shared by the draft pages.</summary>
internal static class DraftPages
{
    public const string MessageKey = "error.message";

    /// <summary>The list size: 1 to 100, 20 when absent or invalid (Publishing.App's DraftPageController.Index).</summary>
    public static int PageSize(string? size)
        => int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 100 ? n : 20;

    /// <summary>The fields a draft edit needs, by slug, in one untracked query (Publishing.App's EditablePostRouteModelBinder).</summary>
    public static Task<EditablePost?> FindAsync(PublishingDbContext db, string slug, CancellationToken ct)
        => db.Posts.AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(p => new EditablePost(p.Id, p.Slug, p.Title, p.Body, p.Status, p.AuthorId))
            .FirstOrDefaultAsync(ct);

    public static async Task<IActionResult?> DenyAsync(IAuthorizationService authorization, PageModel page, EditablePost post)
    {
        var result = await authorization.AuthorizeAsync(page.User, post, PostAbilities.EditDraft);
        if (result.Succeeded)
            return null;
        var reason = result.Failure?.FailureReasons.FirstOrDefault()?.Message ?? DraftEditRequirement.NotOwnerReason;
        return Error(page.HttpContext, reason == DraftEditRequirement.AlreadyPublishedReason ? 409 : 403, reason);
    }

    public static IActionResult Error(HttpContext context, int statusCode, string message)
    {
        context.Items[MessageKey] = message;
        return new StatusCodeResult(statusCode);
    }
}

/// <summary>
/// Post/redirect/get for a failed form: the errors and the submitted values go into TempData, and the next GET puts them
/// into ModelState, where the field partials read them (LaraNet's withErrors and withInput, then @error and old()).
/// </summary>
internal static class FormFlash
{
    private const string ErrorsKey = "form.errors";
    private const string OldKey = "form.old";

    public static void Save(ITempDataDictionary tempData, Dictionary<string, string[]> errors, params (string Name, string Value)[] old)
    {
        var flatErrors = new string[errors.Count * 2];
        var i = 0;
        foreach (var (field, messages) in errors)
        {
            flatErrors[i++] = field;
            flatErrors[i++] = messages[0];
        }
        var flatOld = new string[old.Length * 2];
        i = 0;
        foreach (var (name, value) in old)
        {
            flatOld[i++] = name;
            flatOld[i++] = value;
        }
        tempData[ErrorsKey] = flatErrors;
        tempData[OldKey] = flatOld;
    }

    public static void Restore(ITempDataDictionary tempData, ModelStateDictionary modelState)
    {
        if (tempData[OldKey] is string[] old)
        {
            for (var i = 0; i + 1 < old.Length; i += 2)
                modelState.SetModelValue(old[i], old[i + 1], old[i + 1]);
        }
        if (tempData[ErrorsKey] is string[] errors)
        {
            for (var i = 0; i + 1 < errors.Length; i += 2)
                modelState.AddModelError(errors[i], errors[i + 1]);
        }
    }
}
