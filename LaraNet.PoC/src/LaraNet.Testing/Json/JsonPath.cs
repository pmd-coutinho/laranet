using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LaraNet.Testing.Json;

/// <summary>Laravel's <c>data_get</c> and <c>Arr::has</c> on JSON: dot paths (<c>data.0.title</c>) and a <c>*</c> wildcard.</summary>
public static class JsonPath
{
    /// <summary>Whether <paramref name="path"/> exists. An empty path is the root.</summary>
    public static bool Has(JsonNode? root, string path)
    {
        if (path.Length == 0)
            return true;
        return TryGet(root, path.Split('.'), 0, out _);
    }

    /// <summary>The node at <paramref name="path"/>, or null when it is missing or JSON null. A <c>*</c> collects matches into an array.</summary>
    public static JsonNode? Get(JsonNode? root, string path)
        => path.Length == 0 ? root : TryGet(root, path.Split('.'), 0, out var value) ? value : null;

    private static bool TryGet(JsonNode? node, string[] segments, int index, out JsonNode? value)
    {
        value = node;
        for (var i = index; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment == "*")
            {
                var items = value switch
                {
                    JsonArray array => array.ToList(),
                    JsonObject obj => obj.Select(static p => p.Value).ToList(),
                    _ => null,
                };
                if (items is null)
                {
                    value = null;
                    return false;
                }
                var collected = new JsonArray();
                foreach (var item in items)
                {
                    if (TryGet(item, segments, i + 1, out var found))
                        collected.Add(found?.DeepClone());
                }
                value = collected;
                return true;
            }

            switch (value)
            {
                case JsonObject obj when obj.TryGetPropertyValue(segment, out var child):
                    value = child;
                    break;
                case JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var position) && position < array.Count:
                    value = array[position];
                    break;
                default:
                    value = null;
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The PHP type Laravel's <c>whereType</c> sees after <c>json_decode($json, true)</c>: string, integer, double,
    /// boolean, array or null. A number is an integer when it has no fraction or exponent and fits in a 64-bit integer,
    /// as PHP decodes it; otherwise a double (<c>1</c> is an integer, <c>1.0</c> and <c>1e2</c> are doubles).
    /// </summary>
    internal static string TypeOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "array",
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => PhpNumber.From(value).IsInteger ? "integer" : "double",
            JsonValueKind.Null => "null",
            _ => "unknown",
        },
        _ => "unknown",
    };

    /// <summary>A short JSON rendering for failure messages.</summary>
    internal static string Show(JsonNode? node)
    {
        var text = node?.ToJsonString(Pretty) ?? "null";
        return text.Length > 2000 ? text[..2000] + "…" : text;
    }

    internal static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

/// <summary>A JSON number as PHP's <c>json_decode</c> gives it: an <c>int</c>, or a <c>float</c>.</summary>
internal readonly record struct PhpNumber(bool IsInteger, long Integer, double Float)
{
    public static PhpNumber From(JsonValue value)
    {
        var text = value.ToJsonString();
        if (text.IndexOfAny(['.', 'e', 'E']) < 0 && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            return new(true, integer, integer);
        return new(false, 0, double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
    }

    /// <summary>PHP's <c>===</c>: the same type and value (<c>1 !== 1.0</c>).</summary>
    public bool Same(PhpNumber other) => IsInteger == other.IsInteger && (IsInteger ? Integer == other.Integer : Float.Equals(other.Float));

    /// <summary>PHP's <c>==</c> between numbers: <c>1 == 1.0</c>.</summary>
    public bool Loose(PhpNumber other) => IsInteger && other.IsInteger ? Integer == other.Integer : Float == other.Float;
}

/// <summary>
/// JSON comparison as Laravel's assertions do it, on the PHP values that <c>json_decode($json, true)</c> gives:
/// <list type="bullet">
/// <item>Objects decode to associative arrays, so key order does not matter (Laravel sorts keys before comparing).
/// An object whose keys are exactly <c>"0"</c>..<c>"n-1"</c> decodes to the same array as a list, and <c>{}</c> and
/// <c>[]</c> both decode to <c>[]</c>; these compare equal, as they do in Laravel.</item>
/// <item>Lists keep their order.</item>
/// <item>Numbers decode to <c>int</c> (no fraction or exponent, within 64 bits) or <c>float</c>.</item>
/// <item>Strings compare by their decoded text, so <c>"é"</c> equals <c>"é"</c>.</item>
/// </list>
/// Strict is PHPUnit's <c>assertSame</c> and the <c>json_encode</c> comparison of <c>assertExactJson</c>: the types
/// must match, so <c>"1"</c> is not <c>1</c>, and <c>1</c> (int) is not <c>1.0</c> (float); <c>1.0</c> and
/// <c>1.00</c> are the same float. Loose is PHP's <c>==</c>, which <c>assertJson</c> uses by default: <c>1 == 1.0</c>
/// and <c>"1" == 1</c> (a numeric string equals its number). LaraNet does not copy PHP's other loose rules, such as
/// <c>true == "x"</c> or <c>null == false</c>.
/// </summary>
internal static class JsonCompare
{
    /// <param name="expected">The expected JSON.</param>
    /// <param name="actual">The actual JSON.</param>
    /// <param name="strict">PHP's <c>===</c> rather than <c>==</c> for values.</param>
    /// <param name="keyOrder">
    /// Object keys must also be in the same order, as PHPUnit's <c>assertSame</c> on two arrays requires; true for
    /// <c>assertJsonPath</c>, which compares without sorting, false where Laravel sorts the keys first.
    /// </param>
    public static bool Equal(JsonNode? expected, JsonNode? actual, bool strict = true, bool keyOrder = false)
    {
        if (IsNull(expected))
            return IsNull(actual);
        if (IsNull(actual))
            return false;

        if (AsList(expected) is { } el)
        {
            if (AsList(actual) is not { } al || al.Count != el.Count)
                return false;
            for (var i = 0; i < el.Count; i++)
            {
                if (!Equal(el[i], al[i], strict, keyOrder))
                    return false;
            }
            return true;
        }
        if (expected is JsonObject eo)
        {
            if (actual is not JsonObject ao || AsList(actual) is not null || ao.Count != eo.Count)
                return false;
            if (keyOrder && !eo.Select(static p => p.Key).SequenceEqual(ao.Select(static p => p.Key), StringComparer.Ordinal))
                return false;
            foreach (var (key, value) in eo)
            {
                if (!ao.TryGetPropertyValue(key, out var other) || !Equal(value, other, strict, keyOrder))
                    return false;
            }
            return true;
        }
        return expected is JsonValue e && actual is JsonValue a && ValuesEqual(e, a, strict);
    }

    /// <summary>A JSON string literal, without escaping non-ASCII text (JSON_UNESCAPED_UNICODE).</summary>
    internal static string Quote(string text) => "\"" + JsonEncodedText.Encode(text, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

    private static bool IsNull(JsonNode? node) => node is null || node is JsonValue v && v.GetValueKind() == JsonValueKind.Null;

    /// <summary>
    /// The node as a PHP list: a JSON array, or an object whose keys are exactly the integers 0..n-1 in some order
    /// (sorted by key), which PHP decodes to the same array.
    /// </summary>
    internal static List<JsonNode?>? AsList(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                return [.. array];
            case JsonObject obj:
                var items = new JsonNode?[obj.Count];
                foreach (var (key, value) in obj)
                {
                    if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                        index >= items.Length || index.ToString(CultureInfo.InvariantCulture) != key)
                        return null;
                    items[index] = value;
                }
                return [.. items];
            default:
                return null;
        }
    }

    private static bool ValuesEqual(JsonValue expected, JsonValue actual, bool strict)
    {
        var ek = expected.GetValueKind();
        var ak = actual.GetValueKind();
        if (ek == JsonValueKind.Number && ak == JsonValueKind.Number)
        {
            var e = PhpNumber.From(expected);
            var a = PhpNumber.From(actual);
            return strict ? e.Same(a) : e.Loose(a);
        }
        if (ek == ak)
            return ek != JsonValueKind.String || expected.GetValue<string>() == actual.GetValue<string>();
        if (strict)
            return false;
        // PHP 8's ==: a numeric string equals the number.
        if (ek == JsonValueKind.String && ak == JsonValueKind.Number || ek == JsonValueKind.Number && ak == JsonValueKind.String)
        {
            var text = (ek == JsonValueKind.String ? expected : actual).GetValue<string>().Trim();
            var number = PhpNumber.From(ek == JsonValueKind.Number ? expected : actual);
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed == number.Float;
        }
        return false;
    }

    /// <summary>
    /// Laravel's <c>assertJson($array)</c> (<c>assertArraySubset</c>): every key of <paramref name="expected"/> is in
    /// <paramref name="actual"/> with a matching value; nested objects and lists match the same way, lists by index.
    /// </summary>
    public static bool Subset(JsonNode? expected, JsonNode? actual, bool strict)
    {
        // An empty subset ([] or {}) matches any array or object, as array_replace_recursive($actual, []) is $actual.
        if (expected is JsonArray { Count: 0 } or JsonObject { Count: 0 })
            return actual is JsonArray or JsonObject;
        if (AsList(expected) is { } el)
        {
            if (AsList(actual) is not { } al || al.Count < el.Count)
                return false;
            for (var i = 0; i < el.Count; i++)
            {
                if (!Subset(el[i], al[i], strict))
                    return false;
            }
            return true;
        }
        if (expected is JsonObject eo)
        {
            if (actual is not JsonObject ao)
                return false;
            foreach (var (key, value) in eo)
            {
                if (!ao.TryGetPropertyValue(key, out var other) || !Subset(value, other, strict))
                    return false;
            }
            return true;
        }
        return Equal(expected, actual, strict);
    }

    /// <summary>
    /// The text Laravel searches in <c>assertJsonFragment</c> and <c>assertJsonMissing</c>: <c>json_encode</c> of the
    /// value after <c>Arr::sortRecursive</c>, which sorts object keys and also the items of every list.
    /// </summary>
    internal static string Canonical(JsonNode? node)
    {
        if (IsNull(node))
            return "null";
        if (AsList(node) is { } list)
        {
            var items = list.Select(Canonical).ToList();
            items.Sort(StringComparer.Ordinal);
            return "[" + string.Join(",", items) + "]";
        }
        if (node is JsonObject obj)
            return "{" + string.Join(",", obj.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => Quote(p.Key) + ":" + Canonical(p.Value))) + "}";
        var value = (JsonValue)node!;
        return value.GetValueKind() switch
        {
            JsonValueKind.Number => PhpNumber.From(value) is { IsInteger: true } n ? n.Integer.ToString(CultureInfo.InvariantCulture) : PhpNumber.From(value).Float.ToString("R", CultureInfo.InvariantCulture),
            JsonValueKind.String => Quote(value.GetValue<string>()),
            JsonValueKind.True => "true",
            _ => "false",
        };
    }

    /// <summary>
    /// Whether some object anywhere in <paramref name="actual"/> has <paramref name="key"/> with <paramref name="value"/>
    /// (one pair of Laravel's <c>assertJsonFragment</c>): the value must be the same JSON, with types, object key order
    /// and list order ignored as <c>Arr::sortRecursive</c> ignores them.
    /// </summary>
    public static bool ContainsPair(JsonNode? actual, string key, JsonNode? value) => ContainsPair(actual, key, Canonical(value));

    private static bool ContainsPair(JsonNode? actual, string key, string canonical)
    {
        if (actual is JsonArray array)
            return array.Any(child => ContainsPair(child, key, canonical));
        if (actual is JsonObject obj)
        {
            if (obj.TryGetPropertyValue(key, out var found) && Canonical(found) == canonical)
                return true;
            return obj.Any(pair => ContainsPair(pair.Value, key, canonical));
        }
        return false;
    }
}
