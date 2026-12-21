using System.Collections;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Pagination;

namespace LaraNet.Core.Http.Client;

/// <summary>A part of a multipart request: Laravel's <c>attach($name, $contents, $filename, $headers)</c> or a field.</summary>
public sealed record ClientPart(string Name, byte[] Contents, string? FileName = null, IReadOnlyDictionary<string, string>? Headers = null)
{
    /// <summary>The contents as UTF-8 text.</summary>
    public string Text => Encoding.UTF8.GetString(Contents);
}

/// <summary>
/// An outgoing request as Laravel's <c>Illuminate\Http\Client\Request</c> shows it: to <c>beforeSending</c>, request
/// middleware, the fake's stubs and assertions (<c>Http::assertSent(fn (Request $request) =&gt; ...)</c>). Header names
/// compare case-insensitively.
/// </summary>
public sealed class ClientRequest
{
    private readonly List<KeyValuePair<string, string>> _headers;
    private List<KeyValuePair<string, string>>? _materializedHeaders;
    private readonly bool _isJsonBody;
    private readonly string? _authScheme;
    private readonly string? _authParameter;
    private readonly bool _acceptJson;
    private readonly bool _defaultJsonContentType;
    private PhpArray? _data;

    internal ClientRequest(string method, string url, List<KeyValuePair<string, string>> headers, byte[] body,
        IReadOnlyList<ClientPart>? parts, PhpArray? laravelData, IReadOnlyDictionary<string, object?> attributes,
        bool isJsonBody = false, string? authScheme = null, string? authParameter = null, bool acceptJson = false, bool defaultJsonContentType = false)
    {
        Method = method;
        Url = url;
        _headers = headers;
        BodyBytes = body;
        Parts = parts;
        LaravelData = laravelData;
        RequestAttributes = attributes;
        _isJsonBody = isJsonBody;
        _authScheme = authScheme;
        _authParameter = authParameter;
        _acceptJson = acceptJson;
        _defaultJsonContentType = defaultJsonContentType;
    }

    /// <summary>The method, upper case (<c>method()</c>).</summary>
    public string Method { get; }

    /// <summary>The full URL with its query (<c>url()</c>).</summary>
    public string Url { get; }

    /// <summary>The body bytes (for a multipart request, the encoded parts).</summary>
    public byte[] BodyBytes { get; }

    /// <summary>The parts of a multipart request, or null.</summary>
    public IReadOnlyList<ClientPart>? Parts { get; }

    internal PhpArray? LaravelData { get; }

    internal IReadOnlyDictionary<string, object?> RequestAttributes { get; }

    internal string? FastAuthScheme => _authScheme;
    internal string? FastAuthParameter => _authParameter;
    internal bool FastAcceptJson => _acceptJson;
    internal bool FastDefaultJsonContentType => _defaultJsonContentType;
    internal IReadOnlyList<KeyValuePair<string, string>> RawHeaderList => _headers;

    internal IReadOnlyList<KeyValuePair<string, string>> HeaderList => EnsureMaterializedHeaders();

    private List<KeyValuePair<string, string>> EnsureMaterializedHeaders()
    {
        if (_authScheme is null && !_acceptJson && !_defaultJsonContentType)
            return _headers;
        if (_materializedHeaders is { } materialized)
            return materialized;
        var extra = (_authScheme is not null ? 1 : 0) + (_acceptJson ? 1 : 0) + (_defaultJsonContentType ? 1 : 0);
        var list = new List<KeyValuePair<string, string>>(_headers.Count + extra);
        list.AddRange(_headers);
        if (_authScheme is not null)
            list.Add(new("Authorization", string.Concat(_authScheme, " ", _authParameter)));
        if (_acceptJson)
            list.Add(new("Accept", "application/json"));
        if (_defaultJsonContentType)
            list.Add(new("Content-Type", "application/json"));
        return Interlocked.CompareExchange(ref _materializedHeaders, list, null) ?? list;
    }

    /// <summary><c>body()</c>: the body as UTF-8 text.</summary>
    public string Body() => Encoding.UTF8.GetString(BodyBytes);

    /// <summary><c>headers()</c>: every header with its values.</summary>
    public IReadOnlyDictionary<string, string[]> Headers()
    {
        var headers = EnsureMaterializedHeaders();
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
            result[name] = result.TryGetValue(name, out var values) ? [.. values, value] : [value];
        return result;
    }

    /// <summary><c>header($name)</c>: the header's values (empty when missing).</summary>
    public string[] Header(string name)
    {
        var headers = EnsureMaterializedHeaders();
        var values = new List<string>();
        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                values.Add(value);
        }
        return [.. values];
    }

    /// <summary><c>hasHeader($name, $value)</c>: the header is present, and has <paramref name="value"/> when one is given.</summary>
    public bool HasHeader(string name, string? value = null)
    {
        var values = Header(name);
        if (values.Length == 0)
            return false;
        return value is null || values.Contains(value, StringComparer.Ordinal);
    }

    /// <summary><c>hasHeaders([...])</c>: every header is present with its value.</summary>
    public bool HasHeaders(IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers)
        {
            if (!HasHeader(name, value))
                return false;
        }
        return true;
    }

    /// <summary><c>isForm()</c>: the content type is <c>application/x-www-form-urlencoded</c>.</summary>
    public bool IsForm() => HasHeader("Content-Type", "application/x-www-form-urlencoded");

    /// <summary><c>isJson()</c>: the content type contains <c>json</c>.</summary>
    public bool IsJson()
        => Header("Content-Type") is [var type, ..] && type.Contains("json", StringComparison.Ordinal);

    /// <summary><c>isMultipart()</c>: the content type contains <c>multipart</c>.</summary>
    public bool IsMultipart()
        => Header("Content-Type") is [var type, ..] && type.Contains("multipart", StringComparison.Ordinal);

    /// <summary>
    /// <c>data()</c>: the form data given (else the form body as <c>parse_str</c> reads it), the JSON body as <c>json_decode($body, true)</c>, or
    /// the data a multipart request was given.
    /// </summary>
    public PhpArray Data()
    {
        if (_data is not null)
            return _data;
        // parameters(): the data the request was given, else parse_str($body).
        if (IsForm())
            return _data = LaravelData is { Count: > 0 } form ? form : PhpArray.ParseQueryString(Body());
        // Laravel's json(): the data the request was given (a GET's query too), else the decoded body.
        if (IsJson() || _isJsonBody)
            return _data = LaravelData is { Count: > 0 } given ? given : JsonToPhp(BodyBytes) as PhpArray ?? new PhpArray();
        return _data = LaravelData ?? new PhpArray();
    }

    /// <summary><c>$request['key']</c>: a value of <see cref="Data"/>.</summary>
    public object? this[string key] => Data()[key];

    /// <summary><c>hasFile($name, $value, $filename)</c>: a multipart part with that name (and contents and file name when given).</summary>
    public bool HasFile(string name, string? value = null, string? fileName = null)
    {
        if (Parts is null)
            return false;
        foreach (var part in Parts)
        {
            if (part.Name == name && (value is null || part.Text == value) && (fileName is null || part.FileName == fileName))
                return true;
        }
        return false;
    }

    /// <summary><c>attributes()</c>: the values given to <c>WithAttributes</c>.</summary>
    public IReadOnlyDictionary<string, object?> Attributes() => RequestAttributes;

    /// <summary>A copy with a header set (replacing that name), for request middleware.</summary>
    public ClientRequest WithHeader(string name, string value)
    {
        HeaderValidation.Check(name, value);
        var current = EnsureMaterializedHeaders();
        var headers = new List<KeyValuePair<string, string>>(current.Count + 1);
        foreach (var header in current)
        {
            if (!string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                headers.Add(header);
        }
        headers.Add(new(name, value));
        return new ClientRequest(Method, Url, headers, BodyBytes, Parts, LaravelData, RequestAttributes, _isJsonBody);
    }

    /// <summary>A copy without a header, for request middleware.</summary>
    public ClientRequest WithoutHeader(string name)
    {
        var current = EnsureMaterializedHeaders();
        var headers = current.Where(h => !string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return new ClientRequest(Method, Url, headers, BodyBytes, Parts, LaravelData, RequestAttributes, _isJsonBody);
    }

    /// <summary>A copy sent to another URL, for request middleware.</summary>
    public ClientRequest WithUrl(string url)
        => new(Method, url ?? throw new ArgumentNullException(nameof(url)), [.. EnsureMaterializedHeaders()], BodyBytes, Parts, LaravelData, RequestAttributes, _isJsonBody);

    // json_decode($json, true): objects and arrays to PhpArray, integers to long, other numbers to double.
    internal static object? JsonToPhp(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 512 });
            using var document = JsonDocument.ParseValue(ref reader);
            return ToPhp(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object? ToPhp(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var array = new PhpArray();
                foreach (var property in element.EnumerateObject())
                    array.Set(property.Name, ToPhp(property.Value));
                return array;
            }
            case JsonValueKind.Array:
            {
                var array = new PhpArray();
                foreach (var item in element.EnumerateArray())
                    array.Append(ToPhp(item));
                return array;
            }
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                // (object) on the integer branch: without it the conditional is a double, and 5 would come back as 5.0.
                return element.TryGetInt64(out var integer) ? (object)integer : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }
}

/// <summary>
/// Laravel's <c>Illuminate\Http\Client\Response</c>: the status, headers and body of a response, read in full (or written
/// to a sink), with the status helpers and the <c>throw</c> family.
/// </summary>
public sealed class ClientResponse
{
    private List<KeyValuePair<string, string>>? _headers;
    private readonly HttpResponseHeaders? _responseHeaders;
    private readonly HttpContentHeaders? _contentHeaders;
    // null = no decompression occurred; "" = all encodings decoded (strip CE & CL); non-empty = partial decode (strip CL, expose remaining CE).
    private readonly string? _decompressedContentEncoding;
    private ClientRequest? _request;
    private string? _lazyGetUrl;
    private JsonNode? _json;
    private bool _jsonRead;

    /// <summary>A response, as a request middleware or a fake builds one.</summary>
    public ClientResponse(int status, byte[]? body = null, IEnumerable<KeyValuePair<string, string>>? headers = null, string? reason = null)
    {
        Status = status;
        BodyBytes = body ?? [];
        _headers = headers is null ? [] : [.. headers];
        ReasonPhrase = reason ?? GuzzlePhrases.For(status);
    }

    internal ClientResponse(int status, byte[] body, HttpResponseHeaders responseHeaders, HttpContentHeaders? contentHeaders, string? reason, string? decompressedContentEncoding = null)
    {
        Status = status;
        BodyBytes = body;
        _responseHeaders = responseHeaders;
        _contentHeaders = contentHeaders;
        _decompressedContentEncoding = decompressedContentEncoding;
        ReasonPhrase = reason ?? GuzzlePhrases.For(status);
    }

    /// <summary><c>status()</c>.</summary>
    public int Status { get; }

    /// <summary><c>reason()</c>.</summary>
    public string ReasonPhrase { get; }

    /// <summary>The body bytes.</summary>
    public byte[] BodyBytes { get; }

    /// <summary><c>effectiveUri()</c>: the URL that answered, after redirects.</summary>
    public Uri? EffectiveUri { get; internal set; }

    /// <summary>The request that was sent (Laravel's <c>$response-&gt;transferStats-&gt;getRequest()</c>).</summary>
    public ClientRequest? Request
    {
        get
        {
            if (Volatile.Read(ref _request) is { } existing)
                return existing;
            if (Volatile.Read(ref _lazyGetUrl) is not { } url)
                return null;
            var built = PendingRequest.BuildSimpleGetRequest(url);
            return Interlocked.CompareExchange(ref _request, built, null) ?? built;
        }
        internal set
        {
            Volatile.Write(ref _request, value);
            Volatile.Write(ref _lazyGetUrl, null);
        }
    }

    internal void SetLazyGetRequest(string url) => Volatile.Write(ref _lazyGetUrl, url);

    internal int? TruncateAt { get; set; } = RequestException.TruncateAt;

    internal IReadOnlyList<KeyValuePair<string, string>> HeaderList => EnsureHeaders();

    private List<KeyValuePair<string, string>> EnsureHeaders()
    {
        if (_headers is { } existing)
            return existing;
        var list = _responseHeaders is not null
            ? HeaderNames.ReadList(_responseHeaders, _contentHeaders, _decompressedContentEncoding)
            : [];
        return Interlocked.CompareExchange(ref _headers, list, null) ?? list;
    }

    /// <summary><c>body()</c>: the body as UTF-8 text.</summary>
    public string Body() => Encoding.UTF8.GetString(BodyBytes);

    /// <summary><c>json()</c>: the decoded body, or null when it is not JSON.</summary>
    public JsonNode? Json()
    {
        if (!_jsonRead)
        {
            _jsonRead = true;
            try
            {
                _json = BodyBytes.Length == 0 ? null : JsonNode.Parse(BodyBytes, documentOptions: new JsonDocumentOptions { MaxDepth = 512 });
            }
            catch (JsonException)
            {
                _json = null;
            }
        }
        return _json;
    }

    /// <summary><c>json($key, $default)</c>: a value by dot notation (<c>data.0.name</c>), or <paramref name="default"/>.</summary>
    public JsonNode? Json(string key, JsonNode? @default = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var node = Json();
        foreach (var segment in key.Split('.'))
        {
            node = node switch
            {
                JsonObject obj => obj.TryGetPropertyValue(segment, out var value) ? value : null,
                JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => null,
            };
            if (node is null)
                return @default;
        }
        return node;
    }

    /// <summary><c>object()</c> with a type: the body deserialized through a source-generated contract.</summary>
    public T? Json<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return BodyBytes.Length == 0 ? default : JsonSerializer.Deserialize(BodyBytes, typeInfo);
    }

    /// <summary><c>collect($key)</c>: the values of the body (or of <paramref name="key"/>) as a list; empty when not JSON.</summary>
    public IReadOnlyList<JsonNode?> Collect(string? key = null)
    {
        var node = key is null ? Json() : Json(key);
        return node switch
        {
            JsonArray array => [.. array],
            JsonObject obj => [.. obj.Select(static p => p.Value)],
            null => [],
            _ => [node],
        };
    }

    /// <summary><c>$response['key']</c>.</summary>
    public JsonNode? this[string key] => Json(key);

    /// <summary><c>header($name)</c>: the first value, or an empty string.</summary>
    public string Header(string name)
    {
        if (_headers is null && _responseHeaders is not null)
        {
            if (_responseHeaders.NonValidated.TryGetValues(name, out var responseValues))
            {
                foreach (var value in responseValues)
                    return value;
            }
            if (_contentHeaders is not null)
            {
                if (_decompressedContentEncoding is not null)
                {
                    if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        return string.Empty;
                    if (string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase))
                        return _decompressedContentEncoding;
                }
                if (_contentHeaders.NonValidated.TryGetValues(name, out var contentValues))
                {
                    foreach (var value in contentValues)
                        return value;
                }
            }
            return string.Empty;
        }
        foreach (var (key, value) in EnsureHeaders())
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value;
        }
        return string.Empty;
    }

    /// <summary><c>headers()</c>: every header with its values.</summary>
    public IReadOnlyDictionary<string, string[]> Headers()
    {
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in EnsureHeaders())
            result[name] = result.TryGetValue(name, out var values) ? [.. values, value] : [value];
        return result;
    }

    /// <summary><c>cookies()</c>: the cookies the response set, by name.</summary>
    public IReadOnlyDictionary<string, string> Cookies()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in EnsureHeaders())
        {
            if (!string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                continue;
            var pair = value.Split(';', 2)[0];
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
                result[pair[..equals].Trim()] = pair[(equals + 1)..].Trim();
        }
        return result;
    }

    /// <summary><c>successful()</c>: 2xx.</summary>
    public bool Successful() => Status is >= 200 and < 300;

    /// <summary><c>redirect()</c>: 3xx.</summary>
    public bool Redirect() => Status is >= 300 and < 400;

    /// <summary><c>failed()</c>: a client or server error.</summary>
    public bool Failed() => ServerError() || ClientError();

    /// <summary><c>clientError()</c>: 4xx.</summary>
    public bool ClientError() => Status is >= 400 and < 500;

    /// <summary><c>serverError()</c>: 5xx.</summary>
    public bool ServerError() => Status >= 500;

    /// <summary><c>ok()</c>: 200.</summary>
    public bool Ok() => Status == 200;

    /// <summary><c>created()</c>: 201.</summary>
    public bool Created() => Status == 201;

    /// <summary><c>accepted()</c>: 202.</summary>
    public bool Accepted() => Status == 202;

    /// <summary><c>noContent($status = 204)</c>.</summary>
    public bool NoContent(int status = 204) => Status == status && BodyBytes.Length == 0;

    /// <summary><c>movedPermanently()</c>: 301.</summary>
    public bool MovedPermanently() => Status == 301;

    /// <summary><c>found()</c>: 302.</summary>
    public bool Found() => Status == 302;

    /// <summary><c>notModified()</c>: 304.</summary>
    public bool NotModified() => Status == 304;

    /// <summary><c>badRequest()</c>: 400.</summary>
    public bool BadRequest() => Status == 400;

    /// <summary><c>unauthorized()</c>: 401.</summary>
    public bool Unauthorized() => Status == 401;

    /// <summary><c>paymentRequired()</c>: 402.</summary>
    public bool PaymentRequired() => Status == 402;

    /// <summary><c>forbidden()</c>: 403.</summary>
    public bool Forbidden() => Status == 403;

    /// <summary><c>notFound()</c>: 404.</summary>
    public bool NotFound() => Status == 404;

    /// <summary><c>requestTimeout()</c>: 408.</summary>
    public bool RequestTimeout() => Status == 408;

    /// <summary><c>conflict()</c>: 409.</summary>
    public bool Conflict() => Status == 409;

    /// <summary><c>unprocessableEntity()</c> / <c>unprocessableContent()</c>: 422.</summary>
    public bool UnprocessableEntity() => Status == 422;

    /// <inheritdoc cref="UnprocessableEntity"/>
    public bool UnprocessableContent() => Status == 422;

    /// <summary><c>tooManyRequests()</c>: 429.</summary>
    public bool TooManyRequests() => Status == 429;

    /// <summary><c>onError($callback)</c>: calls <paramref name="callback"/> when the response failed.</summary>
    public ClientResponse OnError(Action<ClientResponse> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (Failed())
            callback(this);
        return this;
    }

    /// <summary><c>toException()</c>: a <see cref="RequestException"/> for a failed response, or null.</summary>
    public RequestException? ToException() => Failed() ? new RequestException(this, TruncateAt) : null;

    /// <summary><c>throw($callback)</c>: throws <see cref="RequestException"/> when the response failed, after calling <paramref name="callback"/>.</summary>
    public ClientResponse Throw(Action<ClientResponse, RequestException>? callback = null)
    {
        if (Failed())
        {
            var exception = ToException()!;
            callback?.Invoke(this, exception);
            throw exception;
        }
        return this;
    }

    /// <summary><c>throwIf($condition)</c>.</summary>
    public ClientResponse ThrowIf(bool condition) => condition ? Throw() : this;

    /// <summary><c>throwIf(fn ($response) =&gt; ...)</c>.</summary>
    public ClientResponse ThrowIf(Func<ClientResponse, bool> condition) => condition(this) ? Throw() : this;

    /// <summary><c>throwUnless($condition)</c>.</summary>
    public ClientResponse ThrowUnless(bool condition) => condition ? this : Throw();

    /// <summary>
    /// <c>throwIfStatus($status)</c>: throws <see cref="RequestException"/> when the status is <paramref name="status"/>,
    /// whether or not the response failed (Laravel: a 200 that matches throws too).
    /// </summary>
    public ClientResponse ThrowIfStatus(int status) => Status == status ? throw new RequestException(this, TruncateAt) : this;

    /// <summary><c>throwIfStatus(fn ($status) =&gt; ...)</c>.</summary>
    public ClientResponse ThrowIfStatus(Func<int, bool> status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status(Status) ? throw new RequestException(this, TruncateAt) : this;
    }

    /// <summary><c>throwUnlessStatus($status)</c>: throws <see cref="RequestException"/> for any other status, failed or not.</summary>
    public ClientResponse ThrowUnlessStatus(int status) => Status == status ? this : throw new RequestException(this, TruncateAt);

    /// <summary><c>throwUnlessStatus(fn ($status) =&gt; ...)</c>.</summary>
    public ClientResponse ThrowUnlessStatus(Func<int, bool> status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status(Status) ? this : throw new RequestException(this, TruncateAt);
    }

    /// <summary><c>throwIfClientError()</c>.</summary>
    public ClientResponse ThrowIfClientError() => ClientError() ? Throw() : this;

    /// <summary><c>throwIfServerError()</c>.</summary>
    public ClientResponse ThrowIfServerError() => ServerError() ? Throw() : this;
}

/// <summary>Laravel's <c>HttpClientException</c>: the base of the client's exceptions.</summary>
public class HttpClientException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>Laravel's <c>ConnectionException</c>: no response (DNS, refused, reset, TLS, timeout, a refused address).</summary>
public class ConnectionException(string message, Exception? innerException = null) : HttpClientException(message, innerException);

/// <summary>Laravel's <c>StrayRequestException</c>: a request without a matching fake while stray requests are prevented.</summary>
public sealed class StrayRequestException(string uri) : Exception($"Attempted request to [{uri}] without a matching fake.");

/// <summary>
/// Laravel's <c>RequestException</c>: a failed response thrown by <c>throw()</c> or a retry. The message is the status,
/// then Guzzle's summary of the body (its first 120 bytes).
/// </summary>
public sealed class RequestException : HttpClientException
{
    /// <summary>An exception for <paramref name="response"/>; <paramref name="truncateAt"/> overrides the global length (null: no truncation).</summary>
    public RequestException(ClientResponse response, int? truncateAt)
        : base(BuildMessage(response ?? throw new ArgumentNullException(nameof(response)), truncateAt))
    {
        Response = response;
        Status = response.Status;
    }

    /// <summary>An exception with the global truncation length.</summary>
    public RequestException(ClientResponse response) : this(response, TruncateAt)
    {
    }

    /// <summary>The response.</summary>
    public ClientResponse Response { get; }

    /// <summary>The response status (PHP's exception code).</summary>
    public int Status { get; }

    /// <summary>
    /// Laravel's <c>RequestException::truncateAt</c> (120 by default); null is <c>dontTruncate()</c>, which writes the whole
    /// body (Guzzle writes the whole HTTP message). Process-wide, as Laravel's static.
    /// </summary>
    public static int? TruncateAt { get; set; } = 120;

    private static string BuildMessage(ClientResponse response, int? truncateAt)
    {
        var message = "HTTP request returned status code " + response.Status.ToString(CultureInfo.InvariantCulture);
        var summary = truncateAt is { } length ? BodySummary(response.BodyBytes, length) : Printable(response.BodyBytes);
        return summary is null ? message : message + ":\n" + summary + "\n";
    }

    private static string? Printable(byte[] body)
    {
        if (body.Length == 0)
            return null;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(body);
            return IsPrintable(text) ? text : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    // Guzzle's Message::bodySummary.
    internal static string? BodySummary(byte[] body, int truncateAt)
    {
        if (body.Length == 0)
            return null;
        var summary = body.AsSpan(0, Math.Min(truncateAt, body.Length)).ToArray();
        var truncated = body.Length > truncateAt;
        if (truncated)
        {
            if (!IsUtf8(summary))
                summary = TrimIncompleteCharacter(summary);
        }
        if (!IsUtf8(summary))
            return null;
        var text = Encoding.UTF8.GetString(summary);
        if (truncated)
            text += " (truncated...)";
        return IsPrintable(text) ? text : null;
    }

    private static bool IsUtf8(byte[] bytes) => System.Text.Unicode.Utf8.IsValid(bytes);

    private static byte[] TrimIncompleteCharacter(byte[] summary)
    {
        var start = summary.Length - 1;
        while (start >= 0 && summary[start] is >= 0x80 and <= 0xBF)
            start--;
        if (start < 0)
            return summary;
        var lead = summary[start];
        var expected = lead switch
        {
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => 0,
        };
        if (expected == 0)
            return summary;
        return summary.Length - start < expected ? summary[..start] : summary;
    }

    // /[^\pL\pM\pN\pP\pS\pZ\n\r\t]/u: letters, marks, numbers, punctuation, symbols, separators, and \n \r \t.
    private static bool IsPrintable(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\n' or '\r' or '\t')
                continue;
            var category = char.IsSurrogatePair(text, i)
                ? CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(text, i++))
                : CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                return false;
        }
        return true;
    }
}

/// <summary>Request data as JSON nodes and PHP arrays, without reflection.</summary>
internal static class ClientData
{
    public static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        short s => JsonValue.Create(s),
        byte b => JsonValue.Create(b),
        uint u => JsonValue.Create(u),
        ulong u => JsonValue.Create(u),
        double d => JsonValue.Create(d),
        float f => JsonValue.Create(f),
        decimal m => JsonValue.Create(m),
        char c => JsonValue.Create(c.ToString()),
        PhpArray array => FromPhp(array),
        IEnumerable<KeyValuePair<string, object?>> pairs => FromPairs(pairs),
        IEnumerable<KeyValuePair<string, string?>> pairs => FromPairs(pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value))),
        IDictionary dictionary => FromDictionary(dictionary),
        IEnumerable sequence => FromSequence(sequence),
        _ => throw Unsupported(value),
    };

    public static PhpArray ToPhp(object? value) => value switch
    {
        null => new PhpArray(),
        PhpArray array => array,
        JsonNode node => ClientRequest.JsonToPhp(Encoding.UTF8.GetBytes(node.ToJsonString())) as PhpArray ?? new PhpArray(),
        IEnumerable and not string => PhpArray.FromValue(value) as PhpArray ?? new PhpArray(),
        _ => throw Unsupported(value),
    };

    public static ArgumentException Unsupported(object value) => new(
        $"The HTTP client cannot encode a {value.GetType().Name} without reflection. Pass a JsonNode, a dictionary, a PhpArray " +
        "or a list, or use the overload that takes a JsonTypeInfo<T> from a source-generated JsonSerializerContext.");

    private static JsonObject FromPairs(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs)
            obj[key] = ToJson(value);
        return obj;
    }

    private static JsonObject FromDictionary(IDictionary dictionary)
    {
        var obj = new JsonObject();
        foreach (DictionaryEntry entry in dictionary)
            obj[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = ToJson(entry.Value);
        return obj;
    }

    private static JsonArray FromSequence(IEnumerable sequence)
    {
        var array = new JsonArray();
        foreach (var item in sequence)
            array.Add(ToJson(item));
        return array;
    }

    // json_encode of a PHP array: a list when its keys are 0..n-1 in order, an object otherwise.
    private static JsonNode FromPhp(PhpArray array)
    {
        long expected = 0;
        var isList = true;
        foreach (var (key, _) in array)
        {
            if (key is not long index || index != expected++)
            {
                isList = false;
                break;
            }
        }
        if (isList)
        {
            var list = new JsonArray();
            foreach (var (_, value) in array)
                list.Add(ToJson(value));
            return list;
        }
        var obj = new JsonObject();
        foreach (var (key, value) in array)
            obj[Convert.ToString(key, CultureInfo.InvariantCulture)!] = ToJson(value);
        return obj;
    }
}
