using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Broadcasting;

/// <summary>A queued broadcast: Laravel's <c>BroadcastEvent</c> job.</summary>
/// <param name="Event">The event.</param>
/// <param name="Queue">The queue name (<c>broadcastQueue()</c>), informational in the in-process queue.</param>
/// <param name="Connections">The connections, or null for the event's own.</param>
public sealed record QueuedBroadcast(IShouldBroadcast Event, string? Queue, IReadOnlyList<string?>? Connections)
{
    /// <summary>How many times the job has been attempted.</summary>
    public int Attempts { get; set; }
}

/// <summary>Where <c>Broadcast::queue</c> puts events that are not broadcast now.</summary>
public interface IBroadcastQueue
{
    ValueTask EnqueueAsync(QueuedBroadcast broadcast, CancellationToken cancellationToken = default);
}

/// <summary>
/// The in-process broadcast queue: a bounded channel in memory, drained by <see cref="BroadcastQueueWorker"/>.
/// It is not durable: jobs still queued are lost when the process stops or crashes. LaraNet has no framework-level
/// durable queue yet (the PoC's queued broadcasts, such as <c>PostPublished</c>, go through this queue too), so the
/// worker logs a warning at startup. An app that cannot lose a broadcast registers its own durable
/// <see cref="IBroadcastQueue"/>, or broadcasts with <c>BroadcastNowAsync</c> from its own durable job. Broadcasts
/// are best effort: when the queue stays full for <see cref="BroadcastingOptions.QueueFullWait"/>, the job is
/// dropped and logged rather than blocking the request that sent it.
/// </summary>
public sealed class BackgroundBroadcastQueue : IBroadcastQueue
{
    private readonly Channel<QueuedBroadcast> _channel;
    private readonly TimeSpan _fullWait;
    private readonly ILogger? _logger;
    private long _dropped;

    public BackgroundBroadcastQueue(BroadcastingOptions options, ILogger<BackgroundBroadcastQueue>? logger = null)
    {
        _channel = System.Threading.Channels.Channel.CreateBounded<QueuedBroadcast>(new BoundedChannelOptions(Math.Max(1, options.QueueCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        _fullWait = options.QueueFullWait;
        _logger = logger;
    }

    /// <summary>Jobs dropped because the queue stayed full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Queues the job; waits at most <see cref="BroadcastingOptions.QueueFullWait"/> for room, then drops it (logged).</summary>
    public async ValueTask EnqueueAsync(QueuedBroadcast broadcast, CancellationToken cancellationToken = default)
    {
        if (_channel.Writer.TryWrite(broadcast))
            return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(_fullWait);
        try
        {
            await _channel.Writer.WriteAsync(broadcast, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref _dropped);
            _logger?.LogWarning("The broadcast queue stayed full for {Wait}; broadcast {Event} was dropped", _fullWait, BroadcastManager.EventName(broadcast.Event));
        }
    }

    internal ChannelReader<QueuedBroadcast> Reader => _channel.Reader;

    internal bool TryRequeue(QueuedBroadcast broadcast) => _channel.Writer.TryWrite(broadcast);

    internal void Complete() => _channel.Writer.TryComplete();
}

/// <summary>
/// Runs queued broadcasts: each is tried <see cref="IBroadcastRetry.Tries"/> times (default 1) with its backoff,
/// then <see cref="IBroadcastFailed.Failed"/> is called and the error logged (Laravel's failed job).
/// </summary>
public sealed class BroadcastQueueWorker(BackgroundBroadcastQueue queue, IBroadcastManager manager, ILogger<BroadcastQueueWorker>? logger = null, IBroadcastQueue? registeredQueue = null)
    : BackgroundService
{
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The startup warning, when queued broadcasts go to the in-memory queue.</summary>
    internal const string InMemoryWarning =
        "Queued broadcasts use the in-memory queue: jobs not yet run are lost if the process stops or crashes. "
        + "LaraNet has no durable queue yet; register a durable IBroadcastQueue, or broadcast events that must not be lost with BroadcastNowAsync from a durable job.";

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (registeredQueue is null || ReferenceEquals(registeredQueue, queue))
            logger?.LogWarning(InMemoryWarning);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                await RunAsync(job, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _drained.TrySetResult();
        }
    }

    /// <summary>Runs one job (exposed for tests and for apps that drain the queue themselves).</summary>
    public async Task RunAsync(QueuedBroadcast job, CancellationToken cancellationToken)
    {
        var tries = Math.Max(1, (job.Event as IBroadcastRetry)?.Tries ?? 1);
        while (true)
        {
            job.Attempts++;
            try
            {
                await manager.BroadcastNowAsync(job.Event, job.Connections, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                if (job.Attempts < tries)
                {
                    var backoff = (job.Event as IBroadcastRetry)?.Backoff ?? TimeSpan.Zero;
                    logger?.LogWarning(error, "Broadcast {Event} failed (attempt {Attempt} of {Tries}); retrying", BroadcastManager.EventName(job.Event), job.Attempts, tries);
                    if (backoff > TimeSpan.Zero)
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                logger?.LogError(error, "Broadcast {Event} failed after {Tries} attempts", BroadcastManager.EventName(job.Event), job.Attempts);
                if (job.Event is IBroadcastFailed failed)
                {
                    try
                    {
                        failed.Failed(error);
                    }
                    catch (Exception callback)
                    {
                        logger?.LogError(callback, "The failed() callback of {Event} threw", BroadcastManager.EventName(job.Event));
                    }
                }
                return;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        // Let queued jobs finish within the host's shutdown window before cancelling.
        var drained = _drained.Task;
        if (ExecuteTask is not null)
            await Task.WhenAny(drained, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
