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

    /// <summary>Sets the scheme and host the browser used, believing forwarded headers only from a trusted proxy.</summary>
    internal static void ResolveOrigin(Request request, WebOptions options, WebRequestState state)
    {
        state.Scheme = request.Raw?.Scheme ?? "http";
        state.Host = request.Header("Host");
        if (options.TrustedProxies.Count == 0 || request.Raw?.HttpContext.Connection.RemoteIpAddress is not { } remote)
            return;
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        var trusted = false;
        foreach (var network in options.TrustedProxies)
        {
            if (network.Contains(remote))
            {
                trusted = true;
                break;
            }
        }
        if (!trusted)
            return;

        if (Rightmost(request.Header("X-Forwarded-Proto")) is { } proto &&
            (proto.Equals("https", StringComparison.OrdinalIgnoreCase) || proto.Equals("http", StringComparison.OrdinalIgnoreCase)))
            state.Scheme = proto.ToLowerInvariant();
        if (Rightmost(request.Header("X-Forwarded-Host")) is { } host && IsPlainHost(host))
            state.Host = host;
    }

    private static string? Rightmost(string? header)
    {
        if (string.IsNullOrEmpty(header))
            return null;
        var comma = header.LastIndexOf(',');
        var value = (comma >= 0 ? header[(comma + 1)..] : header).Trim();
        return value.Length == 0 ? null : value;
    }

    // host[:port] or [v6]:port: no path, user info, whitespace or controls.
    private static bool IsPlainHost(string host)
    {
        foreach (var c in host)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']' or '_'))
                return false;
        }
        return true;
    }
}
