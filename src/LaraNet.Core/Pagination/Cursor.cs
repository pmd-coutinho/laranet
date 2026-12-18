// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Pagination\Cursor.
// See THIRD-PARTY-NOTICES.md.
using System.Globalization;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Http;

namespace LaraNet.Core.Pagination;

/// <summary>
/// The position of a cursor paginator (Laravel's <c>Illuminate\Pagination\Cursor</c>): the values of the order columns
/// of the item the page starts after, and which way it points. <see cref="Encode"/> writes Laravel's format (the JSON
/// of the parameters followed by <c>_pointsToNextItems</c>, base64url without padding), so cursors pass between a
/// Laravel app and a LaraNet app on the same table.
/// </summary>
/// <remarks>
/// Parameter values are JSON primitives: <see langword="null"/>, <see cref="bool"/>, <see cref="long"/>,
/// <see cref="double"/> or <see cref="string"/>.
/// </remarks>
public sealed class Cursor
{
    private readonly KeyValuePair<string, object?>[] _parameters;

    /// <summary>A cursor at <paramref name="parameters"/>, pointing to the next items or the previous ones.</summary>
    public Cursor(IEnumerable<KeyValuePair<string, object?>> parameters, bool pointsToNextItems = true)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var list = new List<KeyValuePair<string, object?>>();
        foreach (var (name, value) in parameters)
        {
            var primitive = Primitive(value);
            var index = list.FindIndex(p => string.Equals(p.Key, name, StringComparison.Ordinal));
            if (index >= 0)
                list[index] = new(name, primitive);
            else
                list.Add(new(name, primitive));
        }
        _parameters = [.. list];
        PointsToNextItems = pointsToNextItems;
    }

    /// <summary>The order columns and their values, in order.</summary>
    public IReadOnlyList<KeyValuePair<string, object?>> Parameters => _parameters;

    /// <summary>True when the cursor points to the items after it.</summary>
    public bool PointsToNextItems { get; }

    /// <summary>True when the cursor points to the items before it.</summary>
    public bool PointsToPreviousItems => !PointsToNextItems;

    /// <summary>The value of <paramref name="parameterName"/>; throws <see cref="InvalidCursorException"/> when the cursor has none.</summary>
    public object? Parameter(string parameterName)
    {
        foreach (var (name, value) in _parameters)
        {
            if (string.Equals(name, parameterName, StringComparison.Ordinal))
                return value;
        }
        throw new InvalidCursorException($"Unable to find parameter [{parameterName}] in pagination item.");
    }

    /// <summary>True when the cursor has <paramref name="parameterName"/>.</summary>
    public bool HasParameter(string parameterName)
    {
        foreach (var (name, _) in _parameters)
        {
            if (string.Equals(name, parameterName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The values of <paramref name="parameterNames"/>, in that order.</summary>
    public IReadOnlyList<object?> ParameterValues(IEnumerable<string> parameterNames) => [.. parameterNames.Select(Parameter)];

    /// <summary>The parameters followed by <c>_pointsToNextItems</c> (Laravel's <c>toArray()</c>).</summary>
    public IReadOnlyList<KeyValuePair<string, object?>> ToArray()
        => [.. _parameters.Where(static p => p.Key != "_pointsToNextItems"), new("_pointsToNextItems", PointsToNextItems)];

    /// <summary>Laravel's <c>encode()</c>: base64url (no padding) of PHP's <c>json_encode</c> of <see cref="ToArray"/>.</summary>
    public string Encode()
    {
        var json = new StringBuilder("{");
        var first = true;
        foreach (var (name, value) in ToArray())
        {
            if (!first)
                json.Append(',');
            first = false;
            PhpJson.WriteString(json, name);
            json.Append(':');
            PhpJson.WriteValue(json, value);
        }
        json.Append('}');
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToString()));
        var result = new StringBuilder(base64.Length);
        foreach (var c in base64)
        {
            switch (c)
            {
                case '+': result.Append('-'); break;
                case '/': result.Append('_'); break;
                case '=': break;
                default: result.Append(c); break;
            }
        }
        return result.ToString();
    }

    /// <summary>
    /// Laravel's <c>Cursor::fromEncoded</c>: the cursor, or null when <paramref name="encoded"/> is not one. LaraNet is
    /// stricter than PHP: a cursor whose JSON is not an object of primitives with a boolean
    /// <c>_pointsToNextItems</c> is null too, where PHP builds a cursor that fails later.
    /// </summary>
    public static Cursor? FromEncoded(string? encoded) => TryDecode(encoded, out var cursor, out _) ? cursor : null;

    /// <summary>
    /// Decodes a cursor that came from a client; throws <see cref="InvalidCursorException"/> (a 400) when it is not
    /// a valid cursor. The paginators decode the request's cursor with this.
    /// </summary>
    public static Cursor Decode(string encoded)
        => TryDecode(encoded, out var cursor, out var error) ? cursor! : throw new InvalidCursorException(error!);

    private static bool TryDecode(string? encoded, out Cursor? cursor, out string? error)
    {
        cursor = null;
        error = "The cursor is not valid.";
        if (encoded is null)
            return false;
        // base64_decode without strict mode skips characters outside the alphabet; '-' and '_' are '+' and '/'.
        var clean = new StringBuilder(encoded.Length + 3);
        foreach (var c in encoded)
        {
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '+' or '/')
                clean.Append(c);
            else if (c == '-')
                clean.Append('+');
            else if (c == '_')
                clean.Append('/');
            else if (c == '=')
                break;
        }
        if (clean.Length == 0 || clean.Length % 4 == 1 || clean.Length > 64 * 1024)
            return false;
        while (clean.Length % 4 != 0)
            clean.Append('=');
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(clean.ToString());
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            bool? next = null;
            var parameters = new List<KeyValuePair<string, object?>>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name == "_pointsToNextItems")
                {
                    next = property.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null,
                    };
                    if (next is null)
                        return false;
                    continue;
                }
                object? value;
                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.Null: value = null; break;
                    case JsonValueKind.True: value = true; break;
                    case JsonValueKind.False: value = false; break;
                    case JsonValueKind.String: value = property.Value.GetString(); break;
                    case JsonValueKind.Number:
                        value = property.Value.TryGetInt64(out var integer) ? (object)integer : property.Value.GetDouble();
                        break;
                    default:
                        error = $"The cursor parameter [{property.Name}] is not a single value.";
                        return false;
                }
                parameters.RemoveAll(p => p.Key == property.Name);
                parameters.Add(new(property.Name, value));
            }
            if (next is null)
                return false;
            cursor = new Cursor(parameters, next.Value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static object? Primitive(object? value) => value switch
    {
        null or string or bool or long or double => value,
        int i => (long)i,
        short s => (long)s,
        byte b => (long)b,
        sbyte sb => (long)sb,
        uint ui => (long)ui,
        ushort us => (long)us,
        ulong ul => ul <= long.MaxValue ? (long)ul : (double)ul,
        float f => (double)f,
        decimal d => decimal.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue ? (long)d : (double)d,
        char c => c.ToString(),
        // Carbon's string form, as Laravel writes a date column into a cursor. Laravel drops the fraction of a second,
        // so a keyset on a column with sub-second values skips or repeats rows; here a fraction is kept when there is one.
        DateTime dt => dt.ToString(dt.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset dto => Primitive(dto.UtcDateTime),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString(time.Ticks % TimeSpan.TicksPerSecond == 0 ? "HH:mm:ss" : "HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        Enum e => Convert.ToInt64(e, CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}

/// <summary>A cursor from the client that is not a valid cursor for the query: the request answers 400.</summary>
public sealed class InvalidCursorException(string message) : Exception(message), IHttpStatusException
{
    /// <summary>400.</summary>
    public int StatusCode => 400;
}

/// <summary>PHP's <c>json_encode</c> of a primitive with the default flags: <c>\/</c>, <c>\uXXXX</c> for non-ASCII.</summary>
internal static class PhpJson
{
    public static void WriteValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null: builder.Append("null"); break;
            case bool b: builder.Append(b ? "true" : "false"); break;
            case long l: builder.Append(l.ToString(CultureInfo.InvariantCulture)); break;
            case double d: builder.Append(FormatDouble(d, forJson: true)); break;
            case string s: WriteString(builder, s); break;
            default: WriteString(builder, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty); break;
        }
    }

    public static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '/': builder.Append("\\/"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20 || c >= 0x80)
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(c);
                    break;
            }
        }
        builder.Append('"');
    }

    /// <summary>
    /// A double as PHP writes it with <c>serialize_precision = -1</c>: the shortest round-trip form, <c>1.0e+25</c>
    /// style exponents, and (for JSON without <c>JSON_PRESERVE_ZERO_FRACTION</c>) no <c>.0</c> on whole numbers.
    /// </summary>
    public static string FormatDouble(double value, bool forJson)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return forJson ? "0" : double.IsNaN(value) ? "NAN" : value > 0 ? "INF" : "-INF";
        var r = value.ToString("R", CultureInfo.InvariantCulture);
        var e = r.IndexOf('E');
        if (e < 0)
            return r;
        // .NET writes 1E+25; PHP writes 1.0e+25.
        var mantissa = r[..e];
        var exponent = int.Parse(r.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (!mantissa.Contains('.'))
            mantissa += ".0";
        return mantissa + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
    }
}
