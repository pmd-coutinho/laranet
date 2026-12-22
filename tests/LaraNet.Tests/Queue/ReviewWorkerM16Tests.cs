using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>
/// Ignores its cancellation token (review probe P8): runs <see cref="Seconds"/>, then uses its services. Times out
/// after one second.
/// </summary>
public sealed class StubbornJob(string name, int seconds) : Job, IShouldQueue
{
    public string Name { get; } = name;
    public int Seconds { get; } = seconds;

    public override int? Timeout => 1;
    public override int? Tries => 3;

    public async Task Handle(JobLedger ledger, IServiceProvider services)
    {
        ledger.Add($"{Name}:start{Attempts()}");
        await Task.Delay(TimeSpan.FromSeconds(Seconds));
        try
        {
            services.GetRequiredService<JobLedger>();
            ledger.Add($"{Name}:after:ok");
        }
        catch (ObjectDisposedException)
        {
            ledger.Add($"{Name}:after:disposed");
        }
    }
}

/// <summary>
/// The M16 review's worker findings: 7 (in-process timeouts), 8 (a failed job is kept when storing it fails) and the
/// shutdown part of 9 (a job stopped by the host is put back without using its attempt).
/// </summary>
public sealed class ReviewWorkerM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private QueueHost Host(int retryAfter) => QueueHost.Create(db, configure: q => q.AddDatabase("short", _ => db.DataSource, o => o.RetryAfter = retryAfter));

    private async Task<long> ScalarAsync(string sql)
    {
        await using var command = db.DataSource.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static WorkerOptions InProcess(int maxTime) => new()
    {
        TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob,
        HandleSignals = false,
        Memory = 0,
        Sleep = 0.1,
        MaxTime = maxTime,
        MaxTries = 3,
    };

    [Fact]
    public async Task Finding7_an_abandoned_job_stays_reserved_until_it_returns_and_keeps_its_scope()
    {
        // retry_after 6 s, timeout 1 s, a job that ignores its token for 9 s, two in-process workers. The reservation is stamped
        // in whole seconds and renewed every (6 - 1) / 3 = 1.67 s, so it expires at least 5 s after a renewal: the second worker
        // would need a stall of about 3 s to take the job. (With retry_after 3 the margin was about 1 s, which a busy runner can lose.)
        await using var host = Host(retryAfter: 6);
        await host.Bus.Dispatch(new StubbornJob("p8", 9)).OnConnection("short");
        var workers = Enumerable.Range(0, 2).Select(_ => Task.Run(() => host.Worker().DaemonAsync("short", "default", InProcess(maxTime: 14)))).ToArray();
        await host.Ledger.WaitForAsync(e => e.Contains("p8:after:ok") || e.Contains("p8:after:disposed"), 40);
        await Task.WhenAll(workers);

        // One run only: the other worker never took the job while it ran, and the run's services were alive.
        var ledger = string.Join(", ", host.Ledger.Entries);
        Assert.True(host.Ledger.Entries.SequenceEqual(["p8:start1", "p8:after:ok"]), $"ledger: [{ledger}]");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
    }

    [Fact]
    public async Task Finding7_a_worker_takes_no_job_while_its_abandoned_job_still_runs()
    {
        await using var host = Host(retryAfter: 30);
        await host.Bus.Dispatch(new StubbornJob("a", 3)).OnConnection("short");
        await host.Bus.Dispatch(new StubbornJob("b", 3)).OnConnection("short");
        var options = InProcess(maxTime: 0);
        options.StopWhenEmpty = true;
        await host.Worker().DaemonAsync("short", "default", options);
        await host.Ledger.WaitForAsync(e => e.Contains("b:after:ok"), 30);
        var ledger = string.Join(", ", host.Ledger.Entries);
        Assert.True(host.Ledger.Entries.SequenceEqual(["a:start1", "a:after:ok", "b:start1", "b:after:ok"]), $"ledger: [{ledger}]");
    }

    [Fact]
    public async Task Finding8_a_failed_job_is_kept_reserved_when_storing_it_fails_and_stored_once_later()
    {
        await using var host = Host(retryAfter: 1);
        await host.Bus.Dispatch(new FailingJob("p10")).OnConnection("short");
        await using (var off = db.DataSource.CreateCommand("ALTER TABLE failed_jobs RENAME TO failed_jobs_off"))
            await off.ExecuteNonQueryAsync();
        try
        {
            await host.DrainAsync("short");
            Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM jobs WHERE reserved_at IS NOT NULL"));
            Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs_off"));
            Assert.DoesNotContain("p10:failed", host.Ledger.Entries);
        }
        finally
        {
            await using var on = db.DataSource.CreateCommand("ALTER TABLE failed_jobs_off RENAME TO failed_jobs");
            await on.ExecuteNonQueryAsync();
        }

        await Task.Delay(2100);
        await host.DrainAsync("short");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM jobs"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
        Assert.Equal(1, host.Ledger.Count("p10:failed"));
    }

    [Fact]
    public async Task Finding9_a_job_stopped_by_a_shutdown_on_its_last_try_goes_back_without_using_the_attempt()
    {
        await using var host = Host(retryAfter: 30);
        await host.Bus.Dispatch(new SlowJob("shutdown", 60) { TimeoutValue = 0, TriesValue = 1 }).OnConnection("short");
        using var graceful = new CancellationTokenSource();
        using var hard = new CancellationTokenSource();
        var options = InProcess(maxTime: 0);
        var worker = host.Worker().DaemonAsync("short", "default", options, graceful.Token, hard.Token);
        await host.Ledger.WaitForAsync(e => e.Contains("shutdown:start1"));
        graceful.Cancel();
        hard.Cancel();
        await worker;

        Assert.DoesNotContain(host.Ledger.Entries, e => e.StartsWith("shutdown:failed", StringComparison.Ordinal));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM failed_jobs"));
        Assert.Equal(0, await ScalarAsync("SELECT attempts FROM jobs WHERE reserved_at IS NULL"));

        // It runs again as attempt 1, its only try.
        var job = await host.Queue.Connection("short").PopAsync("default");
        Assert.Equal(1, job!.Attempts);
    }
}
