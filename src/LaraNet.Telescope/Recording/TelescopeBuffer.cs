using System.Threading.Channels;
using LaraNet.Telescope.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Telescope.Recording;

internal readonly record struct TelescopeWorkItem(
    IncomingEntry? Entry,
    EntryUpdate? Update,
    TaskCompletionSource? FlushSignal = null,
    RawRequestSnapshot? RawRequest = null,
    RawQuerySnapshot? RawQuery = null);

/// <summary>
/// Bounded, off-request-path recording buffer and background writer.
/// Drops entries with an atomic counter when full, and swallows storage failures with log-once reporting
/// so Telescope can never break or block application requests.
/// </summary>
public sealed class TelescopeBuffer : BackgroundService
{
    private readonly Channel<TelescopeWorkItem> _channel;
    private readonly int _capacity;
    private readonly IEntriesRepository _repository;
    private readonly TelescopeOptions _options;
    private readonly ILogger<TelescopeBuffer>? _logger;
    private readonly List<IncomingEntry> _drainEntries = [];
    private readonly List<EntryUpdate> _drainUpdates = [];
    private readonly List<TaskCompletionSource> _drainSignals = [];
    private TelescopeScrubber? _scrubber;
    private long _droppedEntries;
    private long _storageErrors;
    private int _outageLogged;
    private Action? _onBackgroundTick;

    internal void SetBackgroundTick(Action onBackgroundTick) => _onBackgroundTick = onBackgroundTick;

    internal void SetScrubber(TelescopeScrubber scrubber) => _scrubber = scrubber;

    public TelescopeBuffer(
        IEntriesRepository repository,
        TelescopeOptions options,
        ILogger<TelescopeBuffer>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;

        _capacity = Math.Max(1, options.BufferCapacity);
        _channel = Channel.CreateBounded<TelescopeWorkItem>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>Number of entries dropped because the bounded buffer was full.</summary>
    public long DroppedEntries => Interlocked.Read(ref _droppedEntries);

    /// <summary>Total number of failed storage flush attempts (swallowed).</summary>
    public long StorageErrors => Interlocked.Read(ref _storageErrors);

    /// <summary>True when the bounded channel currently appears full (lock-free fast-path backpressure check).</summary>
    public bool IsFull => _channel.Reader.Count >= _capacity;

    /// <summary>Records a dropped entry when callers short-circuit expensive capture under backpressure.</summary>
    internal void RecordDrop() => Interlocked.Increment(ref _droppedEntries);

    /// <summary>Enqueues an entry without blocking. Increments <see cref="DroppedEntries"/> if full.</summary>
    public bool TryEnqueue(IncomingEntry entry)
    {
        if (_channel.Writer.TryWrite(new TelescopeWorkItem(entry, null)))
            return true;
        Interlocked.Increment(ref _droppedEntries);
        return false;
    }

    /// <summary>Enqueues a raw request snapshot for off-thread scrubbing and serialization without blocking.</summary>
    internal bool TryEnqueueRawRequest(RawRequestSnapshot snapshot)
    {
        if (_channel.Writer.TryWrite(new TelescopeWorkItem(null, null, null, RawRequest: snapshot)))
            return true;
        if (snapshot.RequestJsonBytes is { Length: > 0 } reqBytes)
            Array.Clear(reqBytes);
        Interlocked.Increment(ref _droppedEntries);
        return false;
    }

    /// <summary>Enqueues a raw query snapshot for off-thread hashing, scrubbing, and serialization without blocking.</summary>
    internal bool TryEnqueueRawQuery(RawQuerySnapshot snapshot)
    {
        if (_channel.Writer.TryWrite(new TelescopeWorkItem(null, null, null, RawQuery: snapshot)))
            return true;
        Interlocked.Increment(ref _droppedEntries);
        return false;
    }

    /// <summary>Enqueues a deferred update without blocking.</summary>
    public bool TryEnqueueUpdate(EntryUpdate update)
    {
        if (_channel.Writer.TryWrite(new TelescopeWorkItem(null, update)))
            return true;
        Interlocked.Increment(ref _droppedEntries);
        return false;
    }

    /// <summary>
    /// Drains all currently queued items to storage. Useful in tests and during graceful shutdown.
    /// If the background loop is not running, drains directly on the caller's task.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (ExecuteTask is null || ExecuteTask.IsCompleted)
        {
            await DrainAllAsync(ct).ConfigureAwait(false);
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _channel.Writer.WriteAsync(new TelescopeWorkItem(null, null, tcs), ct).ConfigureAwait(false);
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _options.FlushInterval <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(250)
            : _options.FlushInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                delayCts.CancelAfter(interval);
                try
                {
                    await _channel.Reader.WaitToReadAsync(delayCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Interval tick elapsed; continue.
                }

                // Give an already-dequeued batch a 5 s grace window on shutdown so StopAsync
                // never drops entries that were just read out of the channel.
                using var drainCts = new CancellationTokenSource();
                using var stopReg = stoppingToken.Register(
                    static state =>
                    {
                        try { ((CancellationTokenSource)state!).CancelAfter(TimeSpan.FromSeconds(5)); }
                        catch (ObjectDisposedException) { }
                    },
                    drainCts);
                await DrainAllAsync(drainCts.Token).ConfigureAwait(false);
                _onBackgroundTick?.Invoke();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Never crash the background service loop.
            }
        }

        // Best-effort final drain on shutdown (never throw out of StopAsync).
        try
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await DrainAllAsync(shutdownCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Never crash application shutdown.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // If StopAsync cancelled ExecuteAsync before the ThreadPool started it,
        // ExecuteAsync's final drain never ran; drain safely here once the loop has stopped.
        try
        {
            using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shutdownCts.CancelAfter(TimeSpan.FromSeconds(5));
            await DrainAllAsync(shutdownCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Never crash application shutdown.
        }
    }

    private async Task DrainAllAsync(CancellationToken ct)
    {
        do
        {
            await DrainOnceAsync(ct).ConfigureAwait(false);
        } while (!ct.IsCancellationRequested && _channel.Reader.TryPeek(out _));
    }

    private async Task DrainOnceAsync(CancellationToken ct)
    {
        var entries = _drainEntries;
        var updates = _drainUpdates;
        var signals = _drainSignals;
        entries.Clear();
        updates.Clear();
        signals.Clear();
        var maxBatch = Math.Max(1, _options.ChunkSize);
        var scrubber = _scrubber ??= new TelescopeScrubber(_options);

        try
        {
            while (entries.Count + updates.Count < maxBatch && _channel.Reader.TryRead(out var item))
            {
                if (item.FlushSignal is not null)
                    signals.Add(item.FlushSignal);

                if (item.Entry is not null)
                {
                    entries.Add(item.Entry);
                }
                else if (item.RawRequest is not null)
                {
                    try
                    {
                        entries.Add(scrubber.BuildRequestEntry(item.RawRequest));
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _storageErrors);
                        if (Interlocked.Exchange(ref _outageLogged, 1) == 0)
                            _logger?.LogWarning(ex, "LaraNet Telescope failed to serialize a request entry; skipping bad item.");
                    }
                }
                else if (item.RawQuery is not null)
                {
                    try
                    {
                        entries.Add(scrubber.BuildQueryEntry(item.RawQuery));
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _storageErrors);
                        if (Interlocked.Exchange(ref _outageLogged, 1) == 0)
                            _logger?.LogWarning(ex, "LaraNet Telescope failed to serialize a query entry; skipping bad item.");
                    }
                }

                if (item.Update is not null)
                    updates.Add(item.Update);
            }

            if (entries.Count > 0)
                await _repository.StoreAsync(entries, ct).ConfigureAwait(false);
            if (updates.Count > 0)
                await _repository.UpdateAsync(updates, ct).ConfigureAwait(false);

            if (entries.Count > 0 || updates.Count > 0)
                Interlocked.Exchange(ref _outageLogged, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _storageErrors);
            if (Interlocked.Exchange(ref _outageLogged, 1) == 0)
                _logger?.LogWarning(ex, "LaraNet Telescope storage write failed; subsequent errors will be suppressed until storage recovers.");
        }
        finally
        {
            foreach (var signal in signals)
                signal.TrySetResult();
            entries.Clear();
            updates.Clear();
            signals.Clear();
        }
    }
}
