using System.Diagnostics;
using Hangfire;
using Hangfire.PostgreSql;
using LaraNet.Core.Queue;
using LaraNet.Queue.Redis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using StackExchange.Redis;

namespace Backlog.M16;

/// <summary>An empty job that records when it started, against the Stopwatch timestamp of its dispatch.</summary>
public sealed class BenchJob(long dispatchedAt) : Job, IShouldQueue
{
    public long DispatchedAt { get; } = dispatchedAt;

    public void Handle() => JobProbe.Started(DispatchedAt);
}

public static class JobProbe
{
    private static long _count;
    private static readonly List<double> Latencies = new(1 << 20);
    private static readonly Lock Gate = new();
    public static bool Record;

    public static long Count => Interlocked.Read(ref _count);

    public static void Started(long dispatchedAt)
    {
        var ms = Stopwatch.GetElapsedTime(dispatchedAt).TotalMilliseconds;
        Interlocked.Increment(ref _count);
        if (Record)
            lock (Gate) Latencies.Add(ms);
    }

    public static List<double> Take()
    {
        lock (Gate)
        {
            var copy = new List<double>(Latencies);
            Latencies.Clear();
            return copy;
        }
    }

    public static void Reset() { Interlocked.Exchange(ref _count, 0); Take(); }
}

/// <summary>Hangfire's job method: the same probe.</summary>
public static class HangfireJobs
{
    public static void Run(long dispatchedAt) => JobProbe.Started(dispatchedAt);
}

/// <summary>
/// M16 queue harness, one process (dispatcher and workers together, as the publishing app runs its worker):
///   queue throughput &lt;database|redis|hangfire&gt; &lt;jobs&gt; &lt;workers&gt;: queue the jobs with no worker running, then start
///     the workers and time until every job has started (jobs per second drained).
///   queue latency &lt;database|redis|hangfire&gt; &lt;jobs per second&gt; &lt;seconds&gt; &lt;workers&gt;: workers running, dispatch at a
///     fixed rate, and report dispatch-to-start latency P50/P90/P99/max.
/// LaraNet workers poll every second (WorkerOptions.Sleep = 1, the publishing app's setting) and are woken at once
/// by a push from the same process (QueueSignal). Hangfire polls PostgreSQL every second (QueuePollInterval = 1 s;
/// its default is 15 s); Redis has no Hangfire storage here.
/// </summary>
public static class QueueHarness
{
    public static async Task<int> RunAsync(string[] args)
    {
        var mode = args[0];
        var driver = args[1];
        var connection = Bench.Postgres;
        if (driver == "hangfire")
            return await HangfireAsync(mode, args, connection);

        var services = new ServiceCollection();
        services.AddLogging();
        var dataSource = NpgsqlDataSource.Create(connection);
        services.AddSingleton(dataSource);
        var mux = await ConnectionMultiplexer.ConnectAsync(Bench.Redis);
        services.AddSingleton<IConnectionMultiplexer>(mux);
        var workers = int.Parse(mode == "throughput" ? args[3] : args[4]);
        services.AddQueue(queue =>
        {
            queue.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>(), o => o.Table = "bench_jobs");
            queue.AddRedis("redis", static sp => sp.GetRequiredService<IConnectionMultiplexer>(), o => { o.Database = Bench.RedisDatabase; o.Prefix = Bench.Prefix + "queue:"; });
            queue.Default = driver;
            queue.UseInMemoryFailedJobs();
            queue.UseInMemoryBatches();
        });
        services.AddQueueWorker(w =>
        {
            w.Connection = driver;
            w.Workers = workers;
            w.Options.Sleep = 1;
        });
        await using var provider = services.BuildServiceProvider();
        await using (var create = dataSource.CreateCommand("DROP TABLE IF EXISTS bench_jobs"))
            await create.ExecuteNonQueryAsync();
        await new DatabaseQueue(provider, dataSource, new DatabaseQueueOptions { Table = "bench_jobs" }).EnsureTableAsync();
        foreach (var key in mux.GetServer(mux.GetEndPoints()[0]).Keys(Bench.RedisDatabase, Bench.Prefix + "queue:*"))
            await mux.GetDatabase(Bench.RedisDatabase).KeyDeleteAsync(key);

        var hosted = provider.GetServices<IHostedService>().ToList();
        if (mode == "throughput")
        {
            var jobs = int.Parse(args[2]);
            var dispatch = Stopwatch.StartNew();
            await using (var scope = provider.CreateAsyncScope())
            {
                var bus = scope.ServiceProvider.GetRequiredService<IBus>();
                for (var i = 0; i < jobs; i++)
                    await bus.Dispatch(new BenchJob(Stopwatch.GetTimestamp()));
            }
            var dispatchSeconds = dispatch.Elapsed.TotalSeconds;
            JobProbe.Reset();
            var drain = Stopwatch.StartNew();
            foreach (var h in hosted) await h.StartAsync(CancellationToken.None);
            while (JobProbe.Count < jobs)
            {
                if (drain.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException($"{JobProbe.Count} of {jobs} after 5 minutes");
                await Task.Delay(5);
            }
            var drainSeconds = drain.Elapsed.TotalSeconds;
            foreach (var h in hosted) await h.StopAsync(CancellationToken.None);
            Console.WriteLine($"RESULT throughput driver={driver} jobs={jobs} workers={workers} dispatch_per_s={jobs / dispatchSeconds:F0} drain_per_s={jobs / drainSeconds:F0} drain_s={drainSeconds:F2}");
        }
        else
        {
            var rate = double.Parse(args[2]);
            var seconds = double.Parse(args[3]);
            foreach (var h in hosted) await h.StartAsync(CancellationToken.None);
            await Task.Delay(2000);
            var total = await DispatchAtRateAsync(rate, seconds, async () =>
            {
                await using var scope = provider.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IBus>().Dispatch(new BenchJob(Stopwatch.GetTimestamp()));
            });
            await WaitAsync(total);
            foreach (var h in hosted) await h.StopAsync(CancellationToken.None);
            Report(driver, rate, seconds, workers, total);
        }
        await using (var drop = dataSource.CreateCommand("DROP TABLE IF EXISTS bench_jobs"))
            await drop.ExecuteNonQueryAsync();
        return 0;
    }

    private static async Task<int> HangfireAsync(string mode, string[] args, string connection)
    {
        var workers = int.Parse(mode == "throughput" ? args[3] : args[4]);
        await using (var conn = new NpgsqlConnection(connection))
        {
            await conn.OpenAsync();
            await using var drop = new NpgsqlCommand("DROP SCHEMA IF EXISTS hangfire_bench CASCADE", conn);
            await drop.ExecuteNonQueryAsync();
        }
        var storage = GlobalConfiguration.Configuration.UsePostgreSqlStorage(c => c.UseNpgsqlConnection(connection), new PostgreSqlStorageOptions
        {
            SchemaName = "hangfire_bench",
            PrepareSchemaIfNecessary = true,
            QueuePollInterval = TimeSpan.FromSeconds(1),
        }).Entry;
        GlobalConfiguration.Configuration.UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings();
        var client = new BackgroundJobClient(storage);
        var serverOptions = new BackgroundJobServerOptions { WorkerCount = workers, SchedulePollingInterval = TimeSpan.FromSeconds(1) };
        if (mode == "throughput")
        {
            var jobs = int.Parse(args[2]);
            var dispatch = Stopwatch.StartNew();
            for (var i = 0; i < jobs; i++)
                client.Enqueue(() => HangfireJobs.Run(Stopwatch.GetTimestamp()));
            var dispatchSeconds = dispatch.Elapsed.TotalSeconds;
            JobProbe.Reset();
            var drain = Stopwatch.StartNew();
            using (new BackgroundJobServer(serverOptions, storage))
            {
                while (JobProbe.Count < jobs)
                {
                    if (drain.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException($"{JobProbe.Count} of {jobs} after 5 minutes");
                    await Task.Delay(5);
                }
                var drainSeconds = drain.Elapsed.TotalSeconds;
                Console.WriteLine($"RESULT throughput driver=hangfire jobs={jobs} workers={workers} dispatch_per_s={jobs / dispatchSeconds:F0} drain_per_s={jobs / drainSeconds:F0} drain_s={drainSeconds:F2}");
            }
        }
        else
        {
            var rate = double.Parse(args[2]);
            var seconds = double.Parse(args[3]);
            using var server = new BackgroundJobServer(serverOptions, storage);
            await Task.Delay(3000);
            var total = await DispatchAtRateAsync(rate, seconds, () =>
            {
                var at = Stopwatch.GetTimestamp();
                client.Enqueue(() => HangfireJobs.Run(at));
                return Task.CompletedTask;
            });
            await WaitAsync(total);
            Report("hangfire", rate, seconds, workers, total);
        }
        await using (var conn = new NpgsqlConnection(connection))
        {
            await conn.OpenAsync();
            await using var drop = new NpgsqlCommand("DROP SCHEMA IF EXISTS hangfire_bench CASCADE", conn);
            await drop.ExecuteNonQueryAsync();
        }
        return 0;
    }

    private static async Task<long> DispatchAtRateAsync(double rate, double seconds, Func<Task> dispatch)
    {
        JobProbe.Reset();
        JobProbe.Record = true;
        var interval = Stopwatch.Frequency / rate;
        var start = Stopwatch.GetTimestamp();
        long n = 0;
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds)
        {
            await dispatch();
            n++;
            var next = start + (long)(n * interval);
            var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next);
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }
        return n;
    }

    private static async Task WaitAsync(long total)
    {
        var watch = Stopwatch.StartNew();
        while (JobProbe.Count < total && watch.Elapsed < TimeSpan.FromSeconds(60))
            await Task.Delay(10);
        JobProbe.Record = false;
    }

    private static void Report(string driver, double rate, double seconds, int workers, long total)
    {
        var l = JobProbe.Take();
        l.Sort();
        double P(double p) => l.Count == 0 ? double.NaN : l[Math.Min(l.Count - 1, (int)Math.Ceiling(p * l.Count) - 1)];
        Console.WriteLine($"RESULT latency driver={driver} rate={rate} seconds={seconds} workers={workers} dispatched={total} started={l.Count} p50_ms={P(0.5):F2} p90_ms={P(0.9):F2} p99_ms={P(0.99):F2} max_ms={(l.Count > 0 ? l[^1] : double.NaN):F2}");
    }
}
