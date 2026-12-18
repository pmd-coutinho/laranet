using System.Globalization;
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

    private readonly HttpFactory _factory;
    private readonly List<KeyValuePair<string, string>> _headers = [];
    private readonly List<ClientPart> _files = [];
    private readonly Dictionary<string, string> _urlParameters = new(StringComparer.Ordinal);
    private readonly List<Func<ClientRequest, PendingRequest, ClientRequest?>> _beforeSending = [];
    private readonly List<Func<ClientResponse, ClientResponse?>> _afterResponse = [];
    private readonly List<Func<ClientRequest, ClientRequest>> _requestMiddleware = [];
    private readonly List<Func<ClientResponse, ClientResponse>> _responseMiddleware = [];
    private readonly Dictionary<string, object?> _attributes = new(StringComparer.Ordinal);
    private BodyFormat _format = BodyFormat.Json;
    private byte[]? _pendingBody;
    private string _baseUrl = string.Empty;
    private PhpArray? _query;
    private List<KeyValuePair<string, string>>? _cookies;
    private string? _cookieDomain;
    private TimeSpan _timeout = TimeSpan.FromSeconds(30);
    private TimeSpan _connectTimeout = TimeSpan.FromSeconds(10);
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
        _files.Add(new ClientPart(name, contents, fileName, headers));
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
        foreach (var (key, value) in parameters)
            _urlParameters[key] = value;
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
        _headers.AddRange(list);
        return this;
    }

    /// <summary><c>withHeader($name, $value)</c>.</summary>
    public PendingRequest WithHeader(string name, string value)
    {
        HeaderValidation.Check(name, value);
        _headers.Add(new(name, value));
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
    public PendingRequest AcceptJson() => Accept("application/json");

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
        SetHeader("Authorization", (type + " " + token).Trim());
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
        _beforeSending.Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary><c>beforeSending($callback)</c> that only looks.</summary>
    public PendingRequest BeforeSending(Action<ClientRequest> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _beforeSending.Add((request, _) => { callback(request); return null; });
        return this;
    }

    /// <summary><c>afterResponse($callback)</c>: sees (and may replace) every response.</summary>
    public PendingRequest AfterResponse(Func<ClientResponse, ClientResponse?> callback)
    {
        _afterResponse.Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary><c>withRequestMiddleware($middleware)</c>.</summary>
    public PendingRequest WithRequestMiddleware(Func<ClientRequest, ClientRequest> middleware)
    {
        _requestMiddleware.Add(middleware ?? throw new ArgumentNullException(nameof(middleware)));
        return this;
    }

    /// <summary><c>withResponseMiddleware($middleware)</c>.</summary>
    public PendingRequest WithResponseMiddleware(Func<ClientResponse, ClientResponse> middleware)
    {
        _responseMiddleware.Add(middleware ?? throw new ArgumentNullException(nameof(middleware)));
        return this;
    }

    /// <summary><c>withAttributes([...])</c>: values the recorded request carries (<c>attributes()</c>).</summary>
    public PendingRequest WithAttributes(IEnumerable<KeyValuePair<string, object?>> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        foreach (var (key, value) in attributes)
            _attributes[key] = value;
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

    /// <summary><c>post($url, $data)</c> with a value serialized through a source-generated contract.</summary>
    public Task<ClientResponse> PostAsync<T>(string url, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
        => SendAsync("POST", url, ToNode(value, typeInfo), hasData: true, isQuery: false, ct);

    /// <summary><c>put($url, $data)</c>.</summary>
    public Task<ClientResponse> PutAsync(string url, object? data = null, CancellationToken ct = default)
        => SendAsync("PUT", url, data, hasData: true, isQuery: false, ct);

    /// <summary><c>put($url, $data)</c> with a value serialized through a source-generated contract.</summary>
    public Task<ClientResponse> PutAsync<T>(string url, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
        => SendAsync("PUT", url, ToNode(value, typeInfo), hasData: true, isQuery: false, ct);

    /// <summary><c>patch($url, $data)</c>.</summary>
    public Task<ClientResponse> PatchAsync(string url, object? data = null, CancellationToken ct = default)
        => SendAsync("PATCH", url, data, hasData: true, isQuery: false, ct);

    /// <summary><c>patch($url, $data)</c> with a value serialized through a source-generated contract.</summary>
    public Task<ClientResponse> PatchAsync<T>(string url, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default)
        => SendAsync("PATCH", url, ToNode(value, typeInfo), hasData: true, isQuery: false, ct);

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

    private async Task<ClientResponse> SendAsync(string method, string url, object? data, bool hasData, bool isQuery, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.StartsWith("http://", StringComparison.Ordinal) && !url.StartsWith("https://", StringComparison.Ordinal))
            url = (_baseUrl.TrimEnd('/') + "/" + url.TrimStart('/')).TrimStart('/');
        url = UriTemplate.Expand(url, _urlParameters);

        // Laravel's retry(): one more try than there are delays, or the times given.
        var tries = _tries;
        var attempt = 0;
        bool? shouldRetry = null;
        while (true)
        {
            attempt++;
            try
            {
                var prepared = await PrepareAsync(method, url, data, hasData, isQuery).ConfigureAwait(false);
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

    private sealed record Prepared(string Method, string Url, List<KeyValuePair<string, string>> Headers, byte[] Body, List<ClientPart>? Parts, PhpArray LaravelData);

    private async Task<Prepared> PrepareAsync(string method, string url, object? data, bool hasData, bool isQuery)
    {
        var headers = new List<KeyValuePair<string, string>>(_headers);
        var originalUrl = url;
        byte[] body = [];
        List<ClientPart>? parts = null;
        PhpArray laravelData;

        // The query: the request's own and withQueryParameters' replace the URL's query (Guzzle's query option).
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

        if (_format == BodyFormat.Body)
        {
            body = _pendingBody ?? [];
            laravelData = new PhpArray();
        }
        else if (!isQuery && hasData || _files.Count > 0 && !isQuery)
        {
            switch (_format)
            {
                case BodyFormat.Form:
                {
                    var form = ClientData.ToPhp(data);
                    body = Encoding.UTF8.GetBytes(form.BuildFormQuery());
                    laravelData = form;
                    break;
                }
                case BodyFormat.Multipart:
                {
                    var fields = ClientData.ToPhp(data);
                    parts = MultipartParts(fields);
                    parts.AddRange(_files);
                    var boundary = Guid.NewGuid().ToString("N");
                    body = await EncodeMultipartAsync(parts, boundary).ConfigureAwait(false);
                    headers.RemoveAll(static h => string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase));
                    headers.Add(new("Content-Type", "multipart/form-data; boundary=" + boundary));
                    laravelData = fields;
                    break;
                }
                default:
                {
                    // json_encode with PHP's default flags; an empty PHP array is [].
                    var node = ClientData.ToJson(data);
                    var json = node is null || node is JsonObject { Count: 0 } && data is not JsonNode
                        ? "[]"
                        : Response.EncodePhpJson(node, JsonEncodingOptions.Default);
                    body = Encoding.UTF8.GetBytes(json);
                    laravelData = data is null ? new PhpArray() : ClientData.ToPhp(data is JsonNode ? data : node);
                    // Guzzle's json option: application/json unless a Content-Type was set.
                    if (!headers.Exists(static h => string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)))
                        headers.Add(new("Content-Type", "application/json"));
                    break;
                }
            }
        }
        else
        {
            // parseRequestData: the call's own query (not withQueryParameters'), else a GET's query string as given.
            laravelData = isQuery && hasData ? ClientData.ToPhp(data).Clone() : new PhpArray();
            if (laravelData.Count == 0 && method == "GET" && originalUrl.IndexOf('?', StringComparison.Ordinal) is var mark and >= 0)
                laravelData = PhpArray.ParseQueryString(originalUrl[(mark + 1)..]);
        }

        return new Prepared(method, url, headers, body, parts, laravelData);
    }

    private async Task<ClientResponse> AttemptAsync(Prepared prepared, CancellationToken ct)
    {
        var headers = new List<KeyValuePair<string, string>>(prepared.Headers);
        if (_cookies is { Count: > 0 } && Uri.TryCreate(prepared.Url, UriKind.Absolute, out var target) && CookieMatches(target.Host))
            headers.Add(new("Cookie", string.Join("; ", _cookies.Select(static c => c.Key + "=" + c.Value))));
        var attributes = new Dictionary<string, object?>(_attributes, StringComparer.Ordinal);
        var request = new ClientRequest(prepared.Method, prepared.Url, headers, prepared.Body, prepared.Parts, prepared.LaravelData, attributes);

        // Laravel's handler stack: beforeSending (and RequestSending), the middleware, the recorder, the stub.
        var events = _factory.Events;
        if (events is not null && events.HasListeners<RequestSending>())
            events.Dispatch(new RequestSending(request));
        foreach (var callback in _beforeSending)
            request = callback(request, this) ?? request;
        if (UsesGlobalMiddleware)
        {
            foreach (var middleware in _factory.Options.RequestMiddlewares)
                request = middleware(request);
        }
        foreach (var middleware in _requestMiddleware)
            request = middleware(request);

        var fake = TestingHooks.On ? _factory.Fake : null;
        ClientResponse response;
        try
        {
            ClientResponse? stub = null;
            if (fake is not null)
                stub = await fake.StubAsync(request, ct).ConfigureAwait(false);
            response = stub ?? await TransportAsync(request, ct).ConfigureAwait(false);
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
        foreach (var middleware in _responseMiddleware)
            response = middleware(response);
        response.Request ??= request;
        response.TruncateAt = _truncateAt;
        if (_sink is not null)
            await _sink.WriteAsync(response.BodyBytes, ct).ConfigureAwait(false);

        if (events is not null && events.HasListeners<ResponseReceived>())
            events.Dispatch(new ResponseReceived(request, response));
        foreach (var callback in _afterResponse)
            response = callback(response) ?? response;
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

    private async Task<ClientResponse> TransportAsync(ClientRequest request, CancellationToken ct)
    {
        var client = HttpFactory.ClientFor(_verify, _denyPrivate);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_timeout > TimeSpan.Zero)
            timeout.CancelAfter(_timeout);

        if (UriTemplate.ToRequestUri(request.Url) is not { } uri)
            throw new ConnectionException($"The URL [{request.Url}] is not an absolute http or https URL.");

        var method = request.Method;
        var body = request.BodyBytes;
        var headers = request.HeaderList.ToList();
        var redirects = 0;
        while (true)
        {
            using var message = new HttpRequestMessage(new HttpMethod(method), uri);
            message.Options.Set(PrivateNetworkGuard.ConnectTimeoutOption, _connectTimeout);
            if (body.Length > 0)
                message.Content = new ByteArrayContent(body);
            foreach (var (name, value) in headers)
            {
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (body.Length == 0 && HeaderNames.IsContentHeader(name))
                    continue;
                HeaderNames.Add(message, name, value);
            }

            HttpResponseMessage reply;
            try
            {
                reply = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
            {
                throw new ConnectionException($"Operation timed out after {(long)_timeout.TotalMilliseconds} milliseconds for {uri}.", error);
            }
            catch (HttpRequestException error)
            {
                throw new ConnectionException(error.Message + " for " + uri + ".", error);
            }

            using (reply)
            {
                var status = (int)reply.StatusCode;
                if (_followRedirects && status is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location)
                {
                    if (redirects >= _maxRedirects)
                        throw new ConnectionException($"Will not follow more than {_maxRedirects} redirects.");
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
                        headers.RemoveAll(static h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                            || h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                            || h.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
                    }
                    uri = next;
                    redirects++;
                    continue;
                }

                var bytes = await ReadBodyAsync(reply, timeout.Token, ct).ConfigureAwait(false);
                return new ClientResponse(status, bytes, HeaderNames.Read(reply), reply.ReasonPhrase) { EffectiveUri = uri };
            }
        }
    }

    private async Task<byte[]> ReadBodyAsync(HttpResponseMessage reply, CancellationToken token, CancellationToken caller)
    {
        var limit = _maxResponseSize;
        if (limit is { } max && reply.Content.Headers.ContentLength > max)
            throw new ResponseTooLargeException(max);
        try
        {
            await using var stream = await reply.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
            {
                if (limit is { } most && buffer.Length + read > most)
                    throw new ResponseTooLargeException(most);
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (OperationCanceledException error) when (!caller.IsCancellationRequested)
        {
            throw new ConnectionException($"Operation timed out after {(long)_timeout.TotalMilliseconds} milliseconds while reading the response.", error);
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

    private void SetHeader(string name, string value)
    {
        HeaderValidation.Check(name, value);
        _headers.RemoveAll(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));
        _headers.Add(new(name, value));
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
    public static Uri? ToRequestUri(string url)
    {
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return null;
        var authorityEnd = url.IndexOfAny(['/', '?', '#'], schemeEnd + 3);
        var prefix = authorityEnd < 0 ? url : url[..authorityEnd];
        var rest = authorityEnd < 0 ? string.Empty : url[authorityEnd..];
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
