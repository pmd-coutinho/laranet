using System.Threading.Channels;
using LaraNet.Pulse.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Pulse.Ingest;

/// <summary>Ingest driver contract mirroring <c>Laravel\Pulse\Contracts\Ingest</c>.</summary>
public interface IPulseIngest
{
    Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default);
    Task TrimAsync(TimeSpan keep, CancellationToken ct = default);
    Task<int> DigestAsync(IPulseStorage storage, CancellationToken ct = default);
}

/// <summary>Direct-to-storage ingest driver (default, mirroring <c>StorageIngest</c>).</summary>
public sealed class StoragePulseIngest(IPulseStorage storage) : IPulseIngest
{
    public Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default) =>
        storage.StoreAsync(items, ct);

    public Task TrimAsync(TimeSpan keep, CancellationToken ct = default) =>
        storage.TrimAsync(keep, ct);

    public Task<int> DigestAsync(IPulseStorage _, CancellationToken ct = default) =>
        Task.FromResult(0);
}

/// <summary>No-op ingest driver (mirroring <c>NullIngest</c>).</summary>
public sealed class NullPulseIngest : IPulseIngest
{
    public Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default) => Task.CompletedTask;
    public Task TrimAsync(TimeSpan keep, CancellationToken ct = default) => Task.CompletedTask;
    public Task<int> DigestAsync(IPulseStorage storage, CancellationToken ct = default) => Task.FromResult(0);
}

internal readonly record struct PulseBufferItem(PulseItem? Item, TaskCompletionSource? FlushSignal = null);

/// <summary>
/// Bounded off-request-path Pulse buffer and background ingest loop.
/// Drops items with an atomic counter when full and swallows ingest/storage outages with log-once reporting
/// so Pulse never fails or delays application requests.
/// </summary>
public sealed class PulseBuffer : BackgroundService
{
    private readonly Channel<PulseBufferItem> _channel;
    private readonly IPulseIngest _ingest;
    private readonly PulseOptions _options;
    private readonly ILogger<PulseBuffer>? _logger;
    private Action<Exception>? _exceptionHandler;
    private long _droppedItems;
    private long _ingestErrors;
    private int _outageLogged;

    public PulseBuffer(
        IPulseIngest ingest,
        PulseOptions options,
        ILogger<PulseBuffer>? logger = null)
    {
        _ingest = ingest ?? throw new ArgumentNullException(nameof(ingest));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;

        var capacity = Math.Max(1, options.IngestBuffer);
        _channel = Channel.CreateBounded<PulseBufferItem>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public long DroppedItems => Interlocked.Read(ref _droppedItems);
    public long IngestErrors => Interlocked.Read(ref _ingestErrors);

    internal void SetExceptionHandler(Action<Exception>? handler) => _exceptionHandler = handler;

    internal void ReportException(Exception ex)
    {
        try { _exceptionHandler?.Invoke(ex); } catch { }
    }

    /// <summary>Enqueues an item without blocking. Increments <see cref="DroppedItems"/> if the buffer is full.</summary>
    public bool TryEnqueue(PulseItem item)
    {
        if (_channel.Writer.TryWrite(new PulseBufferItem(item)))
            return true;
        Interlocked.Increment(ref _droppedItems);
        return false;
    }

    /// <summary>Drains all currently buffered items to the configured ingest driver.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (ExecuteTask is null || ExecuteTask.IsCompleted)
        {
            await DrainAllAsync(ct).ConfigureAwait(false);
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _channel.Writer.WriteAsync(new PulseBufferItem(null, tcs), ct).ConfigureAwait(false);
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
                    // Interval tick elapsed.
                }

                await DrainAllAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Never crash the background ingest loop.
            }
        }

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
        var batch = new List<PulseItem>();
        var signals = new List<TaskCompletionSource>();
        var maxBatch = Math.Max(1, _options.ChunkSize);

        while (batch.Count < maxBatch && _channel.Reader.TryRead(out var item))
        {
            if (item.Item is not null) batch.Add(item.Item);
            if (item.FlushSignal is not null) signals.Add(item.FlushSignal);
        }

        try
        {
            if (batch.Count > 0)
            {
                await _ingest.IngestAsync(batch, ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _outageLogged, 0);

                var (chances, outOf) = _options.TrimLottery;
                if (chances > 0 && outOf > 0 && Random.Shared.Next(outOf) < chances)
                    await _ingest.TrimAsync(_options.TrimKeep, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _ingestErrors);
            try { _exceptionHandler?.Invoke(ex); } catch { }
            if (Interlocked.Exchange(ref _outageLogged, 1) == 0)
                _logger?.LogWarning(ex, "LaraNet Pulse ingest failed; subsequent errors will be suppressed until ingest recovers.");
        }
        finally
        {
            foreach (var signal in signals)
                signal.TrySetResult();
        }
    }
}
