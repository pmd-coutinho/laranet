using System.Text.Json;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>
/// M16: the database driver and the worker against PostgreSQL. Ports Laravel's QueueDatabaseQueueUnitTest,
/// DatabaseQueueTest / QueueWorkerTest behaviour (tries, backoff, release, fail, events) and JobDispatchingTest.
/// </summary>
public sealed class DatabaseQueueM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<List<(long Id, string Queue, string Payload, int Attempts, long? ReservedAt, long AvailableAt)>> RowsAsync()
    {
        var rows = new List<(long, string, string, int, long?, long)>();
        await using var command = db.DataSource.CreateCommand("SELECT id, queue, payload, attempts, reserved_at, available_at FROM jobs ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt16(3), reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetInt64(5)));
        return rows;
    }

    [Fact]
    public async Task Dispatch_stores_a_Laravel_shaped_payload()
    {
        await using var host = QueueHost.Create(db);
        Assert.True(await host.Bus.Dispatch(new RecordJob("hello")));

        var row = Assert.Single(await RowsAsync());
        Assert.Equal("default", row.Queue);
        Assert.Equal(0, row.Attempts);
        Assert.Null(row.ReservedAt);
        using var payload = JsonDocument.Parse(row.Payload);
        var root = payload.RootElement;
        Assert.Equal(36, root.GetProperty("uuid").GetString()!.Length);
        Assert.Equal(typeof(RecordJob).FullName, root.GetProperty("displayName").GetString());
        Assert.Equal("LaraNet.Core.Queue.CallQueuedHandler@call", root.GetProperty("job").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("maxTries").ValueKind);
        Assert.Equal(typeof(RecordJob).FullName, root.GetProperty("data").GetProperty("commandName").GetString());
        // Laravel stores serialize($command); LaraNet stores the command as a JSON object.
        Assert.Equal("hello", root.GetProperty("data").GetProperty("command").GetProperty("Message").GetString());
        Assert.True(root.TryGetProperty("createdAt", out _));
    }

    [Fact]
    public async Task Worker_runs_the_job_and_deletes_it()
    {
        await using var host = QueueHost.Create(db);
        var events = new List<string>();
        host.Events.Listen<JobProcessing>(_ => events.Add("processing"));
        host.Events.Listen<JobProcessed>(_ => events.Add("processed"));
        await host.Bus.Dispatch(new RecordJob("one"));
        await host.Bus.Dispatch(new RecordJob("two"));

        Assert.Equal(QueueWorker.ExitSuccess, await host.DrainAsync());

        Assert.Equal(["one", "two"], host.Ledger.Entries);
        Assert.Empty(await RowsAsync());
        Assert.Equal(["processing", "processed", "processing", "processed"], events);
    }

    [Fact]
    public async Task Payload_types_round_trip()
    {
        await using var host = QueueHost.Create(db, services: s => s.AddSingleton(QueueTestJsonContext.Default));
        var job = new EverythingJob
        {
            Text = "tëxt \"quoted\" <b>",
            Number = -42,
            Big = long.MaxValue,
            Small = -7,
            Tiny = 200,
            Huge = ulong.MaxValue,
            Ratio = 0.1 + 0.2,
            Single = 1.5f,
            Money = 12345.6789m,
            Flag = true,
            Maybe = null,
            MaybeFlag = false,
            Id = Guid.NewGuid(),
            MaybeId = Guid.NewGuid(),
            When = new DateTime(2026, 12, 15, 10, 30, 0, DateTimeKind.Utc),
            At = new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.FromHours(2)),
            Span = TimeSpan.FromMinutes(90.5),
            Letter = 'λ',
            Colour = JobColour.Blue,
            MaybeColour = JobColour.Green,
            Tags = ["a", "b"],
            Numbers = [1, 2, 3],
            Map = new() { ["k"] = "v" },
            Record = new JobPayloadRecord("r", 3, ["x"]),
            Records = [new JobPayloadRecord("s", 4, [])],
        };
        EverythingJob.Last = null;
        await host.Bus.Dispatch(job);
        await host.DrainAsync();

        var last = EverythingJob.Last!;
        Assert.NotNull(last);
        Assert.NotSame(job, last);
        Assert.Equal(job.Text, last.Text);
        Assert.Equal(job.Number, last.Number);
        Assert.Equal(job.Big, last.Big);
        Assert.Equal(job.Small, last.Small);
        Assert.Equal(job.Tiny, last.Tiny);
        Assert.Equal(job.Huge, last.Huge);
        Assert.Equal(job.Ratio, last.Ratio);
        Assert.Equal(job.Single, last.Single);
        Assert.Equal(job.Money, last.Money);
        Assert.True(last.Flag);
        Assert.Null(last.Maybe);
        Assert.False(last.MaybeFlag);
        Assert.Equal(job.Id, last.Id);
        Assert.Equal(job.MaybeId, last.MaybeId);
        Assert.Equal(job.When, last.When);
        Assert.Equal(job.At, last.At);
        Assert.Equal(job.Span, last.Span);
        Assert.Equal(job.Letter, last.Letter);
        Assert.Equal(JobColour.Blue, last.Colour);
        Assert.Equal(JobColour.Green, last.MaybeColour);
        Assert.Equal(job.Tags, last.Tags);
        Assert.Equal(job.Numbers, last.Numbers);
        Assert.Equal("v", last.Map!["k"]);
        Assert.Equal(job.Record!.Name, last.Record!.Name);
        Assert.Equal(job.Record.Tags, last.Record.Tags);
        Assert.Equal("s", Assert.Single(last.Records!).Name);
    }

    [Fact]
    public async Task Non_queued_jobs_run_at_once()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new InlineJob("now"));
        Assert.Equal(["inline:now"], host.Ledger.Entries);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task DispatchSync_runs_a_queued_job_on_the_sync_connection()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.DispatchSyncAsync(new RecordJob("sync"));
        Assert.Equal(["sync"], host.Ledger.Entries);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task OnQueue_and_delay_are_stored_and_respected()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("later")).OnQueue("emails").Delay(60);
        await host.Bus.Dispatch(new RecordJob("now")).OnQueue("emails");

        var rows = await RowsAsync();
        Assert.All(rows, r => Assert.Equal("emails", r.Queue));
        Assert.True(rows[0].AvailableAt - rows[1].AvailableAt >= 59);

        await host.DrainAsync(queue: "emails");
        Assert.Equal(["now"], host.Ledger.Entries);
        Assert.Single(await RowsAsync());
        var queue = host.Queue.Connection("database");
        Assert.Equal(1, await queue.DelayedSizeAsync("emails"));
        Assert.Equal(0, await queue.PendingSizeAsync("emails"));
    }

    [Fact]
    public async Task Queue_priorities_are_worked_in_order()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("low")).OnQueue("low");
        await host.Bus.Dispatch(new RecordJob("high")).OnQueue("high");
        await host.Bus.Dispatch(new RecordJob("low2")).OnQueue("low");

        await host.DrainAsync(queue: "high,low");
        Assert.Equal(["high", "low", "low2"], host.Ledger.Entries);
    }

    [Fact]
    public async Task A_failing_job_is_retried_until_it_succeeds()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FlakyJob("flaky", succeedOn: 3) { TriesValue = 3 });

        await host.DrainAsync();
        Assert.Equal(["flaky:attempt1", "flaky:attempt2", "flaky:attempt3", "flaky:done"], host.Ledger.Entries);
        Assert.Empty(await RowsAsync());
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task A_job_over_its_tries_goes_to_failed_jobs_and_its_Failed_method_runs()
    {
        await using var host = QueueHost.Create(db);
        var failed = new List<JobFailed>();
        host.Events.Listen<JobFailed>(failed.Add);
        await host.Bus.Dispatch(new FlakyJob("poison", succeedOn: 99) { TriesValue = 2 });

        await host.DrainAsync();
        Assert.Equal(["poison:attempt1", "poison:attempt2", "poison:failed:InvalidOperationException"], host.Ledger.Entries);
        Assert.Empty(await RowsAsync());
        var record = Assert.Single(await host.Failer.AllAsync());
        Assert.Equal("database", record.Connection);
        Assert.Equal("default", record.Queue);
        Assert.Contains("poison failed on attempt 2", record.Exception);
        Assert.Single(failed);
    }

    [Fact]
    public async Task Worker_tries_apply_when_the_job_sets_none()
    {
        await using var host = QueueHost.Create(db);
        var exceptions = 0;
        host.Events.Listen<JobExceptionOccurred>(_ => exceptions++);
        await host.Bus.Dispatch(new FailingJob("x"));
        await host.DrainAsync(configure: o => o.MaxTries = 3);
        // FailingJob has no Tries: the worker's --tries (3) applies.
        Assert.Equal(["x:failed"], host.Ledger.Entries);
        Assert.Equal(3, exceptions);
        Assert.Single(await host.Failer.AllAsync());
    }

    [Fact]
    public async Task Backoff_delays_the_retry()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FlakyJob("backoff", succeedOn: 2) { BackoffValue = [30] });
        await host.DrainAsync();
        Assert.Equal(["backoff:attempt1"], host.Ledger.Entries);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(1, row.Attempts);
        Assert.True(row.AvailableAt >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 28);
    }

    [Fact]
    public async Task A_released_job_runs_again()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new ReleasingJob("rel"));
        await host.DrainAsync();
        Assert.Equal(["rel:attempt1", "rel:attempt2", "rel:done"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Fail_marks_the_job_failed_at_once()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new ManualFailJob("manual"));
        await host.DrainAsync();
        Assert.Equal(["manual:handle", "manual:failed:given up"], host.Ledger.Entries);
        Assert.Single(await host.Failer.AllAsync());
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_timed_out_job_is_failed_when_it_has_no_tries_left()
    {
        await using var host = QueueHost.Create(db);
        var timedOut = 0;
        host.Events.Listen<JobTimedOut>(_ => Interlocked.Increment(ref timedOut));
        await host.Bus.Dispatch(new SlowJob("slow", 30) { TimeoutValue = 1, TriesValue = 1 });
        await host.DrainAsync();
        Assert.Equal(1, timedOut);
        Assert.Contains("slow:failed:TimeoutExceededException", host.Ledger.Entries);
        Assert.DoesNotContain("slow:done", host.Ledger.Entries);
        var record = Assert.Single(await host.Failer.AllAsync());
        Assert.Contains("has timed out", record.Exception);
    }

    [Fact]
    public async Task Retry_puts_a_failed_job_back_and_forgets_it()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FlakyJob("again", succeedOn: 2) { TriesValue = 1 });
        await host.DrainAsync();
        var record = Assert.Single(await host.Failer.AllAsync());

        await FailedJobRetry.RetryAsync(host.Services, record.Id);
        Assert.Empty(await host.Failer.AllAsync());
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(0, row.Attempts);
        await host.DrainAsync();
        // The retried job starts at attempt 1 again, and with one try it fails again.
        Assert.Equal(["again:attempt1", "again:failed:InvalidOperationException", "again:attempt1", "again:failed:InvalidOperationException"], host.Ledger.Entries);
        Assert.Single(await host.Failer.AllAsync());
    }

    [Fact]
    public async Task Forget_flush_and_prune_failed_jobs()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FailingJob("a"));
        await host.Bus.Dispatch(new FailingJob("b"));
        await host.Bus.Dispatch(new FailingJob("c"));
        await host.DrainAsync();
        var ids = await host.Failer.IdsAsync();
        Assert.Equal(3, ids.Count);
        Assert.True(await host.Failer.ForgetAsync(ids[0]));
        Assert.False(await host.Failer.ForgetAsync(ids[0]));
        Assert.Equal(2, await host.Failer.CountAsync());
        await host.Failer.PruneAsync(DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Equal(2, await host.Failer.CountAsync());
        await host.Failer.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    [Fact]
    public async Task Middleware_wraps_the_job()
    {
        await using var host = QueueHost.Create(db);
        MiddlewareJob.Ledger = host.Ledger;
        await host.Bus.Dispatch(new MiddlewareJob());
        await host.DrainAsync();
        Assert.Equal(["outer:before", "inner:before", "middleware-job", "inner:after", "outer:after"], host.Ledger.Entries);
    }

    [Fact]
    public async Task A_unique_job_is_queued_once_until_it_runs()
    {
        await using var host = QueueHost.Create(db);
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("k")));
        Assert.False(await host.Bus.Dispatch(new UniqueRecordJob("k")));
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("other")));
        Assert.Equal(2, (await RowsAsync()).Count);
        await host.DrainAsync();
        Assert.Equal(["unique:k", "unique:other"], host.Ledger.Entries);
        // The lock is released once the job ran.
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("k")));
    }

    [Fact]
    public async Task A_unique_until_processing_job_releases_its_lock_before_it_runs()
    {
        await using var host = QueueHost.Create(db);
        Assert.True(await host.Bus.Dispatch(new UniqueUntilProcessingJob("u")));
        Assert.False(await host.Bus.Dispatch(new UniqueUntilProcessingJob("u")));
        await host.Worker().RunNextJobAsync("database", "default", new WorkerOptions { TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob, HandleSignals = false, Memory = 0 });
        Assert.Equal(["until-processing:u", "redispatched:True"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Chains_run_in_order_and_stop_at_a_failure()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Chain([new RecordJob("c1"), new RecordJob("c2"), new FailingJob("c3"), new RecordJob("c4")])
            .Catch(new LedgerCallback("caught"));
        await host.DrainAsync();
        // CallQueuedHandler::failed runs the chain's catch callbacks before the job's own failed().
        Assert.Equal(["c1", "c2", "caught:c3 broke", "c3:failed"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Pause_and_resume_a_queue()
    {
        await using var host = QueueHost.Create(db);
        await host.Queue.PauseAsync("database", "default");
        await host.Bus.Dispatch(new RecordJob("paused"));
        await host.DrainAsync();
        Assert.Empty(host.Ledger.Entries);
        await host.Queue.ResumeAsync("database", "default");
        await host.DrainAsync();
        Assert.Equal(["paused"], host.Ledger.Entries);
    }

    [Fact]
    public async Task MaxJobs_stops_the_worker()
    {
        await using var host = QueueHost.Create(db);
        for (var i = 0; i < 5; i++)
            await host.Bus.Dispatch(new RecordJob("j" + i));
        var stops = new List<WorkerStopping>();
        host.Events.Listen<WorkerStopping>(stops.Add);
        await host.DrainAsync(configure: o => o.MaxJobs = 2);
        Assert.Equal(2, host.Ledger.Entries.Count);
        Assert.Equal(WorkerStopReason.MaxJobsExceeded, Assert.Single(stops).Reason);
    }

    [Fact]
    public async Task Restart_signal_stops_a_running_worker()
    {
        await using var host = QueueHost.Create(db);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var worker = host.Worker();
        var run = worker.DaemonAsync("database", "default", new WorkerOptions { Sleep = 0.05, HandleSignals = false, TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob, Memory = 0 }, cts.Token);
        await Task.Delay(300);
        Assert.False(run.IsCompleted);
        await Task.Delay(1100); // the restart timestamp must be later than the worker's start
        await QueueWorker.RestartAsync(host.Services);
        Assert.Equal(QueueWorker.ExitSuccess, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Concurrent_workers_never_run_a_job_twice()
    {
        await using var host = QueueHost.Create(db);
        for (var i = 0; i < 60; i++)
            await host.Bus.Dispatch(new RecordJob("job" + i));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => host.DrainAsync())));
        Assert.Equal(60, host.Ledger.Entries.Count);
        Assert.Equal(60, host.Ledger.Entries.Distinct().Count());
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_reservation_past_retry_after_is_taken_again_and_the_stale_worker_cannot_delete_it()
    {
        await using var host = QueueHost.Create(db, configure: q => q.AddDatabase("short", _ => db.DataSource, o => o.RetryAfter = 1));
        await host.Bus.Dispatch(new RecordJob("stale")).OnConnection("short");
        var queue = host.Queue.Connection("short");
        var first = await queue.PopAsync("default");
        Assert.NotNull(first);
        Assert.Null(await queue.PopAsync("default"));
        // The reservation expires once the clock's whole second passes reserved_at + retry_after; wait for that
        // rather than for a fixed time, which a loaded machine can overrun or undershoot.
        await Task.Delay(1100);
        var second = await queue.PopAsync("default");
        for (var waited = 0; second is null && waited < 10_000; waited += 100)
        {
            await Task.Delay(100);
            second = await queue.PopAsync("default");
        }
        Assert.NotNull(second);
        Assert.Equal(2, second!.Attempts);
        // The first worker comes back late: its delete is fenced off.
        await first!.DeleteAsync();
        Assert.Single(await RowsAsync());
        await second.DeleteAsync();
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Clear_and_sizes()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("a"));
        await host.Bus.Dispatch(new RecordJob("b"));
        var queue = host.Queue.Connection("database");
        Assert.Equal(2, await queue.SizeAsync());
        Assert.Equal(2, await queue.ClearAsync("default"));
        Assert.Equal(0, await queue.SizeAsync());
    }

    [Fact]
    public async Task Null_connection_discards_jobs()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("gone")).OnConnection("null");
        Assert.Empty(await RowsAsync());
        Assert.Empty(host.Ledger.Entries);
    }

    [Fact]
    public async Task Transactional_dispatch_after_commit_waits_for_the_commit()
    {
        await using var host = QueueHost.Create(db);
        await AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            var bus = new Dispatcher(new TransactionServices(host.Scope.ServiceProvider, transactions));
            await bus.Dispatch(new RecordJob("after")).AfterCommit();
            Assert.Empty(await RowsAsync());
        });
        Assert.Single(await RowsAsync());
    }

    [Fact]
    public async Task Enlisted_dispatch_is_rolled_back_with_the_transaction()
    {
        await using var host = QueueHost.Create(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            var bus = new Dispatcher(new TransactionServices(host.Scope.ServiceProvider, transactions));
            await bus.Dispatch(new RecordJob("rolled back"));
            throw new InvalidOperationException("rollback");
        }).AsTask());
        Assert.Empty(await RowsAsync());
    }

    /// <summary>A service provider that answers IDatabaseTransactions with the given one.</summary>
    private sealed class TransactionServices(IServiceProvider inner, IDatabaseTransactions transactions) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IDatabaseTransactions) ? transactions : inner.GetService(serviceType);
    }
}
