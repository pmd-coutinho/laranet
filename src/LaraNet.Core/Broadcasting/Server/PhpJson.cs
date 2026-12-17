using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// An ordered PHP array: integer or string keys in insertion order. JSON objects decode to it, as
/// <c>json_decode($json, associative: true)</c> does, and it encodes back as PHP's <c>json_encode</c> would: a list
/// when its keys are exactly 0..n-1 in order (including the empty array, <c>[]</c>), an object otherwise.
/// </summary>
internal sealed class PhpArray
{
    private readonly List<KeyValuePair<object, object?>> _items;

    public PhpArray(int capacity = 4) => _items = new List<KeyValuePair<object, object?>>(capacity);

    /// <summary>Encodes as an object even when empty or list-shaped: PHP's <c>(object) $array</c>.</summary>
    public bool ForceObject { get; set; }

    public int Count => _items.Count;

    public IReadOnlyList<KeyValuePair<object, object?>> Items => _items;

    /// <summary>The value under <paramref name="key"/> (normalized as PHP does), or null.</summary>
    public object? this[string key]
    {
        get
        {
            var normalized = NormalizeKey(key);
            foreach (var item in _items)
            {
                if (item.Key.Equals(normalized))
                    return item.Value;
            }
            return null;
        }
    }

    public bool ContainsKey(string key)
    {
        var normalized = NormalizeKey(key);
        foreach (var item in _items)
        {
            if (item.Key.Equals(normalized))
                return true;
        }
        return false;
    }

    /// <summary>Sets <paramref name="key"/>: an existing key keeps its position, as a PHP assignment does.</summary>
    public void Set(object key, object? value)
    {
        key = key is string s ? NormalizeKey(s) : key;
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Key.Equals(key))
            {
                _items[i] = new(key, value);
                return;
            }
        }
        _items.Add(new(key, value));
    }

    public void Add(object? value) => _items.Add(new((long)_items.Count, value));

    public bool Remove(string key)
    {
        var normalized = NormalizeKey(key);
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Key.Equals(normalized))
            {
                _items.RemoveAt(i);
                return true;
            }
        }
        return false;
    }

    /// <summary>True when PHP would encode this array as a JSON list.</summary>
    public bool IsList
    {
        get
        {
            if (ForceObject)
                return false;
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Key is not long l || l != i)
                    return false;
            }
            return true;
        }
    }

    /// <summary>PHP turns a decimal integer string key ("12", "-3", not "012" or "1.0") into an integer key.</summary>
    public static object NormalizeKey(string key)
    {
        if (key.Length == 0 || key.Length > 20)
            return key;
        var span = key.AsSpan();
        var digits = span[0] == '-' ? span[1..] : span;
        if (digits.Length == 0 || (digits[0] == '0' && (digits.Length > 1 || span[0] == '-')))
            return key;
        foreach (var c in digits)
        {
            if (c is < '0' or > '9')
                return key;
        }
        return long.TryParse(span, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : key;
    }
}

/// <summary>
/// PHP's JSON: decoding into PHP values (null, bool, long, double, string, <see cref="PhpArray"/>) and encoding the
/// way <c>json_encode</c> does with its default flags, so frames LaraNet sends match Reverb's byte for byte:
/// <c>/</c> becomes <c>\/</c>, every character outside ASCII a lowercase <c>\uXXXX</c>, floats keep a <c>.0</c>.
/// </summary>
internal static class PhpJson
{
    private const int MaxDepth = 512;

    /// <summary>Decodes <paramref name="utf8"/> as <c>json_decode($json, true, 512, JSON_THROW_ON_ERROR)</c>.</summary>
    /// <exception cref="JsonException">The text is not JSON, or nests deeper than 512.</exception>
    public static object? Decode(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth, CommentHandling = JsonCommentHandling.Disallow });
        if (!reader.Read())
            throw new JsonException("Empty JSON.");
        var value = ReadValue(ref reader);
        if (reader.Read())
            throw new JsonException("Trailing data after JSON.");
        return value;
    }

    public static object? Decode(string json) => Decode(Encoding.UTF8.GetBytes(json));

    /// <summary>Laravel's <c>Str::isJson</c>: a string that holds any valid JSON value.</summary>
    public static bool TryDecode(string? json, out object? value)
    {
        value = null;
        if (json is null)
            return false;
        try
        {
            value = Decode(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static object? ReadValue(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.True:
                return true;
            case JsonTokenType.False:
                return false;
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
            {
                var raw = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
                if (raw.AsSpan().IndexOfAny("eE."u8) < 0 && reader.TryGetInt64(out var l))
                    return l;
                return reader.GetDouble();
            }
            case JsonTokenType.StartArray:
            {
                var array = new PhpArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    array.Add(ReadValue(ref reader));
                return array;
            }
            case JsonTokenType.StartObject:
            {
                var array = new PhpArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var key = reader.GetString()!;
                    reader.Read();
                    array.Set(key, ReadValue(ref reader));
                }
                return array;
            }
            default:
                throw new JsonException($"Unexpected token {reader.TokenType}.");
        }
    }

    public static string Encode(object? value)
    {
        var builder = AcquireBuilder();
        Write(builder, value);
        return ReleaseBuilder(builder);
    }

    // One builder per thread for the encodes (each event's frame, each API answer): without it every encode grows a
    // new one from 64 characters. An encode nested in another finds none cached and makes its own.
    private const int MaxCachedBuilderCapacity = 4096;

    [ThreadStatic]
    private static StringBuilder? t_builder;

    private static StringBuilder AcquireBuilder()
    {
        var builder = t_builder;
        if (builder is null)
            return new StringBuilder(256);
        t_builder = null;
        builder.Clear();
        return builder;
    }

    private static string ReleaseBuilder(StringBuilder builder)
    {
        var result = builder.ToString();
        if (builder.Capacity <= MaxCachedBuilderCapacity)
            t_builder = builder;
        return result;
    }

    /// <summary>
    /// As Symfony's <c>JsonResponse</c> encodes (Reverb's HTTP API answers): <c>json_encode</c> with
    /// <c>JSON_HEX_TAG | JSON_HEX_APOS | JSON_HEX_AMP | JSON_HEX_QUOT</c>.
    /// </summary>
    public static string EncodeForResponse(object? value)
    {
        var builder = AcquireBuilder();
        Write(builder, value, hex: true);
        return ReleaseBuilder(builder);
    }

    public static byte[] EncodeUtf8(object? value) => Encoding.ASCII.GetBytes(Encode(value));

    public static void Write(StringBuilder output, object? value, bool hex = false)
    {
        switch (value)
        {
            case null:
                output.Append("null");
                break;
            case bool b:
                output.Append(b ? "true" : "false");
                break;
            case long l:
                output.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case int i:
                output.Append(i.ToString(CultureInfo.InvariantCulture));
                break;
            case double d:
                WriteDouble(output, d);
                break;
            case string s:
                WriteString(output, s, hex);
                break;
            case PhpArray array:
                WriteArray(output, array, hex);
                break;
            case RawJson raw:
                output.Append(raw.Json);
                break;
            default:
                throw new ArgumentException($"Not a PHP value: {value.GetType().Name}.", nameof(value));
        }
    }

    private static void WriteArray(StringBuilder output, PhpArray array, bool hex)
    {
        if (array.IsList)
        {
            output.Append('[');
            for (var i = 0; i < array.Count; i++)
            {
                if (i > 0)
                    output.Append(',');
                Write(output, array.Items[i].Value, hex);
            }
            output.Append(']');
            return;
        }
        output.Append('{');
        var first = true;
        foreach (var (key, item) in array.Items)
        {
            if (!first)
                output.Append(',');
            first = false;
            WriteString(output, key as string ?? ((long)key).ToString(CultureInfo.InvariantCulture), hex);
            output.Append(':');
            Write(output, item, hex);
        }
        output.Append('}');
    }

    /// <summary>A JSON string escaped as <c>json_encode</c> does by default.</summary>
    public static void WriteString(StringBuilder output, string value, bool hex = false)
    {
        output.Append('"');
        foreach (var c in value)
        {
            if (hex && c is '<' or '>' or '\'' or '&' or '"')
            {
                output.Append(c switch { '<' => "\\u003C", '>' => "\\u003E", '\'' => "\\u0027", '&' => "\\u0026", _ => "\\u0022" });
                continue;
            }
            switch (c)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '/': output.Append("\\/"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                default:
                    if (c < 0x20 || c > 0x7e && c != 0x7f)
                    {
                        output.Append("\\u");
                        output.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        output.Append(c);
                    }
                    break;
            }
        }
        output.Append('"');
    }

    public static string EscapeString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        WriteString(builder, value);
        return builder.ToString();
    }

    /// <summary>
    /// A float as PHP 7.1+ encodes it with <c>serialize_precision = -1</c>: the shortest digits that round-trip,
    /// exponent form (<c>1.0e+25</c>) when the decimal point would sit more than 3 places left of the first digit or
    /// more than 17 right of it (<c>php_gcvt</c> with precision 17), whole numbers without a fraction.
    /// </summary>
    public static void WriteDouble(StringBuilder output, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            // json_encode fails on these (JSON_ERROR_INF_OR_NAN); they never come from decoded JSON.
            output.Append('0');
            return;
        }
        if (value == 0)
        {
            output.Append(double.IsNegative(value) ? "-0" : "0");
            return;
        }
        // Shortest round-trip digits and the decimal exponent, from .NET's "E" form of the "R" value.
        var r = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = r[0] == '-';
        if (negative)
            r = r[1..];
        string digits;
        int exponent; // value = 0.digits * 10^exponent  (php_gcvt's decpt)
        var e = r.IndexOfAny(['E', 'e']);
        var mantissa = e >= 0 ? r[..e] : r;
        var exp10 = e >= 0 ? int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        var dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var fracPart = dot >= 0 ? mantissa[(dot + 1)..] : string.Empty;
        var all = (intPart + fracPart).TrimStart('0');
        var leadingZerosRemoved = (intPart + fracPart).Length - all.Length;
        digits = all.TrimEnd('0');
        if (digits.Length == 0)
            digits = "0";
        exponent = intPart.Length + exp10 - leadingZerosRemoved;

        if (negative)
            output.Append('-');
        const int precision = 17;
        if (exponent < -3 || exponent > precision)
        {
            // d.ddde[+-]x
            output.Append(digits[0]);
            output.Append('.');
            output.Append(digits.Length > 1 ? digits[1..] : "0");
            output.Append('e');
            var x = exponent - 1;
            output.Append(x < 0 ? '-' : '+');
            output.Append(Math.Abs(x).ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (exponent <= 0)
        {
            output.Append("0.");
            output.Append('0', -exponent);
            output.Append(digits);
            return;
        }
        if (digits.Length <= exponent)
        {
            output.Append(digits);
            output.Append('0', exponent - digits.Length);
            return;
        }
        output.Append(digits, 0, exponent);
        output.Append('.');
        output.Append(digits, exponent, digits.Length - exponent);
    }

    /// <summary>PHP's <c>(string)</c> of a scalar, as Reverb compares user ids.</summary>
    public static string? ToPhpString(object? value) => value switch
    {
        null => null,
        string s => s,
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "1" : "",
        double d => FormatPhpStringDouble(d),
        _ => null,
    };

    private static string FormatPhpStringDouble(double d)
    {
        var builder = new StringBuilder();
        WriteDouble(builder, d);
        var s = builder.ToString();
        return s.EndsWith(".0", StringComparison.Ordinal) ? s[..^2] : s;
    }

    /// <summary>PHP truthiness of a decoded value (<c>empty()</c> is its negation).</summary>
    public static bool IsTruthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0 && s != "0",
        PhpArray a => a.Count > 0,
        _ => true,
    };
}

/// <summary>Already-encoded JSON, written as is.</summary>
internal sealed record RawJson(string Json);
