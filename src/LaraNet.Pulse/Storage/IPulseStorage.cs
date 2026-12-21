namespace LaraNet.Pulse.Storage;

public sealed record PulseStoredValue(long Timestamp, string Type, string Key, string Value);

public sealed record PulseAggregateRow(string Key, IReadOnlyDictionary<string, double> Aggregates);

/// <summary>
/// Pulse storage contract mirroring <c>Laravel\Pulse\Contracts\Storage</c>
/// (<c>pulse_values</c>, <c>pulse_entries</c>, <c>pulse_aggregates</c>).
/// </summary>
public interface IPulseStorage
{
    Task EnsureSchemaAsync(CancellationToken ct = default);

    Task StoreAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default);

    Task TrimAsync(TimeSpan keep, CancellationToken ct = default);

    Task PurgeAsync(IReadOnlyList<string>? types = null, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, PulseStoredValue>> ValuesAsync(
        string type,
        IReadOnlyList<string>? keys = null,
        CancellationToken ct = default);

    /// <summary>
    /// Returns bucketed time-series values keyed by: <c>key -> type -> bucketUnixTimestamp -> value</c>.
    /// </summary>
    Task<IReadOnlyDictionary<string, Dictionary<string, SortedDictionary<long, double?>>>> GraphAsync(
        IReadOnlyList<string> types,
        string aggregate,
        PulsePeriod period,
        CancellationToken ct = default);

    /// <summary>Returns top keys aggregated across the period window for a single type.</summary>
    Task<IReadOnlyList<PulseAggregateRow>> AggregateAsync(
        string type,
        IReadOnlyList<string> aggregates,
        PulsePeriod period,
        string? orderBy = null,
        string direction = "desc",
        int limit = 101,
        CancellationToken ct = default);

    /// <summary>Returns top keys aggregated across multiple types (e.g. <c>cache_hit</c> + <c>cache_miss</c>).</summary>
    Task<IReadOnlyList<PulseAggregateRow>> AggregateTypesAsync(
        IReadOnlyList<string> types,
        string aggregate,
        PulsePeriod period,
        string? orderBy = null,
        string direction = "desc",
        int limit = 101,
        CancellationToken ct = default);

    /// <summary>Returns total aggregated values per type across the period window.</summary>
    Task<IReadOnlyDictionary<string, double>> AggregateTotalAsync(
        IReadOnlyList<string> types,
        string aggregate,
        PulsePeriod period,
        CancellationToken ct = default);
}
