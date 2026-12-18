namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// Matches a dotted key against a rule key with <c>*</c>, as Laravel's anchored regexes do:
/// <c>str_replace('\*', '[^.]*', preg_quote($pattern))</c> (wildcard expansion, custom messages and attribute names)
/// and <c>'[^.]+'</c> (<c>Precognition-Validate-Only</c>). A <c>*</c> never matches a dot, so the pattern's dots line up
/// with the key's and the match runs segment by segment, in O(pattern length × key length) at worst, with no regex
/// to build or cache. Request headers can therefore be matched without growing memory.
/// </summary>
internal static class WildcardKey
{
    /// <summary>True when <paramref name="key"/> matches one of <paramref name="patterns"/>, each <c>*</c> one or more characters.</summary>
    public static bool MatchesAny(string[] patterns, string key)
    {
        foreach (var pattern in patterns)
        {
            if (Matches(pattern, key, emptySegment: false))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when the whole <paramref name="key"/> matches <paramref name="pattern"/>; a <c>*</c> stands for any
    /// characters but a dot, none allowed when <paramref name="emptySegment"/> is true and at least one otherwise.
    /// </summary>
    public static bool Matches(string pattern, string key, bool emptySegment)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(key);
        var p = pattern.AsSpan();
        var k = key.AsSpan();
        while (true)
        {
            var pd = p.IndexOf('.');
            var kd = k.IndexOf('.');
            if ((pd < 0) != (kd < 0))
                return false;
            if (!SegmentMatches(pd < 0 ? p : p[..pd], kd < 0 ? k : k[..kd], emptySegment ? 0 : 1))
                return false;
            if (pd < 0)
                return true;
            p = p[(pd + 1)..];
            k = k[(kd + 1)..];
        }
    }

    /// <summary>
    /// <c>Str::is($pattern, $value)</c>: <c>*</c> matches any characters, dots and newlines included. Greedy matching
    /// in O(pattern length × value length) at worst, where the regex Laravel builds (<c>.*</c> per star) can backtrack
    /// polynomially in the number of stars.
    /// </summary>
    public static bool Glob(string pattern, string value) => SegmentMatches(pattern.AsSpan(), value.AsSpan(), 0);

    /// <summary>M25: <see cref="Glob(string, string)"/> on spans, for per-request path checks that must not allocate.</summary>
    public static bool Glob(ReadOnlySpan<char> pattern, ReadOnlySpan<char> value) => SegmentMatches(pattern, value, 0);

    // Glob match within one segment: '*' takes at least `min` characters, the rest is literal. The greedy algorithm with
    // one backtrack point (the last star) is exact for this pattern language.
    private static bool SegmentMatches(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text, int min)
    {
        int p = 0, t = 0, star = -1, resume = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                if (t + min > text.Length)
                    return false;
                t += min;
                resume = t;
            }
            else if (p < pattern.Length && pattern[p] == text[t])
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++resume;
            }
            else
            {
                return false;
            }
        }
        // The text is used up: what is left of the pattern must be stars that may match nothing.
        while (p < pattern.Length && pattern[p] == '*' && min == 0)
            p++;
        return p == pattern.Length;
    }
}
