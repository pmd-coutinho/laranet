using LaraNet.Core.Http;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Recorders;
using LaraNet.Pulse.Storage;

namespace LaraNet.Pulse;

/// <summary>
/// Central Pulse coordinator mirroring <c>Laravel\Pulse\Pulse</c>:
/// <c>Record</c>, <c>Set</c>, <c>Filter</c>, <c>Ignore</c>, <c>User</c>/<c>Users</c>, <c>RememberUser</c>,
/// <c>HandleExceptionsUsing</c>, <c>AddCard</c>, and clean <see cref="IDisposable"/> recorder teardown.
/// </summary>
public sealed class Pulse : IDisposable
{
    private static readonly AsyncLocal<int> s_ignoreDepth = new();
    private static readonly AsyncLocal<string?> s_rememberedUserId = new();
    private static readonly AsyncLocal<Request?> s_currentRequest = new();

    private readonly PulseOptions _options;
    private readonly PulseBuffer _buffer;
    private readonly PulseScrubber _scrubber;
    private readonly IPulseStorage _storage;
    private readonly IPulseIngest _ingest;
    private readonly TimeProvider _timeProvider;

    private readonly List<Func<PulseItem, bool>> _filters = [];
    private readonly List<IPulseCard> _cards = [];
    private IReadOnlyList<IPulseRecorder> _recorders = [];

    private Func<object, PulseUser?>? _singleUserResolver;
    private Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyDictionary<string, PulseUser>>>? _batchUserResolver;
    private IPulseUserResolver? _customUserResolver;

    private volatile bool _enabled;
    private volatile bool _paused;
    private volatile bool _disposed;

    public Pulse(
        PulseOptions options,
        PulseBuffer buffer,
        PulseScrubber scrubber,
        IPulseStorage storage,
        IPulseIngest ingest,
        bool enabled,
        TimeProvider? timeProvider = null,
        IPulseUserResolver? userResolver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        _scrubber = scrubber ?? throw new ArgumentNullException(nameof(scrubber));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _ingest = ingest ?? throw new ArgumentNullException(nameof(ingest));
        _enabled = enabled;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _customUserResolver = userResolver;
    }

    internal void AttachRecorders(IReadOnlyList<IPulseRecorder> recorders) => _recorders = recorders;

    public PulseOptions Options => _options;
    public PulseScrubber Scrubber => _scrubber;
    public PulseBuffer Buffer => _buffer;
    public IPulseStorage Storage => _storage;
    public IPulseIngest Ingest => _ingest;
    public IReadOnlyList<IPulseCard> Cards => _cards;

    public bool IsEnabled => _enabled;
    public bool IsRecording => _enabled && !_paused && !_disposed && s_ignoreDepth.Value == 0;

    public void StartRecording() => _paused = false;
    public void StopRecording() => _paused = true;

    public Pulse Filter(Func<PulseItem, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _filters.Add(callback);
        return this;
    }

    public Pulse User(Func<object, PulseUser?> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _singleUserResolver = resolver;
        return this;
    }

    public Pulse Users(Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyDictionary<string, PulseUser>>> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _batchUserResolver = resolver;
        return this;
    }

    public Pulse Users(IPulseUserResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _customUserResolver = resolver;
        return this;
    }

    public Pulse HandleExceptionsUsing(Action<Exception> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _buffer.SetExceptionHandler(handler);
        return this;
    }

    public Pulse AddCard(IPulseCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        _cards.Add(card);
        return this;
    }

    /// <summary>Remembers a user across the current async flow (e.g. during <c>Logout</c>) so the request is still attributed.</summary>
    public void RememberUser(object? user)
    {
        if (user is null)
            return;
        var id = ExtractUserId(user);
        if (!string.IsNullOrEmpty(id))
            s_rememberedUserId.Value = id;
    }

    internal static string? RememberedUserId => s_rememberedUserId.Value;

    internal static void ClearRememberedUser()
    {
        if (s_rememberedUserId.Value is not null)
            s_rememberedUserId.Value = null;
    }

    internal static Request? CurrentRequest => s_currentRequest.Value;

    internal static void SetCurrentRequest(Request? request)
    {
        if (!ReferenceEquals(s_currentRequest.Value, request))
            s_currentRequest.Value = request;
    }

    internal void ReportException(Exception ex) => _buffer.ReportException(ex);

    /// <summary>Resolves a user object to a string ID using the configured <see cref="User"/> callback or common properties.</summary>
    public string? ExtractUserId(object? user)
    {
        if (user is null)
            return null;
        if (_singleUserResolver is not null)
        {
            var resolved = _singleUserResolver(user);
            if (resolved is not null && !string.IsNullOrEmpty(resolved.Id))
                return resolved.Id;
        }
        return RecorderHelpers.DefaultExtractUserId(user);
    }

    /// <summary>Resolves user IDs to display metadata for Application Usage cards.</summary>
    public async Task<IReadOnlyDictionary<string, PulseUser>> ResolveUsersAsync(
        IReadOnlyList<string> ids,
        CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new Dictionary<string, PulseUser>(StringComparer.Ordinal);

        if (_batchUserResolver is not null)
            return await _batchUserResolver(ids, ct).ConfigureAwait(false);

        if (_customUserResolver is not null)
            return await _customUserResolver.ResolveAsync(ids, ct).ConfigureAwait(false);

        var fallback = new Dictionary<string, PulseUser>(StringComparer.Ordinal);
        foreach (var id in ids)
            fallback[id] = new PulseUser(id, $"User #{id}");
        return fallback;
    }

    /// <summary>Suppresses Pulse recording inside <paramref name="action"/> (mirroring <c>Pulse::ignore()</c>).</summary>
    public void Ignore(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        s_ignoreDepth.Value++;
        try { action(); }
        finally { s_ignoreDepth.Value = Math.Max(0, s_ignoreDepth.Value - 1); }
    }

    public T Ignore<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        s_ignoreDepth.Value++;
        try { return func(); }
        finally { s_ignoreDepth.Value = Math.Max(0, s_ignoreDepth.Value - 1); }
    }

    public async Task IgnoreAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        s_ignoreDepth.Value++;
        try { await action().ConfigureAwait(false); }
        finally { s_ignoreDepth.Value = Math.Max(0, s_ignoreDepth.Value - 1); }
    }

    /// <summary>
    /// Creates an immutable <see cref="PulseEntry"/> and buffers it off the request path (mirroring <c>Pulse::record()</c>).
    /// Aggregate flags and <paramref name="onlyBuckets"/> are baked into the entry before enqueueing so background
    /// ingestion can never race with callers.
    /// </summary>
    public PulseEntry Record(
        string type,
        string key,
        long? value = null,
        DateTimeOffset? timestamp = null,
        PulseAggregate aggregates = PulseAggregate.None,
        bool onlyBuckets = false) =>
        RecordInternal(type, key, value, timestamp, PulseAggregateNames.Resolve(aggregates), onlyBuckets);

    /// <summary>
    /// Creates an immutable <see cref="PulseEntry"/> with explicit aggregate names and buffers it off the request path.
    /// </summary>
    public PulseEntry Record(
        string type,
        string key,
        long? value,
        DateTimeOffset? timestamp,
        IReadOnlyList<string>? aggregates,
        bool onlyBuckets = false)
    {
        var aggList = aggregates is { Count: > 0 }
            ? aggregates.Distinct(StringComparer.Ordinal).ToArray()
            : [];
        return RecordInternal(type, key, value, timestamp, aggList, onlyBuckets);
    }

    private PulseEntry RecordInternal(
        string type,
        string key,
        long? value,
        DateTimeOffset? timestamp,
        IReadOnlyList<string> aggList,
        bool onlyBuckets)
    {
        var entry = new PulseEntry
        {
            Timestamp = (timestamp ?? _timeProvider.GetUtcNow()).ToUnixTimeSeconds(),
            Type = type,
            Key = _scrubber.ScrubText(key),
            Value = value,
            OnlyBuckets = onlyBuckets,
            Aggregates = aggList,
        };

        if (!IsRecording)
            return entry;

        foreach (var filter in _filters)
        {
            if (!filter(entry))
                return entry;
        }

        _buffer.TryEnqueue(entry);
        return entry;
    }

    /// <summary>Creates and buffers a <see cref="PulseValue"/> off the request path (mirroring <c>Pulse::set()</c>).</summary>
    public PulseValue Set(string type, string key, string value, DateTimeOffset? timestamp = null)
    {
        var item = new PulseValue
        {
            Timestamp = (timestamp ?? _timeProvider.GetUtcNow()).ToUnixTimeSeconds(),
            Type = type,
            Key = _scrubber.ScrubText(key),
            Value = _scrubber.ScrubText(value),
        };

        if (!IsRecording)
            return item;

        foreach (var filter in _filters)
        {
            if (!filter(item))
                return item;
        }

        _buffer.TryEnqueue(item);
        return item;
    }

    public Task FlushAsync(CancellationToken ct = default) => _buffer.FlushAsync(ct);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var recorder in _recorders)
        {
            try { recorder.Dispose(); } catch { }
        }
        _recorders = [];
    }
}
