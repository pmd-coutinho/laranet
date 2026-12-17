using System.Globalization;
using System.Numerics;
using System.Text;

namespace LaraNet.Core.Validation;

/// <summary>
/// The PHP semantics Laravel's rules rely on: <c>is_numeric</c>, string casts, loose (<c>==</c>) and strict
/// (<c>===</c>) comparison, <c>filter_var</c>'s integer, IP and MAC checks, <c>strtr</c>.
/// </summary>
internal static class Php
{
    /// <summary>PHP's <c>is_numeric</c> (PHP 8: leading and trailing whitespace allowed).</summary>
    public static bool IsNumeric(object? value) => value switch
    {
        long or int or double => true,
        string text => IsNumericString(text),
        _ => false,
    };

    public static bool IsNumericString(string text)
    {
        var i = 0;
        var end = text.Length;
        while (i < end && IsWhitespace(text[i]))
            i++;
        while (end > i && IsWhitespace(text[end - 1]))
            end--;
        if (i == end)
            return false;
        if (text[i] is '+' or '-')
            i++;
        var digits = 0;
        while (i < end && char.IsAsciiDigit(text[i]))
        {
            i++;
            digits++;
        }
        if (i < end && text[i] == '.')
        {
            i++;
            while (i < end && char.IsAsciiDigit(text[i]))
            {
                i++;
                digits++;
            }
        }
        if (digits == 0)
            return false;
        if (i < end && text[i] is 'e' or 'E')
        {
            i++;
            if (i < end && text[i] is '+' or '-')
                i++;
            var exponentDigits = 0;
            while (i < end && char.IsAsciiDigit(text[i]))
            {
                i++;
                exponentDigits++;
            }
            if (exponentDigits == 0)
                return false;
        }
        return i == end;
    }

    // is_numeric's whitespace: " \t\n\r\v\f".
    private static bool IsWhitespace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\v' or '\f';

    /// <summary>PHP's <c>(string)</c> cast. Arrays print as <c>Array</c>.</summary>
    public static string ToString(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        bool flag => flag ? "1" : string.Empty,
        long number => number.ToString(CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        double number => FloatToString(number),
        ValidationArray => "Array",
        ValidationFile file => file.Path,
        DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>
    /// A float as PHP prints it (<c>precision=14</c>, <c>%.14G</c>): <c>1.5</c>, <c>0.1</c>, <c>1.0E+25</c>,
    /// <c>1.0E-5</c>, <c>-0</c>.
    /// </summary>
    public static string FloatToString(double value)
    {
        if (double.IsNaN(value))
            return "NAN";
        if (double.IsInfinity(value))
            return value > 0 ? "INF" : "-INF";
        if (value == 0)
            return double.IsNegative(value) ? "-0" : "0";

        // 14 significant digits, rounded as printf does.
        var scientific = value.ToString("E13", CultureInfo.InvariantCulture); // -d.dddddddddddddE+xxx
        var negative = scientific[0] == '-';
        var mantissa = scientific.Substring(negative ? 1 : 0, scientific.IndexOf('E') - (negative ? 1 : 0)).Replace(".", string.Empty, StringComparison.Ordinal);
        var exponent = int.Parse(scientific.AsSpan(scientific.IndexOf('E') + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        mantissa = mantissa.TrimEnd('0');
        if (mantissa.Length == 0)
            mantissa = "0";

        var builder = new StringBuilder();
        if (negative)
            builder.Append('-');
        if (exponent < -4 || exponent >= 14)
        {
            builder.Append(mantissa[0]).Append('.');
            builder.Append(mantissa.Length > 1 ? mantissa.AsSpan(1) : "0");
            builder.Append('E').Append(exponent < 0 ? '-' : '+').Append(Math.Abs(exponent).ToString(CultureInfo.InvariantCulture));
            return builder.ToString();
        }
        if (exponent < 0)
        {
            builder.Append("0.").Append('0', -exponent - 1).Append(mantissa);
            return builder.ToString();
        }
        if (mantissa.Length <= exponent + 1)
        {
            builder.Append(mantissa).Append('0', exponent + 1 - mantissa.Length);
            return builder.ToString();
        }
        builder.Append(mantissa.AsSpan(0, exponent + 1)).Append('.').Append(mantissa.AsSpan(exponent + 1));
        return builder.ToString();
    }

    /// <summary>PHP's boolean cast.</summary>
    public static bool ToBool(object? value) => value switch
    {
        null => false,
        bool flag => flag,
        long number => number != 0,
        int number => number != 0,
        double number => number != 0,
        string text => text.Length != 0 && text != "0",
        ValidationArray array => array.Count != 0,
        _ => true,
    };

    /// <summary>PHP 8's loose comparison <c>==</c>.</summary>
    public static bool LooseEquals(object? a, object? b)
    {
        if (a is int ai)
            a = (long)ai;
        if (b is int bi)
            b = (long)bi;
        if (a is null && b is null)
            return true;
        if (a is bool || b is bool || a is null || b is null)
        {
            // null with a string compares as "" (null == "0" is false); otherwise both sides become booleans.
            if (a is null && b is string bs)
                return bs.Length == 0;
            if (b is null && a is string asText)
                return asText.Length == 0;
            return ToBool(a) == ToBool(b);
        }
        if (a is ValidationArray arrayA || b is ValidationArray)
        {
            if (a is not ValidationArray left || b is not ValidationArray right || left.Count != right.Count)
                return false;
            foreach (var (key, value) in left)
            {
                if (!right.TryGetValue(key, out var other) || !LooseEquals(value, other))
                    return false;
            }
            return true;
        }
        if (a is string sa && b is string sb)
        {
            if (IsNumericString(sa) && IsNumericString(sb))
                return CompareNumbers(sa, sb) == 0;
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }
        if (IsNumber(a) && IsNumber(b))
            return CompareNumbers(a!, b!) == 0;
        if (IsNumber(a) && b is string s2)
            return IsNumericString(s2) ? CompareNumbers(a!, s2) == 0 : string.Equals(ToString(a), s2, StringComparison.Ordinal);
        if (a is string s1 && IsNumber(b))
            return IsNumericString(s1) ? CompareNumbers(s1, b!) == 0 : string.Equals(s1, ToString(b), StringComparison.Ordinal);
        return Equals(a, b);
    }

    /// <summary>PHP's strict comparison <c>===</c>.</summary>
    public static bool StrictEquals(object? a, object? b)
    {
        if (a is int ai)
            a = (long)ai;
        if (b is int bi)
            b = (long)bi;
        switch (a)
        {
            case null:
                return b is null;
            case string sa:
                return b is string sb && string.Equals(sa, sb, StringComparison.Ordinal);
            case long la:
                return b is long lb && la == lb;
            case double da:
                return b is double db && da.Equals(db) && !double.IsNaN(da);
            case bool ba:
                return b is bool bb && ba == bb;
            case ValidationArray arrayA:
            {
                if (b is not ValidationArray arrayB || arrayA.Count != arrayB.Count)
                    return false;
                for (var i = 0; i < arrayA.Count; i++)
                {
                    var (keyA, valueA) = arrayA.At(i);
                    var (keyB, valueB) = arrayB.At(i);
                    if (keyA != keyB || !StrictEquals(valueA, valueB))
                        return false;
                }
                return true;
            }
            default:
                return ReferenceEquals(a, b) || Equals(a, b);
        }
    }

    /// <summary><c>in_array($needle, $haystack, $strict)</c>.</summary>
    public static bool InArray(object? needle, IEnumerable<object?> haystack, bool strict)
    {
        foreach (var item in haystack)
        {
            if (strict ? StrictEquals(needle, item) : LooseEquals(needle, item))
                return true;
        }
        return false;
    }

    public static bool IsNumber(object? value) => value is long or int or double;

    /// <summary>Compares two numeric values (numbers or numeric strings) as PHP does: as integers when both are, else as floats.</summary>
    public static int CompareNumbers(object a, object b)
    {
        if (TryLong(a, out var la) && TryLong(b, out var lb))
            return la.CompareTo(lb);
        return ToDouble(a).CompareTo(ToDouble(b));
    }

    private static bool TryLong(object value, out long result)
    {
        switch (value)
        {
            case long number:
                result = number;
                return true;
            case int number:
                result = number;
                return true;
            case string text:
                return long.TryParse(text.Trim(' ', '\t', '\n', '\r', '\v', '\f'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
            default:
                result = 0;
                return false;
        }
    }

    /// <summary>A numeric value as a float.</summary>
    public static double ToDouble(object? value) => value switch
    {
        long number => number,
        int number => number,
        double number => number,
        bool flag => flag ? 1 : 0,
        string text when IsNumericString(text) => double.Parse(text.Trim(' ', '\t', '\n', '\r', '\v', '\f'), NumberStyles.Float, CultureInfo.InvariantCulture),
        _ => 0,
    };

    /// <summary><c>filter_var($value, FILTER_VALIDATE_INT) !== false</c>.</summary>
    public static bool FilterInt(object? value)
    {
        switch (value)
        {
            case long or int:
                return true;
            case ValidationArray or null:
                return value is not null && false;
        }
        if (value is not (string or double or bool))
            return false;
        var text = ToString(value).AsSpan().Trim(" \t\r\v\n");
        if (text.Length == 0)
            return false;
        var i = 0;
        if (text[0] is '+' or '-')
            i++;
        if (i == text.Length)
            return false;
        if (text[i] == '0')
            return i + 1 == text.Length;
        for (var j = i; j < text.Length; j++)
        {
            if (!char.IsAsciiDigit(text[j]))
                return false;
        }
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    /// <summary><c>filter_var($value, FILTER_VALIDATE_IP[, FILTER_FLAG_IPV4|FILTER_FLAG_IPV6])</c>.</summary>
    public static bool FilterIp(object? value, bool v4 = true, bool v6 = true)
    {
        if (value is ValidationArray || value is null)
            return false;
        var text = ToString(value);
        if (text.Contains(':'))
            return v6 && IsIpv6(text);
        if (text.Contains('.'))
            return v4 && IsIpv4(text);
        return false;
    }

    // PHP's _php_filter_validate_ipv4: four decimal octets, no leading zeros, each at most 255.
    private static bool IsIpv4(ReadOnlySpan<char> text)
    {
        var i = 0;
        var octets = 0;
        while (i < text.Length)
        {
            if (!char.IsAsciiDigit(text[i]))
                return false;
            var leadingZero = text[i] == '0';
            var digits = 1;
            var number = text[i++] - '0';
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                number = number * 10 + (text[i++] - '0');
                if (number > 255 || ++digits > 3)
                    return false;
            }
            if (leadingZero && (number != 0 || digits > 1))
                return false;
            if (++octets == 4)
                return i == text.Length;
            if (i >= text.Length || text[i++] != '.')
                return false;
        }
        return false;
    }

    // PHP's _php_filter_validate_ipv6, ported line by line: "::" counts as one block.
    private static bool IsIpv6(string text)
    {
        var length = text.Length;
        var blocks = 0;
        var dot = text.IndexOf('.');
        if (dot >= 0)
        {
            var ipv4 = dot;
            while (ipv4 > 0 && text[ipv4 - 1] != ':')
                ipv4--;
            if (!IsIpv4(text.AsSpan(ipv4)))
                return false;
            length = ipv4;
            if (length < 2)
                return false;
            if (text[ipv4 - 2] != ':')
                length--;
            blocks = 2;
        }

        var compressed = -1;
        var i = 0;
        while (i < length)
        {
            if (text[i] == ':')
            {
                if (++i >= length)
                    return false;
                if (text[i] == ':')
                {
                    if (compressed >= 0)
                        return false;
                    compressed = blocks++;
                    if (++i == length)
                        return blocks <= 8;
                }
                else if (i - 1 == 0)
                {
                    return false;
                }
            }
            var digits = 0;
            while (i < length && char.IsAsciiHexDigit(text[i]))
            {
                digits++;
                i++;
            }
            if (digits is < 1 or > 4)
                return false;
            if (++blocks > 8)
                return false;
        }
        return (compressed >= 0 && blocks <= 8) || blocks == 8;
    }

    /// <summary><c>filter_var($value, FILTER_VALIDATE_MAC) !== false</c>.</summary>
    public static bool FilterMac(object? value)
    {
        if (value is ValidationArray || value is null)
            return false;
        var text = ToString(value);
        int tokens, length;
        char separator;
        switch (text.Length)
        {
            case 14:
                tokens = 3;
                length = 4;
                separator = '.';
                break;
            case 17 when text[2] is '-' or ':':
                tokens = 6;
                length = 2;
                separator = text[2];
                break;
            default:
                return false;
        }
        for (var t = 0; t < tokens; t++)
        {
            var offset = t * (length + 1);
            if (t > 0 && text[offset - 1] != separator)
                return false;
            for (var j = 0; j < length; j++)
            {
                if (!char.IsAsciiHexDigit(text[offset + j]))
                    return false;
            }
        }
        return true;
    }

    /// <summary>PHP's <c>strtr($text, $pairs)</c>: at each position the longest matching key is replaced, once.</summary>
    public static string Strtr(string text, IReadOnlyList<KeyValuePair<string, string>> pairs)
    {
        if (pairs.Count == 0 || text.Length == 0)
            return text;
        var builder = (StringBuilder?)null;
        var i = 0;
        var copied = 0;
        // Indexed, not foreach: enumerating the interface boxed an enumerator at every position of the text (P4).
        var count = pairs.Count;
        while (i < text.Length)
        {
            var bestLength = 0;
            string? replacement = null;
            var c = text[i];
            for (var k = 0; k < count; k++)
            {
                var (from, to) = pairs[k];
                if (from.Length > bestLength && from.Length <= text.Length - i && from[0] == c && string.CompareOrdinal(text, i, from, 0, from.Length) == 0)
                {
                    bestLength = from.Length;
                    replacement = to;
                }
            }
            if (replacement is null)
            {
                i++;
                continue;
            }
            builder ??= new StringBuilder(text.Length + 16);
            builder.Append(text, copied, i - copied).Append(replacement);
            i += bestLength;
            copied = i;
        }
        if (builder is null)
            return text;
        builder.Append(text, copied, text.Length - copied);
        return builder.ToString();
    }

    /// <summary>PHP's <c>str_replace</c> for one search string.</summary>
    public static string Replace(string text, string search, string replacement)
        => search.Length == 0 ? text : text.Replace(search, replacement, StringComparison.Ordinal);

    /// <summary>PHP's <c>str_ireplace</c> for one search string (ASCII case-insensitive).</summary>
    public static string ReplaceIgnoreCase(string text, string search, string replacement)
        => search.Length == 0 ? text : text.Replace(search, replacement, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>mb_strlen</c>: Unicode code points.</summary>
    public static int MbStrlen(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i++;
            count++;
        }
        return count;
    }

    /// <summary><c>Str::ucfirst</c>.</summary>
    public static string Ucfirst(string text)
        => text.Length == 0 ? text : string.Concat(text.Substring(0, 1).ToUpperInvariant(), text.AsSpan(1));

    /// <summary><c>Str::upper</c> (<c>mb_strtoupper</c>).</summary>
    public static string Upper(string text) => text.ToUpperInvariant();

    /// <summary><c>Str::lower</c> (<c>mb_strtolower</c>).</summary>
    public static string Lower(string text) => text.ToLowerInvariant();

    /// <summary>The PHP integer of an exact whole number, else null.</summary>
    public static BigInteger? ToBigInteger(string text)
        => BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
}
