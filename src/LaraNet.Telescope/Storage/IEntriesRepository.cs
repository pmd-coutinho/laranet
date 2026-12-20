namespace LaraNet.Telescope.Storage;

/// <summary>
/// Persistence contract for Telescope entries, tags, and monitored tags (mirroring
/// <c>Laravel\Telescope\Contracts\EntriesRepository</c> + <c>PrunableRepository</c> + <c>ClearableRepository</c>).
/// </summary>
public interface IEntriesRepository
{
    Task EnsureSchemaAsync(CancellationToken ct = default);
    Task StoreAsync(IReadOnlyList<IncomingEntry> entries, CancellationToken ct = default);
    Task UpdateAsync(IReadOnlyList<EntryUpdate> updates, CancellationToken ct = default);
    Task<EntryResult?> FindAsync(Guid uuid, CancellationToken ct = default);
    Task<IReadOnlyList<EntryResult>> GetAsync(string? type, EntryQueryOptions options, CancellationToken ct = default);
    Task<IReadOnlyList<EntryResult>> GetBatchAsync(Guid batchId, CancellationToken ct = default);
    Task<int> PruneAsync(DateTimeOffset before, bool keepExceptions = false, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetMonitoredTagsAsync(CancellationToken ct = default);
    Task MonitorTagAsync(string tag, CancellationToken ct = default);
    Task StopMonitoringTagAsync(string tag, CancellationToken ct = default);
    Task<bool> ResolveExceptionAsync(Guid uuid, DateTimeOffset resolvedAt, CancellationToken ct = default);
}
