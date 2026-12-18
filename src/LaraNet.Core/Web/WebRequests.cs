using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Web;

/// <summary>Content negotiation for web routes, following Laravel's <c>expectsJson()</c>.</summary>
public static class WebRequests
{
    /// <summary>
    /// True when the client wants JSON rather than a page or a redirect: its <c>Accept</c> header asks for JSON
    /// first, or it is an XHR (<c>X-Requested-With: XMLHttpRequest</c>) that accepts anything. An Inertia request
    /// accepts HTML, so it gets redirects, as Inertia expects.
    /// </summary>
    public static bool ExpectsJson(Request request)
    {
        var accept = request.Header("Accept");
        if (IsAjax(request) && (string.IsNullOrWhiteSpace(accept) || accept.Contains("*/*", StringComparison.Ordinal)))
            return true;
        if (string.IsNullOrEmpty(accept))
            return false;
        var first = accept.AsSpan();
        var comma = first.IndexOf(',');
        if (comma >= 0)
            first = first[..comma];
        return first.Contains("/json", StringComparison.OrdinalIgnoreCase) || first.Contains("+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for an XHR or fetch that sets <c>X-Requested-With: XMLHttpRequest</c>.</summary>
    public static bool IsAjax(Request request)
        => string.Equals(request.Header("X-Requested-With"), "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the client's <c>Accept</c> header lists <c>text/html</c>, as browsers' navigations do.</summary>
    public static bool AcceptsHtml(Request request)
        => request.Header("Accept") is { } accept && accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHtml(Response response)
        => response.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);

    internal static string? ErrorMessage(Response response)
        => response.JsonPayload is RequestError error ? error.Error : null;

    internal static Dictionary<string, string[]>? ValidationErrors(Response response)
        => response.JsonPayload is FormErrors errors ? errors.Errors : null;

    /// <summary>
    /// The request's path and query string as the client sent them (still percent-encoded), for redirecting back to it.
    /// The decoded <c>Path</c> would turn <c>%3F</c> into a query and <c>%C3%A9</c> into a non-ASCII header value.
    /// </summary>
    public static string PathAndQuery(Request request)
    {
        if (request.Raw is not { } raw)
            return request.Path;
        if (raw.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } target && target[0] == '/')
            return target;
        return raw.PathBase.ToUriComponent() + raw.Path.ToUriComponent() + raw.QueryString.ToUriComponent();
    }

    /// <summary>
    /// The path and query string the browser requested: <see cref="PathAndQuery"/> behind a trusted proxy's
    /// <c>X-Forwarded-Prefix</c>. This is what a redirect back to the page, or an intended URL, must carry.
    /// </summary>
    public static string BrowserPathAndQuery(Request request)
        => request.TrustedPrefix() is { } prefix ? prefix + PathAndQuery(request) : PathAndQuery(request);

    /// <summary>
    /// Symfony's <c>getPathInfo()</c> with the query string: the target as the client sent it, without the
    /// <c>PathBase</c> that <c>UsePathBase</c> moved out of the path (it is part of <see cref="RequestRootExtensions.BaseUrl"/>,
    /// the root's share). A trusted prefix was never in the target. Signatures cover the root and this.
    /// </summary>
    public static string PathInfoAndQuery(Request request)
    {
        var target = PathAndQuery(request);
        if (request.Raw is { } raw && raw.PathBase.HasValue)
        {
            var pathBase = raw.PathBase.ToUriComponent();
            if (target.StartsWith(pathBase, StringComparison.OrdinalIgnoreCase) && (target.Length == pathBase.Length || target[pathBase.Length] is '/' or '?'))
                return target.Length == pathBase.Length ? "/" : target[pathBase.Length..];
        }
        return target;
    }

    /// <summary>
    /// Sets the scheme and host the browser used, believing forwarded headers only from a trusted proxy (M25: the
    /// <c>TrustProxies</c> middleware, or <see cref="WebOptions.TrustedProxies"/>).
    /// </summary>
    internal static void ResolveOrigin(Request request, WebOptions options, WebRequestState state)
    {
        _ = options;
        state.Scheme = request.Raw is null ? "http" : request.Scheme();
        state.Host = request.Header("Host");
        var trusted = RequestUrlExtensions.TrustedHeadersOf(request);
        if ((trusted & (Http.Middleware.TrustedHeaders.XForwardedHost | Http.Middleware.TrustedHeaders.XForwardedPort)) == 0)
            return;
        if (request.Header("X-Forwarded-Host") is null && request.Header("X-Forwarded-Port") is null)
            return;
        try
        {
            state.Host = request.HttpHost();
        }
        catch (Exceptions.NotFoundHttpException)
        {
            // A malformed forwarded host is ignored here; TrustHosts or the route answers it.
        }
    }
}
