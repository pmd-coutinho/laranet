using System.Data.Common;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data;

/// <summary>
/// Keeps browser sessions in a PostgreSQL table (Laravel's <c>database</c> driver). The cookie carries only the
/// encrypted session ID, so logout and regeneration revoke the old ID on the server, also for requests
/// already in flight with it: a save only updates an existing row and never re-inserts a deleted one. Uses plain SQL on the
/// application's <see cref="DbDataSource"/> (one round trip per load and per save), not EF Core, so saving a
/// session can never flush the request's tracked entities.
/// </summary>
public sealed class PostgresSessionStore : ISessionStore
{
    /// <summary>The DDL for the table, also applied by the sample's migration. <c>{0}</c> is the table name.</summary>
    public const string CreateTableSqlFormat = """
        CREATE TABLE IF NOT EXISTS {0} (
            id text PRIMARY KEY,
            payload text NOT NULL,
            last_activity_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_{0}_expires_at ON {0} (expires_at);
        """;

    private readonly DbDataSource _dataSource;
    private readonly TimeProvider _time;
    private readonly string _load;
    private readonly string _insert;
    private readonly string _update;
    private readonly string _destroy;
    private readonly string _prune;

    /// <param name="dataSource">The application's data source, for example its <c>NpgsqlDataSource</c>.</param>
    /// <param name="table">The table, default <c>laranet_sessions</c>. Letters, digits and underscores only.</param>
    /// <param name="pruneOneIn">Deletes expired rows on one save in this many, Laravel's session lottery. 0 never prunes.</param>
    public PostgresSessionStore(DbDataSource dataSource, string table = "laranet_sessions", TimeProvider? time = null, int pruneOneIn = 100)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        if (string.IsNullOrEmpty(table) || !table.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("The table name may contain only ASCII letters, digits and underscores.", nameof(table));
        _dataSource = dataSource;
        _time = time ?? TimeProvider.System;
        PruneOneIn = pruneOneIn;
        Table = table;
        _load = $"SELECT payload FROM {table} WHERE id = @id AND expires_at > @now";
        _insert = $"INSERT INTO {table} (id, payload, last_activity_at, expires_at) VALUES (@id, @payload, @now, @expires)";
        // Never an upsert: a row deleted by logout or regeneration while a request ran must stay deleted.
        _update = $"UPDATE {table} SET payload = @payload, last_activity_at = @now, expires_at = @expires WHERE id = @id";
        _destroy = $"DELETE FROM {table} WHERE id = @id";
        _prune = $"DELETE FROM {table} WHERE expires_at <= @now";
    }

    public string Table { get; }

    public int PruneOneIn { get; }

    /// <summary>Creates the table when it does not exist. Prefer a migration in production.</summary>
    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(string.Format(System.Globalization.CultureInfo.InvariantCulture, CreateTableSqlFormat, Table));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(_load);
        Add(command, "id", cookieValue);
        Add(command, "now", _time.GetUtcNow().UtcDateTime);
        var payload = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        // The row's ID is the key; a payload naming another ID is corrupt, never a way to switch sessions.
        return payload is null ? null : SessionSerializer.Deserialize(payload) is { } state && state.Id == cookieValue ? state : null;
    }

    public async ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        int rows;
        await using (var command = _dataSource.CreateCommand(exists ? _update : _insert))
        {
            Add(command, "id", state.Id);
            Add(command, "payload", SessionSerializer.Serialize(state));
            Add(command, "now", now);
            Add(command, "expires", expiresAt.UtcDateTime);
            rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (PruneOneIn > 0 && Random.Shared.Next(PruneOneIn) == 0)
            await PruneAsync(ct).ConfigureAwait(false);
        // 0 rows updated: the session was destroyed after this request loaded it. It stays revoked.
        return rows == 1 ? state.Id : null;
    }

    public async ValueTask DestroyAsync(string id, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(_destroy);
        Add(command, "id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Deletes every expired session. Returns the number deleted.</summary>
    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(_prune);
        Add(command, "now", _time.GetUtcNow().UtcDateTime);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

public static class PostgresSessionServiceCollectionExtensions
{
    /// <summary>
    /// Stores web sessions in PostgreSQL through the registered <see cref="DbDataSource"/> (or the one
    /// <paramref name="dataSource"/> returns). Call after <c>AddWeb()</c>.
    /// </summary>
    public static IServiceCollection AddPostgresSessions(
        this IServiceCollection services,
        Func<IServiceProvider, DbDataSource>? dataSource = null,
        string table = "laranet_sessions")
        => services.AddSessionStore(sp => new PostgresSessionStore(
            dataSource?.Invoke(sp) ?? sp.GetRequiredService<DbDataSource>(),
            table,
            sp.GetService<TimeProvider>()));
}
