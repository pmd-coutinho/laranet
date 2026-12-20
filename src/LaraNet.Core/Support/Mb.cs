using System.Globalization;
using System.Text;

namespace LaraNet.Core.Support;

/// <summary>
/// PHP's <c>mb_*</c> string functions over code points. PHP counts Unicode code points where .NET counts UTF-16 units,
/// so an emoji or a CJK extension character is one unit in <c>mb_strlen</c> and two <c>char</c>s here: every helper
/// that PHP computes by code point goes through this class. Strings without surrogate pairs take the fast
/// <c>char</c>-indexed path.
/// </summary>
internal static class Mb
{
    public static bool HasSurrogates(string value)
    {
        foreach (var c in value)
        {
            if (char.IsSurrogate(c))
                return true;
        }
        return false;
    }

    public static Rune[] Runes(string value)
    {
        var runes = new List<Rune>(value.Length);
        foreach (var rune in value.EnumerateRunes())
            runes.Add(rune);
        return [.. runes];
    }

    public static string FromRunes(ReadOnlySpan<Rune> runes)
    {
        var builder = new StringBuilder(runes.Length);
        foreach (var rune in runes)
            builder.Append(rune.ToString());
        return builder.ToString();
    }

    /// <summary><c>mb_strlen</c>: code points.</summary>
    public static int Length(string value)
    {
        var length = value.Length;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                length--;
                i++;
            }
        }
        return length;
    }

    /// <summary><c>mb_substr($s, $start, $length)</c> with PHP's negative start and length rules.</summary>
    public static string Substr(string value, int start, int? length = null)
    {
        if (!HasSurrogates(value))
        {
            var (from, count) = Window(value.Length, start, length);
            return from == 0 && count == value.Length ? value : value.Substring(from, count);
        }
        var runes = Runes(value);
        var (f, c) = Window(runes.Length, start, length);
        return FromRunes(runes.AsSpan(f, c));
    }

    /// <summary>The (offset, count) window <c>mb_substr</c> cuts out of a string of <paramref name="total"/> code points.</summary>
    internal static (int From, int Count) Window(int total, long start, long? length)
    {
        if (start < 0)
            start = Math.Max(total + start, 0);
        if (start > total)
            return (total, 0);
        long end;
        if (length is null)
            end = total;
        else if (length < 0)
            end = total + length.Value;
        else
            end = Math.Min(start + length.Value, total);
        if (end < start)
            return ((int)start, 0);
        return ((int)start, (int)(end - start));
    }

    /// <summary><c>mb_str_split</c>: one string per code point.</summary>
    public static List<string> Chars(string value)
    {
        var result = new List<string>(value.Length);
        foreach (var rune in value.EnumerateRunes())
            result.Add(rune.ToString());
        return result;
    }

    /// <summary><c>mb_strpos</c> (a code-point offset), or -1.</summary>
    public static int Position(string haystack, string needle, int offset = 0)
    {
        var total = Length(haystack);
        if (offset < 0)
            offset = Math.Max(total + offset, 0);
        if (offset > total)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset not contained in string.");
        var unitOffset = UnitIndex(haystack, offset);
        var found = haystack.IndexOf(needle, unitOffset, StringComparison.Ordinal);
        return found < 0 ? -1 : Length(haystack.AsSpan(0, found));
    }

    /// <summary><c>mb_strrpos</c> (a code-point offset), or -1.</summary>
    public static int LastPosition(string haystack, string needle)
    {
        var found = haystack.LastIndexOf(needle, StringComparison.Ordinal);
        return found < 0 ? -1 : Length(haystack.AsSpan(0, found));
    }

    private static int Length(ReadOnlySpan<char> value)
    {
        var length = value.Length;
        for (var i = 0; i < value.Length - 1; i++)
        {
            if (char.IsHighSurrogate(value[i]) && char.IsLowSurrogate(value[i + 1]))
            {
                length--;
                i++;
            }
        }
        return length;
    }

    /// <summary>The UTF-16 index of code point number <paramref name="codePoints"/>.</summary>
    public static int UnitIndex(string value, int codePoints)
    {
        var index = 0;
        while (codePoints > 0 && index < value.Length)
        {
            index += char.IsHighSurrogate(value[index]) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]) ? 2 : 1;
            codePoints--;
        }
        return index;
    }

    // ------------------------------------------------------------------------------------------ width

    /// <summary><c>mb_strwidth</c>: East Asian Wide and Fullwidth code points count two columns.</summary>
    public static int StrWidth(string value)
    {
        var width = 0;
        foreach (var rune in value.EnumerateRunes())
            width += RuneWidth(rune.Value);
        return width;
    }

    internal static int RuneWidth(int c)
        => c switch
        {
            >= 0x1100 and <= 0x115F => 2,
            0x231A or 0x231B or 0x2329 or 0x232A => 2,
            >= 0x23E9 and <= 0x23EC or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE => 2,
            0x2614 or 0x2615 or (>= 0x2648 and <= 0x2653) or 0x267F or 0x2693 or 0x26A1 or 0x26AA or 0x26AB => 2,
            0x26BD or 0x26BE or 0x26C4 or 0x26C5 or 0x26CE or 0x26D4 or 0x26EA or 0x26F2 or 0x26F3 or 0x26F5 or 0x26FA or 0x26FD => 2,
            0x2705 or 0x270A or 0x270B or 0x2728 or 0x274C or 0x274E or (>= 0x2753 and <= 0x2755) or 0x2757 => 2,
            (>= 0x2795 and <= 0x2797) or 0x27B0 or 0x27BF or 0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 => 2,
            >= 0x2E80 and <= 0x303E => 2,
            >= 0x3041 and <= 0x33FF => 2,
            >= 0x3400 and <= 0x4DBF => 2,
            >= 0x4E00 and <= 0xA4CF => 2,
            >= 0xA960 and <= 0xA97F => 2,
            >= 0xAC00 and <= 0xD7A3 => 2,
            >= 0xF900 and <= 0xFAFF => 2,
            >= 0xFE10 and <= 0xFE19 => 2,
            >= 0xFE30 and <= 0xFE6F => 2,
            >= 0xFF00 and <= 0xFF60 => 2,
            >= 0xFFE0 and <= 0xFFE6 => 2,
            >= 0x1F300 and <= 0x1F64F => 2,
            >= 0x1F680 and <= 0x1F6FF => 2,
            >= 0x1F900 and <= 0x1F9FF => 2,
            >= 0x20000 and <= 0x3FFFD => 2,
            _ => 1,
        };

    /// <summary><c>mb_strimwidth($s, $start, $width, $trim)</c>.</summary>
    public static string StrimWidth(string value, int start, int width, string trimMarker = "")
    {
        var runes = Runes(value);
        if (start < 0)
            start = Math.Max(runes.Length + start, 0);
        if (start > runes.Length)
            start = runes.Length;
        var total = 0;
        for (var i = start; i < runes.Length; i++)
            total += RuneWidth(runes[i].Value);
        if (total <= width)
            return FromRunes(runes.AsSpan(start));
        var markerWidth = StrWidth(trimMarker);
        var budget = Math.Max(width - markerWidth, 0);
        var used = 0;
        var end = start;
        while (end < runes.Length)
        {
            var w = RuneWidth(runes[end].Value);
            if (used + w > budget)
                break;
            used += w;
            end++;
        }
        return FromRunes(runes.AsSpan(start, end - start)) + trimMarker;
    }

    // ------------------------------------------------------------------------------------------ case

    private static readonly Dictionary<int, string> SpecialUpper = new()
    {
        [0x00DF] = "SS", [0x0131] = "I", [0x0149] = "ʼN", [0x01F0] = "J̌", [0x0390] = "Ϊ́", [0x03B0] = "Ϋ́",
        [0x0587] = "ԵՒ", [0x1E96] = "H̱", [0x1E97] = "T̈", [0x1E98] = "W̊", [0x1E99] = "Y̊", [0x1E9A] = "Aʾ",
        [0xFB00] = "FF", [0xFB01] = "FI", [0xFB02] = "FL", [0xFB03] = "FFI", [0xFB04] = "FFL", [0xFB05] = "ST", [0xFB06] = "ST",
    };

    /// <summary><c>mb_strtoupper</c>: full case mapping (<c>ß</c> becomes <c>SS</c>).</summary>
    public static string Upper(string value)
    {
        var simple = true;
        foreach (var c in value)
        {
            if (c >= 0x80 || char.IsLower(c))
            {
                simple = false;
                break;
            }
        }
        if (simple)
            return value;
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (SpecialUpper.TryGetValue(rune.Value, out var special))
                builder.Append(special);
            else
                builder.Append(Rune.ToUpperInvariant(rune).ToString());
        }
        var result = builder.ToString();
        return result == value ? value : result;
    }

    /// <summary><c>mb_strtolower</c>: full case mapping, including the final sigma and <c>İ</c>.</summary>
    public static string Lower(string value)
    {
        var simple = true;
        foreach (var c in value)
        {
            if (c >= 0x80 || char.IsUpper(c))
            {
                simple = false;
                break;
            }
        }
        if (simple)
            return value;
        var runes = Runes(value);
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < runes.Length; i++)
        {
            var v = runes[i].Value;
            if (v == 0x0130)
                builder.Append("i̇");
            else if (v == 0x03A3)
                builder.Append(IsFinalSigma(runes, i) ? 'ς' : 'σ');
            else
                builder.Append(Rune.ToLowerInvariant(runes[i]).ToString());
        }
        var result = builder.ToString();
        return result == value ? value : result;
    }

    // Unicode's Final_Sigma: preceded by a cased letter (skipping case-ignorable) and not followed by one.
    private static bool IsFinalSigma(Rune[] runes, int index)
    {
        var before = false;
        for (var i = index - 1; i >= 0; i--)
        {
            if (IsCaseIgnorable(runes[i]))
                continue;
            before = IsCased(runes[i]);
            break;
        }
        if (!before)
            return false;
        for (var i = index + 1; i < runes.Length; i++)
        {
            if (IsCaseIgnorable(runes[i]))
                continue;
            return !IsCased(runes[i]);
        }
        return true;
    }

    internal static bool IsCased(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        return category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            || rune.Value is 0xAA or 0xBA || (rune.Value >= 0x2B0 && rune.Value <= 0x2B8) || (rune.Value >= 0x2160 && rune.Value <= 0x217F)
            || (rune.Value >= 0x24B6 && rune.Value <= 0x24E9);
    }

    internal static bool IsCaseIgnorable(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format
            or UnicodeCategory.ModifierLetter or UnicodeCategory.ModifierSymbol)
            return true;
        return rune.Value is 0x27 or 0x2E or 0x3A or 0xB7 or 0x2018 or 0x2019 or 0x2024 or 0x2027 or 0xFE13 or 0xFE52 or 0xFE55
            or 0xFF07 or 0xFF0E or 0xFF1A or 0x5F4 or 0x387 or 0xAD;
    }

    private static string TitleCase(Rune rune)
        => rune.Value switch
        {
            0x0131 => "I",
            0x01C4 or 0x01C5 or 0x01C6 => "ǅ",
            0x01C7 or 0x01C8 or 0x01C9 => "ǈ",
            0x01CA or 0x01CB or 0x01CC => "ǋ",
            0x01F1 or 0x01F2 or 0x01F3 => "ǲ",
            0x00DF => "Ss",
            0xFB00 => "Ff",
            0xFB01 => "Fi",
            0xFB02 => "Fl",
            0xFB03 => "Ffi",
            0xFB04 => "Ffl",
            0xFB05 or 0xFB06 => "St",
            _ => Rune.ToUpperInvariant(rune).ToString(),
        };

    /// <summary><c>mb_convert_case($s, MB_CASE_TITLE)</c>: the first cased letter of each word upper, the rest lower.</summary>
    public static string Title(string value)
    {
        if (IsAlreadyAsciiTitle(value))
            return value;
        var runes = Runes(value);
        var builder = new StringBuilder(value.Length);
        var inWord = false;
        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            if (inWord)
            {
                if (IsCaseIgnorable(rune))
                    builder.Append(rune.ToString());
                else if (IsCased(rune))
                    builder.Append(rune.Value == 0x03A3 ? (IsFinalSigma(runes, i) ? "ς" : "σ") : rune.Value == 0x0130 ? "i̇" : Rune.ToLowerInvariant(rune).ToString());
                else
                {
                    builder.Append(rune.ToString());
                    inWord = false;
                }
            }
            else if (IsCased(rune))
            {
                builder.Append(TitleCase(rune));
                inWord = true;
            }
            else
                builder.Append(rune.ToString());
        }
        var result = builder.ToString();
        return result == value ? value : result;
    }

    private static bool IsAlreadyAsciiTitle(string value)
    {
        var inWord = false;
        foreach (var c in value)
        {
            if (c >= 0x80)
                return false;
            if (c is >= 'A' and <= 'Z')
            {
                if (inWord)
                    return false;
                inWord = true;
            }
            else if (c is >= 'a' and <= 'z')
            {
                if (!inWord)
                    return false;
            }
            else if (c is '\'' or '.' or ':')
            {
                // Case-ignorable ASCII punctuation inside a word keeps inWord unchanged.
            }
            else
            {
                inWord = false;
            }
        }
        return true;
    }

    /// <summary><c>mb_convert_case($s, MB_CASE_FOLD)</c>.</summary>
    public static string Fold(string value)
    {
        var lower = Lower(value);
        return lower.Replace("ß", "ss", StringComparison.Ordinal).Replace("ς", "σ", StringComparison.Ordinal)
            .Replace("ﬀ", "ff", StringComparison.Ordinal).Replace("ﬁ", "fi", StringComparison.Ordinal)
            .Replace("ﬂ", "fl", StringComparison.Ordinal).Replace("ẞ", "ss", StringComparison.Ordinal);
    }


    // ------------------------------------------------------------------------------------------ padding

    /// <summary><c>mb_str_pad</c> (PHP 8.3).</summary>
    public static string Pad(string value, int length, string pad, PadType type)
    {
        if (pad.Length == 0)
            throw new ArgumentException("Argument #3 ($pad_string) must be a non-empty string", nameof(pad));
        var current = Length(value);
        if (length <= current)
            return value;
        var total = length - current;
        int left = 0, right = 0;
        switch (type)
        {
            case PadType.Left: left = total; break;
            case PadType.Right: right = total; break;
            default: left = total / 2; right = total - left; break;
        }
        return Repeat(pad, left) + value + Repeat(pad, right);

        static string Repeat(string pad, int count)
        {
            if (count <= 0)
                return string.Empty;
            var runes = Runes(pad);
            var builder = new StringBuilder(count);
            for (var i = 0; i < count; i++)
                builder.Append(runes[i % runes.Length].ToString());
            return builder.ToString();
        }
    }

    internal enum PadType { Right, Left, Both }
}
