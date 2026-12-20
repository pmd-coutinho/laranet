using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Illuminate\Support\Str</c>. Every method counts and cuts by Unicode code point where PHP's <c>mb_*</c>
/// functions do, and follows Laravel's source line by line (the conformance corpus in
/// <c>conformance/m26-laravel</c> diffs the results against PHP). Differences are listed in
/// <c>docs/parity/helpers.md</c>.
/// </summary>
public static partial class Str
{
    private const int MaxCaseCacheEntries = 4096;
    private const int MaxCaseCacheInputLength = 128;

    private static readonly ConcurrentDictionary<string, string> s_studlyCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> s_camelCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> s_snakeDefaultCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Value, string Delimiter), string> s_snakeCustomCache = new();
    private static int s_studlyCacheCount;
    private static int s_camelCacheCount;
    private static int s_snakeDefaultCacheCount;
    private static int s_snakeCustomCacheCount;

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();

    [GeneratedRegex(@"(.)(?=[A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex SnakeBoundaryRegex();

    private static Regex WhitespaceRun => WhitespaceRunRegex();
    private static Regex SnakeBoundary => SnakeBoundaryRegex();

    /// <summary><c>Str::of($string)</c>: the fluent <see cref="Stringable"/>.</summary>
    public static Stringable Of(string? value) => new(value ?? string.Empty);

    // ------------------------------------------------------------------------------------------ slicing

    /// <summary><c>Str::after</c>: what follows the first <paramref name="search"/>.</summary>
    public static string After(string subject, string search)
    {
        if (search.Length == 0)
            return subject;
        var index = subject.IndexOf(search, StringComparison.Ordinal);
        return index < 0 ? subject : subject[(index + search.Length)..];
    }

    /// <summary><c>Str::afterLast</c>.</summary>
    public static string AfterLast(string subject, string search)
    {
        if (search.Length == 0)
            return subject;
        var index = subject.LastIndexOf(search, StringComparison.Ordinal);
        return index < 0 ? subject : subject[(index + search.Length)..];
    }

    /// <summary><c>Str::before</c>.</summary>
    public static string Before(string subject, string search)
    {
        if (search.Length == 0)
            return subject;
        var index = subject.IndexOf(search, StringComparison.Ordinal);
        return index < 0 ? subject : subject[..index];
    }

    /// <summary><c>Str::beforeLast</c>.</summary>
    public static string BeforeLast(string subject, string search)
    {
        if (search.Length == 0)
            return subject;
        var index = subject.LastIndexOf(search, StringComparison.Ordinal);
        return index < 0 ? subject : subject[..index];
    }

    /// <summary><c>Str::between</c>: from the first <paramref name="from"/> to the last <paramref name="to"/> after it.</summary>
    public static string Between(string subject, string from, string to)
        => from.Length == 0 || to.Length == 0 ? subject : BeforeLast(After(subject, from), to);

    /// <summary><c>Str::betweenFirst</c>: the smallest slice between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public static string BetweenFirst(string subject, string from, string to)
        => from.Length == 0 || to.Length == 0 ? subject : Before(After(subject, from), to);

    /// <summary><c>Str::charAt</c>: the code point at <paramref name="index"/> (negative counts from the end), or null.</summary>
    public static string? CharAt(string subject, int index)
    {
        var length = Mb.Length(subject);
        if (index < 0 ? index < -length : index > length - 1)
            return null;
        return Mb.Substr(subject, index, 1);
    }

    /// <summary><c>Str::chopStart</c>: removes the first of <paramref name="needles"/> that starts the subject.</summary>
    public static string ChopStart(string subject, params IEnumerable<string> needles)
    {
        foreach (var needle in needles)
        {
            if (needle.Length > 0 && subject.StartsWith(needle, StringComparison.Ordinal))
                return subject[needle.Length..];
        }
        return subject;
    }

    /// <summary><c>Str::chopEnd</c>.</summary>
    public static string ChopEnd(string subject, params IEnumerable<string> needles)
    {
        foreach (var needle in needles)
        {
            if (needle.Length > 0 && subject.EndsWith(needle, StringComparison.Ordinal))
                return subject[..^needle.Length];
        }
        return subject;
    }

    // ------------------------------------------------------------------------------------------ tests

    /// <summary><c>Str::contains</c>: true when any needle (never empty) occurs.</summary>
    public static bool Contains(string? haystack, string needle, bool ignoreCase = false)
        => Contains(haystack, [needle], ignoreCase);

    /// <inheritdoc cref="Contains(string?, string, bool)"/>
    public static bool Contains(string? haystack, IEnumerable<string> needles, bool ignoreCase = false)
    {
        if (haystack is null)
            return false;
        if (ignoreCase)
            haystack = Mb.Lower(haystack);
        foreach (var needle in needles)
        {
            var n = ignoreCase ? Mb.Lower(needle) : needle;
            if (n.Length > 0 && haystack.Contains(n, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary><c>Str::containsAll</c>.</summary>
    public static bool ContainsAll(string? haystack, IEnumerable<string> needles, bool ignoreCase = false)
    {
        foreach (var needle in needles)
        {
            if (!Contains(haystack, needle, ignoreCase))
                return false;
        }
        return true;
    }

    /// <summary><c>Str::doesntContain</c>.</summary>
    public static bool DoesntContain(string? haystack, string needle, bool ignoreCase = false) => !Contains(haystack, needle, ignoreCase);

    /// <inheritdoc cref="DoesntContain(string?, string, bool)"/>
    public static bool DoesntContain(string? haystack, IEnumerable<string> needles, bool ignoreCase = false) => !Contains(haystack, needles, ignoreCase);

    /// <summary><c>Str::startsWith</c>.</summary>
    public static bool StartsWith(string? haystack, string needle) => haystack is not null && needle.Length > 0 && haystack.StartsWith(needle, StringComparison.Ordinal);

    /// <inheritdoc cref="StartsWith(string?, string)"/>
    public static bool StartsWith(string? haystack, IEnumerable<string> needles)
    {
        if (haystack is null)
            return false;
        foreach (var needle in needles)
        {
            if (needle.Length > 0 && haystack.StartsWith(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary><c>Str::doesntStartWith</c>.</summary>
    public static bool DoesntStartWith(string? haystack, string needle) => !StartsWith(haystack, needle);

    /// <inheritdoc cref="DoesntStartWith(string?, string)"/>
    public static bool DoesntStartWith(string? haystack, IEnumerable<string> needles) => !StartsWith(haystack, needles);

    /// <summary><c>Str::endsWith</c>.</summary>
    public static bool EndsWith(string? haystack, string needle) => haystack is not null && needle.Length > 0 && haystack.EndsWith(needle, StringComparison.Ordinal);

    /// <inheritdoc cref="EndsWith(string?, string)"/>
    public static bool EndsWith(string? haystack, IEnumerable<string> needles)
    {
        if (haystack is null)
            return false;
        foreach (var needle in needles)
        {
            if (needle.Length > 0 && haystack.EndsWith(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary><c>Str::doesntEndWith</c>.</summary>
    public static bool DoesntEndWith(string? haystack, string needle) => !EndsWith(haystack, needle);

    /// <inheritdoc cref="DoesntEndWith(string?, string)"/>
    public static bool DoesntEndWith(string? haystack, IEnumerable<string> needles) => !EndsWith(haystack, needles);

    /// <summary>
    /// <c>Str::is</c>: whether the value matches a pattern where <c>*</c> stands for any run of characters. Matched by
    /// a linear scan, never a regular expression, so no pattern can backtrack catastrophically.
    /// </summary>
    public static bool Is(string pattern, string? value, bool ignoreCase = false) => Is([pattern], value, ignoreCase);

    /// <inheritdoc cref="Is(string, string?, bool)"/>
    public static bool Is(IEnumerable<string> patterns, string? value, bool ignoreCase = false)
    {
        value ??= string.Empty;
        foreach (var pattern in patterns)
        {
            if (pattern == "*" || pattern == value)
                return true;
            if (ignoreCase && Mb.Lower(pattern) == Mb.Lower(value))
                return true;
            if (pattern.Contains('*') && Wildcard(pattern, value, ignoreCase))
                return true;
        }
        return false;
    }

    internal static bool Wildcard(string pattern, string value, bool ignoreCase)
    {
        if (ignoreCase)
        {
            pattern = Mb.Lower(pattern);
            value = Mb.Lower(value);
        }
        int p = 0, v = 0, star = -1, mark = 0;
        while (v < value.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = v;
            }
            else if (p < pattern.Length && pattern[p] == value[v])
            {
                p++;
                v++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                v = ++mark;
            }
            else
                return false;
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }

    /// <summary><c>Str::isAscii</c>: no byte above 0x7F and no control characters other than tab and line breaks.</summary>
    public static bool IsAscii(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return true;
        foreach (var c in value)
        {
            if (!(c is '\t' or '\n' or '\r' or '\u0010' or '\u0013' || (c >= ' ' && c <= '~')))
                return false;
        }
        return true;
    }

    /// <summary><c>Str::isJson</c>, with PHP's depth limit of 512.</summary>
    public static bool IsJson(string? value)
    {
        if (value is null)
            return false;
        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(value, new System.Text.Json.JsonDocumentOptions { MaxDepth = 512 });
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary><c>Str::isUuid</c>: any version, or exactly <paramref name="version"/> (0 is the nil UUID, 8 and below by version nibble).</summary>
    public static bool IsUuid(string? value, int? version = null)
    {
        if (value is null || value.Length != 36)
            return false;
        for (var i = 0; i < 36; i++)
        {
            var c = value[i];
            if (i is 8 or 13 or 18 or 23 ? c != '-' : !char.IsAsciiHexDigit(c))
                return false;
        }
        if (version is null)
            return true;
        if (version == 0)
            return value == "00000000-0000-0000-0000-000000000000";
        var variant = value[19];
        return value[14] - '0' == version && variant is '8' or '9' or 'a' or 'b' or 'A' or 'B';
    }

    /// <summary><c>Str::isUlid</c>: 26 Crochford base32 characters whose first is at most 7 (48 bits of time).</summary>
    public static bool IsUlid(string? value) => value is not null && Support.Ulid.TryParse(value, out _);

    // ------------------------------------------------------------------------------------------ case

    /// <summary><c>Str::lower</c>.</summary>
    public static string Lower(string? value) => Mb.Lower(value ?? string.Empty);

    /// <summary><c>Str::upper</c>.</summary>
    public static string Upper(string? value) => Mb.Upper(value ?? string.Empty);

    /// <summary><c>Str::title</c>: <c>MB_CASE_TITLE</c>.</summary>
    public static string Title(string? value) => Mb.Title(value ?? string.Empty);

    /// <summary><c>Str::convertCase</c>.</summary>
    public static string ConvertCase(string value, CaseMode mode = CaseMode.Fold)
        => mode switch
        {
            CaseMode.Upper => Mb.Upper(value),
            CaseMode.Lower => Mb.Lower(value),
            CaseMode.Title => Mb.Title(value),
            _ => Mb.Fold(value),
        };

    /// <summary><c>Str::lcfirst</c>.</summary>
    public static string Lcfirst(string value) => Mb.Lower(Mb.Substr(value, 0, 1)) + Mb.Substr(value, 1);

    /// <summary><c>Str::ucfirst</c>.</summary>
    public static string Ucfirst(string value) => Mb.Upper(Mb.Substr(value, 0, 1)) + Mb.Substr(value, 1);

    internal static string PhpUcfirst(string value) => value.Length == 0 || !(value[0] is >= 'a' and <= 'z') ? value : char.ToUpperInvariant(value[0]) + value[1..];

    /// <summary>PHP's native <c>ucwords</c>: ASCII only, after space, tab, CR, LF, FF and VT.</summary>
    internal static string PhpUcwords(string value)
    {
        var chars = value.ToCharArray();
        var boundary = true;
        for (var i = 0; i < chars.Length; i++)
        {
            if (boundary && chars[i] is >= 'a' and <= 'z')
                chars[i] = (char)(chars[i] - 32);
            boundary = chars[i] is ' ' or '\t' or '\r' or '\n' or '\f' or '\v';
        }
        return new string(chars);
    }

    /// <summary><c>Str::ucwords</c>: upper-cases a lower-case letter at the start or after one of <paramref name="separators"/>.</summary>
    public static string Ucwords(string value, string separators = " \t\r\n\f\v")
    {
        var builder = new StringBuilder(value.Length);
        var runes = Mb.Runes(value);
        var boundary = true;
        foreach (var rune in runes)
        {
            if (boundary && System.Text.Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.LowercaseLetter)
                builder.Append(Mb.Upper(rune.ToString()));
            else
                builder.Append(rune.ToString());
            boundary = rune.IsBmp && separators.Contains((char)rune.Value);
        }
        return builder.ToString();
    }

    /// <summary><c>Str::ucsplit</c>: splits before each upper-case letter.</summary>
    public static List<string> Ucsplit(string value)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (System.Text.Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.UppercaseLetter && current.Length > 0)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            current.Append(rune.ToString());
        }
        if (current.Length > 0)
            parts.Add(current.ToString());
        return parts;
    }

    /// <summary><c>Str::studly</c> (and <c>pascal</c>).</summary>
    public static string Studly(string value)
    {
        if (value.Length == 0)
            return value;
        if (s_studlyCache.TryGetValue(value, out var cached))
            return cached;
        var result = StudlyCore(value);
        if (value.Length <= MaxCaseCacheInputLength
            && Volatile.Read(ref s_studlyCacheCount) < MaxCaseCacheEntries
            && s_studlyCache.TryAdd(value, result))
            Interlocked.Increment(ref s_studlyCacheCount);
        return result;
    }

    private static string StudlyCore(string value)
    {
        if (System.Text.Ascii.IsValid(value))
            return StudlyAscii(value, camel: false);
        var words = WhitespaceRun.Split(value.Replace('-', ' ').Replace('_', ' '));
        var builder = new StringBuilder(value.Length);
        foreach (var word in words)
            builder.Append(Ucfirst(word));
        return builder.ToString();
    }

    private static string StudlyAscii(string value, bool camel)
    {
        var len = value.Length;
        char[]? rented = null;
        Span<char> buf = len <= 256 ? stackalloc char[len] : (rented = ArrayPool<char>.Shared.Rent(len));
        try
        {
            var pos = 0;
            var wordStart = true;
            var changed = false;
            for (var i = 0; i < len; i++)
            {
                var c = value[i];
                if (c is '-' or '_' or ' ' or '\t' or '\n' or '\r' or '\f' or '\v')
                {
                    wordStart = true;
                    changed = true;
                    continue;
                }
                char outChar;
                if (pos == 0 && camel)
                {
                    outChar = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
                }
                else if (wordStart)
                {
                    outChar = c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
                }
                else
                {
                    outChar = c;
                }
                if (outChar != c)
                    changed = true;
                buf[pos++] = outChar;
                wordStart = false;
            }
            if (!changed && pos == len)
                return value;
            return new string(buf[..pos]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary><c>Str::pascal</c>.</summary>
    public static string Pascal(string value) => Studly(value);

    /// <summary><c>Str::camel</c>.</summary>
    public static string Camel(string value)
    {
        if (value.Length == 0)
            return value;
        if (s_camelCache.TryGetValue(value, out var cached))
            return cached;
        var result = System.Text.Ascii.IsValid(value)
            ? StudlyAscii(value, camel: true)
            : Lcfirst(Studly(value));
        if (value.Length <= MaxCaseCacheInputLength
            && Volatile.Read(ref s_camelCacheCount) < MaxCaseCacheEntries
            && s_camelCache.TryAdd(value, result))
            Interlocked.Increment(ref s_camelCacheCount);
        return result;
    }

    /// <summary><c>Str::snake</c>.</summary>
    public static string Snake(string value, string delimiter = "_")
    {
        if (value.Length == 0)
            return value;
        if (delimiter == "_")
        {
            if (s_snakeDefaultCache.TryGetValue(value, out var cached))
                return cached;
            var result = SnakeCore(value, delimiter);
            if (value.Length <= MaxCaseCacheInputLength
                && Volatile.Read(ref s_snakeDefaultCacheCount) < MaxCaseCacheEntries
                && s_snakeDefaultCache.TryAdd(value, result))
                Interlocked.Increment(ref s_snakeDefaultCacheCount);
            return result;
        }
        var key = (value, delimiter);
        if (s_snakeCustomCache.TryGetValue(key, out var customCached))
            return customCached;
        var customResult = SnakeCore(value, delimiter);
        if (value.Length <= MaxCaseCacheInputLength
            && delimiter.Length <= 8
            && Volatile.Read(ref s_snakeCustomCacheCount) < MaxCaseCacheEntries
            && s_snakeCustomCache.TryAdd(key, customResult))
            Interlocked.Increment(ref s_snakeCustomCacheCount);
        return customResult;
    }

    private static string SnakeCore(string value, string delimiter)
    {
        if (IsAlreadyAsciiSnake(value, delimiter))
            return value;
        if (System.Text.Ascii.IsValid(value) && delimiter.Length == 1 && delimiter[0] < 0x80)
            return SnakeAscii(value, delimiter[0]);
        value = WhitespaceRun.Replace(PhpUcwords(value), string.Empty);
        return Lower(SnakeBoundary.Replace(value, m => m.Groups[1].Value + delimiter));
    }

    private static string SnakeAscii(string value, char delimiter)
    {
        var maxLen = value.Length * 2;
        char[]? rented = null;
        Span<char> buf = maxLen <= 256 ? stackalloc char[maxLen] : (rented = ArrayPool<char>.Shared.Rent(maxLen));
        try
        {
            // Mirrors: WhitespaceRun.Replace(PhpUcwords(value), "") -> SnakeBoundary (.)(?=[A-Z]) -> Lower.
            var pos = 0;
            var wordBoundary = true;
            var hasPrev = false;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c is ' ' or '\t' or '\r' or '\n' or '\f' or '\v')
                {
                    wordBoundary = true;
                    continue;
                }
                // Apply PhpUcwords on the fly.
                var upper = (wordBoundary && c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z');
                wordBoundary = false;
                if (upper && hasPrev)
                    buf[pos++] = delimiter;
                buf[pos++] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
                hasPrev = true;
            }
            return new string(buf[..pos]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool IsAlreadyAsciiSnake(string value, string delimiter)
    {
        if (value.Length == 0)
            return true;
        var sep = delimiter.Length == 1 ? delimiter[0] : '\0';
        foreach (var c in value)
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                continue;
            if (sep != '\0' && c == sep)
                continue;
            return false;
        }
        return true;
    }

    /// <summary><c>Str::kebab</c>.</summary>
    public static string Kebab(string value) => Snake(value, "-");

    /// <summary><c>Str::headline</c>.</summary>
    public static string Headline(string value)
    {
        var parts = new List<string>(WhitespaceRun.Split(value));
        if (parts.Count > 1)
            parts = parts.Select(Title).ToList();
        else
            parts = Ucsplit(string.Join('_', parts)).Select(Title).ToList();
        var collapsed = string.Join('_', parts).Replace('-', '_').Replace(' ', '_');
        return string.Join(' ', collapsed.Split('_').Where(p => p.Length > 0 && p != "0"));
    }

    /// <summary><c>Str::initials</c>.</summary>
    public static string Initials(string value, bool capitalize = false)
    {
        var builder = new StringBuilder();
        foreach (var part in WhitespaceRun.Split(value))
            builder.Append(Mb.Substr(part, 0, 1));
        return capitalize ? Upper(builder.ToString()) : builder.ToString();
    }

    private static readonly HashSet<string> ApaMinorWords = new(StringComparer.Ordinal)
    {
        "and", "as", "but", "for", "if", "nor", "or", "so", "yet", "a", "an", "the", "at", "by", "in", "of", "off", "on", "per",
        "to", "up", "via", "et", "ou", "un", "une", "la", "le", "les", "de", "du", "des", "par", "à",
    };

    /// <summary><c>Str::apa</c>: APA-style title case.</summary>
    public static string Apa(string value)
    {
        if (Trim(value, " \n\r\t\v\0").Length == 0)
            return value;
        string[] endPunctuation = [".", "!", "?", ":", "—", ","];
        var words = WhitespaceRun.Split(value);
        for (var i = 0; i < words.Length; i++)
        {
            var lower = Mb.Lower(words[i]);
            if (lower.Contains('-'))
            {
                words[i] = string.Join('-', lower.Split('-').Select(part =>
                    ApaMinorWords.Contains(part) && Mb.Length(part) <= 3 ? part : Mb.Upper(Mb.Substr(part, 0, 1)) + Mb.Substr(part, 1)));
            }
            else if (ApaMinorWords.Contains(lower) && Mb.Length(lower) <= 3
                && !(i == 0 || Array.IndexOf(endPunctuation, Mb.Substr(words[i - 1], -1)) >= 0))
            {
                words[i] = lower;
            }
            else
                words[i] = Mb.Upper(Mb.Substr(lower, 0, 1)) + Mb.Substr(lower, 1);
        }
        return string.Join(' ', words);
    }

    // ------------------------------------------------------------------------------------------ ascii, slug

    /// <summary>
    /// <c>Str::ascii</c>: <c>voku/portable-ascii</c>'s transliteration for <paramref name="language"/> (English by
    /// default), unsupported characters removed. Languages whose own maps need multi-character keys or the full
    /// transliteration tables (Chinese, Japanese, Korean, Thai and a few more) use the English map.
    /// </summary>
    public static string Ascii(string value, string language = "en")
    {
        if (value.Length == 0)
            return value;
        var plain = true;
        foreach (var c in value)
        {
            if (c < ' ' || c > '~')
            {
                plain = false;
                break;
            }
        }
        if (plain)
            return value;
        var map = Ascii_.For(language);
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value >= 0x80 && map.TryGetValue(rune.Value, out var replacement))
                builder.Append(replacement);
            else
                builder.Append(rune.ToString());
        }
        var mapped = builder.ToString();
        builder.Clear();
        var needsClean = false;
        foreach (var c in mapped)
        {
            if (c < ' ' || c > '~')
            {
                needsClean = true;
                break;
            }
        }
        if (!needsClean)
            return mapped;
        mapped = mapped.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        foreach (var c in mapped)
        {
            if (c is '\u0009' or '\u0010' or '\u0013' or '\n' or '\r' || (c >= ' ' && c <= '~'))
                builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary><c>Str::transliterate</c>: <see cref="Ascii"/> with <paramref name="unknown"/> for what has no mapping.</summary>
    public static string Transliterate(string value, string unknown = "?")
    {
        var map = Ascii_.For("en");
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value < 0x80)
                builder.Append(rune.ToString());
            else if (map.TryGetValue(rune.Value, out var replacement))
                builder.Append(replacement);
            else
                builder.Append(unknown);
        }
        return builder.ToString();
    }

    private static class Ascii_
    {
        private static readonly Dictionary<int, string> English = AsciiTables.English.ToDictionary(x => x.Code, x => x.Text);
        private static readonly Dictionary<string, Dictionary<int, string>> ByLanguage = new(StringComparer.Ordinal);

        public static Dictionary<int, string> For(string language)
        {
            language = language.Replace('-', '_').ToLowerInvariant();
            if (language == "en" || language.Length == 0)
                return English;
            lock (ByLanguage)
            {
                if (ByLanguage.TryGetValue(language, out var cached))
                    return cached;
                var delta = AsciiTables.Languages.FirstOrDefault(l => l.Language == language);
                if (delta.Map is null)
                {
                    var shortName = language.Split('_')[0];
                    delta = AsciiTables.Languages.FirstOrDefault(l => l.Language == shortName);
                }
                if (delta.Map is null)
                    return ByLanguage[language] = English;
                var merged = new Dictionary<int, string>(English);
                foreach (var (code, text) in delta.Map)
                {
                    if (text.Length == 0)
                        merged.Remove(code);
                    else
                        merged[code] = text;
                }
                return ByLanguage[language] = merged;
            }
        }
    }

    /// <summary><c>Str::slug</c>.</summary>
    public static string Slug(string title, string separator = "-", string? language = "en", IReadOnlyDictionary<string, string>? dictionary = null)
    {
        if (dictionary is null && separator.Length == 1 && separator[0] is '-' or '_')
        {
            if (IsAlreadyAsciiSlug(title, separator))
                return title;
            if (IsPrintableAscii(title))
                return SlugAscii(title, separator[0]);
        }
        dictionary ??= DefaultSlugDictionary;
        if (!string.IsNullOrEmpty(language))
            title = Ascii(title, language);
        var flip = separator == "-" ? "_" : "-";
        title = Regex.Replace(title, "[" + PhpRegex.Quote(flip) + "]+", separator, RegexOptions.CultureInvariant);
        foreach (var (key, replacement) in dictionary)
            title = title.Replace(key, separator + replacement + separator, StringComparison.Ordinal);
        title = Regex.Replace(Lower(title), "[^" + PhpRegex.Quote(separator) + @"\p{L}\p{N}\s]+", string.Empty, RegexOptions.CultureInvariant);
        title = Regex.Replace(title, "[" + PhpRegex.Quote(separator) + @"\s]+", separator, RegexOptions.CultureInvariant);
        return PhpTrim(title, separator);
    }

    private static bool IsPrintableAscii(string value)
    {
        foreach (var c in value)
        {
            if (c < ' ' || c > '~')
                return false;
        }
        return true;
    }

    private static string SlugAscii(string title, char sep)
    {
        var flip = sep == '-' ? '_' : '-';
        // '@' expands to "{sep}at{sep}" (4 chars), so worst-case output length is title.Length * 4.
        var maxLen = title.Length * 4;
        char[]? rented = null;
        Span<char> buf = maxLen <= 256 ? stackalloc char[maxLen] : (rented = ArrayPool<char>.Shared.Rent(maxLen));
        try
        {
            var pos = 0;
            var pendingSep = false;
            for (var i = 0; i < title.Length; i++)
            {
                var c = title[i];
                if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                {
                    if (pendingSep && pos > 0)
                        buf[pos++] = sep;
                    pendingSep = false;
                    buf[pos++] = c;
                }
                else if (c is >= 'A' and <= 'Z')
                {
                    if (pendingSep && pos > 0)
                        buf[pos++] = sep;
                    pendingSep = false;
                    buf[pos++] = (char)(c + 32);
                }
                else if (c == sep || c == flip || c == ' ')
                {
                    if (pos > 0)
                        pendingSep = true;
                }
                else if (c == '@')
                {
                    if (pos > 0)
                        buf[pos++] = sep;
                    buf[pos++] = 'a';
                    buf[pos++] = 't';
                    pendingSep = true;
                }
                // Any other ASCII punctuation is stripped before separator collapse (matches Laravel).
            }
            return pos == 0 ? string.Empty : new string(buf[..pos]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static readonly Dictionary<string, string> DefaultSlugDictionary = new() { ["@"] = "at" };

    private static bool IsAlreadyAsciiSlug(string value, string separator)
    {
        if (value.Length == 0)
            return true;
        if (separator.Length != 1)
            return false;
        var sep = separator[0];
        if (value[0] == sep || value[^1] == sep)
            return false;
        var prevSep = false;
        foreach (var c in value)
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                prevSep = false;
                continue;
            }
            if (c == sep && !prevSep)
            {
                prevSep = true;
                continue;
            }
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------ measure, cut

    /// <summary><c>Str::length</c>: code points.</summary>
    public static int Length(string? value) => Mb.Length(value ?? string.Empty);

    /// <summary><c>Str::substr</c>.</summary>
    public static string Substr(string value, int start, int? length = null) => Mb.Substr(value, start, length);

    /// <summary><c>Str::take</c>.</summary>
    public static string Take(string value, int limit) => limit < 0 ? Mb.Substr(value, limit) : Mb.Substr(value, 0, limit);

    /// <summary><c>Str::position</c>: a code-point offset, or null.</summary>
    public static int? Position(string haystack, string needle, int offset = 0)
    {
        var index = Mb.Position(haystack, needle, offset);
        return index < 0 ? null : index;
    }

    /// <summary><c>Str::substrCount</c> (non-overlapping, by UTF-16 offsets as PHP counts bytes).</summary>
    public static int SubstrCount(string haystack, string needle, int offset = 0, int? length = null)
    {
        if (needle.Length == 0)
            throw new ArgumentException("Argument #2 ($needle) cannot be empty", nameof(needle));
        if (offset < 0)
            offset += haystack.Length;
        if (offset < 0 || offset > haystack.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));
        var end = length is null ? haystack.Length : length < 0 ? haystack.Length + length.Value : offset + length.Value;
        if (end > haystack.Length || end < offset)
            throw new ArgumentOutOfRangeException(nameof(length));
        var count = 0;
        var span = haystack.AsSpan(offset, end - offset);
        int index;
        while ((index = span.IndexOf(needle, StringComparison.Ordinal)) >= 0)
        {
            count++;
            span = span[(index + needle.Length)..];
        }
        return count;
    }

    /// <summary><c>Str::substrReplace</c>.</summary>
    public static string SubstrReplace(string value, string replace, int offset = 0, int? length = null)
        => Mb.Substr(value, 0, offset) + replace + Mb.Substr(Mb.Substr(value, offset), length ?? Mb.Length(value));

    /// <summary>
    /// <c>Str::limit</c>: cuts to <paramref name="limit"/> display columns (CJK and emoji count two) and appends <paramref name="end"/>.
    /// </summary>
    public static string Limit(string value, int limit = 100, string end = "...", bool preserveWords = false)
    {
        if (System.Text.Ascii.IsValid(value))
        {
            if (value.Length <= limit)
                return value;
            if (!preserveWords)
            {
                var cut = limit > 0 ? limit : 0;
                while (cut > 0 && IsPhpTrimChar(value[cut - 1]))
                    cut--;
                return cut == 0 ? end : string.Concat(value.AsSpan(0, cut), end);
            }
        }
        if (Mb.StrWidth(value) <= limit)
            return value;
        if (!preserveWords)
            return PhpRtrim(Mb.StrimWidth(value, 0, limit)) + end;
        value = PhpTrim(Regex.Replace(StripTags(value), "[\n\r]+", " "));
        var trimmed = PhpRtrim(Mb.StrimWidth(value, 0, limit));
        if (Mb.Substr(value, limit, 1) == " ")
            return trimmed + end;
        return Regex.Replace(trimmed, @"(.*)[ \t\n\r\f\v].*", "$1", RegexOptions.CultureInvariant | RegexOptions.Singleline) + end;
    }

    private static bool IsPhpTrimChar(char c) => c is ' ' or '\t' or '\n' or '\r' or '\0' or '\v';

    /// <summary><c>Str::words</c>: the first <paramref name="words"/> words with their trailing spaces, then <paramref name="end"/>.</summary>
    public static string Words(string value, int words = 100, string end = "...")
    {
        if (words < 1)
            return value;
        var i = 0;
        var count = 0;
        var lastEnd = 0;
        while (i < value.Length && char.IsWhiteSpace(value[i]))
            i++;
        while (count < words && i < value.Length)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                i++;
                continue;
            }
            while (i < value.Length && !char.IsWhiteSpace(value[i]))
                i++;
            count++;
            lastEnd = i;
            while (i < value.Length && char.IsWhiteSpace(value[i]))
                i++;
        }
        if (count == 0 || i >= value.Length)
            return value;
        return value[..lastEnd] + end;
    }

    /// <summary><c>Str::wordCount</c>: PHP's <c>str_word_count</c> (ASCII letters, <c>'</c> and <c>-</c>, plus <paramref name="characters"/>).</summary>
    public static int WordCount(string value, string? characters = null)
    {
        var start = 0;
        var end = value.Length;
        if (end > 0 && ((value[0] == '\'' && !(characters?.Contains('\'') ?? false)) || (value[0] == '-' && !(characters?.Contains('-') ?? false))))
            start++;
        if (end > start && value[end - 1] == '-' && !(characters?.Contains('-') ?? false))
            end--;
        var count = 0;
        var inWord = false;
        for (var i = start; i < end; i++)
        {
            var c = value[i];
            var isWordChar = c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '\'' or '-' || (characters?.Contains(c) ?? false);
            if (isWordChar && !inWord)
                count++;
            inWord = isWordChar;
        }
        return count;
    }

    /// <summary><c>Str::wordWrap</c>: PHP's <c>wordwrap</c>.</summary>
    public static string WordWrap(string value, int characters = 75, string @break = "\n", bool cutLongWords = false)
        => PhpWordwrap.Wrap(value, characters, @break, cutLongWords);

    /// <summary><c>Str::mask</c>: replaces the code points from <paramref name="index"/> (for <paramref name="length"/>) with the first of <paramref name="character"/>.</summary>
    public static string Mask(string value, string character, int index, int? length = null)
    {
        if (character.Length == 0)
            return value;
        var segment = Mb.Substr(value, index, length);
        if (segment.Length == 0)
            return value;
        var total = Mb.Length(value);
        var startIndex = index;
        if (index < 0)
            startIndex = index < -total ? 0 : total + index;
        var start = Mb.Substr(value, 0, startIndex);
        var segmentLength = Mb.Length(segment);
        var end = Mb.Substr(value, startIndex + segmentLength);
        var mask = Mb.Substr(character, 0, 1);
        return start + string.Concat(Enumerable.Repeat(mask, segmentLength)) + end;
    }

    /// <summary><c>Str::excerpt</c>: the phrase with <c>radius</c> code points around it, or null when absent.</summary>
    public static string? Excerpt(string text, string phrase = "", int radius = 100, string omission = "...")
    {
        Match match;
        try
        {
            match = Regex.Match(text, "^(.*?)(" + PhpRegex.Quote(phrase) + ")(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!match.Success)
            return null;
        var start = Ltrim(match.Groups[1].Value);
        var startWithRadius = Ltrim(Mb.Substr(start, Math.Max(Mb.Length(start) - radius, 0), radius));
        if (startWithRadius != start)
            startWithRadius = omission + startWithRadius;
        var end = Rtrim(match.Groups[3].Value);
        var endWithRadius = Rtrim(Mb.Substr(end, 0, radius));
        if (endWithRadius != end)
            endWithRadius += omission;
        return startWithRadius + match.Groups[2].Value + endWithRadius;
    }

    // ------------------------------------------------------------------------------------------ wrap, pad, trim

    /// <summary><c>Str::finish</c>: ends the value with exactly one <paramref name="cap"/>.</summary>
    public static string Finish(string value, string cap)
    {
        if (cap.Length == 0)
            return value;
        if (value.EndsWith(cap, StringComparison.Ordinal) && !value.AsSpan(0, value.Length - cap.Length).EndsWith(cap, StringComparison.Ordinal))
            return value;
        while (value.EndsWith(cap, StringComparison.Ordinal))
            value = value[..^cap.Length];
        return value + cap;
    }

    /// <summary><c>Str::start</c>: begins the value with exactly one <paramref name="prefix"/>.</summary>
    public static string Start(string value, string prefix)
    {
        if (prefix.Length == 0)
            return value;
        if (value.StartsWith(prefix, StringComparison.Ordinal) && !value.AsSpan(prefix.Length).StartsWith(prefix, StringComparison.Ordinal))
            return value;
        while (value.StartsWith(prefix, StringComparison.Ordinal))
            value = value[prefix.Length..];
        return prefix + value;
    }

    /// <summary><c>Str::wrap</c>.</summary>
    public static string Wrap(string value, string before, string? after = null) => before + value + (after ?? before);

    /// <summary><c>Str::unwrap</c>.</summary>
    public static string Unwrap(string value, string before, string? after = null)
    {
        if (StartsWith(value, before))
            value = Substr(value, Length(before));
        after ??= before;
        if (EndsWith(value, after))
            value = Substr(value, 0, -Length(after));
        return value;
    }

    /// <summary><c>Str::padBoth</c>.</summary>
    public static string PadBoth(string value, int length, string pad = " ") => Mb.Pad(value, length, pad, Mb.PadType.Both);

    /// <summary><c>Str::padLeft</c>.</summary>
    public static string PadLeft(string value, int length, string pad = " ") => Mb.Pad(value, length, pad, Mb.PadType.Left);

    /// <summary><c>Str::padRight</c>.</summary>
    public static string PadRight(string value, int length, string pad = " ") => Mb.Pad(value, length, pad, Mb.PadType.Right);

    /// <summary><c>Str::trim</c>: also removes invisible Unicode characters when no character list is given.</summary>
    public static string Trim(string value, string? characters = null)
        => characters is null ? Http.Middleware.RequestInput.StrTrim(value) : PhpTrimChars(value, characters, true, true);

    /// <summary><c>Str::ltrim</c>.</summary>
    public static string Ltrim(string value, string? characters = null)
        => characters is null ? TrimSide(value, left: true, right: false) : PhpTrimChars(value, characters, true, false);

    /// <summary><c>Str::rtrim</c>.</summary>
    public static string Rtrim(string value, string? characters = null)
        => characters is null ? TrimSide(value, left: false, right: true) : PhpTrimChars(value, characters, false, true);

    private static string TrimSide(string value, bool left, bool right)
    {
        var span = value.AsSpan();
        var start = 0;
        if (left)
        {
            while (start < span.Length
                && Rune.DecodeFromUtf16(span[start..], out var rune, out var used) == System.Buffers.OperationStatus.Done
                && Http.Middleware.RequestInput.IsTrimmed(rune.Value))
                start += used;
        }
        var end = span.Length;
        if (right)
        {
            while (end > start
                && Rune.DecodeLastFromUtf16(span[start..end], out var rune, out var used) == System.Buffers.OperationStatus.Done
                && Http.Middleware.RequestInput.IsTrimmed(rune.Value))
                end -= used;
        }
        return start == 0 && end == span.Length ? value : value[start..end];
    }

    internal static string PhpTrim(string value, string characters = " \n\r\t\v\0") => PhpTrimChars(value, characters, true, true);

    internal static string PhpRtrim(string value, string characters = " \n\r\t\v\0") => PhpTrimChars(value, characters, false, true);

    // PHP's trim() character list, with "a..z" ranges.
    private static string PhpTrimChars(string value, string characters, bool left, bool right)
    {
        var set = new HashSet<char>();
        for (var i = 0; i < characters.Length; i++)
        {
            if (i + 3 < characters.Length && characters[i + 1] == '.' && characters[i + 2] == '.' && characters[i + 3] >= characters[i])
            {
                for (var c = characters[i]; c <= characters[i + 3]; c++)
                    set.Add(c);
                i += 3;
            }
            else
                set.Add(characters[i]);
        }
        var start = 0;
        var end = value.Length;
        if (left)
        {
            while (start < end && set.Contains(value[start]))
                start++;
        }
        if (right)
        {
            while (end > start && set.Contains(value[end - 1]))
                end--;
        }
        return start == 0 && end == value.Length ? value : value[start..end];
    }

    /// <summary><c>Str::squish</c>: trims and collapses every run of whitespace (and the invisible Hangul fillers) to one space.</summary>
    public static string Squish(string value)
    {
        var trimmed = Trim(value);
        var needsCollapse = false;
        var prevSpace = false;
        foreach (var c in trimmed)
        {
            if (c == ' ')
            {
                if (prevSpace) { needsCollapse = true; break; }
                prevSpace = true;
            }
            else if (char.IsWhiteSpace(c) || c is 'ㅤ' or 'ᅠ')
            {
                needsCollapse = true;
                break;
            }
            else
            {
                prevSpace = false;
            }
        }
        return needsCollapse ? Regex.Replace(trimmed, @"(\s|ㅤ|ᅠ)+", " ", RegexOptions.CultureInvariant) : trimmed;
    }

    /// <summary><c>Str::deduplicate</c>: collapses runs of <paramref name="character"/> to one.</summary>
    public static string Deduplicate(string value, string character = " ")
    {
        if (character.Length == 0)
            return value;
        var builder = new StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            if (string.CompareOrdinal(value, i, character, 0, character.Length) == 0)
            {
                builder.Append(character);
                while (string.CompareOrdinal(value, i, character, 0, character.Length) == 0)
                    i += character.Length;
            }
            else
                builder.Append(value[i++]);
        }
        return builder.Length == value.Length ? value : builder.ToString();
    }

    /// <inheritdoc cref="Deduplicate(string, string)"/>
    public static string Deduplicate(string value, IEnumerable<string> characters)
    {
        foreach (var character in characters)
            value = Deduplicate(value, character);
        return value;
    }

    /// <summary><c>Str::repeat</c>.</summary>
    public static string Repeat(string value, int times)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(times);
        return string.Concat(Enumerable.Repeat(value, times));
    }

    /// <summary><c>Str::reverse</c>: by code point.</summary>
    public static string Reverse(string value)
    {
        var runes = Mb.Runes(value);
        Array.Reverse(runes);
        return Mb.FromRunes(runes);
    }

    /// <summary><c>Str::numbers</c>: only the ASCII digits.</summary>
    public static string Numbers(string value) => string.Concat(value.Where(c => c is >= '0' and <= '9'));

    // ------------------------------------------------------------------------------------------ replace

    /// <summary><c>Str::replace</c>.</summary>
    public static string Replace(string search, string replace, string subject, bool caseSensitive = true)
        => search.Length == 0 ? subject : subject.Replace(search, replace, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary><c>Str::replace</c> with arrays: each search replaced in turn by the replacement at its position (or empty).</summary>
    public static string Replace(IReadOnlyList<string> search, IReadOnlyList<string> replace, string subject, bool caseSensitive = true)
    {
        for (var i = 0; i < search.Count; i++)
            subject = Replace(search[i], i < replace.Count ? replace[i] : string.Empty, subject, caseSensitive);
        return subject;
    }

    /// <inheritdoc cref="Replace(IReadOnlyList{string}, IReadOnlyList{string}, string, bool)"/>
    public static string Replace(IReadOnlyList<string> search, string replace, string subject, bool caseSensitive = true)
    {
        foreach (var s in search)
            subject = Replace(s, replace, subject, caseSensitive);
        return subject;
    }

    /// <summary><c>Str::replaceArray</c>: replaces each <paramref name="search"/> in turn with the next value.</summary>
    public static string ReplaceArray(string search, IEnumerable<string> replace, string subject)
    {
        if (search.Length == 0)
            return subject;
        var segments = subject.Split(search);
        var result = new StringBuilder(segments[0]);
        using var values = replace.GetEnumerator();
        for (var i = 1; i < segments.Length; i++)
            result.Append(values.MoveNext() ? values.Current : search).Append(segments[i]);
        return result.ToString();
    }

    /// <summary><c>Str::replaceFirst</c>.</summary>
    public static string ReplaceFirst(string search, string replace, string subject)
    {
        if (search.Length == 0)
            return subject;
        var index = subject.IndexOf(search, StringComparison.Ordinal);
        return index < 0 ? subject : string.Concat(subject.AsSpan(0, index), replace, subject.AsSpan(index + search.Length));
    }

    /// <summary><c>Str::replaceStart</c>.</summary>
    public static string ReplaceStart(string search, string replace, string subject)
        => search.Length == 0 || !StartsWith(subject, search) ? subject : ReplaceFirst(search, replace, subject);

    /// <summary><c>Str::replaceLast</c>.</summary>
    public static string ReplaceLast(string search, string replace, string subject)
    {
        if (search.Length == 0)
            return subject;
        var index = subject.LastIndexOf(search, StringComparison.Ordinal);
        return index < 0 ? subject : string.Concat(subject.AsSpan(0, index), replace, subject.AsSpan(index + search.Length));
    }

    /// <summary><c>Str::replaceEnd</c>.</summary>
    public static string ReplaceEnd(string search, string replace, string subject)
        => search.Length == 0 || !EndsWith(subject, search) ? subject : ReplaceLast(search, replace, subject);

    /// <summary><c>Str::remove</c>.</summary>
    public static string Remove(string search, string subject, bool caseSensitive = true) => Replace(search, string.Empty, subject, caseSensitive);

    /// <inheritdoc cref="Remove(string, string, bool)"/>
    public static string Remove(IReadOnlyList<string> search, string subject, bool caseSensitive = true) => Replace(search, string.Empty, subject, caseSensitive);

    /// <summary><c>Str::swap</c>: PHP's <c>strtr</c> with a map: the longest key wins, replaced text is not searched again.</summary>
    public static string Swap(IReadOnlyDictionary<string, string> map, string subject)
    {
        var keys = map.Keys.Where(k => k.Length > 0).OrderByDescending(k => k.Length).ToArray();
        if (keys.Length == 0)
            return subject;
        var builder = new StringBuilder(subject.Length);
        var i = 0;
        while (i < subject.Length)
        {
            var matched = false;
            foreach (var key in keys)
            {
                if (string.CompareOrdinal(subject, i, key, 0, key.Length) == 0)
                {
                    builder.Append(map[key]);
                    i += key.Length;
                    matched = true;
                    break;
                }
            }
            if (!matched)
                builder.Append(subject[i++]);
        }
        return builder.ToString();
    }

    // ------------------------------------------------------------------------------------------ regular expressions

    /// <summary>
    /// <c>Str::match</c>: the first group (or the whole match) of the first match, or an empty string. The pattern is a
    /// PHP pattern (<c>/.../flags</c>); a pattern that cannot be compiled, or that times out, matches nothing.
    /// </summary>
    public static string Match(string pattern, string subject)
    {
        var regex = PhpRegex.Get(pattern);
        var match = regex is null ? null : PhpRegex.Match(regex, subject);
        if (match is null)
            return string.Empty;
        return match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
    }

    /// <summary><c>Str::isMatch</c>.</summary>
    public static bool IsMatch(string pattern, string? value) => IsMatch([pattern], value);

    /// <inheritdoc cref="IsMatch(string, string?)"/>
    public static bool IsMatch(IEnumerable<string> patterns, string? value)
    {
        value ??= string.Empty;
        foreach (var pattern in patterns)
        {
            var regex = PhpRegex.Get(pattern);
            if (regex is not null && PhpRegex.Match(regex, value) is not null)
                return true;
        }
        return false;
    }

    /// <summary><c>Str::matchAll</c>: the first group (or whole match) of every match.</summary>
    public static Collection<int, string> MatchAll(string pattern, string subject)
    {
        var regex = PhpRegex.Get(pattern);
        var matches = regex is null ? null : PhpRegex.MatchAll(regex, subject);
        if (matches is null || matches.Count == 0)
            return new Collection<int, string>();
        return Collection.Make(matches.Select(m => m.Groups.Count > 1 ? m.Groups[1].Value : m.Value));
    }

    /// <summary><c>Str::replaceMatches</c>: <c>preg_replace</c> with <c>$1</c>, <c>\1</c> and <c>${1}</c> in the replacement.</summary>
    public static string ReplaceMatches(string pattern, string replace, string subject, int limit = -1)
        => ReplaceMatches(pattern, match => PhpRegex.Expand(replace, match), subject, limit);

    /// <summary><c>Str::replaceMatches</c> with a callback receiving the match (<c>preg_replace_callback</c>).</summary>
    public static string ReplaceMatches(string pattern, Func<Match, string> replace, string subject, int limit = -1)
    {
        var regex = PhpRegex.Get(pattern);
        if (regex is null)
            return subject;
        try
        {
            return regex.Replace(subject, new MatchEvaluator(replace), limit < 0 ? -1 : limit);
        }
        catch (RegexMatchTimeoutException)
        {
            return subject;
        }
    }

    // ------------------------------------------------------------------------------------------ misc

    /// <summary><c>Str::parseCallback</c>: <c>Class@method</c> into its two parts.</summary>
    public static (string Class, string? Method) ParseCallback(string callback, string? @default = null)
    {
        if (callback.Contains("@anonymous\0", StringComparison.Ordinal))
        {
            return SubstrCount(callback, "@") > 1
                ? (BeforeLast(callback, "@"), AfterLast(callback, "@"))
                : (callback, @default);
        }
        var at = callback.IndexOf('@');
        return at < 0 ? (callback, @default) : (callback[..at], callback[(at + 1)..]);
    }

    /// <summary><c>Str::plural</c>.</summary>
    public static string Plural(string value, long count = 2, bool prependCount = false)
        => (prependCount ? Localization.Number.Format(count) + " " : string.Empty) + Pluralizer.Plural(value, count);

    /// <summary><c>Str::plural</c> with a countable: its element count decides.</summary>
    public static string Plural<T>(string value, IReadOnlyCollection<T> count, bool prependCount = false) => Plural(value, count.Count, prependCount);

    /// <summary><c>Str::pluralStudly</c>: pluralizes the last word of a StudlyCaps name.</summary>
    public static string PluralStudly(string value, long count = 2)
    {
        var lastBoundary = -1;
        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] is >= 'A' and <= 'Z')
                lastBoundary = i;
        }
        return lastBoundary < 0 ? Plural(value, count) : value[..lastBoundary] + Plural(value[lastBoundary..], count);
    }

    /// <summary><c>Str::pluralPascal</c>.</summary>
    public static string PluralPascal(string value, long count = 2) => PluralStudly(value, count);

    /// <summary><c>Str::singular</c>.</summary>
    public static string Singular(string value) => Pluralizer.Singular(value);

    /// <summary><c>Str::toBase64</c>.</summary>
    public static string ToBase64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    /// <summary><c>Str::fromBase64</c>: null when it is not valid Base64 (PHP's <c>false</c>). Non-strict mode ignores characters outside the alphabet.</summary>
    public static string? FromBase64(string value, bool strict = false)
    {
        try
        {
            if (!strict)
                value = new string(value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=').ToArray());
            value = value.Trim();
            if (!strict && value.Length % 4 != 0)
                value = value.TrimEnd('=') + new string('=', (4 - value.TrimEnd('=').Length % 4) % 4);
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary><c>Str::flushCache</c>: clears the bounded case-conversion caches (<c>snake</c>, <c>camel</c>, <c>studly</c>).</summary>
    public static void FlushCache()
    {
        s_studlyCache.Clear();
        s_camelCache.Clear();
        s_snakeDefaultCache.Clear();
        s_snakeCustomCache.Clear();
        Volatile.Write(ref s_studlyCacheCount, 0);
        Volatile.Write(ref s_camelCacheCount, 0);
        Volatile.Write(ref s_snakeDefaultCacheCount, 0);
        Volatile.Write(ref s_snakeCustomCacheCount, 0);
    }

    private static bool IsAsciiSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\v' or '\f';

    /// <summary><c>strip_tags</c>, as Laravel's <c>Str::limit</c> and <c>Stringable::stripTags</c> use it.</summary>
    internal static string StripTags(string value, string? allowedTags = null)
    {
        // PHP's php_strip_tags_ex drops NUL bytes from input in every state (outside and inside tags/attributes),
        // while parsing allowed_tags as-is (without stripping NUL from allowed tag names).
        if (value.Contains('\0', StringComparison.Ordinal))
            value = value.Replace("\0", string.Empty, StringComparison.Ordinal);

        HashSet<string>? allowed = null;
        if (!string.IsNullOrEmpty(allowedTags))
        {
            allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var i = 0;
            while (i < allowedTags.Length)
            {
                var open = allowedTags.IndexOf('<', i);
                if (open < 0)
                    break;
                var close = allowedTags.IndexOf('>', open + 1);
                if (close < 0)
                    break;
                var name = allowedTags.Substring(open + 1, close - open - 1);
                if (name.Length > 0)
                    allowed.Add(name);
                i = close + 1;
            }
        }

        var builder = new StringBuilder(value.Length);
        var tagBuf = allowed is not null ? new StringBuilder() : null;
        var state = 0; // 0 = text, 1 = tag, 2 = PHP/PI <?...?>, 4 = HTML comment <!--...-->
        var depth = 0;
        var inQuote = '\0';

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (state == 0)
            {
                if (c == '<')
                {
                    if (i + 1 < value.Length && IsAsciiSpace(value[i + 1]))
                    {
                        builder.Append('<');
                        continue;
                    }
                    if (i + 3 < value.Length && value[i + 1] == '!' && value[i + 2] == '-' && value[i + 3] == '-')
                    {
                        state = 4;
                        i += 3;
                        continue;
                    }
                    if (i + 1 < value.Length && value[i + 1] == '?')
                    {
                        state = 2;
                        i += 1;
                        continue;
                    }
                    state = 1;
                    depth = 1;
                    inQuote = '\0';
                    if (tagBuf is not null)
                    {
                        tagBuf.Clear();
                        tagBuf.Append('<');
                    }
                }
                else
                {
                    builder.Append(c);
                }
            }
            else if (state == 4)
            {
                if (c == '-' && i + 2 < value.Length && value[i + 1] == '-' && value[i + 2] == '>')
                {
                    state = 0;
                    i += 2;
                }
            }
            else if (state == 2)
            {
                if (c == '?' && i + 1 < value.Length && value[i + 1] == '>')
                {
                    state = 0;
                    i += 1;
                }
            }
            else // state == 1
            {
                if (inQuote != '\0')
                {
                    if (c == inQuote)
                    {
                        inQuote = '\0';
                        tagBuf?.Append(c);
                    }
                    else if (c != '>')
                    {
                        // PHP's php_strip_tags_ex ignores '>' inside quoted attributes (neither closing the tag nor appending it).
                        tagBuf?.Append(c);
                    }
                }
                else if (c is '"' or '\'')
                {
                    inQuote = c;
                    tagBuf?.Append(c);
                }
                else if (c == '<')
                {
                    depth++;
                    tagBuf?.Append(c);
                }
                else if (c == '>')
                {
                    depth--;
                    if (depth == 0)
                    {
                        state = 0;
                        if (tagBuf is not null && allowed is not null)
                        {
                            tagBuf.Append('>');
                            var tag = tagBuf.ToString();
                            var j = 1;
                            if (j < tag.Length - 1 && tag[j] == '/')
                                j++;
                            var nameStart = j;
                            while (j < tag.Length - 1 && !IsAsciiSpace(tag[j]) && tag[j] is not ('/' or '>'))
                                j++;
                            if (j > nameStart && allowed.Contains(tag.Substring(nameStart, j - nameStart)))
                                builder.Append(tag);
                        }
                    }
                    else
                    {
                        tagBuf?.Append(c);
                    }
                }
                else
                {
                    tagBuf?.Append(c);
                }
            }
        }
        return builder.ToString();
    }
}

/// <summary>The <c>mode</c> of <see cref="Str.ConvertCase"/> (<c>MB_CASE_*</c>).</summary>
public enum CaseMode
{
    /// <summary><c>MB_CASE_FOLD</c>, Laravel's default.</summary>
    Fold,

    /// <summary><c>MB_CASE_UPPER</c>.</summary>
    Upper,

    /// <summary><c>MB_CASE_LOWER</c>.</summary>
    Lower,

    /// <summary><c>MB_CASE_TITLE</c>.</summary>
    Title,
}
