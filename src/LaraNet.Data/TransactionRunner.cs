using Microsoft.EntityFrameworkCore;

namespace LaraNet.Data;

public readonly record struct TransactionOutcome<TResult>(TResult Value, bool ShouldCommit)
{
    public static TransactionOutcome<TResult> Commit(TResult value) => new(value, true);
    public static TransactionOutcome<TResult> Rollback(TResult value) => new(value, false);
}

/// <summary>
/// Owns the transaction on a scoped context with no pending edits.
/// The callback must save its changes. Rollback detaches all tracked entities.
/// </summary>
public interface ITransactionRunner<TDbContext>
    where TDbContext : DbContext
{
    Task<TResult> ExecuteAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TransactionOutcome<TResult>>> work,
        CancellationToken ct = default);

    Task<TResult> ExecuteAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> work,
        CancellationToken ct = default);
}

public sealed class EfTransactionRunner<TDbContext>(TDbContext db) : ITransactionRunner<TDbContext>
    where TDbContext : DbContext
{
    private readonly TDbContext _db = db ?? throw new ArgumentNullException(nameof(db));

    public async Task<TResult> ExecuteAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TransactionOutcome<TResult>>> work,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        EnsureReady();

        await using var tx = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var outcome = await work(_db, ct).ConfigureAwait(false);
            if (outcome.ShouldCommit)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                _db.ChangeTracker.Clear();
            }

            return outcome.Value;
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original failure (e.g., cancellation or broken connection).
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }

            throw;
        }
    }

    public Task<TResult> ExecuteAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> work,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return ExecuteAsync<TResult>(async (context, token) =>
            TransactionOutcome<TResult>.Commit(await work(context, token).ConfigureAwait(false)), ct);
    }

    private void EnsureReady()
    {
        if (_db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A database transaction is already active on this DbContext.");
        // HasChanges only runs snapshot detection automatically when enabled.
        if (!_db.ChangeTracker.AutoDetectChangesEnabled)
            _db.ChangeTracker.DetectChanges();
        if (_db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Save or discard pending changes before starting a transaction.");
    }
}
