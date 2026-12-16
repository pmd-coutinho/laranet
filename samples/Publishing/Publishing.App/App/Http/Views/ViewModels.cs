using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Web;

namespace Publishing.App.App.Http.Views;

/// <summary>The posts page: published posts, and the signed-in author's drafts (null for a guest).</summary>
public sealed record PostListPage(IReadOnlyList<PublishedPostRow> Published, IReadOnlyList<DraftRow>? Drafts);

public sealed record PublishedPostRow(string Slug, string Title, string Author);

public sealed record DraftRow(string Slug, string Title);

/// <summary>What the upload page reports about a received file. The file itself is not kept.</summary>
public sealed record UploadedFilePage(string Name, long Size, string Sha256, string Note, DateTimeOffset ReceivedAt);

/// <summary>The HTML error pages of the web group, rendered by <c>Views/errors/error.blade.html</c>.</summary>
public sealed class ViewErrorPages : IHtmlErrorPages
{
    public Response Render(int statusCode, Request request, string? message)
    {
        // M14: a 419 from the CSRF check and a 404 for an unmatched URL happen before SetLocale runs (or outside the
        // web group): negotiate the locale here, so every error page is in the visitor's language. A locale already
        // set (by SetLocale or by the controller itself) is kept.
        if (!request.HasLocale() && request.Services?.GetService(typeof(SetLocale)) is SetLocale locale)
            request.SetLocale(locale.Resolve(request));
        return Publishing.App.Views_Errors_Error.Render(request, ErrorPage.For(statusCode, message), statusCode);
    }
}
