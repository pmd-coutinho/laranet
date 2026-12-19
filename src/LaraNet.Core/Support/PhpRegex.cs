using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Support;

/// <summary>
/// Compiles PHP <c>preg_*</c> patterns (<c>/pattern/flags</c>) to .NET regular expressions, safely. Each pattern is first
/// built with <see cref="RegexOptions.NonBacktracking"/>, which cannot backtrack catastrophically; a pattern that
/// engine does not support (lookaround, back-references, atomic groups) falls back to the backtracking engine with a
/// match timeout. A match that times out counts as no match, as PHP's <c>preg_match</c> does when it hits
/// <c>pcre.backtrack_limit</c>.
/// </summary>
internal static class PhpRegex
{
    private static readonly ConcurrentDictionary<string, CompiledPattern?> Cache = new(StringComparer.Ordinal);
    private const int CacheLimit = 256;

    /// <summary>
    /// Timeout for patterns that fall back to the backtracking engine (backreferences, lookarounds, atomic groups).
    /// Default is 100 ms so a ReDoS subject cannot burn 1 s per call. Note: a timed-out match fails open
    /// (<c>Str.IsMatch</c> returns <c>false</c>, <c>Str.Match</c> returns <c>""</c>), matching PHP's <c>preg_match</c>
    /// when it hits <c>pcre.backtrack_limit</c>.
    /// </summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(100);

    internal sealed record CompiledPattern(Regex Regex, bool Anchored);

    /// <summary>The compiled pattern, or null when PHP would not accept it either (or it uses a construct .NET lacks).</summary>
    public static Regex? Get(string pattern) => GetCompiled(pattern)?.Regex;

    public static CompiledPattern? GetCompiled(string pattern)
    {
        if (Cache.TryGetValue(pattern, out var cached))
            return cached;
        var compiled = Build(pattern);
        if (Cache.Count >= CacheLimit)
            Cache.Clear();
        Cache[pattern] = compiled;
        return compiled;
    }

    private static CompiledPattern? Build(string pattern)
    {
        var start = 0;
        while (start < pattern.Length && char.IsWhiteSpace(pattern[start]))
            start++;
        if (start >= pattern.Length)
            return null;
        var open = pattern[start];
        if (char.IsLetterOrDigit(open) || open == '\\')
            return null;
        var close = open switch { '(' => ')', '[' => ']', '{' => '}', '<' => '>', _ => open };
        var end = pattern.LastIndexOf(close);
        if (end <= start)
            return null;
        var body = pattern.Substring(start + 1, end - start - 1);
        var flags = pattern[(end + 1)..];
        var options = RegexOptions.CultureInvariant;
        var dollarEndOnly = false;
        var anchored = false;
        foreach (var flag in flags)
        {
            switch (flag)
            {
                case 'i': options |= RegexOptions.IgnoreCase; break;
                case 'm': options |= RegexOptions.Multiline; break;
                case 's': options |= RegexOptions.Singleline; break;
                case 'x': options |= RegexOptions.IgnorePatternWhitespace; break;
                case 'u': case 'S': case 'X': case 'J': break;
                case 'D': dollarEndOnly = true; break;
                case 'A': anchored = true; break;
                case '\n': case '\r': case ' ': break;
                default: return null; // 'U' (ungreedy), 'e' and unknown flags are not supported
            }
        }
        string translated;
        try
        {
            translated = Translate(body, open == close ? open : '\0', dollarEndOnly && (options & RegexOptions.Multiline) == 0);
        }
        catch (FormatException)
        {
            return null;
        }
        if (anchored)
            translated = @"\G(?:" + translated + ")";
        try
        {
            return new CompiledPattern(new Regex(translated, options | RegexOptions.NonBacktracking, Timeout), anchored);
        }
        catch (NotSupportedException)
        {
        }
        catch (ArgumentException)
        {
            return null;
        }
        try
        {
            return new CompiledPattern(new Regex(translated, options, Timeout), anchored);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // PCRE spellings .NET lacks: \pL, \x{...}, \h, (?P<n>), POSIX classes, an escaped delimiter, D (dollar end only).
    private static string Translate(string body, char delimiter, bool dollarEnd)
    {
        var output = new StringBuilder(body.Length + 8);
        var inClass = false;
        var lastAtomStart = 0;
        var groupStarts = new Stack<int>();
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\\' && i + 1 < body.Length)
            {
                if (!inClass)
                    lastAtomStart = output.Length;
                var n = body[i + 1];
                if (delimiter != '\0' && n == delimiter && !char.IsLetterOrDigit(n))
                {
                    output.Append(n is '.' or '+' or '*' or '?' or '|' or '(' or ')' or '[' or ']' or '{' or '}' or '^' or '$' ? "\\" + n : n.ToString());
                    i++;
                    continue;
                }
                if ((n == 'p' || n == 'P') && i + 2 < body.Length && body[i + 2] != '{')
                {
                    output.Append('\\').Append(n).Append('{').Append(body[i + 2]).Append('}');
                    i += 2;
                    continue;
                }
                if (n == 'x' && i + 2 < body.Length && body[i + 2] == '{')
                {
                    var close = body.IndexOf('}', i + 3);
                    if (close < 0 || !int.TryParse(body.AsSpan(i + 3, close - i - 3), System.Globalization.NumberStyles.HexNumber, null, out var code) || code > 0x10FFFF)
                        throw new FormatException();
                    foreach (var unit in char.ConvertFromUtf32(code))
                        output.Append("\\u").Append(((int)unit).ToString("X4"));
                    i = close;
                    continue;
                }
                if (n == 'h')
                {
                    output.Append(inClass ? " \\t\\u00A0" : "[ \\t\\u00A0]");
                    i++;
                    continue;
                }
                if (n == 'R' && !inClass)
                {
                    output.Append(@"(?:\r\n|\n|\r|\f|\u000B|\u0085| | )");
                    i++;
                    continue;
                }
                output.Append(c).Append(n);
                i++;
                continue;
            }
            if (inClass)
            {
                if (c == '[' && i + 1 < body.Length && body[i + 1] == ':')
                {
                    var close = body.IndexOf(":]", i + 2, StringComparison.Ordinal);
                    if (close > 0)
                    {
                        var name = body.Substring(i + 2, close - i - 2);
                        var negate = name.StartsWith('^');
                        if (negate)
                            name = name[1..];
                        var set = name switch
                        {
                            "alpha" => @"\p{L}", "digit" => @"0-9", "alnum" => @"\p{L}\p{N}", "upper" => @"\p{Lu}", "lower" => @"\p{Ll}",
                            "space" => @"\s", "punct" => @"!-/:-@\[-`{-~", "xdigit" => "0-9A-Fa-f", "word" => @"\w", "blank" => @" \t",
                            "cntrl" => @"\x00-\x1F\x7F", "print" => @"\x20-\x7E", "graph" => @"\x21-\x7E", _ => throw new FormatException(),
                        };
                        if (negate)
                            throw new FormatException();
                        output.Append(set);
                        i = close + 1;
                        continue;
                    }
                }
                if (c == ']')
                    inClass = false;
                else if (c == '[')
                {
                    output.Append(@"\[");
                    continue;
                }
                output.Append(c);
                continue;
            }
            if (c == '[')
            {
                inClass = true;
                lastAtomStart = output.Length;
                output.Append(c);
                if (i + 1 < body.Length && body[i + 1] == '^')
                {
                    output.Append('^');
                    i++;
                }
                if (i + 1 < body.Length && body[i + 1] == ']')
                {
                    output.Append(@"\]");
                    i++;
                }
                continue;
            }
            if (c == '(')
            {
                groupStarts.Push(output.Length);
                if (i + 2 < body.Length && body[i + 1] == '?' && body[i + 2] == 'P')
                {
                    if (i + 3 < body.Length && body[i + 3] == '<')
                    {
                        output.Append("(?<");
                        i += 3;
                        continue;
                    }
                    throw new FormatException();
                }
                output.Append('(');
                continue;
            }
            if (c == ')')
            {
                lastAtomStart = groupStarts.Count > 0 ? groupStarts.Pop() : 0;
                output.Append(')');
                continue;
            }
            if (c is '+' or '*' or '?')
            {
                output.Append(c);
                // Convert PCRE possessive quantifiers (++, *+, ?+) to .NET atomic groups ((?>...)).
                if (i + 1 < body.Length && body[i + 1] == '+' && lastAtomStart < output.Length)
                {
                    output.Insert(lastAtomStart, "(?>");
                    output.Append(')');
                    i++;
                }
                continue;
            }
            if (c == '$' && dollarEnd)
            {
                lastAtomStart = output.Length;
                output.Append(@"\z");
                continue;
            }
            lastAtomStart = output.Length;
            output.Append(c);
        }
        return output.ToString();
    }

    /// <summary><c>preg_quote($text, $delimiter)</c>.</summary>
    public static string Quote(string text, char delimiter = '\0')
    {
        var builder = new StringBuilder(text.Length + 4);
        foreach (var c in text)
        {
            if (c is '.' or '\\' or '+' or '*' or '?' or '[' or '^' or ']' or '$' or '(' or ')' or '{' or '}' or '=' or '!' or '<' or '>' or '|' or ':' or '-' or '#' || (delimiter != '\0' && c == delimiter))
                builder.Append('\\');
            if (c == '\0')
            {
                builder.Append("\\000");
                continue;
            }
            builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>First match, or null on no match or a time-out.</summary>
    public static Match? Match(Regex regex, string subject)
    {
        try
        {
            var match = regex.Match(subject);
            return match.Success ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public static List<Match>? MatchAll(Regex regex, string subject)
    {
        try
        {
            var all = new List<Match>();
            foreach (Match match in regex.Matches(subject))
                all.Add(match);
            return all;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Expands a PHP replacement string: <c>$1</c>, <c>${1}</c> and <c>\1</c>; a missing group is empty.</summary>
    public static string Expand(string replacement, Match match)
    {
        if (replacement.IndexOfAny(['$', '\\']) < 0)
            return replacement;
        var builder = new StringBuilder(replacement.Length);
        for (var i = 0; i < replacement.Length; i++)
        {
            var c = replacement[i];
            if ((c == '$' || c == '\\') && i + 1 < replacement.Length)
            {
                var j = i + 1;
                var braces = c == '$' && replacement[j] == '{';
                if (braces)
                    j++;
                var digitsStart = j;
                while (j < replacement.Length && j - digitsStart < 2 && char.IsAsciiDigit(replacement[j]))
                    j++;
                if (j > digitsStart && (!braces || (j < replacement.Length && replacement[j] == '}')))
                {
                    var group = int.Parse(replacement.AsSpan(digitsStart, j - digitsStart));
                    if (group < match.Groups.Count)
                        builder.Append(match.Groups[group].Value);
                    i = braces ? j : j - 1;
                    continue;
                }
                if (c == '\\' && replacement[i + 1] == '\\')
                {
                    builder.Append('\\');
                    i++;
                    continue;
                }
            }
            builder.Append(c);
        }
        return builder.ToString();
    }
}
