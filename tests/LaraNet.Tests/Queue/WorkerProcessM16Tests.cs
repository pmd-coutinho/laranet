using System.Diagnostics;
using LaraNet.Tests.Cache;
using Npgsql;
using Publishing.Data;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Queue;

/// <summary>
/// M16 robustness: real <c>queue:work</c> processes (tests/hosts/LaraNet.Queue.WorkerHost) against PostgreSQL. A worker
/// killed with SIGKILL mid-job loses nothing (the job is retried once its reservation passes retry_after); several
/// workers share a queue without running a job twice at the same time; a stuck job is ended by the timeout, which ends
/// the worker process as in Laravel; poison jobs land in failed_jobs; delivery is at least once and the effects stay
/// single because the job is idempotent; SIGTERM lets the current job finish.
/// </summary>
public sealed class WorkerProcessM16Tests(ITestOutputHelper output) : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _db = null!;
    private readonly List<Process> _processes = [];

    // Workers that printed "Processing jobs": they handle SIGTERM from then on (the line and the signal registration run
    // synchronously, before the daemon's first await).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _working = new();

    private static string HostDll
    {
        get
        {
            var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}") ? "Debug" : "Release";
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
                directory = directory.Parent;
            return Path.Combine(directory!.FullName, "tests", "hosts", "LaraNet.Queue.WorkerHost", "bin", configuration, "net10.0", "LaraNet.Queue.WorkerHost.dll");
        }
    }

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        _db = new NpgsqlDataSourceBuilder(_schema.ConnectionString).Build();
        Assert.Equal(0, await RunToEndAsync("setup"));
    }

    public async Task DisposeAsync()
    {
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            process.Dispose();
        }
        await _db.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private Process Start(params string[] args) => StartWith(null, args);

    private Process StartWith(Dictionary<string, string>? environment, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["QUEUE_RETRY_AFTER"] = "3" },
        };
        foreach (var (name, value) in environment ?? [])
            info.Environment[name] = value;
        info.ArgumentList.Add(HostDll);
        info.ArgumentList.Add(_schema.ConnectionString);
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            if (e.Data.Contains("Processing jobs from", StringComparison.Ordinal))
                _working[process.Id] = true;
            Log($"[{process.Id}] {e.Data}");
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log($"[{process.Id}!] {e.Data}"); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes.Add(process);
        return process;
    }

    private void Log(string line)
    {
        try
        {
            output.WriteLine(line);
        }
        catch (InvalidOperationException)
        {
            // The test already finished.
        }
    }

    private async Task<int> RunToEndAsync(params string[] args)
        => await RunToEndWithAsync(null, args);

    private async Task<int> RunToEndWithAsync(Dictionary<string, string>? environment, params string[] args)
    {
        var process = StartWith(environment, args);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return process.ExitCode;
    }

    private Process Worker(params string[] flags) => Start(["queue:work", "database", "--sleep=0.1", .. flags]);

    private async Task<long> ScalarAsync(string sql)
    {
        await using var command = _db.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task WaitUntilAsync(Func<Task<bool>> condition, int seconds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(50);
        }
    }

    private static void SendSignal(Process process, string signal)
    {
        using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-" + signal, process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) } })!;
        kill.WaitForExit();
    }

    [Fact]
    public async Task A_worker_killed_mid_job_loses_nothing_and_the_job_runs_again_after_retry_after()
    {
        Assert.Equal(0, await RunToEndAsync("dispatch", "effect", "1", "30000"));
        var first = Worker();
        await WaitUntilAsync(async () => await ScalarAsync("SELECT count(*) FROM job_runs") == 1, 30, "the first run to start");
        SendSignal(first, "KILL");
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(0, first.ExitCode);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM job_effects"));

        // The job is still reserved; a new worker gets it once retry_after (3 s) has passed, as attempt 2. The test
        // shortens the job's wait so that the second run finishes quickly.
        await using (var shorten = _db.CreateCommand("UPDATE jobs SET payload = replace(payload, '\"Milliseconds\":30000', '\"Milliseconds\":0')"))
            await shorten.ExecuteNonQueryAsync();
        // A worker that stops when empty finds nothing yet: the reserved job is not available before retry_after.
        // Use a wider retry_after for this probe so slow process startup under CI load cannot cross the 3 s boundary
        // (DatabaseQueue stores reserved_at in integer Unix seconds).
        Assert.Equal(0, await RunToEndWithAsync(new() { ["QUEUE_RETRY_AFTER"] = "60" }, "queue:work", "database", "--stop-when-empty", "--sleep=0"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM job_effects"));
        var second = Worker();
        await WaitUntilAsync(async () => await ScalarAsync("SELECT count(*) FROM jobs") == 0, 30, "the retried job");
        SendSignal(second, "TERM");
        await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, second.ExitCode);

        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM job_effects"));
        Assert.Equal(2, await ScalarAsync("SELECT max(attempt) FROM job_runs WHERE key = 'effect-0'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
    }

    [Fact]
    public async Task Several_worker_processes_share_the_queue_and_kills_lose_nothing()
    {
        Assert.Equal(0, await RunToEndAsync("dispatch", "effect", "60", "50"));
        var workers = Enumerable.Range(0, 4).Select(_ => Worker()).ToList();
        await WaitUntilAsync(async () => await ScalarAsync("SELECT count(DISTINCT pid) FROM job_runs") >= 2 && await ScalarAsync("SELECT count(*) FROM job_effects") >= 10, 60, "the workers to share the queue");

        // Kill two of them mid-flight; start two more.
        SendSignal(workers[0], "KILL");
        SendSignal(workers[1], "KILL");
        workers.Add(Worker());
        workers.Add(Worker());

        await WaitUntilAsync(async () => await ScalarAsync("SELECT count(*) FROM job_effects") == 60 && await ScalarAsync("SELECT count(*) FROM jobs") == 0, 90, "every effect");
        Assert.Equal(60, await ScalarAsync("SELECT count(*) FROM job_effects"));
        Assert.Equal(60, await ScalarAsync("SELECT count(*) FROM job_effects WHERE applied = 1"));
        // A job runs twice only when its worker died before deleting it, and never at the same time as itself.
        Assert.True(await ScalarAsync("SELECT count(*) FROM job_runs") >= 60);
        Assert.Equal(0, await ScalarAsync("""
            SELECT count(*) FROM (SELECT key, attempt FROM job_runs GROUP BY key, attempt HAVING count(*) > 1) AS twice
            """));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
        // The two late workers can find the queue already empty; a TERM before they listen for it kills them (exit 143).
        await WaitUntilAsync(() => Task.FromResult(workers.Skip(2).All(w => _working.ContainsKey(w.Id))), 30, "every worker to start");
        foreach (var worker in workers.Skip(2))
            SendSignal(worker, "TERM");
        foreach (var worker in workers.Skip(2))
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(workers.Skip(2), w => Assert.Equal(0, w.ExitCode));
    }

    [Fact]
    public async Task A_stuck_job_is_ended_by_the_timeout_which_ends_the_worker_and_fails_on_its_last_try()
    {
        Assert.Equal(0, await RunToEndAsync("dispatch", "stuck", "1"));

        // Attempt 1: the 1 s timeout ends the process (Laravel kills the worker); the job keeps its reservation.
        var first = Worker("--timeout=60");
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, first.ExitCode);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs"));

        // Attempt 2, after retry_after: times out again, and as it has no tries left it is failed before the exit.
        var second = Worker("--timeout=60");
        await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, second.ExitCode);
        Assert.Equal(2, await ScalarAsync("SELECT max(attempt) FROM job_runs"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM failed_jobs WHERE exception LIKE '%has timed out%'"));
    }

    [Fact]
    public async Task A_worker_killed_between_storing_a_failed_job_and_deleting_it_loses_nothing_and_stores_it_once()
    {
        // Review finding 8: with the store-then-delete order, a SIGKILL between the two steps leaves the job reserved
        // (not lost); after retry_after it fails again and replaces its own failed_jobs row (unique uuid), and its
        // Failed method runs once, after the store that sticks.
        Assert.Equal(0, await RunToEndAsync("dispatch", "fatal", "1"));
        var killed = StartWith(new() { ["QUEUE_KILL_AFTER_FAILED_STORE"] = "1" }, "queue:work", "database", "--stop-when-empty", "--sleep=0");
        await killed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.NotEqual(0, killed.ExitCode);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM jobs WHERE reserved_at IS NOT NULL"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM job_runs WHERE key LIKE 'failed:%'"));

        // A worker without the fault (the database driver's one-statement delete and insert) takes it after retry_after.
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        Assert.Equal(0, await RunToEndAsync("queue:work", "database", "--stop-when-empty", "--sleep=0"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM failed_jobs WHERE exception LIKE '%has been attempted too many times%'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM job_runs WHERE key = 'failed:fatal-0'"));
    }

    [Fact]
    public async Task Poison_jobs_end_in_failed_jobs_and_queue_retry_puts_them_back()
    {
        Assert.Equal(0, await RunToEndAsync("dispatch", "poison", "3"));
        Assert.Equal(0, await RunToEndAsync("queue:work", "database", "--stop-when-empty", "--sleep=0"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(3, await ScalarAsync("SELECT count(*) FROM failed_jobs WHERE exception LIKE '%poison poison-%'"));

        Assert.Equal(0, await RunToEndAsync("queue:retry", "all"));
        Assert.Equal(3, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
        Assert.Equal(0, await RunToEndAsync("queue:clear", "database"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
    }

    [Fact]
    public async Task SIGTERM_lets_the_current_job_finish_and_queue_restart_stops_idle_workers()
    {
        Assert.Equal(0, await RunToEndAsync("dispatch", "effect", "2", "1500"));
        var worker = Worker();
        await WaitUntilAsync(async () => await ScalarAsync("SELECT count(*) FROM job_runs") == 1, 30, "the first run");
        SendSignal(worker, "TERM");
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, worker.ExitCode);
        // The running job finished; the second was not started.
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM job_runs WHERE finished"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM jobs"));

        var idle = Worker();
        await WaitUntilAsync(async () => await ScalarAsync("SELECT count(*) FROM jobs") == 0, 30, "the second job");
        await Task.Delay(1100);
        Assert.Equal(0, await RunToEndAsync("queue:restart"));
        await idle.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, idle.ExitCode);
    }
}
