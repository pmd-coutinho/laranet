using System.Data.Common;
using System.Runtime.CompilerServices;
using LaraNet.Core.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Data.Queue;

/// <summary>
/// Runs after-commit and rollback callbacks for EF Core transactions (Laravel's <c>DatabaseTransactionsManager</c>):
/// a callback added while a transaction is open waits for its commit, and is dropped on rollback. Savepoints are
/// levels, as Laravel's nested transactions are: a callback belongs to the innermost open savepoint, rolling back to
/// that savepoint drops its after-commit callbacks and runs its rollback callbacks, and releasing it hands its
/// callbacks to the level around it. Add it to the DbContext with
/// <see cref="LaraNetDbContextOptionsExtensions.AddLaraNetInterceptors"/>.
/// </summary>
/// <remarks>
/// EF Core's savepoint events carry no savepoint name, so the levels are a stack: rolling back to a savepoint drops the
/// innermost open level. Code that rolls back to an outer savepoint while inner ones are still open (without releasing
/// them) drops only the innermost level's callbacks. EF's own SaveChanges savepoint is created, then released or
/// rolled back, around each save, so it nests correctly.
/// </remarks>
public sealed class TransactionCallbacksInterceptor : DbTransactionInterceptor
{
    public static readonly TransactionCallbacksInterceptor Instance = new();

    private sealed class Level
    {
        public readonly List<Func<ValueTask>> Commit = [];
        public readonly List<Func<ValueTask>> Rollback = [];
    }

    /// <summary>The levels of one transaction: [0] is the transaction, the rest are open savepoints, innermost last.</summary>
    private sealed class Levels
    {
        public readonly List<Level> Stack = [new()];

        public Level Top => Stack[^1];
    }

    private static readonly ConditionalWeakTable<DbTransaction, Levels> Pending = new();

    /// <summary>Queues <paramref name="callback"/> until <paramref name="transaction"/> commits.</summary>
    public static void AfterCommit(DbTransaction transaction, Func<ValueTask> callback)
    {
        var levels = Pending.GetOrCreateValue(transaction);
        lock (levels)
            levels.Top.Commit.Add(callback);
    }

    /// <summary>Queues <paramref name="callback"/> in case <paramref name="transaction"/> (or the savepoint open now) rolls back.</summary>
    public static void AfterRollback(DbTransaction transaction, Func<ValueTask> callback)
    {
        var levels = Pending.GetOrCreateValue(transaction);
        lock (levels)
            levels.Top.Rollback.Add(callback);
    }

    /// <summary>How many savepoints of <paramref name="transaction"/> are open, as this interceptor saw them.</summary>
    public static int SavepointDepth(DbTransaction transaction)
    {
        if (!Pending.TryGetValue(transaction, out var levels))
            return 0;
        lock (levels)
            return levels.Stack.Count - 1;
    }

    private static List<Func<ValueTask>> Take(DbTransaction transaction, bool committed)
    {
        if (!Pending.TryGetValue(transaction, out var levels))
            return [];
        Pending.Remove(transaction);
        lock (levels)
        {
            // Laravel runs commit callbacks outermost first; rollback callbacks innermost first.
            return committed
                ? [.. levels.Stack.SelectMany(static l => l.Commit)]
                : [.. Enumerable.Reverse(levels.Stack).SelectMany(static l => l.Rollback)];
        }
    }

    private static void Push(DbTransaction transaction)
    {
        var levels = Pending.GetOrCreateValue(transaction);
        lock (levels)
            levels.Stack.Add(new Level());
    }

    /// <summary>Released: the savepoint's callbacks join the level around it (Laravel's <c>stageTransactions</c>).</summary>
    // M23: Laravel's nested commit (and rollback to a savepoint) ends the level without releasing the savepoint, and
    // hands its callbacks to the level around it, as releasing it does.
    internal static void EndLevel(DbTransaction transaction) => Merge(transaction);

    private static void Merge(DbTransaction transaction)
    {
        if (!Pending.TryGetValue(transaction, out var levels))
            return;
        lock (levels)
        {
            if (levels.Stack.Count < 2)
                return;
            var top = levels.Top;
            levels.Stack.RemoveAt(levels.Stack.Count - 1);
            levels.Top.Commit.AddRange(top.Commit);
            levels.Top.Rollback.AddRange(top.Rollback);
        }
    }

    /// <summary>
    /// Rolled back to the savepoint: its after-commit callbacks are dropped and its rollback callbacks run (Laravel's
    /// <c>rollback($connection, $newTransactionLevel)</c>). The savepoint stays open in PostgreSQL, so the level stays,
    /// empty.
    /// </summary>
    private static List<Func<ValueTask>> Discard(DbTransaction transaction)
    {
        if (!Pending.TryGetValue(transaction, out var levels))
            return [];
        lock (levels)
        {
            if (levels.Stack.Count < 2)
                return [];
            var top = levels.Top;
            List<Func<ValueTask>> rollback = [.. top.Rollback];
            top.Commit.Clear();
            top.Rollback.Clear();
            return rollback;
        }
    }

    private static async Task RunAsync(List<Func<ValueTask>> callbacks)
    {
        foreach (var callback in callbacks)
            await callback().ConfigureAwait(false);
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        => RunAsync(Take(transaction, committed: true)).GetAwaiter().GetResult();

    public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        => await RunAsync(Take(transaction, committed: true)).ConfigureAwait(false);

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
        => RunAsync(Take(transaction, committed: false)).GetAwaiter().GetResult();

    public override async Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        => await RunAsync(Take(transaction, committed: false)).ConfigureAwait(false);

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
        => Take(transaction, committed: false);

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Take(transaction, committed: false);
        return Task.CompletedTask;
    }

    public override void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) => Push(transaction);

    public override Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        Push(transaction);
        return Task.CompletedTask;
    }

    public override void ReleasedSavepoint(DbTransaction transaction, TransactionEventData eventData) => Merge(transaction);

    public override Task ReleasedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        Merge(transaction);
        return Task.CompletedTask;
    }

    public override void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData)
        => RunAsync(Discard(transaction)).GetAwaiter().GetResult();

    public override async Task RolledBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
        => await RunAsync(Discard(transaction)).ConfigureAwait(false);
}

/// <summary>
/// The open EF Core transaction of a DbContext, for the queue: a job dispatched inside it on a database connection
/// of the same database is inserted inside it (rolled back with it); an <c>afterCommit</c> job, listener or event
/// waits for the commit.
/// </summary>
public class EfContextTransactions(DbContext db) : IDatabaseTransactions
{
    public bool InTransaction => db.Database.CurrentTransaction is not null;

    public DbConnection? Connection => InTransaction ? db.Database.GetDbConnection() : null;

    public DbTransaction? Transaction => db.Database.CurrentTransaction?.GetDbTransaction();

    public ValueTask AddCallbackAsync(Func<ValueTask> callback)
    {
        if (Transaction is not { } transaction)
            return callback();
        TransactionCallbacksInterceptor.AfterCommit(transaction, callback);
        return ValueTask.CompletedTask;
    }

    public void AddCallbackForRollback(Func<ValueTask> callback)
    {
        if (Transaction is { } transaction)
            TransactionCallbacksInterceptor.AfterRollback(transaction, callback);
    }
}

/// <summary>The scope's <typeparamref name="TDbContext"/> transaction (registered by <c>AddQueueData</c>).</summary>
public sealed class EfDatabaseTransactions<TDbContext>(TDbContext db) : EfContextTransactions(db)
    where TDbContext : DbContext;

/// <summary>
/// Fetches a job's models again by key (Laravel's <c>SerializesModels</c> restoring a model). As Laravel's
/// <c>newQueryForRestoration</c> (<c>newQueryWithoutScopes()-&gt;whereKey($id)</c>), the query ignores every query
/// filter: a model soft deleted after the job was dispatched is still found, and so is one a global scope would hide
/// in the worker (a tenant scope with no tenant set, say). The key came from a model the dispatching code had loaded.
/// </summary>
public sealed class EfQueueModelResolver<TDbContext>(TDbContext db) : IQueueModelResolver
    where TDbContext : DbContext
{
    public async ValueTask<TModel?> FindAsync<TModel, TKey>(TKey id, CancellationToken ct) where TModel : class
    {
        var entity = db.Model.FindEntityType(typeof(TModel));
        if (entity?.FindPrimaryKey() is not { Properties.Count: 1 } key)
            return await db.Set<TModel>().FindAsync([id], ct).ConfigureAwait(false);
        var property = key.Properties[0];
        if (!Eloquent.ModelQueryExtensions.TryKey(id, property.ClrType, out var value))
            return null;
        // A model already tracked by this context is returned as FindAsync returns it.
        if (db.ChangeTracker.Entries<TModel>().FirstOrDefault(e => Equals(e.Property(property.Name).CurrentValue, value)) is { } tracked)
            return tracked.Entity;
        return await db.Set<TModel>().IgnoreQueryFilters()
            .Where(Eloquent.ModelQueryExtensions.KeyEquals<TModel>(property, value))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }
}

public static class LaraNetDbContextOptionsExtensions
{
    /// <summary>
    /// Adds LaraNet's EF Core interceptors: after-commit callbacks and model events (creating, created, updating,
    /// updated, saving, saved, deleting, deleted), observers and automatic model broadcasting, and the Eloquent
    /// conventions: soft deletes (a delete of an <see cref="Eloquent.ISoftDeletes"/> model becomes an update of
    /// <c>DeletedAt</c>, and EF's cascade waits for <c>SaveChanges</c> so related rows are left alone) and timestamps
    /// (<c>CreatedAt</c>/<c>UpdatedAt</c>, from the registered <see cref="TimeProvider"/>).
    /// </summary>
    public static DbContextOptionsBuilder AddLaraNetInterceptors(this DbContextOptionsBuilder options, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        // M23: the Eloquent conventions (soft deletes, timestamps) run after the model events, as in Laravel.
        var eloquent = services.GetService<TimeProvider>() is { } time ? new Eloquent.EloquentInterceptor(time) : Eloquent.EloquentInterceptor.Instance;
        // M24: queries that filter, sort or group on an encrypted column fail instead of quietly matching nothing.
        return options.AddInterceptors(TransactionCallbacksInterceptor.Instance, services.GetRequiredService<Events.ModelEventsInterceptor>(), eloquent,
            Eloquent.SoftDeleteCascadeInterceptor.Instance, Encryption.EncryptedQueryGuard.Instance);
    }
}

public static class LaraNetQueueDataServiceCollectionExtensions
{
    /// <summary>
    /// Connects the queue and events to <typeparamref name="TDbContext"/>: its transactions (enlisted and
    /// after-commit dispatches), its models (queued models fetched again by key) and its model events. Configure
    /// the context with <c>options.AddLaraNetInterceptors(sp)</c>.
    /// </summary>
    public static IServiceCollection AddQueueData<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.Replace(ServiceDescriptor.Scoped<IDatabaseTransactions, EfDatabaseTransactions<TDbContext>>());
        services.Replace(ServiceDescriptor.Scoped<IQueueModelResolver, EfQueueModelResolver<TDbContext>>());
        services.TryAddSingleton<Events.ModelEventsInterceptor>();
        return services;
    }
}
