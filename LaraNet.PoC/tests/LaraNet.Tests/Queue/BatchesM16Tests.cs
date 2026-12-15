using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>
/// M16: Bus::batch on the database driver and job_batches table. Ports Laravel's BusBatchTest
/// (then/catch/finally/progress, allowFailures, cancel, add, chains inside batches) and DatabaseBatchRepository tests.
/// </summary>
public sealed class BatchesM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_successful_batch_runs_progress_then_and_finally()
    {
        await using var host = QueueHost.Create(db);
        var dispatched = 0;
        host.Events.Listen<BatchDispatched>(_ => dispatched++);
        var batch = await host.Bus.Batch([new BatchedJob("a"), new BatchedJob("b")])
            .Progress(new LedgerCallback("progress"))
            .Then(new LedgerCallback("then"))
            .Catch(new LedgerCallback("catch"))
            .Finally(new LedgerCallback("finally"))
            .WithName("pair")
            .DispatchAsync();

        Assert.Equal(1, dispatched);
        Assert.Equal("pair", batch.Name);
        Assert.Equal(2, batch.TotalJobs);
        Assert.Equal(2, batch.PendingJobs);
        await host.DrainAsync();

        Assert.Equal(["a", "progress:1/2:0", "b", "progress:2/2:0", "then:2/2:0", "finally:2/2:0"], host.Ledger.Entries);
        var fresh = (await host.Bus.FindBatchAsync(batch.Id))!;
        Assert.True(fresh.Finished());
        Assert.Equal(100, fresh.Progress());
        Assert.False(fresh.HasFailures());
    }

    [Fact]
    public async Task A_failure_cancels_the_batch_and_runs_catch_once()
    {
        await using var host = QueueHost.Create(db);
        var batch = await host.Bus.Batch([new BatchedJob("a") { Fail = true }, new BatchedJob("b"), new BatchedJob("c") { Fail = true }])
            .Then(new LedgerCallback("then"))
            .Catch(new LedgerCallback("catch"))
            .Finally(new LedgerCallback("finally"))
            .DispatchAsync();
        await host.DrainAsync();

        // The first failure cancels the batch; later jobs see it cancelled and skip themselves.
        // As in Laravel, a failed job keeps its pending count (processed = total - pending), and finally runs once
        // pending - failed reaches zero.
        Assert.Equal(["catch:0/3:1:a failed", "b:skipped", "c:skipped", "finally:2/3:1"], host.Ledger.Entries);
        var fresh = (await host.Bus.FindBatchAsync(batch.Id))!;
        Assert.True(fresh.Cancelled);
        Assert.Equal(1, fresh.FailedJobs);
        Assert.Single(fresh.FailedJobIds);
        // Laravel's cancel() sets finished_at too.
        Assert.True(fresh.Finished());
    }

    [Fact]
    public async Task AllowFailures_keeps_going_and_runs_finally_but_not_then()
    {
        await using var host = QueueHost.Create(db);
        var batch = await host.Bus.Batch([new BatchedJob("a") { Fail = true }, new BatchedJob("b")])
            .AllowFailures()
            .Then(new LedgerCallback("then"))
            .Catch(new LedgerCallback("catch"))
            .Finally(new LedgerCallback("finally"))
            .DispatchAsync();
        await host.DrainAsync();

        Assert.Equal(["catch:0/2:1:a failed", "b", "finally:1/2:1"], host.Ledger.Entries);
        var fresh = (await host.Bus.FindBatchAsync(batch.Id))!;
        Assert.False(fresh.Cancelled);
        // A failed job never decrements pending_jobs, so the batch is not marked finished (as in Laravel).
        Assert.False(fresh.Finished());
        Assert.Single(await host.Failer.AllAsync());
    }

    [Fact]
    public async Task A_job_can_add_jobs_to_its_batch()
    {
        await using var host = QueueHost.Create(db);
        var batch = await host.Bus.Batch([new AddingBatchJob("parent")]).Then(new LedgerCallback("then")).DispatchAsync();
        await host.DrainAsync();
        Assert.Equal(["parent", "parent.child", "then:2/2:0"], host.Ledger.Entries);
        Assert.Equal(2, (await host.Bus.FindBatchAsync(batch.Id))!.TotalJobs);
    }

    [Fact]
    public async Task A_chain_inside_a_batch_runs_in_order()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Batch([new Job[] { new BatchedJob("c1"), new BatchedJob("c2") }, new BatchedJob("solo")])
            .Then(new LedgerCallback("then"))
            .DispatchAsync();
        await host.DrainAsync();
        var entries = host.Ledger.Entries;
        Assert.True(entries.ToList().IndexOf("c1") < entries.ToList().IndexOf("c2"));
        Assert.Contains("solo", entries);
        Assert.Equal("then:3/3:0", entries[^1]);
    }

    [Fact]
    public async Task Cancel_makes_later_jobs_skip()
    {
        await using var host = QueueHost.Create(db);
        var batch = await host.Bus.Batch([new CancellingBatchJob(), new BatchedJob("after")]).DispatchAsync();
        await host.DrainAsync();
        Assert.Equal(["cancel", "after:skipped"], host.Ledger.Entries);
        Assert.True((await host.Bus.FindBatchAsync(batch.Id))!.Cancelled);
    }

    [Fact]
    public async Task Batch_on_a_named_queue()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Batch([new BatchedJob("q")]).OnQueue("batches").DispatchAsync();
        await host.DrainAsync();
        Assert.Empty(host.Ledger.Entries);
        await host.DrainAsync(queue: "batches");
        Assert.Equal(["q"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Prune_finished_batches()
    {
        await using var host = QueueHost.Create(db);
        var batch = await host.Bus.Batch([new BatchedJob("p")]).DispatchAsync();
        await host.DrainAsync();
        var repository = new DatabaseBatchRepository(db.DataSource);
        Assert.Equal(0, await repository.PruneAsync(DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.Equal(1, await repository.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Null(await host.Bus.FindBatchAsync(batch.Id));
    }

    [Fact]
    public async Task An_empty_batch_finishes_at_once()
    {
        await using var host = QueueHost.Create(db);
        var batch = await host.Bus.Batch([]).Then(new LedgerCallback("then")).Finally(new LedgerCallback("finally")).DispatchAsync();
        await host.DrainAsync();
        Assert.Equal(0, batch.TotalJobs);
    }
}
