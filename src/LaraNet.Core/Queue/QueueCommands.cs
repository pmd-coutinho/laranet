using System.Globalization;
using LaraNet.Core.Events;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue;

/// <summary>Where and how an in-process worker runs.</summary>
public sealed class QueueWorkerServiceOptions
{
    /// <summary>The connection; null is the default.</summary>
    public string? Connection { get; set; }

    /// <summary>The queues, comma-separated, highest priority first; null is the connection's default.</summary>
    public string? Queue { get; set; }

    /// <summary>How many workers run side by side in this process.</summary>
    public int Workers { get; set; } = 1;

    /// <summary>
    /// The worker options. In-process defaults differ from <c>queue:work</c>: a timed-out job is abandoned instead of
    /// exiting the process (it stays reserved until it returns, and at most
    /// <see cref="WorkerOptions.MaxAbandonedJobs"/> run in the background per worker), signals are left to the host,
    /// and there is no memory limit, because the heap is the whole application's, not the worker's.
    /// </summary>
    public WorkerOptions Options { get; set; } = new() { TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob, HandleSignals = false, Memory = 0 };

    /// <summary>Wait before starting a worker again after it stopped on its own (restart signal, limits).</summary>
    public TimeSpan RestartDelay { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Runs queue workers inside the application process (a hosted service), for development and small apps. In
/// production run <c>queue:work</c> as separate processes under a supervisor, as Laravel does: a job that times out
/// there ends its process, while here a job that ignores its cancellation keeps running in the background (kept
/// reserved, so never run twice at once) and holds memory and a thread until it returns. Stopping the host stops each
/// worker after its current job; the job's token is cancelled only if the host's shutdown time runs out, and a job
/// stopped that way goes back to the queue without using its attempt. Like the process supervisor Laravel relies on, the service
/// starts a worker again when it stops on its own (<c>queue:restart</c>, <c>MaxJobs</c>, <c>MaxTime</c>, memory)
/// while the host is still running; with <c>StopWhenEmpty</c> it does not.
/// </summary>
public sealed class QueueWorkerService(IServiceProvider services, QueueWorkerServiceOptions options) : IHostedService
{
    private readonly CancellationTokenSource _graceful = new();
    private readonly CancellationTokenSource _hard = new();
    private Task[] _running = [];

    /// <summary>What these workers run.</summary>
    public QueueWorkerServiceOptions Options => options;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _running = [.. Enumerable.Range(0, Math.Max(1, options.Workers)).Select(i => Task.Run(async () =>
        {
            // Kept across restarts, so a worker started again still counts the jobs its predecessor abandoned.
            var abandoned = new AbandonedJobs();
            while (!_graceful.IsCancellationRequested)
            {
                var worker = new QueueWorker(services) { Abandoned = abandoned };
                try
                {
                    await worker.DaemonAsync(options.Connection, options.Queue, options.Options, _graceful.Token, _hard.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    services.GetService<ILogger<QueueWorkerService>>()?.LogError(error, "Queue worker {Index} stopped with an error", i);
                }
                if (options.Options.StopWhenEmpty)
                    break;
                try
                {
                    await Task.Delay(options.RestartDelay, _graceful.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }))];
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _graceful.CancelAsync().ConfigureAwait(false);
        using var hard = cancellationToken.Register(() => _hard.Cancel());
        await Task.WhenAll(_running).ConfigureAwait(false);
    }
}

public static class QueueWorkerServiceCollectionExtensions
{
    /// <summary>Runs queue workers in this process while the application runs.</summary>
    public static IServiceCollection AddQueueWorker(this IServiceCollection services, Action<QueueWorkerServiceOptions>? configure = null)
    {
        var options = new QueueWorkerServiceOptions();
        configure?.Invoke(options);
        services.AddSingleton<IHostedService>(sp => new QueueWorkerService(sp, options));
        return services;
    }
}

/// <summary>
/// The Artisan queue commands: <c>queue:work</c>, <c>queue:restart</c>, <c>queue:failed</c>, <c>queue:retry</c>,
/// <c>queue:retry-batch</c>, <c>queue:forget</c>, <c>queue:flush</c>, <c>queue:prune-failed</c>,
/// <c>queue:prune-batches</c>, <c>queue:clear</c>, <c>queue:pause</c> and <c>queue:resume</c>. An application runs
/// them with <c>app.RunAsync(args)</c>: <c>dotnet MyApp.dll queue:work database --queue=high,default</c>.
/// </summary>
public static class QueueCommands
{
    public static bool IsQueueCommand(string[] args) => args.Length > 0 && args[0].StartsWith("queue:", StringComparison.Ordinal);

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, TextWriter? output = null, CancellationToken ct = default)
    {
        output ??= Console.Out;
        var (positional, flags) = Parse(args.Skip(1));
        try
        {
            switch (args[0])
            {
                case "queue:work":
                    return await WorkAsync(services, positional, flags, output, ct).ConfigureAwait(false);
                case "queue:restart":
                    await QueueWorker.RestartAsync(services, ct).ConfigureAwait(false);
                    output.WriteLine("Broadcasting queue restart signal.");
                    return 0;
                case "queue:failed":
                    foreach (var failed in await services.GetRequiredService<IFailedJobProvider>().AllAsync(ct).ConfigureAwait(false))
                        output.WriteLine($"{failed.FailedAt:yyyy-MM-dd HH:mm:ss} {failed.Id} {failed.Connection}@{failed.Queue} {DisplayName(failed.Payload)}");
                    return 0;
                case "queue:retry":
                    return await RetryAsync(services, positional, flags, output, ct).ConfigureAwait(false);
                case "queue:retry-batch":
                    return await RetryBatchAsync(services, positional, output, ct).ConfigureAwait(false);
                case "queue:forget":
                    if (positional.Count == 0)
                        return Error(output, "Missing the failed job id.");
                    var forgotten = await services.GetRequiredService<IFailedJobProvider>().ForgetAsync(positional[0], ct).ConfigureAwait(false);
                    output.WriteLine(forgotten ? "Failed job deleted successfully." : $"No failed job matches the given ID [{positional[0]}].");
                    return forgotten ? 0 : 1;
                case "queue:flush":
                    await services.GetRequiredService<IFailedJobProvider>().FlushAsync(Int(flags, "hours"), ct).ConfigureAwait(false);
                    output.WriteLine("All failed jobs deleted successfully.");
                    return 0;
                case "queue:prune-failed":
                {
                    var before = Now(services).AddHours(-(Int(flags, "hours") ?? 24));
                    var count = await services.GetRequiredService<IFailedJobProvider>().PruneAsync(before, ct).ConfigureAwait(false);
                    output.WriteLine($"{count} entries deleted.");
                    return 0;
                }
                case "queue:prune-batches":
                {
                    var repository = services.GetRequiredService<IBatchRepository>();
                    var count = await repository.PruneAsync(Now(services).AddHours(-(Int(flags, "hours") ?? 24)), ct).ConfigureAwait(false);
                    if (Int(flags, "unfinished") is { } unfinished)
                        count += await repository.PruneUnfinishedAsync(Now(services).AddHours(-unfinished), ct).ConfigureAwait(false);
                    if (Int(flags, "cancelled") is { } cancelled)
                        count += await repository.PruneCancelledAsync(Now(services).AddHours(-cancelled), ct).ConfigureAwait(false);
                    output.WriteLine($"{count} entries deleted.");
                    return 0;
                }
                case "queue:clear":
                {
                    var manager = services.GetRequiredService<QueueManager>();
                    var connection = manager.Connection(positional.FirstOrDefault());
                    var queue = flags.GetValueOrDefault("queue") ?? connection.DefaultQueue;
                    var count = await connection.ClearAsync(queue, ct).ConfigureAwait(false);
                    output.WriteLine($"Cleared {count} jobs from the [{queue}] queue");
                    return 0;
                }
                case "queue:pause":
                case "queue:resume":
                {
                    if (positional.Count == 0 || positional[0].Split(':') is not [var connection, var queue])
                        return Error(output, "Give the queue as connection:queue.");
                    var manager = services.GetRequiredService<QueueManager>();
                    if (args[0] == "queue:pause")
                        await manager.PauseAsync(connection, queue, ct).ConfigureAwait(false);
                    else
                        await manager.ResumeAsync(connection, queue, ct).ConfigureAwait(false);
                    output.WriteLine($"Job processing on queue [{connection}:{queue}] has been {(args[0] == "queue:pause" ? "paused" : "resumed")}.");
                    return 0;
                }
                default:
                    return Error(output, $"Command \"{args[0]}\" is not defined.");
            }
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            return Error(output, error.Message);
        }
    }

    private static int Error(TextWriter output, string message)
    {
        Console.Error.WriteLine(message);
        output.Flush();
        return 1;
    }

    private static DateTimeOffset Now(IServiceProvider services) => (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    private static async Task<int> WorkAsync(IServiceProvider services, List<string> positional, Dictionary<string, string?> flags, TextWriter output, CancellationToken ct)
    {
        var options = new WorkerOptions
        {
            Name = flags.GetValueOrDefault("name") ?? "default",
            Backoff = flags.GetValueOrDefault("backoff") ?? "0",
            Memory = Int(flags, "memory") ?? 128,
            Timeout = Int(flags, "timeout") ?? 60,
            Sleep = Double(flags, "sleep") ?? 3,
            MaxTries = Int(flags, "tries") ?? 1,
            Force = flags.ContainsKey("force"),
            StopWhenEmpty = flags.ContainsKey("stop-when-empty"),
            StopWhenEmptyFor = Int(flags, "stop-when-empty-for") ?? 0,
            MaxJobs = Int(flags, "max-jobs") ?? 0,
            MaxTime = Int(flags, "max-time") ?? 0,
            Rest = Double(flags, "rest") ?? 0,
        };
        var connection = positional.FirstOrDefault();
        var queue = flags.GetValueOrDefault("queue");
        var worker = new QueueWorker(services);
        var quiet = flags.ContainsKey("quiet");
        if (!quiet && services.GetService<EventDispatcher>() is { } events)
        {
            var started = new System.Collections.Concurrent.ConcurrentDictionary<QueuedJob, long>();
            events.Listen<JobProcessing>(e =>
            {
                started[e.Job] = System.Diagnostics.Stopwatch.GetTimestamp();
                output.WriteLine($"  {DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Job.ResolveName()} ... RUNNING");
            });
            void Done(QueuedJob job, string status)
            {
                var ms = started.TryRemove(job, out var start) ? System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds : 0;
                output.WriteLine($"  {DateTime.Now:yyyy-MM-dd HH:mm:ss} {job.ResolveName()} {ms.ToString("0.00", CultureInfo.InvariantCulture)}ms {status}");
                output.Flush();
            }
            events.Listen<JobProcessed>(e => Done(e.Job, "DONE"));
            events.Listen<JobExceptionOccurred>(e => Done(e.Job, e.Job.HasFailed ? "FAIL" : "RETRY"));
        }
        if (flags.ContainsKey("once"))
        {
            await worker.RunNextJobAsync(connection, queue, options, ct).ConfigureAwait(false);
            return 0;
        }
        var manager = services.GetRequiredService<QueueManager>();
        if (!quiet)
            output.WriteLine($"   INFO  Processing jobs from the [{queue ?? manager.Connection(connection).DefaultQueue}] queue.");
        output.Flush();
        return await worker.DaemonAsync(connection, queue, options, ct).ConfigureAwait(false);
    }

    private static async Task<int> RetryAsync(IServiceProvider services, List<string> positional, Dictionary<string, string?> flags, TextWriter output, CancellationToken ct)
    {
        var failer = services.GetRequiredService<IFailedJobProvider>();
        IReadOnlyList<string> ids = positional.Count == 1 && positional[0] == "all"
            ? await failer.IdsAsync(flags.GetValueOrDefault("queue"), ct).ConfigureAwait(false)
            : positional.Count == 0 && flags.GetValueOrDefault("queue") is { } queue
                ? await failer.IdsAsync(queue, ct).ConfigureAwait(false)
                : positional;
        var status = 0;
        foreach (var id in ids)
        {
            if (await FailedJobRetry.RetryAsync(services, id, null, ct).ConfigureAwait(false))
                output.WriteLine($"  {id} ... DONE");
            else
            {
                Console.Error.WriteLine($"Unable to find failed job with ID [{id}].");
                status = 1;
            }
        }
        if (ids.Count == 0)
            output.WriteLine("No retryable jobs found.");
        return status;
    }

    private static async Task<int> RetryBatchAsync(IServiceProvider services, List<string> positional, TextWriter output, CancellationToken ct)
    {
        var repository = services.GetRequiredService<IBatchRepository>();
        var status = 0;
        foreach (var id in positional)
        {
            if (await repository.FindAsync(id, ct).ConfigureAwait(false) is not { } batch)
            {
                Console.Error.WriteLine($"Unable to find a batch with ID [{id}].");
                status = 1;
                continue;
            }
            foreach (var jobId in batch.FailedJobIds)
                await FailedJobRetry.RetryAsync(services, jobId, null, ct).ConfigureAwait(false);
            output.WriteLine($"Retrying the failed jobs for a batch [{id}].");
        }
        return status;
    }

    private static string DisplayName(string payload)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            return QueueJson.ReadString(document.RootElement, "displayName") ?? string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    private static int? Int(Dictionary<string, string?> flags, string name)
        => flags.TryGetValue(name, out var value) && value is not null ? int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture) : null;

    private static double? Double(Dictionary<string, string?> flags, string name)
        => flags.TryGetValue(name, out var value) && value is not null ? double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    /// <summary>Splits <c>--flag=value</c>, <c>--flag value</c> and <c>--switch</c> from positional arguments.</summary>
    internal static (List<string> Positional, Dictionary<string, string?> Flags) Parse(IEnumerable<string> args)
    {
        var positional = new List<string>();
        var flags = new Dictionary<string, string?>(StringComparer.Ordinal);
        var list = args.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var arg = list[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
                continue;
            }
            var body = arg[2..];
            var eq = body.IndexOf('=');
            if (eq >= 0)
                flags[body[..eq]] = body[(eq + 1)..];
            else if (i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal) && Valued.Contains(body))
                flags[body] = list[++i];
            else
                flags[body] = null;
        }
        return (positional, flags);
    }

    private static readonly HashSet<string> Valued = ["queue", "tries", "timeout", "sleep", "max-jobs", "max-time", "memory", "backoff", "rest", "name", "hours", "unfinished", "cancelled", "stop-when-empty-for", "port", "connection-string"];
}
