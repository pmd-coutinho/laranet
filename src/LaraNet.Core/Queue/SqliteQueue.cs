using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

/// <summary>
/// The <c>database</c> queue driver for SQLite (using a <see cref="DbConnection"/> factory and <c>BEGIN IMMEDIATE</c>
/// transactions for atomic reservation). A reserved job not finished within <see cref="DatabaseQueueOptions.RetryAfter"/>
/// is reserved again, and deleting/releasing is fenced on the attempt count.
/// </summary>
public sealed class SqliteQueue : QueueBase
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly DatabaseQueueOptions _options;

    public SqliteQueue(IServiceProvider services, Func<DbConnection> connectionFactory, DatabaseQueueOptions? options = null, TimeProvider? time = null)
        : base(services, (options ?? new DatabaseQueueOptions()).Queue, (options ?? new DatabaseQueueOptions()).AfterCommit, time)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _options = options ?? new DatabaseQueueOptions();
        ValidateTable(_options.Table);
    }

    public string Table => _options.Table;

    public int RetryAfter => _options.RetryAfter;

    /// <summary>Creates the jobs table and index when missing.</summary>
    public async ValueTask EnsureTableAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {Table} (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                queue TEXT NOT NULL,
                payload TEXT NOT NULL,
                attempts INTEGER NOT NULL,
                reserved_at INTEGER NULL,
                available_at INTEGER NOT NULL,
                created_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS {Table}_queue_index ON {Table} (queue);
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override async ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = @p0", GetQueue(queue), null, ct).ConfigureAwait(false) ?? 0;

    public override async ValueTask<long> PendingSizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = @p0 AND reserved_at IS NULL AND available_at <= @p1", GetQueue(queue), CurrentTime(), ct).ConfigureAwait(false) ?? 0;

    public override async ValueTask<long> DelayedSizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = @p0 AND reserved_at IS NULL AND available_at > @p1", GetQueue(queue), CurrentTime(), ct).ConfigureAwait(false) ?? 0;

    public override async ValueTask<long> ReservedSizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = @p0 AND reserved_at IS NOT NULL", GetQueue(queue), null, ct).ConfigureAwait(false) ?? 0;

    public override ValueTask<long?> CreationTimeOfOldestPendingJobAsync(string? queue = null, CancellationToken ct = default)
        => ScalarAsync($"SELECT available_at FROM {Table} WHERE queue = @p0 AND reserved_at IS NULL AND available_at <= @p1 ORDER BY available_at ASC LIMIT 1", GetQueue(queue), CurrentTime(), ct);

    public override async ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        var availableAt = AvailableAt(delay);
        var now = CurrentTime();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO {Table} (queue, payload, attempts, reserved_at, available_at, created_at) VALUES (@p0, @p1, @p2, NULL, @p3, @p4); SELECT last_insert_rowid();";
        Add(command, "p0", name);
        Add(command, "p1", payload);
        Add(command, "p2", 0);
        Add(command, "p3", availableAt);
        Add(command, "p4", now);
        var id = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        Services.GetService<QueueSignal>()?.Notify(ConnectionName, name);
        return Convert.ToString(id, CultureInfo.InvariantCulture);
    }

    public override async ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        var now = CurrentTime();
        var expiredReservation = now - _options.RetryAfter;

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            await begin.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            long id;
            int attempts;
            string payload;

            await using (var select = connection.CreateCommand())
            {
                select.CommandText = $"""
                    SELECT id, attempts, payload FROM {Table}
                    WHERE queue = @p0 AND ((reserved_at IS NULL AND available_at <= @p1) OR reserved_at <= @p2)
                    ORDER BY id ASC
                    LIMIT 1
                    """;
                Add(select, "p0", name);
                Add(select, "p1", now);
                Add(select, "p2", expiredReservation);
                await using var reader = await select.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    await ExecAsync(connection, "ROLLBACK").ConfigureAwait(false);
                    return null;
                }
                id = reader.GetInt64(0);
                attempts = reader.GetInt32(1) + 1;
                payload = reader.GetString(2);
            }

            await using (var update = connection.CreateCommand())
            {
                update.CommandText = $"UPDATE {Table} SET reserved_at = @p0, attempts = @p1 WHERE id = @p2";
                Add(update, "p0", now);
                Add(update, "p1", attempts);
                Add(update, "p2", id);
                await update.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await ExecAsync(connection, "COMMIT").ConfigureAwait(false);
            return new SqliteQueuedJob(this, Services, id, attempts, now, payload, ConnectionName, name);
        }
        catch
        {
            try { await ExecAsync(connection, "ROLLBACK").ConfigureAwait(false); } catch { /* ignore */ }
            throw;
        }
    }

    internal async ValueTask<bool> DeleteReservedAsync(long id, int attempts)
    {
        await using var connection = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {Table} WHERE id = @p0 AND attempts = @p1";
        Add(command, "p0", id);
        Add(command, "p1", attempts);
        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
    }

    internal async ValueTask<bool> DeleteAndReleaseAsync(long id, int attempts, int delaySeconds, string queue, bool countAttempt = true)
    {
        var availableAt = AvailableAt(TimeSpan.FromSeconds(Math.Max(0, delaySeconds)));
        var now = CurrentTime();
        var decrement = countAttempt ? 0 : 1;

        await using var connection = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            await begin.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            string? payload = null;
            int currentAttempts = 0;

            await using (var select = connection.CreateCommand())
            {
                select.CommandText = $"SELECT payload, attempts FROM {Table} WHERE id = @p0 AND attempts = @p1";
                Add(select, "p0", id);
                Add(select, "p1", attempts);
                await using var reader = await select.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    await ExecAsync(connection, "ROLLBACK").ConfigureAwait(false);
                    return false;
                }
                payload = reader.GetString(0);
                currentAttempts = Math.Max(reader.GetInt32(1) - decrement, 0);
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.CommandText = $"DELETE FROM {Table} WHERE id = @p0 AND attempts = @p1";
                Add(delete, "p0", id);
                Add(delete, "p1", attempts);
                await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await using (var insert = connection.CreateCommand())
            {
                insert.CommandText = $"INSERT INTO {Table} (queue, payload, attempts, reserved_at, available_at, created_at) VALUES (@p0, @p1, @p2, NULL, @p3, @p4)";
                Add(insert, "p0", queue);
                Add(insert, "p1", payload);
                Add(insert, "p2", currentAttempts);
                Add(insert, "p3", availableAt);
                Add(insert, "p4", now);
                await insert.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await ExecAsync(connection, "COMMIT").ConfigureAwait(false);
            if (delaySeconds <= 0)
                Services.GetService<QueueSignal>()?.Notify(ConnectionName, queue);
            return true;
        }
        catch
        {
            try { await ExecAsync(connection, "ROLLBACK").ConfigureAwait(false); } catch { /* ignore */ }
            throw;
        }
    }

    internal async ValueTask<bool> RenewReservationAsync(long id, int attempts)
    {
        await using var connection = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {Table} SET reserved_at = @p0 WHERE id = @p1 AND attempts = @p2";
        Add(command, "p0", CurrentTime());
        Add(command, "p1", id);
        Add(command, "p2", attempts);
        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
    }

    public override async ValueTask<long> ClearAsync(string? queue = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {Table} WHERE queue = @p0";
        Add(command, "p0", GetQueue(queue));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask<long?> ScalarAsync(string sql, string queue, long? now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, "p0", queue);
        if (now is { } n)
            Add(command, "p1", n);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private async ValueTask<DbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = _connectionFactory() ?? throw new InvalidOperationException("The SQLite queue connection factory returned null.");
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    internal static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    internal static void ValidateTable(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException($"'{name}' is not a valid table name.", nameof(name));
    }
}

/// <summary>A job reserved from a SQLite <c>jobs</c> table.</summary>
public sealed class SqliteQueuedJob : QueuedJob
{
    private readonly SqliteQueue _queue;
    private readonly long _id;
    private readonly int _attempts;
    private readonly string _payload;

    internal SqliteQueuedJob(SqliteQueue queue, IServiceProvider services, long id, int attempts, long reservedAt, string payload, string connectionName, string queueName)
        : base(services, connectionName, queueName)
    {
        _queue = queue;
        _id = id;
        _attempts = attempts;
        ReservedAt = reservedAt;
        _payload = payload;
    }

    public override string JobId => _id.ToString(CultureInfo.InvariantCulture);

    public override string RawBody => _payload;

    public override int Attempts => _attempts;

    public long ReservedAt { get; }

    public override int? ReservationLifetime => _queue.RetryAfter;

    protected override ValueTask<bool> DeleteReservedAsync() => _queue.DeleteReservedAsync(_id, _attempts);

    protected override ValueTask<bool> ReleaseReservedAsync(int delaySeconds, bool countAttempt)
        => _queue.DeleteAndReleaseAsync(_id, _attempts, delaySeconds, Queue, countAttempt);

    public override ValueTask<bool> RenewReservationAsync() => _queue.RenewReservationAsync(_id, _attempts);
}

/// <summary>Stores failed jobs in a SQLite <c>failed_jobs</c> table.</summary>
public sealed class SqliteFailedJobProvider : IFailedJobProvider
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly string _table;
    private readonly TimeProvider _time;

    public SqliteFailedJobProvider(Func<DbConnection> connectionFactory, string table = "failed_jobs", TimeProvider? time = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        SqliteQueue.ValidateTable(table);
        _table = table;
        _time = time ?? TimeProvider.System;
    }

    public string Table => _table;

    public async ValueTask EnsureTableAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                uuid TEXT NOT NULL UNIQUE,
                connection TEXT NOT NULL,
                queue TEXT NOT NULL,
                payload TEXT NOT NULL,
                exception TEXT NOT NULL,
                failed_at TEXT NOT NULL
            )
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<string?> LogAsync(string connectionName, string queue, string payload, Exception exception, CancellationToken ct = default)
    {
        var uuid = DatabaseFailedJobProvider.PayloadUuid(payload) ?? Guid.NewGuid().ToString();
        var failedAt = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO {_table} (uuid, connection, queue, payload, exception, failed_at) VALUES (@p0, @p1, @p2, @p3, @p4, @p5) "
                              + "ON CONFLICT (uuid) DO UPDATE SET connection = excluded.connection, queue = excluded.queue, payload = excluded.payload, exception = excluded.exception, failed_at = excluded.failed_at";
        SqliteQueue.Add(command, "p0", uuid);
        SqliteQueue.Add(command, "p1", connectionName);
        SqliteQueue.Add(command, "p2", queue);
        SqliteQueue.Add(command, "p3", payload);
        SqliteQueue.Add(command, "p4", exception.ToString());
        SqliteQueue.Add(command, "p5", failedAt);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return uuid;
    }

    public async ValueTask<IReadOnlyList<string>> IdsAsync(string? queue = null, CancellationToken ct = default)
    {
        var list = new List<string>();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (queue is not null)
        {
            command.CommandText = $"SELECT uuid FROM {_table} WHERE queue = @p0 ORDER BY id DESC";
            SqliteQueue.Add(command, "p0", queue);
        }
        else
        {
            command.CommandText = $"SELECT uuid FROM {_table} ORDER BY id DESC";
        }
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(reader.GetString(0));
        return list;
    }

    public async ValueTask<IReadOnlyList<FailedJobRecord>> AllAsync(CancellationToken ct = default)
    {
        var list = new List<FailedJobRecord>();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT uuid, connection, queue, payload, exception, failed_at FROM {_table} ORDER BY id DESC";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(Read(reader));
        return list;
    }

    public async ValueTask<FailedJobRecord?> FindAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT uuid, connection, queue, payload, exception, failed_at FROM {_table} WHERE uuid = @p0 LIMIT 1";
        SqliteQueue.Add(command, "p0", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async ValueTask<bool> ForgetAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {_table} WHERE uuid = @p0";
        SqliteQueue.Add(command, "p0", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async ValueTask FlushAsync(int? hours = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (hours is { } h)
        {
            var cutoff = _time.GetUtcNow().UtcDateTime.AddHours(-h).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            command.CommandText = $"DELETE FROM {_table} WHERE failed_at <= @p0";
            SqliteQueue.Add(command, "p0", cutoff);
        }
        else
        {
            command.CommandText = $"DELETE FROM {_table}";
        }
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {_table} WHERE failed_at <= @p0";
        SqliteQueue.Add(command, "p0", before.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<long> CountAsync(string? connection = null, string? queue = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = db.CreateCommand();
        var clauses = new List<string>();
        if (connection is not null)
        {
            SqliteQueue.Add(command, "p0", connection);
            clauses.Add("connection = @p0");
        }
        if (queue is not null)
        {
            var pName = clauses.Count == 0 ? "p0" : "p1";
            SqliteQueue.Add(command, pName, queue);
            clauses.Add($"queue = @{pName}");
        }
        var where = clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
        command.CommandText = $"SELECT count(*) FROM {_table}{where}";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static FailedJobRecord Read(DbDataReader reader)
    {
        var rawDate = reader.GetString(5);
        var failedAt = DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
        return new FailedJobRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), failedAt);
    }

    private async ValueTask<DbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = _connectionFactory() ?? throw new InvalidOperationException("The SQLite failed job provider connection factory returned null.");
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }
}
