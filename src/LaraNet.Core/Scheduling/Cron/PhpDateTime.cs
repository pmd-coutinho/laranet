using System.Collections.Concurrent;

namespace LaraNet.Core.Scheduling.Cron;

/// <summary>
/// A mutable date in a time zone that does arithmetic as PHP's <c>DateTime</c> (timelib) does, so the cron port gives the
/// same run dates around daylight-saving changes: wall-clock operations (<c>setTime</c>, <c>setDate</c>, adding days,
/// <c>first day of next month</c>) resolve a local time with timelib's <c>do_adjust_timezone</c>, which looks at the date's
/// previous DST flag for ambiguous and skipped times; UTC operations move the instant.
/// </summary>
internal sealed class PhpDateTime
{
    private PhpDateTime(TimeZoneInfo zone) => Zone = zone;

    public TimeZoneInfo Zone { get; }

    /// <summary>Seconds since the Unix epoch.</summary>
    public long Timestamp { get; private set; }

    /// <summary>The UTC offset at <see cref="Timestamp"/>, in seconds.</summary>
    public int Offset { get; private set; }

    /// <summary>PHP's <c>format('I')</c>: daylight saving time in effect.</summary>
    public bool Dst { get; private set; }

    public int Year { get; private set; }
    public int Month { get; private set; }
    public int Day { get; private set; }
    public int Hour { get; private set; }
    public int Minute { get; private set; }
    public int Second { get; private set; }

    /// <summary>PHP's <c>format('t')</c>.</summary>
    public int DaysInMonth => DateTime.DaysInMonth(Year, Month);

    /// <summary>PHP's <c>format('w')</c>: 0 (Sunday) to 6.</summary>
    public int DayOfWeek => (int)new DateTime(Year, Month, Day).DayOfWeek;

    /// <summary>PHP's <c>format('N')</c>: 1 (Monday) to 7 (Sunday).</summary>
    public int IsoDayOfWeek => DayOfWeek == 0 ? 7 : DayOfWeek;

    public static PhpDateTime FromTimestamp(long timestamp, TimeZoneInfo zone)
    {
        var date = new PhpDateTime(zone);
        date.SetTimestamp(timestamp);
        return date;
    }

    public PhpDateTime Clone()
    {
        var copy = new PhpDateTime(Zone);
        copy.SetTimestamp(Timestamp);
        return copy;
    }

    public DateTimeOffset ToDateTimeOffset() => DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToOffset(TimeSpan.FromSeconds(Offset));

    /// <summary><c>Y-m-d H:i:s</c> as a sortable number (the dom/dow merge sorts on the local text).</summary>
    public long LocalSortKey => ((((Year * 100L + Month) * 100 + Day) * 100 + Hour) * 100 + Minute) * 100 + Second;

    private void SetTimestamp(long timestamp)
    {
        Timestamp = timestamp;
        var info = ZoneTransitions.Info(Zone, timestamp);
        Offset = info.Offset;
        Dst = info.Dst;
        var local = DateTime.UnixEpoch.AddSeconds(timestamp + info.Offset);
        Year = local.Year;
        Month = local.Month;
        Day = local.Day;
        Hour = local.Hour;
        Minute = local.Minute;
        Second = local.Second;
    }

    /// <summary>Moves the instant (timezoneSafeModify, <c>add(PTnH)</c>, <c>+n seconds</c> in UTC).</summary>
    public void AddSeconds(long seconds) => SetTimestamp(Timestamp + seconds);

    /// <summary><c>setTime($hour, $minute)</c>.</summary>
    public void SetTime(int hour, int minute, int second = 0) => SetLocal(Year, Month, Day, hour, minute, second);

    /// <summary><c>setDate($year, $month, $day)</c>, overflowing as PHP does.</summary>
    public void SetDate(int year, int month, int day) => SetLocal(year, month, day, Hour, Minute, Second);

    /// <summary><c>add(new DateInterval('PnD'))</c> (negative to subtract): the wall-clock date moves, the time stays.</summary>
    public void AddDays(int days) => SetLocal(Year, Month, Day + days, Hour, Minute, Second);

    /// <summary><c>modify('first day of next month')</c>.</summary>
    public void FirstDayOfNextMonth() => SetLocal(Year, Month + 1, 1, Hour, Minute, Second);

    /// <summary><c>modify('last day of previous month')</c>.</summary>
    public void LastDayOfPreviousMonth()
    {
        var (y, m) = Normalize(Year, Month - 1);
        SetLocal(y, m, DateTime.DaysInMonth(y, m), Hour, Minute, Second);
    }

    private static (int Year, int Month) Normalize(int year, int month)
    {
        var index = year * 12L + (month - 1);
        return ((int)Math.Floor(index / 12.0), (int)(index - Math.Floor(index / 12.0) * 12) + 1);
    }

    /// <summary>Sets local fields (normalising overflow) and resolves them to an instant with timelib's rules.</summary>
    private void SetLocal(int year, int month, int day, int hour, int minute, int second)
    {
        var (y, m) = Normalize(year, month);
        var days = (long)(new DateTime(y, m, 1) - DateTime.UnixEpoch).TotalDays + (day - 1);
        var wall = days * 86400 + hour * 3600L + minute * 60L + second;
        SetTimestamp(Resolve(Zone, wall, Dst));
    }

    /// <summary>timelib's <c>do_adjust_timezone</c> for a zone with an identifier: the instant a wall time stands for.</summary>
    internal static long Resolve(TimeZoneInfo zone, long sse, bool dstFlag)
    {
        var current = ZoneTransitions.Info(zone, sse);
        var after = ZoneTransitions.Info(zone, sse - current.Offset);
        var actualOffset = after.Offset;
        var actualTransition = after.TransitionTime;
        if (current.Offset == after.Offset)
        {
            if (current.Offset >= 0 && dstFlag && !current.Dst)
            {
                var earlier = ZoneTransitions.Info(zone, sse - current.Offset - 7200);
                if (earlier.Offset != after.Offset && sse - earlier.Offset < after.TransitionTime)
                {
                    actualOffset = earlier.Offset;
                    actualTransition = earlier.TransitionTime;
                }
            }
            else if (current.Offset <= 0 && current.Dst && !dstFlag)
            {
                var later = ZoneTransitions.Info(zone, sse - current.Offset + 7200);
                if (later.Offset != after.Offset && sse - later.Offset >= later.TransitionTime)
                {
                    actualOffset = later.Offset;
                    actualTransition = later.TransitionTime;
                }
            }
        }
        var inTransition = actualTransition != long.MinValue
            && sse - actualOffset >= actualTransition + (current.Offset - actualOffset)
            && sse - actualOffset < actualTransition;
        var adjustment = current.Offset != actualOffset && !inTransition ? -actualOffset : -current.Offset;
        return sse + adjustment;
    }
}

/// <summary>A zone's offset, DST flag and last transition at an instant (timelib's <c>timelib_get_time_zone_offset_info</c>).</summary>
internal static class ZoneTransitions
{
    internal readonly record struct OffsetInfo(int Offset, bool Dst, long TransitionTime);

    private readonly record struct Transition(long At, int Offset, bool Dst);

    private static readonly ConcurrentDictionary<(string Zone, int Year), Transition[]> Years = new();

    public static OffsetInfo Info(TimeZoneInfo zone, long timestamp)
    {
        var (offset, dst) = Raw(zone, timestamp);
        return new OffsetInfo(offset, dst, LastTransition(zone, timestamp));
    }

    /// <summary>True when the zone changed offset or DST in <c>(from, to]</c>.</summary>
    public static bool TransitionBetween(TimeZoneInfo zone, long from, long to)
    {
        var last = LastTransition(zone, to);
        return last != long.MinValue && last > from;
    }

    private static (int Offset, bool Dst) Raw(TimeZoneInfo zone, long timestamp)
    {
        var instant = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        return ((int)zone.GetUtcOffset(instant).TotalSeconds, zone.IsDaylightSavingTime(instant));
    }

    private static long LastTransition(TimeZoneInfo zone, long timestamp)
    {
        var year = DateTimeOffset.FromUnixTimeSeconds(timestamp).Year;
        for (var y = year; y >= year - 3; y--)
        {
            var transitions = For(zone, y);
            for (var i = transitions.Length - 1; i >= 0; i--)
            {
                if (transitions[i].At <= timestamp)
                    return transitions[i].At;
            }
        }
        return long.MinValue;
    }

    private static Transition[] For(TimeZoneInfo zone, int year)
        => Years.GetOrAdd((zone.Id, year), static (key, z) => Scan(z, key.Year), zone);

    // Steps through the year an hour at a time and pins each change to the second.
    private static Transition[] Scan(TimeZoneInfo zone, int year)
    {
        if (year < 1 || year > 9998)
            return [];
        var start = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var end = new DateTimeOffset(year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var list = new List<Transition>();
        var previous = Raw(zone, start - 1);
        for (var t = start; t < end; t += 3600)
        {
            var next = Math.Min(t + 3600, end) - 1;
            var state = Raw(zone, next);
            if (state == previous)
                continue;
            long lo = t - 1, hi = next;
            while (hi - lo > 1)
            {
                var mid = lo + (hi - lo) / 2;
                if (Raw(zone, mid) == previous)
                    lo = mid;
                else
                    hi = mid;
            }
            list.Add(new Transition(hi, state.Offset, state.Dst));
            previous = state;
        }
        return [.. list];
    }
}
