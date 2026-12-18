using System.Text;

namespace LaraNet.Core.Configuration.DotEnv;

/// <summary>The file could not be parsed (phpdotenv's <c>InvalidFileException</c>), with phpdotenv's message.</summary>
public sealed class DotEnvParseException(string message) : Exception(message);

/// <summary>
/// One entry of a <c>.env</c> file: a name and, unless the line had no <c>=</c>, a value with the character offsets of
/// the <c>$</c> signs that may start a <c>${VAR}</c> reference.
/// </summary>
internal sealed class DotEnvEntry
{
    internal DotEnvEntry(string name, DotEnvValue? value)
    {
        Name = name;
        Value = value;
    }

    /// <summary>The variable name.</summary>
    public string Name { get; }

    /// <summary>The value before interpolation; null for a line without <c>=</c>, which clears the variable.</summary>
    public DotEnvValue? Value { get; }
}

/// <summary>A parsed value: its UTF-8 bytes and the character offsets of its interpolation points (phpdotenv's <c>Value</c>).</summary>
internal sealed class DotEnvValue
{
    internal DotEnvValue(byte[] chars, int[] vars)
    {
        Chars = chars;
        Vars = vars;
    }

    internal byte[] Chars { get; }

    /// <summary>The character offsets, largest first (phpdotenv's <c>getVars()</c>).</summary>
    internal int[] Vars { get; }

    /// <summary>The value without interpolation.</summary>
    public string Text => Encoding.UTF8.GetString(Chars);
}

/// <summary>
/// A port of vlucas/phpdotenv 5.8's parser (<c>Parser</c>, <c>Lines</c>, <c>Lexer</c> and <c>EntryParser</c>). It works on
/// UTF-8 bytes as the PHP code does, so quoting, escapes, comments, <c>export</c>, multiline values and the error
/// messages match it; <c>conformance/m22-laravel</c> records the answers it is tested against.
/// </summary>
internal static class DotEnvParser
{
    private const int Initial = 0, Unquoted = 1, SingleQuoted = 2, DoubleQuoted = 3, Escape = 4, Whitespace = 5, Comment = 6;

    /// <summary>Parses a file's bytes. A UTF-8 byte order mark is ignored. Throws <see cref="DotEnvParseException"/>.</summary>
    public static IReadOnlyList<DotEnvEntry> Parse(ReadOnlySpan<byte> content)
    {
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF)
            content = content[3..];
        var lines = ProcessLines(SplitLines(content));
        var entries = new List<DotEnvEntry>(lines.Count);
        foreach (var line in lines)
            entries.Add(ParseEntry(line));
        return entries;
    }

    /// <summary>Parses text (encoded as UTF-8 first).</summary>
    public static IReadOnlyList<DotEnvEntry> Parse(string content) => Parse(Encoding.UTF8.GetBytes(content));

    // Regex::split("/(\r\n|\n|\r)/"): the separators are dropped.
    private static List<byte[]> SplitLines(ReadOnlySpan<byte> content)
    {
        var lines = new List<byte[]>();
        var start = 0;
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] is not ((byte)'\r' or (byte)'\n'))
                continue;
            lines.Add(content[start..i].ToArray());
            if (content[i] == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
                i++;
            start = i + 1;
        }
        lines.Add(content[start..].ToArray());
        return lines;
    }

    // Lines::process
    private static List<byte[]> ProcessLines(List<byte[]> lines)
    {
        var output = new List<byte[]>();
        var multiline = false;
        var buffer = new List<byte[]>();
        foreach (var raw in lines)
        {
            var line = raw;
            var startsOnCurrentLine = !multiline && LooksLikeMultilineStart(line);
            if (startsOnCurrentLine)
                multiline = true;
            if (multiline)
            {
                buffer.Add(line);
                if (LooksLikeMultilineStop(line, startsOnCurrentLine))
                {
                    multiline = false;
                    line = Join(buffer);
                    buffer.Clear();
                }
            }
            if (!multiline && !IsCommentOrWhitespace(line))
                output.Add(line);
        }
        if (multiline)
            output.Add(Join(buffer));
        return output;
    }

    private static byte[] Join(List<byte[]> parts)
    {
        var length = parts.Sum(static p => p.Length) + Math.Max(0, parts.Count - 1);
        var joined = new byte[length];
        var at = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
                joined[at++] = (byte)'\n';
            parts[i].CopyTo(joined, at);
            at += parts[i].Length;
        }
        return joined;
    }

    private static bool LooksLikeMultilineStart(byte[] line)
    {
        var pos = IndexOf(line, (byte)'=', (byte)'"');
        if (pos < 0)
            return false;
        var hash = Array.IndexOf(line, (byte)'#');
        if (hash >= 0 && hash < pos)
            return false;
        return !LooksLikeMultilineStop(line, started: true);
    }

    // Counts the quotes not preceded by a backslash, after removing every escaped backslash pair.
    private static bool LooksLikeMultilineStop(byte[] line, bool started)
    {
        var stripped = new List<byte>(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] == '\\')
            {
                i++;
                continue;
            }
            stripped.Add(line[i]);
        }
        var count = 0;
        for (var i = 0; i < stripped.Count; i++)
            if (stripped[i] == '"' && (i == 0 || stripped[i - 1] != '\\'))
                count++;
        return started ? count > 1 : count >= 1;
    }

    private static bool IsCommentOrWhitespace(byte[] line)
    {
        var trimmed = PhpTrim(line);
        return trimmed.Length == 0 || trimmed[0] == '#';
    }

    private static int IndexOf(byte[] haystack, byte a, byte b)
    {
        for (var i = 0; i + 1 < haystack.Length; i++)
            if (haystack[i] == a && haystack[i + 1] == b)
                return i;
        return -1;
    }

    // PHP's trim() default characters: " \n\r\t\v\0".
    private static bool IsTrimChar(byte b) => b is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or 0x0B or 0;

    private static ReadOnlySpan<byte> PhpTrim(ReadOnlySpan<byte> value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && IsTrimChar(value[start]))
            start++;
        while (end > start && IsTrimChar(value[end - 1]))
            end--;
        return value[start..end];
    }

    // PCRE \s without /u: space, \t, \n, \v, \f, \r.
    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or 0x0B or 0x0C or (byte)'\r';

    private static DotEnvEntry ParseEntry(byte[] raw)
    {
        // splitStringIntoParts
        var eq = Array.IndexOf(raw, (byte)'=');
        byte[] name;
        byte[]? value;
        if (eq >= 0)
        {
            name = PhpTrim(raw.AsSpan(0, eq)).ToArray();
            value = PhpTrim(raw.AsSpan(eq + 1)).ToArray();
        }
        else
        {
            name = raw;
            value = null;
        }
        if (name.Length == 0)
            throw Error("an unexpected equals", raw);

        var parsedName = ParseName(name);
        return new DotEnvEntry(parsedName, value is null ? null : ParseValue(value));
    }

    private static string ParseName(byte[] name)
    {
        ReadOnlySpan<byte> span = name;
        if (span.Length > 6 && span[..6].SequenceEqual("export"u8) && IsCtypeSpace(span[6]))
        {
            span = span[6..];
            while (span.Length > 0 && span[0] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C)
                span = span[1..];
        }
        if (span.Length >= 3 && ((span[0] == '"' && span[^1] == '"') || (span[0] == '\'' && span[^1] == '\'')))
            span = span[1..^1];
        if (!IsValidName(span))
            throw Error("an invalid name", span.ToArray());
        return Encoding.UTF8.GetString(span);
    }

    private static bool IsCtypeSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C;

    // ~\A[a-zA-Z0-9_.]+\z~, then ~\A[\p{Ll}\p{Lu}\p{M}\p{N}_.]+\z~u.
    private static bool IsValidName(ReadOnlySpan<byte> name)
    {
        if (name.Length == 0)
            return false;
        var ascii = true;
        foreach (var b in name)
        {
            if (!(b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)'.'))
            {
                ascii = false;
                break;
            }
        }
        if (ascii)
            return true;
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(name);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is '_' or '.')
                continue;
            switch (Rune.GetUnicodeCategory(rune))
            {
                case System.Globalization.UnicodeCategory.LowercaseLetter:
                case System.Globalization.UnicodeCategory.UppercaseLetter:
                case System.Globalization.UnicodeCategory.NonSpacingMark:
                case System.Globalization.UnicodeCategory.SpacingCombiningMark:
                case System.Globalization.UnicodeCategory.EnclosingMark:
                case System.Globalization.UnicodeCategory.DecimalDigitNumber:
                case System.Globalization.UnicodeCategory.LetterNumber:
                case System.Globalization.UnicodeCategory.OtherNumber:
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    private static DotEnvValue ParseValue(byte[] value)
    {
        if (PhpTrim(value).Length == 0)
            return new DotEnvValue([], []);
        if (ParseLiteral(value) is { } literal)
            return new DotEnvValue(literal, []);

        var chars = new List<byte>(value.Length);
        var pending = new List<byte>();
        var length = 0;
        var vars = new List<int>();
        var state = Initial;
        foreach (var token in Lex(value))
        {
            var (chunk, isVar, next) = ProcessToken(state, token, value);
            state = next;
            if (isVar)
            {
                chars.AddRange(pending);
                length += Utf8Length(pending);
                pending.Clear();
                vars.Add(length);
            }
            pending.AddRange(chunk);
        }
        if (state is SingleQuoted or DoubleQuoted or Escape)
            throw Error("a missing closing quote", value);
        chars.AddRange(pending);
        vars.Sort(static (a, b) => b.CompareTo(a));
        return new DotEnvValue([.. chars], [.. vars]);
    }

    // ~\A(?|([^\s\\'"#$]{1,1000})|'([^']*)'|"([^"\\$]*)")\z~
    private static byte[]? ParseLiteral(byte[] value)
    {
        if (value.Length <= 1000 && value.All(static b => !IsSpace(b) && b is not ((byte)'\\' or (byte)'\'' or (byte)'"' or (byte)'#' or (byte)'$')))
            return value;
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' && Array.IndexOf(value, (byte)'\'', 1, value.Length - 2) < 0)
            return value[1..^1];
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"' &&
            value.AsSpan(1, value.Length - 2).IndexOfAny("\"\\$"u8) < 0)
            return value[1..^1];
        return null;
    }

    // Lexer: newlines, other whitespace, \, ', ", #, $, or a run of anything else; runs at most 1000 bytes.
    private static IEnumerable<byte[]> Lex(byte[] content)
    {
        var offset = 0;
        while (offset < content.Length)
        {
            var b = content[offset];
            int length;
            if (b is (byte)'\r' or (byte)'\n')
                length = Run(content, offset, static c => c is (byte)'\r' or (byte)'\n');
            else if (IsSpace(b))
                length = Run(content, offset, static c => IsSpace(c) && c is not ((byte)'\r' or (byte)'\n'));
            else if (b is (byte)'\\' or (byte)'\'' or (byte)'"' or (byte)'#' or (byte)'$')
                length = 1;
            else
                length = Run(content, offset, static c => !IsSpace(c) && c is not ((byte)'\\' or (byte)'\'' or (byte)'"' or (byte)'#' or (byte)'$'));
            yield return content.AsSpan(offset, length).ToArray();
            offset += length;
        }
    }

    private static int Run(byte[] content, int offset, Func<byte, bool> match)
    {
        var length = 0;
        while (offset + length < content.Length && length < 1000 && match(content[offset + length]))
            length++;
        return length;
    }

    private static bool IsAllSpace(byte[] token) => token.Length > 0 && token.All(IsCtypeSpace);

    private static (byte[] Chunk, bool Var, int State) ProcessToken(int state, byte[] token, byte[] value)
    {
        var single = token.Length == 1 ? token[0] : (byte)0;
        switch (state)
        {
            case Initial:
                if (token.Length == 1 && single == '\'') return ([], false, SingleQuoted);
                if (token.Length == 1 && single == '"') return ([], false, DoubleQuoted);
                if (token.Length == 1 && single == '#') return ([], false, Comment);
                if (token.Length == 1 && single == '$') return (token, true, Unquoted);
                return (token, false, Unquoted);
            case Unquoted:
                if (token.Length == 1 && single == '#') return ([], false, Comment);
                if (IsAllSpace(token)) return ([], false, Whitespace);
                if (token.Length == 1 && single == '$') return (token, true, Unquoted);
                return (token, false, Unquoted);
            case SingleQuoted:
                if (token.Length == 1 && single == '\'') return ([], false, Whitespace);
                return (token, false, SingleQuoted);
            case DoubleQuoted:
                if (token.Length == 1 && single == '"') return ([], false, Whitespace);
                if (token.Length == 1 && single == '\\') return ([], false, Escape);
                if (token.Length == 1 && single == '$') return (token, true, DoubleQuoted);
                return (token, false, DoubleQuoted);
            case Escape:
                if (token.Length == 1 && single is (byte)'"' or (byte)'\\' or (byte)'$') return (token, false, DoubleQuoted);
                // stripcslashes('\'.$first): f, n, r, t and v become their control characters.
                var escaped = token.Length > 0 ? token[0] switch
                {
                    (byte)'f' => (byte)0x0C,
                    (byte)'n' => (byte)'\n',
                    (byte)'r' => (byte)'\r',
                    (byte)'t' => (byte)'\t',
                    (byte)'v' => (byte)0x0B,
                    _ => (byte)0,
                } : (byte)0;
                if (escaped == 0)
                    throw Error("an unexpected escape sequence", value);
                // Str::substr($token, 1) is a character, not a byte, offset; the first character is ASCII here.
                return ([escaped, .. token.AsSpan(1)], false, DoubleQuoted);
            case Whitespace:
                if (token.Length == 1 && single == '#') return ([], false, Comment);
                if (!IsAllSpace(token)) throw Error("unexpected whitespace", value);
                return ([], false, Whitespace);
            default:
                return ([], false, Comment);
        }
    }

    internal static int Utf8Length(IReadOnlyList<byte> bytes)
    {
        // mb_strlen on valid UTF-8: count every byte that does not continue a character.
        var count = 0;
        for (var i = 0; i < bytes.Count; i++)
            if ((bytes[i] & 0xC0) != 0x80)
                count++;
        return count;
    }

    // getErrorMessage: the first line of the subject, cut to 80 bytes, with control characters escaped by addcslashes.
    private static DotEnvParseException Error(string cause, byte[] subject)
    {
        var newline = Array.IndexOf(subject, (byte)'\n');
        var line = newline >= 0 ? subject[..newline] : subject;
        // strtok skips leading delimiters: a subject that starts with "\n" uses its next line.
        if (newline == 0)
        {
            var rest = subject.AsSpan(1).ToArray();
            while (rest.Length > 0 && rest[0] == '\n')
                rest = rest[1..];
            var next = Array.IndexOf(rest, (byte)'\n');
            line = next >= 0 ? rest[..next] : rest;
        }
        var suffix = "";
        if (line.Length > 80)
        {
            line = CutBytes(line, 80);
            suffix = "...";
        }
        var text = new List<byte>(line.Length + 8);
        foreach (var b in line)
        {
            if (b is >= 32 and not 127)
            {
                text.Add(b);
                continue;
            }
            var escape = b switch
            {
                7 => "\\a", 8 => "\\b", 9 => "\\t", 10 => "\\n", 11 => "\\v", 12 => "\\f", 13 => "\\r",
                _ => "\\" + Convert.ToString(b, 8).PadLeft(3, '0'),
            };
            text.AddRange(Encoding.ASCII.GetBytes(escape));
        }
        var message = $"Failed to parse dotenv file. Encountered {cause} at [{Encoding.UTF8.GetString(text.ToArray())}{suffix}].";
        return new DotEnvParseException(message);
    }

    private static byte[] CutBytes(byte[] input, int limit)
    {
        var prefix = input[..limit];
        var length = prefix.Length;
        for (var i = length - 1; i >= 0 && i >= length - 4; i--)
        {
            var b = prefix[i];
            if ((b & 0xC0) != 0x80)
            {
                var need = b < 0x80 ? 1 : b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
                if (i + need > length)
                    prefix = prefix[..i];
                break;
            }
        }
        return prefix;
    }
}
