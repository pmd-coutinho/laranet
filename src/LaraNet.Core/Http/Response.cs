using System.Diagnostics.CodeAnalysis;
using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Http;

/// <summary>
/// Allocation-conscious HTTP response representation with copy-on-write header semantics.
/// Fresh per-request responses append up to 3 custom headers in-place with zero extra allocations.
/// Cached/shared singleton responses should call <see cref="Freeze"/> so middleware header mutations
/// transparently clone instead of mutating the shared instance.
/// </summary>
public sealed partial class Response
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new(JsonSerializerDefaults.Web);

    private enum BodyKind : byte
    {
        Empty,
        Text,
        Utf8Bytes,
        JsonObject,
        JsonTypeInfo,
        JsonResource,
        Custom
    }

    private readonly BodyKind _kind;
    private readonly string? _text;
    private readonly ReadOnlyMemory<byte> _utf8Bytes;
    private readonly object? _jsonPayload;
    private readonly Type? _jsonType;
    private readonly JsonTypeInfo? _jsonTypeInfo;
    private readonly Func<HttpResponse, CancellationToken, Task>? _customWriter;

    // Inline storage for up to 3 custom headers (avoids List/Dictionary allocations in common middleware chains)
    private string? _h0Key, _h0Val;
    private string? _h1Key, _h1Val;
    private string? _h2Key, _h2Val;
    // Headers beyond the three inline slots, and every Set-Cookie value. Set-Cookie can repeat, unlike the
    // replace-on-write custom headers, so cookies are stored under the SetCookieKey instance and found by reference.
    // Keeping them here instead of in their own field keeps Response the size it was before M9: an API response
    // allocates no more than before (measured in docs/evidence/m9-bench).
    private KeyValuePair<string, string>[]? _overflowHeaders;
    private int _headerCount;
    private bool _isFrozen;
    private static readonly string SetCookieKey = new(Microsoft.Net.Http.Headers.HeaderNames.SetCookie);

    public int StatusCode { get; private set; }
    public string ContentType { get; }
    public bool IsFrozen => _isFrozen;

    private Response(
        int statusCode,
        string contentType,
        BodyKind kind,
        string? text = null,
        ReadOnlyMemory<byte> utf8Bytes = default,
        object? jsonPayload = null,
        Type? jsonType = null,
        JsonTypeInfo? jsonTypeInfo = null,
        Func<HttpResponse, CancellationToken, Task>? customWriter = null,
        string? h0Key = null, string? h0Val = null,
        string? h1Key = null, string? h1Val = null,
        string? h2Key = null, string? h2Val = null,
        KeyValuePair<string, string>[]? overflowHeaders = null,
        int headerCount = 0)
    {
        StatusCode = statusCode;
        ContentType = contentType;
        _kind = kind;
        _text = text;
        _utf8Bytes = utf8Bytes;
        _jsonPayload = jsonPayload;
        _jsonType = jsonType;
        _jsonTypeInfo = jsonTypeInfo;
        _customWriter = customWriter;
        _h0Key = h0Key; _h0Val = h0Val;
        _h1Key = h1Key; _h1Val = h1Val;
        _h2Key = h2Key; _h2Val = h2Val;
        _overflowHeaders = overflowHeaders;
        _headerCount = headerCount;
    }

    public static Response Empty(int statusCode = 204) =>
        new(statusCode, string.Empty, BodyKind.Empty);

    public static Response Text(string content, int statusCode = 200) =>
        new(statusCode, "text/plain; charset=utf-8", BodyKind.Text, text: content);

    /// <summary>An HTML page, <c>text/html; charset=utf-8</c>. Encode untrusted values with <c>Html.Encode</c>.</summary>
    public static Response Html(string html, int statusCode = 200) =>
        new(statusCode, "text/html; charset=utf-8", BodyKind.Text, text: html);

    /// <summary>
    /// A redirect with an empty body and a <c>Location</c> header. Non-ASCII characters, controls and spaces in the
    /// location are percent-encoded as UTF-8; nothing else is checked: use
    /// <c>Redirect.To</c>, <c>Redirect.Back</c> or <c>Redirect.Route</c> for a target that came from the request.
    /// </summary>
    public static Response Redirect(string location, int statusCode = 302)
    {
        ArgumentException.ThrowIfNullOrEmpty(location);
        if (statusCode is < 300 or > 399)
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "A redirect needs a 3xx status code.");
        return new Response(statusCode, string.Empty, BodyKind.Empty).WithHeader("Location", EncodeLocation(location));
    }

    /// <summary>
    /// Percent-encodes (as UTF-8) every character a header value cannot carry: non-ASCII, controls and spaces. Kestrel
    /// refuses non-ASCII header values, so <c>/p/é</c> would otherwise fail the response. Existing escapes are kept.
    /// </summary>
    internal static string EncodeLocation(string location)
    {
        var i = 0;
        while (i < location.Length && location[i] is > ' ' and < '\u007f')
            i++;
        if (i == location.Length)
            return location;

        var sb = new System.Text.StringBuilder(location.Length + 16);
        sb.Append(location, 0, i);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in location.AsSpan(i).EnumerateRunes())
        {
            if (rune.Value is > ' ' and < 0x7f)
            {
                sb.Append((char)rune.Value);
                continue;
            }
            var count = rune.EncodeToUtf8(utf8);
            for (var b = 0; b < count; b++)
                sb.Append('%').Append(utf8[b].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public static Response Utf8(ReadOnlyMemory<byte> utf8Content, string contentType = "text/plain; charset=utf-8", int statusCode = 200) =>
        new(statusCode, contentType, BodyKind.Utf8Bytes, utf8Bytes: utf8Content);

    [RequiresUnreferencedCode("Reflection-based JSON. Pass a source-generated JsonTypeInfo for trimmed or Native AOT apps.")]
    [RequiresDynamicCode("Reflection-based JSON. Pass a source-generated JsonTypeInfo for trimmed or Native AOT apps.")]
    public static Response Json<T>(T payload, int statusCode = 200) =>
        new(statusCode, "application/json; charset=utf-8", BodyKind.JsonObject, jsonPayload: payload, jsonType: typeof(T));

    public static Response Json<T>(T payload, JsonTypeInfo<T> jsonTypeInfo, int statusCode = 200) =>
        new(statusCode, "application/json; charset=utf-8", BodyKind.JsonTypeInfo, jsonPayload: payload, jsonTypeInfo: jsonTypeInfo);

    // A JsonResource already shaped by ToResponse: writing it runs no application code.
    internal static Response JsonResource(Resources.ResourcePayload payload, int statusCode = 200) =>
        new(statusCode, "application/json; charset=utf-8", BodyKind.JsonResource, jsonPayload: payload);

    public static Response Custom(int statusCode, string contentType, Func<HttpResponse, CancellationToken, Task> writer) =>
        new(statusCode, contentType, BodyKind.Custom, customWriter: writer);

    /// <summary>
    /// A JSON error, <c>{"error":"message"}</c>, the same shape the framework uses for 400, 415 and 500.
    /// Freeze the result before caching it in a static field.
    /// </summary>
    public static Response Error(string message, int statusCode) =>
        Json(new RequestError(message), RequestJsonContext.Default.RequestError, statusCode);

    /// <summary>
    /// A JSON validation failure, <c>{"errors":{"field":["message"]}}</c>, the same shape form requests return.
    /// </summary>
    public static Response ValidationFailed(Dictionary<string, string[]> errors, int statusCode = 422) =>
        Json(new FormErrors(errors), RequestJsonContext.Default.FormErrors, statusCode);

    /// <summary>A plain-text 404. Use <see cref="Error"/> for a JSON body.</summary>
    public static Response NotFound(string message = "Not Found") =>
        Text(message, statusCode: 404);

    public static Response BadRequest(string message = "Bad Request") =>
        Text(message, statusCode: 400);

    public static Response Unauthorized(string message = "Unauthorized") =>
        Text(message, statusCode: 401);

    public static Response Forbidden(string message = "Forbidden") =>
        Text(message, statusCode: 403);

    public static Response InternalServerError(string message = "Internal Server Error") =>
        Text(message, statusCode: 500);

    /// <summary>
    /// Marks this Response as immutable/read-only so it can be safely cached and shared across requests.
    /// Subsequent calls to <see cref="WithHeader"/> or <see cref="WithStatus"/> will clone on write.
    /// </summary>
    public Response Freeze()
    {
        _isFrozen = true;
        return this;
    }

    /// <summary>
    /// Appends or replaces a header on this Response.
    /// Mutates in-place (zero allocations for up to 3 headers) unless <see cref="IsFrozen"/> is true,
    /// in which case a mutable copy is returned.
    /// </summary>
    public Response WithHeader(string name, string value)
    {
        if (_isFrozen)
            return CloneMutable().WithHeader(name, value);

        // Overwrite existing header if present (case-insensitive)
        if (_headerCount >= 1 && string.Equals(_h0Key, name, StringComparison.OrdinalIgnoreCase))
        {
            _h0Val = value;
            return this;
        }

        if (_headerCount >= 2 && string.Equals(_h1Key, name, StringComparison.OrdinalIgnoreCase))
        {
            _h1Val = value;
            return this;
        }

        if (_headerCount >= 3 && string.Equals(_h2Key, name, StringComparison.OrdinalIgnoreCase))
        {
            _h2Val = value;
            return this;
        }

        if (_headerCount == 0)
        {
            _h0Key = name;
            _h0Val = value;
            _headerCount = 1;
            return this;
        }

        if (_headerCount == 1)
        {
            _h1Key = name;
            _h1Val = value;
            _headerCount = 2;
            return this;
        }

        if (_headerCount == 2)
        {
            _h2Key = name;
            _h2Val = value;
            _headerCount = 3;
            return this;
        }

        if (_overflowHeaders is not null)
        {
            for (var i = 0; i < _overflowHeaders.Length; i++)
            {
                if (!ReferenceEquals(_overflowHeaders[i].Key, SetCookieKey) &&
                    string.Equals(_overflowHeaders[i].Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    _overflowHeaders[i] = new KeyValuePair<string, string>(name, value);
                    return this;
                }
            }
        }

        AppendOverflow(name, value);
        _headerCount++;
        return this;
    }

    private void AppendOverflow(string key, string value)
    {
        var oldLen = _overflowHeaders?.Length ?? 0;
        var next = new KeyValuePair<string, string>[oldLen + 1];
        if (_overflowHeaders is not null)
            Array.Copy(_overflowHeaders, next, oldLen);
        next[oldLen] = new KeyValuePair<string, string>(key, value);
        _overflowHeaders = next;
    }

    public Response WithStatus(int statusCode)
    {
        if (_isFrozen)
            return CloneMutable().WithStatus(statusCode);

        StatusCode = statusCode;
        return this;
    }

    public string? GetHeader(string name)
    {
        if (_headerCount >= 1 && string.Equals(_h0Key, name, StringComparison.OrdinalIgnoreCase)) return _h0Val;
        if (_headerCount >= 2 && string.Equals(_h1Key, name, StringComparison.OrdinalIgnoreCase)) return _h1Val;
        if (_headerCount >= 3 && string.Equals(_h2Key, name, StringComparison.OrdinalIgnoreCase)) return _h2Val;
        if (_overflowHeaders is not null)
        {
            foreach (var kv in _overflowHeaders)
            {
                if (!ReferenceEquals(kv.Key, SetCookieKey) && string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
        }
        return null;
    }

    /// <summary>
    /// Adds a <c>Set-Cookie</c> header value. Unlike <see cref="WithHeader"/>, each call adds another header, so
    /// several cookies can be set. Build the value with <c>LaraNet.Core.Web.Cookies</c>.
    /// </summary>
    public Response WithCookie(string setCookieHeader)
    {
        ArgumentException.ThrowIfNullOrEmpty(setCookieHeader);
        if (_isFrozen)
            return CloneMutable().WithCookie(setCookieHeader);

        AppendOverflow(SetCookieKey, setCookieHeader);
        return this;
    }

    /// <summary>The <c>Set-Cookie</c> values added with <see cref="WithCookie"/>, in order.</summary>
    public IReadOnlyList<string> Cookies
    {
        get
        {
            if (_overflowHeaders is null)
                return [];
            List<string>? cookies = null;
            foreach (var kv in _overflowHeaders)
            {
                if (ReferenceEquals(kv.Key, SetCookieKey))
                    (cookies ??= []).Add(kv.Value);
            }
            return cookies is null ? [] : cookies;
        }
    }

    public string? TextBody => _text;
    /// <summary>The JSON body before serialization. For a JsonResource response, a JsonNode copy of the body it writes.</summary>
    public object? JsonPayload => _kind == BodyKind.JsonResource ? ((Resources.ResourcePayload)_jsonPayload!).ToJsonNode() : _jsonPayload;

    /// <summary>Enumerates all response headers (including <c>Content-Type</c> when non-empty and <c>Set-Cookie</c> entries).</summary>
    public IEnumerable<KeyValuePair<string, string>> GetHeaders()
    {
        if (ContentType.Length > 0)
            yield return new KeyValuePair<string, string>("Content-Type", ContentType);
        if (_headerCount >= 1) yield return new KeyValuePair<string, string>(_h0Key!, _h0Val!);
        if (_headerCount >= 2) yield return new KeyValuePair<string, string>(_h1Key!, _h1Val!);
        if (_headerCount >= 3) yield return new KeyValuePair<string, string>(_h2Key!, _h2Val!);
        if (_overflowHeaders is not null)
        {
            foreach (var kv in _overflowHeaders)
                yield return kv;
        }
    }

    /// <summary>
    /// Returns a bounded UTF-8 text preview of the response body for observability without executing custom streams.
    /// </summary>
    public string? TryGetBodyPreview(int maxBytes)
    {
        if (maxBytes <= 0)
            return null;
        return _kind switch
        {
            BodyKind.Empty => string.Empty,
            BodyKind.Text => _text is null ? string.Empty : TruncateUtf8(_text, maxBytes),
            BodyKind.Utf8Bytes => _utf8Bytes.Length <= maxBytes
                ? Encoding.UTF8.GetString(_utf8Bytes.Span)
                : Encoding.UTF8.GetString(_utf8Bytes.Span[..maxBytes]) + "... (truncated)",
            BodyKind.Custom => "Streamed Response",
            BodyKind.JsonResource => TruncateUtf8(((Resources.ResourcePayload)_jsonPayload!).ToJsonNode()?.ToJsonString() ?? string.Empty, maxBytes),
            BodyKind.JsonTypeInfo => TruncateUtf8(JsonSerializer.Serialize(_jsonPayload, _jsonTypeInfo!), maxBytes),
            BodyKind.JsonObject => TruncateUtf8(SerializeObjectPreview(), maxBytes),
            _ => _jsonPayload is string s ? TruncateUtf8(s, maxBytes) : null,
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reached only through Response.Json<T>(T, int), which is annotated.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reached only through Response.Json<T>(T, int), which is annotated.")]
    private string SerializeObjectPreview()
        => _jsonPayload is System.Text.Json.Nodes.JsonNode node
            ? node.ToJsonString()
            : JsonSerializer.Serialize(_jsonPayload, _jsonType!, DefaultJsonOptions);

    private static string TruncateUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;
        var maxChars = Math.Min(text.Length, maxBytes);
        while (maxChars > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, maxChars)) > maxBytes)
            maxChars--;
        return text[..maxChars] + "... (truncated)";
    }

    private Response CloneMutable()
    {
        KeyValuePair<string, string>[]? overflowCopy = null;
        if (_overflowHeaders is not null)
        {
            overflowCopy = new KeyValuePair<string, string>[_overflowHeaders.Length];
            Array.Copy(_overflowHeaders, overflowCopy, _overflowHeaders.Length);
        }

        return new Response(
            StatusCode, ContentType, _kind, _text, _utf8Bytes, _jsonPayload, _jsonType, _jsonTypeInfo, _customWriter,
            _h0Key, _h0Val, _h1Key, _h1Val, _h2Key, _h2Val, overflowCopy, _headerCount);
    }

    public Task WriteToAsync(HttpResponse httpResponse, CancellationToken ct)
    {
        httpResponse.StatusCode = StatusCode;
        if (ContentType.Length > 0)
            httpResponse.ContentType = ContentType;

        if (_headerCount > 0)
        {
            httpResponse.Headers[_h0Key!] = _h0Val;
            if (_headerCount >= 2) httpResponse.Headers[_h1Key!] = _h1Val;
            if (_headerCount >= 3) httpResponse.Headers[_h2Key!] = _h2Val;
        }

        if (_overflowHeaders is not null)
        {
            foreach (var kv in _overflowHeaders)
            {
                if (!ReferenceEquals(kv.Key, SetCookieKey))
                    httpResponse.Headers[kv.Key] = kv.Value;
            }
            // Cookies last, appended, so a custom Set-Cookie header set with WithHeader cannot overwrite them.
            foreach (var kv in _overflowHeaders)
            {
                if (ReferenceEquals(kv.Key, SetCookieKey))
                    httpResponse.Headers.Append(SetCookieKey, kv.Value);
            }
        }

        if (_kind != BodyKind.Custom && HttpMethods.IsHead(httpResponse.HttpContext.Request.Method))
        {
            if (_kind == BodyKind.Text) httpResponse.ContentLength = Encoding.UTF8.GetByteCount(_text!);
            if (_kind == BodyKind.Utf8Bytes) httpResponse.ContentLength = _utf8Bytes.Length;
            return Task.CompletedTask;
        }

        switch (_kind)
        {
            case BodyKind.Empty:
                return Task.CompletedTask;

            case BodyKind.Text:
                return WriteTextDirectAsync(httpResponse, _text!, ct);

            case BodyKind.Utf8Bytes:
                httpResponse.ContentLength = _utf8Bytes.Length;
                return WriteUtf8BytesAsync(httpResponse, _utf8Bytes, ct);

            case BodyKind.JsonTypeInfo:
                return JsonSerializer.SerializeAsync(httpResponse.BodyWriter, _jsonPayload, _jsonTypeInfo!, ct);

            case BodyKind.JsonResource:
                return WriteJsonResourceAsync(httpResponse, (Resources.ResourcePayload)_jsonPayload!, ct);

            case BodyKind.JsonObject:
                return SerializeWithReflectionAsync(httpResponse, ct);

            case BodyKind.Custom:
                return _customWriter!(httpResponse, ct);

            default:
                return Task.CompletedTask;
        }
    }

    // Only Json<T>(T, int), which carries the trimming and AOT warnings for its callers, creates a JsonObject body.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reached only through Response.Json<T>(T, int), which is annotated.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reached only through Response.Json<T>(T, int), which is annotated.")]
    private Task SerializeWithReflectionAsync(HttpResponse httpResponse, CancellationToken ct)
        => JsonSerializer.SerializeAsync(httpResponse.BodyWriter, _jsonPayload, _jsonType!, DefaultJsonOptions, ct);

    private static Task WriteTextDirectAsync(HttpResponse httpResponse, string text, CancellationToken ct)
    {
        var writer = httpResponse.BodyWriter;
        var byteCount = Encoding.UTF8.GetByteCount(text);
        httpResponse.ContentLength = byteCount;
        var span = writer.GetSpan(byteCount);
        var written = Encoding.UTF8.GetBytes(text, span);
        writer.Advance(written);
        var flush = writer.FlushAsync(ct);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static Task WriteUtf8BytesAsync(HttpResponse httpResponse, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        // PipeWriter.WriteAsync, not BuffersExtensions.Write: before the response starts, Kestrel's writer can hand
        // out an empty span for a size hint of 0, which the extension rejects (found by the M9 Vite proxy test).
        var flush = httpResponse.BodyWriter.WriteAsync(bytes, ct);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static Task WriteJsonResourceAsync(HttpResponse httpResponse, Resources.ResourcePayload payload, CancellationToken ct)
    {
        var bodyWriter = httpResponse.BodyWriter;
        payload.WriteTo(bodyWriter);
        var flush = bodyWriter.FlushAsync(ct);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
    }

    private static async Task AwaitFlushAsync(ValueTask<System.IO.Pipelines.FlushResult> flush)
    {
        await flush.ConfigureAwait(false);
    }
}
