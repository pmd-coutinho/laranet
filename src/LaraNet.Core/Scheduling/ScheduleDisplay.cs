using System.Globalization;
using LaraNet.Core.Scheduling.Cron;

namespace LaraNet.Core.Scheduling;

/// <summary>Carbon's <c>diffForHumans()</c> relative to now, in English, one unit.</summary>
internal static class HumanTime
{
    /// <summary><c>13 hours from now</c>, <c>1 day ago</c>, … (calendar difference in UTC, weeks for 7 to 27 days).</summary>
    public static string DiffForHumans(DateTimeOffset date, DateTimeOffset now)
    {
        var future = date > now;
        var (from, to) = future ? (now.UtcDateTime, date.UtcDateTime) : (date.UtcDateTime, now.UtcDateTime);
        var (years, months, days, hours, minutes, seconds) = Diff(from, to);
        var weeks = days / 7;
        days %= 7;
        string text;
        if (years > 0) text = Unit(years, "year");
        else if (months > 0) text = Unit(months, "month");
        else if (weeks > 0) text = Unit(weeks, "week");
        else if (days > 0) text = Unit(days, "day");
        else if (hours > 0) text = Unit(hours, "hour");
        else if (minutes > 0) text = Unit(minutes, "minute");
        else text = Unit(seconds, "second");
        return text + (future ? " from now" : " ago");
    }

    private static string Unit(int count, string unit) => count.ToString(CultureInfo.InvariantCulture) + " " + unit + (count == 1 ? "" : "s");

    // DateTime::diff: years, months and days by the calendar, borrowing from the month before the later date.
    private static (int Years, int Months, int Days, int Hours, int Minutes, int Seconds) Diff(DateTime from, DateTime to)
    {
        var seconds = to.Second - from.Second;
        var minutes = to.Minute - from.Minute;
        var hours = to.Hour - from.Hour;
        var days = to.Day - from.Day;
        var months = to.Month - from.Month;
        var years = to.Year - from.Year;
        if (seconds < 0) { seconds += 60; minutes--; }
        if (minutes < 0) { minutes += 60; hours--; }
        if (hours < 0) { hours += 24; days--; }
        if (days < 0)
        {
            var previous = to.AddMonths(-1);
            days += DateTime.DaysInMonth(previous.Year, previous.Month);
            months--;
        }
        if (months < 0) { months += 12; years--; }
        return (years, months, days, hours, minutes, seconds);
    }
}

/// <summary>
/// Laravel's <c>CronExpressionTimezoneConverter</c>: an event's expression rewritten for display in another time zone, when the
/// offset between the zones is the same for its next two runs. A rewrite can need several expressions (a carried day).
/// </summary>
internal static class CronExpressionTimezoneConverter
{
    /// <summary>The expressions to show for <paramref name="event"/> in <paramref name="display"/>.</summary>
    public static IReadOnlyList<string> ForEvent(ScheduledEvent @event, TimeZoneInfo display, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var eventZone = @event.Timezone is { } id ? Schedule.ResolveZone(id) : display;
        DateTimeOffset at;
        DateTimeOffset? nextAt;
        try
        {
            at = @event.NextRunDate(now);
            nextAt = @event.NextRunDate(now, 1);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            at = now;
            nextAt = null;
        }
        var total = (int)((display.GetUtcOffset(at) - eventZone.GetUtcOffset(at)).TotalSeconds / 60);
        if (nextAt is { } next && total != (int)((display.GetUtcOffset(next) - eventZone.GetUtcOffset(next)).TotalSeconds / 60))
            return [@event.Expression];
        if (total == 0)
            return [@event.Expression];
        var segments = System.Text.RegularExpressions.Regex.Split(@event.Expression.Trim(), @"\s+");
        if (segments.Length != 5)
            return [@event.Expression];
        return Convert(segments, total / 60, total % 60) ?? [@event.Expression];
    }

    private static List<string>? Convert(string[] segments, int hourOffset, int minuteOffset)
    {
        var daysAreWildcard = segments[2] == "*" && segments[3] == "*" && segments[4] == "*";
        var allHours = Expand(segments[1], 0, 23) is { } h && h.SequenceEqual(Enumerable.Range(0, 24));
        var minuteGroups = ShiftedGroups(segments[0], minuteOffset, 0, 59, daysAreWildcard && allHours);
        if (minuteGroups is null)
            return null;
        var expressions = new List<string>();
        foreach (var (minuteCarry, minuteValues) in minuteGroups)
        {
            var hourGroups = ShiftedGroups(segments[1], hourOffset + minuteCarry, 0, 23, daysAreWildcard);
            if (hourGroups is null)
                return null;
            foreach (var (hourCarry, hourValues) in hourGroups)
            {
                var parts = (string[])segments.Clone();
                parts[0] = minuteValues;
                parts[1] = hourValues;
                var carried = ExpressionsForHourCarry(segments, parts, hourCarry);
                if (carried is null)
                    return null;
                expressions.AddRange(carried);
            }
        }
        return expressions;
    }

    private static List<string>? ExpressionsForHourCarry(string[] segments, string[] parts, int hourCarry)
    {
        if (hourCarry == 0)
            return [string.Join(' ', parts)];
        if (segments[4] != "*")
        {
            if (segments[2] != "*" || segments[3] != "*")
                return null;
            var days = Expand(segments[4], 0, 7);
            if (days is null)
                return null;
            parts[4] = Collapse(ShiftWrapped(days, hourCarry, 7), 0, 6);
            return [string.Join(' ', parts)];
        }
        if (segments[2] == "*" && segments[3] == "*")
            return [string.Join(' ', parts)];
        var dayGroups = ShiftDaysOfMonth(segments[2], segments[3], hourCarry);
        if (dayGroups is null)
            return null;
        return dayGroups.Select(g =>
        {
            var copy = (string[])parts.Clone();
            copy[2] = g.Days;
            copy[3] = g.Months;
            return string.Join(' ', copy);
        }).ToList();
    }

    private static int DaysInMonth(int month) => DateTime.DaysInMonth(2023, month);

    private static List<(string Days, string Months)>? ShiftDaysOfMonth(string domField, string monthField, int carry)
    {
        var months = monthField == "*" ? Enumerable.Range(1, 12).ToList() : Expand(monthField, 1, 12);
        var days = domField == "*" ? Enumerable.Range(1, 31).ToList() : Expand(domField, 1, 31);
        if (months is null || days is null)
            return null;
        var shifted = new List<(int Month, List<int> Days)>();
        foreach (var month in months)
        {
            foreach (var day in days)
            {
                if (month == 2 && day == 29)
                    return null;
                if (day > DaysInMonth(month))
                    continue;
                var targetMonth = month;
                var targetDay = day + carry;
                while (targetDay < 1)
                {
                    targetMonth = targetMonth == 1 ? 12 : targetMonth - 1;
                    if (targetMonth == 2)
                        return null;
                    targetDay += DaysInMonth(targetMonth);
                }
                while (targetDay > DaysInMonth(targetMonth))
                {
                    if (targetMonth == 2)
                        return null;
                    targetDay -= DaysInMonth(targetMonth);
                    targetMonth = targetMonth == 12 ? 1 : targetMonth + 1;
                }
                var index = shifted.FindIndex(s => s.Month == targetMonth);
                if (index < 0)
                    shifted.Add((targetMonth, [targetDay]));
                else if (!shifted[index].Days.Contains(targetDay))
                    shifted[index].Days.Add(targetDay);
            }
        }
        if (shifted.Count == 0)
            return null;
        var groups = new List<(string Key, List<int> Months)>();
        foreach (var (month, monthDays) in shifted)
        {
            var sorted = monthDays.Order().ToList();
            var key = string.Join(',', sorted);
            var index = groups.FindIndex(g => g.Key == key);
            if (index < 0)
                groups.Add((key, [month]));
            else
                groups[index].Months.Add(month);
        }
        return groups.Select(g => (Collapse(g.Key.Split(',').Select(int.Parse).ToList(), 1, 31), Collapse(g.Months.Order().ToList(), 1, 12))).ToList();
    }

    private static List<(int Carry, string Values)>? ShiftedGroups(string field, int offset, int min, int max, bool mergeCarries)
    {
        if (offset == 0)
            return [(0, field)];
        var values = Expand(field, min, max);
        if (values is null)
            return null;
        var mod = max - min + 1;
        var groups = new List<(int Carry, List<int> Values)>();
        foreach (var value in values)
        {
            var carry = (int)Math.Floor((value + offset - min) / (double)mod);
            var index = groups.FindIndex(g => g.Carry == carry);
            if (index < 0)
                groups.Add((carry, [value + offset - carry * mod]));
            else
                groups[index].Values.Add(value + offset - carry * mod);
        }
        if (mergeCarries && groups.Count > 1)
            groups = [(0, groups.SelectMany(static g => g.Values).Order().ToList())];
        return groups.Select(g => (g.Carry, Collapse(g.Values.Order().ToList(), min, max))).ToList();
    }

    private static List<int>? Expand(string field, int min, int max)
    {
        if (field == "*")
            return Enumerable.Range(min, max - min + 1).ToList();
        var values = new List<int>();
        foreach (var part in field.Split(','))
        {
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^(\*|\d+(?:-\d+)?)(?:/(\d+))?$");
            if (!match.Success)
                return null;
            int? step = match.Groups[2].Success && match.Groups[2].Value.Length > 0 ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : null;
            if (step == 0)
                return null;
            int start, end;
            var range = match.Groups[1].Value;
            if (range == "*")
                (start, end) = (min, max);
            else if (range.Contains('-'))
            {
                var bounds = range.Split('-');
                (start, end) = (int.Parse(bounds[0], CultureInfo.InvariantCulture), int.Parse(bounds[1], CultureInfo.InvariantCulture));
            }
            else
            {
                start = int.Parse(range, CultureInfo.InvariantCulture);
                end = step is null ? start : max;
            }
            if (start < min || end > max || start > end)
                return null;
            for (var value = start; value <= end; value += step ?? 1)
                values.Add(value);
        }
        return values.Distinct().Order().ToList();
    }

    private static List<int> ShiftWrapped(List<int> values, int offset, int mod, int min = 0)
        => values.Select(v => ((v + offset - min) % mod + mod) % mod + min).Distinct().Order().ToList();

    private static string Collapse(List<int> values, int min, int max)
    {
        if (values.SequenceEqual(Enumerable.Range(min, max - min + 1)))
            return "*";
        if (values.Count == 1)
            return values[0].ToString(CultureInfo.InvariantCulture);
        var steps = values.Zip(values.Skip(1), static (a, b) => b - a).Distinct().ToList();
        if (values.Count < 3 || steps.Count > 1)
            return CollapseRuns(values);
        var (first, last, step) = (values[0], values[^1], steps[0]);
        if (step == 1)
            return $"{first}-{last}";
        return first == min && last + step > max ? $"*/{step}" : $"{first}-{last}/{step}";
    }

    private static string CollapseRuns(List<int> values)
    {
        var runs = new List<List<int>>();
        foreach (var value in values)
        {
            if (runs.Count > 0 && value == runs[^1][^1] + 1)
                runs[^1].Add(value);
            else
                runs.Add([value]);
        }
        return string.Join(',', runs.Select(static r => r.Count >= 3 ? $"{r[0]}-{r[^1]}" : string.Join(',', r)));
    }
}
