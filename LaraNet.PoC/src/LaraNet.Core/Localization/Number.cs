using System.Globalization;
using System.Text;

namespace LaraNet.Core.Localization;

/// <summary>
/// Laravel's <c>Illuminate\Support\Number</c> helpers, formatted with .NET's culture data (ICU) instead of PHP's
/// <c>intl</c>. Each takes a locale; Laravel's process-wide <c>Number::useLocale</c> and <c>useCurrency</c> are left
/// out, because a request's locale lives on the request: use <c>request.Lang().Number</c> or <c>lang.Number</c> in a
/// view, which pass the request's locale.
/// </summary>
/// <remarks>
/// Without ICU (<c>InvariantGlobalization</c>), or for a locale .NET does not know, the invariant culture is used: the
/// numbers keep the English separators.
/// </remarks>
public static class Number
{
    // ICU separates a symbol from the number with a no-break space; .NET's patterns write a plain space.
    private const string Nbsp = "\u00A0";

    private static readonly string[] FileSizeUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB", "ZB", "YB"];

    /// <summary>
    /// <c>Number::format</c>: grouped digits with up to three decimals, or exactly <paramref name="precision"/>
    /// decimals, or up to <paramref name="maxPrecision"/>.
    /// </summary>
    public static string Format(double number, int? precision = null, int? maxPrecision = null, string locale = "en")
        => TryDecimal(number, out var exact)
            ? Format(exact, precision, maxPrecision, locale, double.IsNegative(number))
            : number.ToString(Pattern(precision, maxPrecision), Culture(locale));

    /// <inheritdoc cref="Format(double, int?, int?, string)"/>
    public static string Format(long number, int? precision = null, int? maxPrecision = null, string locale = "en")
        => number.ToString(Pattern(precision, maxPrecision), Culture(locale));

    /// <inheritdoc cref="Format(double, int?, int?, string)"/>
    public static string Format(decimal number, int? precision = null, int? maxPrecision = null, string locale = "en")
        => Format(number, precision, maxPrecision, locale, number < 0);

    // ICU keeps the sign of a negative number that rounds to zero (and of -0.0): format(-0.4, 0) is "-0".
    private static string Format(decimal number, int? precision, int? maxPrecision, string locale, bool negative)
    {
        var culture = Culture(locale);
        var rounded = HalfEven(number, maxPrecision ?? precision ?? 3);
        var text = rounded.ToString(Pattern(precision, maxPrecision), culture);
        return negative && rounded == 0 ? culture.NumberFormat.NegativeSign + text : text;
    }

    /// <summary>
    /// ICU's NumberFormatter, which Laravel uses, rounds half to even on the number's shortest decimal form:
    /// <c>Number::currency(5.325)</c> is "$5.32". .NET rounds a midpoint away from zero, so round first.
    /// </summary>
    internal static decimal HalfEven(decimal number, int digits)
        => Math.Round(number, Math.Clamp(digits, 0, 28), MidpointRounding.ToEven);

    // ICU rounds the double's shortest round-trip decimal form (double-conversion), not its binary value and not a
    // 15-digit approximation: 0.0012345000000000001 rounds up where 0.0012345 would round to even.
    private static bool TryDecimal(double number, out decimal value)
    {
        if (double.IsFinite(number) && Math.Abs(number) < 7.9e27)
            return decimal.TryParse(number.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        value = default;
        return false;
    }

    private static string Pattern(int? precision, int? maxPrecision)
    {
        if (maxPrecision is { } max)
            return max <= 0 ? "#,##0" : "#,##0." + new string('#', max);
        if (precision is { } exact)
            return exact <= 0 ? "#,##0" : "#,##0." + new string('0', exact);
        return "#,##0.###";
    }

    /// <summary><c>Number::parse</c>: a number written in <paramref name="locale"/>, or null (Laravel returns false).</summary>
    public static double? Parse(string text, string locale = "en")
        => double.TryParse(text, NumberStyles.Number, Culture(locale), out var value) ? value : null;

    /// <summary><c>Number::parseInt</c>.</summary>
    public static int? ParseInt(string text, string locale = "en")
        => Parse(text, locale) is { } value && value is >= int.MinValue and <= int.MaxValue ? (int)value : null;

    /// <summary><c>Number::parseFloat</c>.</summary>
    public static double? ParseFloat(string text, string locale = "en") => Parse(text, locale);

    /// <summary><c>Number::percentage</c>: <c>percentage(10)</c> is "10%".</summary>
    public static string Percentage(double number, int precision = 0, int? maxPrecision = null, string locale = "en")
    {
        var culture = Culture(locale);
        var pattern = Pattern(maxPrecision is null ? precision : null, maxPrecision);
        // Laravel formats $number / 100 with ICU's PERCENT style, which rounds the shortest form of that double half
        // to even: percentage(2.5) is "2%", percentage(0.12345, 4) is "0.1235%" (0.12345 / 100 is
        // 0.0012345000000000001). .NET would round the number itself half away from zero.
        var digits = TryDecimal(Math.Abs(number) / 100, out var fraction)
            ? HalfEven(fraction * 100, maxPrecision ?? precision).ToString(pattern, culture)
            : Math.Abs(number).ToString(pattern, culture);
        var info = culture.NumberFormat;
        var symbol = info.PercentSymbol;
        // ICU keeps the sign of a negative number that rounds to zero: percentage(-0.001) is "-0%".
        if (number < 0 || double.IsNegative(number))
        {
            return info.PercentNegativePattern switch
            {
                0 => info.NegativeSign + digits + Nbsp + symbol,
                1 => info.NegativeSign + digits + symbol,
                2 => info.NegativeSign + symbol + digits,
                3 => symbol + info.NegativeSign + digits,
                4 => symbol + digits + info.NegativeSign,
                5 => digits + info.NegativeSign + symbol,
                6 => digits + symbol + info.NegativeSign,
                7 => info.NegativeSign + symbol + Nbsp + digits,
                8 => digits + Nbsp + symbol + info.NegativeSign,
                9 => symbol + Nbsp + digits + info.NegativeSign,
                10 => symbol + Nbsp + info.NegativeSign + digits,
                _ => info.NegativeSign + digits + Nbsp + symbol,
            };
        }
        return info.PercentPositivePattern switch
        {
            0 => digits + Nbsp + symbol,
            2 => symbol + digits,
            3 => symbol + Nbsp + digits,
            _ => digits + symbol,
        };
    }

    /// <summary>
    /// <c>Number::currency</c>: <paramref name="number"/> in <paramref name="currency"/> (an ISO 4217 code), placed
    /// and separated as <paramref name="locale"/> writes money.
    /// </summary>
    public static string Currency(double number, string currency = "USD", string locale = "en", int? precision = null)
        => TryDecimal(number, out var exact)
            ? Currency(exact, currency, locale, precision, double.IsNegative(number))
            : IcuSpaces(number.ToString("C", CurrencyFormat(currency, locale, precision)));

    /// <inheritdoc cref="Currency(double, string, string, int?)"/>
    public static string Currency(long number, string currency = "USD", string locale = "en", int? precision = null)
        => IcuSpaces(((decimal)number).ToString("C", CurrencyFormat(currency, locale, precision)));

    /// <inheritdoc cref="Currency(double, string, string, int?)"/>
    public static string Currency(decimal number, string currency = "USD", string locale = "en", int? precision = null)
        => Currency(number, currency, locale, precision, number < 0);

    private static string Currency(decimal number, string currency, string locale, int? precision, bool negative)
    {
        var format = CurrencyFormat(currency, locale, precision);
        var rounded = HalfEven(number, format.CurrencyDecimalDigits);
        if (!negative || rounded != 0)
            return IcuSpaces(rounded.ToString("C", format));
        // ICU keeps the sign of a negative amount that rounds to zero (currency(-0.004) is "-$0.00"); .NET drops it.
        // Write -1 in the locale's negative pattern, then put the zero amount in place of the one.
        var digits = (NumberFormatInfo)format.Clone();
        digits.NumberDecimalDigits = format.CurrencyDecimalDigits;
        digits.NumberDecimalSeparator = format.CurrencyDecimalSeparator;
        digits.NumberGroupSeparator = format.CurrencyGroupSeparator;
        var one = 1m.ToString("N", digits);
        var negativeOne = (-1m).ToString("C", format);
        var at = negativeOne.IndexOf(one, StringComparison.Ordinal);
        return IcuSpaces(negativeOne[..at] + 0m.ToString("N", digits) + negativeOne[(at + one.Length)..]);
    }

    // A plain space in .NET's currency pattern is ICU's no-break space; digits and separators hold no plain space.
    private static string IcuSpaces(string text) => text.Replace(' ', '\u00A0');

    private static NumberFormatInfo CurrencyFormat(string currency, string locale, int? precision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        var culture = SpecificCulture(locale);
        var info = (NumberFormatInfo)culture.NumberFormat.Clone();
        info.CurrencySymbol = SpacedSymbol(CurrencySymbol(currency.ToUpperInvariant(), culture), info);
        // ICU uses the currency's own number of decimals: none for yen or won.
        info.CurrencyDecimalDigits = precision ?? (currency.ToUpperInvariant() is "JPY" or "KRW" or "VND" or "CLP" or "ISK" ? 0 : 2);
        return info;
    }

    // .NET knows the symbol of a culture's own currency only. For another currency, ICU's symbol for the locale's
    // language (as PHP's intl writes it: US$ in Portuguese, $US in French, the ISO code in Spanish), else a common
    // symbol, else the code. Generated from PHP 8.5 intl (ICU 73.2) by conformance/m14-laravel/currency-symbols.php.
    private static readonly Dictionary<string, Dictionary<string, string>> LanguageSymbols = BuildLanguageSymbols(new()
    {
        ["en"] = "USD=$;EUR=€;GBP=£;JPY=¥;BRL=R$;CHF=CHF;CAD=CA$;AUD=A$;CNY=CN¥;INR=₹;KRW=₩;MXN=MX$;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
        ["pt"] = "USD=US$;EUR=€;GBP=£;JPY=JP¥;BRL=R$;CHF=CHF;CAD=CA$;AUD=AU$;CNY=CN¥;INR=₹;KRW=₩;MXN=MX$;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
        ["es"] = "USD=US$;EUR=€;GBP=GBP;JPY=JPY;BRL=BRL;CHF=CHF;CAD=CAD;AUD=AUD;CNY=CNY;INR=INR;KRW=KRW;MXN=MXN;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
        ["fr"] = "USD=$US;EUR=€;GBP=£GB;JPY=JPY;BRL=R$;CHF=CHF;CAD=$CA;AUD=$AU;CNY=CNY;INR=₹;KRW=₩;MXN=$MX;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
        ["de"] = "USD=$;EUR=€;GBP=£;JPY=¥;BRL=R$;CHF=CHF;CAD=CA$;AUD=AU$;CNY=CN¥;INR=₹;KRW=₩;MXN=MX$;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
        ["it"] = "USD=USD;EUR=€;GBP=£;JPY=JPY;BRL=BRL;CHF=CHF;CAD=CA$;AUD=A$;CNY=CN¥;INR=INR;KRW=KRW;MXN=MXN;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
        ["nl"] = "USD=US$;EUR=€;GBP=£;JPY=JP¥;BRL=R$;CHF=CHF;CAD=C$;AUD=AU$;CNY=CN¥;INR=₹;KRW=₩;MXN=MX$;SEK=SEK;NOK=NOK;DKK=DKK;PLN=PLN",
    });

    private static Dictionary<string, Dictionary<string, string>> BuildLanguageSymbols(Dictionary<string, string> source)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (language, pairs) in source)
        {
            var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in pairs.Split(';'))
            {
                var eq = pair.IndexOf('=');
                symbols[pair[..eq]] = pair[(eq + 1)..];
            }
            result[language] = symbols;
        }
        return result;
    }

    private static string CurrencySymbol(string code, CultureInfo culture)
    {
        try
        {
            if (!culture.IsNeutralCulture && culture.Name.Length > 0 && new RegionInfo(culture.Name).ISOCurrencySymbol == code)
                return culture.NumberFormat.CurrencySymbol;
        }
        catch (ArgumentException)
        {
        }
        if (LanguageSymbols.TryGetValue(culture.TwoLetterISOLanguageName, out var symbols) && symbols.TryGetValue(code, out var symbol))
            return symbol;
        return code switch
        {
            "USD" => "$",
            "EUR" => "€",
            "GBP" => "£",
            "JPY" => "¥",
            "BRL" => "R$",
            "INR" => "₹",
            "CNY" => "CN¥",
            "KRW" => "₩",
            "CAD" => "CA$",
            "AUD" => "A$",
            _ => code,
        };
    }

    // ICU's currency spacing: a symbol that ends (or starts) with a letter next to the digits gets a no-break space,
    // so en writes "CHF 12.50" where "$12.50" has none.
    private static string SpacedSymbol(string symbol, NumberFormatInfo info)
    {
        if (symbol.Length == 0)
            return symbol;
        return info.CurrencyPositivePattern switch
        {
            0 when char.IsLetter(symbol[^1]) => symbol + "\u00A0",
            1 when char.IsLetter(symbol[0]) => "\u00A0" + symbol,
            _ => symbol,
        };
    }

    /// <summary><c>Number::fileSize</c>: <c>fileSize(1024)</c> is "1 KB". The units are not translated, as in Laravel.</summary>
    public static string FileSize(double bytes, int precision = 0, int? maxPrecision = null, string locale = "en")
    {
        var i = 0;
        for (; Math.Abs(bytes) / 1024 > 0.9 && i < FileSizeUnits.Length - 1; i++)
            bytes /= 1024;
        return Format(bytes, precision, maxPrecision, locale) + " " + FileSizeUnits[i];
    }

    /// <summary><c>Number::forHumans</c>: <c>forHumans(1000)</c> is "1 thousand".</summary>
    public static string ForHumans(double number, int precision = 0, int? maxPrecision = null, string locale = "en")
        => Summarize(number, precision, maxPrecision, locale, abbreviate: false, null);

    /// <summary><c>Number::abbreviate</c>: <c>abbreviate(1000)</c> is "1K".</summary>
    public static string Abbreviate(double number, int precision = 0, int? maxPrecision = null, string locale = "en")
        => Summarize(number, precision, maxPrecision, locale, abbreviate: true, null);

    internal static string Summarize(double number, int precision, int? maxPrecision, string locale, bool abbreviate, Lang? lang)
    {
        if (number == 0)
            return precision > 0 ? Format(0d, precision, maxPrecision, locale) : "0";
        if (number < 0)
            return "-" + Summarize(Math.Abs(number), precision, maxPrecision, locale, abbreviate, lang);
        if (number >= 1e15)
            return Summarize(number / 1e15, precision, maxPrecision, locale, abbreviate, lang) + Unit(15, abbreviate, lang, number / 1e15);

        var numberExponent = Math.Floor(Math.Log10(number));
        var displayExponent = (int)(numberExponent - (numberExponent % 3));
        number /= Math.Pow(10, displayExponent);
        return (Format(number, precision, maxPrecision, locale) + Unit(displayExponent, abbreviate, lang, number)).Trim();
    }

    // Laravel's units are English. With a translator they come from laranet::numbers (pluralized for the number), whose
    // English lines give Laravel's text.
    private static string Unit(int exponent, bool abbreviate, Lang? lang, double number)
    {
        var name = exponent switch
        {
            3 => "thousand",
            6 => "million",
            9 => "billion",
            12 => "trillion",
            15 => "quadrillion",
            _ => null,
        };
        if (name is null)
            return string.Empty;
        if (lang is { } l)
        {
            var key = "laranet::numbers." + (abbreviate ? "short." : string.Empty) + name;
            if (l.Has(key))
                return (abbreviate ? string.Empty : " ") + l.Choice(key, number);
        }
        return abbreviate
            ? exponent switch { 3 => "K", 6 => "M", 9 => "B", 12 => "T", _ => "Q" }
            : " " + name;
    }

    /// <summary>
    /// <c>Number::ordinal</c>: "1st", "2nd" in English, "1º" in Portuguese, "1.º" in Spanish, "1er" in French, "1e" in
    /// Dutch, "1." in German. .NET has no ordinal rules, so other locales get the formatted number.
    /// </summary>
    public static string Ordinal(long number, string locale = "en")
    {
        var language = Language(locale);
        if (language == "en")
        {
            var mod100 = Math.Abs(number) % 100;
            var suffix = mod100 is 11 or 12 or 13 ? "th" : (Math.Abs(number) % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
            return number.ToString(CultureInfo.InvariantCulture) + suffix;
        }
        if (language is "pt" or "it" or "gl")
            return number.ToString(CultureInfo.InvariantCulture) + "º";
        if (language == "es")
            return number.ToString(CultureInfo.InvariantCulture) + ".º";
        if (language == "nl")
            return number.ToString(CultureInfo.InvariantCulture) + "e";
        if (language == "fr")
            return number.ToString(CultureInfo.InvariantCulture) + (number == 1 ? "er" : "e");
        if (language is "de" or "da" or "nb" or "no" or "fi" or "cs" or "sk" or "pl" or "hr" or "sl" or "et" or "lv" or "tr")
            return number.ToString(CultureInfo.InvariantCulture) + ".";
        return Format(number, locale: locale);
    }

    /// <summary>
    /// <c>Number::spell</c> in English ("ten", "one point two"). .NET has no spell-out rules for other languages, so
    /// they get the formatted number. <paramref name="after"/> and <paramref name="until"/> work as in Laravel.
    /// </summary>
    public static string Spell(double number, string locale = "en", int? after = null, int? until = null)
    {
        if ((after is { } a && number <= a) || (until is { } u && number >= u) || Language(locale) != "en" || double.IsNaN(number) || double.IsInfinity(number))
            return Format(number, locale: locale);
        return EnglishWords.Spell(number);
    }

    /// <summary><c>Number::spellOrdinal</c> in English ("first"); other languages get <see cref="Ordinal"/>.</summary>
    public static string SpellOrdinal(long number, string locale = "en")
        => Language(locale) == "en" ? EnglishWords.SpellOrdinal(number) : Ordinal(number, locale);

    /// <summary>The culture of a Laravel locale (<c>pt_BR</c> or <c>pt-BR</c>), or the invariant culture.</summary>
    public static CultureInfo Culture(string locale)
    {
        if (string.IsNullOrEmpty(locale))
            return CultureInfo.InvariantCulture;
        try
        {
            return CultureInfo.GetCultureInfo(locale.Replace('_', '-'), predefinedOnly: true);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    // Money needs a region: "pt" writes reais as pt-BR does, "en" dollars as en-US.
    private static CultureInfo SpecificCulture(string locale)
    {
        var culture = Culture(locale);
        if (!culture.IsNeutralCulture)
            return culture;
        try
        {
            return CultureInfo.CreateSpecificCulture(culture.Name);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private static string Language(string locale)
    {
        var end = locale.IndexOfAny(['_', '-']);
        return (end < 0 ? locale : locale[..end]).ToLowerInvariant();
    }

    private static class EnglishWords
    {
        private static readonly string[] Ones = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
            "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
        private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];
        private static readonly (long Value, string Name)[] Scales = [(1_000_000_000_000_000_000, "quintillion"), (1_000_000_000_000_000, "quadrillion"),
            (1_000_000_000_000, "trillion"), (1_000_000_000, "billion"), (1_000_000, "million"), (1_000, "thousand")];

        public static string Spell(double number)
        {
            var negative = number < 0;
            var text = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture);
            if (text.Contains('E'))
                return Format(number, null, null, "en");
            var point = text.IndexOf('.');
            var whole = long.Parse(point < 0 ? text : text[..point], CultureInfo.InvariantCulture);
            var words = new StringBuilder(negative ? "minus " : string.Empty).Append(Integer(whole));
            if (point >= 0)
            {
                words.Append(" point");
                foreach (var digit in text[(point + 1)..])
                    words.Append(' ').Append(Ones[digit - '0']);
            }
            return words.ToString();
        }

        // ICU's English spell-out: "one hundred twenty-three", "ten thousand".
        private static string Integer(long number)
        {
            if (number < 20)
                return Ones[number];
            if (number < 100)
                return Tens[number / 10] + (number % 10 == 0 ? string.Empty : "-" + Ones[number % 10]);
            if (number < 1000)
                return Ones[number / 100] + " hundred" + (number % 100 == 0 ? string.Empty : " " + Integer(number % 100));
            foreach (var (value, name) in Scales)
            {
                if (number >= value)
                    return Integer(number / value) + " " + name + (number % value == 0 ? string.Empty : " " + Integer(number % value));
            }
            return number.ToString(CultureInfo.InvariantCulture);
        }

        public static string SpellOrdinal(long number)
        {
            var words = (number < 0 ? "minus " : string.Empty) + Integer(Math.Abs(number));
            var last = words.LastIndexOfAny([' ', '-']) + 1;
            var tail = words[last..];
            var ordinal = tail switch
            {
                "one" => "first",
                "two" => "second",
                "three" => "third",
                "five" => "fifth",
                "eight" => "eighth",
                "nine" => "ninth",
                "twelve" => "twelfth",
                _ when tail.EndsWith('y') => tail[..^1] + "ieth",
                _ => tail + "th",
            };
            return words[..last] + ordinal;
        }
    }
}

/// <summary>Laravel's <c>Number</c> helpers in one locale: <c>request.Lang().Number</c>, or <c>lang.Number</c> in a view.</summary>
public readonly struct LocalizedNumber
{
    private readonly string? _locale;
    private readonly string? _currency;
    private readonly Lang? _lang;

    internal LocalizedNumber(string locale, string currency, Lang? lang = null)
    {
        _locale = locale;
        _currency = currency;
        _lang = lang;
    }

    /// <summary>The locale.</summary>
    public string Locale => _locale ?? "en";

    /// <inheritdoc cref="Number.Format(double, int?, int?, string)"/>
    public string Format(double number, int? precision = null, int? maxPrecision = null) => Number.Format(number, precision, maxPrecision, Locale);

    /// <inheritdoc cref="Number.Format(long, int?, int?, string)"/>
    public string Format(long number, int? precision = null, int? maxPrecision = null) => Number.Format(number, precision, maxPrecision, Locale);

    /// <inheritdoc cref="Number.Format(decimal, int?, int?, string)"/>
    public string Format(decimal number, int? precision = null, int? maxPrecision = null) => Number.Format(number, precision, maxPrecision, Locale);

    /// <inheritdoc cref="Number.Percentage"/>
    public string Percentage(double number, int precision = 0, int? maxPrecision = null) => Number.Percentage(number, precision, maxPrecision, Locale);

    /// <summary><c>Number::currency</c> in the application's currency (<see cref="TranslatorOptions.Currency"/>) or <paramref name="currency"/>.</summary>
    public string Currency(decimal number, string? currency = null, int? precision = null) => Number.Currency(number, currency ?? _currency ?? "USD", Locale, precision);

    /// <inheritdoc cref="Currency(decimal, string?, int?)"/>
    public string Currency(long number, string? currency = null, int? precision = null) => Number.Currency(number, currency ?? _currency ?? "USD", Locale, precision);

    /// <inheritdoc cref="Currency(decimal, string?, int?)"/>
    public string Currency(double number, string? currency = null, int? precision = null) => Number.Currency(number, currency ?? _currency ?? "USD", Locale, precision);

    /// <inheritdoc cref="Number.FileSize"/>
    public string FileSize(double bytes, int precision = 0, int? maxPrecision = null) => Number.FileSize(bytes, precision, maxPrecision, Locale);

    /// <summary><c>Number::forHumans</c>, with the units from <c>laranet::numbers</c> (English: " thousand", ...).</summary>
    public string ForHumans(double number, int precision = 0, int? maxPrecision = null) => Number.Summarize(number, precision, maxPrecision, Locale, abbreviate: false, _lang);

    /// <summary><c>Number::abbreviate</c>, with the units from <c>laranet::numbers.short</c> (English: "K", ...).</summary>
    public string Abbreviate(double number, int precision = 0, int? maxPrecision = null) => Number.Summarize(number, precision, maxPrecision, Locale, abbreviate: true, _lang);

    /// <inheritdoc cref="Number.Ordinal"/>
    public string Ordinal(long number) => Number.Ordinal(number, Locale);

    /// <inheritdoc cref="Number.Spell"/>
    public string Spell(double number, int? after = null, int? until = null) => Number.Spell(number, Locale, after, until);
}
