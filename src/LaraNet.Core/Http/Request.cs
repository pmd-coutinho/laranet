using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Http;

/// <summary>
/// Thin, allocation-conscious wrapper over Kestrel's HttpRequest.
/// Uses inline 2-slot item storage (zero heap allocations for common middleware pipelines)
/// and supports pooling in FrameworkHttpApplication as well as direct construction via
/// Request.Create(...) for isolated unit testing without HttpContext mocking.
/// </summary>
public sealed class Request
{
    internal static readonly JsonSerializerOptions DefaultJsonOptions = new(JsonSerializerDefaults.Web);

    private string _method = string.Empty;
    private string _path = string.Empty;
    private readonly Stream? _testBody;
    private readonly Dictionary<string, string>? _testHeaders;
    private readonly Dictionary<string, string>? _testQuery;

    // Inline 3-slot storage for middleware items (matches RouteValues) with automatic overflow dictionary
    private string? _item0Key;
    private object? _item0Val;
    private string? _item1Key;
    private object? _item1Val;
    private string? _item2Key;
    private object? _item2Val;
    private int _itemCount;
    internal bool InKernel;
    private Dictionary<string, object?>? _overflowItems;

    // Browser state for a web route (session, queued cookies, form). Null on API routes, which never allocate it.
    internal Web.WebRequestState? WebState;
    // Per-request AuthManager, stored directly so Auth() avoids a string lookup and an overflow item dictionary.
    internal Auth.AuthManager? AuthManager;
    private string? _realMethod;
    // M25: set by TrustProxies (the proxies whose forwarded headers are believed) and by TrimStrings and
    // ConvertEmptyStringsToNull (input is transformed where it is read). Null and false on every other request.
    // One reference (see RequestLayerState), so the request object is no larger than before M25.
    internal Middleware.RequestLayerState? Layer;
    internal Middleware.TrustProxies? ProxyTrust => Layer?.Trust;
    internal Middleware.TrimStrings? TrimInput => Layer?.Trim;
    internal bool ConvertEmptyInput => Layer is { Convert: true };
    internal bool ConvertBeforeTrim => Layer is { ConvertBeforeTrim: true };

    public HttpRequest? Raw { get; private set; }
    /// <summary>
    /// The method the router matched. On a web route a form POST with a <c>_method</c> field of PUT, PATCH or DELETE
    /// is matched, and reported here, as that method; <see cref="RealMethod"/> keeps the method on the wire.
    /// </summary>
    public string Method => _method;

    /// <summary>The HTTP method the client sent, before <c>_method</c> spoofing.</summary>
    public string RealMethod => _realMethod ?? _method;
    public string Path => _path;
    internal List<(string Name, Func<object?, Response?> Check)>? PendingPolicies;
    public RouteEndpoint? CurrentRoute { get; internal set; }
    public RouteValues RouteValues { get; internal set; }
    public IServiceProvider Services { get; internal set; } = default!;
    public CancellationToken Aborted { get; private set; }

    internal Request()
    {
    }

    public Request(HttpRequest raw, CancellationToken aborted = default)
    {
        Initialize(raw, aborted);
    }

    private Request(
        string method,
        string path,
        Stream? body,
        Dictionary<string, string>? headers,
        Dictionary<string, string>? query,
        CancellationToken aborted)
    {
        _method = method;
        _path = path;
        _testBody = body;
        _testHeaders = headers;
        _testQuery = query;
        Aborted = aborted;
    }

    internal void Initialize(HttpRequest raw, CancellationToken aborted)
    {
        Raw = raw;
        _method = raw.Method;
        _path = raw.Path.Value ?? "/";
        Aborted = aborted;
    }

    internal void Reset()
    {
        Raw = null;
        _method = string.Empty;
        _path = string.Empty;
        CurrentRoute = null;
        PendingPolicies = null;
        RouteValues = default;
        Services = default!;
        Aborted = default;
        _item0Key = null;
        _item0Val = null;
        _item1Key = null;
        _item1Val = null;
        _item2Key = null;
        _item2Val = null;
        _itemCount = 0;
        InKernel = false;
        _overflowItems = null;
        WebState = null;
        AuthManager = null;
        _realMethod = null;
        Layer = null;
    }

    internal void OverrideMethod(string method)
    {
        _realMethod ??= _method;
        _method = method;
    }

    /// <summary>
    /// The raw value of a request cookie, or null. Encrypted cookies are read with <c>request.EncryptedCookie(name)</c>
    /// on a web route instead.
    /// </summary>
    public string? Cookie(string name)
    {
        if (Raw is not null)
            return Raw.Cookies.TryGetValue(name, out var value) ? value : null;

        if (_testHeaders is null || !_testHeaders.TryGetValue("Cookie", out var header))
            return null;

        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], name, StringComparison.Ordinal))
                return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }

    /// <summary>The request body stream for a standalone test request, or the raw body.</summary>
    internal Stream? BodyStream => Raw?.Body ?? _testBody;

    /// <summary>
    /// Creates a lightweight standalone Request for isolated unit testing of middleware and controllers.
    /// </summary>
    public static Request Create(
        string method,
        string path,
        string? body = null,
        Dictionary<string, string>? headers = null,
        Dictionary<string, string>? query = null,
        CancellationToken aborted = default)
    {
        Stream? stream = body is not null ? new MemoryStream(Encoding.UTF8.GetBytes(body)) : null;
        return new Request(method.ToUpperInvariant(), path, stream, headers, query, aborted);
    }

    public string? Header(string name)
    {
        if (Raw is not null)
            return Raw.Headers.TryGetValue(name, out var val) ? val.ToString() : null;

        if (_testHeaders is not null && _testHeaders.TryGetValue(name, out var testVal))
            return testVal;

        return null;
    }

    // M23: the query string as sent, without '?', for a paginator's WithQueryString (parsed with PHP's parse_str rules).
    internal string? RawQueryString
        => Raw is not null
            ? Raw.QueryString.HasValue ? Raw.QueryString.Value![1..] : null
            : _testQuery is null ? null : string.Join('&', _testQuery.Select(static p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

    public string? Query(string name)
    {
        if (TrimInput is not null || ConvertEmptyInput)
        {
            // M25: TrimStrings and ConvertEmptyStringsToNull, as $request->query($name) after them: a single empty
            // value is null. Several values are joined, as before, after trimming.
            var raw = RawQueryValues(name);
            if (raw.Count == 0)
                return null;
            if (raw.Count == 1)
                return Middleware.RequestInput.Transform(this, Middleware.RequestInput.DottedBase(name), raw[0] ?? string.Empty);
            return Middleware.RequestInput.Values(this, name, raw).ToString();
        }

        if (Raw is not null)
            return Raw.Query.TryGetValue(name, out var val) ? val.ToString() : null;

        if (_testQuery is not null && _testQuery.TryGetValue(name, out var testVal))
            return testVal;

        return null;
    }

    /// <summary>
    /// Every value of a query-string key, without joining them. Empty when the key is absent.
    /// The strings are the ones the query parser already allocated.
    /// </summary>
    public Microsoft.Extensions.Primitives.StringValues QueryValues(string name)
    {
        var values = RawQueryValues(name);
        return TrimInput is not null || ConvertEmptyInput ? Middleware.RequestInput.Values(this, name, values) : values;
    }

    private Microsoft.Extensions.Primitives.StringValues RawQueryValues(string name)
    {
        if (Raw is not null)
            return Raw.Query.TryGetValue(name, out var val) ? val : Microsoft.Extensions.Primitives.StringValues.Empty;

        if (_testQuery is not null && _testQuery.TryGetValue(name, out var testVal))
            return new Microsoft.Extensions.Primitives.StringValues(testVal);

        return Microsoft.Extensions.Primitives.StringValues.Empty;
    }

    public string? RouteParam(string name) => RouteValues.GetString(name) ?? CurrentRoute?.DefaultValues?.GetValueOrDefault(name);
    public int RouteInt(string name) => RouteValues.GetInt(name);
    public long RouteLong(string name) => RouteValues.GetLong(name);
    public Guid RouteGuid(string name) => RouteValues.GetGuid(name);

    public void SetItem(string key, object? value)
    {
        if (_itemCount >= 1 && string.Equals(_item0Key, key, StringComparison.Ordinal))
        {
            _item0Val = value;
            return;
        }

        if (_itemCount >= 2 && string.Equals(_item1Key, key, StringComparison.Ordinal))
        {
            _item1Val = value;
            return;
        }

        if (_itemCount >= 3 && string.Equals(_item2Key, key, StringComparison.Ordinal))
        {
            _item2Val = value;
            return;
        }

        if (_itemCount == 0)
        {
            _item0Key = key;
            _item0Val = value;
            _itemCount = 1;
            return;
        }

        if (_itemCount == 1)
        {
            _item1Key = key;
            _item1Val = value;
            _itemCount = 2;
            return;
        }

        if (_itemCount == 2)
        {
            _item2Key = key;
            _item2Val = value;
            _itemCount = 3;
            return;
        }

        _overflowItems ??= new Dictionary<string, object?>(4, StringComparer.Ordinal);
        _overflowItems[key] = value;
    }

    public T? GetItem<T>(string key)
    {
        if (_itemCount >= 1 && string.Equals(_item0Key, key, StringComparison.Ordinal))
            return _item0Val is T t0 ? t0 : default;

        if (_itemCount >= 2 && string.Equals(_item1Key, key, StringComparison.Ordinal))
            return _item1Val is T t1 ? t1 : default;

        if (_itemCount >= 3 && string.Equals(_item2Key, key, StringComparison.Ordinal))
            return _item2Val is T t2 ? t2 : default;

        if (_overflowItems is not null && _overflowItems.TryGetValue(key, out var val) && val is T typed)
            return typed;

        return default;
    }

    /// <summary>
    /// Deferred JSON deserialization using System.Text.Json (web defaults).
    /// </summary>
    [RequiresUnreferencedCode("Reflection-based JSON. Pass a source-generated JsonTypeInfo for trimmed or Native AOT apps.")]
    [RequiresDynamicCode("Reflection-based JSON. Pass a source-generated JsonTypeInfo for trimmed or Native AOT apps.")]
    public ValueTask<T?> JsonAsync<T>(CancellationToken ct = default)
    {
        var token = ct == default ? Aborted : ct;
        var stream = Raw?.Body ?? _testBody;
        if (stream is null)
            return ValueTask.FromResult<T?>(default);
        if (TrimInput is not null || ConvertEmptyInput)
            return ReadTransformedAsync<T>(token);

        return JsonSerializer.DeserializeAsync<T>(stream, DefaultJsonOptions, token);
    }

    /// <summary>
    /// Deferred JSON deserialization using a source-generated JsonTypeInfo (Native AOT friendly, zero reflection).
    /// </summary>
    public ValueTask<T?> JsonAsync<T>(JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default)
    {
        var token = ct == default ? Aborted : ct;
        var stream = Raw?.Body ?? _testBody;
        if (stream is null)
            return ValueTask.FromResult<T?>(default);
        // M25: TrimStrings and ConvertEmptyStringsToNull rewrite the JSON body's strings before it is bound.
        if (TrimInput is not null || ConvertEmptyInput)
            return Middleware.RequestInput.ReadJsonAsync(this, jsonTypeInfo);

        return JsonSerializer.DeserializeAsync(stream, jsonTypeInfo, token);
    }

    [RequiresUnreferencedCode("Reflection-based JSON. Pass a source-generated JsonTypeInfo for trimmed or Native AOT apps.")]
    [RequiresDynamicCode("Reflection-based JSON. Pass a source-generated JsonTypeInfo for trimmed or Native AOT apps.")]
    private async ValueTask<T?> ReadTransformedAsync<T>(CancellationToken token)
    {
        await using var transformed = await Middleware.RequestInput.ReadJsonStreamAsync(this, DefaultJsonOptions).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(transformed, DefaultJsonOptions, token).ConfigureAwait(false);
    }
}
