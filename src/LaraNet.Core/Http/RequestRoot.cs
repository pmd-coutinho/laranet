using LaraNet.Core.Http.Middleware;

namespace LaraNet.Core.Http;

/// <summary>
/// M25: the request's one root, as Laravel's <c>Request::root()</c> and <c>UrlGenerator::root()</c> have it: scheme,
/// host, port and base path. Routes, redirects, signed URLs (signing and checking), pagination and asset tags all start
/// from it, so a URL generated behind a path prefix is the one the browser can follow and the one a signature covers.
/// </summary>
public static class RequestRootExtensions
{
    private const int MaxPrefixLength = 2048;

    /// <summary>
    /// <c>$request-&gt;getBaseUrl()</c>: the path in front of the application, without a trailing slash, or empty. It is
    /// the <c>X-Forwarded-Prefix</c> of a trusted proxy (when <see cref="TrustedHeaders.XForwardedPrefix"/> is trusted and the
    /// first value is a valid path, see <see cref="TrustedPrefix"/>) followed by the <c>PathBase</c> that
    /// <c>UsePathBase</c> set. It is added to generated URLs and never to routing: a route matches the path the
    /// application receives, whatever the proxy had in front of it.
    /// </summary>
    public static string BaseUrl(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var prefix = TrustedPrefix(request);
        var pathBase = request.Raw is { } raw && raw.PathBase.HasValue ? raw.PathBase.ToUriComponent().TrimEnd('/') : string.Empty;
        return prefix is null ? pathBase : prefix + pathBase;
    }

    /// <summary><c>$request-&gt;root()</c>: <see cref="RequestUrlExtensions.SchemeAndHttpHost"/> and <see cref="BaseUrl"/>, without a trailing slash.</summary>
    public static string Root(this Request request) => request.SchemeAndHttpHost() + request.BaseUrl();

    /// <summary>
    /// The <c>X-Forwarded-Prefix</c> to believe for this request, or null. The connection must come from a trusted proxy
    /// that is trusted for this header. As Laravel 12's <c>TrustProxies::normalizeForwardedPrefix</c> does, every
    /// comma-separated value is checked (<see cref="IsLaravelPath"/>) and one bad value drops the whole header; then, as
    /// Symfony does, only the first value is read, and it must also pass <see cref="ParsePrefix"/>.
    /// </summary>
    public static string? TrustedPrefix(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if ((RequestUrlExtensions.TrustedHeadersOf(request) & TrustedHeaders.XForwardedPrefix) == 0 ||
            request.Header("X-Forwarded-Prefix") is not { Length: > 0 } header)
            return null;
        string? first = null;
        var index = 0;
        foreach (var part in header.Split(','))
        {
            var value = part.Trim();
            if (value.Length > 0 && value[0] != '/')
                value = "/" + value;
            if (!IsLaravelPath(value))
                return null;
            if (index++ == 0)
                first = value;
        }
        return ParsePrefix(first);
    }

    /// <summary>
    /// Laravel's check of each value: <c>#^(/[A-Za-z0-9\-._~%!$&amp;*+;=:@]+)*/?$#D</c>. Empty, <c>/</c> and
    /// <c>/a/b/</c> pass; <c>/a//</c>, <c>//a</c>, quotes, parentheses, <c>?</c>, <c>#</c>, <c>\</c>, spaces and
    /// non-ASCII characters do not.
    /// </summary>
    internal static bool IsLaravelPath(string value)
    {
        var text = value.Length > 0 && value[^1] == '/' ? value.AsSpan(0, value.Length - 1) : value.AsSpan();
        if (text.IsEmpty)
            return true;
        if (text[0] != '/')
            return false;
        foreach (var c in text)
        {
            if (c != '/' && !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '%' or '!' or '$' or '&' or '*' or '+' or ';' or '=' or ':' or '@'))
                return false;
        }
        return Segments(text);
    }

    private static bool Segments(ReadOnlySpan<char> text)
    {
        // Every "/" starts a segment of at least one character: no "//" and no trailing "/" once the last one is removed.
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && (i + 1 >= text.Length || text[i + 1] == '/'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The first value as a path to believe: <see cref="IsLaravelPath"/>, and also no dot segment (a literal one, or
    /// <c>%2e</c> in any case), no malformed <c>%</c> escape, no encoded <c>/</c> or <c>\</c> or control byte, and at most
    /// 2,048 characters. One trailing <c>/</c> is dropped, so <c>/app/</c> is <c>/app</c>. Anything else, and <c>/</c>
    /// alone, is no prefix (null): the header is ignored.
    /// </summary>
    internal static string? ParsePrefix(string? value)
    {
        if (value is null)
            return null;
        // Symfony adds a missing leading slash ("app" is "/app").
        var text = value.Trim();
        if (text.Length > 0 && text[0] != '/')
            text = "/" + text;
        if (!IsLaravelPath(text))
            return null;
        if (text.Length > 0 && text[^1] == '/')
            text = text[..^1];
        if (text.Length == 0 || text.Length > MaxPrefixLength)
            return null;
        var segmentStart = 1;
        for (var i = 1; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != '/')
                continue;
            if (!IsSafeSegment(text.AsSpan(segmentStart, i - segmentStart)))
                return null;
            segmentStart = i + 1;
        }
        return text;
    }

    private static bool IsSafeSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty)
            return false;
        // The segment as a URL parser decodes it, to see whether it is "." or "..".
        Span<char> decoded = stackalloc char[segment.Length];
        var length = 0;
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '%')
            {
                if (i + 2 >= segment.Length || !char.IsAsciiHexDigit(segment[i + 1]) || !char.IsAsciiHexDigit(segment[i + 2]))
                    return false;
                var octet = (byte)Convert.ToInt32(segment.Slice(i + 1, 2).ToString(), 16);
                // An encoded slash, backslash or control byte would hide a separator or break a header.
                if (octet is (byte)'/' or (byte)'\\' || octet < 0x20 || octet == 0x7F)
                    return false;
                decoded[length++] = (char)octet;
                i += 2;
            }
            else if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' or '!' or '$' or '&' or '*' or '+' or ';' or '=' or ':' or '@')
            {
                decoded[length++] = c;
            }
            else
            {
                return false;
            }
        }
        return !(decoded[..length].SequenceEqual(".") || decoded[..length].SequenceEqual(".."));
    }
}
