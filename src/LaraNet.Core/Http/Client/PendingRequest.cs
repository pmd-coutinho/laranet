using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Events;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Core.Pagination;

namespace LaraNet.Core.Http.Client;

/// <summary>
/// Laravel's <c>PendingRequest</c>: a request being configured, then sent with <c>GetAsync</c>, <c>PostAsync</c> and the
/// other verbs. Start one from <see cref="HttpFactory"/>. Like Laravel's, it is mutable and meant for one use at a time.
/// Defaults are Laravel's: JSON bodies, a 30-second timeout, a 10-second connect timeout, five redirects, TLS verified.
/// </summary>
public sealed class PendingRequest
{
    private enum BodyFormat
    {
        Json,
        Form,
        Multipart,
        Body,
    }

    private static readonly TimeSpan s_defaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly List<KeyValuePair<string, string>> s_emptyHeaders = [];
    private static readonly Dictionary<string, object?> s_emptyAttributes = new(0, StringComparer.Ordinal);

    private readonly HttpFactory _factory;
    private List<KeyValuePair<string, string>>? _headers;
    private bool _headersShared;
    private string? _authScheme;
    private string? _authParameter;
    private bool _acceptJson;
    private List<ClientPart>? _files;
    private Dictionary<string, string>? _urlParameters;
    private List<Func<ClientRequest, PendingRequest, ClientRequest?>>? _beforeSending;
    private List<Func<ClientResponse, ClientResponse?>>? _afterResponse;
    private List<Func<ClientRequest, ClientRequest>>? _requestMiddleware;
    private List<Func<ClientResponse, ClientResponse>>? _responseMiddleware;
    private Dictionary<string, object?>? _attributes;
    private BodyFormat _format = BodyFormat.Json;
    private byte[]? _pendingBody;
    private string _baseUrl = string.Empty;
    private PhpArray? _query;
    private List<KeyValuePair<string, string>>? _cookies;
    private string? _cookieDomain;
    private TimeSpan _timeout = s_defaultTimeout;
    private TimeSpan _connectTimeout = PrivateNetworkGuard.DefaultConnectTimeout;
    private int _tries = 1;
    private int[]? _backoff;
    private Func<int, Exception, int>? _sleep;
    private Func<Exception, PendingRequest, bool>? _retryWhen;
    private bool _retryThrow = true;
    private Action<ClientResponse, RequestException>? _throwCallback;
    private Func<ClientResponse, bool>? _throwIf;
    private bool _followRedirects = true;
    private int _maxRedirects = 5;
    private bool _verify = true;
    private Stream? _sink;
    private int? _truncateAt = RequestException.TruncateAt;
    private long? _maxResponseSize;
    private bool _denyPrivate;

    internal PendingRequest(HttpFactory factory)
    {
        _factory = factory;
        _maxResponseSize = factory.Options.MaxResponseSize;
        // Laravel's constructor calls asJson() and then replaces the options, headers included: a request has no
        // Content-Type until Guzzle's json option adds application/json to a JSON body (see PrepareAsync).
    }

    internal bool UsesGlobalMiddleware { get; set; } = true;

    internal (Pool Pool, string? Key)? PoolSlot { get; set; }

    // ------------------------------------------------------------------ body formats

    /// <summary><c>asJson()</c>: JSON bodies (the default).</summary>
    public PendingRequest AsJson()
    {
        _format = BodyFormat.Json;
        return ContentType("application/json");
    }

    /// <summary><c>asForm()</c>: <c>application/x-www-form-urlencoded</c> bodies, written as PHP's <c>http_build_query</c>.</summary>
    public PendingRequest AsForm()
    {
        _format = BodyFormat.Form;
        return ContentType("application/x-www-form-urlencoded");
    }

    /// <summary><c>asMultipart()</c>: <c>multipart/form-data</c> bodies.</summary>
    public PendingRequest AsMultipart()
    {
        _format = BodyFormat.Multipart;
        return this;
    }

    /// <summary><c>withBody($content, $contentType)</c>: a raw body.</summary>
    public PendingRequest WithBody(string content, string contentType = "application/json")
        => WithBody(Encoding.UTF8.GetBytes(content ?? throw new ArgumentNullException(nameof(content))), contentType);

    /// <inheritdoc cref="WithBody(string, string)"/>
    public PendingRequest WithBody(byte[] content, string contentType = "application/json")
    {
        ArgumentNullException.ThrowIfNull(content);
        _format = BodyFormat.Body;
        _pendingBody = content;
        return ContentType(contentType);
    }

    /// <summary><c>attach($name, $contents, $filename, $headers)</c>: a file part; makes the request multipart.</summary>
    public PendingRequest Attach(string name, byte[] contents, string? fileName = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(contents);
        CheckPart(name, fileName, headers);
        AsMultipart();
        (_files ??= []).Add(new ClientPart(name, contents, fileName, headers));
        return this;
    }

    /// <inheritdoc cref="Attach(string, byte[], string?, IReadOnlyDictionary{string, string}?)"/>
    public PendingRequest Attach(string name, string contents, string? fileName = null, IReadOnlyDictionary<string, string>? headers = null)
        => Attach(name, Encoding.UTF8.GetBytes(contents ?? string.Empty), fileName, headers);

    // ------------------------------------------------------------------ URL

    /// <summary><c>baseUrl($url)</c>: prefixes relative URLs.</summary>
    public PendingRequest BaseUrl(string url)
    {
        _baseUrl = url ?? throw new ArgumentNullException(nameof(url));
        return this;
    }

    /// <summary><c>withUrlParameters([...])</c>: values for <c>{name}</c> (encoded) and <c>{+name}</c> (reserved characters kept) in the URL.</summary>
    public PendingRequest WithUrlParameters(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var urlParameters = _urlParameters ??= new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
            urlParameters[key] = value;
        return this;
    }

    /// <summary><c>withQueryParameters([...])</c>: query parameters for every request; they replace the URL's own query, as Guzzle's <c>query</c> option does.</summary>
    public PendingRequest WithQueryParameters(object parameters)
    {
        var array = ClientData.ToPhp(parameters);
        _query = _query is null ? array.Clone() : MergeRecursive(_query, array);
        return this;
    }

    // ------------------------------------------------------------------ headers

    /// <summary><c>withHeaders([...])</c>: adds headers (a header given twice has both values, as Laravel's <c>array_merge_recursive</c>).</summary>
    public PendingRequest WithHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        // Checked before any is added, so a bad header leaves the request unchanged.
        var list = headers.ToList();
        foreach (var (name, value) in list)
            HeaderValidation.Check(name, value);
        foreach (var (name, _) in list)
            MaterializeFastHeaderIfColliding(name);
        EnsureOwnedHeaders(list.Count).AddRange(list);
        return this;
    }

    /// <summary><c>withHeader($name, $value)</c>.</summary>
    public PendingRequest WithHeader(string name, string value)
    {
        HeaderValidation.Check(name, value);
        MaterializeFastHeaderIfColliding(name);
        EnsureOwnedHeaders().Add(new(name, value));
        return this;
    }

    /// <summary><c>replaceHeaders([...])</c>: sets headers, replacing any with the same name.</summary>
    public PendingRequest ReplaceHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var list = headers.ToList();
        foreach (var (name, value) in list)
            HeaderValidation.Check(name, value);
        foreach (var (name, value) in list)
            SetHeader(name, value);
        return this;
    }

    /// <summary><c>accept($type)</c>.</summary>
    public PendingRequest Accept(string contentType) => WithHeader("Accept", contentType);

    /// <summary><c>acceptJson()</c>.</summary>
    public PendingRequest AcceptJson()
    {
        if (!_acceptJson && (_headers is null || !HasHeaderName(_headers, "Accept")))
        {
            _acceptJson = true;
            return this;
        }
        return Accept("application/json");
    }

    /// <summary><c>contentType($type)</c>.</summary>
    public PendingRequest ContentType(string contentType)
    {
        SetHeader("Content-Type", contentType);
        return this;
    }

    /// <summary><c>withUserAgent($agent)</c>.</summary>
    public PendingRequest WithUserAgent(string userAgent)
    {
        SetHeader("User-Agent", (userAgent ?? string.Empty).Trim());
        return this;
    }

    /// <summary><c>withToken($token, $type)</c>: <c>Authorization: Bearer token</c>.</summary>
    public PendingRequest WithToken(string token, string type = "Bearer")
    {
        if (type is { Length: > 0 } && token is { Length: > 0 }
            && !char.IsWhiteSpace(type[0]) && !char.IsWhiteSpace(type[^1])
            && !char.IsWhiteSpace(token[0]) && !char.IsWhiteSpace(token[^1])
            && IsAuthSchemeToken(type))
        {
            HeaderValidation.CheckValue("Authorization", type);
            HeaderValidation.CheckValue("Authorization", token);
            if (_headers is not null)
                RemoveHeader(EnsureOwnedHeaders(), "Authorization");
            _authScheme = type;
            _authParameter = token;
            return this;
        }
        var value = (type + " " + token).Trim();
        SetHeader("Authorization", value);
        return this;
    }

    /// <summary><c>withBasicAuth($username, $password)</c>.</summary>
    public PendingRequest WithBasicAuth(string username, string password)
    {
        SetHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password)));
        return this;
    }

    /// <summary><c>withCookies($cookies, $domain)</c>: cookies sent to <paramref name="domain"/> and its subdomains only.</summary>
    public PendingRequest WithCookies(IEnumerable<KeyValuePair<string, string>> cookies, string domain)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        ArgumentException.ThrowIfNullOrEmpty(domain);
        var list = cookies.ToList();
        // A cookie name is a token and a value may not hold a control character or ';', so a cookie can neither break
        // the Cookie header nor add another cookie to it (Guzzle checks names only; a ';' in a value is refused here).
        foreach (var (name, value) in list)
        {
            HeaderValidation.CheckName(name);
            HeaderValidation.CheckText("cookie value", value ?? throw new ArgumentNullException(nameof(cookies)), ";");
        }
        HeaderValidation.CheckText("cookie domain", domain, ";/ ");
        _cookies = list;
        _cookieDomain = domain;
        return this;
    }

    // ------------------------------------------------------------------ transport options

    /// <summary><c>timeout($seconds)</c>: the whole request, redirects included (30 seconds by default). Zero waits forever.</summary>
    public PendingRequest Timeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        _timeout = timeout;
        return this;
    }

    /// <summary><c>timeout($seconds)</c>.</summary>
    public PendingRequest Timeout(int seconds) => Timeout(TimeSpan.FromSeconds(seconds));

    /// <summary><c>connectTimeout($seconds)</c> (10 seconds by default).</summary>
    public PendingRequest ConnectTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        _connectTimeout = timeout;
        return this;
    }

    /// <summary><c>connectTimeout($seconds)</c>.</summary>
    public PendingRequest ConnectTimeout(int seconds) => ConnectTimeout(TimeSpan.FromSeconds(seconds));

    /// <summary><c>maxRedirects($max)</c> (5 by default).</summary>
    public PendingRequest MaxRedirects(int max)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        _followRedirects = true;
        _maxRedirects = max;
        return this;
    }

    /// <summary><c>withoutRedirecting()</c>: a redirect is returned as the response.</summary>
    public PendingRequest WithoutRedirecting()
    {
        _followRedirects = false;
        return this;
    }

    /// <summary>
    /// <c>withoutVerifying()</c>: accepts any TLS certificate. Only for development against a self-signed server; it
    /// makes the connection open to interception.
    /// </summary>
    public PendingRequest WithoutVerifying()
    {
        _verify = false;
        return this;
    }

    /// <summary><c>sink($to)</c>: also writes the response body to <paramref name="stream"/>.</summary>
    public PendingRequest Sink(Stream stream)
    {
        _sink = stream ?? throw new ArgumentNullException(nameof(stream));
        return this;
    }

    /// <summary>
    /// Extension: the most bytes the response body may have after decompression; a longer one fails with
    /// <see cref="ResponseTooLargeException"/> while it streams. The default is
    /// <see cref="HttpClientOptions.MaxResponseSize"/> (64 MiB).
    /// </summary>
    public PendingRequest MaxResponseSize(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _maxResponseSize = bytes;
        return this;
    }

    /// <summary>Turns TLS verification back on, for a request that must verify whatever was configured (mail's URL attachments).</summary>
    internal PendingRequest RequireTlsVerification()
    {
        _verify = true;
        return this;
    }

    /// <summary>Extension: no limit on this request's response body (the whole body is buffered in memory).</summary>
    public PendingRequest WithoutResponseSizeLimit()
    {
        _maxResponseSize = null;
        return this;
    }

    /// <summary>
    /// Extension: refuses to connect to loopback, private, link-local and other reserved addresses, after DNS and on
    /// every redirect hop (no proxy is used). For URLs that come from users.
    /// </summary>
    public PendingRequest DenyPrivateNetworks()
    {
        _denyPrivate = true;
        return this;
    }

    // ------------------------------------------------------------------ retries and throwing

    /// <summary>
    /// <c>retry($times, $sleepMilliseconds, $when, $throw)</c>: tries the request up to <paramref name="times"/> times.
    /// A failed response or a connection error is retried while <paramref name="when"/> (given the exception and this
    /// request, which it may change) says so; after the last try a failed response throws unless
    /// <paramref name="throwOnFailure"/> is false.
    /// </summary>
    public PendingRequest Retry(int times, int sleepMilliseconds = 0, Func<Exception, PendingRequest, bool>? when = null, bool throwOnFailure = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sleepMilliseconds);
        _tries = times;
        _backoff = null;
        _sleep = sleepMilliseconds == 0 ? null : (_, _) => sleepMilliseconds;
        _retryWhen = when;
        _retryThrow = throwOnFailure;
        return this;
    }

    /// <summary><c>retry($times, fn ($attempt, $exception) =&gt; $milliseconds, ...)</c>.</summary>
    public PendingRequest Retry(int times, Func<int, Exception, int> sleepMilliseconds, Func<Exception, PendingRequest, bool>? when = null, bool throwOnFailure = true)
    {
        ArgumentNullException.ThrowIfNull(sleepMilliseconds);
        _tries = times;
        _backoff = null;
        _sleep = sleepMilliseconds;
        _retryWhen = when;
        _retryThrow = throwOnFailure;
        return this;
    }

    /// <summary><c>retry([100, 200, 500])</c>: one more try than there are delays, waiting each delay in turn.</summary>
    public PendingRequest Retry(int[] backoffMilliseconds, Func<Exception, PendingRequest, bool>? when = null, bool throwOnFailure = true)
    {
        ArgumentNullException.ThrowIfNull(backoffMilliseconds);
        _tries = backoffMilliseconds.Length + 1;
        _backoff = backoffMilliseconds;
        _sleep = null;
        _retryWhen = when;
        _retryThrow = throwOnFailure;
        return this;
    }

    /// <summary><c>throw($callback)</c>: a failed response throws <see cref="RequestException"/>, after <paramref name="callback"/>.</summary>
    public PendingRequest Throw(Action<ClientResponse, RequestException>? callback = null)
    {
        _throwCallback = callback ?? (static (_, _) => { });
        return this;
    }

    /// <summary><c>throwIf($condition)</c>.</summary>
    public PendingRequest ThrowIf(bool condition) => condition ? Throw() : this;

    /// <summary><c>throwIf(fn ($response) =&gt; ...)</c>: throws for a failed response that passes <paramref name="condition"/>.</summary>
    public PendingRequest ThrowIf(Func<ClientResponse, bool> condition)
    {
        _throwIf = condition ?? throw new ArgumentNullException(nameof(condition));
        return Throw();
    }

    /// <summary><c>throwUnless($condition)</c>.</summary>
    public PendingRequest ThrowUnless(bool condition) => ThrowIf(!condition);

    /// <summary><c>truncateExceptionsAt($length)</c>: the body summary length of this request's exceptions.</summary>
    public PendingRequest TruncateExceptionsAt(int length)
    {
        _truncateAt = length;
        return this;
    }

    /// <summary><c>dontTruncateExceptions()</c>.</summary>
    public PendingRequest DontTruncateExceptions()
    {
        _truncateAt = null;
        return this;
    }

    // ------------------------------------------------------------------ callbacks

    /// <summary><c>beforeSending($callback)</c>: sees (and may replace) every request before it is sent.</summary>
    public PendingRequest BeforeSending(Func<ClientRequest, PendingRequest, ClientRequest?> callback)
    {
        (_beforeSending ??= []).Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary><c>beforeSending($callback)</c> that only looks.</summary>
    public PendingRequest BeforeSending(Action<ClientRequest> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        (_beforeSending ??= []).Add((request, _) => { callback(request); return null; });
        return this;
    }

    /// <summary><c>afterResponse($callback)</c>: sees (and may replace) every response.</summary>
    public PendingRequest AfterResponse(Func<ClientResponse, ClientResponse?> callback)
    {
        (_afterResponse ??= []).Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary><c>withRequestMiddleware($middleware)</c>.</summary>
    public PendingRequest WithRequestMiddleware(Func<ClientRequest, ClientRequest> middleware)
    {
        (_requestMiddleware ??= []).Add(middleware ?? throw new ArgumentNullException(nameof(middleware)));
        return this;
    }

    /// <summary><c>withResponseMiddleware($middleware)</c>.</summary>
    public PendingRequest WithResponseMiddleware(Func<ClientResponse, ClientResponse> middleware)
    {
        (_responseMiddleware ??= []).Add(middleware ?? throw new ArgumentNullException(nameof(middleware)));
        return this;
    }

    /// <summary><c>withAttributes([...])</c>: values the recorded request carries (<c>attributes()</c>).</summary>
    public PendingRequest WithAttributes(IEnumerable<KeyValuePair<string, object?>> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var map = _attributes ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
            map[key] = value;
        return this;
    }

    // ------------------------------------------------------------------ verbs

    /// <summary><c>get($url, $query)</c>.</summary>
    public Task<ClientResponse> GetAsync(string url, object? query = null, CancellationToken ct = default)
        => SendAsync("GET", url, query, hasData: query is not null, isQuery: true, ct);

    /// <summary><c>head($url, $query)</c>.</summary>
    public Task<ClientResponse> HeadAsync(string url, object? query = null, CancellationToken ct = default)
        => SendAsync("HEAD", url, query, hasData: query is not null, isQuery: true, ct);

    /// <summary><c>post($url, $data)</c>.</summary>
    public Task<ClientResponse> PostAsync(string url, object? data = null, CancellationToken ct = default)
        => SendAsync("POST", url, data, hasData: true, isQuery: false, ct);

    /// <summary>
    /// <c>post($url, $data)</c> with a value serialized through a source-generated contract.
    /// Uses <see cref="JsonSerializer.SerializeToUtf8Bytes{TValue}(TValue, JsonTypeInfo{TValue})"/> directly (default
    /// <see cref="System.Text.Json"/> escaping, which does not escape <c>/</c> as <c>\/</c> like PHP's <c>json_encode</c>).
    /// </summary>
    public Task<ClientResponse> PostAsync<T>(string url, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return _format == BodyFormat.Json
            ? SendAsync("POST", url, data: null, hasData: true, isQuery: false, ct, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo))
            : SendAsync("POST", url, ToNode(value, typeInfo), hasData: true, isQuery: false, ct);
    }

    /// <summary><c>put($url, $data)</c>.</summary>
    public Task<ClientResponse> PutAsync(string url, object? data = null, CancellationToken ct = default)
        => SendAsync("PUT", url, data, hasData: true, isQuery: false, ct);

    /// <summary>
    /// <c>put($url, $data)</c> with a value serialized through a source-generated contract.
    /// Uses <see cref="JsonSerializer.SerializeToUtf8Bytes{TValue}(TValue, JsonTypeInfo{TValue})"/> directly (default
    /// <see cref="System.Text.Json"/> escaping, which does not escape <c>/</c> as <c>\/</c> like PHP's <c>json_encode</c>).
    /// </summary>
    public Task<ClientResponse> PutAsync<T>(string url, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return _format == BodyFormat.Json
            ? SendAsync("PUT", url, data: null, hasData: true, isQuery: false, ct, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo))
            : SendAsync("PUT", url, ToNode(value, typeInfo), hasData: true, isQuery: false, ct);
    }

    /// <summary><c>patch($url, $data)</c>.</summary>
    public Task<ClientResponse> PatchAsync(string url, object? data = null, CancellationToken ct = default)
        => SendAsync("PATCH", url, data, hasData: true, isQuery: false, ct);

    /// <summary>
    /// <c>patch($url, $data)</c> with a value serialized through a source-generated contract.
    /// Uses <see cref="JsonSerializer.SerializeToUtf8Bytes{TValue}(TValue, JsonTypeInfo{TValue})"/> directly (default
    /// <see cref="System.Text.Json"/> escaping, which does not escape <c>/</c> as <c>\/</c> like PHP's <c>json_encode</c>).
    /// </summary>
    public Task<ClientResponse> PatchAsync<T>(string url, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return _format == BodyFormat.Json
            ? SendAsync("PATCH", url, data: null, hasData: true, isQuery: false, ct, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo))
            : SendAsync("PATCH", url, ToNode(value, typeInfo), hasData: true, isQuery: false, ct);
    }

    /// <summary><c>delete($url, $data)</c>: without data, no body is sent.</summary>
    public Task<ClientResponse> DeleteAsync(string url, object? data = null, CancellationToken ct = default)
        => SendAsync("DELETE", url, data, hasData: !IsEmpty(data), isQuery: false, ct);

    /// <summary><c>send($method, $url, $options)</c>: any method, with <paramref name="data"/> as the body (or the query of a GET or HEAD).</summary>
    public Task<ClientResponse> SendAsync(string method, string url, object? data = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        // A method is a token, as a header name is: no spaces or control characters in the request line.
        HeaderValidation.CheckName(method);
        var upper = method.ToUpperInvariant();
        var isQuery = upper is "GET" or "HEAD";
        return SendAsync(upper, url, data, hasData: data is not null, isQuery, ct);
    }

    // Pool terminals: the request is sent by PoolAsync, with its result under the pool key.

    /// <summary>In a pool: <c>$pool-&gt;get($url, $query)</c>.</summary>
    public void Get(string url, object? query = null) => AddToPool(ct => GetAsync(url, query, ct));

    /// <summary>In a pool: <c>$pool-&gt;head($url, $query)</c>.</summary>
    public void Head(string url, object? query = null) => AddToPool(ct => HeadAsync(url, query, ct));

    /// <summary>In a pool: <c>$pool-&gt;post($url, $data)</c>.</summary>
    public void Post(string url, object? data = null) => AddToPool(ct => PostAsync(url, data, ct));

    /// <summary>In a pool: <c>$pool-&gt;put($url, $data)</c>.</summary>
    public void Put(string url, object? data = null) => AddToPool(ct => PutAsync(url, data, ct));

    /// <summary>In a pool: <c>$pool-&gt;patch($url, $data)</c>.</summary>
    public void Patch(string url, object? data = null) => AddToPool(ct => PatchAsync(url, data, ct));

    /// <summary>In a pool: <c>$pool-&gt;delete($url, $data)</c>.</summary>
    public void Delete(string url, object? data = null) => AddToPool(ct => DeleteAsync(url, data, ct));

    private void AddToPool(Func<CancellationToken, Task<ClientResponse>> send)
    {
        if (PoolSlot is not { } slot)
            throw new InvalidOperationException("Get, Post and the other verbs without Async add a request to a pool: use them on pool.As(...) or pool.Request(), or call GetAsync.");
        slot.Pool.Add(slot.Key, send);
    }

    // ------------------------------------------------------------------ sending

    private Task<ClientResponse> SendAsync(string method, string url, object? data, bool hasData, bool isQuery, CancellationToken ct, byte[]? preEncodedJson = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.StartsWith("http://", StringComparison.Ordinal) && !url.StartsWith("https://", StringComparison.Ordinal))
            url = (_baseUrl.TrimEnd('/') + "/" + url.TrimStart('/')).TrimStart('/');
        if (url.IndexOf('{', StringComparison.Ordinal) >= 0)
            url = UriTemplate.Expand(url, _urlParameters ?? (IReadOnlyDictionary<string, string>)EmptyUrlParameters);

        // Fast path: single try, no throw/before/after/middleware/sink/fake/events/multipart.
        if (_tries == 1
            && _throwCallback is null
            && _beforeSending is null
            && _afterResponse is null
            && _requestMiddleware is null
            && _responseMiddleware is null
            && _sink is null
            && _format != BodyFormat.Multipart
            && (!UsesGlobalMiddleware || (_factory.Options.RequestMiddlewares.Count == 0 && _factory.Options.ResponseMiddlewares.Count == 0))
            && (!TestingHooks.On || _factory.Fake is null)
            && !HasAnyEventListeners())
        {
            var prepared = PrepareSync(method, url, data, hasData, isQuery, preEncodedJson, copyHeaders: false);
            return SendDirectAsync(prepared, ct);
        }

        return SendWithPipelineAsync(method, url, data, hasData, isQuery, ct, preEncodedJson);
    }

    private static readonly Dictionary<string, string> EmptyUrlParameters = new(0, StringComparer.Ordinal);

    private bool HasAnyEventListeners() => _factory.HasAnyEventListeners();

    internal static ClientRequest BuildSimpleGetRequest(string url)
    {
        PhpArray? laravelData = url.IndexOf('?', StringComparison.Ordinal) is var mark and >= 0
            ? PhpArray.ParseQueryString(url[(mark + 1)..])
            : null;
        return new ClientRequest("GET", url, s_emptyHeaders, [], null, laravelData, s_emptyAttributes);
    }

    internal static Task<ClientResponse> SendSimpleGetAsync(HttpFactory factory, string url, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.StartsWith("http://", StringComparison.Ordinal) && !url.StartsWith("https://", StringComparison.Ordinal))
            url = url.TrimStart('/');
        if (url.IndexOf('{', StringComparison.Ordinal) >= 0)
            url = UriTemplate.Expand(url, EmptyUrlParameters);
        return SendTransportCoreAsync(
            factory,
            request: null,
            method: "GET",
            url: url,
            body: [],
            headers: s_emptyHeaders,
            authScheme: null,
            authParameter: null,
            acceptJson: false,
            defaultJsonContentType: false,
            verify: true,
            denyPrivate: false,
            timeoutDuration: s_defaultTimeout,
            connectTimeout: PrivateNetworkGuard.DefaultConnectTimeout,
            followRedirects: true,
            maxRedirects: 5,
            maxResponseSize: factory.Options.MaxResponseSize,
            truncateAt: RequestException.TruncateAt,
            attachRequest: true,
            headersValidated: true,
            ct);
    }

    private Task<ClientResponse> SendDirectAsync(Prepared prepared, CancellationToken ct)
    {
        var headers = prepared.Headers;
        if (_cookies is { Count: > 0 } && Uri.TryCreate(prepared.Url, UriKind.Absolute, out var target) && CookieMatches(target.Host))
        {
            headers = EnsureMutableHeaders(headers);
            headers.Add(new("Cookie", string.Join("; ", _cookies.Select(static c => c.Key + "=" + c.Value))));
        }
        var attributes = _attributes is { Count: > 0 } ? new Dictionary<string, object?>(_attributes, StringComparer.Ordinal) : s_emptyAttributes;
        var request = new ClientRequest(
            prepared.Method, prepared.Url, headers, prepared.Body, prepared.Parts, prepared.LaravelData, attributes,
            prepared.IsJsonBody, _authScheme, _authParameter, _acceptJson, prepared.DefaultJsonContentType);
        return TransportAsync(request, attachRequest: true, headersValidated: true, ct);
    }

    private List<KeyValuePair<string, string>> EnsureMutableHeaders(List<KeyValuePair<string, string>> headers)
        => ReferenceEquals(headers, s_emptyHeaders)
            ? new List<KeyValuePair<string, string>>(1)
            : ReferenceEquals(headers, _headers)
                ? new List<KeyValuePair<string, string>>(headers)
                : headers;

    private async Task<ClientResponse> SendWithPipelineAsync(string method, string url, object? data, bool hasData, bool isQuery, CancellationToken ct, byte[]? preEncodedJson)
    {
        // Laravel's retry(): one more try than there are delays, or the times given.
        var tries = _tries;
        var attempt = 0;
        bool? shouldRetry = null;
        while (true)
        {
            attempt++;
            try
            {
                var prepared = _format == BodyFormat.Multipart
                    ? await PrepareMultipartAsync(method, url, data, hasData, isQuery).ConfigureAwait(false)
                    : PrepareSync(method, url, data, hasData, isQuery, preEncodedJson, copyHeaders: tries > 1);
                var response = await AttemptAsync(prepared, ct).ConfigureAwait(false);
                if (response.Successful())
                    return response;

                try
                {
                    shouldRetry = _retryWhen is null || _retryWhen(response.ToException() ?? new RequestException(response, _truncateAt), this);
                }
                catch
                {
                    shouldRetry = false;
                    throw;
                }

                if (_throwCallback is not null && (_throwIf is null || _throwIf(response)))
                    response.Throw(_throwCallback);
                if (attempt < tries && shouldRetry == true)
                    response.Throw();
                if (tries > 1 && _retryThrow)
                    response.Throw();
                return response;
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var retry = shouldRetry ?? (_retryWhen is null || _retryWhen(error, this));
                shouldRetry = null;
                if (tries - attempt < 1 || !retry)
                    throw;
                var delay = _backoff is { } backoff && attempt - 1 < backoff.Length ? backoff[attempt - 1] : _sleep?.Invoke(attempt, error) ?? 0;
                if (delay > 0)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private readonly struct Prepared(string method, string url, List<KeyValuePair<string, string>> headers, byte[] body, List<ClientPart>? parts, PhpArray? laravelData, bool isJsonBody = false, bool defaultJsonContentType = false)
    {
        public string Method { get; } = method;
        public string Url { get; } = url;
        public List<KeyValuePair<string, string>> Headers { get; } = headers;
        public byte[] Body { get; } = body;
        public List<ClientPart>? Parts { get; } = parts;
        public PhpArray? LaravelData { get; } = laravelData;
        public bool IsJsonBody { get; } = isJsonBody;
        public bool DefaultJsonContentType { get; } = defaultJsonContentType;
    }

    private Prepared PrepareSync(string method, string url, object? data, bool hasData, bool isQuery, byte[]? preEncodedJson, bool copyHeaders)
    {
        List<KeyValuePair<string, string>> headers;
        if (_headers is { Count: > 0 })
        {
            if (copyHeaders)
            {
                headers = new List<KeyValuePair<string, string>>(_headers);
            }
            else
            {
                headers = _headers;
                _headersShared = true;
            }
        }
        else
        {
            headers = s_emptyHeaders;
        }
        var originalUrl = url;
        byte[] body = [];
        PhpArray? laravelData = null;
        var isJsonBody = false;
        var defaultJsonContentType = false;

        // The query: the request's own and withQueryParameters' replace the URL's query (Guzzle's query option).
        if (_query is not null || (isQuery && hasData))
        {
            var query = _query?.Clone();
            if (isQuery && hasData)
                query = query is null ? ClientData.ToPhp(data).Clone() : MergeReplace(query, ClientData.ToPhp(data));
            if (query is not null)
            {
                var hash = url.IndexOf('#', StringComparison.Ordinal);
                var fragment = hash < 0 ? string.Empty : url[hash..];
                var path = hash < 0 ? url : url[..hash];
                var mark = path.IndexOf('?', StringComparison.Ordinal);
                if (mark >= 0)
                    path = path[..mark];
                var built = query.BuildQuery();
                url = (built.Length == 0 ? path : path + "?" + built) + fragment;
            }
        }

        if (_format == BodyFormat.Body)
        {
            body = _pendingBody ?? [];
        }
        else if (!isQuery && hasData)
        {
            if (_format == BodyFormat.Form)
            {
                var form = ClientData.ToPhp(data);
                body = Encoding.UTF8.GetBytes(form.BuildFormQuery());
                laravelData = form;
            }
            else if (preEncodedJson is not null)
            {
                body = preEncodedJson;
                isJsonBody = true;
                // Guzzle's json option: application/json unless a Content-Type was set.
                defaultJsonContentType = !HasHeaderName(headers, "Content-Type");
            }
            else
            {
                // json_encode with PHP's default flags; an empty PHP array is [].
                var node = ClientData.ToJson(data);
                var json = node is null || node is JsonObject { Count: 0 } && data is not JsonNode
                    ? "[]"
                    : Response.EncodePhpJson(node, JsonEncodingOptions.Default);
                body = Encoding.UTF8.GetBytes(json);
                isJsonBody = true;
                laravelData = data is null ? null : ClientData.ToPhp(data is JsonNode ? data : node);
                // Guzzle's json option: application/json unless a Content-Type was set.
                defaultJsonContentType = !HasHeaderName(headers, "Content-Type");
            }
        }
        else
        {
            // parseRequestData: the call's own query (not withQueryParameters'), else a GET's query string as given.
            if (isQuery && hasData)
                laravelData = ClientData.ToPhp(data).Clone();
            if ((laravelData is null || laravelData.Count == 0) && method == "GET" && originalUrl.IndexOf('?', StringComparison.Ordinal) is var mark and >= 0)
                laravelData = PhpArray.ParseQueryString(originalUrl[(mark + 1)..]);
        }

        return new Prepared(method, url, headers, body, null, laravelData, isJsonBody, defaultJsonContentType);
    }

    private async Task<Prepared> PrepareMultipartAsync(string method, string url, object? data, bool hasData, bool isQuery)
    {
        var headers = _headers is { Count: > 0 } ? new List<KeyValuePair<string, string>>(_headers) : new List<KeyValuePair<string, string>>(1);
        var originalUrl = url;
        byte[] body = [];
        List<ClientPart>? parts = null;
        PhpArray? laravelData = null;

        if (_query is not null || (isQuery && hasData))
        {
            var query = _query?.Clone();
            if (isQuery && hasData)
                query = query is null ? ClientData.ToPhp(data).Clone() : MergeReplace(query, ClientData.ToPhp(data));
            if (query is not null)
            {
                var hash = url.IndexOf('#', StringComparison.Ordinal);
                var fragment = hash < 0 ? string.Empty : url[hash..];
                var path = hash < 0 ? url : url[..hash];
                var mark = path.IndexOf('?', StringComparison.Ordinal);
                if (mark >= 0)
                    path = path[..mark];
                var built = query.BuildQuery();
                url = (built.Length == 0 ? path : path + "?" + built) + fragment;
            }
        }

        if (!isQuery && (hasData || _files is { Count: > 0 }))
        {
            var fields = ClientData.ToPhp(data);
            parts = MultipartParts(fields);
            if (_files is { Count: > 0 })
                parts.AddRange(_files);
            var boundary = Guid.NewGuid().ToString("N");
            body = await EncodeMultipartAsync(parts, boundary).ConfigureAwait(false);
            headers.RemoveAll(static h => string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase));
            headers.Add(new("Content-Type", "multipart/form-data; boundary=" + boundary));
            laravelData = fields;
        }
        else
        {
            if (isQuery && hasData)
                laravelData = ClientData.ToPhp(data).Clone();
            if ((laravelData is null || laravelData.Count == 0) && method == "GET" && originalUrl.IndexOf('?', StringComparison.Ordinal) is var mark and >= 0)
                laravelData = PhpArray.ParseQueryString(originalUrl[(mark + 1)..]);
        }

        return new Prepared(method, url, headers, body, parts, laravelData);
    }

    private static bool HasHeaderName(List<KeyValuePair<string, string>> headers, string name)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            if (string.Equals(headers[i].Key, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private async Task<ClientResponse> AttemptAsync(Prepared prepared, CancellationToken ct)
    {
        var headers = prepared.Headers;
        if (_cookies is { Count: > 0 } && Uri.TryCreate(prepared.Url, UriKind.Absolute, out var target) && CookieMatches(target.Host))
        {
            headers = EnsureMutableHeaders(headers);
            headers.Add(new("Cookie", string.Join("; ", _cookies.Select(static c => c.Key + "=" + c.Value))));
        }
        var attributes = _attributes is { Count: > 0 } ? new Dictionary<string, object?>(_attributes, StringComparer.Ordinal) : s_emptyAttributes;
        var request = new ClientRequest(
            prepared.Method, prepared.Url, headers, prepared.Body, prepared.Parts, prepared.LaravelData, attributes,
            prepared.IsJsonBody, _authScheme, _authParameter, _acceptJson, prepared.DefaultJsonContentType);

        // Laravel's handler stack: beforeSending (and RequestSending), the middleware, the recorder, the stub.
        var events = _factory.Events;
        if (events is not null && events.HasListeners<RequestSending>())
            events.Dispatch(new RequestSending(request));
        if (_beforeSending is not null)
        {
            foreach (var callback in _beforeSending)
                request = callback(request, this) ?? request;
        }
        if (UsesGlobalMiddleware)
        {
            foreach (var middleware in _factory.Options.RequestMiddlewares)
                request = middleware(request);
        }
        if (_requestMiddleware is not null)
        {
            foreach (var middleware in _requestMiddleware)
                request = middleware(request);
        }

        var fake = TestingHooks.On ? _factory.Fake : null;
        ClientResponse response;
        try
        {
            ClientResponse? stub = null;
            if (fake is not null)
                stub = await fake.StubAsync(request, ct).ConfigureAwait(false);
            response = stub ?? await TransportAsync(request, attachRequest: false, headersValidated: false, ct).ConfigureAwait(false);
        }
        catch (ConnectionException failed)
        {
            fake?.Record(request, null);
            if (events is not null && events.HasListeners<ConnectionFailed>())
                events.Dispatch(new ConnectionFailed(request, failed));
            throw;
        }
        fake?.Record(request, response);

        if (UsesGlobalMiddleware)
        {
            foreach (var middleware in _factory.Options.ResponseMiddlewares)
                response = middleware(response);
        }
        if (_responseMiddleware is not null)
        {
            foreach (var middleware in _responseMiddleware)
                response = middleware(response);
        }
        response.Request ??= request;
        response.TruncateAt = _truncateAt;
        if (_sink is not null)
            await _sink.WriteAsync(response.BodyBytes, ct).ConfigureAwait(false);

        if (events is not null && events.HasListeners<ResponseReceived>())
            events.Dispatch(new ResponseReceived(request, response));
        if (_afterResponse is not null)
        {
            foreach (var callback in _afterResponse)
                response = callback(response) ?? response;
        }
        return response;
    }

    private bool CookieMatches(string host)
    {
        // Guzzle's SetCookie::matchesDomain: the domain itself or a subdomain; never by suffix for an IP address.
        var domain = _cookieDomain!.TrimStart('.');
        if (string.Equals(host, domain, StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(host, out _))
            return false;
        return host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpMethod ToHttpMethod(string method) => method switch
    {
        "GET" => HttpMethod.Get,
        "POST" => HttpMethod.Post,
        "PUT" => HttpMethod.Put,
        "PATCH" => HttpMethod.Patch,
        "DELETE" => HttpMethod.Delete,
        "HEAD" => HttpMethod.Head,
        "OPTIONS" => HttpMethod.Options,
        _ => new HttpMethod(method),
    };

    private Task<ClientResponse> TransportAsync(ClientRequest request, bool attachRequest, bool headersValidated, CancellationToken ct)
        => SendTransportCoreAsync(
            _factory, request, request.Method, request.Url, request.BodyBytes,
            request.RawHeaderList, request.FastAuthScheme, request.FastAuthParameter,
            request.FastAcceptJson, request.FastDefaultJsonContentType,
            _verify, _denyPrivate, _timeout, _connectTimeout,
            _followRedirects, _maxRedirects, _maxResponseSize, _truncateAt,
            attachRequest, headersValidated, ct);

    private const int ExactReadMaxBytes = 16 * 1024;
    private const string DefaultAcceptEncoding = "gzip, deflate, br";

    private static async Task<ClientResponse> SendTransportCoreAsync(
        HttpFactory factory,
        ClientRequest? request,
        string method,
        string url,
        byte[] body,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? authScheme,
        string? authParameter,
        bool acceptJson,
        bool defaultJsonContentType,
        bool verify,
        bool denyPrivate,
        TimeSpan timeoutDuration,
        TimeSpan connectTimeout,
        bool followRedirects,
        int maxRedirects,
        long? maxResponseSize,
        int? truncateAt,
        bool attachRequest,
        bool headersValidated,
        CancellationToken ct)
    {
        var client = factory.Use(verify, denyPrivate);
        CancellationTokenSource? linkedTimeout = null;
        CancellationTokenSource? pooledTimeout = null;
        CancellationToken token;
        if (timeoutDuration > TimeSpan.Zero)
        {
            if (ct.CanBeCanceled)
            {
                linkedTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedTimeout.CancelAfter(timeoutDuration);
                token = linkedTimeout.Token;
            }
            else if (timeoutDuration == s_defaultTimeout)
            {
                token = TimeoutTokenPool.GetDefault30sToken();
            }
            else
            {
                pooledTimeout = TimeoutTokenPool.Rent(timeoutDuration);
                token = pooledTimeout.Token;
            }
        }
        else
        {
            token = ct;
        }

        try
        {
            if (UriTemplate.ToRequestUri(url) is not { } uri)
                throw new ConnectionException($"The URL [{url}] is not an absolute http or https URL.");

            List<KeyValuePair<string, string>>? mutableHeaders = null;
            var redirects = 0;
            while (true)
            {
                using var message = new HttpRequestMessage(ToHttpMethod(method), uri);
                if (connectTimeout != PrivateNetworkGuard.DefaultConnectTimeout)
                    message.Options.Set(PrivateNetworkGuard.ConnectTimeoutOption, connectTimeout);
                if (body.Length > 0)
                {
                    message.Content = new ByteArrayContent(body);
                    if (defaultJsonContentType)
                        message.Content.Headers.ContentType = HeaderNames.ApplicationJson;
                }
                if (authScheme is not null)
                    message.Headers.Authorization = new AuthenticationHeaderValue(authScheme, authParameter);
                if (acceptJson)
                    message.Headers.Accept.Add(HeaderNames.AcceptJson);

                var hasAcceptEncoding = false;
                for (var i = 0; i < headers.Count; i++)
                {
                    var (name, value) = headers[i];
                    if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (body.Length == 0 && HeaderNames.IsContentHeader(name))
                        continue;
                    if (!hasAcceptEncoding && string.Equals(name, "Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                        hasAcceptEncoding = true;
                    HeaderNames.Add(message, name, value, headersValidated);
                }
                if (!hasAcceptEncoding)
                    message.Headers.TryAddWithoutValidation("Accept-Encoding", DefaultAcceptEncoding);

                HttpResponseMessage reply;
                try
                {
                    reply = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
                {
                    throw new ConnectionException($"Operation timed out after {(long)timeoutDuration.TotalMilliseconds} milliseconds for {uri}.", error);
                }
                catch (HttpRequestException error)
                {
                    throw new ConnectionException(error.Message + " for " + uri + ".", error);
                }

                using (reply)
                {
                    var status = (int)reply.StatusCode;
                    if (followRedirects && status is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location)
                    {
                        if (redirects >= maxRedirects)
                            throw new ConnectionException($"Will not follow more than {maxRedirects} redirects.");
                        var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                        if (next.Scheme is not ("http" or "https"))
                            throw new ConnectionException($"Redirect URI, {next}, does not use one of the allowed redirect protocols: http, https.");
                        // Guzzle: a 303, and a 301 or 302 when not strict, becomes a GET without a body.
                        if (status == 303 || status <= 302)
                        {
                            if (method is not ("GET" or "HEAD" or "OPTIONS"))
                                method = "GET";
                            body = [];
                        }
                        // Guzzle's UriComparator::isCrossOrigin: another host, scheme or port loses the credentials.
                        if (!string.Equals(next.Host, uri.Host, StringComparison.OrdinalIgnoreCase) || next.Scheme != uri.Scheme || next.Port != uri.Port)
                        {
                            authScheme = null;
                            authParameter = null;
                            if (headers.Count > 0)
                            {
                                mutableHeaders ??= new List<KeyValuePair<string, string>>(headers);
                                mutableHeaders.RemoveAll(static h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                                    || h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                                    || h.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
                                headers = mutableHeaders;
                            }
                        }
                        uri = next;
                        redirects++;
                        continue;
                    }

                    var limit = maxResponseSize;
                    var hasNoBody = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
                        || status is 204 or 304;
                    string? decompressedContentEncoding = null;
                    byte[] bytes;
                    if (hasNoBody)
                    {
                        bytes = [];
                    }
                    else
                    {
                        List<string>? encodingsToDecode = null;
                        if (reply.Content.Headers.NonValidated.TryGetValues("Content-Encoding", out var encodingValues))
                            encodingsToDecode = ParseSupportedEncodings(encodingValues, out decompressedContentEncoding);

                        if (encodingsToDecode is null)
                        {
                            var contentLength = reply.Content.Headers.ContentLength;
                            if (limit is { } max && contentLength > max)
                                throw new ResponseTooLargeException(max);

                            if (contentLength is 0 && reply.Headers.TransferEncodingChunked != true)
                            {
                                bytes = [];
                            }
                            else if (contentLength is > 0 and <= ExactReadMaxBytes && reply.Headers.TransferEncodingChunked != true)
                            {
                                // Safe exact-length read for small known-length bodies (capped at 16 KiB so a large
                                // Content-Length is never trusted for pre-allocation).
                                try
                                {
                                    using var stream = reply.Content.ReadAsStream(token);
                                    var exact = new byte[(int)contentLength.Value];
                                    var total = 0;
                                    while (total < exact.Length)
                                    {
                                        var read = await stream.ReadAsync(exact.AsMemory(total), token).ConfigureAwait(false);
                                        if (read == 0)
                                            break;
                                        total += read;
                                    }
                                    bytes = total == exact.Length ? exact : exact.AsSpan(0, total).ToArray();
                                }
                                catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
                                {
                                    throw new ConnectionException($"Operation timed out after {(long)timeoutDuration.TotalMilliseconds} milliseconds while reading the response.", error);
                                }
                                catch (HttpRequestException error)
                                {
                                    throw new ConnectionException(error.Message, error);
                                }
                                catch (IOException error)
                                {
                                    throw new ConnectionException(error.Message, error);
                                }
                            }
                            else
                            {
                                bytes = await ReadBodyStreamingAsync(reply, encodingsToDecode: null, limit, timeoutDuration, token, ct).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            bytes = await ReadBodyStreamingAsync(reply, encodingsToDecode, limit, timeoutDuration, token, ct).ConfigureAwait(false);
                        }
                    }

                    var clientResponse = new ClientResponse(status, bytes, reply.Headers, reply.Content.Headers, reply.ReasonPhrase, decompressedContentEncoding)
                    {
                        EffectiveUri = uri,
                    };
                    if (attachRequest)
                    {
                        if (request is not null)
                            clientResponse.Request = request;
                        else
                            clientResponse.SetLazyGetRequest(url);
                        clientResponse.TruncateAt = truncateAt;
                    }
                    return clientResponse;
                }
            }
        }
        finally
        {
            if (pooledTimeout is not null)
                TimeoutTokenPool.Return(pooledTimeout);
            else
                linkedTimeout?.Dispose();
        }
    }

    // Walks Content-Encoding tokens from outermost (last) to innermost, collecting supported encodings
    // (gzip, x-gzip, deflate, br) until hitting an unknown encoding, matching SocketsHttpHandler's DecompressionHandler.
    // Sets remainingContentEncoding to null when nothing is decoded, "" when all layers are decoded, or the comma-joined
    // undecoded layers when partially decoded (Content-Length is stripped whenever remainingContentEncoding is non-null).
    private static List<string>? ParseSupportedEncodings(HeaderStringValues headerValues, out string? remainingContentEncoding)
    {
        remainingContentEncoding = null;
        List<string>? tokens = null;
        foreach (var raw in headerValues)
        {
            foreach (var part in raw.Split(','))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0)
                    (tokens ??= new List<string>(2)).Add(trimmed);
            }
        }
        if (tokens is null || tokens.Count == 0)
            return null;

        List<string>? toDecode = null;
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            var token = tokens[i];
            if (string.Equals(token, "gzip", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "x-gzip", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "deflate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "br", StringComparison.OrdinalIgnoreCase))
            {
                (toDecode ??= new List<string>(tokens.Count)).Add(token);
            }
            else
            {
                break;
            }
        }

        if (toDecode is null)
            return null;
        var remainingCount = tokens.Count - toDecode.Count;
        remainingContentEncoding = remainingCount == 0
            ? string.Empty
            : string.Join(", ", tokens.GetRange(0, remainingCount));
        return toDecode;
    }

    private static async Task<byte[]> ReadBodyStreamingAsync(
        HttpResponseMessage reply,
        List<string>? encodingsToDecode,
        long? limit,
        TimeSpan timeoutDuration,
        CancellationToken token,
        CancellationToken caller)
    {
        try
        {
            Stream stream = reply.Content.ReadAsStream(token);
            try
            {
                if (encodingsToDecode is not null)
                {
                    for (var i = 0; i < encodingsToDecode.Count; i++)
                    {
                        var wrapped = await WrapDecompressionStreamAsync(stream, encodingsToDecode[i], token).ConfigureAwait(false);
                        if (wrapped is null)
                            return [];
                        stream = wrapped;
                    }
                }

                var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
                try
                {
                    var firstRead = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
                    if (firstRead == 0)
                        return [];
                    if (limit is { } mostFirst && firstRead > mostFirst)
                        throw new ResponseTooLargeException(mostFirst);

                    if (firstRead < chunk.Length)
                    {
                        var secondRead = await stream.ReadAsync(chunk.AsMemory(firstRead), token).ConfigureAwait(false);
                        if (secondRead == 0)
                            return chunk.AsSpan(0, firstRead).ToArray();
                        firstRead += secondRead;
                        if (limit is { } mostSecond && firstRead > mostSecond)
                            throw new ResponseTooLargeException(mostSecond);
                    }

                    using var buffer = new MemoryStream(Math.Max(firstRead * 2, 16 * 1024));
                    buffer.Write(chunk, 0, firstRead);
                    int read;
                    while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                    {
                        if (limit is { } most && buffer.Length + read > most)
                            throw new ResponseTooLargeException(most);
                        buffer.Write(chunk, 0, read);
                    }
                    return buffer.Length == buffer.Capacity && buffer.TryGetBuffer(out var seg) && seg.Offset == 0
                        ? seg.Array!
                        : buffer.ToArray();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }
            }
            finally
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (!caller.IsCancellationRequested)
        {
            throw new ConnectionException($"Operation timed out after {(long)timeoutDuration.TotalMilliseconds} milliseconds while reading the response.", error);
        }
        catch (HttpRequestException error)
        {
            throw new ConnectionException(error.Message, error);
        }
        catch (IOException error)
        {
            throw new ConnectionException(error.Message, error);
        }
    }

    private static async ValueTask<Stream?> WrapDecompressionStreamAsync(Stream source, string encoding, CancellationToken token)
    {
        var peek = new byte[2];
        var peeked = 0;
        while (peeked < 2)
        {
            var n = await source.ReadAsync(peek.AsMemory(peeked, 2 - peeked), token).ConfigureAwait(false);
            if (n == 0)
                break;
            peeked += n;
        }
        if (peeked == 0)
            return null;

        var replay = new PrependStream(source, peek, peeked);
        if (string.Equals(encoding, "gzip", StringComparison.OrdinalIgnoreCase)
            || string.Equals(encoding, "x-gzip", StringComparison.OrdinalIgnoreCase))
            return new GZipStream(replay, CompressionMode.Decompress, leaveOpen: false);
        if (string.Equals(encoding, "br", StringComparison.OrdinalIgnoreCase))
            return new BrotliStream(replay, CompressionMode.Decompress, leaveOpen: false);
        // RFC 9110 deflate is zlib-wrapped (RFC 1950); fall back to raw deflate (RFC 1951) like SocketsHttpHandler.
        var isZlib = peeked == 2 && (peek[0] & 0x0F) == 8 && (peek[0] >> 4) <= 7 && ((peek[0] * 256 + peek[1]) % 31) == 0;
        return isZlib
            ? new ZLibStream(replay, CompressionMode.Decompress, leaveOpen: false)
            : new DeflateStream(replay, CompressionMode.Decompress, leaveOpen: false);
    }

    private sealed class PrependStream(Stream inner, byte[] prefix, int prefixLength) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < prefixLength)
            {
                var take = Math.Min(count, prefixLength - _offset);
                Buffer.BlockCopy(prefix, _offset, buffer, offset, take);
                _offset += take;
                return take;
            }
            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefixLength)
            {
                var take = Math.Min(buffer.Length, prefixLength - _offset);
                prefix.AsSpan(_offset, take).CopyTo(buffer.Span);
                _offset += take;
                return ValueTask.FromResult(take);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // ------------------------------------------------------------------ helpers

    // A part's name and file name go into its Content-Disposition header: no control characters and no quotes, so
    // neither can end the header or add a parameter (Guzzle writes them unchecked; LaraNet is stricter).
    private static void CheckPart(string name, string? fileName, IReadOnlyDictionary<string, string>? headers)
    {
        HeaderValidation.CheckText("multipart part name", name, "\"");
        if (fileName is not null)
            HeaderValidation.CheckText("multipart file name", fileName, "\"");
        if (headers is not null)
        {
            foreach (var (headerName, value) in headers)
                HeaderValidation.Check(headerName, value);
        }
    }

    private List<KeyValuePair<string, string>> EnsureOwnedHeaders(int initialCapacity = 4)
    {
        if (_headers is null)
            return _headers = new List<KeyValuePair<string, string>>(initialCapacity);
        if (_headersShared)
        {
            _headers = new List<KeyValuePair<string, string>>(_headers);
            _headersShared = false;
        }
        return _headers;
    }

    private void SetHeader(string name, string value)
    {
        HeaderValidation.Check(name, value);
        if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
        {
            _authScheme = null;
            _authParameter = null;
        }
        else if (string.Equals(name, "Accept", StringComparison.OrdinalIgnoreCase))
        {
            _acceptJson = false;
        }
        var headers = EnsureOwnedHeaders();
        RemoveHeader(headers, name);
        headers.Add(new(name, value));
    }

    private static void RemoveHeader(List<KeyValuePair<string, string>> headers, string name)
    {
        for (var i = headers.Count - 1; i >= 0; i--)
        {
            if (string.Equals(headers[i].Key, name, StringComparison.OrdinalIgnoreCase))
                headers.RemoveAt(i);
        }
    }

    private void MaterializeFastHeaderIfColliding(string name)
    {
        if (_authScheme is not null && string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
        {
            EnsureOwnedHeaders().Add(new("Authorization", string.Concat(_authScheme, " ", _authParameter)));
            _authScheme = null;
            _authParameter = null;
        }
        else if (_acceptJson && string.Equals(name, "Accept", StringComparison.OrdinalIgnoreCase))
        {
            EnsureOwnedHeaders().Add(new("Accept", "application/json"));
            _acceptJson = false;
        }
    }

    private static bool IsAuthSchemeToken(string scheme)
    {
        for (var i = 0; i < scheme.Length; i++)
        {
            var c = scheme[i];
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~'))
                return false;
        }
        return true;
    }

    private static bool IsEmpty(object? data) => data switch
    {
        null => true,
        PhpArray array => array.Count == 0,
        JsonObject obj => obj.Count == 0,
        JsonArray array => array.Count == 0,
        string s => s.Length == 0,
        System.Collections.ICollection collection => collection.Count == 0,
        _ => false,
    };

    private static JsonNode? ToNode<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return JsonSerializer.SerializeToNode(value, typeInfo);
    }

    // Laravel's multipart body: scalars as fields, a list as name[] fields.
    private static List<ClientPart> MultipartParts(PhpArray fields)
    {
        var parts = new List<ClientPart>();
        foreach (var (key, value) in fields)
        {
            var name = Convert.ToString(key, CultureInfo.InvariantCulture)!;
            if (value is PhpArray list)
            {
                foreach (var (_, item) in list)
                    parts.Add(new ClientPart(name + "[]", Encoding.UTF8.GetBytes(item is null ? string.Empty : PhpArray.ScalarToString(item))));
            }
            else
            {
                parts.Add(new ClientPart(name, Encoding.UTF8.GetBytes(value is null ? string.Empty : PhpArray.ScalarToString(value))));
            }
        }
        return parts;
    }

    private static async Task<byte[]> EncodeMultipartAsync(List<ClientPart> parts, string boundary)
    {
        using var content = new MultipartFormDataContent(boundary);
        foreach (var part in parts)
        {
            CheckPart(part.Name, part.FileName, null);
            var item = new ByteArrayContent(part.Contents);
            if (part.Headers is { } extra)
            {
                foreach (var (name, value) in extra)
                {
                    HeaderValidation.Check(name, value);
                    item.Headers.TryAddWithoutValidation(name, value);
                }
            }
            if (part.FileName is null)
                content.Add(item, part.Name);
            else
                content.Add(item, part.Name, part.FileName);
        }
        return await content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    private static PhpArray MergeRecursive(PhpArray left, PhpArray right)
    {
        var result = left.Clone();
        foreach (var (key, value) in right)
        {
            if (key is long)
                result.Append(value);
            else
                result.Set(key, value);
        }
        return result;
    }

    private static PhpArray MergeReplace(PhpArray left, PhpArray right)
    {
        var result = left.Clone();
        foreach (var (key, value) in right)
            result.Set(key, value);
        return result;
    }
}

/// <summary>A response body longer than <see cref="PendingRequest.MaxResponseSize"/>.</summary>
public sealed class ResponseTooLargeException(long limit)
    : HttpClientException($"The response body is larger than the limit of {limit} bytes.")
{
    /// <summary>The limit.</summary>
    public long Limit { get; } = limit;
}

/// <summary>RFC 6570 level 2 URI templates, as Guzzle's <c>UriTemplate::expand</c> for <c>{name}</c> and <c>{+name}</c>.</summary>
internal static class UriTemplate
{
    public static string Expand(string template, IReadOnlyDictionary<string, string> values)
    {
        if (template.IndexOf('{', StringComparison.Ordinal) < 0)
            return template;
        var result = new StringBuilder(template.Length);
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf('{', i);
            if (open < 0)
            {
                result.Append(template, i, template.Length - i);
                break;
            }
            var close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                result.Append(template, i, template.Length - i);
                break;
            }
            result.Append(template, i, open - i);
            var expression = template.Substring(open + 1, close - open - 1);
            var reserved = expression.StartsWith('+');
            var name = reserved ? expression[1..] : expression;
            if (values.TryGetValue(name, out var value))
                result.Append(reserved ? EncodeReserved(value) : EncodeDotSegment(PhpArray.RawUrlEncode(value)));
            i = close + 1;
        }
        return result.ToString();
    }

    // A value that is a dot segment ("." or "..") would move the request to another path once a server or proxy
    // removes dot segments: its dots are sent percent-encoded, so the value stays one segment of data. rawurlencode
    // leaves dots alone, so this is the only change from Laravel's URL, and only for these two values.
    private static string EncodeDotSegment(string encoded)
        => encoded switch
        {
            "." => "%2E",
            ".." => "%2E%2E",
            _ => encoded,
        };

    /// <summary>
    /// The URI a request is sent to: characters a URI may not hold are percent-encoded as Guzzle's <c>Uri</c> encodes
    /// them (an existing <c>%XX</c> is kept), and the path is not canonicalized, so <c>..</c>, <c>.</c> and
    /// <c>%2e%2e</c> reach the server as written, as Guzzle sends them, instead of .NET removing dot segments before
    /// sending. Null when the URL is not an absolute http or https URL.
    /// </summary>
    private static readonly SearchValues<char> AuthorityEndChars = SearchValues.Create("/?#");

    public static Uri? ToRequestUri(string url)
    {
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return null;
        var authorityEnd = url.AsSpan(schemeEnd + 3).IndexOfAny(AuthorityEndChars);
        if (authorityEnd >= 0)
            authorityEnd += schemeEnd + 3;

        // Fast path: ASCII URI with no fragment, no chars needing percent-encoding, and no lone '%'.
        if (authorityEnd < 0 || IsAlreadyEncoded(url.AsSpan(authorityEnd)))
        {
            return Uri.TryCreate(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var fastUri)
                && fastUri.IsAbsoluteUri && fastUri.Scheme is "http" or "https"
                ? fastUri
                : null;
        }

        var prefix = url[..authorityEnd];
        var rest = url[authorityEnd..];
        var hash = rest.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
            rest = rest[..hash]; // the fragment is never sent
        var builder = new StringBuilder(url.Length + 16).Append(prefix);
        foreach (var b in Encoding.UTF8.GetBytes(rest))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || "-._~!$&'()*+,;=:@/?%".Contains(c, StringComparison.Ordinal)))
                builder.Append(c);
            else
                builder.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 0xF]);
        }
        // A '%' not followed by two hex digits is encoded, as Guzzle's filterPath does.
        var text = FixLonePercents(builder.ToString(), prefix.Length);
        if (!Uri.TryCreate(text, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var uri)
            || !uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https"))
            return null;
        return uri;
    }

    private static bool IsAlreadyEncoded(ReadOnlySpan<char> rest)
    {
        for (var i = 0; i < rest.Length; i++)
        {
            var c = rest[i];
            if (c >= 0x80 || c == '#')
                return false;
            if (c == '%')
            {
                if (i + 2 >= rest.Length || !char.IsAsciiHexDigit(rest[i + 1]) || !char.IsAsciiHexDigit(rest[i + 2]))
                    return false;
                continue;
            }
            if (!char.IsAsciiLetterOrDigit(c) && !"-._~!$&'()*+,;=:@/?".Contains(c, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string FixLonePercents(string text, int from)
    {
        if (text.IndexOf('%', from) < 0)
            return text;
        var builder = new StringBuilder(text.Length + 8).Append(text, 0, from);
        for (var i = from; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%' && !(i + 2 < text.Length && char.IsAsciiHexDigit(text[i + 1]) && char.IsAsciiHexDigit(text[i + 2])))
                builder.Append("%25");
            else
                builder.Append(c);
        }
        return builder.ToString();
    }

    // {+var}: reserved and unreserved characters stay; everything else is percent-encoded. A segment that is a dot
    // segment, written or percent-encoded, has its dots encoded, so a value never climbs out of its place in the path.
    private static string EncodeReserved(string value)
    {
        var segments = value.Split('/');
        for (var s = 0; s < segments.Length; s++)
        {
            var decoded = Uri.UnescapeDataString(segments[s]);
            if (decoded is "." or "..")
                segments[s] = decoded == "." ? "%2E" : "%2E%2E";
        }
        return EncodeReservedCore(string.Join('/', segments));
    }

    private static string EncodeReservedCore(string value)
    {
        const string allowed = ":/?#[]@!$&'()*+,;=-._~%";
        var result = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') || allowed.Contains((char)b, StringComparison.Ordinal))
                result.Append((char)b);
            else
                result.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 0xF]);
        }
        return result.ToString();
    }
}
