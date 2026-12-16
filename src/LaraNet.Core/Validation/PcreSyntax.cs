// M15: shared by LaraNet.Core and the source generator (linked into LaraNet.Generators, which targets
// netstandard2.0), so a regex rule that the build accepts is converted the same way at run time. Keep it free of
// APIs newer than netstandard2.0.
#nullable enable
using System;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Validation;

/// <summary>
/// Converts the PHP (PCRE2) patterns that Laravel's <c>regex</c> and <c>not_regex</c> rules take, delimiters and
/// modifiers included, into .NET patterns. Supported: any delimiter (bracket pairs too); the modifiers
/// <c>i m s x u n D A</c> and the ignored <c>S</c>; <c>\d \w \s</c> and POSIX classes as ASCII without <c>u</c> and
/// Unicode with it (PHP sets UCP with <c>u</c>); possessive quantifiers as atomic groups; <c>(?P&lt;name&gt;</c>,
/// <c>(?P=name)</c>, <c>\x{…}</c>, <c>\Q…\E</c>, <c>\pL</c>, <c>\h</c>. Rejected with a message: the <c>U</c> and
/// <c>J</c> modifiers, recursion, branch reset, backtracking verbs, <c>\K</c>, <c>\R</c>, <c>\X</c> and script names.
/// Without <c>u</c>, PCRE matches bytes: the pattern's non-ASCII characters become their UTF-8 bytes, and the subject
/// must be matched as bytes too (<see cref="ToBytes"/>), so <c>.</c> is one byte and <c>/i</c> folds ASCII only.
/// A byte from 0x80 to 0xFF stands for the private-use character U+E080 to U+E0FF (<see cref="ByteChar"/>), in the
/// subject and in the pattern alike: those characters have no case and are not word characters, as bytes above 0x7F
/// are not for PCRE's default tables, so .NET's <c>/i</c> does not fold them as Latin-1 letters and <c>\b</c> sees no
/// word there.
/// </summary>
internal static class PcreSyntax
{
    internal static bool TryConvert(string pattern, out string converted, out RegexOptions options, out string? error)
        => TryConvert(pattern, out converted, out options, out _, out error);

    /// <summary>
    /// Converts <paramref name="pattern"/>; <paramref name="bytes"/> is true when it has no <c>u</c> modifier, and the
    /// subject must then be passed through <see cref="ToBytes"/> before matching.
    /// </summary>
    internal static bool TryConvert(string pattern, out string converted, out RegexOptions options, out bool bytes, out string? error)
    {
        bytes = true;
        converted = string.Empty;
        options = RegexOptions.CultureInvariant;
        error = null;

        var start = 0;
        while (start < pattern.Length && IsPcreSpace(pattern[start]))
            start++;
        if (start >= pattern.Length)
        {
            error = "Empty regular expression";
            return false;
        }

        var delimiter = pattern[start];
        if (char.IsLetterOrDigit(delimiter) || delimiter == '\\' || delimiter == '\0')
        {
            error = "Delimiter must not be alphanumeric, backslash, or NUL";
            return false;
        }

        var closing = delimiter switch { '(' => ')', '[' => ']', '{' => '}', '<' => '>', _ => delimiter };
        var end = -1;
        var depth = 1;
        for (var i = start + 1; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\')
            {
                i++;
                continue;
            }
            if (closing != delimiter && c == delimiter)
            {
                depth++;
            }
            else if (c == closing && --depth == 0)
            {
                end = i;
                break;
            }
        }
        if (end < 0)
        {
            error = closing == delimiter
                ? $"No ending delimiter '{delimiter}' found"
                : $"No ending matching delimiter '{closing}' found";
            return false;
        }

        var body = pattern.Substring(start + 1, end - start - 1);
        bool unicode = false, dollarEndOnly = false, anchored = false;
        for (var i = end + 1; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case 'i': options |= RegexOptions.IgnoreCase; break;
                case 'm': options |= RegexOptions.Multiline; break;
                case 's': options |= RegexOptions.Singleline; break;
                case 'x': options |= RegexOptions.IgnorePatternWhitespace; break;
                case 'n': options |= RegexOptions.ExplicitCapture; break;
                case 'u': unicode = true; break;
                case 'D': dollarEndOnly = true; break;
                case 'A': anchored = true; break;
                case 'S': break;
                case ' ': case '\n': case '\r': break;
                case 'U':
                    error = "The U (ungreedy) modifier is not supported";
                    return false;
                case 'J':
                    error = "The J (duplicate names) modifier is not supported";
                    return false;
                default:
                    error = $"Unknown modifier '{pattern[i]}'";
                    return false;
            }
        }

        bytes = !unicode;
        var builder = new Converter(body, unicode, dollarEndOnly && (options & RegexOptions.Multiline) == 0,
            (options & RegexOptions.IgnorePatternWhitespace) != 0);
        if (!builder.Run(out var output, out error))
            return false;

        converted = anchored ? @"\G(?:" + output + ")" : output;
        try
        {
            _ = new Regex(converted, options);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
        return true;
    }

    /// <summary>
    /// The subject as PCRE sees it without <c>u</c>: its UTF-8 bytes, one character per byte (<see cref="ByteChar"/>).
    /// </summary>
    internal static string ToBytes(string subject)
    {
        var ascii = true;
        foreach (var c in subject)
        {
            if (c > 0x7F)
            {
                ascii = false;
                break;
            }
        }
        if (ascii)
            return subject;
        var data = Encoding.UTF8.GetBytes(subject);
        var chars = new char[data.Length];
        for (var i = 0; i < data.Length; i++)
            chars[i] = ByteChar(data[i]);
        return new string(chars);
    }

    /// <summary>The character that stands for the byte <paramref name="value"/> in byte mode.</summary>
    internal static char ByteChar(int value) => value < 0x80 ? (char)value : (char)(0xE000 + value);

    // A byte as a .NET escape, always six characters (\uHHHH).
    private static string ByteEscape(int value) => @"\u" + ((int)ByteChar(value)).ToString("X4");

    // Three octal digits from 200 to 377 at index: a byte above 0x7F.
    private static bool OctalByte(string text, int index, out int value)
    {
        value = 0;
        if (index + 2 >= text.Length || (text[index] != '2' && text[index] != '3'))
            return false;
        for (var k = 0; k < 3; k++)
        {
            var c = text[index + k];
            if (c < '0' || c > '7')
                return false;
            value = value * 8 + (c - '0');
        }
        return true;
    }

    // A character of the pattern (with its low surrogate, if any) as escapes of its UTF-8 bytes (six characters each).
    private static string Utf8Escapes(string text, ref int index)
    {
        var length = char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
        var data = Encoding.UTF8.GetBytes(text.Substring(index, length));
        index += length;
        var builder = new StringBuilder(data.Length * 6);
        foreach (var b in data)
            builder.Append(ByteEscape(b));
        return builder.ToString();
    }

    private static bool IsPcreSpace(char c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\v' || c == '\f';

    private sealed class Converter
    {
        private readonly string _body;
        private readonly bool _unicode;
        private readonly bool _dollarEndOnly;
        private readonly bool _extended;
        private readonly StringBuilder _out = new StringBuilder();
        private int _i;

        // Where the last complete atom starts in the output, for possessive quantifiers; -1 when there is none.
        private int _atomStart = -1;
        private readonly System.Collections.Generic.Stack<int> _groups = new System.Collections.Generic.Stack<int>();

        public Converter(string body, bool unicode, bool dollarEndOnly, bool extended)
        {
            _body = body;
            _unicode = unicode;
            _dollarEndOnly = dollarEndOnly;
            _extended = extended;
        }

        public bool Run(out string output, out string? error)
        {
            output = string.Empty;
            error = null;
            while (_i < _body.Length)
            {
                var c = _body[_i];
                if (_extended && c == '#')
                {
                    while (_i < _body.Length && _body[_i] != '\n')
                        _i++;
                    continue;
                }
                if (_extended && IsPcreSpace(c))
                {
                    _i++;
                    continue;
                }

                switch (c)
                {
                    case '\\':
                        if (!Escape(out error))
                            return false;
                        break;
                    case '[':
                        if (!CharacterClass(out error))
                            return false;
                        break;
                    case '(':
                        if (!OpenGroup(out error))
                            return false;
                        break;
                    case ')':
                        _out.Append(')');
                        _i++;
                        _atomStart = _groups.Count > 0 ? _groups.Pop() : -1;
                        break;
                    case '*':
                    case '+':
                    case '?':
                        Quantifier(1);
                        break;
                    case '{':
                        var close = QuantifierBraces(_i);
                        if (close > 0)
                        {
                            Quantifier(close - _i + 1);
                        }
                        else
                        {
                            _atomStart = _out.Length;
                            _out.Append(@"\{");
                            _i++;
                        }
                        break;
                    case '$':
                        _atomStart = -1;
                        _out.Append(_dollarEndOnly ? @"\z" : "$");
                        _i++;
                        break;
                    case '^':
                    case '|':
                        _atomStart = -1;
                        _out.Append(c);
                        _i++;
                        break;
                    default:
                        if (!_unicode && c > 0x7F)
                        {
                            // Byte mode: the character's UTF-8 bytes; a quantifier after it applies to its last byte.
                            var escaped = Utf8Escapes(_body, ref _i);
                            _out.Append(escaped, 0, escaped.Length - 6);
                            _atomStart = _out.Length;
                            _out.Append(escaped, escaped.Length - 6, 6);
                            break;
                        }
                        _atomStart = _out.Length;
                        _out.Append(c);
                        _i++;
                        break;
                }
            }
            output = _out.ToString();
            return true;
        }

        // A quantifier of the given length at _i, then an optional lazy "?" or possessive "+".
        private void Quantifier(int length)
        {
            var text = _body.Substring(_i, length);
            _i += length;
            if (_i < _body.Length && _body[_i] == '+' && _atomStart >= 0)
            {
                _i++;
                var atom = _out.ToString(_atomStart, _out.Length - _atomStart);
                _out.Length = _atomStart;
                _out.Append("(?>").Append(atom).Append(text).Append(')');
                _atomStart = -1;
                return;
            }
            _out.Append(text);
            if (_i < _body.Length && _body[_i] == '?')
            {
                _out.Append('?');
                _i++;
            }
            _atomStart = -1;
        }

        private int QuantifierBraces(int at)
        {
            var i = at + 1;
            var digits = 0;
            while (i < _body.Length && char.IsDigit(_body[i]))
            {
                i++;
                digits++;
            }
            if (i < _body.Length && _body[i] == ',')
            {
                i++;
                while (i < _body.Length && char.IsDigit(_body[i]))
                {
                    i++;
                    digits++;
                }
            }
            return digits > 0 && i < _body.Length && _body[i] == '}' ? i : -1;
        }

        private bool OpenGroup(out string? error)
        {
            error = null;
            var rest = _body.Substring(_i);
            _groups.Push(_out.Length);
            if (rest.StartsWith("(?P<", StringComparison.Ordinal))
            {
                _out.Append("(?<");
                _i += 4;
                return true;
            }
            if (rest.StartsWith("(?P=", StringComparison.Ordinal))
            {
                var close = _body.IndexOf(')', _i);
                if (close < 0)
                {
                    error = "Missing ) after (?P= name";
                    return false;
                }
                _groups.Pop();
                _atomStart = _out.Length;
                _out.Append(@"\k<").Append(_body, _i + 4, close - _i - 4).Append('>');
                _i = close + 1;
                return true;
            }
            if (rest.StartsWith("(?P>", StringComparison.Ordinal) || rest.StartsWith("(?R)", StringComparison.Ordinal)
                || rest.StartsWith("(?&", StringComparison.Ordinal) || (rest.Length > 2 && rest[1] == '?' && (char.IsDigit(rest[2]) || rest[2] == '+' || (rest[2] == '-' && rest.Length > 3 && char.IsDigit(rest[3])))))
            {
                error = "Recursion and subroutine calls are not supported";
                return false;
            }
            if (rest.StartsWith("(?|", StringComparison.Ordinal))
            {
                error = "Branch reset groups are not supported";
                return false;
            }
            if (rest.StartsWith("(*", StringComparison.Ordinal))
            {
                error = "Backtracking control verbs are not supported";
                return false;
            }
            if (rest.StartsWith("(?#", StringComparison.Ordinal))
            {
                _groups.Pop();
                var close = _body.IndexOf(')', _i);
                _i = close < 0 ? _body.Length : close + 1;
                return true;
            }
            _out.Append('(');
            _i++;
            return true;
        }

        private bool Escape(out string? error)
        {
            error = null;
            if (_i + 1 >= _body.Length)
            {
                error = "\\ at end of pattern";
                return false;
            }
            var next = _body[_i + 1];
            _atomStart = _out.Length;
            switch (next)
            {
                case 'd': _out.Append(_unicode ? @"\d" : "[0-9]"); break;
                case 'D': _out.Append(_unicode ? @"\D" : "[^0-9]"); break;
                case 'w': _out.Append(_unicode ? @"[\p{L}\p{N}_]" : "[a-zA-Z0-9_]"); break;
                case 'W': _out.Append(_unicode ? @"[^\p{L}\p{N}_]" : "[^a-zA-Z0-9_]"); break;
                case 's': _out.Append(_unicode ? @"\s" : @"[\t\n\v\f\r ]"); break;
                case 'S': _out.Append(_unicode ? @"\S" : @"[^\t\n\v\f\r ]"); break;
                // Without u, PCRE's \h is the bytes 09, 20 and A0, and \v the bytes 0A to 0D and 85.
                case 'h': _out.Append(_unicode ? @"[\t   ᠎ -   　]" : @"[\t \uE0A0]"); break;
                case 'H': _out.Append(_unicode ? @"[^\t   ᠎ -   　]" : @"[^\t \uE0A0]"); break;
                case 'v': _out.Append(_unicode ? @"[\n\v\f\r\u0085  ]" : @"[\n\v\f\r\uE085]"); break;
                case 'V': _out.Append(_unicode ? @"[^\n\v\f\r\u0085  ]" : @"[^\n\v\f\r\uE085]"); break;
                case 'Z':
                case 'z':
                case 'A':
                case 'b':
                case 'B':
                case 'G':
                    _atomStart = -1;
                    _out.Append('\\').Append(next);
                    break;
                case 'K':
                case 'R':
                case 'X':
                case 'C':
                case 'N':
                    error = $"\\{next} is not supported";
                    return false;
                case 'Q':
                    {
                        var stop = _body.IndexOf(@"\E", _i + 2, StringComparison.Ordinal);
                        var literal = stop < 0 ? _body.Substring(_i + 2) : _body.Substring(_i + 2, stop - _i - 2);
                        _out.Append(_unicode ? Regex.Escape(literal) : Regex.Escape(ToBytes(literal)));
                        _i = stop < 0 ? _body.Length : stop + 2;
                        return true;
                    }
                case 'E':
                    _atomStart = -1;
                    _i += 2;
                    return true;
                case 'x':
                    if (_i + 2 < _body.Length && _body[_i + 2] == '{')
                    {
                        var close = _body.IndexOf('}', _i + 3);
                        if (close < 0)
                        {
                            error = "Missing } in \\x{";
                            return false;
                        }
                        var code = _body.Substring(_i + 3, close - _i - 3);
                        if (!_unicode && Convert.ToInt32(code.Length == 0 ? "0" : code, 16) > 0xFF)
                        {
                            error = "Character code point value in \\x{} or \\o{} is too large";
                            return false;
                        }
                        _out.Append(_unicode ? CodePoint(code) : ByteEscape(Convert.ToInt32(code.Length == 0 ? "0" : code, 16)));
                        _i = close + 1;
                        return true;
                    }
                    {
                        _i += 2;
                        // \xH or \xHH: .NET needs exactly two digits.
                        var hex = 0;
                        var start = _i;
                        while (_i < _body.Length && hex < 2 && Uri.IsHexDigit(_body[_i]))
                        {
                            _i++;
                            hex++;
                        }
                        var digits = hex == 2 ? _body.Substring(start, 2) : hex == 1 ? "0" + _body[start] : "00";
                        _out.Append(_unicode ? @"\x" + digits : ByteEscape(Convert.ToInt32(digits, 16)));
                        return true;
                    }
                case 'p':
                case 'P':
                    {
                        if (!Property(next, out var property, out error))
                            return false;
                        _out.Append(property);
                        return true;
                    }
                default:
                    // \200 to \377 without u: an octal byte (PCRE reads a number of 10 or more as octal when the
                    // pattern has fewer groups).
                    if (!_unicode && OctalByte(_body, _i + 1, out var octal))
                    {
                        _out.Append(ByteEscape(octal));
                        _i += 4;
                        return true;
                    }
                    // PCRE takes "\_" as a literal; .NET rejects escaped word characters it does not know.
                    if (next == '_')
                    {
                        _out.Append('_');
                    }
                    else if (next > 0x7F)
                    {
                        // An escaped non-ASCII character is the character itself (its bytes without u).
                        _i++;
                        if (_unicode)
                        {
                            _out.Append(Regex.Escape(_body.Substring(_i, char.IsHighSurrogate(next) && _i + 1 < _body.Length ? 2 : 1)));
                            _i += char.IsHighSurrogate(next) && _i + 1 < _body.Length ? 2 : 1;
                        }
                        else
                        {
                            _out.Append(Utf8Escapes(_body, ref _i));
                        }
                        return true;
                    }
                    else
                    {
                        _out.Append('\\').Append(next);
                    }
                    break;
            }
            _i += 2;
            return true;
        }

        private static string CodePoint(string hex)
        {
            var value = Convert.ToInt32(hex.Length == 0 ? "0" : hex, 16);
            if (value <= 0xFFFF)
                return @"\u" + value.ToString("X4");
            var text = char.ConvertFromUtf32(value);
            return @"(?:\u" + ((int)text[0]).ToString("X4") + @"\u" + ((int)text[1]).ToString("X4") + ")";
        }

        // \pL, \p{Lu}, \P{N}, \p{^L}: Unicode general categories only.
        private bool Property(char kind, out string property, out string? error)
        {
            property = string.Empty;
            error = null;
            string name;
            if (_i + 2 < _body.Length && _body[_i + 2] == '{')
            {
                var close = _body.IndexOf('}', _i + 3);
                if (close < 0)
                {
                    error = "Malformed \\p{ sequence";
                    return false;
                }
                name = _body.Substring(_i + 3, close - _i - 3);
                _i = close + 1;
            }
            else if (_i + 2 < _body.Length)
            {
                name = _body.Substring(_i + 2, 1);
                _i += 3;
            }
            else
            {
                error = "Malformed \\p sequence";
                return false;
            }
            if (name.StartsWith("^", StringComparison.Ordinal))
            {
                kind = kind == 'p' ? 'P' : 'p';
                name = name.Substring(1);
            }
            if (name == "L&")
                name = "LC";
            if (name == "Any")
            {
                property = kind == 'p' ? @"[\s\S]" : "[^\\s\\S]";
                return true;
            }
            if (!(name.Length == 1 && "CLMNPSZ".IndexOf(name[0]) >= 0) && !(name.Length == 2 && IsCategory(name)))
            {
                error = $"Unicode property \\p{{{name}}} is not supported";
                return false;
            }
            if (name == "LC")
            {
                property = kind == 'p' ? @"[\p{Lu}\p{Ll}\p{Lt}]" : @"[^\p{Lu}\p{Ll}\p{Lt}]";
                return true;
            }
            property = "\\" + kind + "{" + name + "}";
            return true;
        }

        private static bool IsCategory(string name) =>
            Array.IndexOf(new[]
            {
                "Cc", "Cf", "Cn", "Co", "Cs", "Ll", "Lm", "Lo", "Lt", "Lu", "LC", "Mc", "Me", "Mn", "Nd", "Nl", "No", "Pc",
                "Pd", "Pe", "Pf", "Pi", "Po", "Ps", "Sc", "Sk", "Sm", "So", "Zl", "Zp", "Zs",
            }, name) >= 0;

        private bool CharacterClass(out string? error)
        {
            error = null;
            _atomStart = _out.Length;
            _out.Append('[');
            _i++;
            if (_i < _body.Length && _body[_i] == '^')
            {
                _out.Append('^');
                _i++;
            }
            // A "]" right after "[" or "[^" is a literal.
            if (_i < _body.Length && _body[_i] == ']')
            {
                _out.Append(@"\]");
                _i++;
            }
            while (_i < _body.Length && _body[_i] != ']')
            {
                var c = _body[_i];
                if (c == '[' && _i + 1 < _body.Length && _body[_i + 1] == ':')
                {
                    var close = _body.IndexOf(":]", _i + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        _out.Append(@"\[");
                        _i++;
                        continue;
                    }
                    var name = _body.Substring(_i + 2, close - _i - 2);
                    var negated = name.StartsWith("^", StringComparison.Ordinal);
                    if (negated)
                    {
                        error = "Negated POSIX classes are not supported";
                        return false;
                    }
                    var posix = Posix(name);
                    if (posix is null)
                    {
                        error = $"Unknown POSIX class name '{name}'";
                        return false;
                    }
                    _out.Append(posix);
                    _i = close + 2;
                    continue;
                }
                if (c == '[')
                {
                    _out.Append(@"\[");
                    _i++;
                    continue;
                }
                if (c == '\\' && _i + 1 < _body.Length)
                {
                    var next = _body[_i + 1];
                    switch (next)
                    {
                        case 'd': _out.Append(_unicode ? @"\d" : "0-9"); _i += 2; continue;
                        case 'w': _out.Append(_unicode ? @"\p{L}\p{N}_" : "a-zA-Z0-9_"); _i += 2; continue;
                        case 's': _out.Append(_unicode ? @"\s" : @"\t\n\v\f\r "); _i += 2; continue;
                        case 'h': _out.Append(_unicode ? @"\t   ᠎ -   　" : @"\t \uE0A0"); _i += 2; continue;
                        case 'D':
                        case 'W':
                        case 'S':
                            if (_unicode)
                            {
                                _out.Append('\\').Append(next);
                                _i += 2;
                                continue;
                            }
                            error = $"\\{next} inside a character class is not supported without the u modifier";
                            return false;
                        case 'x':
                            if (_i + 2 < _body.Length && _body[_i + 2] == '{')
                            {
                                var close = _body.IndexOf('}', _i + 3);
                                if (close < 0)
                                {
                                    error = "Missing } in \\x{";
                                    return false;
                                }
                                var value = Convert.ToInt32(_body.Substring(_i + 3, close - _i - 3), 16);
                                if (!_unicode && value > 0xFF)
                                {
                                    error = "Character code point value in \\x{} or \\o{} is too large";
                                    return false;
                                }
                                if (value > 0xFFFF)
                                {
                                    error = "Code points above U+FFFF in character classes are not supported";
                                    return false;
                                }
                                _out.Append(_unicode ? @"\u" + value.ToString("X4") : ByteEscape(value));
                                _i = close + 1;
                                continue;
                            }
                            if (!_unicode)
                            {
                                // \xH or \xHH in a class, as a byte.
                                var j = _i + 2;
                                var start = j;
                                while (j < _body.Length && j - start < 2 && Uri.IsHexDigit(_body[j]))
                                    j++;
                                _out.Append(ByteEscape(j == start ? 0 : Convert.ToInt32(_body.Substring(start, j - start), 16)));
                                _i = j;
                                continue;
                            }
                            break;
                        case 'p':
                        case 'P':
                            if (!Property(next, out var property, out error))
                                return false;
                            _out.Append(property.StartsWith("[", StringComparison.Ordinal) ? property.Substring(1, property.Length - 2) : property);
                            continue;
                        case 'Q':
                            {
                                var stop = _body.IndexOf(@"\E", _i + 2, StringComparison.Ordinal);
                                var literal = stop < 0 ? _body.Substring(_i + 2) : _body.Substring(_i + 2, stop - _i - 2);
                                foreach (var ch in _unicode ? literal : ToBytes(literal))
                                    _out.Append(ch > 0x7F ? @"\u" + ((int)ch).ToString("X4") : char.IsLetterOrDigit(ch) ? ch.ToString() : "\\" + ch);
                                _i = stop < 0 ? _body.Length : stop + 2;
                                continue;
                            }
                        case 'E':
                            _i += 2;
                            continue;
                    }
                    if (!_unicode && OctalByte(_body, _i + 1, out var octal))
                    {
                        _out.Append(ByteEscape(octal));
                        _i += 4;
                        continue;
                    }
                    if (next == '_')
                    {
                        _out.Append('_');
                    }
                    else if (next > 0x7F)
                    {
                        _i++;
                        if (_unicode)
                            _out.Append(next);
                        else
                            _out.Append(Utf8Escapes(_body, ref _i));
                        if (_unicode)
                            _i++;
                        continue;
                    }
                    else
                    {
                        _out.Append(c).Append(next);
                    }
                    _i += 2;
                    continue;
                }
                if (!_unicode && c > 0x7F)
                {
                    // Byte mode: each UTF-8 byte of the character is a member of the class, as PCRE reads it.
                    _out.Append(Utf8Escapes(_body, ref _i));
                    continue;
                }
                _out.Append(c);
                _i++;
            }
            if (_i >= _body.Length)
            {
                error = "Missing terminating ] for character class";
                return false;
            }
            _out.Append(']');
            _i++;
            return true;
        }

        private string? Posix(string name)
        {
            switch (name)
            {
                case "alpha": return _unicode ? @"\p{L}" : "a-zA-Z";
                case "digit": return _unicode ? @"\p{Nd}" : "0-9";
                case "alnum": return _unicode ? @"\p{L}\p{N}" : "a-zA-Z0-9";
                case "upper": return _unicode ? @"\p{Lu}" : "A-Z";
                case "lower": return _unicode ? @"\p{Ll}" : "a-z";
                case "space": return @"\t\n\v\f\r ";
                case "blank": return @"\t ";
                case "punct": return @"!-/:-@\[-`{-~";
                case "xdigit": return "0-9A-Fa-f";
                case "word": return _unicode ? @"\p{L}\p{N}_" : "a-zA-Z0-9_";
                case "cntrl": return @"\x00-\x1F\x7F";
                case "print": return @"\x20-\x7E";
                case "graph": return @"\x21-\x7E";
                case "ascii": return @"\x00-\x7F";
                default: return null;
            }
        }
    }
}
