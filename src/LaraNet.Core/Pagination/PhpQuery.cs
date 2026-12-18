using System.Collections;
using System.Globalization;
using System.Text;

namespace LaraNet.Core.Pagination;

/// <summary>
/// A PHP array as a paginator's query holds it: ordered entries whose keys are strings or integers, and whose values
/// are strings, numbers, booleans, null or nested arrays. Paginator URLs are built from it with PHP's
/// <c>http_build_query</c> (RFC 3986), and <see cref="ParseQueryString"/> reads a query string as PHP's
/// <c>parse_str</c> does, so <c>WithQueryString()</c> gives Laravel's URLs byte for byte.
/// </summary>
public sealed class PhpArray : IEnumerable<KeyValuePair<object, object?>>
{
    private readonly List<KeyValuePair<object, object?>> _entries = [];
    private long _nextIndex;

    // Past a few entries, a key-to-position index: a lookup and a Set stay O(1), so building an array of n keys (from
    // unserialize, parse_str or JSON) is linear, not quadratic. Keys are normalized to long or string, whose Equals
    // and GetHashCode are exact, so the default comparer is right. Rebuilt lazily after a Remove shifts positions.
    private const int IndexThreshold = 16;
    private Dictionary<object, int>? _index;

    /// <summary>The number of entries.</summary>
    public int Count => _entries.Count;

    /// <summary>The value at <paramref name="key"/> (a string, or a <see cref="long"/> for an integer key), or null.</summary>
    public object? this[object key] => IndexOf(Normalize(key)) is var i and >= 0 ? _entries[i].Value : null;

    /// <summary>True when the array holds <paramref name="key"/>.</summary>
    public bool ContainsKey(object key) => IndexOf(Normalize(key)) >= 0;

    /// <summary>
    /// Sets <paramref name="key"/> (PHP's <c>$array[$key] = $value</c>): an existing key keeps its position, a
    /// decimal integer string such as <c>"5"</c> becomes the integer key 5.
    /// </summary>
    public void Set(object key, object? value)
    {
        var normalized = Normalize(key);
        var index = IndexOf(normalized);
        if (index >= 0)
            _entries[index] = new(normalized, value);
        else
        {
            _entries.Add(new(normalized, value));
            _index?.Add(normalized, _entries.Count - 1);
            if (normalized is long n && n >= _nextIndex)
                _nextIndex = n == long.MaxValue ? n : n + 1;
        }
    }

    /// <summary>Appends <paramref name="value"/> with the next integer key (PHP's <c>$array[] = $value</c>).</summary>
    public void Append(object? value) => Set(_nextIndex, value);

    /// <summary>Removes <paramref name="key"/>.</summary>
    public bool Remove(object key)
    {
        var index = IndexOf(Normalize(key));
        if (index < 0)
            return false;
        _entries.RemoveAt(index);
        _index = null;
        return true;
    }

    /// <summary>A copy (nested arrays are copied too).</summary>
    public PhpArray Clone()
    {
        var copy = new PhpArray { _nextIndex = _nextIndex };
        foreach (var (key, value) in _entries)
            copy._entries.Add(new(key, value is PhpArray nested ? nested.Clone() : value));
        return copy;
    }

    public IEnumerator<KeyValuePair<object, object?>> GetEnumerator() => _entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private int IndexOf(object key)
    {
        if (_entries.Count > IndexThreshold)
        {
            if (_index is null)
            {
                _index = new Dictionary<object, int>(_entries.Count * 2);
                for (var i = 0; i < _entries.Count; i++)
                    _index[_entries[i].Key] = i;
            }
            return _index.TryGetValue(key, out var found) ? found : -1;
        }
        for (var i = 0; i < _entries.Count; i++)
        {
            if (key is long n ? _entries[i].Key is long m && m == n : _entries[i].Key is string s && string.Equals(s, (string)key, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    /// <summary>PHP's <c>array_merge($this, $other)</c>: string keys overwrite, integer keys are renumbered from 0.</summary>
    public PhpArray Merge(PhpArray other)
    {
        var result = new PhpArray();
        foreach (var (key, value) in _entries)
        {
            if (key is long)
                result.Append(value);
            else
                result.Set(key, value);
        }
        foreach (var (key, value) in other._entries)
        {
            if (key is long)
                result.Append(value);
            else
                result.Set(key, value);
        }
        return result;
    }

    /// <summary>
    /// A PHP value from a .NET one: strings, booleans and null as they are; integers as <see cref="long"/>; other
    /// numbers as <see cref="double"/>; dictionaries and key/value sequences as arrays with their keys; other sequences
    /// as lists.
    /// </summary>
    public static object? FromValue(object? value) => value switch
    {
        null => null,
        string or bool or long or double or PhpArray => value,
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
        Enum e => Convert.ToInt64(e, CultureInfo.InvariantCulture),
        IFormattable and not IEnumerable => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        IEnumerable<KeyValuePair<string, object?>> pairs => FromPairs(pairs),
        IEnumerable<KeyValuePair<string, string?>> pairs => FromPairs(pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value))),
        IDictionary dictionary => FromDictionary(dictionary),
        IEnumerable sequence => FromSequence(sequence),
        _ => value.ToString(),
    };

    private static PhpArray FromPairs(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var array = new PhpArray();
        foreach (var (key, value) in pairs)
            array.Set(key, FromValue(value));
        return array;
    }

    private static PhpArray FromDictionary(IDictionary dictionary)
    {
        var array = new PhpArray();
        foreach (DictionaryEntry entry in dictionary)
            array.Set(entry.Key is string or long ? entry.Key : Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty, FromValue(entry.Value));
        return array;
    }

    private static PhpArray FromSequence(IEnumerable sequence)
    {
        var array = new PhpArray();
        foreach (var item in sequence)
            array.Append(FromValue(item));
        return array;
    }

    /// <summary>PHP's array key normalization: a canonical decimal integer string is an integer key.</summary>
    internal static object Normalize(object key) => key switch
    {
        long => key,
        int i => (long)i,
        string s when IsIntegerKey(s, out var n) => n,
        string s => s,
        _ => Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    // ZEND_HANDLE_NUMERIC_STR: optional '-', no leading zero (except "0"), no "-0", within the long range.
    private static bool IsIntegerKey(string s, out long value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 20)
            return false;
        var start = s[0] == '-' ? 1 : 0;
        if (start == s.Length)
            return false;
        if (s[start] == '0' && (s.Length - start > 1 || start == 1))
            return false;
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] is < '0' or > '9')
                return false;
        }
        return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// PHP's <c>parse_str</c> (the rules that fill <c>$_GET</c>): pairs split on <c>&amp;</c>, names and values
    /// URL-decoded (<c>+</c> is a space), leading spaces dropped from names, spaces and dots in the base name made
    /// underscores, <c>a[b][]</c> nesting, an unterminated <c>[</c> made an underscore, and later duplicates winning.
    /// </summary>
    public static PhpArray ParseQueryString(string? query)
    {
        var result = new PhpArray();
        if (string.IsNullOrEmpty(query))
            return result;
        var span = query.AsSpan();
        if (span[0] == '?')
            span = span[1..];
        foreach (var range in span.Split('&'))
        {
            var pair = span[range];
            if (pair.IsEmpty)
                continue;
            var equals = pair.IndexOf('=');
            var name = UrlDecode(equals < 0 ? pair : pair[..equals]);
            var value = equals < 0 ? string.Empty : UrlDecode(pair[(equals + 1)..]);
            Register(result, name, value);
        }
        return result;
    }

    private static void Register(PhpArray target, string rawName, string value)
    {
        // The name ends at a NUL, as in C.
        var nul = rawName.IndexOf('\0');
        var name = (nul >= 0 ? rawName[..nul] : rawName).TrimStart(' ').ToCharArray();
        var length = name.Length;
        var bracket = -1;
        for (var p = 0; p < length; p++)
        {
            if (name[p] is ' ' or '.')
                name[p] = '_';
            else if (name[p] == '[')
            {
                bracket = p;
                break;
            }
        }
        var baseLength = bracket >= 0 ? bracket : length;
        if (baseLength == 0)
            return;

        string? index = new(name, 0, baseLength);
        var symbols = target;
        if (bracket >= 0)
        {
            var ip = bracket;
            while (true)
            {
                ip++;
                var indexStart = ip;
                string? newIndex;
                if (ip < length && name[ip] == ']')
                    newIndex = null;
                else
                {
                    var close = Array.IndexOf(name, ']', ip, length - ip);
                    if (close < 0)
                    {
                        // Not an index: the '[' and the ' ', '.' or '[' after it become '_', and the rest is the name.
                        name[indexStart - 1] = '_';
                        for (var p = indexStart; p < length; p++)
                        {
                            if (name[p] is ' ' or '.' or '[')
                                name[p] = '_';
                        }
                        // At the top level the base name now runs to the end; deeper, the previous index was already
                        // cut at its ']', so it stays as it was.
                        if (ReferenceEquals(symbols, target))
                            index = new string(name, 0, length);
                        break;
                    }
                    newIndex = new string(name, indexStart, close - indexStart);
                    ip = close;
                }

                PhpArray child;
                if (index is null)
                {
                    child = new PhpArray();
                    symbols.Append(child);
                }
                else if (symbols[index] is PhpArray existing)
                    child = existing;
                else
                {
                    child = new PhpArray();
                    symbols.Set(index, child);
                }
                symbols = child;
                index = newIndex;
                ip++;
                if (ip < length && name[ip] == '[')
                    continue;
                break;
            }
        }

        if (index is null)
            symbols.Append(value);
        else
            symbols.Set(index, value);
    }

    // php_url_decode: '+' is a space, %XX a byte; a '%' not followed by two hex digits stays.
    private static string UrlDecode(ReadOnlySpan<char> value)
    {
        if (value.IndexOfAny('%', '+') < 0)
            return value.ToString();
        var bytes = new List<byte>(value.Length);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '+')
                bytes.Add((byte)' ');
            else if (c == '%' && i + 2 < value.Length && IsHex(value[i + 1]) && IsHex(value[i + 2]))
            {
                bytes.Add((byte)((Hex(value[i + 1]) << 4) | Hex(value[i + 2])));
                i += 2;
            }
            else if (c < 0x80)
                bytes.Add((byte)c);
            else
            {
                var rune = char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])
                    ? new Rune(c, value[++i])
                    : Rune.TryCreate(c, out var r) ? r : Rune.ReplacementChar;
                var written = rune.EncodeToUtf8(utf8);
                for (var k = 0; k < written; k++)
                    bytes.Add(utf8[k]);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    /// <summary>
    /// PHP's <c>http_build_query($array, '', '&amp;', PHP_QUERY_RFC3986)</c> (Laravel's <c>Arr::query</c>): null
    /// values are left out, booleans are 1 and 0, nested keys are written <c>a%5Bb%5D</c>.
    /// </summary>
    public string BuildQuery()
    {
        var builder = new StringBuilder();
        Build(builder, this, null, rfc1738: false);
        return builder.ToString();
    }

    /// <summary>
    /// M24: PHP's <c>http_build_query($array)</c> with its default RFC 1738 encoding (<c>urlencode</c>: a space is
    /// <c>+</c>), as Guzzle writes a form body.
    /// </summary>
    public string BuildFormQuery()
    {
        var builder = new StringBuilder();
        Build(builder, this, null, rfc1738: true);
        return builder.ToString();
    }

    private static void Build(StringBuilder builder, PhpArray array, string? prefix, bool rfc1738)
    {
        foreach (var (key, value) in array._entries)
        {
            if (value is null)
                continue;
            var encodedKey = key is long n ? n.ToString(CultureInfo.InvariantCulture) : Encode((string)key, rfc1738);
            var name = prefix is null ? encodedKey : prefix + "%5B" + encodedKey + "%5D";
            if (value is PhpArray nested)
            {
                Build(builder, nested, name, rfc1738);
                continue;
            }
            if (builder.Length > 0)
                builder.Append('&');
            builder.Append(name).Append('=').Append(Encode(ScalarToString(value), rfc1738));
        }
    }

    private static string Encode(string value, bool rfc1738) => rfc1738 ? UrlEncode(value) : RawUrlEncode(value);

    /// <summary>PHP's <c>urlencode</c>: every UTF-8 byte but <c>A-Z a-z 0-9 - _ .</c> as <c>%XX</c>, a space as <c>+</c>.</summary>
    internal static string UrlEncode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var result = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.')
                result.Append((char)b);
            else if (b == (byte)' ')
                result.Append('+');
            else
                result.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 0xF]);
        }
        return result.ToString();
    }

    /// <summary>A scalar as PHP's string conversion writes it (booleans 1 and 0, floats in the shortest form).</summary>
    internal static string ScalarToString(object value) => value switch
    {
        string s => s,
        bool b => b ? "1" : "0",
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => PhpJson.FormatDouble(d, forJson: false),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>PHP's <c>rawurlencode</c>: every UTF-8 byte but <c>A-Z a-z 0-9 - _ . ~</c> as <c>%XX</c>.</summary>
    internal static string RawUrlEncode(string value)
    {
        var plain = true;
        foreach (var c in value)
        {
            if (!(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' or '~'))
            {
                plain = false;
                break;
            }
        }
        if (plain)
            return value;
        var bytes = Encoding.UTF8.GetBytes(value);
        var result = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                result.Append((char)b);
            else
                result.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 0xF]);
        }
        return result.ToString();
    }
}
