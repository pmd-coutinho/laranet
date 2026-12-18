using System.Globalization;

namespace LaraNet.Core.Scheduling.Cron;

/// <summary>A cron expression that dragonmantank/cron-expression rejects, with its message.</summary>
public sealed class CronExpressionException(string message) : ArgumentException(message);

/// <summary>
/// A five-field cron expression, ported from dragonmantank/cron-expression 3 (what Laravel's scheduler uses) so next and
/// previous run dates match it, time zones and daylight-saving changes included: <c>*</c>, lists, ranges, steps,
/// <c>JAN</c>–<c>DEC</c>, <c>MON</c>–<c>SUN</c>, <c>L</c>, <c>W</c>, <c>LW</c>, <c>5L</c>, <c>1#2</c>, <c>?</c> and the
/// <c>@daily</c>-style aliases.
/// </summary>
public sealed class CronExpression
{
    private const int MinuteField = 0, HourField = 1, DayField = 2, MonthField = 3, WeekdayField = 4;
    private const int MaxIterations = 1000;

    private static readonly int[] Order = [MonthField, DayField, WeekdayField, HourField, MinuteField];

    /// <summary>The aliases dragonmantank accepts.</summary>
    public static IReadOnlyDictionary<string, string> Aliases { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["@yearly"] = "0 0 1 1 *",
        ["@annually"] = "0 0 1 1 *",
        ["@monthly"] = "0 0 1 * *",
        ["@weekly"] = "0 0 * * 0",
        ["@daily"] = "0 0 * * *",
        ["@midnight"] = "0 0 * * *",
        ["@hourly"] = "0 * * * *",
    };

    private static readonly CronField[] Fields = [new MinutesField(), new HoursField(), new DayOfMonthField(), new MonthsField(), new DayOfWeekField()];

    private readonly string[] _parts;

    private CronExpression(string[] parts, string expression)
    {
        _parts = parts;
        Expression = expression;
    }

    /// <summary>The expression after alias expansion.</summary>
    public string Expression { get; }

    /// <summary>One field: 0 minute, 1 hour, 2 day of month, 3 month, 4 day of week.</summary>
    public string Part(int position) => _parts[position];

    /// <summary>Parses an expression; throws <see cref="CronExpressionException"/> with dragonmantank's message.</summary>
    public static CronExpression Parse(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (Aliases.TryGetValue(expression.ToLowerInvariant(), out var alias))
            expression = alias;
        var split = expression.Split([' ', '\t', '\n', '\r', '\f', '\v'], StringSplitOptions.RemoveEmptyEntries);
        var notEnough = split.Length < 5;
        var questionInInvalidPart = (split.Length > 0 && split[0] == "?") || (split.Length > 1 && split[1] == "?") || (split.Length > 3 && split[3] == "?");
        var tooManyQuestions = split.Length > 4 && split[2] == "?" && split[4] == "?";
        if (notEnough || questionInInvalidPart || tooManyQuestions)
            throw new CronExpressionException(expression + " is not a valid CRON expression");
        for (var i = 0; i < split.Length; i++)
        {
            if (i >= Fields.Length)
                throw new CronExpressionException(i + " is not a valid position");
            if (!Fields[i].Validate(split[i]))
                throw new CronExpressionException("Invalid CRON field value " + split[i] + " at position " + i);
        }
        return new CronExpression(split, string.Join(' ', split));
    }

    /// <summary>True when <paramref name="expression"/> parses.</summary>
    public static bool IsValid(string expression)
    {
        try
        {
            Parse(expression);
            return true;
        }
        catch (CronExpressionException)
        {
            return false;
        }
    }

    /// <summary>
    /// The next run after <paramref name="from"/> (or at it, with <paramref name="allowCurrentDate"/>), skipping
    /// <paramref name="nth"/> matches, in <paramref name="zone"/> (UTC when null).
    /// </summary>
    public DateTimeOffset GetNextRunDate(DateTimeOffset from, int nth = 0, bool allowCurrentDate = false, TimeZoneInfo? zone = null)
        => GetRunDate(from.ToUnixTimeSeconds(), nth, invert: false, allowCurrentDate, zone ?? TimeZoneInfo.Utc).ToDateTimeOffset();

    /// <summary>The previous run before <paramref name="from"/>.</summary>
    public DateTimeOffset GetPreviousRunDate(DateTimeOffset from, int nth = 0, bool allowCurrentDate = false, TimeZoneInfo? zone = null)
        => GetRunDate(from.ToUnixTimeSeconds(), nth, invert: true, allowCurrentDate, zone ?? TimeZoneInfo.Utc).ToDateTimeOffset();

    /// <summary>The next <paramref name="total"/> runs (fewer when the expression runs out).</summary>
    public IReadOnlyList<DateTimeOffset> GetMultipleRunDates(int total, DateTimeOffset from, bool invert = false, bool allowCurrentDate = false, TimeZoneInfo? zone = null)
        => Multiple(total, from.ToUnixTimeSeconds(), invert, allowCurrentDate, zone ?? TimeZoneInfo.Utc).Select(static d => d.ToDateTimeOffset()).ToList();

    /// <summary>True when the expression matches the minute <paramref name="now"/> falls in, in <paramref name="zone"/>.</summary>
    public bool IsDue(DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Utc;
        var current = PhpDateTime.FromTimestamp(now.ToUnixTimeSeconds(), zone);
        current.SetTime(current.Hour, current.Minute, 0);
        try
        {
            return GetRunDate(current.Timestamp, 0, invert: false, allowCurrentDate: true, zone).Timestamp == current.Timestamp;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private List<PhpDateTime> Multiple(int total, long from, bool invert, bool allowCurrentDate, TimeZoneInfo zone)
    {
        var matches = new List<PhpDateTime>();
        var current = from;
        for (var i = 0; i < total; i++)
        {
            PhpDateTime result;
            try
            {
                result = GetRunDate(current, 0, invert, allowCurrentDate, zone);
            }
            catch (InvalidOperationException)
            {
                break;
            }
            allowCurrentDate = false;
            current = result.Timestamp;
            matches.Add(result);
        }
        return matches;
    }

    private PhpDateTime GetRunDate(long timestamp, int nth, bool invert, bool allowCurrentDate, TimeZoneInfo zone)
    {
        // The current minute, seconds dropped, in the zone.
        var currentDate = PhpDateTime.FromTimestamp(timestamp - (((timestamp % 60) + 60) % 60), zone);
        var nextRun = currentDate.Clone();

        var parts = new List<(int Position, string Part)>();
        foreach (var position in Order)
        {
            var part = _parts[position];
            if (part != "*")
                parts.Add((position, part));
        }

        var day = _parts[DayField];
        var weekday = _parts[WeekdayField];
        if (day != "*" && weekday != "*")
        {
            var dom = new CronExpression([_parts[0], _parts[1], day, _parts[3], "*"], "");
            var dow = new CronExpression([_parts[0], _parts[1], "*", _parts[3], weekday], "");
            var domRuns = day == "?" ? [] : dom.Multiple(nth + 1, timestamp, invert, allowCurrentDate, zone);
            var dowRuns = weekday == "?" ? [] : dow.Multiple(nth + 1, timestamp, invert, allowCurrentDate, zone);
            var combined = domRuns.Concat(dowRuns).OrderBy(static d => d.LocalSortKey).ToList();
            if (invert)
                combined.Reverse();
            if (nth >= combined.Count)
                throw new InvalidOperationException("Impossible CRON expression");
            return combined[nth];
        }

        for (var i = 0; i < MaxIterations; i++)
        {
            var restart = false;
            foreach (var (position, part) in parts)
            {
                var field = Fields[position];
                var satisfied = false;
                if (!part.Contains(','))
                {
                    satisfied = field.IsSatisfiedBy(nextRun, part, invert);
                }
                else
                {
                    foreach (var listPart in part.Split(','))
                    {
                        if (field.IsSatisfiedBy(nextRun, listPart.Trim(), invert))
                        {
                            satisfied = true;
                            break;
                        }
                    }
                }
                if (!satisfied)
                {
                    field.Increment(nextRun, invert, part);
                    restart = true;
                    break;
                }
            }
            if (restart)
                continue;

            if ((!allowCurrentDate && nextRun.Timestamp == currentDate.Timestamp) || --nth > -1)
            {
                Fields[MinuteField].Increment(nextRun, invert, _parts[MinuteField] == "*" ? null : _parts[MinuteField]);
                continue;
            }
            return nextRun;
        }
        throw new InvalidOperationException("Impossible CRON expression");
    }

    // ----- Fields (AbstractField and its subclasses) -----

    private abstract class CronField
    {
        protected CronField(int start, int end, string[]? literals = null)
        {
            RangeStart = start;
            RangeEnd = end;
            Literals = literals ?? [];
            FullRange = Enumerable.Range(start, end - start + 1).ToArray();
        }

        protected int RangeStart { get; }
        protected int RangeEnd { get; }
        protected int[] FullRange { get; }

        // Index 0 is unused; literals map to their index (MON = 1, JAN = 1).
        protected string[] Literals { get; }

        public abstract bool IsSatisfiedBy(PhpDateTime date, string value, bool invert);

        public abstract void Increment(PhpDateTime date, bool invert, string? parts);

        protected bool IsSatisfied(int dateValue, string value)
        {
            if (value.Contains('/'))
                return IsInIncrementsOfRanges(dateValue, value);
            if (value.Contains('-'))
                return IsInRange(dateValue, value);
            return value == "*" || dateValue == PhpInt(value);
        }

        private bool IsInRange(int dateValue, string value)
        {
            var parts = value.Split('-', 2).Select(p => ConvertLiterals(p.Trim())).ToArray();
            return Php.Compare(dateValue, parts[0]) >= 0 && Php.Compare(dateValue, parts[1]) <= 0;
        }

        private bool IsInIncrementsOfRanges(int dateValue, string value)
        {
            var chunks = value.Split('/', 2).Select(static c => c.Trim()).ToArray();
            var range = chunks[0];
            var step = chunks.Length > 1 ? chunks[1] : "0";
            if (step == "0")
                return false;
            if (range == "*")
                range = RangeStart + "-" + RangeEnd;
            var rangeChunks = range.Split('-', 2);
            var rangeStart = PhpInt(rangeChunks[0]);
            var rangeEnd = rangeChunks.Length > 1 ? PhpInt(rangeChunks[1]) : rangeStart;
            if (rangeStart < RangeStart || rangeStart > RangeEnd || rangeStart > rangeEnd)
                throw new ArgumentOutOfRangeException(nameof(value), "Invalid range start requested");
            if (rangeEnd < RangeStart || rangeEnd > RangeEnd || rangeEnd < rangeStart)
                throw new ArgumentOutOfRangeException(nameof(value), "Invalid range end requested");
            var stepValue = PhpInt(step);
            if (Php.Compare(step, RangeEnd) > 0)
                return dateValue == FullRange[stepValue % FullRange.Length];
            if (Php.Compare(step, rangeEnd - rangeStart) > 0)
                return dateValue == rangeStart;
            for (var v = rangeStart; v <= rangeEnd; v += stepValue)
            {
                if (v == dateValue)
                    return true;
            }
            return false;
        }

        /// <summary>getRangeForExpression for one list item (minutes and hours).</summary>
        protected List<int> RangeFor(string expression, int max)
        {
            expression = ConvertLiterals(expression);
            if (expression.Contains(','))
            {
                var values = new List<int>();
                foreach (var range in expression.Split(','))
                    values.AddRange(RangeFor(range, RangeEnd));
                return values;
            }
            if (expression.Contains('-') || expression.Contains('/'))
            {
                string offset, to, stepSize;
                if (!expression.Contains('/'))
                {
                    var bounds = expression.Split('-');
                    offset = ConvertLiterals(bounds[0]);
                    to = ConvertLiterals(bounds[1]);
                    stepSize = "1";
                }
                else
                {
                    var range = expression.Split('/', 2).Select(static r => r.Trim()).ToArray();
                    stepSize = range.Length > 1 ? range[1] : "0";
                    var bounds = range[0].Split('-', 2);
                    offset = bounds[0];
                    to = bounds.Length > 1 ? bounds[1] : max.ToString(CultureInfo.InvariantCulture);
                }
                var start = offset == "*" ? RangeStart : PhpInt(offset);
                var values = new List<int>();
                if (Php.Compare(stepSize, RangeEnd) >= 0)
                {
                    values.Add(FullRange[PhpInt(stepSize) % FullRange.Length]);
                }
                else
                {
                    var step = PhpInt(stepSize);
                    var end = PhpInt(to);
                    for (var i = start; i <= end; i += step)
                        values.Add(i);
                }
                values.Sort();
                return values;
            }
            return [PhpInt(expression)];
        }

        protected string ConvertLiterals(string value)
        {
            if (Literals.Length == 0)
                return value;
            var upper = value.ToUpperInvariant();
            for (var i = 1; i < Literals.Length; i++)
            {
                if (Literals[i] == upper)
                    return i.ToString(CultureInfo.InvariantCulture);
            }
            return value;
        }

        public virtual bool Validate(string value)
        {
            value = ConvertLiterals(value);
            if (value == "*")
                return true;
            if (value.Contains(','))
            {
                foreach (var item in value.Split(','))
                {
                    if (!Validate(item))
                        return false;
                }
                return true;
            }
            if (value.Contains('/'))
            {
                var pieces = value.Split('/');
                var range = pieces[0];
                var step = pieces.Length > 1 ? pieces[1] : "";
                if (Php.IsNumeric(range))
                    return false;
                return Validate(range) && Php.FilterInt(step) is { } s && s != 0;
            }
            if (value.Contains('-'))
            {
                if (value.Count(static c => c == '-') > 1)
                    return false;
                var chunks = value.Split('-');
                chunks[0] = ConvertLiterals(chunks[0]);
                chunks[1] = ConvertLiterals(chunks[1]);
                if (chunks[0] == "*" || chunks[1] == "*")
                    return false;
                return Validate(chunks[0]) && Validate(chunks[1]);
            }
            if (!Php.IsNumeric(value))
                return false;
            if (value.Contains('.'))
                return false;
            var number = Php.ToInt(value);
            return number >= RangeStart && number <= RangeEnd;
        }

        // timezoneSafeModify: in UTC, so the instant moves by exactly that much.
        protected static void SafeAdd(PhpDateTime date, long seconds) => date.AddSeconds(seconds);

        // setTimeHour.
        protected static void SetTimeHour(PhpDateTime date, bool invert, long originalTimestamp)
        {
            date.SetTime(date.Hour, invert ? 59 : 0);
            var actual = date.Timestamp;
            if (!invert && actual <= originalTimestamp)
                SafeAdd(date, 3600);
            else if (invert && actual >= originalTimestamp)
                SafeAdd(date, -3600);
        }

        protected static int PhpInt(string value) => (int)Php.ToInt(value);
    }

    private sealed class MinutesField() : CronField(0, 59)
    {
        public override bool IsSatisfiedBy(PhpDateTime date, string value, bool invert)
            => value == "?" || IsSatisfied(date.Minute, value);

        public override void Increment(PhpDateTime date, bool invert, string? parts)
        {
            if (parts is null)
            {
                SafeAdd(date, invert ? -60 : 60);
                return;
            }
            var current = date.Minute;
            var list = parts.Contains(',') ? parts.Split(',').ToList() : [parts];
            list.Sort(Php.SortRegular);
            var minutes = new List<int>();
            foreach (var part in list)
                minutes.AddRange(RangeFor(part, 59));
            var position = invert ? minutes.Count - 1 : 0;
            if (minutes.Count > 1)
            {
                for (var i = 0; i < minutes.Count - 1; i++)
                {
                    if ((!invert && current >= minutes[i] && current < minutes[i + 1]) || (invert && current > minutes[i] && current <= minutes[i + 1]))
                    {
                        position = invert ? i : i + 1;
                        break;
                    }
                }
            }
            var target = position >= 0 && position < minutes.Count ? minutes[position] : 0;
            var originalMinute = date.Minute;
            if (!invert)
            {
                if (originalMinute >= target)
                {
                    SafeAdd(date, (60 - originalMinute) * 60L);
                    originalMinute = date.Minute;
                    // Offset changes shorter than an hour (Lord Howe) can skip past the target.
                    if (originalMinute > target)
                        return;
                }
                SafeAdd(date, (target - originalMinute) * 60L);
            }
            else
            {
                if (originalMinute <= target)
                {
                    SafeAdd(date, -(originalMinute + 1) * 60L);
                    originalMinute = date.Minute;
                }
                SafeAdd(date, -(originalMinute - target) * 60L);
            }
        }
    }

    private sealed class HoursField() : CronField(0, 23)
    {
        public override bool IsSatisfiedBy(PhpDateTime date, string value, bool invert)
        {
            var check = date.Hour;
            if (IsSatisfied(check, value))
                return true;
            // On the edge of a transition (one in the last hour)?
            if (ZoneTransitions.TransitionBetween(date.Zone, date.Timestamp - 3600, date.Timestamp))
            {
                var lastOffset = PhpDateTime.FromTimestamp(date.Timestamp - 3600, date.Zone).Offset;
                var nextOffset = PhpDateTime.FromTimestamp(date.Timestamp + 3600, date.Zone).Offset;
                var change = nextOffset - lastOffset;
                if (change >= 3600)
                    return IsSatisfied(check - 1, value);
                if (!invert && change <= -3600)
                    return IsSatisfied(check + 1, value);
            }
            return false;
        }

        public override void Increment(PhpDateTime date, bool invert, string? parts)
        {
            var originalTimestamp = date.Timestamp;
            if (parts is null or "*")
            {
                SafeAdd(date, invert ? -3600 : 3600);
                SetTimeHour(date, invert, originalTimestamp);
                return;
            }
            var hours = new List<int>();
            foreach (var part in parts.Contains(',') ? parts.Split(',') : [parts])
                hours.AddRange(RangeFor(part, 23));
            var current = date.Hour;
            var position = invert ? hours.Count - 1 : 0;
            if (hours.Count > 1)
            {
                for (var i = 0; i < hours.Count - 1; i++)
                {
                    if ((!invert && current >= hours[i] && current < hours[i + 1]) || (invert && current > hours[i] && current <= hours[i + 1]))
                    {
                        position = invert ? i : i + 1;
                        break;
                    }
                }
            }
            var target = position >= 0 && position < hours.Count ? hours[position] : 0;
            var originalHour = date.Hour;
            var originalDst = date.Dst;
            var originalDay = date.Day;
            var previousOffset = date.Offset;
            if (!invert)
            {
                if (originalHour >= target)
                {
                    SafeAdd(date, (24 - originalHour) * 3600L);
                    if (date.Day != originalDay + 1 && date.Hour != 0)
                        SafeAdd(date, previousOffset - date.Offset);
                    originalHour = date.Hour;
                }
                SafeAdd(date, (target - originalHour) * 3600L);
            }
            else
            {
                if (originalHour <= target)
                {
                    SafeAdd(date, -(originalHour + 1) * 3600L);
                    if (date.Day != originalDay - 1 && date.Hour != 23)
                        SafeAdd(date, previousOffset - date.Offset);
                    originalHour = date.Hour;
                }
                SafeAdd(date, -(originalHour - target) * 3600L);
            }
            if (!originalDst && date.Dst)
                SafeAdd(date, -3600);
            SetTimeHour(date, invert, originalTimestamp);
            var actualHour = date.Hour;
            if (invert && (actualHour == target - 1 || (actualHour == 23 && target == 0)))
            {
                SafeAdd(date, 3600);
                if (date.Hour != target)
                    date.SetTime(target, 59);
            }
        }
    }

    private sealed class DayOfMonthField() : CronField(1, 31)
    {
        public override bool IsSatisfiedBy(PhpDateTime date, string value, bool invert)
        {
            if (value == "?")
                return true;
            if (value == "L")
                return date.Day == date.DaysInMonth;
            var w = value.IndexOf('W');
            if (w > 0)
            {
                var targetDay = PhpInt(value[..w]);
                var nearest = NearestWeekday(date.Year, date.Month, targetDay)
                    ?? throw new InvalidOperationException("Unable to return nearest weekday");
                return date.Day == nearest.Day;
            }
            return IsSatisfied(date.Day, value);
        }

        // DateTime::createFromFormat('Y-m-d') overflows a day past the month's end into the next month, as here.
        private static DateTime? NearestWeekday(int year, int month, int targetDay)
        {
            var target = new DateTime(year, month, 1).AddDays(targetDay - 1);
            if (IsoDay(target) < 6)
                return target;
            var lastDayOfMonth = DateTime.DaysInMonth(target.Year, target.Month);
            foreach (var i in (ReadOnlySpan<int>)[-1, 1, -2, 2])
            {
                var adjusted = targetDay + i;
                if (adjusted > 0 && adjusted <= lastDayOfMonth)
                {
                    target = new DateTime(year, month, 1).AddDays(adjusted - 1);
                    if (IsoDay(target) < 6 && target.Month == month)
                        return target;
                }
            }
            return null;
        }

        private static int IsoDay(DateTime date) => date.DayOfWeek == System.DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

        public override void Increment(PhpDateTime date, bool invert, string? parts)
        {
            if (!invert)
            {
                date.AddDays(1);
                date.SetTime(0, 0);
            }
            else
            {
                date.AddDays(-1);
                date.SetTime(23, 59);
            }
        }

        public override bool Validate(string value)
        {
            var basic = base.Validate(value);
            if (value.Contains(',') && (value.Contains('W') || value.Contains('L')))
                return false;
            if (!basic)
            {
                if (value is "?" or "L")
                    return true;
                if (value.EndsWith('W'))
                    return Validate(value[..^1]);
                return false;
            }
            return basic;
        }
    }

    private sealed class MonthsField() : CronField(1, 12, ["", "JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"])
    {
        public override bool IsSatisfiedBy(PhpDateTime date, string value, bool invert)
            => value == "?" || IsSatisfied(date.Month, ConvertLiterals(value));

        public override void Increment(PhpDateTime date, bool invert, string? parts)
        {
            if (!invert)
            {
                date.FirstDayOfNextMonth();
                date.SetTime(0, 0);
            }
            else
            {
                date.LastDayOfPreviousMonth();
                date.SetTime(23, 59);
            }
        }
    }

    private sealed class DayOfWeekField() : CronField(0, 7, ["", "MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN"])
    {
        public override bool IsSatisfiedBy(PhpDateTime date, string value, bool invert)
        {
            if (value == "?")
                return true;
            value = ConvertLiterals(value);
            var lastDayOfMonth = date.DaysInMonth;
            var l = value.IndexOf('L');
            if (l > 0)
            {
                var weekday = PhpInt(ConvertLiterals(value[..l])) % 7;
                return weekday == date.DayOfWeek && lastDayOfMonth - date.Day < 7;
            }
            var hash = value.IndexOf('#');
            if (hash > 0)
            {
                var pieces = value.Split('#');
                var weekdayText = pieces[0];
                var nthText = pieces[1];
                if (!Php.IsNumeric(nthText))
                    throw new CronExpressionException($"Hashed weekdays must be numeric, {nthText} given");
                var nth = PhpInt(nthText);
                if (weekdayText == "0")
                    weekdayText = "7";
                var weekday = PhpInt(ConvertLiterals(weekdayText));
                if (weekday < 0 || weekday > 7)
                    throw new CronExpressionException($"Weekday must be a value between 0 and 7. {weekday} given");
                if (nth is < 1 or > 5)
                    throw new CronExpressionException($"There are never more than 5 or less than 1 of a given weekday in a month, {nth} given");
                if (date.IsoDayOfWeek != weekday)
                    return false;
                var dayCount = 0;
                var currentDay = 1;
                while (currentDay < lastDayOfMonth + 1)
                {
                    var probe = new DateTime(date.Year, date.Month, 1).AddDays(currentDay - 1);
                    var iso = probe.DayOfWeek == System.DayOfWeek.Sunday ? 7 : (int)probe.DayOfWeek;
                    if (iso == weekday && ++dayCount >= nth)
                        break;
                    currentDay++;
                }
                return date.Day == currentDay;
            }
            if (value.Contains('-'))
            {
                var pieces = value.Split('-');
                if (pieces[0] == "7")
                    pieces[0] = "0";
                else if (pieces[1] == "0")
                    pieces[1] = "7";
                value = string.Join('-', pieces);
            }
            // 7 and 0 are both Sunday: a 7 anywhere in the value means ISO numbering.
            var iso7 = value.Any(static c => c == '7');
            return IsSatisfied(iso7 ? date.IsoDayOfWeek : date.DayOfWeek, value);
        }

        public override void Increment(PhpDateTime date, bool invert, string? parts)
        {
            if (!invert)
            {
                date.AddDays(1);
                date.SetTime(0, 0);
            }
            else
            {
                date.AddDays(-1);
                date.SetTime(23, 59);
            }
        }

        public override bool Validate(string value)
        {
            var basic = base.Validate(value);
            if (!basic)
            {
                if (value == "?")
                    return true;
                if (value.Contains('#'))
                {
                    var chunks = value.Split('#');
                    chunks[0] = ConvertLiterals(chunks[0]);
                    if (base.Validate(chunks[0]) && chunks.Length > 1 && Php.IsNumeric(chunks[1]) && Php.ToInt(chunks[1]) is >= 1 and <= 5)
                        return true;
                }
                if (value.EndsWith('L'))
                    return Validate(value[..^1]);
                return false;
            }
            return basic;
        }
    }
}

/// <summary>The PHP conversions the cron port leans on.</summary>
internal static partial class Php
{
    /// <summary><c>is_numeric</c>: optional surrounding whitespace, a sign, digits with an optional fraction, and an exponent.</summary>
    public static bool IsNumeric(string value) => NumericPattern().IsMatch(value);

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[ \t\n\r\v\f]*[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?[ \t\n\r\v\f]*\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex NumericPattern();

    /// <summary><c>(int)</c> of a string: the leading integer, or 0.</summary>
    public static long ToInt(string value)
    {
        var s = value.TrimStart(' ', '\t', '\n', '\r', '\v', '\f');
        var end = 0;
        if (end < s.Length && s[end] is '+' or '-')
            end++;
        while (end < s.Length && char.IsAsciiDigit(s[end]))
            end++;
        if (IsNumeric(value) && (s.Contains('.') || s.Contains('e') || s.Contains('E')))
            return (long)double.Parse(s.TrimEnd(), CultureInfo.InvariantCulture);
        return long.TryParse(s.AsSpan(0, end), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    /// <summary><c>filter_var($value, FILTER_VALIDATE_INT)</c>.</summary>
    public static long? FilterInt(string value)
    {
        var s = value.Trim(' ', '\t', '\n', '\r', '\v');
        if (s.Length == 0)
            return null;
        var digits = s[0] is '+' or '-' ? s[1..] : s;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || (digits.Length > 1 && digits[0] == '0'))
            return null;
        return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>PHP 8's <c>$a &lt;=&gt; $b</c> for an int and a string or two strings.</summary>
    public static int Compare(object a, object b)
    {
        if (a is int ia && b is int ib)
            return ia.CompareTo(ib);
        var sa = a as string ?? Convert.ToString(a, CultureInfo.InvariantCulture)!;
        var sb = b as string ?? Convert.ToString(b, CultureInfo.InvariantCulture)!;
        if (IsNumeric(sa) && IsNumeric(sb))
            return double.Parse(sa.Trim(), CultureInfo.InvariantCulture).CompareTo(double.Parse(sb.Trim(), CultureInfo.InvariantCulture));
        if (a is int && !IsNumeric(sb))
            return string.CompareOrdinal(sa, sb);
        if (b is int && !IsNumeric(sa))
            return string.CompareOrdinal(sa, sb);
        return string.CompareOrdinal(sa, sb);
    }

    /// <summary><c>sort()</c> with <c>SORT_REGULAR</c> on strings.</summary>
    public static int SortRegular(string a, string b) => Math.Sign(Compare(a, b));
}
