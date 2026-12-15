using System.Data.Common;

namespace LaraNet.Core.Queue;

/// <summary>
/// An ADO.NET transaction with Laravel's after-commit callbacks: <see cref="RunAsync"/> is <c>DB::transaction()</c>
/// for code without EF Core. The database queue inserts inside it, so a job is queued if and only if the
/// transaction commits.
/// </summary>
public sealed class AdoDatabaseTransactions : IDatabaseTransactions
{
    private readonly List<Func<ValueTask>> _afterCommit = [];
    private readonly List<Func<ValueTask>> _afterRollback = [];

    public AdoDatabaseTransactions(DbConnection connection, DbTransaction transaction)
    {
        Connection = connection;
        Transaction = transaction;
    }

    public bool InTransaction => Transaction is not null;

    public DbConnection? Connection { get; private set; }

    public DbTransaction? Transaction { get; private set; }

    public ValueTask AddCallbackAsync(Func<ValueTask> callback)
    {
        if (!InTransaction)
            return callback();
        _afterCommit.Add(callback);
        return ValueTask.CompletedTask;
    }

    public void AddCallbackForRollback(Func<ValueTask> callback)
    {
        if (InTransaction)
            _afterRollback.Add(callback);
    }

    /// <summary>Opens a connection, runs <paramref name="work"/> in a transaction, commits and runs the after-commit callbacks.</summary>
    public static async ValueTask RunAsync(DbDataSource dataSource, Func<IDatabaseTransactions, ValueTask> work, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var state = new AdoDatabaseTransactions(connection, transaction);
        try
        {
            await work(state).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            state.Transaction = null;
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Keep the original failure.
            }
            foreach (var callback in state._afterRollback)
                await callback().ConfigureAwait(false);
            throw;
        }
        state.Transaction = null;
        state.Connection = null;
        foreach (var callback in state._afterCommit)
            await callback().ConfigureAwait(false);
    }
}
