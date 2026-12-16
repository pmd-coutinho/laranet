using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue;

/// <summary>
/// Which transaction a dispatch joins. Laravel has one transaction manager per connection, so a dispatch from
/// anywhere inside <c>DB::transaction()</c> is inside the transaction, however the bus was obtained. LaraNet resolves
/// the transaction at dispatch time: the scope's <see cref="IDatabaseTransactions"/> when it is in a transaction,
/// else the ambient one that the code running the transaction set with <see cref="Use"/> (the model-event
/// interceptor sets the saving DbContext's transaction while observers and listeners run, so an observer that took
/// <see cref="IBus"/> in its constructor, from a scope with another DbContext, still joins the save's transaction).
/// </summary>
public static class DatabaseTransactionContext
{
    private static readonly AsyncLocal<IDatabaseTransactions?> Ambient = new();

    /// <summary>The ambient transaction of the current async flow, if any.</summary>
    public static IDatabaseTransactions? Current => Ambient.Value;

    /// <summary>Makes <paramref name="transactions"/> the ambient transaction until the result is disposed.</summary>
    public static IDisposable Use(IDatabaseTransactions? transactions)
    {
        var previous = Ambient.Value;
        Ambient.Value = transactions;
        return new Restore(previous);
    }

    private sealed class Restore(IDatabaseTransactions? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    /// <summary>
    /// The transaction a dispatch from <paramref name="services"/> joins: the scope's when it is open, else the
    /// ambient one when it is open, else the scope's (closed) one.
    /// </summary>
    public static IDatabaseTransactions? Resolve(IServiceProvider? services)
    {
        var scoped = services?.GetService<IDatabaseTransactions>();
        if (scoped is { InTransaction: true })
            return scoped;
        if (Ambient.Value is { InTransaction: true } ambient)
            return ambient;
        return scoped;
    }
}

/// <summary>
/// Decides whether a write to a <see cref="DbDataSource"/> can join a caller's open transaction: only when the
/// transaction's connection reaches the same tables. It asks the server, not the connection string, so
/// <c>localhost</c> and <c>127.0.0.1</c>, a different user, an <c>Options=-c search_path=...</c> or a pooler alias
/// all compare equal when they reach the same table: the identity is the server's start time, the database and the
/// table's oid as the connection resolves it. Each connection string is asked once; a <c>SET search_path</c> run
/// later on a pooled connection is not seen.
/// </summary>
public sealed class DatabaseEnlistment
{
    private static readonly ConcurrentDictionary<string, Task<string?>> Identities = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> Warned = new(StringComparer.Ordinal);

    private readonly DbDataSource _dataSource;
    private readonly string _table;
    private readonly bool? _mode;
    private readonly Type _connectionType;
    private Task<string?>? _own;

    /// <param name="dataSource">Where the writes go when they do not join a transaction.</param>
    /// <param name="table">A table of <paramref name="dataSource"/>, resolved by each connection's search path.</param>
    /// <param name="mode">null: join when possible, warn once when not; true: join or throw; false: never join.</param>
    public DatabaseEnlistment(DbDataSource dataSource, string table, bool? mode)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _table = table;
        _mode = mode;
        using var probe = dataSource.CreateConnection();
        _connectionType = probe.GetType();
    }

    /// <summary>
    /// True when the writes can run on <paramref name="transactions"/>' connection and transaction. False when
    /// there is no open transaction, enlistment is off, or the transaction is on another database (logged once per
    /// connection string). Throws in that last case when enlistment was required.
    /// </summary>
    public async ValueTask<bool> CanEnlistAsync(IDatabaseTransactions? transactions, IServiceProvider? services, CancellationToken ct = default)
    {
        if (_mode == false || transactions is not { InTransaction: true, Connection: { } connection, Transaction: { } transaction })
            return false;
        var own = await (_own ??= OwnIdentityAsync()).ConfigureAwait(false);
        // Another provider (SQLite in tests, say) cannot be the same database, and is not asked.
        var theirs = connection.GetType() == _connectionType
            ? await IdentityOfAsync(connection, transaction, ct).ConfigureAwait(false)
            : null;
        if (own is not null && string.Equals(own, theirs, StringComparison.Ordinal))
            return true;
        var message = $"The open transaction is not on the database of {_table}, so this write is not part of it: it stays if the transaction rolls back.";
        if (_mode == true)
            throw new InvalidOperationException(message + " EnlistInTransaction is true, so the write was refused.");
        if (Warned.TryAdd(connection.ConnectionString + "\n" + _table, true))
            services?.GetService<ILoggerFactory>()?.CreateLogger<DatabaseEnlistment>().LogWarning("{Message} Set EnlistInTransaction = false to silence this, or true to refuse such writes.", message);
        return false;
    }

    private async Task<string?> OwnIdentityAsync()
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync().ConfigureAwait(false);
            return await QueryAsync(connection, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (DbException)
        {
            _own = null;
            return null;
        }
    }

    private Task<string?> IdentityOfAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        var key = connection.ConnectionString + "\n" + _table;
        if (Identities.TryGetValue(key, out var known) && known.IsCompletedSuccessfully)
            return known;
        // Asked on the caller's connection, inside its transaction: a plain read changes nothing.
        var asked = QueryAsync(connection, transaction, ct);
        Identities[key] = asked;
        return asked;
    }

    private async Task<string?> QueryAsync(DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_postmaster_start_time()::text || '|' || current_database() || '|' || COALESCE(to_regclass($1)::oid::text, '')";
        var parameter = command.CreateParameter();
        parameter.Value = _table;
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }
}
