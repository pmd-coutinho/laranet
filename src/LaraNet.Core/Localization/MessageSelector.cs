// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Translation\MessageSelector.
// See THIRD-PARTY-NOTICES.md.
using System.Collections.Concurrent;
using System.Globalization;

namespace LaraNet.Core.Localization;

/// <summary>
/// Picks the line of a pluralized translation for a number: a port of Laravel's
/// <c>Illuminate\Translation\MessageSelector</c> (12.x). <c>apple|apples</c> uses the locale's plural rule;
/// <c>{0} none|[1,19] some|[20,*] many</c> uses the first segment whose condition matches.
/// </summary>
/// <remarks>
/// Comparisons follow PHP 8, as Laravel's do: a condition bound that is a numeric string compares as a number, and
/// one that is not (such as an empty bound in <c>[,5]</c>) compares as a string with the number's text. Locales are
/// matched exactly as Laravel matches them, with an underscore: <c>pt_BR</c> has a rule, <c>pt-BR</c> does not.
/// The selector has no state; <see cref="Default"/> is shared.
/// </remarks>
public class MessageSelector
{
    /// <summary>The shared selector.</summary>
    public static MessageSelector Default { get; } = new();

    // Keyed by line text. Translator passes catalog lines, but Choose is public and a missing key's line is the key
    // a caller passed: long lines are not cached, and a full cache starts over, so it stays bounded and never turns
    // itself off for good.
    private const int MaxCachedLines = 4096;
    private const int MaxCachedLineLength = 1024;
    private readonly ConcurrentDictionary<string, ParsedPluralLine> _cache = new(StringComparer.Ordinal);

    /// <summary>Selects the translation string for <paramref name="number"/> (Laravel's <c>choose</c>).</summary>
    public virtual string Choose(string line, double number, string locale)
    {
        ArgumentNullException.ThrowIfNull(line);
        var parsed = GetParsed(line);
        return ChooseParsed(parsed, number, locale);
    }

    internal ParsedPluralLine GetParsed(string line)
    {
        if (_cache.TryGetValue(line, out var cached))
            return cached;
        var parsed = ParsedPluralLine.Parse(line);
        if (line.Length <= MaxCachedLineLength)
        {
            if (_cache.Count >= MaxCachedLines)
                _cache.Clear();
            _cache.TryAdd(line, parsed);
        }
        return parsed;
    }

    internal void ClearCache() => _cache.Clear();

    internal string ChooseParsed(ParsedPluralLine parsed, double number, string locale)
    {
        var segments = parsed.Segments;
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i].Matches(number))
                return segments[i].TrimmedValue;
        }

        var pluralIndex = GetPluralIndex(locale, number);
        if (segments.Length == 1 || pluralIndex >= segments.Length || pluralIndex < 0)
            return segments[0].StrippedValue;
        return segments[pluralIndex].StrippedValue;
    }

    internal sealed class ParsedPluralLine
    {
        public readonly ParsedPluralSegment[] Segments;

        private ParsedPluralLine(ParsedPluralSegment[] segments) => Segments = segments;

        public static ParsedPluralLine Parse(string line)
        {
            var rawSegments = line.Split('|');
            var parsed = new ParsedPluralSegment[rawSegments.Length];
            for (var i = 0; i < rawSegments.Length; i++)
                parsed[i] = ParsedPluralSegment.Parse(rawSegments[i]);
            return new ParsedPluralLine(parsed);
        }
    }

    internal readonly struct ParsedPluralSegment
    {
        public readonly bool HasCondition;
        public readonly bool IsRange;
        public readonly string? Condition;
        public readonly double? ExactNumber;
        public readonly string? FromText;
        public readonly string? ToText;
        public readonly double? FromNumber;
        public readonly double? ToNumber;
        public readonly bool FromStar;
        public readonly bool ToStar;
        public readonly string TrimmedValue;
        public readonly string StrippedValue;

        private ParsedPluralSegment(
            bool hasCondition,
            bool isRange,
            string? condition,
            double? exactNumber,
            string? fromText,
            string? toText,
            double? fromNumber,
            double? toNumber,
            bool fromStar,
            bool toStar,
            string trimmedValue,
            string strippedValue)
        {
            HasCondition = hasCondition;
            IsRange = isRange;
            Condition = condition;
            ExactNumber = exactNumber;
            FromText = fromText;
            ToText = toText;
            FromNumber = fromNumber;
            ToNumber = toNumber;
            FromStar = fromStar;
            ToStar = toStar;
            TrimmedValue = trimmedValue;
            StrippedValue = strippedValue;
        }

        public static ParsedPluralSegment Parse(string part)
        {
            if (!TryMatchCondition(part, out var condition, out var valueStart))
                return new ParsedPluralSegment(false, false, null, null, null, null, null, null, false, false, string.Empty, part);

            var stripped = part.Substring(valueStart);
            var trimmed = TrimPhp(stripped);
            var comma = condition.IndexOf(',');
            if (comma >= 0)
            {
                var from = condition.Substring(0, comma);
                var to = condition.Substring(comma + 1);
                double? fromNum = TryParsePhpNumeric(from, out var fn) ? fn : null;
                double? toNum = TryParsePhpNumeric(to, out var tn) ? tn : null;
                double? exactNum = TryParsePhpNumeric(condition, out var en) ? en : null;
                return new ParsedPluralSegment(true, true, condition, exactNum, from, to, fromNum, toNum, from == "*", to == "*", trimmed, stripped);
            }
            else
            {
                double? exactNum = TryParsePhpNumeric(condition, out var en) ? en : null;
                return new ParsedPluralSegment(true, false, condition, exactNum, null, null, null, null, false, false, trimmed, stripped);
            }
        }

        public bool Matches(double number)
        {
            if (!HasCondition)
                return false;
            if (IsRange)
            {
                if (ToStar && CompareBound(number, FromNumber, FromText!) >= 0)
                    return true;
                if (FromStar && CompareBound(number, ToNumber, ToText!) <= 0)
                    return true;
                if (CompareBound(number, FromNumber, FromText!) >= 0 && CompareBound(number, ToNumber, ToText!) <= 0)
                    return true;
            }
            return CompareBound(number, ExactNumber, Condition!) == 0;
        }

        private static int CompareBound(double number, double? numericBound, string rawBound)
        {
            if (numericBound is { } parsed)
                return number.CompareTo(parsed);
            return string.CompareOrdinal(PhpNumberText(number), rawBound) switch { < 0 => -1, > 0 => 1, _ => 0 };
        }
    }

    // /^\s*[\{\[]\s*([-?\d|*,\.*]*)\s*[\}\]](.*)/s
    private static bool TryMatchCondition(string part, out string condition, out int valueStart)
    {
        condition = string.Empty;
        valueStart = 0;
        var i = SkipPcreSpace(part, 0);
        if (i >= part.Length || part[i] is not ('{' or '['))
            return false;
        i = SkipPcreSpace(part, i + 1);
        var start = i;
        while (i < part.Length && IsConditionChar(part[i]))
            i++;
        // PCRE backtracks: the class excludes whitespace, so the greedy run cannot swallow the closing \s*.
        var end = i;
        i = SkipPcreSpace(part, i);
        if (i >= part.Length || part[i] is not ('}' or ']'))
            return false;
        condition = part.Substring(start, end - start);
        valueStart = i + 1;
        return true;
    }

    // [-?\d|*,\.*]: PCRE's \d is ASCII digits without the u flag.
    private static bool IsConditionChar(char c) => c is '-' or '?' or (>= '0' and <= '9') or '|' or '*' or ',' or '.';

    // PCRE \s without the u flag: space, \t, \n, \v, \f, \r.
    private static int SkipPcreSpace(string s, int i)
    {
        while (i < s.Length && s[i] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
            i++;
        return i;
    }

    private static string? ExtractFromString(string part, double number)
    {
        if (!TryMatchCondition(part, out var condition, out var valueStart))
            return null;
        var value = part.Substring(valueStart);

        var comma = condition.IndexOf(',');
        if (comma >= 0)
        {
            var from = condition.Substring(0, comma);
            var to = condition.Substring(comma + 1);
            if (to == "*" && PhpCompare(number, from) >= 0)
                return value;
            if (from == "*" && PhpCompare(number, to) <= 0)
                return value;
            if (PhpCompare(number, from) >= 0 && PhpCompare(number, to) <= 0)
                return value;
        }

        return PhpCompare(number, condition) == 0 ? value : null;
    }

    private static string StripCondition(string part)
        => TryMatchCondition(part, out _, out var valueStart) ? part.Substring(valueStart) : part;

    /// <summary>PHP 8's <c>$number &lt;=&gt; $text</c>: numerically for a numeric string, otherwise as strings.</summary>
    internal static int PhpCompare(double number, string text)
    {
        if (TryParsePhpNumeric(text, out var parsed))
            return number.CompareTo(parsed);
        return string.CompareOrdinal(PhpNumberText(number), text) switch { < 0 => -1, > 0 => 1, _ => 0 };
    }

    /// <summary>
    /// PHP's string cast of a float, which uses the <c>precision</c> setting (14 significant digits), not the
    /// round-trip <c>serialize_precision</c>: 2.0 is "2", 1.1 + 2.2 is "3.3", 1e15 is "1.0E+15", 0.00001 is "1.0E-5".
    /// </summary>
    internal static string PhpNumberText(double number)
    {
        if (double.IsNaN(number))
            return "NAN";
        if (double.IsInfinity(number))
            return number > 0 ? "INF" : "-INF";
        if (number == 0)
            return double.IsNegative(number) ? "-0" : "0";

        // "d.ddddddddddddde+xxx": 14 significant digits, rounded as printf's %.14G does.
        var scientific = Math.Abs(number).ToString("E13", CultureInfo.InvariantCulture);
        var e = scientific.IndexOf('E');
        var exponent = int.Parse(scientific.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var digits = (scientific[0] + scientific.Substring(2, e - 2)).TrimEnd('0');
        var sign = number < 0 ? "-" : string.Empty;

        if (exponent < -4 || exponent >= 14)
        {
            var mantissa = digits.Length == 1 ? digits + ".0" : digits[0] + "." + digits[1..];
            return sign + mantissa + "E" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
        }
        if (exponent < 0)
            return sign + "0." + new string('0', -exponent - 1) + digits;
        if (digits.Length <= exponent + 1)
            return sign + digits + new string('0', exponent + 1 - digits.Length);
        return sign + digits[..(exponent + 1)] + "." + digits[(exponent + 1)..];
    }

    // PHP 8 numeric strings: optional leading whitespace, a sign, digits with an optional fraction and exponent,
    // optional trailing whitespace.
    private static bool TryParsePhpNumeric(string text, out double value)
    {
        value = 0;
        var trimmed = text.Trim(' ', '\t', '\n', '\r', '\v', '\f');
        if (trimmed.Length == 0)
            return false;
        var i = 0;
        if (trimmed[i] is '+' or '-')
            i++;
        var digits = 0;
        while (i < trimmed.Length && char.IsAsciiDigit(trimmed[i])) { i++; digits++; }
        if (i < trimmed.Length && trimmed[i] == '.')
        {
            i++;
            while (i < trimmed.Length && char.IsAsciiDigit(trimmed[i])) { i++; digits++; }
        }
        if (digits == 0)
            return false;
        if (i < trimmed.Length && trimmed[i] is 'e' or 'E')
        {
            var j = i + 1;
            if (j < trimmed.Length && trimmed[j] is '+' or '-')
                j++;
            var expDigits = 0;
            while (j < trimmed.Length && char.IsAsciiDigit(trimmed[j])) { j++; expDigits++; }
            if (expDigits > 0)
                i = j;
        }
        return i == trimmed.Length && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    // PHP trim(): " \t\n\r\0\x0B".
    private static string TrimPhp(string value) => value.Trim(' ', '\t', '\n', '\r', '\0', '\v');

    /// <summary>
    /// The index of the plural form for <paramref name="number"/> in <paramref name="locale"/>: Laravel's
    /// <c>getPluralIndex</c>, rules derived from the Zend Framework. An unknown locale has one form (index 0).
    /// </summary>
    public virtual int GetPluralIndex(string locale, double number)
    {
        switch (locale)
        {
            case "az" or "az_AZ" or "bo" or "bo_CN" or "bo_IN" or "dz" or "dz_BT" or "id" or "id_ID" or "ja" or "ja_JP" or "jv" or "ka" or "ka_GE" or "km" or "km_KH" or "kn" or "kn_IN" or "ko" or "ko_KR" or "ms" or "ms_MY" or "th" or "th_TH" or "tr" or "tr_CY" or "tr_TR" or "vi" or "vi_VN" or "zh" or "zh_CN" or "zh_HK" or "zh_SG" or "zh_TW":
                return 0;
            case "af" or "af_ZA" or "bn" or "bn_BD" or "bn_IN" or "bg" or "bg_BG" or "ca" or "ca_AD" or "ca_ES" or "ca_FR" or "ca_IT" or "da" or "da_DK" or "de" or "de_AT" or "de_BE" or "de_CH" or "de_DE" or "de_LI" or "de_LU" or "el" or "el_CY" or "el_GR" or "en" or "en_AG" or "en_AU" or "en_BW" or "en_CA" or "en_DK" or "en_GB" or "en_HK" or "en_IE" or "en_IN" or "en_NG" or "en_NZ" or "en_PH" or "en_SG" or "en_US" or "en_ZA" or "en_ZM" or "en_ZW" or "eo" or "eo_US" or "es" or "es_AR" or "es_BO" or "es_CL" or "es_CO" or "es_CR" or "es_CU" or "es_DO" or "es_EC" or "es_ES" or "es_GT" or "es_HN" or "es_MX" or "es_NI" or "es_PA" or "es_PE" or "es_PR" or "es_PY" or "es_SV" or "es_US" or "es_UY" or "es_VE" or "et" or "et_EE" or "eu" or "eu_ES" or "eu_FR" or "fa" or "fa_IR" or "fi" or "fi_FI" or "fo" or "fo_FO" or "fur" or "fur_IT" or "fy" or "fy_DE" or "fy_NL" or "gl" or "gl_ES" or "gu" or "gu_IN" or "ha" or "ha_NG" or "he" or "he_IL" or "hu" or "hu_HU" or "is" or "is_IS" or "it" or "it_CH" or "it_IT" or "ku" or "ku_TR" or "lb" or "lb_LU" or "ml" or "ml_IN" or "mn" or "mn_MN" or "mr" or "mr_IN" or "nah" or "nb" or "nb_NO" or "ne" or "ne_NP" or "nl" or "nl_AW" or "nl_BE" or "nl_NL" or "nn" or "nn_NO" or "no" or "om" or "om_ET" or "om_KE" or "or" or "or_IN" or "pa" or "pa_IN" or "pa_PK" or "pap" or "pap_AN" or "pap_AW" or "pap_CW" or "ps" or "ps_AF" or "pt" or "pt_BR" or "pt_PT" or "so" or "so_DJ" or "so_ET" or "so_KE" or "so_SO" or "sq" or "sq_AL" or "sq_MK" or "sv" or "sv_FI" or "sv_SE" or "sw" or "sw_KE" or "sw_TZ" or "ta" or "ta_IN" or "ta_LK" or "te" or "te_IN" or "tk" or "tk_TM" or "ur" or "ur_IN" or "ur_PK" or "zu" or "zu_ZA":
                return (number == 1) ? 0 : 1;
            case "am" or "am_ET" or "bh" or "fil" or "fil_PH" or "fr" or "fr_BE" or "fr_CA" or "fr_CH" or "fr_FR" or "fr_LU" or "gun" or "hi" or "hi_IN" or "hy" or "hy_AM" or "ln" or "ln_CD" or "mg" or "mg_MG" or "nso" or "nso_ZA" or "ti" or "ti_ER" or "ti_ET" or "wa" or "wa_BE" or "xbr":
                return ((number == 0) || (number == 1)) ? 0 : 1;
            case "be" or "be_BY" or "bs" or "bs_BA" or "hr" or "hr_HR" or "ru" or "ru_RU" or "ru_UA" or "sr" or "sr_ME" or "sr_RS" or "uk" or "uk_UA":
                return (((long)number % 10 == 1) && ((long)number % 100 != 11)) ? 0 : ((((long)number % 10 >= 2) && ((long)number % 10 <= 4) && (((long)number % 100 < 10) || ((long)number % 100 >= 20))) ? 1 : 2);
            case "cs" or "cs_CZ" or "sk" or "sk_SK":
                return (number == 1) ? 0 : (((number >= 2) && (number <= 4)) ? 1 : 2);
            case "ga" or "ga_IE":
                return (number == 1) ? 0 : ((number == 2) ? 1 : 2);
            case "lt" or "lt_LT":
                return (((long)number % 10 == 1) && ((long)number % 100 != 11)) ? 0 : ((((long)number % 10 >= 2) && (((long)number % 100 < 10) || ((long)number % 100 >= 20))) ? 1 : 2);
            case "sl" or "sl_SI":
                return ((long)number % 100 == 1) ? 0 : (((long)number % 100 == 2) ? 1 : ((((long)number % 100 == 3) || ((long)number % 100 == 4)) ? 2 : 3));
            case "mk" or "mk_MK":
                return ((long)number % 10 == 1) ? 0 : 1;
            case "mt" or "mt_MT":
                return (number == 1) ? 0 : (((number == 0) || (((long)number % 100 > 1) && ((long)number % 100 < 11))) ? 1 : ((((long)number % 100 > 10) && ((long)number % 100 < 20)) ? 2 : 3));
            case "lv" or "lv_LV":
                return (number == 0) ? 0 : ((((long)number % 10 == 1) && ((long)number % 100 != 11)) ? 1 : 2);
            case "pl" or "pl_PL":
                return (number == 1) ? 0 : ((((long)number % 10 >= 2) && ((long)number % 10 <= 4) && (((long)number % 100 < 12) || ((long)number % 100 > 14))) ? 1 : 2);
            case "cy" or "cy_GB":
                return (number == 1) ? 0 : ((number == 2) ? 1 : (((number == 8) || (number == 11)) ? 2 : 3));
            case "ro" or "ro_RO":
                return (number == 1) ? 0 : (((number == 0) || (((long)number % 100 > 0) && ((long)number % 100 < 20))) ? 1 : 2);
            case "ar" or "ar_AE" or "ar_BH" or "ar_DZ" or "ar_EG" or "ar_IN" or "ar_IQ" or "ar_JO" or "ar_KW" or "ar_LB" or "ar_LY" or "ar_MA" or "ar_OM" or "ar_QA" or "ar_SA" or "ar_SD" or "ar_SS" or "ar_SY" or "ar_TN" or "ar_YE":
                return (number == 0) ? 0 : ((number == 1) ? 1 : ((number == 2) ? 2 : ((((long)number % 100 >= 3) && ((long)number % 100 <= 10)) ? 3 : ((((long)number % 100 >= 11) && ((long)number % 100 <= 99)) ? 4 : 5))));
            default:
                return 0;
        }
    }
}
