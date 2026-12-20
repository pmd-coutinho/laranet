using System.Data;
using System.Data.Common;
using System.Globalization;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data;

/// <summary>
/// Keeps browser sessions in a SQLite table (Laravel's <c>database</c> driver on SQLite). The cookie carries only the
/// encrypted session ID, so logout and regeneration revoke the old ID on the server. A save only updates an existing
/// row and never re-inserts a deleted one.
/// </summary>
public sealed class SqliteSessionStore : ISessionStore
{
    /// <summary>DDL matching Laravel's <c>sessions</c> table (plus LaraNet's <c>expires_at</c> column for pruning).</summary>
    public const string CreateTableSqlFormat = """
        CREATE TABLE IF NOT EXISTS {0} (
            id TEXT PRIMARY KEY,
            payload TEXT NOT NULL,
            last_activity_at TEXT NOT NULL,
            expires_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_{0}_expires_at ON {0} (expires_at);
        """;

    private readonly Func<DbConnection> _connectionFactory;
    private readonly TimeProvider _time;
    private readonly string _load;
    private readonly string _insert;
    private readonly string _update;
    private readonly string _destroy;
    private readonly string _prune;

    public SqliteSessionStore(Func<DbConnection> connectionFactory, string table = "sessions", TimeProvider? time = null, int pruneOneIn = 100)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        if (string.IsNullOrEmpty(table) || !table.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("The table name may contain only ASCII letters, digits and underscores.", nameof(table));
        _connectionFactory = connectionFactory;
        _time = time ?? TimeProvider.System;
        PruneOneIn = pruneOneIn;
        Table = table;
        _load = $"SELECT payload FROM {table} WHERE id = @id AND expires_at > @now";
        _insert = $"INSERT INTO {table} (id, payload, last_activity_at, expires_at) VALUES (@id, @payload, @now, @expires)";
        _update = $"UPDATE {table} SET payload = @payload, last_activity_at = @now, expires_at = @expires WHERE id = @id";
        _destroy = $"DELETE FROM {table} WHERE id = @id";
        _prune = $"DELETE FROM {table} WHERE expires_at <= @now";
    }

    public string Table { get; }

    public int PruneOneIn { get; }

    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = string.Format(CultureInfo.InvariantCulture, CreateTableSqlFormat, Table);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _load;
        Add(command, "id", cookieValue);
        Add(command, "now", Format(_time.GetUtcNow()));
        var payload = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return payload is null ? null : SessionSerializer.Deserialize(payload) is { } state && state.Id == cookieValue ? state : null;
    }

    public async ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        int rows;
        await using (var connection = await OpenAsync(ct).ConfigureAwait(false))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = exists ? _update : _insert;
            Add(command, "id", state.Id);
            Add(command, "payload", SessionSerializer.Serialize(state));
            Add(command, "now", Format(now));
            Add(command, "expires", Format(expiresAt));
            rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (PruneOneIn > 0 && Random.Shared.Next(PruneOneIn) == 0)
            await PruneAsync(ct).ConfigureAwait(false);
        return rows == 1 ? state.Id : null;
    }

    public async ValueTask DestroyAsync(string id, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _destroy;
        Add(command, "id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _prune;
        Add(command, "now", Format(_time.GetUtcNow()));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask<DbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = _connectionFactory() ?? throw new InvalidOperationException("The SQLite session store connection factory returned null.");
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

public static class SqliteSessionServiceCollectionExtensions
{
    /// <summary>
    /// Stores web sessions in SQLite through the supplied <see cref="DbConnection"/> factory. Call after <c>AddWeb()</c>.
    /// </summary>
    public static IServiceCollection AddSqliteSessions(
        this IServiceCollection services,
        Func<IServiceProvider, DbConnection> connectionFactory,
        string table = "sessions")
        => services.AddSessionStore(sp => new SqliteSessionStore(
            () => connectionFactory(sp),
            table,
            sp.GetService<TimeProvider>()));
}
