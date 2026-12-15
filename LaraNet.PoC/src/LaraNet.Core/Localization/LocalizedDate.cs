using System.Globalization;
using System.Text;

namespace LaraNet.Core.Localization;

/// <summary>
/// A date formatted in one locale, as Laravel does with Carbon: <see cref="TranslatedFormat"/> (Carbon's
/// <c>translatedFormat</c>, PHP's <c>date()</c> format characters with translated month and day names) and
/// <see cref="DiffForHumans"/> ("2 hours ago", "há 2 horas"). Get it with <c>request.Lang().Date(value)</c>, or
/// <c>lang.Date(value)</c> in a view.
/// </summary>
/// <remarks>
/// Month and day names come from .NET's culture data (ICU), with the trailing period of an abbreviation removed
/// (ICU writes <c>dez.</c>, Carbon <c>dez</c>). The relative-time words come from the <c>laranet::dates</c> lines,
/// which LaraNet ships in English and Portuguese; add <c>lang/vendor/laranet/{locale}/dates.json</c> for another
/// locale. The date's own offset is used; convert it first to show another time zone.
/// </remarks>
public readonly struct LocalizedDate
{
    private readonly Lang _lang;
    private readonly TimeProvider? _time;

    internal LocalizedDate(DateTimeOffset value, Lang lang, TimeProvider time)
    {
        Value = value;
        _lang = lang;
        _time = time;
    }

    /// <summary>The date.</summary>
    public DateTimeOffset Value { get; }

    /// <summary>The locale.</summary>
    public string Locale => _lang.Locale;

    /// <summary>The date with a .NET format string in this locale's culture: <c>Format("D")</c>.</summary>
    public string Format(string format) => Value.ToString(format, Number.Culture(Locale));

    /// <summary>
    /// Carbon's <c>translatedFormat</c>: PHP <c>date()</c> format characters, with <c>D</c>, <c>l</c>, <c>F</c> and
    /// <c>M</c> translated. <c>TranslatedFormat("l, j F Y")</c> is "Tuesday, 15 December 2026" in English and
    /// "terça-feira, 15 dezembro 2026" in Portuguese. A backslash escapes the next character.
    /// </summary>
    public string TranslatedFormat(string format)
    {
        ArgumentNullException.ThrowIfNull(format);
        var culture = Number.Culture(Locale);
        var names = culture.DateTimeFormat;
        var v = Value;
        var builder = new StringBuilder(format.Length * 2);
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            switch (c)
            {
                case '\\':
                    if (i + 1 < format.Length)
                        builder.Append(format[++i]);
                    break;
                case 'd': builder.Append(v.Day.ToString("00", CultureInfo.InvariantCulture)); break;
                case 'D': builder.Append(Trim(names.GetAbbreviatedDayName(v.DayOfWeek))); break;
                case 'j': builder.Append(v.Day.ToString(CultureInfo.InvariantCulture)); break;
                case 'l': builder.Append(names.GetDayName(v.DayOfWeek)); break;
                case 'N': builder.Append(v.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)v.DayOfWeek); break;
                case 'S': builder.Append(OrdinalSuffix(v.Day)); break;
                case 'w': builder.Append((int)v.DayOfWeek); break;
                case 'z': builder.Append(v.DayOfYear - 1); break;
                case 'W': builder.Append(ISOWeek.GetWeekOfYear(v.DateTime).ToString("00", CultureInfo.InvariantCulture)); break;
                case 'F': builder.Append(names.GetMonthName(v.Month)); break;
                case 'm': builder.Append(v.Month.ToString("00", CultureInfo.InvariantCulture)); break;
                case 'M': builder.Append(Trim(names.GetAbbreviatedMonthName(v.Month))); break;
                case 'n': builder.Append(v.Month); break;
                case 't': builder.Append(DateTime.DaysInMonth(v.Year, v.Month)); break;
                case 'L': builder.Append(DateTime.IsLeapYear(v.Year) ? '1' : '0'); break;
                case 'o': builder.Append(ISOWeek.GetYear(v.DateTime)); break;
                case 'Y': builder.Append(v.Year.ToString("0000", CultureInfo.InvariantCulture)); break;
                case 'y': builder.Append((v.Year % 100).ToString("00", CultureInfo.InvariantCulture)); break;
                case 'a': builder.Append(Meridiem(names, v.Hour).ToLowerInvariant()); break;
                case 'A': builder.Append(Meridiem(names, v.Hour).ToUpperInvariant()); break;
                case 'g': builder.Append(v.Hour % 12 == 0 ? 12 : v.Hour % 12); break;
                case 'G': builder.Append(v.Hour); break;
                case 'h': builder.Append((v.Hour % 12 == 0 ? 12 : v.Hour % 12).ToString("00", CultureInfo.InvariantCulture)); break;
                case 'H': builder.Append(v.Hour.ToString("00", CultureInfo.InvariantCulture)); break;
                case 'i': builder.Append(v.Minute.ToString("00", CultureInfo.InvariantCulture)); break;
                case 's': builder.Append(v.Second.ToString("00", CultureInfo.InvariantCulture)); break;
                case 'u': builder.Append((v.Ticks % TimeSpan.TicksPerSecond / 10).ToString("000000", CultureInfo.InvariantCulture)); break;
                case 'v': builder.Append(v.Millisecond.ToString("000", CultureInfo.InvariantCulture)); break;
                case 'e':
                case 'T':
                case 'P': builder.Append(Offset(v.Offset, colon: true)); break;
                case 'O': builder.Append(Offset(v.Offset, colon: false)); break;
                case 'p': builder.Append(v.Offset == TimeSpan.Zero ? "Z" : Offset(v.Offset, colon: true)); break;
                case 'Z': builder.Append((int)v.Offset.TotalSeconds); break;
                case 'I': builder.Append('0'); break;
                case 'c': builder.Append(v.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)).Append(Offset(v.Offset, colon: true)); break;
                case 'r': builder.Append(v.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture)).Append(Offset(v.Offset, colon: false)); break;
                case 'U': builder.Append(v.ToUnixTimeSeconds()); break;
                default: builder.Append(c); break;
            }
        }
        return builder.ToString();
    }

    private static string Trim(string name) => name.EndsWith('.') ? name[..^1] : name;

    private static string Meridiem(DateTimeFormatInfo names, int hour)
    {
        var designator = hour < 12 ? names.AMDesignator : names.PMDesignator;
        return designator.Length > 0 ? designator : hour < 12 ? "AM" : "PM";
    }

    private string OrdinalSuffix(int day)
    {
        var ordinal = Number.Ordinal(day, Locale);
        var digits = day.ToString(CultureInfo.InvariantCulture);
        return ordinal.StartsWith(digits, StringComparison.Ordinal) ? ordinal[digits.Length..] : string.Empty;
    }

    private static string Offset(TimeSpan offset, bool colon)
    {
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return sign + abs.Hours.ToString("00", CultureInfo.InvariantCulture) + (colon ? ":" : string.Empty) + abs.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Carbon's <c>diffForHumans</c>: the difference from <paramref name="other"/> (or now) in the largest unit,
    /// truncated: "1 hour ago", "in 3 days" style lines from <c>laranet::dates</c> (<c>:time ago</c>,
    /// <c>:time from now</c>; <c>:time before</c> and <c>:time after</c> when comparing with another date).
    /// <paramref name="parts"/> units are shown (Carbon's <c>parts</c> option); <paramref name="shortForm"/> uses the
    /// short units ("1h ago").
    /// </summary>
    public string DiffForHumans(DateTimeOffset? other = null, bool shortForm = false, int parts = 1)
    {
        var relativeToNow = other is null;
        var reference = other ?? (_time ?? TimeProvider.System).GetUtcNow();
        var past = Value <= reference;
        var (start, end) = past ? (Value, reference) : (reference, Value);

        // Calendar difference, as PHP's DateTime::diff computes it.
        var years = end.Year - start.Year;
        if (start.AddYears(years) > end)
            years--;
        var cursor = start.AddYears(years);
        var months = (end.Year - cursor.Year) * 12 + end.Month - cursor.Month;
        if (cursor.AddMonths(months) > end)
            months--;
        cursor = cursor.AddMonths(months);
        var rest = end - cursor;
        var days = rest.Days;
        (string Unit, long Count)[] units =
        [
            ("year", years),
            ("month", months),
            ("week", days / 7),
            ("day", days % 7),
            ("hour", rest.Hours),
            ("minute", rest.Minutes),
            ("second", rest.Seconds),
        ];

        var prefix = shortForm ? "laranet::dates.short." : "laranet::dates.";
        var texts = new List<string>(Math.Max(1, parts));
        foreach (var (unit, count) in units)
        {
            if (count == 0)
                continue;
            texts.Add(_lang.Choice(prefix + unit, count));
            if (texts.Count >= Math.Max(1, parts))
                break;
        }
        if (texts.Count == 0)
            texts.Add(_lang.Choice(prefix + "second", 0L));
        var time = string.Join(" ", texts);
        var syntax = relativeToNow ? (past ? "ago" : "from_now") : (past ? "before" : "after");
        return _lang.Get("laranet::dates." + syntax, ("time", time));
    }
}
