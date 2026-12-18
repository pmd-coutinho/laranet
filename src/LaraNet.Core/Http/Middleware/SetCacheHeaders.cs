using System.Globalization;
using System.IO.Hashing;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// Laravel's <c>SetCacheHeaders</c> (<c>cache.headers:public;max_age=2628000;etag</c>): on a successful GET or HEAD with
/// a body, sets <c>Cache-Control</c>, <c>ETag</c> (XXH128 of the body for <c>etag</c>) and <c>Last-Modified</c> as
/// Symfony's <c>Response::setCache</c> does, then answers 304 Not Modified when the request's <c>If-None-Match</c> or
/// <c>If-Modified-Since</c> matches (<c>Response::isNotModified</c>). The options are parsed once, when the route is mapped.
/// </summary>
public sealed class SetCacheHeaders : IMiddleware
{
    private static readonly HashSet<string> Directives = new(StringComparer.Ordinal)
    {
        "must_revalidate", "no_cache", "no_store", "no_transform", "public", "private", "proxy_revalidate", "max_age",
        "s_maxage", "stale_if_error", "stale_while_revalidate", "immutable", "last_modified", "etag",
    };

    private static readonly string[] BooleanDirectives = ["must_revalidate", "no_cache", "no_store", "no_transform", "proxy_revalidate", "immutable"];

    private readonly List<KeyValuePair<string, string?>> _options;

    /// <summary>Options as Laravel's string form: <c>public;max_age=2628000;etag</c>.</summary>
    public SetCacheHeaders(string options) : this(Parse(options))
    {
    }

    private SetCacheHeaders(List<KeyValuePair<string, string?>> options)
    {
        foreach (var (name, _) in options)
        {
            if (!Directives.Contains(name))
            {
                var unknown = options.Where(o => !Directives.Contains(o.Key)).Select(o => o.Key).Distinct();
                throw new ArgumentException($"Response does not support the following options: \"{string.Join("\", \"", unknown)}\".", nameof(options));
            }
        }
        _options = options;
        foreach (var integer in new[] { "max_age", "s_maxage", "stale_while_revalidate", "stale_if_error" })
        {
            if (Get(integer) is { } value && value is not "" && !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new ArgumentException($"cache.headers: {integer} must be a whole number of seconds (got '{value}').", nameof(options));
        }
    }

    /// <summary>
    /// The middleware for <paramref name="options"/> (<c>SetCacheHeaders::using</c>). Null is <c>cache.headers</c>
    /// without parameters, which sets nothing (Laravel's empty options array); an empty string throws, as
    /// <c>cache.headers:</c> does in Laravel.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> Using(string? options)
    {
        var middleware = options is null ? new SetCacheHeaders(new List<KeyValuePair<string, string?>>()) : new SetCacheHeaders(options);
        return MiddlewareFactory.Tag(_ => middleware, typeof(SetCacheHeaders));
    }

    /// <summary>
    /// <c>parseOptions</c>: <c>explode(';', rtrim($options, ';'))</c>, each <c>key=value</c> or a bare <c>key</c> (true).
    /// A later key replaces an earlier one, as <c>mapWithKeys</c> does. An empty string is one empty key, which the
    /// constructor rejects as Laravel does (<c>Response does not support the following options: "".</c>).
    /// </summary>
    internal static List<KeyValuePair<string, string?>> Parse(string options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var result = new List<KeyValuePair<string, string?>>();
        var trimmed = options.TrimEnd(';');
        foreach (var option in trimmed.Split(';'))
        {
            var eq = option.IndexOf('=');
            var key = eq < 0 ? option : option[..eq];
            string? value = eq < 0 ? null : option[(eq + 1)..];
            var existing = result.FindIndex(p => p.Key == key);
            if (existing >= 0)
                result[existing] = new(key, value);
            else
                result.Add(new(key, value));
        }
        return result;
    }

    private bool Has(string name) => _options.Exists(o => o.Key == name);

    private string? Get(string name)
    {
        foreach (var (key, value) in _options)
        {
            if (key == name)
                return value;
        }
        return null;
    }

    // PHP truthiness of a parsed option: a bare key is true; "" and "0" are false.
    private bool Truthy(string name) => Get(name) is not ("" or "0");

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var pending = next(request);
        return pending.IsCompletedSuccessfully ? new(Apply(request, pending.Result)) : AwaitAsync(request, pending);
    }

    private async ValueTask<Response> AwaitAsync(Request request, ValueTask<Response> pending)
        => Apply(request, await pending.ConfigureAwait(false));

    internal Response Apply(Request request, Response response)
    {
        if (request.Method is not ("GET" or "HEAD"))
            return response;
        ReadOnlyMemory<byte> content = default;
        var hasContent = response.TryGetContent(out content) && !IsFalsyContent(content.Span);
        if (!hasContent && !response.HasCustomBody)
            return response;
        if (response.StatusCode is < 200 or >= 300)
            return response;

        var cacheControl = ParseCacheControl(response.GetHeader("Cache-Control"));
        if (Has("etag"))
        {
            var etag = Get("etag");
            if (etag is null)
                etag = response.GetHeader("ETag") ?? (hasContent ? Convert.ToHexStringLower(XxHash128.Hash(content.Span)) : null);
            if (etag is { Length: > 0 })
                response = response.WithHeader("ETag", etag.StartsWith('"') || etag.StartsWith("W/\"", StringComparison.Ordinal) ? etag : "\"" + etag + "\"");
        }
        if (Get("last_modified") is { Length: > 0 } lastModified)
            response = response.WithHeader("Last-Modified", ParseDate(lastModified).ToString("r", CultureInfo.InvariantCulture));
        if (Get("max_age") is { Length: > 0 } maxAge)
            cacheControl["max-age"] = Number(maxAge);
        if (Get("s_maxage") is { Length: > 0 } sMaxAge)
        {
            SetPublic(cacheControl);
            cacheControl["s-maxage"] = Number(sMaxAge);
        }
        if (Get("stale_while_revalidate") is { Length: > 0 } swr)
            cacheControl["stale-while-revalidate"] = Number(swr);
        if (Get("stale_if_error") is { Length: > 0 } sie)
            cacheControl["stale-if-error"] = Number(sie);
        foreach (var directive in BooleanDirectives)
        {
            if (!Has(directive))
                continue;
            var header = directive.Replace('_', '-');
            if (Truthy(directive))
                cacheControl[header] = null;
            else
                cacheControl.Remove(header);
        }
        if (Has("public"))
        {
            if (Truthy("public")) SetPublic(cacheControl);
            else SetPrivate(cacheControl);
        }
        if (Has("private"))
        {
            if (Truthy("private")) SetPrivate(cacheControl);
            else SetPublic(cacheControl);
        }

        response = response.WithHeader("Cache-Control", ComputeCacheControl(cacheControl, response));
        return IsNotModified(request, response) ? response.ToNotModified() : response;
    }

    // PHP's (bool) of the content: "" and "0" are false.
    private static bool IsFalsyContent(ReadOnlySpan<byte> content) => content.Length == 0 || (content.Length == 1 && content[0] == (byte)'0');

    private static string Number(string value) => long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    private static void SetPublic(SortedDictionary<string, string?> cacheControl)
    {
        cacheControl["public"] = null;
        cacheControl.Remove("private");
    }

    private static void SetPrivate(SortedDictionary<string, string?> cacheControl)
    {
        cacheControl.Remove("public");
        cacheControl["private"] = null;
    }

    // Carbon::createFromTimestamp for a number, Carbon::parse otherwise (common formats; UTC unless the text has an offset).
    private static DateTimeOffset ParseDate(string value)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fractional))
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(fractional * 1000));
        return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    /// <summary>Symfony's <c>HeaderBag::parseCacheControl</c>: directive names lowercased, bare directives null.</summary>
    internal static SortedDictionary<string, string?> ParseCacheControl(string? header)
    {
        var result = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(header))
            return result;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var name = (eq < 0 ? part : part[..eq]).Trim().ToLowerInvariant();
            if (name.Length == 0)
                continue;
            result[name] = eq < 0 ? null : part[(eq + 1)..].Trim().Trim('"');
        }
        return result;
    }

    /// <summary>
    /// Symfony's <c>ResponseHeaderBag::computeCacheControlValue</c>: the directives sorted by name, then <c>private</c>
    /// added unless the response is public, private or has <c>s-maxage</c>.
    /// </summary>
    internal static string ComputeCacheControl(SortedDictionary<string, string?> cacheControl, Response response)
    {
        if (cacheControl.Count == 0)
            return response.GetHeader("Last-Modified") is not null || response.GetHeader("Expires") is not null
                ? "private, must-revalidate"
                : "no-cache, private";
        var header = string.Join(", ", cacheControl.Select(static d => d.Value is null ? d.Key : d.Key + "=" + Quote(d.Value)));
        if (cacheControl.ContainsKey("public") || cacheControl.ContainsKey("private") || cacheControl.ContainsKey("s-maxage"))
            return header;
        return header + ", private";
    }

    // HeaderUtils::quote: token characters stay bare.
    private static string Quote(string value)
    {
        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))
                return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
        return value;
    }

    /// <summary>Symfony's <c>Response::isNotModified</c>.</summary>
    internal static bool IsNotModified(Request request, Response response)
    {
        if (request.Method is not ("GET" or "HEAD"))
            return false;
        var ifNoneMatch = request.Header("If-None-Match");
        var etag = response.GetHeader("ETag");
        var etags = string.IsNullOrEmpty(ifNoneMatch)
            ? []
            : ifNoneMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (etags.Length > 0 && etag is not null)
        {
            if (etag.StartsWith("W/", StringComparison.Ordinal))
                etag = etag[2..];
            foreach (var candidate in etags)
            {
                var tag = candidate.StartsWith("W/", StringComparison.Ordinal) ? candidate[2..] : candidate;
                if (tag == etag || tag == "*")
                    return true;
            }
            return false;
        }
        if (request.Header("If-Modified-Since") is { Length: > 0 } since && response.GetHeader("Last-Modified") is { Length: > 0 } lastModified &&
            DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var sinceDate) &&
            DateTimeOffset.TryParse(lastModified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastDate))
            return sinceDate >= lastDate;
        return false;
    }
}
