using System.Data.Common;
using System.Text.Json.Nodes;
using LaraNet.Core.Events;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

/// <summary>A row of <c>failed_jobs</c>.</summary>
public sealed record FailedJobRecord(string Id, string Connection, string Queue, string Payload, string Exception, DateTimeOffset FailedAt);

/// <summary>
/// Where jobs that failed for good are kept (Laravel's <c>FailedJobProviderInterface</c>, with the countable and
/// prunable variants). Ids are the job's uuid, as with Laravel's default <c>database-uuids</c> driver.
/// </summary>
public interface IFailedJobProvider
{
    /// <summary>Stores a failed job (<c>log()</c>); returns its id.</summary>
    ValueTask<string?> LogAsync(string connection, string queue, string payload, Exception exception, CancellationToken ct = default);

    /// <summary>The ids, newest first, optionally of one queue (<c>ids()</c>).</summary>
    ValueTask<IReadOnlyList<string>> IdsAsync(string? queue = null, CancellationToken ct = default);

    /// <summary>Every failed job, newest first (<c>all()</c>).</summary>
    ValueTask<IReadOnlyList<FailedJobRecord>> AllAsync(CancellationToken ct = default);

    ValueTask<FailedJobRecord?> FindAsync(string id, CancellationToken ct = default);

    /// <summary>Deletes one failed job (<c>forget()</c>).</summary>
    ValueTask<bool> ForgetAsync(string id, CancellationToken ct = default);

    /// <summary>Deletes every failed job, or those older than <paramref name="hours"/> (<c>flush()</c>).</summary>
    ValueTask FlushAsync(int? hours = null, CancellationToken ct = default);

    /// <summary>Deletes failed jobs older than <paramref name="before"/>; returns how many (<c>prune()</c>).</summary>
    ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default);

    /// <summary>How many failed jobs there are, optionally on one connection and queue (<c>count()</c>).</summary>
    ValueTask<long> CountAsync(string? connection = null, string? queue = null, CancellationToken ct = default);
}

/// <summary>PostgreSQL's <c>failed_jobs</c> table (Laravel's <c>DatabaseUuidFailedJobProvider</c>).</summary>
public sealed class DatabaseFailedJobProvider(DbDataSource dataSource, string table = "failed_jobs", TimeProvider? time = null) : IFailedJobProvider
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Table { get; } = table;

    /// <summary>Creates the table when missing (Laravel's <c>failed_jobs</c> migration).</summary>
    public async ValueTask EnsureTableAsync(CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {Table} (
                id bigserial PRIMARY KEY,
                uuid varchar(255) NOT NULL UNIQUE,
                connection text NOT NULL,
                queue text NOT NULL,
                payload text NOT NULL,
                exception text NOT NULL,
                failed_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
            )
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private const string UpsertTail = """
        ON CONFLICT (uuid) DO UPDATE SET connection = EXCLUDED.connection, queue = EXCLUDED.queue, payload = EXCLUDED.payload,
            exception = EXCLUDED.exception, failed_at = EXCLUDED.failed_at
        """;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<DbDataSource, Task<bool>> _sameTable = new();

    public async ValueTask<string?> LogAsync(string connection, string queue, string payload, Exception exception, CancellationToken ct = default)
    {
        // A job that fails again after a retry, or is stored again after a crash between storing and deleting it,
        // keeps its uuid: replace the old row, as a unique uuid allows one.
        await using var command = dataSource.CreateCommand($"INSERT INTO {Table} (uuid, connection, queue, payload, exception, failed_at) VALUES ($1, $2, $3, $4, $5, $6) {UpsertTail}");
        var uuid = AddInsertParameters(command, connection, queue, payload, exception);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return uuid;
    }

    /// <summary>Adds uuid, connection, queue, payload, exception and failed_at, in that order; returns the uuid.</summary>
    internal string AddInsertParameters(DbCommand command, string connection, string queue, string payload, Exception exception)
    {
        var uuid = PayloadUuid(payload) ?? Guid.NewGuid().ToString();
        Db.Add(command, uuid);
        Db.Add(command, connection);
        Db.Add(command, queue);
        Db.Add(command, payload);
        Db.Add(command, exception.ToString());
        Db.Add(command, _time.GetUtcNow());
        return uuid;
    }

    /// <summary>
    /// One statement that deletes job <c>$1</c> at attempt <c>$2</c> from <paramref name="jobsTable"/> and, only if
    /// it was there, stores it here (parameters <c>$3</c> to <c>$8</c> as <see cref="AddInsertParameters"/>).
    /// </summary>
    internal string InsertFromDeletedSql(string jobsTable) => $"""
        WITH gone AS (DELETE FROM {jobsTable} WHERE id = $1 AND attempts = $2 RETURNING id)
        INSERT INTO {Table} (uuid, connection, queue, payload, exception, failed_at)
        SELECT $3, $4, $5, $6, $7, $8 FROM gone
        {UpsertTail}
        """;

    /// <summary>True when <paramref name="other"/> reaches this provider's table (same server, database and table oid).</summary>
    internal async ValueTask<bool> IsOnAsync(DbDataSource other)
    {
        if (ReferenceEquals(other, dataSource))
            return true;
        return await _sameTable.GetOrAdd(other, CompareAsync).ConfigureAwait(false);

        async Task<bool> CompareAsync(DbDataSource candidate)
        {
            try
            {
                return await IdentityAsync(candidate).ConfigureAwait(false) is { } theirs && theirs == await IdentityAsync(dataSource).ConfigureAwait(false);
            }
            catch (DbException)
            {
                _sameTable.TryRemove(candidate, out _);
                return false;
            }
        }
    }

    private async Task<string?> IdentityAsync(DbDataSource source)
    {
        await using var command = source.CreateCommand("SELECT pg_postmaster_start_time()::text || '|' || current_database() || '|' || COALESCE(to_regclass($1)::oid::text, '-')");
        Db.Add(command, Table);
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    internal static string? PayloadUuid(string payload)
    {
        try
        {
            return JsonNode.Parse(payload)?["uuid"]?.GetValue<string>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async ValueTask<IReadOnlyList<string>> IdsAsync(string? queue = null, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(queue is null
            ? $"SELECT uuid FROM {Table} ORDER BY id DESC"
            : $"SELECT uuid FROM {Table} WHERE queue = $1 ORDER BY id DESC");
        if (queue is not null)
            Db.Add(command, queue);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            ids.Add(reader.GetString(0));
        return ids;
    }

    public async ValueTask<IReadOnlyList<FailedJobRecord>> AllAsync(CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT uuid, connection, queue, payload, exception, failed_at FROM {Table} ORDER BY id DESC");
        var list = new List<FailedJobRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(Read(reader));
        return list;
    }

    public async ValueTask<FailedJobRecord?> FindAsync(string id, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"SELECT uuid, connection, queue, payload, exception, failed_at FROM {Table} WHERE uuid = $1");
        Db.Add(command, id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    private static FailedJobRecord Read(DbDataReader r)
        => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5));

    public async ValueTask<bool> ForgetAsync(string id, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"DELETE FROM {Table} WHERE uuid = $1");
        Db.Add(command, id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async ValueTask FlushAsync(int? hours = null, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(hours is null ? $"DELETE FROM {Table}" : $"DELETE FROM {Table} WHERE failed_at <= $1");
        if (hours is { } h)
            Db.Add(command, _time.GetUtcNow().AddHours(-h));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"DELETE FROM {Table} WHERE failed_at < $1");
        Db.Add(command, before);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<long> CountAsync(string? connection = null, string? queue = null, CancellationToken ct = default)
    {
        var where = new List<string>();
        await using var command = dataSource.CreateCommand();
        if (connection is not null)
        {
            Db.Add(command, connection);
            where.Add("connection = $" + command.Parameters.Count);
        }
        if (queue is not null)
        {
            Db.Add(command, queue);
            where.Add("queue = $" + command.Parameters.Count);
        }
        command.CommandText = $"SELECT count(*) FROM {Table}" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : string.Empty);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>Failed jobs in memory (tests, or apps without a database). Laravel has no such driver; its file driver is the closest.</summary>
public sealed class InMemoryFailedJobProvider(TimeProvider? time = null) : IFailedJobProvider
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<FailedJobRecord> _rows = [];
    private readonly Lock _gate = new();

    public ValueTask<string?> LogAsync(string connection, string queue, string payload, Exception exception, CancellationToken ct = default)
    {
        var id = DatabaseFailedJobProvider.PayloadUuid(payload) ?? Guid.NewGuid().ToString();
        lock (_gate)
        {
            _rows.RemoveAll(r => r.Id == id);
            _rows.Add(new FailedJobRecord(id, connection, queue, payload, exception.ToString(), _time.GetUtcNow()));
        }
        return ValueTask.FromResult<string?>(id);
    }

    public ValueTask<IReadOnlyList<string>> IdsAsync(string? queue = null, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<string>>([.. Enumerable.Reverse(_rows).Where(r => queue is null || r.Queue == queue).Select(r => r.Id)]);
    }

    public ValueTask<IReadOnlyList<FailedJobRecord>> AllAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<FailedJobRecord>>([.. Enumerable.Reverse(_rows)]);
    }

    public ValueTask<FailedJobRecord?> FindAsync(string id, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult(_rows.FirstOrDefault(r => r.Id == id));
    }

    public ValueTask<bool> ForgetAsync(string id, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult(_rows.RemoveAll(r => r.Id == id) > 0);
    }

    public ValueTask FlushAsync(int? hours = null, CancellationToken ct = default)
    {
        lock (_gate)
            _rows.RemoveAll(r => hours is null || r.FailedAt <= _time.GetUtcNow().AddHours(-hours.Value));
        return ValueTask.CompletedTask;
    }

    public ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult((long)_rows.RemoveAll(r => r.FailedAt < before));
    }

    public ValueTask<long> CountAsync(string? connection = null, string? queue = null, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult((long)_rows.Count(r => (connection is null || r.Connection == connection) && (queue is null || r.Queue == queue)));
    }
}

/// <summary>Keeps nothing (Laravel's <c>null</c> failed job driver).</summary>
public sealed class NullFailedJobProvider : IFailedJobProvider
{
    public ValueTask<string?> LogAsync(string connection, string queue, string payload, Exception exception, CancellationToken ct = default) => ValueTask.FromResult<string?>(null);

    public ValueTask<IReadOnlyList<string>> IdsAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult<IReadOnlyList<string>>([]);

    public ValueTask<IReadOnlyList<FailedJobRecord>> AllAsync(CancellationToken ct = default) => ValueTask.FromResult<IReadOnlyList<FailedJobRecord>>([]);

    public ValueTask<FailedJobRecord?> FindAsync(string id, CancellationToken ct = default) => ValueTask.FromResult<FailedJobRecord?>(null);

    public ValueTask<bool> ForgetAsync(string id, CancellationToken ct = default) => ValueTask.FromResult(true);

    public ValueTask FlushAsync(int? hours = null, CancellationToken ct = default) => ValueTask.CompletedTask;

    public ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default) => ValueTask.FromResult(0L);

    public ValueTask<long> CountAsync(string? connection = null, string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(0L);
}

/// <summary>The <c>queue:retry</c> logic (Laravel's <c>RetryCommand</c>).</summary>
public static class FailedJobRetry
{
    /// <summary>
    /// Pushes a failed job back on its connection and queue with its attempts reset and its <c>retryUntil</c>
    /// refreshed, raises <c>JobRetryRequested</c> and forgets the failed job. False when there is no such job.
    /// </summary>
    public static async ValueTask<bool> RetryAsync(IServiceProvider services, string id, string? queueOverride = null, CancellationToken ct = default)
    {
        var failer = services.GetRequiredService<IFailedJobProvider>();
        if (await failer.FindAsync(id, ct).ConfigureAwait(false) is not { } record)
            return false;
        services.GetService<IEventDispatcher>()?.DispatchIfListened(new JobRetryRequested(record));
        var payload = await RefreshAsync(services, record.Payload, ct).ConfigureAwait(false);
        var manager = services.GetRequiredService<QueueManager>();
        await manager.Connection(record.Connection).PushRawAsync(payload, queueOverride ?? record.Queue, null, null, ct).ConfigureAwait(false);
        await failer.ForgetAsync(id, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary><c>resetAttempts</c> and <c>refreshRetryUntil</c>.</summary>
    internal static async ValueTask<string> RefreshAsync(IServiceProvider services, string payload, CancellationToken ct)
    {
        var node = JsonNode.Parse(payload)!.AsObject();
        if (node.ContainsKey("attempts"))
            node["attempts"] = 0;
        if (node["retryUntil"] is JsonValue && node["data"] is JsonObject data
            && data["commandName"]?.GetValue<string>() is { } name && data["command"] is JsonObject command)
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(command.ToJsonString());
                await using var scope = services.CreateAsyncScope();
                var job = await QueueRegistry.ReadCommandAsync(name, document.RootElement, new QueueInvocation(scope.ServiceProvider, ct)).ConfigureAwait(false);
                if (job is Job { RetryUntil: { } until })
                    node["retryUntil"] = until.ToUnixTimeSeconds();
            }
            catch (Exception)
            {
                // Keep the stored retryUntil when the job cannot be rebuilt.
            }
        }
        return node.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = QueueJson.WriterOptions.Encoder, TypeInfoResolver = QueueJsonContext.Default });
    }
}
