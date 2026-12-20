namespace LaraNet.Telescope.Recording;

/// <summary>
/// Propagates the active Telescope <c>batch_id</c>, per-batch entry/hydration buffer, and recording-suppression flag
/// across an async execution flow (an HTTP request, queued job, scheduled task, or Artisan command).
/// </summary>
public static class TelescopeBatchContext
{
    private static readonly AsyncLocal<ActiveBatch?> s_activeBatch = new();
    private static readonly AsyncLocal<int> s_suppressDepth = new();

    /// <summary>The current batch ID, or <c>null</c> if no batch is active.</summary>
    public static Guid? Current => s_activeBatch.Value?.BatchId;

    /// <summary>True when inside <c>WithoutRecording</c>.</summary>
    public static bool IsSuppressed => s_suppressDepth.Value > 0;

    internal static ActiveBatch? Active => s_activeBatch.Value;

    /// <summary>Returns the current batch ID, creating and binding a new one if none is active.</summary>
    public static Guid CurrentOrCreate()
    {
        var current = s_activeBatch.Value;
        if (current is not null)
            return current.BatchId;
        var created = new ActiveBatch(Guid.NewGuid(), isScoped: false);
        s_activeBatch.Value = created;
        return created.BatchId;
    }

    /// <summary>
    /// Starts a fresh batch scope that buffers entries until disposed, then evaluates <c>FilterBatch</c>
    /// over the complete batch and restores the previous batch scope.
    /// </summary>
    public static IDisposable BeginBatch(Guid? batchId = null)
    {
        var previous = s_activeBatch.Value;
        var batch = new ActiveBatch(batchId ?? Guid.NewGuid(), isScoped: true);
        s_activeBatch.Value = batch;
        return new BatchScope(batch, previous);
    }

    /// <summary>Starts a fresh active batch directly for the current async flow (completed via <see cref="CompleteCurrentBatch"/>).</summary>
    public static Guid StartBatch(Guid? batchId = null)
    {
        var batch = new ActiveBatch(batchId ?? Guid.NewGuid(), isScoped: true);
        s_activeBatch.Value = batch;
        return batch.BatchId;
    }

    /// <summary>Completes and flushes the current active batch (if any), running <c>FilterBatch</c> over the full batch.</summary>
    public static void CompleteCurrentBatch()
    {
        var batch = s_activeBatch.Value;
        if (batch is null)
            return;
        s_activeBatch.Value = null;
        batch.Complete();
    }

    /// <summary>Suppresses Telescope recording for the lifetime of the returned scope.</summary>
    public static IDisposable Suppress()
    {
        s_suppressDepth.Value++;
        return new SuppressScope();
    }

    internal sealed class ActiveBatch(Guid batchId, bool isScoped)
    {
        private readonly Lock _gate = new();
        private readonly List<IncomingEntry> _entries = [];
        private readonly Dictionary<string, int> _hydratedModels = new(StringComparer.Ordinal);
        private Telescope? _owner;
        private bool _completed;

        public Guid BatchId { get; } = batchId;
        public bool IsScoped { get; } = isScoped;

        public void AddEntry(Telescope owner, IncomingEntry entry)
        {
            lock (_gate)
            {
                _owner ??= owner;
                _entries.Add(entry);
            }
        }

        public void RecordHydration(Telescope owner, string modelName)
        {
            lock (_gate)
            {
                _owner ??= owner;
                _hydratedModels[modelName] = _hydratedModels.TryGetValue(modelName, out var count) ? count + 1 : 1;
            }
        }

        public void Complete()
        {
            Telescope? owner;
            List<IncomingEntry> entries;
            Dictionary<string, int> hydrations;
            lock (_gate)
            {
                if (_completed)
                    return;
                _completed = true;
                owner = _owner;
                if (owner is null || (_entries.Count == 0 && _hydratedModels.Count == 0))
                    return;
                entries = [.. _entries];
                hydrations = new Dictionary<string, int>(_hydratedModels, StringComparer.Ordinal);
                _entries.Clear();
                _hydratedModels.Clear();
            }

            owner.CompleteBatch(BatchId, entries, hydrations);
        }
    }

    private sealed class BatchScope(ActiveBatch batch, ActiveBatch? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            s_activeBatch.Value = previous;
            batch.Complete();
        }
    }

    private sealed class SuppressScope : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var depth = s_suppressDepth.Value;
            if (depth > 0) s_suppressDepth.Value = depth - 1;
        }
    }
}
