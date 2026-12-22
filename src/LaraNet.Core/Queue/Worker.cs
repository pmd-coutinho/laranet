using System.Diagnostics;
using System.Runtime.InteropServices;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue;

/// <summary>What the worker does when a job runs past its timeout.</summary>
public enum WorkerTimeoutBehavior
{
    /// <summary>
    /// Laravel's behavior: fail the job if it should fail, raise <c>JobTimedOut</c> and end the process with exit
    /// code 1, so a supervisor starts a fresh one. A job that may run again stays reserved and is retried after
    /// <c>retry_after</c>. The default for <c>queue:work</c>.
    /// </summary>
    ExitProcess,

    /// <summary>
    /// For a worker inside the application process (development and small apps; run <c>queue:work</c> in
    /// production): the same failure rules and event, then the job's cancellation token is cancelled. .NET cannot
    /// kill a thread, so a job that ignores its token keeps running in the background. Until it returns, its
    /// reservation is kept (renewed well within <c>retry_after</c>), so no other worker runs it at the same time, and
    /// its DI scope stays alive. When it returns, it is deleted, released or failed as usual. A worker takes no new job
    /// while <see cref="WorkerOptions.MaxAbandonedJobs"/> such jobs are still running.
    /// </summary>
    AbandonJob,
}

/// <summary>Why a worker stopped (Laravel's <c>WorkerStopReason</c>).</summary>
public enum WorkerStopReason
{
    Interrupted,
    LostConnection,
    MaxJobsExceeded,
    MaxMemoryExceeded,
    MaxTimeExceeded,
    QueueEmpty,
    QueueEmptyFor,
    ReceivedRestartSignal,
    TimedOut,
}

/// <summary>The worker's options (Laravel's <c>WorkerOptions</c> and the <c>queue:work</c> flags).</summary>
public sealed class WorkerOptions
{
    /// <summary>The worker name (<c>--name</c>).</summary>
    public string Name { get; set; } = "default";

    /// <summary>Seconds before retrying a job that threw, comma-separated per attempt (<c>--backoff</c>).</summary>
    public string Backoff { get; set; } = "0";

    /// <summary>Managed memory limit in megabytes (<c>--memory</c>); the worker stops with exit code 12 above it.</summary>
    public int Memory { get; set; } = 128;

    /// <summary>Seconds a job may run (<c>--timeout</c>); 0 is no limit.</summary>
    public int Timeout { get; set; } = 60;

    /// <summary>Seconds to sleep when no job is available (<c>--sleep</c>); fractions are allowed.</summary>
    public double Sleep { get; set; } = 3;

    /// <summary>Attempts allowed when the job does not say (<c>--tries</c>); 0 is unlimited.</summary>
    public int MaxTries { get; set; } = 1;

    /// <summary>Run even in maintenance mode (<c>--force</c>).</summary>
    public bool Force { get; set; }

    /// <summary>Stop when the queue is empty (<c>--stop-when-empty</c>).</summary>
    public bool StopWhenEmpty { get; set; }

    /// <summary>Stop after the queue has been empty this many seconds (<c>--stop-when-empty-for</c>).</summary>
    public int StopWhenEmptyFor { get; set; }

    /// <summary>Stop after this many jobs (<c>--max-jobs</c>); 0 is no limit.</summary>
    public int MaxJobs { get; set; }

    /// <summary>Stop after this many seconds (<c>--max-time</c>); 0 is no limit.</summary>
    public int MaxTime { get; set; }

    /// <summary>Seconds to rest between jobs (<c>--rest</c>).</summary>
    public double Rest { get; set; }

    /// <summary>What a timeout does (LaraNet).</summary>
    public WorkerTimeoutBehavior TimeoutBehavior { get; set; } = WorkerTimeoutBehavior.ExitProcess;

    /// <summary>Handle SIGTERM, SIGINT and SIGQUIT (finish the job, then stop), SIGUSR2 (pause) and SIGCONT (resume).</summary>
    public bool HandleSignals { get; set; } = true;

    /// <summary>
    /// With <see cref="WorkerTimeoutBehavior.AbandonJob"/>: how many timed-out jobs that ignore their token may keep
    /// running in the background before the worker stops taking jobs until one returns. 0 waits for each timed-out
    /// job before taking the next.
    /// </summary>
    public int MaxAbandonedJobs { get; set; } = 1;
}

/// <summary>
/// Timed-out jobs still running in the background (<see cref="WorkerTimeoutBehavior.AbandonJob"/>). One instance per
/// worker; the in-process service keeps it across the worker's restarts so the bound holds.
/// </summary>
public sealed class AbandonedJobs
{
    private readonly List<Task> _running = [];

    /// <summary>How many are still running.</summary>
    public int Count
    {
        get
        {
            lock (_running)
                return _running.Count;
        }
    }

    internal void Add(Task run)
    {
        lock (_running)
            _running.Add(run);
        _ = run.ContinueWith(t =>
        {
            lock (_running)
                _running.Remove(t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Waits until one of them returns, or <paramref name="timeout"/> passes.</summary>
    internal Task WaitAnyAsync(TimeSpan timeout)
    {
        Task[] running;
        lock (_running)
            running = [.. _running];
        return running.Length == 0 ? Task.CompletedTask : Task.WhenAny(Task.WhenAny(running), Task.Delay(timeout));
    }
}

/// <summary>
/// The queue worker (Laravel's <c>Illuminate\Queue\Worker</c>): reserves jobs from the listed queues in priority
/// order, runs each in its own DI scope with its timeout, retries with backoff, fails jobs that ran out of attempts
/// or time and stores them, and stops on the <c>queue:work</c> limits, the restart signal or a termination signal.
/// </summary>
public sealed class QueueWorker
{
    public const int ExitSuccess = 0;
    public const int ExitError = 1;
    public const int ExitMemoryLimit = 12;

    /// <summary>The cache key holding the time of the last <c>queue:restart</c>.</summary>
    public const string RestartKey = "illuminate:queue:restart";

    private readonly IServiceProvider _root;
    private readonly QueueManager _manager;
    private readonly IEventDispatcher? _events;
    private readonly IFailedJobProvider? _failer;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly QueueSignal? _signal;
    private readonly CacheRepository? _cache;
    private volatile bool _shouldQuit;
    private volatile bool _paused;
    private CancellationTokenSource? _wake;

    public QueueWorker(IServiceProvider root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _manager = root.GetRequiredService<QueueManager>();
        _events = root.GetService<IEventDispatcher>();
        _failer = root.GetService<IFailedJobProvider>();
        _logger = root.GetService<ILogger<QueueWorker>>();
        _time = root.GetService<TimeProvider>() ?? TimeProvider.System;
        _signal = root.GetService<QueueSignal>();
        _cache = root.GetService<CacheManager>()?.Store();
        // Laravel's QueueServiceProvider hands the worker $app->isDownForMaintenance(): while the application is down
        // (artisan down), the daemon takes no jobs unless --force is given.
        if (root.GetService<Maintenance.IMaintenanceMode>() is { } maintenance)
            IsDownForMaintenance = maintenance.Active;
    }

    /// <summary>True once the worker was asked to stop after the current job.</summary>
    public bool ShouldQuit
    {
        get => _shouldQuit;
        set
        {
            _shouldQuit = value;
            if (value)
                _wake?.Cancel();
        }
    }

    /// <summary>True while paused by SIGUSR2.</summary>
    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    /// <summary>Timed-out jobs of this worker still running in the background.</summary>
    public AbandonedJobs Abandoned { get; set; } = new();

    /// <summary>Called instead of ending the process (tests); receives the exit status.</summary>
    public Action<int>? ExitOverride { get; set; }

    /// <summary>Is the app in maintenance mode (<c>isDownForMaintenance</c>)? The registered <c>IMaintenanceMode</c> by default.</summary>
    public Func<bool> IsDownForMaintenance { get; set; } = static () => false;

    private long Now() => _time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>Monotonic seconds for the worker's own limits (Laravel uses <c>hrtime(true) / 1e9</c>).</summary>
    private double Monotonic() => _time.GetTimestamp() / (double)_time.TimestampFrequency;

    /// <summary>
    /// Runs jobs until a stop condition (Laravel's <c>daemon()</c>); returns the exit status.
    /// <paramref name="stoppingToken"/> asks for a graceful stop: the current job finishes first.
    /// <paramref name="hardStopToken"/> cancels the running job's token.
    /// </summary>
    public async Task<int> DaemonAsync(string? connectionName, string? queue, WorkerOptions options, CancellationToken stoppingToken = default, CancellationToken hardStopToken = default)
    {
        connectionName ??= _manager.DefaultConnection;
        var connection = _manager.Connection(connectionName);
        queue ??= connection.DefaultQueue;
        using var signals = options.HandleSignals ? ListenForSignals() : null;
        using var graceful = stoppingToken.Register(() => ShouldQuit = true);

        var lastRestart = await GetTimestampOfLastQueueRestartAsync().ConfigureAwait(false);
        var startTime = Monotonic();
        var jobsProcessed = 0;
        var lastJobProcessedAt = startTime;
        _events?.DispatchIfListened(new WorkerStarting(connectionName, queue, options));

        while (true)
        {
            if (!DaemonShouldRun(options, connectionName, queue))
            {
                await SleepAsync(options.Sleep > 0 ? options.Sleep : 1, wakeOnPush: false).ConfigureAwait(false);
                if (await StopIfNecessaryAsync(options, lastRestart, startTime, jobsProcessed, null, lastJobProcessedAt).ConfigureAwait(false) is { } paused)
                    return Stop(paused.Status, options, paused.Reason);
                continue;
            }

            if (options.TimeoutBehavior == WorkerTimeoutBehavior.AbandonJob && options.MaxAbandonedJobs > 0 && Abandoned.Count >= options.MaxAbandonedJobs)
            {
                // Take no new job while too many timed-out ones still run.
                await Abandoned.WaitAnyAsync(TimeSpan.FromSeconds(Math.Max(options.Sleep, 0.1))).ConfigureAwait(false);
                if (ShouldQuit)
                    return Stop(ExitSuccess, options, WorkerStopReason.Interrupted);
                continue;
            }

            var job = await GetNextJobAsync(connection, queue).ConfigureAwait(false);
            if (job is not null)
            {
                jobsProcessed++;
                var timedOut = await RunJobAsync(job, connectionName, options, hardStopToken).ConfigureAwait(false);
                if (timedOut)
                {
                    if (options.TimeoutBehavior == WorkerTimeoutBehavior.ExitProcess)
                        return Kill(ExitError, options);
                }
                lastJobProcessedAt = Monotonic();
                if (options.Rest > 0)
                    await SleepAsync(options.Rest, wakeOnPush: false).ConfigureAwait(false);
            }
            else if (!ShouldQuit && !options.StopWhenEmpty)
            {
                await SleepAsync(options.Sleep, wakeOnPush: true).ConfigureAwait(false);
            }

            if (await StopIfNecessaryAsync(options, lastRestart, startTime, jobsProcessed, job, lastJobProcessedAt).ConfigureAwait(false) is { } stop)
                return Stop(stop.Status, options, stop.Reason);
        }
    }

    private bool DaemonShouldRun(WorkerOptions options, string connectionName, string queue)
    {
        if (IsDownForMaintenance() && !options.Force)
            return false;
        if (_paused)
            return false;
        return _events is not EventDispatcher dispatcher || dispatcher.Until(new Looping(connectionName, queue)) is not false;
    }

    private async ValueTask<(int Status, WorkerStopReason Reason)?> StopIfNecessaryAsync(WorkerOptions options, long? lastRestart, double startTime, int jobsProcessed, QueuedJob? job, double lastJobProcessedAt)
    {
        if (ShouldQuit)
            return (ExitSuccess, WorkerStopReason.Interrupted);
        if (MemoryExceeded(options.Memory))
            return (ExitMemoryLimit, WorkerStopReason.MaxMemoryExceeded);
        if (await QueueShouldRestartAsync(lastRestart).ConfigureAwait(false))
            return (ExitSuccess, WorkerStopReason.ReceivedRestartSignal);
        if (options.StopWhenEmpty && job is null)
            return (ExitSuccess, WorkerStopReason.QueueEmpty);
        if (options.StopWhenEmptyFor > 0 && job is null && Monotonic() - lastJobProcessedAt >= options.StopWhenEmptyFor)
            return (ExitSuccess, WorkerStopReason.QueueEmptyFor);
        if (options.MaxTime > 0 && Monotonic() - startTime >= options.MaxTime)
            return (ExitSuccess, WorkerStopReason.MaxTimeExceeded);
        if (options.MaxJobs > 0 && jobsProcessed >= options.MaxJobs)
            return (ExitSuccess, WorkerStopReason.MaxJobsExceeded);
        return null;
    }

    /// <summary>Managed heap in megabytes against the limit (Laravel compares PHP's memory usage).</summary>
    public static bool MemoryExceeded(int memoryLimitMb) => memoryLimitMb > 0 && GC.GetTotalMemory(false) / 1024 / 1024 >= memoryLimitMb;

    /// <summary>Processes the next job, or sleeps when there is none (<c>runNextJob()</c>, <c>queue:work --once</c>).</summary>
    public async Task RunNextJobAsync(string? connectionName, string? queue, WorkerOptions options, CancellationToken hardStopToken = default)
    {
        connectionName ??= _manager.DefaultConnection;
        var connection = _manager.Connection(connectionName);
        var job = await GetNextJobAsync(connection, queue ?? connection.DefaultQueue).ConfigureAwait(false);
        if (job is null)
        {
            await SleepAsync(options.Sleep, wakeOnPush: true).ConfigureAwait(false);
            return;
        }
        var timedOut = await RunJobAsync(job, connectionName, options, hardStopToken).ConfigureAwait(false);
        if (timedOut && options.TimeoutBehavior == WorkerTimeoutBehavior.ExitProcess)
            Kill(ExitError, options);
    }

    /// <summary>Reserves a job from the first queue of <paramref name="queues"/> (comma-separated, highest priority first) that has one.</summary>
    public async Task<QueuedJob?> GetNextJobAsync(IQueue connection, string queues)
    {
        _events?.DispatchIfListened(new JobPopping(connection.ConnectionName));
        try
        {
            foreach (var queue in queues.Split(','))
            {
                if (await QueuePausedAsync(connection.ConnectionName, queue).ConfigureAwait(false))
                    continue;
                if (await connection.PopAsync(queue).ConfigureAwait(false) is { } job)
                {
                    _events?.DispatchIfListened(new JobPopped(connection.ConnectionName, job));
                    return job;
                }
            }
        }
        catch (Exception error)
        {
            _logger?.LogError(error, "The worker could not reserve a job on {Connection}", connection.ConnectionName);
            await SleepAsync(1, wakeOnPush: false).ConfigureAwait(false);
        }
        return null;
    }

    private async ValueTask<bool> QueuePausedAsync(string connection, string queue)
    {
        if (_cache is null)
            return false;
        try
        {
            return await _manager.IsPausedAsync(connection, queue).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _logger?.LogWarning(error, "Could not read the paused state of {Queue}", queue);
            return false;
        }
    }

    /// <summary>
    /// Runs one job in a new DI scope with its timeout; returns true when it timed out. Exceptions are logged, as
    /// Laravel's <c>runJob</c> reports them.
    /// </summary>
    public async Task<bool> RunJobAsync(QueuedJob job, string connectionName, WorkerOptions options, CancellationToken hardStopToken = default)
    {
        // The scope and the token live exactly as long as the job's handler, even past a timeout.
        var scope = _root.CreateAsyncScope();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(hardStopToken);
        job.Services = scope.ServiceProvider;
        job.FailedJobs = _failer;
        job.CancellationToken = cancellation.Token;

        var run = ProcessAndReportAsync(connectionName, job, options, hardStopToken);
        var lifetime = EndRunAsync(run, scope, cancellation);
        var timeout = job.Timeout ?? options.Timeout;
        if (timeout <= 0)
        {
            await lifetime.ConfigureAwait(false);
            return false;
        }

        Task completed;
        using (var timer = CancellationTokenSource.CreateLinkedTokenSource(hardStopToken))
        {
            completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(timeout), _time, timer.Token)).ConfigureAwait(false);
            await timer.CancelAsync().ConfigureAwait(false);
        }
        if (completed == run || run.IsCompleted || hardStopToken.IsCancellationRequested)
        {
            await lifetime.ConfigureAwait(false);
            return false;
        }

        // Timed out (Laravel's SIGALRM handler).
        job.TimedOut = true;
        var error = TimeoutExceededException.ForJob(job);
        var keepReserved = options.TimeoutBehavior == WorkerTimeoutBehavior.AbandonJob
            ? KeepReservedAsync(job, lifetime)
            : Task.CompletedTask;
        try
        {
            await MarkJobAsFailedIfWillExceedMaxAttemptsAsync(job, options.MaxTries, error).ConfigureAwait(false);
            await MarkJobAsFailedIfWillExceedMaxExceptionsAsync(job, error).ConfigureAwait(false);
            if (job.ShouldFailOnTimeout && !job.HasFailed)
                await job.FailAsync(error).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _logger?.LogError(failure, "Failing the timed-out job {Job} threw", job.ResolveName());
        }
        _events?.DispatchIfListened(new JobTimedOut(connectionName, job));
        _logger?.LogError(error, "{Job} has timed out after {Timeout} seconds", job.ResolveName(), timeout);
        await cancellation.CancelAsync().ConfigureAwait(false);
        if (options.TimeoutBehavior == WorkerTimeoutBehavior.AbandonJob)
        {
            // Give a cooperative job a moment to stop. One that ignores its token keeps its reservation and its scope
            // until it returns; the worker counts it against MaxAbandonedJobs.
            await Task.WhenAny(lifetime, Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System)).ConfigureAwait(false);
            if (!lifetime.IsCompleted)
            {
                _logger?.LogWarning("{Job} ignored its cancellation; it keeps running in the background and stays reserved until it returns", job.ResolveName());
                if (options.MaxAbandonedJobs <= 0)
                    await lifetime.ConfigureAwait(false);
                else
                    Abandoned.Add(lifetime);
            }
            _ = keepReserved;
        }
        return true;
    }

    /// <summary>Disposes the job's token and scope once its handler has returned.</summary>
    private static async Task EndRunAsync(Task run, AsyncServiceScope scope, CancellationTokenSource cancellation)
    {
        try
        {
            await run.ConfigureAwait(false);
        }
        finally
        {
            cancellation.Dispose();
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Renews a timed-out job's reservation until its handler returns, so that no other worker reserves it while it
    /// still runs: at once, then every third of the <see cref="QueuedJob.ReservationLifetime"/> less a second (at least every second).
    /// A reservation that is renewed is protected for about the lifetime minus one second (stamps are whole seconds), so a lifetime
    /// below 3 seconds cannot protect a long job whatever the renewal interval is.
    /// </summary>
    private async Task KeepReservedAsync(QueuedJob job, Task lifetime)
    {
        if (job.ReservationLifetime is not { } seconds)
            return;
        // Reservations are stamped in whole seconds and a job is expired once the stamp is `lifetime` seconds old, so a renewal protects
        // the job for about (lifetime - 1) s. Renew every third of that, at least once a second. The interval is only shorter than the
        // old one-second floor from a lifetime of 4 s up; at 1-3 s it stays at one second, and a lifetime below 3 s cannot protect a long job.
        var every = TimeSpan.FromSeconds(Math.Max(1, (seconds - 1) / 3.0));
        while (!lifetime.IsCompleted && !job.IsDeletedOrReleased)
        {
            try
            {
                if (!await job.RenewReservationAsync().ConfigureAwait(false) && !job.IsDeletedOrReleased && !job.HasFailed)
                {
                    _logger?.LogWarning("The reservation of the timed-out job {Job} was lost before it returned", job.ResolveName());
                    return;
                }
            }
            catch (Exception error)
            {
                _logger?.LogWarning(error, "Could not renew the reservation of {Job}", job.ResolveName());
            }
            await Task.WhenAny(lifetime, Task.Delay(every, _time)).ConfigureAwait(false);
        }
    }

    private async Task ProcessAndReportAsync(string connectionName, QueuedJob job, WorkerOptions options, CancellationToken hardStopToken)
    {
        await Task.Yield();
        try
        {
            await ProcessAsync(connectionName, job, options, hardStopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.CancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning("{Job} was cancelled", job.ResolveName());
        }
        catch (Exception error)
        {
            _logger?.LogError(error, "{Job} failed", job.ResolveName());
        }
    }

    /// <summary>
    /// Runs one reserved job (Laravel's <c>process()</c>): fails it at once if it already used its attempts, fires it,
    /// and on an exception fails it when it will run out of attempts or exceptions, otherwise releases it with its
    /// backoff. Rethrows the job's exception.
    /// </summary>
    /// <remarks>
    /// A job that a shutdown stopped (<paramref name="hardStopToken"/> cancelled it, not a timeout) is put back
    /// without counting the attempt, so a job on its last attempt is not failed because the host stopped.
    /// </remarks>
    public async Task ProcessAsync(string connectionName, QueuedJob job, WorkerOptions options, CancellationToken hardStopToken = default)
    {
        var exceptionOccurred = false;
        var trackDuration = Diagnostics.LaraNetMetrics.QueueJobDuration.Enabled;
        var startTs = trackDuration ? Stopwatch.GetTimestamp() : 0;
        try
        {
            // M25: Laravel's JobProcessing listener: the job's own Context, from its payload, never the previous
            // job's. A context the safe subset cannot read fails the job like any other exception.
            Logging.Context.EnterJob(job.Payload);
            _events?.DispatchIfListened(new JobProcessing(connectionName, job));
            await MarkJobAsFailedIfAlreadyExceedsMaxAttemptsAsync(job, options.MaxTries).ConfigureAwait(false);
            if (job.IsDeleted)
            {
                _events?.DispatchIfListened(new JobProcessed(connectionName, job));
                if (trackDuration)
                    Diagnostics.LaraNetMetrics.RecordQueueJob(job.Queue, "processed", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
                return;
            }
            await job.FireAsync().ConfigureAwait(false);
            _events?.DispatchIfListened(new JobProcessed(connectionName, job));
            if (trackDuration)
                Diagnostics.LaraNetMetrics.RecordQueueJob(job.Queue, "processed", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (hardStopToken.IsCancellationRequested && !job.TimedOut && !job.IsDeletedOrReleased && !job.HasFailed)
        {
            exceptionOccurred = true;
            await job.ReleaseUnattemptedAsync().ConfigureAwait(false);
            if (trackDuration)
                Diagnostics.LaraNetMetrics.RecordQueueJob(job.Queue, "interrupted", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
            throw;
        }
        catch (Exception error)
        {
            exceptionOccurred = true;
            await HandleJobExceptionAsync(connectionName, job, options, error).ConfigureAwait(false);
            if (trackDuration)
                Diagnostics.LaraNetMetrics.RecordQueueJob(job.Queue, job.HasFailed ? "failed" : "retried", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
            throw;
        }
        finally
        {
            _events?.DispatchIfListened(new JobAttempted(connectionName, job, exceptionOccurred));
        }
    }

    private async Task HandleJobExceptionAsync(string connectionName, QueuedJob job, WorkerOptions options, Exception error)
    {
        try
        {
            if (!job.HasFailed)
            {
                await MarkJobAsFailedIfWillExceedMaxAttemptsAsync(job, options.MaxTries, error).ConfigureAwait(false);
                await MarkJobAsFailedIfWillExceedMaxExceptionsAsync(job, error).ConfigureAwait(false);
            }
            if (job.HasFailed)
                Diagnostics.LaraNetMetrics.RecordQueueFailure(job.Queue);
            _events?.DispatchIfListened(new JobExceptionOccurred(connectionName, job, error));
        }
        finally
        {
            if (!job.IsDeleted && !job.IsReleased && !job.HasFailed)
            {
                var backoff = CalculateBackoff(job, options);
                await job.ReleaseAsync(backoff).ConfigureAwait(false);
                Diagnostics.LaraNetMetrics.RecordQueueRetry(job.Queue);
                _events?.DispatchIfListened(new JobReleasedAfterException(connectionName, job, backoff));
            }
        }
    }

    /// <summary>Fails a job that already used its attempts or passed its <c>retryUntil</c>, and throws (<c>markJobAsFailedIfAlreadyExceedsMaxAttempts</c>).</summary>
    private async Task MarkJobAsFailedIfAlreadyExceedsMaxAttemptsAsync(QueuedJob job, int maxTries)
    {
        var tries = job.MaxTries ?? maxTries;
        var retryUntil = job.RetryUntil;
        if (retryUntil is { } until && Now() <= until)
            return;
        if (retryUntil is null && (tries == 0 || job.Attempts <= tries))
            return;
        var error = MaxAttemptsExceededException.ForJob(job);
        await job.FailAsync(error).ConfigureAwait(false);
        throw error;
    }

    private async Task MarkJobAsFailedIfWillExceedMaxAttemptsAsync(QueuedJob job, int maxTries, Exception error)
    {
        var tries = job.MaxTries ?? maxTries;
        if (job.RetryUntil is { } until && until <= Now())
            await job.FailAsync(error).ConfigureAwait(false);
        if (job.RetryUntil is null && tries > 0 && job.Attempts >= tries && !job.HasFailed)
            await job.FailAsync(error).ConfigureAwait(false);
    }

    private async Task MarkJobAsFailedIfWillExceedMaxExceptionsAsync(QueuedJob job, Exception error)
    {
        if (_cache is null || job.Uuid is not { } uuid || job.MaxExceptions is not { } maxExceptions || job.HasFailed)
            return;
        var key = "job-exceptions:" + uuid;
        if (!await _cache.HasAsync(key).ConfigureAwait(false))
            await _cache.PutAsync(key, 0, TimeSpan.FromDays(1)).ConfigureAwait(false);
        if (maxExceptions <= await _cache.IncrementAsync(key).ConfigureAwait(false))
        {
            await _cache.ForgetAsync(key).ConfigureAwait(false);
            await job.FailAsync(error).ConfigureAwait(false);
        }
    }

    /// <summary>The backoff for the attempt just made: the job's, else the worker's; the last entry repeats (<c>calculateBackoff</c>).</summary>
    public static int CalculateBackoff(QueuedJob job, WorkerOptions options)
    {
        var parts = (job.Backoff ?? options.Backoff).Split(',');
        var index = job.Attempts - 1;
        var value = index >= 0 && index < parts.Length ? parts[index] : parts[^1];
        return int.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;
    }

    private async ValueTask<long?> GetTimestampOfLastQueueRestartAsync()
    {
        if (_cache is null)
            return null;
        try
        {
            return await _cache.GetAsync<long?>(RestartKey).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async ValueTask<bool> QueueShouldRestartAsync(long? lastRestart)
        => _cache is not null && await GetTimestampOfLastQueueRestartAsync().ConfigureAwait(false) != lastRestart;

    private int Stop(int status, WorkerOptions options, WorkerStopReason reason)
    {
        _events?.DispatchIfListened(new WorkerStopping(status, options, reason));
        return status;
    }

    /// <summary>Ends the process (Laravel's <c>kill()</c>), unless <see cref="ExitOverride"/> is set.</summary>
    private int Kill(int status, WorkerOptions options)
    {
        _events?.DispatchIfListened(new WorkerStopping(status, options, WorkerStopReason.TimedOut));
        if (ExitOverride is { } exit)
        {
            exit(status);
            return status;
        }
        Console.Out.Flush();
        Console.Error.Flush();
        Environment.Exit(status);
        return status;
    }

    private async Task SleepAsync(double seconds, bool wakeOnPush)
    {
        if (seconds <= 0 || ShouldQuit)
            return;
        using var wake = new CancellationTokenSource();
        _wake = wake;
        try
        {
            var delay = TimeSpan.FromSeconds(seconds);
            if (wakeOnPush && _signal is not null)
                await _signal.WaitAsync(delay, wake.Token).ConfigureAwait(false);
            else
                await Task.Delay(delay, wake.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _wake = null;
        }
    }

    private IDisposable? ListenForSignals()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return null;
        var registrations = new List<PosixSignalRegistration>();
        void Quit(PosixSignalContext context)
        {
            context.Cancel = true;
            ShouldQuit = true;
        }
        registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, Quit));
        registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, Quit));
        registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Quit));
        registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGCONT, _ => Paused = false));
        // SIGUSR2 (12 on Linux, 31 on macOS) pauses, as in Laravel.
        registrations.Add(PosixSignalRegistration.Create((PosixSignal)(OperatingSystem.IsLinux() ? 12 : 31), context =>
        {
            context.Cancel = true;
            Paused = true;
        }));
        return new Registrations(registrations);
    }

    private sealed class Registrations(List<PosixSignalRegistration> items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
                item.Dispose();
        }
    }

    /// <summary>Signals every worker to stop after its current job (<c>queue:restart</c>).</summary>
    public static async ValueTask RestartAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var cache = services.GetService<CacheManager>()?.Store()
            ?? throw new InvalidOperationException("queue:restart needs a cache shared by the workers: call services.AddCache(...).");
        var time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        // Laravel stores the second; a restart within the same second as the last one would not be seen, so store milliseconds.
        await cache.ForeverAsync(RestartKey, time.GetUtcNow().ToUnixTimeMilliseconds(), ct).ConfigureAwait(false);
    }
}
