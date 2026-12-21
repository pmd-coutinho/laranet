using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LaraNet.Core.Cache;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;

namespace LaraNet.Telescope;

/// <summary>
/// Central Telescope coordinator (mirroring <c>Laravel\Telescope\Telescope</c>):
/// filtering, batch filtering, tagging, pause/resume recording, hidden parameters/headers, and <see cref="Dump"/>.
/// </summary>
public sealed class Telescope : IDisposable
{
    public const string PauseCacheKey = "telescope:pause-recording";
    private const long PauseSyncIntervalMs = 1000;

    private static Telescope? s_current;

    private readonly TelescopeOptions _options;
    private readonly TelescopeBuffer _buffer;
    private readonly TelescopeScrubber _scrubber;
    private readonly IEntriesRepository _repository;
    private readonly ICacheStore? _cache;

    private readonly List<Func<IncomingEntry, bool>> _filters = [];
    private readonly List<Func<IReadOnlyList<IncomingEntry>, bool>> _batchFilters = [];
    private readonly List<Func<IncomingEntry, IEnumerable<string>>> _taggers = [];
    private readonly List<Action<IncomingEntry>> _afterRecording = [];
    private IReadOnlyList<Watchers.ITelescopeWatcher> _watchers = [];

    private volatile bool _enabled;
    private volatile bool _paused;
    private volatile bool _disposed;
    private volatile IReadOnlySet<string> _monitoredTagsCache = new HashSet<string>(StringComparer.Ordinal);
    private long _monitoredTagsLastRefreshTicks;
    private long _pauseLastSyncTicks;
    private int _pauseSyncInFlight;

    public Telescope(
        TelescopeOptions options,
        TelescopeBuffer buffer,
        TelescopeScrubber scrubber,
        IEntriesRepository repository,
        bool enabled,
        ICacheStore? cache = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        _scrubber = scrubber ?? throw new ArgumentNullException(nameof(scrubber));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _enabled = enabled;
        _cache = cache;
        TriggerPauseStateSync(force: true);
        _buffer.SetScrubber(_scrubber);
        _buffer.SetBackgroundTick(() => TriggerPauseStateSync(force: false));
        if (enabled)
            Volatile.Write(ref s_current, this);
    }

    internal bool HasSynchronousEntryCallbacks =>
        _filters.Count > 0 || _batchFilters.Count > 0 || _taggers.Count > 0 || _afterRecording.Count > 0 || _monitoredTagsCache.Count > 0;

    internal bool TryEnqueueRawRequest(RawRequestSnapshot snapshot) =>
        IsRecording && _buffer.TryEnqueueRawRequest(snapshot);

    internal bool TryEnqueueRawQuery(RawQuerySnapshot snapshot) =>
        IsRecording && _buffer.TryEnqueueRawQuery(snapshot);

    internal void AttachWatchers(IReadOnlyList<Watchers.ITelescopeWatcher> watchers)
    {
        _watchers = watchers;
    }

    /// <summary>The active Telescope instance for static helpers such as <see cref="Dump"/>.</summary>
    public static Telescope? Current => Volatile.Read(ref s_current);

    public TelescopeOptions Options => _options;
    public TelescopeScrubber Scrubber => _scrubber;
    public TelescopeBuffer Buffer => _buffer;
    public IEntriesRepository Repository => _repository;

    /// <summary>True when Telescope is enabled, not paused, and not inside <see cref="WithoutRecording(Action)"/>.</summary>
    public bool IsRecording
    {
        get
        {
            if (!_enabled || _disposed || TelescopeBatchContext.IsSuppressed)
                return false;
            TriggerPauseStateSync(force: false);
            return !_paused;
        }
    }

    /// <summary>True when Telescope is enabled (even if temporarily paused).</summary>
    public bool IsEnabled => _enabled;

    /// <summary>True when recording has been paused (synced asynchronously with <see cref="PauseCacheKey"/> when a cache store is configured).</summary>
    public bool IsPaused
    {
        get
        {
            TriggerPauseStateSync(force: false);
            return _paused;
        }
    }

    public void StartRecording()
    {
        _paused = false;
        Volatile.Write(ref _pauseLastSyncTicks, Environment.TickCount64);
        TryPersistPauseState(false);
    }

    public void StopRecording()
    {
        _paused = true;
        Volatile.Write(ref _pauseLastSyncTicks, Environment.TickCount64);
        TryPersistPauseState(true);
    }

    public bool ToggleRecording()
    {
        if (IsPaused)
            StartRecording();
        else
            StopRecording();
        return IsRecording;
    }

    public Telescope Filter(Func<IncomingEntry, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _filters.Add(callback);
        return this;
    }

    public Telescope FilterBatch(Func<IReadOnlyList<IncomingEntry>, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _batchFilters.Add(callback);
        return this;
    }

    public Telescope Tag(Func<IncomingEntry, IEnumerable<string>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _taggers.Add(callback);
        return this;
    }

    public Telescope AfterRecording(Action<IncomingEntry> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _afterRecording.Add(callback);
        return this;
    }

    public Telescope HideRequestParameters(params string[] parameters)
    {
        foreach (var p in parameters)
            _options.HiddenRequestParameters.Add(p);
        return this;
    }

    public Telescope HideRequestHeaders(params string[] headers)
    {
        foreach (var h in headers)
            _options.HiddenRequestHeaders.Add(h);
        return this;
    }

    public Telescope HideResponseParameters(params string[] parameters)
    {
        foreach (var p in parameters)
            _options.HiddenResponseParameters.Add(p);
        return this;
    }

    public Telescope Night(bool enabled = true)
    {
        _options.NightMode = enabled;
        return this;
    }

    public Telescope CspNonce(string? nonce)
    {
        _options.CspNonce = nonce;
        return this;
    }

    public Telescope Avatar(Func<string, string?, string?> resolver)
    {
        _options.AvatarResolver = resolver;
        return this;
    }

    public Telescope RecordFrameworkEvents()
    {
        _options.IgnoreFrameworkEvents = false;
        return this;
    }

    public void WithoutRecording(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using (TelescopeBatchContext.Suppress())
            action();
    }

    public T WithoutRecording<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        using (TelescopeBatchContext.Suppress())
            return func();
    }

    public async Task WithoutRecordingAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using (TelescopeBatchContext.Suppress())
            await action().ConfigureAwait(false);
    }

    /// <summary>Records an entry through tagging, filtering, pre-storage scrubbing, and bounded buffering.</summary>
    public void Record(IncomingEntry entry)
    {
        if (!IsRecording)
            return;

        var activeBatch = TelescopeBatchContext.Active;
        if (entry.BatchId == Guid.Empty)
            entry.BatchId = activeBatch?.BatchId ?? TelescopeBatchContext.CurrentOrCreate();

        if (!ApplyTaggersAndEntryFilters(entry, out var isMonitored))
            return;

        if (activeBatch is { IsScoped: true })
        {
            activeBatch.AddEntry(this, entry);
            return;
        }

        if (!isMonitored && _batchFilters.Count > 0 && !PassesBatchFilters([entry]))
            return;

        EnqueueScrubbed(entry);
    }

    /// <summary>Records an EF Core entity hydration, aggregating counts per model type within an active batch.</summary>
    internal void RecordModelHydration(string modelName)
    {
        if (!IsRecording)
            return;

        var activeBatch = TelescopeBatchContext.Active;
        if (activeBatch is { IsScoped: true })
        {
            activeBatch.RecordHydration(this, modelName);
            return;
        }

        var entry = MakeHydrationEntry(modelName, 1);
        Record(entry);
    }

    /// <summary>Flushes a completed batch scope: emits aggregated model hydrations, evaluates <c>FilterBatch</c> over the full batch, and enqueues accepted entries.</summary>
    internal void CompleteBatch(Guid batchId, List<IncomingEntry> entries, Dictionary<string, int> hydrations)
    {
        if (_disposed || !_enabled)
            return;

        foreach (var (modelName, count) in hydrations)
        {
            var hydrationEntry = MakeHydrationEntry(modelName, count);
            hydrationEntry.BatchId = batchId;
            if (ApplyTaggersAndEntryFilters(hydrationEntry, out _))
                entries.Add(hydrationEntry);
        }

        if (entries.Count == 0)
            return;

        var monitored = _monitoredTagsCache;
        var anyMonitored = false;
        foreach (var entry in entries)
        {
            if (entry.IsMonitoredTag(monitored))
            {
                anyMonitored = true;
                break;
            }
        }

        if (!anyMonitored && _batchFilters.Count > 0 && !PassesBatchFilters(entries))
            return;

        foreach (var entry in entries)
            EnqueueScrubbed(entry);
    }

    private static IncomingEntry MakeHydrationEntry(string modelName, int count) =>
        IncomingEntry.Make(EntryType.Model, new JsonObject
        {
            ["action"] = "retrieved",
            ["model"] = modelName,
            ["count"] = count,
            ["hostname"] = Environment.MachineName,
        }).WithTag(modelName);

    private bool ApplyTaggersAndEntryFilters(IncomingEntry entry, out bool isMonitored)
    {
        foreach (var tagger in _taggers)
        {
            try
            {
                entry.WithTags(tagger(entry));
            }
            catch
            {
                // Custom tagger errors must never break the host app.
            }
        }

        var monitored = _monitoredTagsCache;
        isMonitored = entry.IsMonitoredTag(monitored);

        if (!isMonitored && _filters.Count > 0)
        {
            foreach (var filter in _filters)
            {
                try
                {
                    if (!filter(entry))
                        return false;
                }
                catch
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool PassesBatchFilters(IReadOnlyList<IncomingEntry> batch)
    {
        foreach (var batchFilter in _batchFilters)
        {
            try
            {
                if (!batchFilter(batch))
                    return false;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    private void EnqueueScrubbed(IncomingEntry entry)
    {
        _scrubber.ScrubEntry(entry);

        if (_buffer.TryEnqueue(entry))
        {
            foreach (var cb in _afterRecording)
            {
                try { cb(entry); } catch { }
            }
        }
    }

    /// <summary>Resolves an avatar URL using <see cref="TelescopeOptions.AvatarResolver"/> when configured.</summary>
    public string? ResolveAvatar(string userId, string? email = null)
    {
        if (_options.AvatarResolver is null)
            return null;
        try { return _options.AvatarResolver(userId, email); }
        catch { return null; }
    }

    /// <summary>Records a deferred update (for example updating a pending job entry to processed/failed).</summary>
    public void RecordUpdate(EntryUpdate update)
    {
        if (!IsRecording)
            return;

        // Scrub any strings in the update changes as well.
        var temp = new IncomingEntry { Type = update.Type, Content = update.Changes };
        _scrubber.ScrubEntry(temp);
        _buffer.TryEnqueueUpdate(update);
    }

    /// <summary>Refreshes the in-memory monitored tags cache from storage.</summary>
    public async Task RefreshMonitoredTagsAsync(CancellationToken ct = default)
    {
        try
        {
            var tags = await _repository.GetMonitoredTagsAsync(ct).ConfigureAwait(false);
            _monitoredTagsCache = new HashSet<string>(tags, StringComparer.Ordinal);
            Volatile.Write(ref _monitoredTagsLastRefreshTicks, Environment.TickCount64);
        }
        catch
        {
            // Swallow storage errors.
        }
    }

    /// <summary>Flushes any active batch and buffered entries to storage.</summary>
    public Task FlushAsync(CancellationToken ct = default)
    {
        TelescopeBatchContext.CompleteCurrentBatch();
        return _buffer.FlushAsync(ct);
    }

    /// <summary>
    /// Explicit, AOT-safe equivalent of PHP's <c>dump()</c> for Telescope's <c>DumpWatcher</c>.
    /// </summary>
    public static void Dump(
        object? value,
        [CallerFilePath] string? file = null,
        [CallerLineNumber] int line = 0)
    {
        Current?.RecordDump(value, file, line);
    }

    /// <summary>Instance equivalent of <see cref="Dump"/>.</summary>
    public void RecordDump(
        object? value,
        [CallerFilePath] string? file = null,
        [CallerLineNumber] int line = 0)
    {
        if (!IsRecording || !Options.Watchers.Dump.Enabled)
            return;

        var formatted = value switch
        {
            null => "null",
            string s => s,
            JsonNode node => node.ToJsonString(),
            _ => value.ToString() ?? value.GetType().Name,
        };

        var content = new JsonObject
        {
            ["dump"] = formatted,
            ["file"] = file ?? string.Empty,
            ["line"] = line,
            ["hostname"] = Environment.MachineName,
        };

        Record(IncomingEntry.Make(EntryType.Dump, content));
    }

    /// <summary>
    /// Refreshes pause state from the configured cache store without ever blocking the caller.
    /// Already-completed <see cref="ValueTask{TResult}"/> reads (such as in-memory stores) apply immediately;
    /// async/network cache reads complete off the request thread with at most one poll in flight.
    /// </summary>
    private void TriggerPauseStateSync(bool force)
    {
        if (_cache is null || _disposed)
            return;
        var now = Environment.TickCount64;
        if (!force && now - Volatile.Read(ref _pauseLastSyncTicks) < PauseSyncIntervalMs)
            return;
        if (Interlocked.CompareExchange(ref _pauseSyncInFlight, 1, 0) != 0)
            return;

        Volatile.Write(ref _pauseLastSyncTicks, now);
        try
        {
            var vt = _cache.GetAsync(PauseCacheKey);
            if (vt.IsCompletedSuccessfully)
            {
                var bytes = vt.Result;
                _paused = bytes is { Length: > 0 } && bytes[0] != 0;
                Volatile.Write(ref _pauseSyncInFlight, 0);
                return;
            }

            _ = CompletePauseStateSyncAsync(vt);
        }
        catch
        {
            Volatile.Write(ref _pauseSyncInFlight, 0);
        }
    }

    private async Task CompletePauseStateSyncAsync(ValueTask<byte[]?> vt)
    {
        try
        {
            var bytes = await vt.ConfigureAwait(false);
            _paused = bytes is { Length: > 0 } && bytes[0] != 0;
        }
        catch
        {
            // Best-effort cache sync; never fail or block requests.
        }
        finally
        {
            Volatile.Write(ref _pauseLastSyncTicks, Environment.TickCount64);
            Volatile.Write(ref _pauseSyncInFlight, 0);
        }
    }

    private void TryPersistPauseState(bool paused)
    {
        if (_cache is null)
            return;
        try
        {
            if (paused)
            {
                var vt = _cache.ForeverAsync(PauseCacheKey, [1]);
                if (!vt.IsCompleted)
                    _ = ObserveAsync(vt);
            }
            else
            {
                var vt = _cache.ForgetAsync(PauseCacheKey);
                if (!vt.IsCompleted)
                    _ = ObserveAsync(vt);
            }
        }
        catch
        {
            // Best-effort cache sync.
        }
    }

    private static async Task ObserveAsync(ValueTask vt)
    {
        try
        {
            await vt.ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cache sync.
        }
    }

    private static async Task ObserveAsync<T>(ValueTask<T> vt)
    {
        try
        {
            await vt.ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cache sync.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var watcher in _watchers)
        {
            try { watcher.Dispose(); } catch { }
        }
        _watchers = [];
        Interlocked.CompareExchange(ref s_current, null, this);
    }
}
