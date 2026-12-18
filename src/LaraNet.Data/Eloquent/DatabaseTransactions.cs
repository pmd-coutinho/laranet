using System.Data.Common;
using System.Runtime.CompilerServices;
using LaraNet.Data.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Laravel's <c>DB::transaction()</c> and manual transactions on a DbContext (M23): nested transactions are
/// savepoints named <c>trans2</c>, <c>trans3</c>, ... as Laravel's, and a transaction that fails with a deadlock or a
/// serialization failure (<see cref="ConcurrencyErrors.CausedByConcurrencyError"/>) is run again, up to the given
/// number of attempts. The outermost transaction runs inside the context's EF Core execution strategy, so a retrying
/// strategy (<c>EnableRetryOnFailure</c>) can retry it as a whole.
/// </summary>
public static class DatabaseTransactions
{
    private sealed class State
    {
        public int Level;
        public IDbContextTransaction? Transaction;
    }

    private static readonly ConditionalWeakTable<DbContext, State> States = new();

    /// <summary>
    /// Runs <paramref name="callback"/> in a transaction and commits it (<c>DB::transaction($callback, $attempts)</c>).
    /// An exception rolls it back (to the savepoint when nested) and is rethrown; a concurrency error is retried while
    /// attempts remain. In a nested transaction a concurrency error throws <see cref="DeadlockException"/>, so the
    /// outermost transaction retries, as Laravel does.
    /// </summary>
    /// <remarks>
    /// <para>Before a retry the change tracker is put back as it was when the transaction began: entities the failed
    /// attempt started tracking are detached, and entities tracked before it get back their state and values. So an
    /// entity loaded before the transaction and changed inside the callback is changed and saved again by the retry.
    /// What cannot be put back (an entity added before the transaction that the failed attempt inserted, for one)
    /// throws <see cref="TransactionRetryException"/> instead of retrying with a wrong tracker.</para>
    /// <para>The outermost transaction runs inside the context's execution strategy. Under a retrying strategy
    /// (<c>EnableRetryOnFailure</c>) a concurrency error is retried here, up to <paramref name="attempts"/>, and never
    /// handed to the strategy as well when <paramref name="attempts"/> is above 1; the strategy retries its other
    /// transient errors, each retry starting again from the snapshot. A strategy that retries after a commit whose
    /// outcome is unknown runs the callback again: pass <c>verifySucceeded</c> to check first.</para>
    /// </remarks>
    public static Task<TResult> TransactionAsync<TResult>(this DbContext db, Func<CancellationToken, Task<TResult>> callback, int attempts = 1, CancellationToken ct = default)
        => TransactionAsync(db, callback, attempts, null, ct);

    /// <summary>
    /// <see cref="TransactionAsync{TResult}(DbContext, Func{CancellationToken, Task{TResult}}, int, CancellationToken)"/>
    /// with a check for a retrying execution strategy: after a transient error, before running the transaction
    /// again, <paramref name="verifySucceeded"/> says whether it committed after all (EF Core's
    /// <c>verifySucceeded</c>), and then the last result is returned without a second run.
    /// </summary>
    public static async Task<TResult> TransactionAsync<TResult>(this DbContext db, Func<CancellationToken, Task<TResult>> callback, int attempts, Func<CancellationToken, Task<bool>>? verifySucceeded, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        if (Current(db).Level > 0)
            return await RunAsync(db, callback, attempts, null, ct).ConfigureAwait(false);
        var strategy = db.Database.CreateExecutionStrategy();
        var retrying = strategy.RetriesOnFailure;
        var snapshot = attempts > 1 || retrying ? TrackerSnapshot.Take(db) : null;
        if (!retrying)
            return await RunAsync(db, callback, attempts, snapshot, ct).ConfigureAwait(false);
        var run = new Run<TResult>(db, callback, attempts, snapshot!, verifySucceeded);
        try
        {
            return await strategy.ExecuteAsync(run, static async (_, run, token) =>
            {
                if (run.Runs++ > 0 && run.LastError is { } last)
                    run.Snapshot.Restore(run.Db, last);
                try
                {
                    return await RunAsync(run.Db, run.Invoke, run.Attempts, run.Snapshot, token).ConfigureAwait(false);
                }
                catch (Exception error) when (run.Attempts > 1 && ConcurrencyErrors.CausedByConcurrencyError(error))
                {
                    // Our attempts are spent: hidden from the strategy, so it does not retry them all again.
                    throw new AttemptsExhausted(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error));
                }
                catch (Exception error)
                {
                    run.LastError = error;
                    throw;
                }
            }, run.Verify is null ? null : static async (_, run, token) =>
                await run.Verify!(token).ConfigureAwait(false)
                    ? new ExecutionResult<TResult>(true, run.Result!)
                    : new ExecutionResult<TResult>(false, default!), ct).ConfigureAwait(false);
        }
        catch (AttemptsExhausted exhausted)
        {
            exhausted.Error.Throw();
            throw;
        }
    }

    private sealed class Run<TResult>(DbContext db, Func<CancellationToken, Task<TResult>> callback, int attempts, TrackerSnapshot snapshot, Func<CancellationToken, Task<bool>>? verify)
    {
        public DbContext Db { get; } = db;
        public Func<CancellationToken, Task<TResult>> Callback { get; } = callback;
        public int Attempts { get; } = attempts;
        public TrackerSnapshot Snapshot { get; } = snapshot;
        public Func<CancellationToken, Task<bool>>? Verify { get; } = verify;
        public int Runs { get; set; }
        public Exception? LastError { get; set; }
        public TResult? Result { get; private set; }

        // The callback, keeping its last result for verifySucceeded: a commit that fails after the callback returned
        // may have gone through.
        public async Task<TResult> Invoke(CancellationToken ct)
        {
            var result = await Callback(ct).ConfigureAwait(false);
            Result = result;
            return result;
        }
    }

    // Not a transient error for any execution strategy (no inner exception, no message a strategy reads), so the
    // strategy rethrows it at once; the concurrency error is rethrown as it was afterwards.
    private sealed class AttemptsExhausted(System.Runtime.ExceptionServices.ExceptionDispatchInfo error) : Exception("The transaction's attempts are spent.")
    {
        public System.Runtime.ExceptionServices.ExceptionDispatchInfo Error { get; } = error;
    }

    /// <summary>Runs <paramref name="callback"/> in a transaction (<c>DB::transaction()</c>) without a result.</summary>
    public static Task TransactionAsync(this DbContext db, Func<CancellationToken, Task> callback, int attempts = 1, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return db.TransactionAsync(async token =>
        {
            await callback(token).ConfigureAwait(false);
            return true;
        }, attempts, ct);
    }

    private static async Task<TResult> RunAsync<TResult>(DbContext db, Func<CancellationToken, Task<TResult>> callback, int attempts, TrackerSnapshot? snapshot, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            await db.BeginTransactionLevelAsync(ct).ConfigureAwait(false);
            TResult result;
            try
            {
                result = await callback(ct).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                await HandleTransactionExceptionAsync(db, error, attempt, attempts, snapshot).ConfigureAwait(false);
                continue;
            }

            try
            {
                await db.CommitTransactionLevelAsync(ct).ConfigureAwait(false);
            }
            catch (Exception error) when (ConcurrencyErrors.CausedByConcurrencyError(error) && attempt < attempts && Current(db).Level == 0)
            {
                // Laravel's handleCommitTransactionException: the level is gone; try again.
                snapshot?.Restore(db, error);
                continue;
            }
            return result;
        }
        throw new InvalidOperationException("The transaction ran out of attempts.");
    }

    // Laravel's handleTransactionException.
    private static async Task HandleTransactionExceptionAsync(DbContext db, Exception error, int attempt, int attempts, TrackerSnapshot? snapshot)
    {
        var state = Current(db);
        var concurrency = ConcurrencyErrors.CausedByConcurrencyError(error);
        if (concurrency && state.Level > 1)
        {
            state.Level--;
            if (state.Transaction?.GetDbTransaction() is { } transaction)
                TransactionCallbacksInterceptor.EndLevel(transaction);
            throw new DeadlockException(error.Message, error);
        }
        await db.RollBackTransactionLevelAsync(ct: CancellationToken.None).ConfigureAwait(false);
        if (concurrency && attempt < attempts && state.Level == 0 && snapshot is not null)
        {
            snapshot.Restore(db, error);
            return;
        }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>The number of open transaction levels (<c>DB::transactionLevel()</c>); a transaction begun elsewhere counts as one.</summary>
    public static int TransactionLevel(this DbContext db) => Current(db).Level;

    /// <summary>
    /// Begins a transaction, or a savepoint <c>trans{level}</c> inside an open one (<c>DB::beginTransaction()</c>).
    /// </summary>
    public static async Task BeginTransactionLevelAsync(this DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var state = Current(db);
        if (state.Level == 0)
        {
            state.Transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            state.Level = 1;
            return;
        }
        var name = "trans" + (state.Level + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await state.Transaction!.CreateSavepointAsync(name, ct).ConfigureAwait(false);
        state.Level++;
    }

    /// <summary>
    /// Commits the innermost level (<c>DB::commit()</c>): the transaction when it is the outermost one, else only the
    /// level count, as Laravel leaves the savepoint in place.
    /// </summary>
    public static async Task CommitTransactionLevelAsync(this DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var state = Current(db);
        if (state.Level == 0)
            throw new InvalidOperationException("There is no open transaction to commit.");
        if (state.Level == 1)
        {
            var transaction = state.Transaction!;
            state.Level = 0;
            state.Transaction = null;
            try
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            return;
        }
        state.Level--;
        if (state.Transaction?.GetDbTransaction() is { } dbTransaction)
            TransactionCallbacksInterceptor.EndLevel(dbTransaction);
    }

    /// <summary>
    /// Rolls back to <paramref name="toLevel"/>, by default the level around the innermost one (<c>DB::rollBack()</c>):
    /// to the savepoint <c>trans{toLevel + 1}</c>, or the whole transaction when <paramref name="toLevel"/> is 0.
    /// </summary>
    public static async Task RollBackTransactionLevelAsync(this DbContext db, int? toLevel = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var state = Current(db);
        var target = toLevel ?? state.Level - 1;
        if (target < 0 || target >= state.Level)
            return;
        var transaction = state.Transaction!;
        if (target == 0)
        {
            state.Level = 0;
            state.Transaction = null;
            try
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            return;
        }
        var name = "trans" + (target + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await transaction.RollbackToSavepointAsync(name, ct).ConfigureAwait(false);
        var dbTransaction = transaction.GetDbTransaction();
        for (var level = state.Level; level > target; level--)
            TransactionCallbacksInterceptor.EndLevel(dbTransaction);
        state.Level = target;
    }

    // The levels of the context's transaction. A transaction begun elsewhere (db.Database.BeginTransaction) counts as
    // level 1, so a nested call makes a savepoint in it and never commits it.
    private static State Current(DbContext db)
    {
        var state = States.GetOrCreateValue(db);
        var current = db.Database.CurrentTransaction;
        if (!ReferenceEquals(current, state.Transaction))
        {
            state.Transaction = current;
            state.Level = current is null ? 0 : 1;
        }
        return state;
    }
}

/// <summary>
/// Thrown by a nested transaction that failed with a concurrency error (Laravel's <c>DeadlockException</c>): the
/// savepoint cannot be retried on its own, so the error goes up to the outermost transaction, which can retry.
/// </summary>
public sealed class DeadlockException(string message, Exception inner) : DbException(message, inner);

/// <summary>Laravel's <c>ConcurrencyErrorDetector</c>: which exceptions a transaction retry can fix.</summary>
public static class ConcurrencyErrors
{
    private static readonly string[] Messages =
    [
        "Deadlock found when trying to get lock",
        "deadlock detected",
        "The database file is locked",
        "database is locked",
        "database table is locked",
        "A table in the database is locked",
        "has been chosen as the deadlock victim",
        "Lock wait timeout exceeded; try restarting transaction",
        "WSREP detected deadlock/conflict and aborted the transaction. Try restarting the transaction",
        "Record has changed since last read in table",
        "Deadlock: wait-for graph cycle detected",
    ];

    /// <summary>
    /// Whether <paramref name="error"/> is a deadlock or serialization failure: a <see cref="DbException"/> with
    /// SQLSTATE <c>40001</c> (Laravel's PDO code check) or <c>40P01</c> (PostgreSQL's deadlock, whatever the
    /// server's message language), or a message with one of Laravel's phrases (PostgreSQL's
    /// <c>deadlock detected</c>, SQLite's <c>database is locked</c>, SQL Server's deadlock victim, MySQL's). EF Core
    /// wraps provider exceptions (<c>DbUpdateException</c>), so the inner exceptions are read too.
    /// </summary>
    public static bool CausedByConcurrencyError(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            // 40001 is Laravel's PDO code check; 40P01 is PostgreSQL's deadlock_detected, whose message
            // ("deadlock detected") is translated by the server's lc_messages.
            if (current is DbException { SqlState: "40001" or "40P01" })
                return true;
            foreach (var message in Messages)
            {
                if (current.Message.Contains(message, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }
}
