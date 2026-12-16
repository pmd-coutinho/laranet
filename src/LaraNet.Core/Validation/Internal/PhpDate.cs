using System.Globalization;
using System.Text;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// The parts of PHP's date handling Laravel's date rules use: <c>strtotime</c>/<c>Carbon::parse</c> (a documented
/// subset: absolute ISO, American, European and textual dates with times and offsets, <c>@timestamp</c>, the words
/// now/today/tomorrow/yesterday/midnight/noon, and <c>+N unit</c> offsets), <c>date_parse</c> + <c>checkdate</c>,
/// <c>DateTime::createFromFormat</c> and <c>DateTime::format</c>. Dates without an offset are UTC, Laravel's default
/// timezone.
/// </summary>
internal static class PhpDate
{
    private static readonly string[] MonthNames = ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];
    private static readonly string[] DayNames = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    /// <summary>The parsed parts of a date string.</summary>
    private sealed class Parts
    {
        public int? Year, Month, Day, Hour, Minute, Second;
        public int Microsecond;
        public TimeSpan? Offset;
        public long? Timestamp;
        public bool ResetTime;
        public int DayShift;
        public List<(long Amount, string Unit)> Relative { get; } = [];
        public int? Weekday;
        public int WeekdayBehavior; // 0 this/plain, 1 next, -1 last
        public int FirstLastDayOf; // "first day of" 1, "last day of" 2
        public (int Count, int Weekday)? WeekdayOf; // "first monday of" (1, 1), "last friday of" (-1, 5)
    }

    private static readonly string[] Ordinals =
        ["first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth", "eleventh", "twelfth"];

    /// <summary><c>strtotime</c>: null when PHP would return false.</summary>
    public static long? StrToTime(string text, DateTimeOffset now) => Parse(text, now)?.ToUnixTimeSeconds();

    /// <summary><c>Carbon::parse</c> / <c>new DateTime($text)</c>.</summary>
    public static DateTimeOffset? Parse(string text, DateTimeOffset now)
    {
        var parts = Tokenize(text);
        return parts is null ? null : Resolve(parts, now);
    }

    /// <summary>
    /// Laravel's <c>validateDate</c>: <c>strtotime</c> accepts the text and <c>date_parse</c> finds a year, month and day
    /// that form a real date.
    /// </summary>
    public static bool IsValidDate(string text)
    {
        var parts = Tokenize(text);
        if (parts is null)
            return false;
        if (parts.Timestamp is not null)
            return true; // date_parse('@1700000000') reports 1970-01-01 plus seconds
        if (parts.Year is not { } y || parts.Month is not { } m || parts.Day is not { } d)
            return false;
        return m is >= 1 and <= 12 && y is >= 1 and <= 32767 && d >= 1 && d <= DateTime.DaysInMonth(y, m);
    }

    private static DateTimeOffset? Resolve(Parts p, DateTimeOffset now)
    {
        if (p.Timestamp is { } stamp)
        {
            var result = DateTimeOffset.FromUnixTimeSeconds(stamp);
            return ApplyRelative(result, p);
        }
        var offset = p.Offset ?? TimeSpan.Zero;
        var baseTime = now.ToOffset(offset);
        var year = p.Year ?? baseTime.Year;
        var month = p.Month ?? baseTime.Month;
        var day = p.Day ?? baseTime.Day;
        var dateGiven = p.Year is not null || p.Month is not null || p.Day is not null;
        int hour, minute, second, micro;
        if (p.Hour is not null)
        {
            hour = p.Hour.Value;
            minute = p.Minute ?? 0;
            second = p.Second ?? 0;
            micro = p.Microsecond;
        }
        else if (dateGiven || p.ResetTime)
        {
            hour = minute = second = micro = 0;
        }
        else
        {
            hour = baseTime.Hour;
            minute = baseTime.Minute;
            second = baseTime.Second;
            micro = (int)(baseTime.Ticks % TimeSpan.TicksPerSecond / 10);
        }
        if (year is < 1 or > 9999 || hour > 24 || minute > 59 || second > 60)
            return null;
        try
        {
            // PHP lets the day and month overflow (2024-02-30 is March 1).
            var date = new DateTimeOffset(year, 1, 1, 0, 0, 0, offset)
                .AddMonths(month - 1)
                .AddDays(day - 1)
                .AddHours(hour).AddMinutes(minute).AddSeconds(second)
                .AddTicks(micro * 10L)
                .AddDays(p.DayShift);
            return ApplyRelative(date, p);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset ApplyRelative(DateTimeOffset date, Parts p)
    {
        foreach (var (amount, unit) in p.Relative)
        {
            date = unit switch
            {
                "sec" => date.AddSeconds(amount),
                "min" => date.AddMinutes(amount),
                "hour" => date.AddHours(amount),
                "day" => date.AddDays(amount),
                "week" => date.AddDays(7 * amount),
                "fortnight" => date.AddDays(14 * amount),
                "month" => AddMonthsOverflow(date, amount),
                "year" => AddMonthsOverflow(date, 12 * amount),
                _ => date,
            };
        }
        if (p.FirstLastDayOf != 0)
        {
            var day = p.FirstLastDayOf == 1 ? 1 : DateTime.DaysInMonth(date.Year, date.Month);
            date = new DateTimeOffset(date.Year, date.Month, day, date.Hour, date.Minute, date.Second, date.Offset).AddTicks(date.Ticks % TimeSpan.TicksPerSecond);
        }
        if (p.WeekdayOf is { } of)
        {
            DateTimeOffset target;
            if (of.Count > 0)
            {
                var first = new DateTimeOffset(date.Year, date.Month, 1, 0, 0, 0, date.Offset);
                target = first.AddDays((of.Weekday - (int)first.DayOfWeek + 7) % 7 + 7 * (of.Count - 1));
            }
            else
            {
                var next = new DateTimeOffset(date.Year, date.Month, 1, 0, 0, 0, date.Offset).AddMonths(1);
                var back = ((int)next.DayOfWeek - of.Weekday + 7) % 7;
                target = next.AddDays(-(back == 0 ? 7 : back));
            }
            date = p.Hour is null ? target : target.Add(date.TimeOfDay);
        }
        if (p.Weekday is { } weekday)
        {
            var current = (int)date.DayOfWeek;
            var delta = (weekday - current + 7) % 7;
            if (p.WeekdayBehavior == 1 && delta == 0)
                delta = 7;
            if (p.WeekdayBehavior == -1)
                delta = delta == 0 ? -7 : delta - 7;
            date = date.AddDays(delta);
            if (p.Hour is null)
                date = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, date.Offset);
        }
        return date;
    }

    // PHP's "+1 month": the same day number, overflowing into the next month.
    private static DateTimeOffset AddMonthsOverflow(DateTimeOffset date, long months)
    {
        var first = new DateTimeOffset(date.Year, date.Month, 1, date.Hour, date.Minute, date.Second, date.Offset).AddTicks(date.Ticks % TimeSpan.TicksPerSecond);
        return first.AddMonths((int)months).AddDays(date.Day - 1);
    }

    // ------------------------------------------------------------------------------------------- tokenizer

    private static Parts? Tokenize(string input)
    {
        var text = input.Trim().ToLowerInvariant();
        if (text.Length == 0)
            return null;
        var p = new Parts();
        var i = 0;
        var any = false;
        while (true)
        {
            SkipSeparators(text, ref i);
            if (i >= text.Length)
                break;
            var start = i;
            if (!(TryTimestamp(text, ref i, p) || TryKeyword(text, ref i, p) || TryOfPhrase(text, ref i, p) || TryRelative(text, ref i, p) || TryIsoDate(text, ref i, p) ||
                  TrySlashDate(text, ref i, p) || TryDottedDate(text, ref i, p) || TryTextualDate(text, ref i, p) || TryTime(text, ref i, p) ||
                  TryZone(text, ref i, p) || TryWeekday(text, ref i, p)))
                return null;
            if (i == start)
                return null;
            any = true;
        }
        return any ? p : null;
    }

    private static void SkipSeparators(string text, ref int i)
    {
        while (i < text.Length && (text[i] is ' ' or '\t' or ',' || (text[i] == 't' && i > 0 && char.IsAsciiDigit(text[i - 1]) && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))))
            i++;
    }

    private static bool TryTimestamp(string text, ref int i, Parts p)
    {
        if (text[i] != '@')
            return false;
        var j = i + 1;
        if (j < text.Length && text[j] is '-' or '+')
            j++;
        var digitsStart = j;
        while (j < text.Length && char.IsAsciiDigit(text[j]))
            j++;
        if (j == digitsStart || !long.TryParse(text.AsSpan(i + 1, j - i - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var stamp))
            return false;
        p.Timestamp = stamp;
        i = j;
        return true;
    }

    private static bool TryKeyword(string text, ref int i, Parts p)
    {
        foreach (var (word, shift, reset, hour) in new (string, int, bool, int?)[]
                 {
                     ("now", 0, false, null), ("today", 0, true, null), ("midnight", 0, true, null), ("noon", 0, true, 12),
                     ("tomorrow", 1, true, null), ("yesterday", -1, true, null),
                 })
        {
            if (!MatchWord(text, i, word))
                continue;
            i += word.Length;
            p.DayShift += shift;
            if (reset)
            {
                p.ResetTime = true;
                p.Hour = hour;
                if (hour is not null)
                {
                    p.Minute = 0;
                    p.Second = 0;
                }
            }
            return true;
        }
        return false;
    }

    // "first day of", "last day of", and "<ordinal or last> <weekday> of" (timelib's firstdayof/lastdayof and weekdayof).
    private static bool TryOfPhrase(string text, ref int i, Parts p)
    {
        int count;
        var j = i;
        if (MatchWord(text, j, "last") || MatchWord(text, j, "previous"))
        {
            count = -1;
            j += text[j] == 'l' ? 4 : 8;
        }
        else
        {
            count = 0;
            for (var n = 0; n < Ordinals.Length; n++)
            {
                if (MatchWord(text, j, Ordinals[n]))
                {
                    count = n + 1;
                    j += Ordinals[n].Length;
                    break;
                }
            }
            if (count == 0)
                return false;
        }
        if (j >= text.Length || text[j] != ' ')
            return false;
        while (j < text.Length && text[j] == ' ')
            j++;
        if (MatchWord(text, j, "day") && (count == 1 || count == -1))
        {
            var k = j + 3;
            while (k < text.Length && text[k] == ' ')
                k++;
            if (!MatchWord(text, k, "of"))
                return false;
            p.FirstLastDayOf = count == 1 ? 1 : 2;
            i = k + 2;
            return true;
        }
        for (var d = 0; d < DayNames.Length; d++)
        {
            var length = MatchWord(text, j, DayNames[d]) ? DayNames[d].Length : MatchWord(text, j, DayNames[d][..3]) ? 3 : 0;
            if (length == 0)
                continue;
            var k = j + length;
            while (k < text.Length && text[k] == ' ')
                k++;
            if (!MatchWord(text, k, "of"))
                return false;
            p.WeekdayOf = (count, d);
            i = k + 2;
            return true;
        }
        return false;
    }

    private static bool MatchWord(string text, int i, string word)
        => string.CompareOrdinal(text, i, word, 0, word.Length) == 0 && (i + word.Length == text.Length || !char.IsAsciiLetter(text[i + word.Length]));

    private static readonly (string Name, string Unit)[] Units =
    [
        ("fortnights", "fortnight"), ("fortnight", "fortnight"), ("seconds", "sec"), ("second", "sec"), ("secs", "sec"), ("sec", "sec"),
        ("minutes", "min"), ("minute", "min"), ("mins", "min"), ("min", "min"), ("hours", "hour"), ("hour", "hour"),
        ("days", "day"), ("day", "day"), ("weeks", "week"), ("week", "week"), ("months", "month"), ("month", "month"),
        ("years", "year"), ("year", "year"),
    ];

    private static bool TryRelative(string text, ref int i, Parts p)
    {
        var j = i;
        long amount;
        if (MatchWord(text, j, "next") || MatchWord(text, j, "last"))
        {
            var sign = text[j] == 'n' ? 1 : -1;
            j += 4;
            while (j < text.Length && text[j] == ' ')
                j++;
            foreach (var (name, unit) in Units)
            {
                if (MatchWord(text, j, name))
                {
                    p.Relative.Add((sign, unit));
                    i = j + name.Length;
                    return true;
                }
            }
            for (var d = 0; d < DayNames.Length; d++)
            {
                if (MatchWord(text, j, DayNames[d]) || MatchWord(text, j, DayNames[d][..3]))
                {
                    p.Weekday = d;
                    p.WeekdayBehavior = sign;
                    i = j + (MatchWord(text, j, DayNames[d]) ? DayNames[d].Length : 3);
                    return true;
                }
            }
            return false;
        }
        var negative = false;
        if (j < text.Length && text[j] is '+' or '-')
        {
            negative = text[j] == '-';
            j++;
        }
        var digitsStart = j;
        while (j < text.Length && char.IsAsciiDigit(text[j]))
            j++;
        if (j == digitsStart || !long.TryParse(text.AsSpan(digitsStart, j - digitsStart), NumberStyles.None, CultureInfo.InvariantCulture, out amount))
            return false;
        var k = j;
        while (k < text.Length && text[k] == ' ')
            k++;
        foreach (var (name, unit) in Units)
        {
            if (!MatchWord(text, k, name))
                continue;
            var end = k + name.Length;
            var m = end;
            while (m < text.Length && text[m] == ' ')
                m++;
            if (MatchWord(text, m, "ago"))
            {
                amount = -amount;
                end = m + 3;
            }
            p.Relative.Add((negative ? -amount : amount, unit));
            i = end;
            return true;
        }
        return false;
    }

    private static bool TryIsoDate(string text, ref int i, Parts p)
    {
        // YYYY-MM-DD, YYYY-M-D, YYYY-MM, YYYYMMDD
        var j = i;
        var sign = 1;
        if (!ReadNumber(text, ref j, 4, 4, out var year))
            return false;
        // ISO week: 2024-W05, 2024W05, 2024-W05-3 (timelib: January 1 plus the week's day number).
        var w = j < text.Length && text[j] == '-' ? j + 1 : j;
        if (w < text.Length && text[w] == 'w')
        {
            var k = w + 1;
            if (!ReadNumber(text, ref k, 2, 2, out var week))
                return false;
            var weekDay = 1;
            var d = k < text.Length && text[k] == '-' ? k + 1 : k;
            if (d < text.Length && text[d] is >= '0' and <= '7' && (d + 1 == text.Length || !char.IsAsciiDigit(text[d + 1])))
            {
                weekDay = text[d] - '0';
                k = d + 1;
            }
            var januaryFirst = (int)new DateTime(Math.Max(year, 1), 1, 1).DayOfWeek;
            var dayNumber = -(januaryFirst > 4 ? januaryFirst - 7 : januaryFirst) + (week - 1) * 7 + weekDay;
            p.Year = year;
            p.Month = 1;
            p.Day = 1;
            p.Relative.Add((dayNumber, "day"));
            i = k;
            return true;
        }
        if (j < text.Length && text[j] is '-' or '/')
        {
            var separator = text[j];
            j++;
            if (!ReadNumber(text, ref j, 1, 2, out var month))
            {
                // 2024-Jan-15
                if (separator == '-' && ReadMonthName(text, ref j, out month) && j < text.Length && text[j] == '-' && ++j > 0 && ReadNumber(text, ref j, 1, 2, out var textDay))
                {
                    p.Year = year * sign;
                    p.Month = month;
                    p.Day = textDay;
                    i = j;
                    return true;
                }
                return false;
            }
            if (month > 12)
                return false; // timelib's month is 0?[0-9] or 1[0-2]
            if (j < text.Length && text[j] == separator)
            {
                j++;
                if (!ReadNumber(text, ref j, 1, 2, out var day) || day > 31)
                    return false;
                p.Year = year;
                p.Month = month;
                p.Day = day;
                i = j;
                return true;
            }
            if (separator != '-')
                return false;
            p.Year = year;
            p.Month = month;
            p.Day = 1;
            i = j;
            return true;
        }
        // Eight digits: YYYYMMDD.
        if (j + 4 <= text.Length && ReadNumber(text, ref j, 4, 4, out var monthDay) && (j == text.Length || !char.IsAsciiDigit(text[j])))
        {
            p.Year = year;
            p.Month = monthDay / 100;
            p.Day = monthDay % 100;
            i = j;
            return true;
        }
        // Four digits alone: PHP reads "2024" as the time 20:24.
        j = i + 4;
        if (j == text.Length || !char.IsAsciiDigit(text[j]))
        {
            if (year / 100 <= 24 && year % 100 <= 59)
            {
                p.Hour = year / 100;
                p.Minute = year % 100;
                p.Second = 0;
                i = j;
                return true;
            }
        }
        return false;
    }

    private static bool TrySlashDate(string text, ref int i, Parts p)
    {
        // American: MM/DD/YYYY, M/D/YY, MM/DD
        var j = i;
        if (!ReadNumber(text, ref j, 1, 2, out var month) || j >= text.Length || text[j] != '/')
            return false;
        j++;
        if (!ReadNumber(text, ref j, 1, 2, out var day))
            return false;
        // timelib: month 0?[1-9] or 1[0-2], day [0-2]?[0-9] or 3[01].
        if (month is < 1 or > 12 || day > 31)
            return false;
        int? year = null;
        if (j < text.Length && text[j] == '/')
        {
            j++;
            var yearStart = j;
            if (!ReadNumber(text, ref j, 1, 4, out var y))
                return false;
            year = j - yearStart <= 2 ? TwoDigitYear(y) : y;
        }
        p.Month = month;
        p.Day = day;
        p.Year = year;
        i = j;
        return true;
    }

    private static bool TryDottedDate(string text, ref int i, Parts p)
    {
        // European: DD-MM-YYYY, DD.MM.YYYY, DD.MM.YY
        var j = i;
        if (!ReadNumber(text, ref j, 1, 2, out var day) || j >= text.Length || text[j] is not ('-' or '.'))
            return false;
        var separator = text[j];
        j++;
        if (!ReadNumber(text, ref j, 1, 2, out var month))
        {
            // 15-Jan-2024
            if (separator == '-' && ReadMonthName(text, ref j, out month) && j < text.Length && text[j] == '-')
            {
                j++;
                var ys = j;
                if (!ReadNumber(text, ref j, 2, 4, out var textYear))
                    return false;
                p.Day = day;
                p.Month = month;
                p.Year = j - ys == 2 ? TwoDigitYear(textYear) : textYear;
                i = j;
                return true;
            }
            return false;
        }
        if (j >= text.Length || text[j] != separator)
            return false;
        j++;
        var yearStart = j;
        if (!ReadNumber(text, ref j, 2, 4, out var year))
            return false;
        if (separator == '-' && j - yearStart != 4)
            return false;
        if (month > 12 || day > 31)
            return false;
        p.Day = day;
        p.Month = month;
        p.Year = j - yearStart == 2 ? TwoDigitYear(year) : year;
        i = j;
        return true;
    }

    private static bool TryTextualDate(string text, ref int i, Parts p)
    {
        var j = i;
        // "15 January 2024", "15 jan"
        if (ReadNumber(text, ref j, 1, 2, out var day))
        {
            SkipSpacesAndDashes(text, ref j);
            if (!ReadMonthName(text, ref j, out var month))
                return false;
            p.Day = day;
            p.Month = month;
            var k = j;
            SkipSpacesAndDashes(text, ref k);
            if (ReadNumber(text, ref k, 4, 4, out var year))
            {
                p.Year = year;
                j = k;
            }
            i = j;
            return true;
        }
        // "January 15, 2024", "Jan 15 2024", "January 2024"
        if (!ReadMonthName(text, ref j, out var monthFirst))
            return false;
        var m2 = j;
        SkipSpacesAndDashes(text, ref m2);
        var afterMonth = m2;
        if (ReadNumber(text, ref m2, 4, 4, out var yearOnly) && (m2 == text.Length || !char.IsAsciiDigit(text[m2])))
        {
            p.Month = monthFirst;
            p.Year = yearOnly;
            p.Day = 1;
            i = m2;
            return true;
        }
        m2 = afterMonth;
        if (ReadNumber(text, ref m2, 1, 2, out var dayAfter))
        {
            // Optional English suffix.
            foreach (var suffix in new[] { "st", "nd", "rd", "th" })
            {
                if (string.CompareOrdinal(text, m2, suffix, 0, 2) == 0)
                {
                    m2 += 2;
                    break;
                }
            }
            p.Month = monthFirst;
            p.Day = dayAfter;
            var k = m2;
            while (k < text.Length && text[k] is ' ' or ',')
                k++;
            if (ReadNumber(text, ref k, 4, 4, out var year))
            {
                p.Year = year;
                m2 = k;
            }
            i = m2;
            return true;
        }
        p.Month = monthFirst;
        p.Day = 1;
        i = j;
        return true;
    }

    private static void SkipSpacesAndDashes(string text, ref int j)
    {
        while (j < text.Length && text[j] is ' ' or '-' or '.')
            j++;
    }

    private static bool ReadMonthName(string text, ref int j, out int month)
    {
        for (var m = 0; m < MonthNames.Length; m++)
        {
            var full = MonthNames[m];
            if (MatchWord(text, j, full))
            {
                j += full.Length;
                month = m + 1;
                return true;
            }
            var shortName = full[..3];
            if (MatchWord(text, j, shortName) || (m == 8 && MatchWord(text, j, "sept")))
            {
                j += MatchWord(text, j, "sept") ? 4 : 3;
                if (j < text.Length && text[j] == '.')
                    j++;
                month = m + 1;
                return true;
            }
        }
        month = 0;
        return false;
    }

    private static bool TryTime(string text, ref int i, Parts p)
    {
        var j = i;
        if (!ReadNumber(text, ref j, 1, 2, out var hour))
            return false;
        int minute = 0, second = 0, micro = 0;
        var hasMinutes = false;
        if (j < text.Length && text[j] is ':' or '.' && j + 1 < text.Length && char.IsAsciiDigit(text[j + 1]))
        {
            j++;
            if (!ReadNumber(text, ref j, 2, 2, out minute))
                return false;
            hasMinutes = true;
            if (j < text.Length && text[j] is ':' && j + 1 < text.Length && char.IsAsciiDigit(text[j + 1]))
            {
                j++;
                if (!ReadNumber(text, ref j, 2, 2, out second))
                    return false;
                if (j < text.Length && text[j] is '.' or ',' && j + 1 < text.Length && char.IsAsciiDigit(text[j + 1]))
                {
                    j++;
                    var fs = j;
                    while (j < text.Length && char.IsAsciiDigit(text[j]))
                        j++;
                    var fraction = text.Substring(fs, Math.Min(6, j - fs)).PadRight(6, '0');
                    micro = int.Parse(fraction, CultureInfo.InvariantCulture);
                }
            }
        }
        var k = j;
        while (k < text.Length && text[k] == ' ')
            k++;
        var meridian = MatchMeridian(text, k, out var meridianLength);
        if (meridian != 0)
        {
            if (hour is < 1 or > 12)
                return false;
            hour = hour % 12 + (meridian == 2 ? 12 : 0);
            j = k + meridianLength;
        }
        else if (!hasMinutes)
        {
            return false;
        }
        if (hour > 23 && !(hour == 24 && minute == 0 && second == 0))
            return false;
        p.Hour = hour;
        p.Minute = minute;
        p.Second = second;
        p.Microsecond = micro;
        i = j;
        return true;
    }

    private static int MatchMeridian(string text, int i, out int length)
    {
        foreach (var (word, value) in new[] { ("a.m.", 1), ("p.m.", 2), ("am", 1), ("pm", 2), ("a", 1), ("p", 2) })
        {
            if (string.CompareOrdinal(text, i, word, 0, word.Length) == 0 && (i + word.Length == text.Length || !char.IsAsciiLetter(text[i + word.Length])))
            {
                length = word.Length;
                return value;
            }
        }
        length = 0;
        return 0;
    }

    // A subset of timelib's abbreviation table (the common ones), with their UTC offsets in hours.
    private static readonly Dictionary<string, double> ZoneAbbreviations = new(StringComparer.Ordinal)
    {
        ["utc"] = 0, ["gmt"] = 0, ["ut"] = 0, ["wet"] = 0, ["west"] = 1, ["bst"] = 1, ["cet"] = 1, ["cest"] = 2,
        ["met"] = 1, ["mest"] = 2, ["eet"] = 2, ["eest"] = 3, ["msk"] = 3, ["ist"] = 2, ["sast"] = 2, ["wat"] = 1,
        ["cat"] = 2, ["eat"] = 3, ["jst"] = 9, ["kst"] = 9, ["hkt"] = 8, ["awst"] = 8, ["acst"] = 9.5, ["acdt"] = 10.5,
        ["aest"] = 10, ["aedt"] = 11, ["nzst"] = 12, ["nzdt"] = 13, ["est"] = -5, ["edt"] = -4, ["cst"] = -6,
        ["cdt"] = -5, ["mst"] = -7, ["mdt"] = -6, ["pst"] = -8, ["pdt"] = -7, ["akst"] = -9, ["akdt"] = -8,
        ["hst"] = -10, ["ast"] = -4, ["adt"] = -3, ["nst"] = -3.5, ["ndt"] = -2.5,
    };

    private static bool TryZone(string text, ref int i, Parts p)
    {
        // Abbreviations and the military letters (a-i +1..+9, k-m +10..+12, n-y -1..-12, z UTC; no j).
        var end = i;
        while (end < text.Length && char.IsAsciiLetter(text[end]))
            end++;
        if (end > i && (end == text.Length || text[end] != '/'))
        {
            var word = text[i..end];
            if (ZoneAbbreviations.TryGetValue(word, out var abbreviationHours))
            {
                p.Offset = TimeSpan.FromHours(abbreviationHours);
                i = end;
                return true;
            }
            if (word.Length == 1 && word[0] != 'j')
            {
                var c = word[0];
                var military = c == 'z' ? 0 : c <= 'i' ? c - 'a' + 1 : c <= 'm' ? c - 'a' : -(c - 'n' + 1);
                p.Offset = TimeSpan.FromHours(military);
                i = end;
                return true;
            }
        }
        // An identifier: Europe/Lisbon (the offset it has now; DST at the parsed date is not applied).
        var idEnd = i;
        while (idEnd < text.Length && (char.IsAsciiLetterOrDigit(text[idEnd]) || text[idEnd] is '_' or '/' or '-' or '+'))
            idEnd++;
        if (idEnd > i && text.IndexOf('/', i, idEnd - i) > 0 && Timezones.Canonical(text[i..idEnd]) is { } zone)
        {
            try
            {
                p.Offset = TimeZoneInfo.FindSystemTimeZoneById(zone).GetUtcOffset(DateTime.UtcNow);
                i = idEnd;
                return true;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return false;
            }
        }
        if (text[i] is not ('+' or '-'))
            return false;
        var negative = text[i] == '-';
        var j = i + 1;
        if (!ReadNumber(text, ref j, 2, 2, out var hours))
            return false;
        var minutes = 0;
        if (j < text.Length && text[j] == ':')
        {
            j++;
            if (!ReadNumber(text, ref j, 2, 2, out minutes))
                return false;
        }
        else if (j + 1 < text.Length && char.IsAsciiDigit(text[j]))
        {
            if (!ReadNumber(text, ref j, 2, 2, out minutes))
                return false;
        }
        if (hours > 14 || minutes > 59)
            return false;
        var offset = new TimeSpan(hours, minutes, 0);
        p.Offset = negative ? -offset : offset;
        i = j;
        return true;
    }

    private static bool TryWeekday(string text, ref int i, Parts p)
    {
        for (var d = 0; d < DayNames.Length; d++)
        {
            var full = DayNames[d];
            var length = MatchWord(text, i, full) ? full.Length : MatchWord(text, i, full[..3]) ? 3 : 0;
            if (length == 0)
                continue;
            p.Weekday = d;
            i += length;
            return true;
        }
        return false;
    }

    private static bool ReadNumber(string text, ref int j, int minDigits, int maxDigits, out int value)
    {
        var start = j;
        value = 0;
        while (j < text.Length && j - start < maxDigits && char.IsAsciiDigit(text[j]))
            value = value * 10 + (text[j++] - '0');
        if (j - start < minDigits)
        {
            j = start;
            return false;
        }
        return true;
    }

    private static int TwoDigitYear(int year) => year < 70 ? 2000 + year : year < 100 ? 1900 + year : year;

    // ------------------------------------------------------------------------------------ createFromFormat

    /// <summary>
    /// <c>DateTime::createFromFormat($format, $value)</c> with UTC as the zone; null when PHP returns false. Day and
    /// month values overflow as in PHP.
    /// </summary>
    public static DateTimeOffset? CreateFromFormat(string format, string value) => CreateFromFormat(format, value, out _);

    /// <summary>As <see cref="CreateFromFormat(string, string)"/>; <paramref name="zoneId"/> is the time zone identifier read by <c>e</c> or <c>T</c>, if any.</summary>
    public static DateTimeOffset? CreateFromFormat(string format, string value, out string? zoneId)
    {
        zoneId = null;
        var now = DateTimeOffset.UtcNow;
        int? year = null, month = null, day = null, hour = null, minute = null, second = null, micro = null, dayOfYear = null;
        TimeSpan? offset = null;
        long? timestamp = null;
        var meridian = 0;
        var reset = false;
        var v = 0;
        for (var f = 0; f < format.Length; f++)
        {
            var c = format[f];
            switch (c)
            {
                case '!':
                    reset = true;
                    year = month = day = hour = minute = second = micro = null;
                    offset = null;
                    break;
                case '|':
                    reset = true;
                    break;
                case 'd' or 'j':
                    if (!ReadNumber(value, ref v, 1, 2, out var dd)) return null;
                    day = dd;
                    break;
                case 'S':
                    if (v + 2 > value.Length || !char.IsAsciiLetter(value[v]) || !char.IsAsciiLetter(value[v + 1])) return null;
                    v += 2;
                    break;
                case 'z':
                    if (!ReadNumber(value, ref v, 1, 3, out var doy)) return null;
                    dayOfYear = doy;
                    break;
                case 'm' or 'n':
                    if (!ReadNumber(value, ref v, 1, 2, out var mm)) return null;
                    month = mm;
                    break;
                case 'M' or 'F':
                {
                    var lower = value.ToLowerInvariant();
                    if (!ReadMonthName(lower, ref v, out var named)) return null;
                    month = named;
                    break;
                }
                case 'D' or 'l':
                {
                    var lower = value.ToLowerInvariant();
                    var found = false;
                    foreach (var name in DayNames)
                    {
                        if (string.CompareOrdinal(lower, v, name, 0, name.Length) == 0) { v += name.Length; found = true; break; }
                        if (string.CompareOrdinal(lower, v, name, 0, 3) == 0) { v += 3; found = true; break; }
                    }
                    if (!found) return null;
                    break;
                }
                case 'y':
                    if (!ReadNumber(value, ref v, 2, 2, out var yy)) return null;
                    year = TwoDigitYear(yy);
                    break;
                case 'Y':
                {
                    var negative = v < value.Length && value[v] == '-';
                    if (negative) v++;
                    if (!ReadNumber(value, ref v, 1, 4, out var yyyy)) return null;
                    year = negative ? -yyyy : yyyy;
                    break;
                }
                case 'a' or 'A':
                {
                    var lower = value.ToLowerInvariant();
                    if (string.CompareOrdinal(lower, v, "am", 0, 2) == 0) meridian = 1;
                    else if (string.CompareOrdinal(lower, v, "pm", 0, 2) == 0) meridian = 2;
                    else return null;
                    v += 2;
                    break;
                }
                case 'g' or 'h' or 'G' or 'H':
                    if (!ReadNumber(value, ref v, 1, 2, out var hh)) return null;
                    hour = hh;
                    break;
                case 'i':
                    if (!ReadNumber(value, ref v, 2, 2, out var ii)) return null;
                    minute = ii;
                    break;
                case 's':
                    if (!ReadNumber(value, ref v, 2, 2, out var ss)) return null;
                    second = ss;
                    break;
                case 'v':
                    if (!ReadNumber(value, ref v, 3, 3, out var ms)) return null;
                    micro = ms * 1000;
                    break;
                case 'u':
                {
                    var start = v;
                    if (!ReadNumber(value, ref v, 1, 9, out var us)) return null;
                    micro = int.Parse(value.Substring(start, Math.Min(6, v - start)).PadRight(6, '0'), CultureInfo.InvariantCulture);
                    break;
                }
                case 'U':
                {
                    var start = v;
                    if (v < value.Length && value[v] == '-') v++;
                    while (v < value.Length && char.IsAsciiDigit(value[v])) v++;
                    if (!long.TryParse(value.AsSpan(start, v - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var stamp)) return null;
                    timestamp = stamp;
                    break;
                }
                case 'e' or 'T' or 'O' or 'P' or 'p':
                {
                    // An identifier first (Europe/Lisbon keeps its name for "e"), then offsets and abbreviations.
                    var start = v;
                    var idEnd = v;
                    while (idEnd < value.Length && (char.IsAsciiLetterOrDigit(value[idEnd]) || value[idEnd] is '_' or '/' or '-' or '+'))
                        idEnd++;
                    if (c is 'e' or 'T' && idEnd > start && char.IsAsciiLetter(value[start]) && Timezones.Canonical(value[start..idEnd]) is { } canonical)
                    {
                        zoneId = canonical;
                        v = idEnd;
                        break;
                    }
                    var lower = value.ToLowerInvariant();
                    var parts = new Parts();
                    if (!TryZone(lower, ref v, parts))
                        return null;
                    offset = parts.Offset;
                    break;
                }
                case ' ':
                    while (v < value.Length && value[v] is ' ' or '\t')
                        v++;
                    break;
                case '#':
                    if (v >= value.Length || value[v] is not (';' or ':' or '/' or '.' or ',' or '-' or '(' or ')')) return null;
                    v++;
                    break;
                case '?':
                    if (v >= value.Length) return null;
                    v++;
                    break;
                case '*':
                    while (v < value.Length && !(value[v] is ' ' or ',' or ';' or ':' or '/' or '.' or '-' or '(' or ')' || char.IsAsciiDigit(value[v])))
                        v++;
                    break;
                case '+':
                    v = value.Length;
                    break;
                case '\\':
                    f++;
                    if (f >= format.Length || v >= value.Length || value[v] != format[f]) return null;
                    v++;
                    break;
                default:
                    if (v >= value.Length || value[v] != c) return null;
                    v++;
                    break;
            }
        }
        if (v != value.Length)
            return null;
        if (timestamp is { } ts)
            return DateTimeOffset.FromUnixTimeSeconds(ts);

        if (zoneId is not null && offset is null)
        {
            try
            {
                var info = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
                var local = new DateTime(year ?? now.Year, month is { } mm and >= 1 and <= 12 ? mm : 1, day is { } dd and >= 1 and <= 28 ? dd : 1, hour is { } hh and < 24 ? hh : 0, 0, 0, DateTimeKind.Unspecified);
                offset = info.GetUtcOffset(local);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentOutOfRangeException)
            {
                return null;
            }
        }
        var zone = offset ?? TimeSpan.Zero;
        var fill = reset ? new DateTimeOffset(1970, 1, 1, 0, 0, 0, zone) : now.ToOffset(zone);
        var timeGiven = hour is not null || minute is not null || second is not null;
        var y = year ?? fill.Year;
        var m = month ?? fill.Month;
        var d = day ?? fill.Day;
        var h = hour ?? (timeGiven ? 0 : fill.Hour);
        if (meridian != 0 && hour is { } h12)
        {
            if (h12 is < 1 or > 12)
                return null;
            h = h12 % 12 + (meridian == 2 ? 12 : 0);
        }
        var mi = minute ?? (timeGiven ? 0 : fill.Minute);
        var s = second ?? (timeGiven ? 0 : fill.Second);
        if (y is < 1 or > 9999 || h > 24 || mi > 59 || s > 59)
            return null;
        try
        {
            var date = new DateTimeOffset(y, 1, 1, 0, 0, 0, zone);
            if (dayOfYear is { } z && day is null && month is null)
                date = date.AddDays(z);
            else
                date = date.AddMonths(m - 1).AddDays(d - 1);
            return date.AddHours(h).AddMinutes(mi).AddSeconds(s).AddTicks((micro ?? 0) * 10L);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // ----------------------------------------------------------------------------------------------- format

    /// <summary><c>DateTime::format($format)</c>.</summary>
    public static string Format(string format, DateTimeOffset date) => Format(format, date, null);

    /// <summary><c>DateTime::format($format)</c> for a date in the zone <paramref name="zoneId"/> (printed by <c>e</c>).</summary>
    public static string Format(string format, DateTimeOffset date, string? zoneId)
    {
        var builder = new StringBuilder(format.Length * 2);
        var inv = CultureInfo.InvariantCulture;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            switch (c)
            {
                case 'd': builder.Append(date.Day.ToString("00", inv)); break;
                case 'D': builder.Append(Cap(DayNames[(int)date.DayOfWeek][..3])); break;
                case 'j': builder.Append(date.Day.ToString(inv)); break;
                case 'l': builder.Append(Cap(DayNames[(int)date.DayOfWeek])); break;
                case 'N': builder.Append(date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek); break;
                case 'S': builder.Append(Suffix(date.Day)); break;
                case 'w': builder.Append((int)date.DayOfWeek); break;
                case 'z': builder.Append(date.DayOfYear - 1); break;
                case 'W': builder.Append(ISOWeek.GetWeekOfYear(date.DateTime).ToString("00", inv)); break;
                case 'F': builder.Append(Cap(MonthNames[date.Month - 1])); break;
                case 'm': builder.Append(date.Month.ToString("00", inv)); break;
                case 'M': builder.Append(Cap(MonthNames[date.Month - 1][..3])); break;
                case 'n': builder.Append(date.Month); break;
                case 't': builder.Append(DateTime.DaysInMonth(date.Year, date.Month)); break;
                case 'L': builder.Append(DateTime.IsLeapYear(date.Year) ? 1 : 0); break;
                case 'o': builder.Append(ISOWeek.GetYear(date.DateTime)); break;
                case 'Y': builder.Append(date.Year.ToString("0000", inv)); break;
                case 'y': builder.Append((date.Year % 100).ToString("00", inv)); break;
                case 'a': builder.Append(date.Hour < 12 ? "am" : "pm"); break;
                case 'A': builder.Append(date.Hour < 12 ? "AM" : "PM"); break;
                case 'g': builder.Append(date.Hour % 12 == 0 ? 12 : date.Hour % 12); break;
                case 'G': builder.Append(date.Hour); break;
                case 'h': builder.Append((date.Hour % 12 == 0 ? 12 : date.Hour % 12).ToString("00", inv)); break;
                case 'H': builder.Append(date.Hour.ToString("00", inv)); break;
                case 'i': builder.Append(date.Minute.ToString("00", inv)); break;
                case 's': builder.Append(date.Second.ToString("00", inv)); break;
                case 'u': builder.Append((date.Ticks % TimeSpan.TicksPerSecond / 10).ToString("000000", inv)); break;
                case 'v': builder.Append(date.Millisecond.ToString("000", inv)); break;
                case 'e': builder.Append(zoneId ?? (date.Offset == TimeSpan.Zero ? "UTC" : OffsetText(date.Offset, true))); break;
                case 'T': builder.Append(date.Offset == TimeSpan.Zero ? "UTC" : OffsetText(date.Offset, true)); break;
                case 'I': builder.Append('0'); break;
                case 'O': builder.Append(OffsetText(date.Offset, false)); break;
                case 'P': builder.Append(OffsetText(date.Offset, true)); break;
                case 'p': builder.Append(date.Offset == TimeSpan.Zero ? "Z" : OffsetText(date.Offset, true)); break;
                case 'Z': builder.Append((int)date.Offset.TotalSeconds); break;
                case 'c': builder.Append(Format("Y-m-d\\TH:i:sP", date)); break;
                case 'r': builder.Append(Format("D, d M Y H:i:s O", date)); break;
                case 'U': builder.Append(date.ToUnixTimeSeconds()); break;
                case '\\':
                    i++;
                    if (i < format.Length)
                        builder.Append(format[i]);
                    break;
                default: builder.Append(c); break;
            }
        }
        return builder.ToString();
    }

    private static string Cap(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string Suffix(int day) => (day % 100) is 11 or 12 or 13 ? "th" : (day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };

    private static string OffsetText(TimeSpan offset, bool colon)
    {
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return sign + abs.Hours.ToString("00", CultureInfo.InvariantCulture) + (colon ? ":" : string.Empty) + abs.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }
}
