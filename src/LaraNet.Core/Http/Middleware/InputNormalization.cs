using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// Laravel's <c>TrimStrings</c>: trims every string in the query string, the form body and the JSON body (nested
/// arrays and objects included), except the fields <see cref="Except"/> names (by default <c>current_password</c>,
/// <c>password</c> and <c>password_confirmation</c>, matched with <c>Str::is</c> against the dotted key). The
/// characters removed are <c>Str::trim</c>'s: Unicode white space and Laravel's invisible characters.
/// </summary>
/// <remarks>
/// LaraNet binds input lazily, so the middleware marks the request and the values are transformed where they are read
/// (<c>request.Query</c>, the form reader, the JSON body reader). A request whose values need no change allocates
/// nothing for it.
/// </remarks>
public sealed class TrimStrings : IMiddleware
{
    /// <summary>Laravel's <c>$except</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultExcept = ["current_password", "password", "password_confirmation"];

    private readonly string[] _except;
    private readonly Func<Request, bool>[] _skipWhen;

    /// <summary>Laravel's defaults.</summary>
    public TrimStrings() : this(null, null)
    {
    }

    /// <summary>
    /// <paramref name="except"/> adds to the default list (<c>TrimStrings::except</c>); <paramref name="skipWhen"/> skips
    /// the whole request when one returns true (<c>TrimStrings::skipWhen</c>).
    /// </summary>
    public TrimStrings(IEnumerable<string>? except, IEnumerable<Func<Request, bool>>? skipWhen = null)
    {
        _except = [.. DefaultExcept.Concat(except ?? []).Distinct(StringComparer.Ordinal)];
        _skipWhen = [.. skipWhen ?? []];
    }

    /// <summary>The fields never trimmed, as <c>Str::is</c> patterns on the dotted key.</summary>
    public IReadOnlyList<string> Except => _except;

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        foreach (var skip in _skipWhen)
        {
            if (skip(request))
                return next(request);
        }
        request.Layer = (request.Layer ?? RequestLayerState.Empty).WithTrim(this);
        return next(request);
    }

    internal bool Skips(string key)
    {
        foreach (var pattern in _except)
        {
            if (Validation.Internal.Arr.StrIs(pattern, key))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Laravel's <c>ConvertEmptyStringsToNull</c>: an empty string in the query, the form or the JSON body becomes null.
/// A typed binder reads a converted query or form field as absent (its member stays null); a JSON string becomes
/// JSON <c>null</c>.
/// </summary>
public sealed class ConvertEmptyStringsToNull : IMiddleware
{
    private readonly Func<Request, bool>[] _skipWhen;

    public ConvertEmptyStringsToNull() : this(null)
    {
    }

    /// <summary><paramref name="skipWhen"/>: Laravel's <c>ConvertEmptyStringsToNull::skipWhen</c> callbacks.</summary>
    public ConvertEmptyStringsToNull(IEnumerable<Func<Request, bool>>? skipWhen)
        => _skipWhen = [.. skipWhen ?? []];

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        foreach (var skip in _skipWhen)
        {
            if (skip(request))
                return next(request);
        }
        request.Layer = (request.Layer ?? RequestLayerState.Empty).WithConvert();
        return next(request);
    }
}

/// <summary>Applies <see cref="TrimStrings"/> and <see cref="ConvertEmptyStringsToNull"/> where input is read.</summary>
internal static class RequestInput
{
    /// <summary>Laravel's <c>TransformsRequest::$maxKeyBytes</c>.</summary>
    internal const long MaxKeyBytes = 20 * 1024 * 1024;

    public static bool Active(Request request) => request.TrimInput is not null || request.ConvertEmptyInput;

    /// <summary>True when the value would change for some key (the key decides only whether trimming is skipped).</summary>
    private static bool MayChange(Request request, ReadOnlySpan<char> value)
        => (request.ConvertEmptyInput && value.Length == 0) || (request.TrimInput is not null && NeedsTrim(value));

    /// <summary>One value of <paramref name="key"/> (already dotted), in the order the two middleware ran.</summary>
    public static string? Transform(Request request, string key, string value)
    {
        if (!MayChange(request, value))
            return value;
        string? result = value;
        if (request.ConvertBeforeTrim)
        {
            result = Convert(request, result);
            result = result is null ? null : Trim(request, key, result);
        }
        else
        {
            result = Trim(request, key, result);
            result = Convert(request, result);
        }
        return result;
    }

    private static string Trim(Request request, string key, string value)
        => request.TrimInput is { } trim && NeedsTrim(value) && !trim.Skips(key) ? StrTrim(value) : value;

    private static string? Convert(Request request, string value)
        => request.ConvertEmptyInput && value.Length == 0 ? null : value;

    /// <summary>
    /// A query or form key's values, trimmed. ConvertEmptyStringsToNull leaves them alone: an empty value stays an
    /// empty string, which the typed binders already treat as Laravel's validator treats the null it would become
    /// (present, failing <c>required</c> and type rules). <see cref="Request.Query"/> returns the null.
    /// The same instance comes back when nothing changes.
    /// </summary>
    public static StringValues Values(Request request, string key, StringValues values)
    {
        if (values.Count == 0 || request.TrimInput is not { } trim)
            return values;
        var change = false;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is { } v && NeedsTrim(v))
            {
                change = true;
                break;
            }
        }
        if (!change)
            return values;
        var dotted = DottedBase(key);
        var list = key.EndsWith("[]", StringComparison.Ordinal);
        var result = new string[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i] ?? string.Empty;
            var itemKey = list ? dotted + "." + i.ToString(System.Globalization.CultureInfo.InvariantCulture) : dotted;
            result[i] = NeedsTrim(value) && !trim.Skips(itemKey) ? StrTrim(value) : value;
        }
        return new StringValues(result);
    }

    /// <summary>The form, transformed; the same instance when nothing changes.</summary>
    public static IFormCollection Form(Request request, IFormCollection form)
    {
        if (request.TrimInput is null || !NeedsAnyTrim(form))
            return form;
        Dictionary<string, StringValues>? changed = null;
        foreach (var (key, values) in form)
        {
            var transformed = Values(request, key, values);
            if (transformed.Equals(values) && changed is null)
                continue;
            if (changed is null)
            {
                changed = new Dictionary<string, StringValues>(form.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in form)
                {
                    if (k == key)
                        break;
                    changed[k] = v;
                }
            }
            changed[key] = transformed;
        }
        return changed is null ? form : new FormCollection(changed, form.Files);
    }

    // FormCollection's struct enumerator: checking a form that needs nothing allocates nothing.
    private static bool NeedsAnyTrim(IFormCollection form)
    {
        if (form is FormCollection collection)
        {
            foreach (var pair in collection)
            {
                if (AnyNeedsTrim(pair.Value))
                    return true;
            }
            return false;
        }
        foreach (var pair in form)
        {
            if (AnyNeedsTrim(pair.Value))
                return true;
        }
        return false;
    }

    private static bool AnyNeedsTrim(StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is { } value && NeedsTrim(value))
                return true;
        }
        return false;
    }

    /// <summary>PHP's array key for a query or form name: <c>user[password]</c> is <c>user.password</c>; <c>tags[]</c> is <c>tags</c> (the index is added per value).</summary>
    internal static string DottedBase(string key)
    {
        var bracket = key.IndexOf('[');
        if (bracket <= 0)
            return key;
        var builder = new StringBuilder(key.Length);
        builder.Append(key, 0, bracket);
        var i = bracket;
        while (i < key.Length && key[i] == '[')
        {
            var close = key.IndexOf(']', i);
            if (close < 0)
                break;
            if (close > i + 1)
                builder.Append('.').Append(key, i + 1, close - i - 1);
            i = close + 1;
        }
        return builder.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Str::trim: '~^[\s<invisible> \n\r\t\v\0]+|...+$~u' (PCRE with PHP's /u, which turns on PCRE2_UCP: \s is Unicode).
    // ---------------------------------------------------------------------------------------------------------------

    internal static bool IsTrimmed(int codePoint) => codePoint switch
    {
        // \s under UCP: \h and \v, and the Zs separators.
        0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x20 or 0x85 or 0xA0 or 0x1680 or (>= 0x2000 and <= 0x200A)
            or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000 => true,
        // The explicit " \n\r\t\v\0".
        0x00 => true,
        // Str::INVISIBLE_CHARACTERS.
        0xAD or 0x034F or 0x061C or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x180E or (>= 0x200B and <= 0x200F)
            or (>= 0x2060 and <= 0x2065) or (>= 0x206A and <= 0x206F) or 0x2800 or 0x3164 or 0xFEFF or 0xFFA0
            or 0x1D159 or (>= 0x1D173 and <= 0x1D17A) or 0xE0020 => true,
        _ => false,
    };

    internal static bool NeedsTrim(ReadOnlySpan<char> value)
    {
        if (value.Length == 0)
            return false;
        if (Rune.DecodeFromUtf16(value, out var first, out _) == OperationStatus.Done && IsTrimmed(first.Value))
            return true;
        return Rune.DecodeLastFromUtf16(value, out var last, out _) == OperationStatus.Done && IsTrimmed(last.Value);
    }

    private static bool NeedsTrimUtf8(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
            return false;
        if (Rune.DecodeFromUtf8(value, out var first, out _) == OperationStatus.Done && IsTrimmed(first.Value))
            return true;
        return Rune.DecodeLastFromUtf8(value, out var last, out _) == OperationStatus.Done && IsTrimmed(last.Value);
    }

    /// <summary><c>Str::trim($value)</c>.</summary>
    internal static string StrTrim(string value)
    {
        var span = value.AsSpan();
        var start = 0;
        while (start < span.Length && Rune.DecodeFromUtf16(span[start..], out var rune, out var used) == OperationStatus.Done && IsTrimmed(rune.Value))
            start += used;
        var end = span.Length;
        while (end > start && Rune.DecodeLastFromUtf16(span[start..end], out var rune, out var used) == OperationStatus.Done && IsTrimmed(rune.Value))
            end -= used;
        return start == 0 && end == span.Length ? value : value[start..end];
    }

    // ---------------------------------------------------------------------------------------------------------------
    // JSON bodies.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads the JSON body, transforms its strings when one needs it, and deserializes it. The body is read into a
    /// pooled buffer; a body whose strings need no change is deserialized from that buffer with no copy.
    /// </summary>
    public static async ValueTask<T?> ReadJsonAsync<T>(Request request, JsonTypeInfo<T> typeInfo, Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>, T?>? deserialize = null)
    {
        var (buffer, length) = await ReadBodyAsync(request).ConfigureAwait(false);
        try
        {
            var body = new ReadOnlyMemory<byte>(buffer, 0, length);
            if (Rewrite(request, body.Span, typeInfo.Options) is { } rewritten)
            {
                try
                {
                    return deserialize is null ? JsonSerializer.Deserialize(rewritten.WrittenSpan, typeInfo) : deserialize(rewritten.WrittenMemory, typeInfo);
                }
                finally
                {
                    rewritten.Clear();
                }
            }
            return deserialize is null ? JsonSerializer.Deserialize(body.Span, typeInfo) : deserialize(body, typeInfo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The JSON body, transformed when it needs it, as a fresh stream (for the reflection-based reader).</summary>
    public static async ValueTask<Stream> ReadJsonStreamAsync(Request request, JsonSerializerOptions options)
    {
        var (buffer, length) = await ReadBodyAsync(request).ConfigureAwait(false);
        try
        {
            var body = new ReadOnlySpan<byte>(buffer, 0, length);
            if (Rewrite(request, body, options) is { } rewritten)
                return new MemoryStream(rewritten.WrittenSpan.ToArray());
            return new MemoryStream(body.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<(byte[] Buffer, int Length)> ReadBodyAsync(Request request)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(request.Raw?.ContentLength is > 0 and <= 1024 * 1024 and var length ? (int)length + 1 : 4096);
        var total = 0;
        if (request.BodyStream is not { } stream)
            return (buffer, 0);
        try
        {
            while (true)
            {
                if (total == buffer.Length)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, total).CopyTo(bigger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                var read = await stream.ReadAsync(buffer.AsMemory(total), request.Aborted).ConfigureAwait(false);
                if (read == 0)
                    return (buffer, total);
                total += read;
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    private struct Frame
    {
        public bool IsArray;
        public int Index;
        public string? Name;       // an escaped or already decoded name
        public int NameStart;      // otherwise its UTF-8 bytes in the body
        public int NameLength;
    }

    /// <summary>
    /// Scans <paramref name="body"/>; when a string changes, writes the transformed document. Null when nothing
    /// changes. Throws <see cref="JsonException"/> for invalid JSON, as the deserializer would, and
    /// <see cref="Exceptions.PostTooLargeException"/> past Laravel's 20 MiB of cumulative key bytes.
    /// </summary>
    internal static ArrayBufferWriter<byte>? Rewrite(Request request, ReadOnlySpan<byte> body, JsonSerializerOptions options)
    {
        if (body.IsEmpty || !Active(request))
            return null;
        var readerOptions = new JsonReaderOptions
        {
            AllowTrailingCommas = options.AllowTrailingCommas,
            CommentHandling = options.ReadCommentHandling == JsonCommentHandling.Allow ? JsonCommentHandling.Skip : options.ReadCommentHandling,
            MaxDepth = options.MaxDepth == 0 ? 64 : options.MaxDepth,
        };
        // First pass: is any string changed?
        if (!Scan(request, body, readerOptions, writer: null))
            return null;
        var output = new ArrayBufferWriter<byte>(body.Length);
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true }))
            Scan(request, body, readerOptions, writer);
        return output;
    }

    private static bool Scan(Request request, ReadOnlySpan<byte> body, JsonReaderOptions readerOptions, Utf8JsonWriter? writer)
    {
        var reader = new Utf8JsonReader(body, readerOptions);
        var frames = ArrayPool<Frame>.Shared.Rent(16);
        var depth = 0;
        long keyBytes = 0;
        var changed = false;
        char[]? chars = null;
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        // A container inside an array takes the array's next index as its key segment.
                        if (depth > 0 && frames[depth - 1].IsArray)
                            frames[depth - 1].Index++;
                        if (depth == frames.Length)
                        {
                            var bigger = ArrayPool<Frame>.Shared.Rent(frames.Length * 2);
                            frames.AsSpan(0, depth).CopyTo(bigger);
                            ArrayPool<Frame>.Shared.Return(frames, clearArray: true);
                            frames = bigger;
                        }
                        frames[depth++] = new Frame { IsArray = reader.TokenType == JsonTokenType.StartArray, Index = -1 };
                        if (reader.TokenType == JsonTokenType.StartObject) writer?.WriteStartObject();
                        else writer?.WriteStartArray();
                        break;
                    case JsonTokenType.EndObject:
                        depth--;
                        writer?.WriteEndObject();
                        break;
                    case JsonTokenType.EndArray:
                        depth--;
                        writer?.WriteEndArray();
                        break;
                    case JsonTokenType.PropertyName:
                    {
                        ref var frame = ref frames[depth - 1];
                        frame.Name = reader.ValueIsEscaped ? reader.GetString() : null;
                        frame.NameStart = (int)reader.TokenStartIndex + 1;
                        frame.NameLength = reader.ValueSpan.Length;
                        keyBytes += PrefixLength(frames, depth - 1, body) + (frame.Name is { } n ? Encoding.UTF8.GetByteCount(n) : frame.NameLength);
                        if (keyBytes > MaxKeyBytes)
                            throw new Exceptions.PostTooLargeException("The cumulative size of the input keys is too large.");
                        if (writer is not null)
                        {
                            if (frame.Name is { } name) writer.WritePropertyName(name);
                            else writer.WritePropertyName(reader.ValueSpan);
                        }
                        break;
                    }
                    case JsonTokenType.String:
                    {
                        if (depth > 0 && frames[depth - 1].IsArray)
                            frames[depth - 1].Index++;
                        string? replacement = null;
                        var replace = false;
                        bool mayChange;
                        ReadOnlySpan<char> text = default;
                        if (!reader.ValueIsEscaped)
                        {
                            var raw = reader.ValueSpan;
                            mayChange = (request.ConvertEmptyInput && raw.IsEmpty) || (request.TrimInput is not null && NeedsTrimUtf8(raw));
                        }
                        else
                        {
                            var needed = reader.ValueSpan.Length;
                            if (chars is null || chars.Length < needed)
                            {
                                if (chars is not null) ArrayPool<char>.Shared.Return(chars);
                                chars = ArrayPool<char>.Shared.Rent(Math.Max(needed, 64));
                            }
                            var count = reader.CopyString(chars);
                            text = chars.AsSpan(0, count);
                            mayChange = MayChange(request, text);
                        }
                        if (mayChange)
                        {
                            var value = reader.GetString()!;
                            replacement = Transform(request, KeyAt(frames, depth, body), value);
                            replace = !ReferenceEquals(replacement, value);
                            if (replace && writer is null)
                                return true;
                        }
                        if (writer is not null)
                        {
                            if (replace)
                            {
                                if (replacement is null) writer.WriteNullValue();
                                else writer.WriteStringValue(replacement);
                            }
                            else if (reader.ValueIsEscaped)
                            {
                                writer.WriteStringValue(text);
                            }
                            else
                            {
                                writer.WriteStringValue(reader.ValueSpan);
                            }
                        }
                        changed |= replace;
                        break;
                    }
                    default:
                        if (depth > 0 && frames[depth - 1].IsArray)
                            frames[depth - 1].Index++;
                        writer?.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                        break;
                }
            }
            return changed;
        }
        finally
        {
            ArrayPool<Frame>.Shared.Return(frames, clearArray: true);
            if (chars is not null)
                ArrayPool<char>.Shared.Return(chars);
        }
    }

    // The byte length of the dotted prefix of frame `index` ("a.b." for the third level), as Laravel counts it.
    private static long PrefixLength(Frame[] frames, int index, ReadOnlySpan<byte> body)
    {
        long length = 0;
        for (var i = 0; i < index; i++)
            length += SegmentLength(frames[i], body) + 1;
        return length;
    }

    private static long SegmentLength(in Frame frame, ReadOnlySpan<byte> body)
        => frame.IsArray ? Math.Max(1, frame.Index.ToString(System.Globalization.CultureInfo.InvariantCulture).Length)
            : frame.Name is { } name ? Encoding.UTF8.GetByteCount(name) : frame.NameLength;

    // The dotted key of the current value: object members by name, array items by index.
    private static string KeyAt(Frame[] frames, int depth, ReadOnlySpan<byte> body)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            if (i > 0)
                builder.Append('.');
            ref readonly var frame = ref frames[i];
            if (frame.IsArray)
                builder.Append(frame.Index);
            else if (frame.Name is { } name)
                builder.Append(name);
            else
                builder.Append(Encoding.UTF8.GetString(body.Slice(frame.NameStart, frame.NameLength)));
        }
        return builder.ToString();
    }
}
