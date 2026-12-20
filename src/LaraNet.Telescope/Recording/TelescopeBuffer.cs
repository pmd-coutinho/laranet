using System.Threading.Channels;
using LaraNet.Telescope.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Telescope.Recording;

internal readonly record struct TelescopeWorkItem(IncomingEntry? Entry, EntryUpdate? Update, TaskCompletionSource? FlushSignal = null);

/// <summary>
/// Bounded, off-request-path recording buffer and background writer.
/// Drops entries with an atomic counter when full, and swallows storage failures with log-once reporting
/// so Telescope can never break or block application requests.
/// </summary>
public sealed class TelescopeBuffer : BackgroundService
{
    private readonly Channel<TelescopeWorkItem> _channel;
    private readonly IEntriesRepository _repository;
    private readonly TelescopeOptions _options;
    private readonly ILogger<TelescopeBuffer>? _logger;
    private long _droppedEntries;
    private long _storageErrors;
    private int _outageLogged;
    private Action? _onBackgroundTick;

    internal void SetBackgroundTick(Action onBackgroundTick) => _onBackgroundTick = onBackgroundTick;

    public TelescopeBuffer(
        IEntriesRepository repository,
        TelescopeOptions options,
        ILogger<TelescopeBuffer>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;

        var capacity = Math.Max(1, options.BufferCapacity);
        _channel = Channel.CreateBounded<TelescopeWorkItem>(new BoundedChannelOptions(capacity)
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

    /// <summary>Enqueues an entry without blocking. Increments <see cref="DroppedEntries"/> if full.</summary>
    public bool TryEnqueue(IncomingEntry entry)
    {
        if (_channel.Writer.TryWrite(new TelescopeWorkItem(entry, null)))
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

                await DrainAllAsync(stoppingToken).ConfigureAwait(false);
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

        // Best-effort final drain on shutdown.
        using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await DrainAllAsync(shutdownCts.Token).ConfigureAwait(false);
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
        var entries = new List<IncomingEntry>();
        var updates = new List<EntryUpdate>();
        var signals = new List<TaskCompletionSource>();
        var maxBatch = Math.Max(1, _options.ChunkSize);

        while (entries.Count + updates.Count < maxBatch && _channel.Reader.TryRead(out var item))
        {
            if (item.Entry is not null) entries.Add(item.Entry);
            if (item.Update is not null) updates.Add(item.Update);
            if (item.FlushSignal is not null) signals.Add(item.FlushSignal);
        }

        try
        {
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
        }
    }
}
