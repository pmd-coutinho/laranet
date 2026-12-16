using System.Globalization;
using System.Text;

namespace LaraNet.Core.Web;

/// <summary>
/// Laravel's <c>RouteUrlGenerator::to</c> for signed URLs, byte for byte, because the HMAC covers the URL text: a
/// URL that differs by one escape is a different signature. What it reproduces:
/// <list type="bullet">
/// <item>route parameters escaped as Laravel does: <c>%</c>, <c>?</c> and <c>#</c> escaped, then the whole URL
/// <c>rawurlencode</c>d and Laravel's <c>$dontEncode</c> characters put back, so <c>/ @ : ; , = + ! * | &amp;</c>
/// stay literal in a path parameter (LaraNet's <see cref="UrlGenerator"/> escapes them);</item>
/// <item>PHP's <c>ksort</c> order for the keys, with PHP 8's comparison (integer keys, numeric strings);</item>
/// <item>integer keys ("0", "7") as Laravel's positional parameters: their values follow the keyed query values,
/// without a key; when there is one, a numeric string key ("01", "1.5") is emitted both ways, as
/// <c>getNumericParameters</c> does (without an integer key it stays keyed only).</item>
/// </list>
/// Two refusals, where Laravel's output is not a function of the parameters: positional values that would fill route
/// parameters given no value (LaraNet requires every route parameter by name), and key sets PHP's <c>ksort</c> cannot
/// order consistently (numeric and non-numeric keys whose numeric and string orders disagree, so PHP's result
/// depends on its sort algorithm).
/// </summary>
internal static class LaravelRouteUrl
{
    public static string Build(string root, string routeName, string template, IReadOnlyList<(string Name, string? Value)> parameters, bool absolute)
    {
        var used = new bool[parameters.Count];
        var path = new StringBuilder(template.Length + 16);
        var rest = template.AsSpan();
        while (rest.Length > 0)
        {
            var open = rest.IndexOf('{');
            if (open < 0)
            {
                path.Append(rest);
                break;
            }
            path.Append(rest[..open]);
            var close = rest[open..].IndexOf('}') + open;
            var parameter = rest[(open + 1)..close];
            var colon = parameter.IndexOf(':');
            var key = (colon >= 0 ? parameter[..colon] : parameter).ToString();
            var index = -1;
            for (var i = 0; i < parameters.Count; i++)
            {
                if (string.Equals(parameters[i].Name, key, StringComparison.Ordinal))
                    index = i;
            }
            if (index < 0 || string.IsNullOrEmpty(parameters[index].Value))
                throw new InvalidOperationException($"Route '{routeName}' ({template}) needs a value for '{key}'; signed URLs take route parameters by name, not by position.");
            used[index] = true;
            var value = parameters[index].Value!;
            if (value is "." or "..")
                throw new ArgumentException($"Route '{routeName}' ({template}): '{key}' is \"{value}\", a dot segment that browsers remove from a URL path.", nameof(parameters));
            // RouteUrlGenerator::encodeParameter.
            path.Append(value.Replace("%", "%25", StringComparison.Ordinal).Replace("?", "%3F", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal));
            rest = rest[(close + 1)..];
        }
        // UrlGenerator::format: '/'.trim($path, '/') after the root, then the whole URL trimmed of '/'.
        var trimmedPath = path.ToString().Trim('/');
        if (HasPlaceholder(trimmedPath))
            throw new InvalidOperationException($"Route '{routeName}' ({template}): a parameter value contains '{{...}}', which Laravel reports as a missing parameter.");

        // getRouteQueryString: http_build_query (RFC 3986) of the string keys, then the integer keys' values.
        // array_merge($named, $namedQuery, $positional): string keys first, then integer keys; is_numeric() picks
        // the unkeyed values from both.
        var keyed = new StringBuilder();
        var numericStrings = new List<string>();
        var integers = new List<string>();
        for (var i = 0; i < parameters.Count; i++)
        {
            if (used[i])
                continue;
            var (name, value) = parameters[i];
            if (IsIntegerKey(name))
            {
                integers.Add(RawUrlEncode(value ?? string.Empty));
                continue;
            }
            if (TryNumeric(name, out _))
                numericStrings.Add(RawUrlEncode(value ?? string.Empty));
            if (value is null)
                continue;
            if (keyed.Length > 0)
                keyed.Append('&');
            keyed.Append(RawUrlEncode(name)).Append('=').Append(RawUrlEncode(value));
        }
        var query = keyed.ToString();
        // getRouteQueryString appends getNumericParameters only when count($keyed) < count($parameters), that is,
        // when an integer key exists; numeric string keys alone stay keyed only.
        if (integers.Count > 0)
            query += "&" + string.Join('&', numericStrings.Concat(integers));
        query = query.Trim('&');
        var tail = (trimmedPath.Length > 0 ? "/" + trimmedPath : string.Empty) + (query.Length > 0 ? "?" + query : string.Empty);

        // Laravel rawurlencodes the whole URL, root included, then restores $dontEncode. For a root of scheme, host
        // name and port that changes nothing; for an IPv6 literal it would write "%5B::1%5D", which Laravel's own
        // check (over the request's root) then rejects. LaraNet encodes only the path and query.
        var uri = root.TrimEnd('/') + DontEncode(RawUrlEncode(tail));
        if (absolute)
            return uri;
        // preg_replace('#^(//|[^/?])+#', '', $uri), then '/'.ltrim($uri, '/').
        var start = 0;
        while (start < uri.Length)
        {
            if (uri[start] == '/' && start + 1 < uri.Length && uri[start + 1] == '/')
                start += 2;
            else if (uri[start] is not '/' and not '?')
                start++;
            else
                break;
        }
        return "/" + uri[start..].TrimStart('/');
    }

    /// <summary>The list as a PHP array: a repeated key keeps its first position and takes its last value.</summary>
    public static List<(string Name, string? Value)> Distinct(List<(string Name, string? Value)> parameters)
    {
        var result = new List<(string Name, string? Value)>(parameters.Count);
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, value) in parameters)
        {
            if (positions.TryGetValue(name, out var at))
                result[at] = (name, value);
            else
            {
                positions[name] = result.Count;
                result.Add((name, value));
            }
        }
        return result;
    }

    /// <summary>PHP 8's <c>ksort($array)</c> (stable, <c>SORT_REGULAR</c>).</summary>
    public static void KeySort(List<(string Name, string? Value)> parameters)
    {
        var ordered = parameters.Select((p, i) => (p, i)).ToList();
        ordered.Sort((a, b) =>
        {
            var c = CompareKeys(a.p.Name, b.p.Name);
            return c != 0 ? c : a.i.CompareTo(b.i);
        });
        // PHP 8 compares mixed keys in ways that are not transitive (int 2 < "1e1" numerically, "1e1" < "B" < "2"
        // as strings...). Any stable sort gives PHP's order only when the comparison is consistent over these keys.
        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                if (CompareKeys(ordered[i].p.Name, ordered[j].p.Name) > 0)
                    throw new ArgumentException(
                        $"PHP's ksort has no consistent order for the signed URL keys [{string.Join(", ", parameters.Select(p => p.Name))}] " +
                        $"(\"{ordered[i].p.Name}\" and \"{ordered[j].p.Name}\" compare differently as numbers and as strings), so Laravel's URL depends on its sort algorithm. Rename the keys.", nameof(parameters));
            }
        }
        for (var i = 0; i < ordered.Count; i++)
            parameters[i] = ordered[i].p;
    }

    // php_array_key_compare_unstable_i: two integer keys numerically, two string keys with zendi_smart_strcmp, an
    // integer and a string with zend_compare (numerically when the string is numeric, else as strings).
    internal static int CompareKeys(string a, string b)
    {
        var aInt = IsIntegerKey(a);
        var bInt = IsIntegerKey(b);
        if (aInt && bInt)
            return long.Parse(a, CultureInfo.InvariantCulture).CompareTo(long.Parse(b, CultureInfo.InvariantCulture));
        if (!aInt && !bInt)
            return TryNumeric(a, out var x) && TryNumeric(b, out var y) ? Math.Sign(x.CompareTo(y)) : BinaryCompare(a, b);
        if (aInt)
            return TryNumeric(b, out var right) ? Math.Sign(((double)long.Parse(a, CultureInfo.InvariantCulture)).CompareTo(right)) : BinaryCompare(a, b);
        return TryNumeric(a, out var left) ? Math.Sign(left.CompareTo((double)long.Parse(b, CultureInfo.InvariantCulture))) : BinaryCompare(a, b);
    }

    /// <summary>True when PHP stores the key as an integer: a canonical decimal that fits in 64 bits ("7", "-3", not "07", "-0", "1.0").</summary>
    internal static bool IsIntegerKey(string key)
    {
        if (key.Length == 0 || key.Length > 20)
            return false;
        var digits = key[0] == '-' ? key.AsSpan(1) : key.AsSpan();
        if (digits.Length == 0 || (digits[0] == '0' && (digits.Length > 1 || key[0] == '-')))
            return false;
        foreach (var c in digits)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        return long.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    // PHP 8 numeric strings: optional leading and trailing whitespace, a sign, digits with an optional fraction and exponent.
    private static bool TryNumeric(string value, out double number)
    {
        number = 0;
        var text = value.AsSpan().Trim(" \t\n\r\v\f");
        if (text.Length == 0)
            return false;
        var i = 0;
        if (text[i] is '+' or '-')
            i++;
        var digits = 0;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            i++;
            digits++;
        }
        if (i < text.Length && text[i] == '.')
        {
            i++;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
                digits++;
            }
        }
        if (digits == 0)
            return false;
        if (i < text.Length && text[i] is 'e' or 'E')
        {
            var j = i + 1;
            if (j < text.Length && text[j] is '+' or '-')
                j++;
            var exponent = 0;
            while (j < text.Length && char.IsAsciiDigit(text[j]))
            {
                j++;
                exponent++;
            }
            if (exponent > 0)
                i = j;
        }
        return i == text.Length && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    // zend_binary_strcmp: the UTF-8 bytes, then the length.
    private static int BinaryCompare(string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a);
        var y = Encoding.UTF8.GetBytes(b);
        return Math.Sign(x.AsSpan().SequenceCompareTo(y));
    }

    private static bool HasPlaceholder(string uri)
    {
        var open = uri.IndexOf('{');
        return open >= 0 && uri.IndexOf('}', open + 1) > open;
    }

    /// <summary>PHP's <c>rawurlencode</c>: every UTF-8 byte but <c>A-Z a-z 0-9 - _ . ~</c> as <c>%XX</c>.</summary>
    internal static string RawUrlEncode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var result = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                result.Append((char)b);
            else
                result.Append('%').Append(HexDigits[b >> 4]).Append(HexDigits[b & 0xF]);
        }
        return result.ToString();
    }

    private const string HexDigits = "0123456789ABCDEF";

    // strtr($uri, RouteUrlGenerator::$dontEncode).
    private static string DontEncode(string encoded)
    {
        var result = new StringBuilder(encoded.Length);
        for (var i = 0; i < encoded.Length; i++)
        {
            if (encoded[i] == '%' && i + 2 < encoded.Length && Kept(encoded[i + 1], encoded[i + 2]) is { } c)
            {
                result.Append(c);
                i += 2;
            }
            else
                result.Append(encoded[i]);
        }
        return result.ToString();
    }

    private static char? Kept(char high, char low) => (high, low) switch
    {
        ('2', 'F') => '/',
        ('4', '0') => '@',
        ('3', 'A') => ':',
        ('3', 'B') => ';',
        ('2', 'C') => ',',
        ('3', 'D') => '=',
        ('2', 'B') => '+',
        ('2', '1') => '!',
        ('2', 'A') => '*',
        ('7', 'C') => '|',
        ('3', 'F') => '?',
        ('2', '6') => '&',
        ('2', '3') => '#',
        ('2', '5') => '%',
        _ => null,
    };
}
