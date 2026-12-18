using LaraNet.Core.Queue;
using LaraNet.Data.Eloquent;
using LaraNet.Tests.Cache;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>Raises a strategy-transient error right after the first commit went through.</summary>
public sealed class FixFailAfterCommit : DbTransactionInterceptor
{
    public int Commits { get; private set; }

    public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        => ++Commits == 1 ? throw new FixTransientException() : Task.CompletedTask;
}

/// <summary>The M23 review's fixes that add API: the retry refusal, verifySucceeded, FindManyOrFailAsync, filter keys.</summary>
public sealed class ReviewFixesM23Tests
{
    [Fact]
    public async Task A_retry_that_cannot_put_the_tracker_back_is_refused_and_nothing_is_saved()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        await using var db = database.Create();
        db.Posts.Add(new M23Post { Title = "Added before" }); // inserted by the failed attempt, with a generated key
        var attempt = 0;
        var error = await Assert.ThrowsAsync<TransactionRetryException>(() => db.TransactionAsync(async ct =>
        {
            attempt++;
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException("database is locked");
        }, attempts: 3));
        Assert.Equal(1, attempt);
        Assert.Equal("database is locked", error.InnerException!.Message);
        Assert.Contains("added before the transaction", error.Message, StringComparison.Ordinal);
        await using var fresh = database.Create();
        Assert.Equal(1, await fresh.Posts.CountAsync());
    }

    [Fact]
    public async Task Without_attempts_and_without_a_retrying_strategy_no_snapshot_is_taken_and_errors_pass_through()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        await using var db = database.Create();
        db.Posts.Add(new M23Post { Title = "Added before" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync(async ct =>
        {
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException("database is locked");
        }));
    }

    [Fact]
    public async Task Verify_succeeded_stops_a_strategy_from_running_a_committed_transaction_again()
    {
        foreach (var verify in new[] { true, false })
        {
            await using var database = new M23PostsDatabase(posts: 0);
            var interceptor = new FixFailAfterCommit();
            await using var db = new M23PostsContext(new DbContextOptionsBuilder<M23PostsContext>()
                .UseSqlite(database.Connection, sqlite => sqlite.ExecutionStrategy(d => new FixRetryStrategy(d)))
                .AddInterceptors(EloquentInterceptor.Instance, interceptor).Options);
            var runs = 0;
            var result = await db.TransactionAsync(async ct =>
            {
                runs++;
                db.Posts.Add(new M23Post { Title = "Once" });
                await db.SaveChangesAsync(ct);
                return runs;
            }, attempts: 1, verify ? async ct => await database.Create().Posts.AnyAsync(ct) : null);
            await using var fresh = database.Create();
            if (verify)
            {
                Assert.Equal(1, runs);
                Assert.Equal(1, result);
                Assert.Equal(1, await fresh.Posts.CountAsync());
            }
            else
            {
                // EF Core's documented behaviour without verifySucceeded: the committed work runs again.
                Assert.Equal(2, runs);
                Assert.Equal(2, await fresh.Posts.CountAsync());
            }
        }
    }

    [Fact]
    public async Task Find_many_or_fail_takes_arrays_and_lists()
    {
        await using var database = new M23PostsDatabase(posts: 3);
        await using var db = database.Create();
        int[] ids = [1, 3];
        Assert.Equal([1, 3], (await db.Posts.FindManyOrFailAsync(ids)).Select(p => p.Id).Order());
        var error = await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Posts.FindManyOrFailAsync(new List<int> { 1, 9 }));
        Assert.Equal(["9"], error.Ids);
    }

    [Fact]
    public async Task Filter_keys_are_per_entity_type()
    {
        await using var database = new M23PostsDatabase(posts: 0);
        await using var db = database.Create();
        var post = db.Model.FindEntityType(typeof(M23Post))!;
        var comment = db.Model.FindEntityType(typeof(M23Comment))!;
        Assert.Equal("SoftDeletes:" + typeof(M23Post).FullName, SoftDeletes.FilterKey(post));
        Assert.NotEqual(SoftDeletes.FilterKey(post), SoftDeletes.FilterKey(comment));
        Assert.Equal(["SoftDeletes:" + typeof(M23Post).FullName, "Tenant:" + typeof(M23Post).FullName],
            post.GetDeclaredQueryFilters().Select(f => f.Key).Order());
    }
}

public sealed class FixCounter
{
    public int Id { get; set; }
    public int N { get; set; }
}

public sealed class FixPgContext(DbContextOptions<FixPgContext> options) : DbContext(options)
{
    public DbSet<FixCounter> Counters => Set<FixCounter>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<FixCounter>(e =>
        {
            e.ToTable("fix_counters");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.N).HasColumnName("n");
        });
}

/// <summary>M23 review fixes on PostgreSQL: real deadlocks and serialization failures, and keys of another type.</summary>
[Collection("PostgresM1")]
public sealed class ReviewFixesPostgresM23Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        await using var db = Create();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE fix_counters (id integer PRIMARY KEY, n integer NOT NULL); INSERT INTO fix_counters VALUES (1, 0), (2, 0);");
    }

    public async Task DisposeAsync() => await _schema.DisposeAsync();

    private FixPgContext Create(string? options = null, IInterceptor? interceptor = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(_schema.ConnectionString);
        if (options is not null)
            builder.Options = options;
        var context = new DbContextOptionsBuilder<FixPgContext>().UseNpgsql(builder.ConnectionString);
        if (interceptor is not null)
            context.AddInterceptors(interceptor);
        return new FixPgContext(context.Options);
    }

    /// <summary>The SQLSTATE of each failed commit.</summary>
    private sealed class FailedCommits : DbTransactionInterceptor
    {
        public System.Collections.Concurrent.ConcurrentBag<string> States { get; } = [];

        public override Task TransactionFailedAsync(System.Data.Common.DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Action == "Commit" && eventData.Exception is PostgresException error)
                States.Add(error.SqlState);
            return Task.CompletedTask;
        }
    }

    private static async Task<int> Value(FixPgContext db, int id)
        => await db.Counters.AsNoTracking().Where(c => c.Id == id).Select(c => c.N).SingleAsync();

    [Fact]
    public async Task A_real_deadlock_is_retried_and_both_transactions_commit()
    {
        await using var first = Create();
        await using var second = Create();
        var locked = new CountdownEvent(2);
        var states = new System.Collections.Concurrent.ConcurrentBag<string>();
        var runs = new int[2];

        Task Work(FixPgContext db, int index, int mine, int theirs) => db.TransactionAsync(async ct =>
        {
            var attempt = Interlocked.Increment(ref runs[index]);
            try
            {
                await db.Database.ExecuteSqlAsync($"UPDATE fix_counters SET n = n + 1 WHERE id = {mine}", ct);
                if (attempt == 1)
                {
                    locked.Signal();
                    locked.Wait(TimeSpan.FromSeconds(10), ct);
                }
                await db.Database.ExecuteSqlAsync($"UPDATE fix_counters SET n = n + 10 WHERE id = {theirs}", ct);
            }
            catch (PostgresException error)
            {
                states.Add(error.SqlState);
                throw;
            }
        }, attempts: 3);

        await Task.WhenAll(Task.Run(() => Work(first, 0, 1, 2)), Task.Run(() => Work(second, 1, 2, 1)));
        Assert.Contains(PostgresErrorCodes.DeadlockDetected, states);
        Assert.Equal(3, runs[0] + runs[1]); // one of them ran twice
        await using var read = Create();
        Assert.Equal(11, await Value(read, 1));
        Assert.Equal(11, await Value(read, 2));
    }

    [Fact]
    public async Task A_real_serialization_failure_is_retried()
    {
        var commits = new FailedCommits();
        await using var first = Create(interceptor: commits);
        await using var second = Create(interceptor: commits);
        var read = new CountdownEvent(2);
        var states = new System.Collections.Concurrent.ConcurrentBag<string>();
        var runs = new int[2];

        // Write skew: each reads both rows, then writes the other's from what it read. Serializable lets one commit.
        Task Work(FixPgContext db, int index, int target) => db.TransactionAsync(async ct =>
        {
            var attempt = Interlocked.Increment(ref runs[index]);
            try
            {
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", ct);
                var sum = await db.Counters.AsNoTracking().SumAsync(c => c.N, ct);
                if (attempt == 1)
                {
                    read.Signal();
                    read.Wait(TimeSpan.FromSeconds(10), ct);
                }
                await db.Database.ExecuteSqlAsync($"UPDATE fix_counters SET n = {sum + 1} WHERE id = {target}", ct);
            }
            catch (PostgresException error)
            {
                states.Add(error.SqlState);
                throw;
            }
        }, attempts: 3);

        await Task.WhenAll(Task.Run(() => Work(first, 0, 1)), Task.Run(() => Work(second, 1, 2)));
        // PostgreSQL reports the write skew in the second writer's UPDATE or at its COMMIT: either is retried.
        Assert.Contains(PostgresErrorCodes.SerializationFailure, states.Concat(commits.States));
        Assert.Equal(3, runs[0] + runs[1]);
        await using var check = Create();
        // The retried one saw the other's write: 1 and 2, in some order.
        Assert.Equal([1, 2], new[] { await Value(check, 1), await Value(check, 2) }.Order());
    }

    [Fact]
    public async Task Find_or_fail_with_a_key_of_another_type_is_a_404_on_postgres()
    {
        await using var db = Create();
        var error = await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Counters.FindOrFailAsync("abc"));
        Assert.Equal($"No query results for model [{typeof(FixCounter).FullName}] abc", error.Message);
        Assert.Equal(2, (await db.Counters.FindOrFailAsync(2L)).Id);
        Assert.Equal(1, (await db.Counters.FindOrFailAsync("1")).Id);
        await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Counters.FindOrFailAsync(3_000_000_000L));
    }
}
