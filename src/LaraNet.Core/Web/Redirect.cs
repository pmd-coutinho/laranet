using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Web;

/// <summary>
/// Redirect responses for web routes. Every target that comes from the request (the <c>Referer</c>, the session's
/// previous or intended URL) must be a local path, so none of them can send the browser to another site.
/// </summary>
public static class Redirect
{
    /// <summary>A 302 to <paramref name="url"/>, which must be local (see <see cref="IsLocalUrl"/>). Use <see cref="Away"/> for another site.</summary>
    public static Response To(string url, int statusCode = 302)
        => IsLocalUrl(url)
            ? Response.Redirect(url, statusCode)
            : throw new ArgumentException($"'{url}' is not a local URL. Use Redirect.Away for an external site.", nameof(url));

    /// <summary>
    /// A 302 to a local path of this application, behind the request's base path (a trusted <c>X-Forwarded-Prefix</c>,
    /// <c>UsePathBase</c>), as Laravel's <c>redirect()-&gt;to()</c> puts the root in front of it.
    /// </summary>
    public static Response To(Request request, string url, int statusCode = 302)
        => IsLocalUrl(url)
            ? Response.Redirect(request.BaseUrl() + url, statusCode)
            : throw new ArgumentException($"'{url}' is not a local URL. Use Redirect.Away for an external site.", nameof(url));

    /// <summary>A redirect to an external URL the application chose. Never pass it a URL from the request.</summary>
    public static Response Away(string absoluteUrl, int statusCode = 302)
        => Uri.TryCreate(absoluteUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? Response.Redirect(uri.AbsoluteUri, statusCode)
            : throw new ArgumentException($"'{absoluteUrl}' is not an absolute http or https URL.", nameof(absoluteUrl));

    /// <summary>A 302 to the named route.</summary>
    public static Response Route(Request request, string name, params (string Name, string? Value)[] values)
        => Response.Redirect(request.Services.GetRequiredService<UrlGenerator>().Route(request, name, values));

    /// <summary>
    /// Back to the previous page: the <c>Referer</c> when it is on this host, otherwise the last page this session
    /// displayed, otherwise <see cref="WebOptions.HomeUrl"/>. Laravel trusts any <c>Referer</c>; this does not.
    /// </summary>
    public static Response Back(Request request, string? fallback = null)
    {
        var target = LocalReferer(request) ?? LocalOrNull(request.IsWeb() ? request.Session().Get(Session.PreviousUrlKey) : null);
        return Response.Redirect(target ?? Behind(request, LocalOrNull(fallback)) ?? Home(request));
    }

    /// <summary>
    /// To the URL a signed-out visitor first asked for (stored when the login redirect happened), then forgets it.
    /// Falls back to <paramref name="fallback"/> or <see cref="WebOptions.HomeUrl"/>.
    /// </summary>
    public static Response Intended(Request request, string? fallback = null)
        => Response.Redirect(LocalOrNull(request.Session().Pull(Session.IntendedUrlKey)) ?? Behind(request, LocalOrNull(fallback)) ?? Home(request));

    /// <summary>Flashes a value for the next request, like Laravel's <c>-&gt;with('status', '...')</c>.</summary>
    public static Response With(this Response response, Request request, string key, string value)
    {
        request.Session().Flash(key, value);
        return response;
    }

    /// <summary>Flashes validation errors (optionally into a named error bag), read on the next page with <c>request.Error(field)</c>.</summary>
    public static Response WithErrors(this Response response, Request request, Dictionary<string, string[]> errors, string bag = "default")
    {
        request.Session().FlashErrors(errors, bag);
        return response;
    }

    /// <summary>Flashes the submitted form (without tokens or passwords), read with <c>request.Old(field)</c>.</summary>
    public static async ValueTask<Response> WithInputAsync(this Response response, Request request)
    {
        if (await FormBinding.TryReadAsync(request).ConfigureAwait(false) is { } form)
            request.Session().FlashInput(FormBinding.OldInput(form, Cookies.WebState(request).Options));
        return response;
    }

    /// <summary>
    /// True for a path on this site: it starts with one <c>/</c>, is not protocol-relative (<c>//host</c>), and has no
    /// backslash, whitespace or control character (browsers read <c>/\host</c> as <c>//host</c>).
    /// </summary>
    public static bool IsLocalUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || url[0] != '/')
            return false;
        if (url.Length > 1 && url[1] is '/' or '\\')
            return false;
        foreach (var c in url)
        {
            if (c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))
                return false;
        }
        return true;
    }

    private static string? LocalOrNull(string? url) => IsLocalUrl(url) ? url : null;

    private static string Home(Request request)
        => Behind(request, request.WebState?.Options.HomeUrl is { } home && IsLocalUrl(home) ? home : "/")!;

    // A path the application chose (a fallback, the home URL) goes behind the request's base path, as Laravel's
    // redirect()->to() puts the root in front of it. A URL taken from the request already has it.
    private static string? Behind(Request request, string? path)
        => path is null ? null : request.BaseUrl() is { Length: > 0 } baseUrl ? baseUrl + path : path;

    // The Referer's path, when its scheme, host and port are the ones the browser used for this request (behind a
    // trusted proxy, its forwarded scheme and host: WebOptions.TrustedProxies).
    private static string? LocalReferer(Request request)
    {
        var scheme = request.Raw is null && request.WebState is null ? null : RequestUrlExtensions.OriginScheme(request);
        var expectedHost = request.WebState is { } state ? state.Host : RequestUrlExtensions.OriginHost(request);
        if (request.Header("Referer") is not { Length: > 0 } referer ||
            !Uri.TryCreate(referer, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            expectedHost is not { Length: > 0 } host ||
            !string.Equals(uri.Authority, host, StringComparison.OrdinalIgnoreCase) ||
            (scheme is not null && !string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase)))
            return null;
        return LocalOrNull(uri.PathAndQuery);
    }
}
