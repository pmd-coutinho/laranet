using System.Data.Common;
using LaraNet.Core.Queue;
using LaraNet.Data.Eloquent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: FindOrFail, FirstOrFail and Sole throw Laravel's exceptions with Laravel's messages (recorded), and
/// <c>TransactionAsync</c> retries on Laravel's concurrency errors only, nests with savepoints and runs inside an
/// EF Core execution strategy.
/// </summary>
public sealed class ModelConveniencesM23Tests(M23ItemsDatabase database) : IClassFixture<M23ItemsDatabase>
{
    private static string Laravel(string name)
        => (string)M23Recording.Section("notFound").Single(r => (string)r!["name"]! == name)!["message"]!;

    private static string Named(Exception error) => error.Message.Replace(typeof(M23Item).FullName!, "Item", StringComparison.Ordinal);

    [Fact]
    public async Task Find_first_and_sole_fail_with_Laravels_messages()
    {
        await using var db = database.Create();
        Assert.Equal("Item 7", (await db.Items.FindOrFailAsync(7)).Title);
        Assert.Equal(Laravel("findOrFail"), Named(await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Items.FindOrFailAsync(99))));
        Assert.Equal(Laravel("findOrFailMany"), Named(await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Items.FindOrFailAsync([1, 98, 99, 98]))));
        Assert.Equal(Laravel("firstOrFail"), Named(await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Items.Where(i => i.Id > 100).FirstOrFailAsync())));
        Assert.Equal(Laravel("sole"), Named(await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Items.Where(i => i.Id > 100).SoleAsync())));
        Assert.Equal(Laravel("soleMany"), (await Assert.ThrowsAsync<MultipleRecordsFoundException>(() => db.Items.Where(i => i.Id < 3).SoleAsync())).Message);

        var found = await db.Items.FindOrFailAsync([1, 2]);
        Assert.Equal(M23Recording.Laravel["findOrFailManyFound"]!.AsArray().Select(static n => (int)n!), found.Select(static i => i.Id).Order());
        // Duplicates count once, as in Laravel (unique ids).
        Assert.Equal(2, (await db.Items.FindOrFailAsync([1, 2, 2])).Count);

        var exception = await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Items.FindOrFailAsync(99));
        Assert.Equal(typeof(M23Item).FullName, exception.Model);
        Assert.Equal(["99"], exception.Ids);

        Assert.Equal(3, (await db.Items.FirstOrFailAsync(i => i.Id == 3)).Id);
        Assert.Equal(4, (await db.Items.SoleAsync(i => i.Id == 4)).Id);
        Assert.Equal("fallback", (await db.Items.FindOrAsync(99, () => new M23Item { Title = "fallback" })).Title);
        Assert.Equal("fallback", (await db.Items.Where(i => i.Id > 100).FirstOrAsync(() => new M23Item { Title = "fallback" })).Title);
        Assert.Equal([5, 6], (await db.Items.FindManyAsync([6, 5, 500])).Select(static i => i.Id).Order());
    }

    private sealed class SqlStateException(string message, string? state) : DbException(message)
    {
        public override string? SqlState => state;
    }

    [Fact]
    public void Concurrency_errors_are_Laravels()
    {
        foreach (var record in M23Recording.Section("concurrency"))
        {
            var message = (string)record!["message"]!;
            var code = (string?)record["code"];
            Exception error = code is null ? new InvalidOperationException(message) : new SqlStateException(message, code);
            // Extension: SQLSTATE 40P01 (PostgreSQL's deadlock) counts whatever the message's language; Laravel
            // reads only 40001 and the English message.
            var expected = (bool)record["result"]! || code == "40P01";
            Assert.True(expected == ConcurrencyErrors.CausedByConcurrencyError(error), $"'{message}' code {code ?? "none"}");
        }
        // EF Core wraps the provider's exception.
        Assert.True(ConcurrencyErrors.CausedByConcurrencyError(new DbUpdateException("save failed", new SqlStateException("x", "40001"))));
        Assert.False(ConcurrencyErrors.CausedByConcurrencyError(new DbUpdateException("save failed", new SqlStateException("x", "23505"))));
    }
}

/// <summary>M23: <c>TransactionAsync</c> on SQLite (savepoints) and inside a retrying execution strategy.</summary>
public sealed class TransactionsM23Tests : IAsyncLifetime
{
    private readonly M23PostsDatabase _database = new(0);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private sealed class Deadlock() : DbException("SQLSTATE[40001]: Serialization failure")
    {
        public override string? SqlState => "40001";
    }

    private async Task<string[]> Titles()
    {
        await using var db = _database.Create();
        return [.. (await db.Posts.WithTrashed().OrderBy(p => p.Id).Select(p => p.Title).ToListAsync())];
    }

    [Fact]
    public async Task A_transaction_commits_or_rolls_back_and_returns_the_callbacks_value()
    {
        await using var db = _database.Create();
        var id = await db.TransactionAsync(async ct =>
        {
            Assert.Equal(1, db.TransactionLevel());
            var post = new M23Post { Title = "committed" };
            db.Posts.Add(post);
            await db.SaveChangesAsync(ct);
            return post.Id;
        });
        Assert.True(id > 0);
        Assert.Equal(0, db.TransactionLevel());

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync(async ct =>
        {
            db.Posts.Add(new M23Post { Title = "rolled back" });
            await db.SaveChangesAsync(ct);
            throw new InvalidOperationException("boom");
        }));
        Assert.Equal(0, db.TransactionLevel());
        Assert.Equal(["committed"], await Titles());
    }

    [Fact]
    public async Task Nested_transactions_are_savepoints()
    {
        await using var db = _database.Create();
        await db.TransactionAsync(async ct =>
        {
            db.Posts.Add(new M23Post { Title = "outer" });
            await db.SaveChangesAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync(async inner =>
            {
                Assert.Equal(2, db.TransactionLevel());
                db.Posts.Add(new M23Post { Title = "inner, rolled back" });
                await db.SaveChangesAsync(inner);
                throw new InvalidOperationException("inner");
            }, ct: ct));
            Assert.Equal(1, db.TransactionLevel());
            db.ChangeTracker.Clear();
            await db.TransactionAsync(async inner =>
            {
                db.Posts.Add(new M23Post { Title = "inner, committed" });
                await db.SaveChangesAsync(inner);
            }, ct: ct);
        });
        Assert.Equal(["outer", "inner, committed"], await Titles());
    }

    [Fact]
    public async Task Concurrency_errors_are_retried_while_attempts_remain_and_others_are_not()
    {
        await using var db = _database.Create();
        var calls = 0;
        var result = await db.TransactionAsync(async ct =>
        {
            calls++;
            db.Posts.Add(new M23Post { Title = "attempt " + calls });
            await db.SaveChangesAsync(ct);
            if (calls < 3)
                throw new Deadlock();
            return calls;
        }, attempts: 3);
        Assert.Equal(3, result);
        // The failed attempts were rolled back, and their entities were not saved again.
        Assert.Equal(["attempt 3"], await Titles());

        calls = 0;
        await Assert.ThrowsAsync<Deadlock>(() => db.TransactionAsync(_ =>
        {
            calls++;
            throw new Deadlock();
        }, attempts: 2));
        Assert.Equal(2, calls);

        calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync(_ =>
        {
            calls++;
            throw new InvalidOperationException("not a concurrency error");
        }, attempts: 5));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_concurrency_error_in_a_nested_transaction_goes_up_as_a_DeadlockException_and_the_outer_one_retries()
    {
        await using var db = _database.Create();
        var outer = 0;
        var inner = 0;
        await db.TransactionAsync(async ct =>
        {
            outer++;
            db.Posts.Add(new M23Post { Title = "outer " + outer });
            await db.SaveChangesAsync(ct);
            await db.TransactionAsync(_ =>
            {
                inner++;
                if (outer == 1)
                    throw new Deadlock();
                return Task.CompletedTask;
            }, attempts: 5, ct: ct);
        }, attempts: 2);
        Assert.Equal(2, outer);
        Assert.Equal(2, inner); // the nested transaction does not retry on its own
        Assert.Equal(["outer 2"], await Titles());

        var error = await Assert.ThrowsAsync<DeadlockException>(() => db.TransactionAsync(ct =>
            db.TransactionAsync(_ => throw new Deadlock(), ct: ct)));
        Assert.IsType<Deadlock>(error.InnerException);
        Assert.Equal(0, db.TransactionLevel());
    }

    private sealed class RetryingStrategy(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 3, TimeSpan.FromMilliseconds(1))
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }

    [Fact]
    public async Task A_transaction_runs_inside_a_retrying_execution_strategy()
    {
        // EF Core refuses a user transaction under a retrying strategy unless it runs inside strategy.Execute: the
        // outermost TransactionAsync does, and the strategy retries the whole transaction on its transient errors.
        RetryingStrategy? strategy = null;
        var options = new DbContextOptionsBuilder<M23PostsContext>()
            .UseSqlite(_database.Connection, o => o.ExecutionStrategy(d => strategy = new RetryingStrategy(d)))
            .Options;
        await using var db = new M23PostsContext(options);
        var runs = 0;
        await db.TransactionAsync(async ct =>
        {
            runs++;
            db.Posts.Add(new M23Post { Title = "run " + runs, CreatedAt = DateTime.UnixEpoch, UpdatedAt = DateTime.UnixEpoch });
            await db.SaveChangesAsync(ct);
            if (runs == 1)
                throw new TimeoutException("transient");
        });
        Assert.NotNull(strategy);
        Assert.Equal(2, runs);
        Assert.Equal(["run 2"], await Titles());

        // A user transaction begun outside it fails at the first save, as EF Core says; TransactionAsync is the way.
        await using (await db.Database.BeginTransactionAsync())
        {
            db.Posts.Add(new M23Post { Title = "outside", CreatedAt = DateTime.UnixEpoch, UpdatedAt = DateTime.UnixEpoch });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
    }
}
