using System.Text;
using LaraNet.Core.Http;
using LaraNet.Core.Web;

namespace LaraNet.Core.Inertia;

/// <summary>
/// What the Inertia middleware sets up for one request: the version, the shared props, the root view and the
/// per-request switches. Laravel keeps these on the <c>ResponseFactory</c> singleton for the request; LaraNet keeps
/// them on the request.
/// </summary>
internal sealed class InertiaRequestState
{
    internal const string ItemKey = "LaraNet.Inertia";

    public HandleInertiaRequests? Middleware { get; set; }

    public InertiaProps Shared { get; } = new();

    public Func<string>? Version { get; set; }

    private string? _version;

    public string ResolveVersion() => _version ??= Version?.Invoke() ?? string.Empty;

    public Func<Request, InertiaRootModel, Response>? RootView { get; set; }

    public Func<Request, string>? UrlResolver { get; set; }

    public bool? EncryptHistory { get; set; }

    /// <summary>Set by <see cref="Inertia.PreserveBigIntegers"/>; null uses the option.</summary>
    public bool? PreserveBigIntegers { get; set; }

    public List<string>? WithoutSsr { get; set; }

    public bool? SsrDisabled { get; set; }

    /// <summary>The flash data a render pulled from the session, put back when a version change discards the page.</summary>
    public string? PulledFlashJson { get; set; }

    /// <summary>The page of a first visit, for <c>@inertia</c> and <c>@inertiaHead</c>.</summary>
    public InertiaPage? Page { get; set; }

    public InertiaSsrResponse? Ssr { get; set; }

    public static InertiaRequestState? Get(Request request) => request.GetItem<InertiaRequestState>(ItemKey);

    public static InertiaRequestState GetOrCreate(Request request)
    {
        if (Get(request) is { } state)
            return state;
        state = new InertiaRequestState();
        request.SetItem(ItemKey, state);
        return state;
    }
}

/// <summary>Request helpers that follow the Laravel adapter's definitions.</summary>
public static class InertiaRequests
{
    /// <summary>True for an Inertia visit (<c>X-Inertia</c> is set): Laravel's <c>$request-&gt;inertia()</c>.</summary>
    public static bool IsInertia(this Request request) => !string.IsNullOrEmpty(request.Header(InertiaHeaders.Inertia));

    /// <summary>True for a prefetch request (<c>Purpose: prefetch</c> or <c>Sec-Purpose: prefetch</c>).</summary>
    public static bool IsPrefetch(this Request request)
        => string.Equals(request.Header("Purpose"), "prefetch", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Header("Sec-Purpose"), "prefetch", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The page URL Laravel puts in the page object: the path as sent, with one trailing slash kept when the request
    /// had one, and the query string sorted by key and re-encoded (Symfony's <c>normalizeQueryString</c>).
    /// </summary>
    public static string InertiaUrl(this Request request)
    {
        var target = WebRequests.PathAndQuery(request);
        var question = target.IndexOf('?');
        var path = question >= 0 ? target[..question] : target;
        var query = question >= 0 ? NormalizeQuery(target[(question + 1)..]) : string.Empty;

        var trimmed = path.TrimEnd('/');
        if (path.EndsWith('/') && trimmed.Length > 0)
            trimmed += "/";
        if (trimmed.Length == 0)
            trimmed = "/";
        return query.Length == 0 ? trimmed : trimmed + "?" + query;
    }

    /// <summary>The absolute URL of the request (Laravel's <c>fullUrl()</c>), for <c>X-Inertia-Location</c>.</summary>
    public static string InertiaFullUrl(this Request request)
    {
        var scheme = request.WebState?.Scheme ?? request.Raw?.Scheme ?? "http";
        var host = request.WebState?.Host ?? request.Header("Host") ?? "localhost";
        return scheme + "://" + host + InertiaUrl(request);
    }

    /// <summary>
    /// Symfony's <c>normalizeQueryString</c>: parse, keep the last value of a repeated key, sort by key, and encode
    /// keys and values with RFC 3986 (<c>rawurlencode</c>).
    /// </summary>
    internal static string NormalizeQuery(string query)
    {
        if (query.Length == 0)
            return string.Empty;
        var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0)
                continue;
            var equals = part.IndexOf('=');
            var key = Decode(equals >= 0 ? part[..equals] : part);
            if (key.Length == 0)
                continue;
            pairs[key] = Decode(equals >= 0 ? part[(equals + 1)..] : string.Empty);
        }
        var builder = new StringBuilder();
        foreach (var (key, value) in pairs)
        {
            if (builder.Length > 0)
                builder.Append('&');
            builder.Append(Encode(key)).Append('=').Append(Encode(value));
        }
        return builder.ToString();
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    // rawurlencode: everything but A-Z a-z 0-9 - _ . ~ is percent-encoded, as UTF-8.
    private static string Encode(string value)
    {
        var builder = new StringBuilder(value.Length);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.IsAscii && (char.IsAsciiLetterOrDigit((char)rune.Value) || rune.Value is '-' or '_' or '.' or '~'))
            {
                builder.Append((char)rune.Value);
                continue;
            }
            var count = rune.EncodeToUtf8(utf8);
            for (var i = 0; i < count; i++)
                builder.Append('%').Append(utf8[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }
}
