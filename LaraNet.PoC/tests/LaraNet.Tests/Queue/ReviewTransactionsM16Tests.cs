using LaraNet.Core.Queue;
using LaraNet.Data.Events;
using LaraNet.Data.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LaraNet.Tests.Queue;

public sealed class RvParent
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<RvChild> Children { get; set; } = [];
}

public sealed class RvChild
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? ParentId { get; set; }
    public RvParent? Parent { get; set; }
}

public sealed class ReviewDbContext(DbContextOptions<ReviewDbContext> options) : DbContext(options)
{
    public DbSet<RvParent> Parents => Set<RvParent>();
    public DbSet<RvChild> Children => Set<RvChild>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RvParent>(e =>
        {
            e.ToTable("rv_parents");
            e.Property(p => p.Id).HasColumnName("id");
            e.Property(p => p.Name).HasColumnName("name");
            e.HasMany(p => p.Children).WithOne(c => c.Parent).HasForeignKey(c => c.ParentId);
        });
        modelBuilder.Entity<RvChild>(e =>
        {
            e.ToTable("rv_children");
            e.Property(c => c.Id).HasColumnName("id");
            e.Property(c => c.Name).HasColumnName("name");
            e.Property(c => c.ParentId).HasColumnName("parent_id");
        });
    }
}

/// <summary>Cancels the insert of a parent named "cancel-me".</summary>
public sealed class CancellingParentObserver(JobLedger ledger) : ModelObserver<RvParent>
{
    public override ValueTask<bool> Creating(RvParent model, CancellationToken ct) => new(model.Name != "cancel-me");

    public override ValueTask Created(RvParent model, CancellationToken ct)
    {
        ledger.Add("parent-created:" + model.Name);
        return default;
    }
}

/// <summary>Cancels the insert of a child named "cancel-kid".</summary>
public sealed class ChildLedgerObserver(JobLedger ledger) : ModelObserver<RvChild>
{
    public override ValueTask<bool> Creating(RvChild model, CancellationToken ct) => new(model.Name != "cancel-kid");

    public override ValueTask Created(RvChild model, CancellationToken ct)
    {
        ledger.Add("child-created:" + model.Name);
        return default;
    }
}

/// <summary>Review probe P4: an observer that takes the bus in its constructor, from the observer's own scope.</summary>
public sealed class CtorBusObserver(IBus bus) : ModelObserver<RvParent>
{
    public override async ValueTask Created(RvParent model, CancellationToken ct) => await bus.Dispatch(new RecordJob("ctor-bus:" + model.Name));
}

/// <summary>A job whose payload cannot be written: its property getter throws (review probe P12).</summary>
public sealed class UnwritableJob : Job, IShouldQueue
{
    public bool Explode { get; set; }

    public string Boom
    {
        get => Explode ? throw new InvalidOperationException("boom") : "ok";
        set { }
    }

    public void Handle(JobLedger ledger) => ledger.Add("unwritable");
}

/// <summary>
/// The M16 review's transaction findings, each a probe that failed before its fix: 1 (unique lock after rollback),
/// 2 and 11 (batches in the caller's transaction), 3 (observer with a constructor-injected bus), 4 (cancelled
/// principal), 5 (savepoints), 10 (stale worker failing a finished job), 12 (unique job in a chain) and 13
/// (connection strings spelled differently).
/// </summary>
public sealed class ReviewTransactionsM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await db.ResetAsync();
        await using var command = db.DataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS rv_parents (id serial PRIMARY KEY, name text NOT NULL);
            CREATE TABLE IF NOT EXISTS rv_children (id serial PRIMARY KEY, name text NOT NULL, parent_id int NULL REFERENCES rv_parents (id));
            TRUNCATE rv_children, rv_parents RESTART IDENTITY CASCADE;
            """);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private QueueHost Host(Action<IServiceCollection>? configure = null, Action<QueueOptions>? queue = null) => QueueHost.Create(db, configure: queue, services: s =>
    {
        s.AddDbContext<ReviewDbContext>((sp, o) => o.UseNpgsql(db.DataSource).AddLaraNetInterceptors(sp));
        s.AddQueueData<ReviewDbContext>();
        configure?.Invoke(s);
    });

    private async Task<long> CountAsync(string table)
    {
        await using var command = db.DataSource.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static ReviewDbContext Context(QueueHost host) => host.Scope.ServiceProvider.GetRequiredService<ReviewDbContext>();

    // ---- Finding 1 -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding1_a_unique_job_dispatched_in_a_rolled_back_transaction_releases_its_lock()
    {
        await using var host = Host();
        var context = Context(host);
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("u1")));
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await CountAsync("jobs"));

        await using var scope = host.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IBus>().Dispatch(new UniqueRecordJob("u1")));
        Assert.Equal(1, await CountAsync("jobs"));
        // The committed one holds the lock as before.
        Assert.False(await scope.ServiceProvider.GetRequiredService<IBus>().Dispatch(new UniqueRecordJob("u1")));
    }

    [Fact]
    public async Task Finding1_a_unique_job_whose_dispatch_throws_releases_its_lock()
    {
        await using var host = Host();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Bus.Dispatch(new UniqueRecordJob("u2")).OnConnection("missing"));
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("u2")));
    }

    // ---- Findings 2 and 11 -----------------------------------------------------------------------------------

    [Fact]
    public async Task Finding2_a_batch_dispatched_in_a_rolled_back_transaction_is_gone_with_its_jobs()
    {
        await using var host = Host();
        var context = Context(host);
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await host.Bus.Dispatch(new RecordJob("plain"));
            await host.Bus.Batch([new BatchedJob("batch-in-rolled-back-tx")]).DispatchAsync();
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await CountAsync("jobs"));
        Assert.Equal(0, await CountAsync("job_batches"));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var batch = await host.Bus.Batch([new BatchedJob("committed")]).DispatchAsync();
            Assert.Equal(1, batch.TotalJobs);
            // Not visible outside the transaction yet.
            Assert.Equal(0, await CountAsync("job_batches"));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await CountAsync("jobs"));
        await host.DrainAsync();
        Assert.Equal(["committed"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Finding11_a_batch_whose_enqueue_fails_part_way_leaves_no_jobs_and_no_counts()
    {
        await using var host = Host();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await host.Bus.Batch([new RecordJob("ok"), new UnwritableJob { Explode = true }]).DispatchAsync());
        Assert.Equal(0, await CountAsync("jobs"));
        await using var command = db.DataSource.CreateCommand("SELECT total_jobs, pending_jobs FROM job_batches");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));
    }

    // ---- Finding 3 -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding3_an_observer_that_takes_the_bus_in_its_constructor_dispatches_inside_the_saving_transaction()
    {
        await using var host = Host(s => s.AddModelObserver<RvParent, CtorBusObserver>());
        var context = Context(host);
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Parents.Add(new RvParent { Name = "rolled-back" });
            await context.SaveChangesAsync();
            // Enlisted: another connection does not see the job before the commit.
            Assert.Equal(0, await CountAsync("jobs"));
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await CountAsync("jobs"));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Parents.Add(new RvParent { Name = "committed" });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await CountAsync("jobs"));
        await host.DrainAsync();
        Assert.Equal(["ctor-bus:committed"], host.Ledger.Entries);
    }

    // ---- Finding 4 -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding4_cancelling_creating_on_a_new_parent_of_a_new_child_throws_and_saves_nothing()
    {
        await using var host = Host(s =>
        {
            s.AddModelObserver<RvParent, CancellingParentObserver>();
            s.AddModelObserver<RvChild, ChildLedgerObserver>();
        });
        var context = Context(host);
        var child = new RvChild { Name = "kid", Parent = new RvParent { Name = "cancel-me" } };
        context.Children.Add(child);
        var error = await Assert.ThrowsAsync<ModelSaveCancelledException>(() => context.SaveChangesAsync());
        Assert.Same(child.Parent, Assert.Single(error.Cancelled));
        Assert.Same(child, Assert.Single(error.Dependants));
        Assert.Equal(EntityState.Added, context.Entry(child).State);
        Assert.Equal(0, await CountAsync("rv_parents"));
        Assert.Equal(0, await CountAsync("rv_children"));
        Assert.DoesNotContain(host.Ledger.Entries, e => e.StartsWith("child-created", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Finding4_a_parent_holding_a_cancelled_new_child_throws_rather_than_EF_adding_the_child_back()
    {
        await using var host = Host(s => s.AddModelObserver<RvChild, ChildLedgerObserver>());
        var context = Context(host);
        context.Parents.Add(new RvParent { Name = "holder", Children = [new RvChild { Name = "cancel-kid" }] });
        await Assert.ThrowsAsync<ModelSaveCancelledException>(() => context.SaveChangesAsync());
        Assert.Equal(0, await CountAsync("rv_parents"));
        Assert.Equal(0, await CountAsync("rv_children"));
    }

    [Fact]
    public async Task Finding4_a_cancelled_model_with_no_links_is_left_out_and_reported_and_gets_no_created_event()
    {
        await using var host = Host(s => s.AddModelObserver<RvParent, CancellingParentObserver>());
        var context = Context(host);
        var cancelled = new RvParent { Name = "cancel-me" };
        context.Parents.AddRange(cancelled, new RvParent { Name = "kept" });
        Assert.Equal(1, await context.SaveChangesAsync());
        Assert.Same(cancelled, Assert.Single(context.CancelledModels()));
        Assert.Equal(["parent-created:kept"], host.Ledger.Entries);
        Assert.Equal(1, await CountAsync("rv_parents"));
        context.Parents.Add(new RvParent { Name = "next" });
        await context.SaveChangesAsync();
        Assert.Empty(context.CancelledModels());
    }

    // ---- Finding 5 -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding5_an_after_commit_job_inside_a_rolled_back_savepoint_is_dropped()
    {
        await using var host = Host();
        var context = Context(host);
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await transaction.CreateSavepointAsync("inner");
            await host.Bus.Dispatch(new RecordJob("aftercommit-in-rolled-back-savepoint")).AfterCommit();
            await transaction.RollbackToSavepointAsync("inner");
            await transaction.CommitAsync();
        }
        Assert.Equal(0, await CountAsync("jobs"));
    }

    [Fact]
    public async Task Finding5_savepoint_levels_keep_released_work_and_drop_only_the_rolled_back_level()
    {
        await using var host = Host();
        var context = Context(host);
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await host.Bus.Dispatch(new RecordJob("outer")).AfterCommit();
            await transaction.CreateSavepointAsync("a");
            await host.Bus.Dispatch(new RecordJob("released")).AfterCommit();
            await transaction.ReleaseSavepointAsync("a");
            await transaction.CreateSavepointAsync("b");
            await host.Bus.Dispatch(new RecordJob("kept-in-b")).AfterCommit();
            await transaction.CreateSavepointAsync("c");
            await host.Bus.Dispatch(new RecordJob("dropped-in-c")).AfterCommit();
            await transaction.RollbackToSavepointAsync("c");
            await transaction.ReleaseSavepointAsync("c");
            await transaction.ReleaseSavepointAsync("b");
            // EF's own SaveChanges savepoint is created and released around the save, so it leaves no level behind.
            context.Parents.Add(new RvParent { Name = "saved" });
            await context.SaveChangesAsync();
            Assert.Equal(0, TransactionCallbacksInterceptor.SavepointDepth(transaction.GetDbTransaction()));
            await transaction.CommitAsync();
        }
        await host.DrainAsync();
        Assert.Equal(["outer", "released", "kept-in-b"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Finding5_a_unique_after_commit_job_in_a_rolled_back_savepoint_releases_its_lock()
    {
        await using var host = Host();
        var context = Context(host);
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await transaction.CreateSavepointAsync("inner");
            var unique = new UniqueRecordJob("sp");
            unique.AfterCommit();
            Assert.True(await host.Bus.Dispatch(unique));
            await transaction.RollbackToSavepointAsync("inner");
            await transaction.CommitAsync();
        }
        Assert.Equal(0, await CountAsync("jobs"));
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("sp")));
    }

    // ---- Finding 10 ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding10_a_stale_worker_cannot_fail_a_job_another_worker_reserved_and_finished()
    {
        await using var host = Host(queue: q => q.AddDatabase("short", _ => db.DataSource, o => o.RetryAfter = 1));
        await host.Bus.Dispatch(new FailingJob("stale")).OnConnection("short");
        var queue = host.Queue.Connection("short");
        var first = (await queue.PopAsync("default"))!;
        await Task.Delay(2100);
        var second = (await queue.PopAsync("default"))!;
        Assert.Equal(2, second.Attempts);
        foreach (var job in new[] { first, second })
        {
            job.Services = host.Scope.ServiceProvider;
            job.FailedJobs = host.Failer;
        }
        // Attempt 2 succeeds; then attempt 1 comes back late and fails.
        await second.DeleteAsync();
        await first.FailAsync(new InvalidOperationException("late failure of attempt 1"));

        Assert.True(first.ReservationLost);
        Assert.Equal(0, await CountAsync("failed_jobs"));
        Assert.DoesNotContain("stale:failed", host.Ledger.Entries);
        Assert.Equal(0, await CountAsync("jobs"));
    }

    // ---- Finding 12 ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding12_a_unique_job_reached_through_a_chain_takes_its_lock()
    {
        await using var host = Host();
        await host.Bus.Chain([new RecordJob("head"), new UniqueRecordJob("c")]);
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("c")));
        // Run the chain's head: its unique next job finds the lock taken and is not queued.
        await host.DrainAsync(configure: o => o.MaxJobs = 1);
        Assert.Equal(1, await CountAsync("jobs"));
        await host.DrainAsync();
        Assert.Equal(["head", "unique:c"], host.Ledger.Entries);
        // The copy that held the lock ran and released it.
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("c")));
    }

    // ---- Finding 13 ------------------------------------------------------------------------------------------

    private string SpelledDifferently(string? searchPath = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        builder.Host = builder.Host == "localhost" ? "127.0.0.1" : "localhost";
        var schema = searchPath ?? builder.SearchPath;
        builder.SearchPath = null;
        builder.Options = "-c search_path=" + schema;
        builder.Pooling = false;
        return builder.ConnectionString;
    }

    [Fact]
    public async Task Finding13_a_transaction_on_the_same_database_spelled_differently_is_enlisted()
    {
        await using var host = Host();
        await using var connection = new NpgsqlConnection(SpelledDifferently());
        await connection.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var context = new EnqueueContext(host.Scope.ServiceProvider, new AdoDatabaseTransactions(connection, transaction));
            await host.Queue.Connection("database").PushAsync(new RecordJob("spelled"), null, context);
            Assert.Equal(0, await CountAsync("jobs"));
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await CountAsync("jobs"));
    }

    [Fact]
    public async Task Finding13_a_transaction_on_other_tables_is_refused_when_enlistment_is_required()
    {
        await using var host = Host(queue: q => q.AddDatabase("strict", _ => db.DataSource, o => o.EnlistInTransaction = true));
        await using var connection = new NpgsqlConnection(SpelledDifferently("public"));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var context = new EnqueueContext(host.Scope.ServiceProvider, new AdoDatabaseTransactions(connection, transaction));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.Queue.Connection("strict").PushAsync(new RecordJob("refused"), null, context));
        Assert.Equal(0, await CountAsync("jobs"));
    }
}
