using System.Collections.Concurrent;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Cache;

/// <summary>
/// What every repository of one application shares: the serializer, the clock, the event dispatcher and the queue
/// of background refreshes for <see cref="CacheRepository.FlexibleAsync{T}(string, Ttl, Ttl, Func{CancellationToken, ValueTask{T}}, FlexibleLock?, CancellationToken)"/>.
/// </summary>
public sealed class CacheContext
{
    public CacheContext(
        TimeProvider? time = null,
        CacheSerializer? serializer = null,
        IEventDispatcher? events = null,
        CacheRefreshes? refreshes = null,
        IServiceScopeFactory? scopes = null)
    {
        Time = time ?? TimeProvider.System;
        Serializer = serializer ?? CacheSerializer.Default;
        Events = events;
        Refreshes = refreshes ?? new CacheRefreshes();
        Scopes = scopes;
    }

    public TimeProvider Time { get; }
    public CacheSerializer Serializer { get; }
    public IEventDispatcher? Events { get; }
    public CacheRefreshes Refreshes { get; }

    /// <summary>Creates the DI scope for flexible callbacks that take an <see cref="IServiceProvider"/>.</summary>
    public IServiceScopeFactory? Scopes { get; }

    /// <summary>The misses being computed now, per store instance and key, shared by every repository on this context.</summary>
    internal ConcurrentDictionary<FlightKey, Task<byte[]>> Flights { get; } = new();

    // One counter per stripe of keys, bumped after every write a repository on this context makes to a key in the
    // stripe (put, put many, add, forever, increment, decrement, a flexible refresh) and when a single-flight ends. A
    // caller reads its stripe before it reads the store; when it becomes a flight's leader and the counter has not
    // moved, nothing in this context has stored the key since that read, so the leader skips the recheck read (one
    // round trip on a shared store). Keys that share a stripe only cost a recheck.
    private const int EpochStripes = 256;
    private readonly long[] _flightEpochs = new long[EpochStripes];

    /// <summary>The flight counter of <paramref name="key"/>'s stripe; read it before reading the store.</summary>
    internal long FlightEpoch(string key) => Volatile.Read(ref _flightEpochs[Stripe(key)]);

    /// <summary>Marks a write that may have stored <paramref name="key"/>, or the end of a flight: after the write, before the flight is removed.</summary>
    internal void MarkWritten(string key) => Interlocked.Increment(ref _flightEpochs[Stripe(key)]);

    private static int Stripe(string key) => key.GetHashCode() & (EpochStripes - 1);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ICacheStore, string> StoreIds = new();
    private static long s_nextStoreId;

    /// <summary>
    /// A process-unique id for this store instance. Single-flight and flexible refreshes key on it, not on the
    /// repository's name or prefix, so two repositories with the same name and prefix over different stores (every
    /// unnamed <c>CacheManager.Build</c>, for example, one per tenant) never share a flight.
    /// </summary>
    /// <remarks>
    /// A <see cref="MemoizedStore"/> over a plain repository takes that repository's store id, so a memo caller and a
    /// caller on the store underneath share one flight for a key: both read and write the same entry. A memo over a
    /// tagged repository keeps its own id, because its keys map to other entries. A <see cref="FailoverStore"/> keeps
    /// its own id: the inner store that answers can change during a flight, so its value is not always the inner
    /// store's.
    /// </remarks>
    internal static string StoreId(ICacheStore store)
    {
        while (store is MemoizedStore memo && memo.Repository.GetType() == typeof(CacheRepository))
            store = memo.Repository.Store;
        return StoreIds.GetValue(store, static _ => Interlocked.Increment(ref s_nextStoreId).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// A single-flight's identity: the kind of miss (remember or flexible), the store instance, the prefix, the tag scope
/// and the key. A struct, so a miss does not build a joined string for it.
/// </summary>
internal readonly record struct FlightKey(bool Flexible, string Store, string Prefix, string Scope, string Key);

/// <summary>
/// Runs <c>flexible</c>'s stale-while-revalidate refreshes after the caller has its value. At most one refresh per
/// store and key is in flight in the process, however many callers find the value stale; the cache lock keeps other
/// processes from refreshing at the same time. Laravel registers the same work with <c>defer()</c>, once per key per
/// request, and runs it after the response.
/// </summary>
public sealed class CacheRefreshes
{
    private readonly ConcurrentDictionary<string, Func<Task>?> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.Ordinal);
    private readonly ILogger<CacheRefreshes>? _logger;
    private readonly Lock _gate = new();
    private int _inFlight;
    private TaskCompletionSource _idle = CompletedIdle();

    /// <param name="deferred">
    /// False (the default) starts each refresh at once on the thread pool. True queues it until
    /// <see cref="RunPendingAsync"/>, like Laravel's <c>defer()->invoke()</c>; for tests.
    /// </param>
    /// <param name="logger">Where failed refreshes are logged; standard error when null.</param>
    public CacheRefreshes(bool deferred = false, ILogger<CacheRefreshes>? logger = null)
    {
        Deferred = deferred;
        _logger = logger;
    }

    public bool Deferred { get; }

    /// <summary>Refreshes queued or running.</summary>
    public int Count => _pending.Count;

    /// <summary>Starts or queues <paramref name="work"/> unless a refresh for <paramref name="id"/> is already queued or running.</summary>
    public bool TrySchedule(string id, Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (!_pending.TryAdd(id, Deferred ? work : null))
            return false;
        if (!Deferred)
            Start(id, work);
        return true;
    }

    /// <summary>In deferred mode, runs every queued refresh and waits for them. Returns how many ran.</summary>
    public async Task<int> RunPendingAsync()
    {
        var ran = 0;
        foreach (var (id, work) in _pending.ToArray())
        {
            if (work is null || _running.ContainsKey(id))
                continue;
            ran++;
            await Start(id, work).ConfigureAwait(false);
        }
        return ran;
    }

    /// <summary>Runs one queued refresh (Laravel's <c>defer()->first()()</c>). False when none is queued for <paramref name="id"/>.</summary>
    public async Task<bool> RunAsync(string id)
    {
        if (!_pending.TryGetValue(id, out var work) || work is null)
            return false;
        await RunWithoutDequeueAsync(work).ConfigureAwait(false);
        return true;
    }

    /// <summary>The IDs queued or running.</summary>
    public IReadOnlyCollection<string> Ids => [.. _pending.Keys];

    /// <summary>Refreshes running now.</summary>
    public int Running => Volatile.Read(ref _inFlight);

    /// <summary>
    /// Waits until no refresh is running (queued deferred work is not started). It waits on a signal set when the last
    /// running refresh ends; it never polls.
    /// </summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
            return _idle.Task;
    }

    private Task Start(string id, Func<Task> work)
    {
        // Counted and recorded before the work can run, so a refresh that finishes at once cannot be left behind.
        _running[id] = 0;
        lock (_gate)
        {
            if (_inFlight++ == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return Task.Run(async () =>
        {
            try
            {
                await RunWithoutDequeueAsync(work).ConfigureAwait(false);
            }
            finally
            {
                _pending.TryRemove(id, out _);
                _running.TryRemove(id, out _);
                TaskCompletionSource? idle = null;
                lock (_gate)
                {
                    if (--_inFlight == 0)
                        idle = _idle;
                }
                idle?.TrySetResult();
            }
        });
    }

    private static TaskCompletionSource CompletedIdle()
    {
        var idle = new TaskCompletionSource();
        idle.SetResult();
        return idle;
    }

    private async Task RunWithoutDequeueAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A failed refresh keeps the stale value; the next stale read tries again.
            if (_logger is not null)
                _logger.LogError(error, "A background cache refresh failed.");
            else
                Console.Error.WriteLine($"A background cache refresh failed: {error}");
        }
    }
}
