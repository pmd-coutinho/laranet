using LaraNet.Core.Cache;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using LaraNet.Core.Queue.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>A job limited by the named job rate limiter "m16-jobs".</summary>
public sealed class RateLimitedJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public bool Release { get; set; } = true;

    public override int? Tries => 5;

    public override IEnumerable<IJobMiddleware> Middleware()
        => [Release ? new RateLimited("m16-jobs") : new RateLimited("m16-jobs").DontRelease()];

    public void Handle(JobLedger ledger) => ledger.Add("limited:" + Name);
}

/// <summary>A job that always throws, behind ThrottlesExceptions.</summary>
public sealed class ThrottledJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public bool DeleteOnError { get; set; }

    public bool FailOnError { get; set; }

    public override int? Tries => 10;

    public override IEnumerable<IJobMiddleware> Middleware()
    {
        var throttle = new ThrottlesExceptions(2, 600).WithPrefix("m16-throttle:" + Name + ":");
        if (DeleteOnError)
            throttle.DeleteWhen(e => e is InvalidOperationException);
        if (FailOnError)
            throttle.FailWhen(typeof(InvalidOperationException));
        return [throttle];
    }

    public void Handle(JobLedger ledger)
    {
        ledger.Add("throttled:" + Name);
        throw new InvalidOperationException("downstream is down");
    }
}

/// <summary>A job behind Skip.When.</summary>
public sealed class SkippableJob(string name, bool skipIt) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public bool SkipIt { get; } = skipIt;

    public override IEnumerable<IJobMiddleware> Middleware() => [Skip.When(SkipIt)];

    public void Handle(JobLedger ledger) => ledger.Add("skippable:" + Name);
}

/// <summary>A job that fails for good on InvalidOperationException despite its tries.</summary>
public sealed class FailFastJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public override int? Tries => 5;

    public override IEnumerable<IJobMiddleware> Middleware() => [new FailOnException(typeof(InvalidOperationException))];

    public void Handle(JobLedger ledger)
    {
        ledger.Add("fail-fast:" + Name);
        throw new InvalidOperationException("permanent");
    }

    public void Failed(Exception exception, JobLedger ledger) => ledger.Add("fail-fast:failed");
}

/// <summary>A job with many tries but few allowed exceptions.</summary>
public sealed class MaxExceptionsJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public override int? Tries => 10;

    public override int? MaxExceptions => 2;

    public void Handle(JobLedger ledger)
    {
        ledger.Add("max-exceptions:" + Name);
        throw new InvalidOperationException("again");
    }

    public void Failed(Exception exception, JobLedger ledger) => ledger.Add("max-exceptions:failed:" + exception.GetType().Name);
}

/// <summary>A job retried until a time instead of a number of tries.</summary>
public sealed class RetryUntilJob(string name, int seconds, int succeedOn) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public int Seconds { get; } = seconds;

    public int SucceedOn { get; } = succeedOn;

    public override int? Tries => 1;

    public override DateTimeOffset? RetryUntil => DateTimeOffset.UtcNow.AddSeconds(Seconds);

    public void Handle(JobLedger ledger)
    {
        ledger.Add($"until:{Name}:{Attempts()}");
        if (Attempts() < SucceedOn)
            throw new InvalidOperationException("not yet");
    }

    public void Failed(Exception exception, JobLedger ledger) => ledger.Add($"until:{Name}:failed:{exception.GetType().Name}");
}

/// <summary>
/// M16: job middleware (Laravel's RateLimited, ThrottlesExceptions, WithoutOverlapping, Skip, FailOnException),
/// maxExceptions, retryUntil, dispatchAfterResponse, the worker limits and the queue:* commands.
/// </summary>
public sealed class MiddlewareM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<long> JobRowsAsync()
    {
        await using var command = db.DataSource.CreateCommand("SELECT count(*) FROM jobs");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task RateLimited_releases_jobs_over_the_limit()
    {
        await using var host = QueueHost.Create(db);
        host.Services.GetRequiredService<RateLimiter>().ForJobs("m16-jobs", _ => RateLimit.PerMinute(1).By("released"));
        await host.Bus.Dispatch(new RateLimitedJob("one"));
        await host.Bus.Dispatch(new RateLimitedJob("two"));

        await host.DrainAsync();

        Assert.Equal(["limited:one"], host.Ledger.Entries);
        // The second job went back to the queue until the limit's window ends, plus Laravel's 3-second margin
        // (getTimeUntilNextRetry = availableIn + 3).
        Assert.Equal(1, await JobRowsAsync());
        await using var command = db.DataSource.CreateCommand("SELECT available_at - extract(epoch from now())::bigint FROM jobs");
        Assert.InRange((long)(await command.ExecuteScalarAsync())!, 53, 64);
    }

    [Fact]
    public async Task RateLimited_DontRelease_deletes_jobs_over_the_limit()
    {
        await using var host = QueueHost.Create(db);
        host.Services.GetRequiredService<RateLimiter>().ForJobs("m16-jobs", _ => RateLimit.PerMinute(1).By("dropped"));
        await host.Bus.Dispatch(new RateLimitedJob("one") { Release = false });
        await host.Bus.Dispatch(new RateLimitedJob("two") { Release = false });

        await host.DrainAsync();

        Assert.Equal(["limited:one"], host.Ledger.Entries);
        Assert.Equal(0, await JobRowsAsync());
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task RateLimited_without_a_named_limiter_runs_the_job()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RateLimitedJob("free"));
        await host.Bus.Dispatch(new RateLimitedJob("free"));

        await host.DrainAsync();

        Assert.Equal(["limited:free", "limited:free"], host.Ledger.Entries);
    }

    [Fact]
    public async Task ThrottlesExceptions_backs_off_after_the_allowed_exceptions()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new ThrottledJob("t"));

        await host.DrainAsync();

        // Two exceptions are let through (each releases the job at once); the third attempt is held back for the window.
        Assert.Equal(["throttled:t", "throttled:t"], host.Ledger.Entries);
        Assert.Equal(1, await JobRowsAsync());
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task ThrottlesExceptions_DeleteWhen_deletes_the_job()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new ThrottledJob("d") { DeleteOnError = true });

        await host.DrainAsync();

        Assert.Equal(["throttled:d"], host.Ledger.Entries);
        Assert.Equal(0, await JobRowsAsync());
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task ThrottlesExceptions_FailWhen_fails_the_job()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new ThrottledJob("f") { FailOnError = true });

        await host.DrainAsync();

        Assert.Equal(["throttled:f"], host.Ledger.Entries);
        Assert.Equal(0, await JobRowsAsync());
        Assert.Equal(1, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task WithoutOverlapping_releases_the_second_job_while_the_first_runs()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new OverlapJob("m16-overlap", 800));
        await host.Bus.Dispatch(new OverlapJob("m16-overlap", 0));

        // Two workers: one holds the lock, the other finds it held and releases its job for a second.
        await Task.WhenAll(host.DrainAsync(), Task.Run(async () =>
        {
            await host.Ledger.WaitForAsync(e => e.Contains("overlap:start"));
            await host.DrainAsync();
        }));
        Assert.Equal(["overlap:start", "overlap:end"], host.Ledger.Entries);
        Assert.Equal(1, await JobRowsAsync());

        // available_at rounds up to a whole second, so a one-second release is ready up to two seconds after it.
        // The release finished before WhenAll returned, so two seconds from here is always enough.
        await Task.Delay(2100);
        await host.DrainAsync();
        Assert.Equal(["overlap:start", "overlap:end", "overlap:start", "overlap:end"], host.Ledger.Entries);
        Assert.Equal(0, await JobRowsAsync());
    }

    [Fact]
    public async Task Skip_deletes_the_job_without_running_it()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new SkippableJob("skipped", true));
        await host.Bus.Dispatch(new SkippableJob("run", false));

        await host.DrainAsync();

        Assert.Equal(["skippable:run"], host.Ledger.Entries);
        Assert.Equal(0, await JobRowsAsync());
    }

    [Fact]
    public async Task FailOnException_fails_the_job_at_the_first_matching_exception()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FailFastJob("x"));

        await host.DrainAsync();

        Assert.Equal(["fail-fast:x", "fail-fast:failed"], host.Ledger.Entries);
        Assert.Equal(1, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task MaxExceptions_fails_the_job_before_its_tries_run_out()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new MaxExceptionsJob("m"));

        await host.DrainAsync();

        Assert.Equal(["max-exceptions:m", "max-exceptions:m", "max-exceptions:failed:InvalidOperationException"], host.Ledger.Entries);
        Assert.Equal(1, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task RetryUntil_overrides_tries_while_the_time_has_not_passed()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RetryUntilJob("future", 60, 3));

        await host.DrainAsync();

        Assert.Equal(["until:future:1", "until:future:2", "until:future:3"], host.Ledger.Entries);
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task RetryUntil_in_the_past_fails_the_job_without_running_it()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RetryUntilJob("past", -1, 1));

        await host.DrainAsync();

        Assert.Equal(["until:past:failed:MaxAttemptsExceededException"], host.Ledger.Entries);
        Assert.Equal(1, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task DispatchAfterResponse_outside_a_request_runs_at_once()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.DispatchAfterResponseAsync(new RecordJob("after-response"));

        Assert.Equal(["after-response"], host.Ledger.Entries);
        Assert.Equal(0, await JobRowsAsync());
    }

    [Fact]
    public async Task MaxTime_stops_an_idle_worker()
    {
        await using var host = QueueHost.Create(db);
        WorkerStopReason? reason = null;
        host.Events.Listen<WorkerStopping>(e => reason = e.Reason);

        var started = DateTime.UtcNow;
        var status = await host.DrainAsync(configure: o =>
        {
            o.StopWhenEmpty = false;
            o.Sleep = 0.1;
            o.MaxTime = 1;
        });

        Assert.Equal(QueueWorker.ExitSuccess, status);
        Assert.Equal(WorkerStopReason.MaxTimeExceeded, reason);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task StopWhenEmpty_reports_its_reason()
    {
        await using var host = QueueHost.Create(db);
        WorkerStopReason? reason = null;
        host.Events.Listen<WorkerStopping>(e => reason = e.Reason);

        await host.DrainAsync();

        Assert.Equal(WorkerStopReason.QueueEmpty, reason);
    }

    [Fact]
    public async Task Queue_work_command_parses_its_flags()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("low"));
        await host.Bus.Dispatch(new RecordJob("high")).OnQueue("high");
        await host.Bus.Dispatch(new RecordJob("extra"));
        var output = new StringWriter();

        var status = await QueueCommands.RunAsync(host.Services,
            ["queue:work", "database", "--queue=high,default", "--max-jobs=2", "--sleep=0", "--tries=3", "--timeout=30", "--memory=0"], output);

        Assert.Equal(0, status);
        Assert.Equal(["high", "low"], host.Ledger.Entries);
        Assert.Contains("Processing jobs from the [high,default] queue.", output.ToString());
        Assert.Contains("DONE", output.ToString());
        Assert.Equal(1, await JobRowsAsync());
    }

    [Fact]
    public async Task Failed_job_commands_list_retry_forget_and_flush()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FailingJob("a"));
        await host.Bus.Dispatch(new FailingJob("b"));
        await host.DrainAsync();
        var ids = await host.Failer.IdsAsync();
        Assert.Equal(2, ids.Count);

        var list = new StringWriter();
        Assert.Equal(0, await QueueCommands.RunAsync(host.Services, ["queue:failed"], list));
        Assert.Contains(typeof(FailingJob).FullName!, list.ToString());

        var forget = new StringWriter();
        Assert.Equal(0, await QueueCommands.RunAsync(host.Services, ["queue:forget", ids[0]], forget));
        Assert.Contains("Failed job deleted successfully.", forget.ToString());
        Assert.Equal(1, await QueueCommands.RunAsync(host.Services, ["queue:forget", ids[0]], new StringWriter()));

        Assert.Equal(0, await QueueCommands.RunAsync(host.Services, ["queue:retry", "all"], new StringWriter()));
        Assert.Equal(0, await host.Failer.CountAsync());
        Assert.Equal(1, await JobRowsAsync());

        await host.DrainAsync();
        Assert.Equal(1, await host.Failer.CountAsync());
        Assert.Equal(0, await QueueCommands.RunAsync(host.Services, ["queue:flush"], new StringWriter()));
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task Queue_clear_command_empties_a_queue()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("one"));
        await host.Bus.Dispatch(new RecordJob("two"));
        var output = new StringWriter();

        Assert.Equal(0, await QueueCommands.RunAsync(host.Services, ["queue:clear", "database"], output));

        Assert.Contains("Cleared 2 jobs from the [default] queue", output.ToString());
        Assert.Equal(0, await JobRowsAsync());
    }

    [Fact]
    public async Task The_in_process_worker_starts_again_after_a_restart_signal()
    {
        await using var host = QueueHost.Create(db, services: s => s.AddQueueWorker(w =>
        {
            w.Connection = "database";
            w.Options.Sleep = 0.05;
            w.RestartDelay = TimeSpan.FromMilliseconds(50);
        }));
        var service = host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<QueueWorkerService>().Single();
        Assert.Equal(0, service.Options.Options.Memory);
        var stops = new List<WorkerStopReason>();
        host.Events.Listen<WorkerStopping>(e => { lock (stops) stops.Add(e.Reason); });
        await service.StartAsync(CancellationToken.None);
        try
        {
            await host.Bus.Dispatch(new RecordJob("before"));
            await host.Ledger.WaitForAsync(e => e.Contains("before"));

            await QueueWorker.RestartAsync(host.Services);
            await host.Bus.Dispatch(new RecordJob("after"));
            await host.Ledger.WaitForAsync(e => e.Contains("after"));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        lock (stops)
            Assert.Equal([WorkerStopReason.ReceivedRestartSignal, WorkerStopReason.Interrupted], stops);
    }

    [Fact]
    public async Task Unknown_queue_command_fails()
    {
        await using var host = QueueHost.Create(db);
        Assert.Equal(1, await QueueCommands.RunAsync(host.Services, ["queue:nope"], new StringWriter()));
    }
}
