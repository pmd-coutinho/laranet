using System.Text.Encodings.Web;
using LaraNet.Core.Http;

namespace LaraNet.Core.Web;

/// <summary>Small HTML helpers for pages built from strings, until the M10 view engine replaces them.</summary>
public static class Html
{
    /// <summary>HTML-encodes text for an element body or a quoted attribute value.</summary>
    public static string Encode(string? value) => value is null ? string.Empty : HtmlEncoder.Default.Encode(value);

    /// <summary>
    /// Laravel's <c>e()</c>: <c>htmlspecialchars($value, ENT_QUOTES | ENT_SUBSTITUTE, 'UTF-8', true)</c>. Encodes
    /// <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>, <c>"</c> and <c>'</c> (as <c>&amp;#039;</c>) and nothing else, as
    /// <c>{{ }}</c> writes text; a lone surrogate becomes U+FFFD when the text is written as UTF-8.
    /// </summary>
    public static string E(string? value) => value is null ? string.Empty : Views.HtmlWriter.Encode(value);

    /// <summary>The hidden <c>_token</c> field every form on a web route needs (Blade's <c>@csrf</c>).</summary>
    public static string CsrfField(Request request)
        => $"<input type=\"hidden\" name=\"{VerifyCsrfToken.FieldName}\" value=\"{Encode(request.Session().Token)}\">";

    /// <summary>The hidden <c>_method</c> field that turns a form POST into PUT, PATCH or DELETE (Blade's <c>@method</c>).</summary>
    public static string MethodField(string method)
        => method.ToUpperInvariant() is "PUT" or "PATCH" or "DELETE"
            ? $"<input type=\"hidden\" name=\"_method\" value=\"{method.ToUpperInvariant()}\">"
            : throw new ArgumentException("Only PUT, PATCH and DELETE can be spoofed.", nameof(method));
}

/// <summary>The HTML error pages web routes show. Register your own to replace the defaults.</summary>
public interface IHtmlErrorPages
{
    /// <summary>
    /// The page for <paramref name="statusCode"/>. <paramref name="message"/> is the framework's error text, when there is one.
    /// It may contain request data, such as the path in a 405 message: HTML-encode it before writing it into a page.
    /// </summary>
    Response Render(int statusCode, Request request, string? message);
}

/// <summary>
/// Error pages that may wait for I/O while rendering (M11: Inertia error pages, which can call the SSR server or await
/// shared props). The web group awaits <see cref="RenderAsync"/> instead of blocking a thread on <see cref="IHtmlErrorPages.Render"/>.
/// </summary>
public interface IAsyncHtmlErrorPages : IHtmlErrorPages
{
    /// <summary>The page for <paramref name="statusCode"/>, rendered without blocking.</summary>
    ValueTask<Response> RenderAsync(int statusCode, Request request, string? message);
}

/// <summary>Helpers for <see cref="IHtmlErrorPages"/>.</summary>
public static class HtmlErrorPagesExtensions
{
    /// <summary>Renders through <see cref="IAsyncHtmlErrorPages.RenderAsync"/> when the pages support it, otherwise <see cref="IHtmlErrorPages.Render"/>.</summary>
    public static ValueTask<Response> RenderPageAsync(this IHtmlErrorPages pages, int statusCode, Request request, string? message)
        => pages is IAsyncHtmlErrorPages async ? async.RenderAsync(statusCode, request, message) : new(pages.Render(statusCode, request, message));
}

/// <summary>Plain, self-contained error pages, like Laravel's defaults. The message is HTML-encoded.</summary>
public sealed class DefaultHtmlErrorPages : IHtmlErrorPages
{
    public Response Render(int statusCode, Request request, string? message)
    {
        // M24: a compiled errors/{status} (or errors/4xx, errors/5xx) view replaces the built-in page.
        if (Exceptions.ErrorViews.Create(ErrorPage.For(statusCode, message)) is { } view)
            return request.View(view, statusCode);
        var title = Title(statusCode);
        // A 500 never shows the exception; the reason for a 403 or 409 is the application's own text.
        var detail = statusCode >= 500 ? "Something went wrong on our side." : message ?? Detail(statusCode);
        return Response.Html(
            $"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{statusCode} {Html.Encode(title)}</title></head>" +
            $"<body><main><h1>{statusCode} | {Html.Encode(title)}</h1><p>{Html.Encode(detail)}</p><p><a href=\"/\">Home</a></p></main></body></html>",
            statusCode);
    }

    internal static string Title(int statusCode) => statusCode switch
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

    internal static string Detail(int statusCode) => statusCode switch
    {
        401 => "Please sign in to continue.",
        403 => "You are not allowed to do that.",
        404 => "The page you are looking for could not be found.",
        413 => "The submitted data is too large.",
        419 => "The page expired. Go back, reload it and try again.",
        _ => "The request could not be completed."
    };
}
