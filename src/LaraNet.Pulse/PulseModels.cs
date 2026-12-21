using System.Text.Json.Nodes;
using LaraNet.Pulse.Storage;

namespace LaraNet.Pulse;

/// <summary>Aggregate roll-up flags for <see cref="PulseEntry"/> (mirroring Laravel Pulse's <c>count/min/max/sum/avg</c>).</summary>
[Flags]
public enum PulseAggregate
{
    None = 0,
    Count = 1 << 0,
    Min = 1 << 1,
    Max = 1 << 2,
    Sum = 1 << 3,
    Avg = 1 << 4,
}

internal static class PulseAggregateNames
{
    private static readonly string[] s_empty = [];
    private static readonly string[] s_count = ["count"];
    private static readonly string[] s_min = ["min"];
    private static readonly string[] s_max = ["max"];
    private static readonly string[] s_sum = ["sum"];
    private static readonly string[] s_avg = ["avg"];
    private static readonly string[] s_maxCount = ["max", "count"];

    public static IReadOnlyList<string> Resolve(PulseAggregate aggregates) => aggregates switch
    {
        PulseAggregate.None => s_empty,
        PulseAggregate.Count => s_count,
        PulseAggregate.Min => s_min,
        PulseAggregate.Max => s_max,
        PulseAggregate.Sum => s_sum,
        PulseAggregate.Avg => s_avg,
        PulseAggregate.Max | PulseAggregate.Count => s_maxCount,
        _ => BuildList(aggregates),
    };

    private static string[] BuildList(PulseAggregate aggregates)
    {
        var list = new List<string>(5);
        if ((aggregates & PulseAggregate.Count) != 0) list.Add("count");
        if ((aggregates & PulseAggregate.Min) != 0) list.Add("min");
        if ((aggregates & PulseAggregate.Max) != 0) list.Add("max");
        if ((aggregates & PulseAggregate.Sum) != 0) list.Add("sum");
        if ((aggregates & PulseAggregate.Avg) != 0) list.Add("avg");
        return [.. list];
    }
}

/// <summary>Base type for items ingested by Pulse (<see cref="PulseEntry"/> or <see cref="PulseValue"/>).</summary>
public abstract class PulseItem
{
    public long Timestamp { get; init; }
    public string Type { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
}

/// <summary>
/// An immutable timestamped metric entry recorded into <c>pulse_entries</c> and rolled up into <c>pulse_aggregates</c>
/// across all 4 bucket periods (60s, 360s, 1440s, 10080s), mirroring <c>Laravel\Pulse\Entry</c>.
/// Immutable after construction so background ingestion can never race with callers.
/// </summary>
public sealed class PulseEntry : PulseItem
{
    public long? Value { get; init; }
    public bool OnlyBuckets { get; init; }
    public IReadOnlyList<string> Aggregates { get; init; } = [];
}

/// <summary>
/// An immutable latest-value record upserted into <c>pulse_values</c> (e.g., server <c>system</c> snapshot),
/// mirroring <c>Laravel\Pulse\Value</c>.
/// </summary>
public sealed class PulseValue : PulseItem
{
    public string Value { get; init; } = string.Empty;
}

/// <summary>Resolved user display metadata for Pulse usage cards (mirroring <c>Pulse::user()</c> / <c>Pulse::users()</c>).</summary>
public sealed record PulseUser(string Id, string Name, string? Extra = null, string? Avatar = null);

/// <summary>Pulse dashboard time windows and their bucket durations (exact Laravel Pulse v1.12.0 periods).</summary>
public readonly record struct PulsePeriod(string Slug, string Label, TimeSpan Window, int BucketSeconds)
{
    public static readonly PulsePeriod OneHour = new("1_hour", "1h", TimeSpan.FromHours(1), 60);
    public static readonly PulsePeriod SixHours = new("6_hours", "6h", TimeSpan.FromHours(6), 360);
    public static readonly PulsePeriod TwentyFourHours = new("24_hours", "24h", TimeSpan.FromHours(24), 1440);
    public static readonly PulsePeriod SevenDays = new("7_days", "7d", TimeSpan.FromDays(7), 10080);

    public static readonly IReadOnlyList<PulsePeriod> All = [OneHour, SixHours, TwentyFourHours, SevenDays];

    public static PulsePeriod Parse(string? slug) => slug switch
    {
        "6_hours" or "6h" => SixHours,
        "24_hours" or "24h" => TwentyFourHours,
        "7_days" or "7d" => SevenDays,
        _ => OneHour,
    };
}

/// <summary>Event dispatched by <c>pulse:check</c> on every server metrics tick (mirroring <c>SharedBeat</c>).</summary>
public sealed record PulseSharedBeat(DateTimeOffset Timestamp, string Instance);

/// <summary>Event dispatched by <c>pulse:check</c> on every isolated server metrics tick (mirroring <c>IsolatedBeat</c>).</summary>
public sealed record PulseIsolatedBeat(DateTimeOffset Timestamp, string Instance);

/// <summary>Extension point for custom Pulse dashboard cards.</summary>
public interface IPulseCard
{
    string Name { get; }
    string Title { get; }
    Task<JsonObject> ResolveAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct = default);
}

/// <summary>Custom user resolver interface (mirroring <c>Laravel\Pulse\Contracts\ResolvesUsers</c>).</summary>
public interface IPulseUserResolver
{
    Task<IReadOnlyDictionary<string, PulseUser>> ResolveAsync(IReadOnlyList<string> ids, CancellationToken ct = default);
}
