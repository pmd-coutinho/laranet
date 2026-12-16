using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

/// <summary>Options of a <c>database</c> connection (Laravel's <c>config/queue.php</c> entry).</summary>
public sealed class DatabaseQueueOptions
{
    /// <summary>The jobs table (<c>table</c>).</summary>
    public string Table { get; set; } = "jobs";

    /// <summary>The default queue (<c>queue</c>).</summary>
    public string Queue { get; set; } = "default";

    /// <summary>
    /// Seconds after which a reserved job that was neither deleted nor released is handed out again
    /// (<c>retry_after</c>): a worker that crashed or was killed mid-job leaves its job reserved, and another worker
    /// takes it once this passes. Keep it longer than the longest job's timeout. Laravel's config default is 90.
    /// </summary>
    public int RetryAfter { get; set; } = 90;

    /// <summary>Queue jobs only after the open transaction commits (<c>after_commit</c>).</summary>
    public bool AfterCommit { get; set; }

    /// <summary>
    /// Insert inside the dispatching scope's open transaction when it reaches the same jobs table, so the job is
    /// queued if and only if the transaction commits: what Laravel does when the queue uses the connection the code
    /// dispatches on. The server is asked (see <see cref="DatabaseEnlistment"/>), so differently spelled connection
    /// strings to the same database still join. null (the default): join when possible, and log a warning once when
    /// a transaction is open on another database. true: join or throw. false: never join.
    /// </summary>
    public bool? EnlistInTransaction { get; set; }
}

/// <summary>
/// The <c>database</c> driver on PostgreSQL (Laravel's <c>DatabaseQueue</c>): a job is reserved with one
/// <c>UPDATE ... FOR UPDATE SKIP LOCKED</c>, so concurrent workers never take the same job and never wait on each
/// other. A reserved job not finished within <see cref="DatabaseQueueOptions.RetryAfter"/> is reserved again (its
/// attempts count up). Deleting and releasing are fenced on the attempt count, so a worker whose job was taken over
/// after <c>retry_after</c> cannot delete or release the new reservation.
/// </summary>
public sealed class DatabaseQueue : QueueBase
{
    private readonly DbDataSource _dataSource;
    private readonly DatabaseQueueOptions _options;
    private readonly string _popSql;
    private readonly string _insertSql;
    private readonly DatabaseEnlistment _enlistment;

    public DatabaseQueue(IServiceProvider services, DbDataSource dataSource, DatabaseQueueOptions? options = null, TimeProvider? time = null)
        : base(services, (options ?? new DatabaseQueueOptions()).Queue, (options ?? new DatabaseQueueOptions()).AfterCommit, time)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _options = options ?? new DatabaseQueueOptions();
        var t = _options.Table;
        _popSql = $"""
            UPDATE {t} SET reserved_at = $2, attempts = attempts + 1
            WHERE id = (
                SELECT id FROM {t}
                WHERE queue = $1 AND ((reserved_at IS NULL AND available_at <= $2) OR reserved_at <= $3)
                ORDER BY id ASC
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING id, attempts, reserved_at, payload
            """;
        _insertSql = $"INSERT INTO {t} (queue, payload, attempts, reserved_at, available_at, created_at) VALUES ($1, $2, $3, NULL, $4, $5) RETURNING id";
        _enlistment = new DatabaseEnlistment(dataSource, _options.Table, _options.EnlistInTransaction);
    }

    public string Table => _options.Table;

    public int RetryAfter => _options.RetryAfter;

    public DbDataSource DataSource => _dataSource;

    /// <summary>Creates the jobs table when missing (Laravel's <c>make:queue-table</c> migration).</summary>
    public async ValueTask EnsureTableAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {Table} (
                id bigserial PRIMARY KEY,
                queue varchar(255) NOT NULL,
                payload text NOT NULL,
                attempts smallint NOT NULL,
                reserved_at bigint NULL,
                available_at bigint NOT NULL,
                created_at bigint NOT NULL
            );
            CREATE INDEX IF NOT EXISTS {Table}_queue_index ON {Table} (queue);
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override async ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = $1", GetQueue(queue), null, ct).ConfigureAwait(false) ?? 0;

    public override async ValueTask<long> PendingSizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = $1 AND reserved_at IS NULL AND available_at <= $2", GetQueue(queue), CurrentTime(), ct).ConfigureAwait(false) ?? 0;

    public override async ValueTask<long> DelayedSizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = $1 AND reserved_at IS NULL AND available_at > $2", GetQueue(queue), CurrentTime(), ct).ConfigureAwait(false) ?? 0;

    public override async ValueTask<long> ReservedSizeAsync(string? queue = null, CancellationToken ct = default)
        => await ScalarAsync($"SELECT count(*) FROM {Table} WHERE queue = $1 AND reserved_at IS NOT NULL", GetQueue(queue), null, ct).ConfigureAwait(false) ?? 0;

    public override ValueTask<long?> CreationTimeOfOldestPendingJobAsync(string? queue = null, CancellationToken ct = default)
        => ScalarAsync($"SELECT available_at FROM {Table} WHERE queue = $1 AND reserved_at IS NULL AND available_at <= $2 ORDER BY available_at ASC LIMIT 1", GetQueue(queue), CurrentTime(), ct);

    private async ValueTask<long?> ScalarAsync(string sql, string queue, long? now, CancellationToken ct)
    {
        await using var command = _dataSource.CreateCommand(sql);
        Db.Add(command, queue);
        if (now is { } n)
            Db.Add(command, n);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public override ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default)
        => PushToDatabaseAsync(GetQueue(queue), payload, delay, 0, context, ct);

    /// <summary>True when a push from <paramref name="context"/> is inserted inside its open transaction.</summary>
    protected override ValueTask<bool> WillEnlistAsync(EnqueueContext? context, CancellationToken ct)
        => _enlistment.CanEnlistAsync(context?.Transactions, context?.Services ?? Services, ct);

    /// <summary>Inserts a job row (<c>pushToDatabase</c>), inside the scope's transaction when it can.</summary>
    private async ValueTask<string?> PushToDatabaseAsync(string queue, string payload, TimeSpan? delay, int attempts, EnqueueContext? context, CancellationToken ct)
    {
        var availableAt = AvailableAt(delay);
        var transactions = context?.Transactions;
        object? id;
        if (transactions is not null && await WillEnlistAsync(context, ct).ConfigureAwait(false))
        {
            await using var command = transactions.Connection!.CreateCommand();
            command.Transaction = transactions.Transaction;
            command.CommandText = _insertSql;
            AddInsertParameters(command, queue, payload, attempts, availableAt);
            id = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            var signal = Services.GetService<QueueSignal>();
            if (signal is not null)
                await transactions.AddCallbackAsync(() =>
                {
                    signal.Notify(ConnectionName, queue);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
        }
        else
        {
            await using var command = _dataSource.CreateCommand(_insertSql);
            AddInsertParameters(command, queue, payload, attempts, availableAt);
            id = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            Services.GetService<QueueSignal>()?.Notify(ConnectionName, queue);
        }
        return Convert.ToString(id, System.Globalization.CultureInfo.InvariantCulture);
    }

    private void AddInsertParameters(DbCommand command, string queue, string payload, int attempts, long availableAt)
    {
        Db.Add(command, queue);
        Db.Add(command, payload);
        Db.Add(command, (short)attempts);
        Db.Add(command, availableAt);
        Db.Add(command, CurrentTime());
    }

    /// <summary>Reserves the next available job, or one whose reservation is older than <c>retry_after</c> (<c>pop()</c>).</summary>
    public override async ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        var now = CurrentTime();
        await using var command = _dataSource.CreateCommand(_popSql);
        Db.Add(command, name);
        Db.Add(command, now);
        Db.Add(command, now - _options.RetryAfter);
        // Once the UPDATE runs, read its row even if the worker is stopping: an unread reservation would only come
        // back after retry_after.
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
            return null;
        return new DatabaseQueuedJob(this, Services, reader.GetInt64(0), reader.GetInt16(1), reader.GetInt64(2), reader.GetString(3), ConnectionName, name);
    }

    /// <summary>Deletes a reservation, unless another worker has reserved the job since (<c>deleteReserved</c>).</summary>
    internal async ValueTask<bool> DeleteReservedAsync(long id, int attempts)
    {
        await using var command = _dataSource.CreateCommand($"DELETE FROM {Table} WHERE id = $1 AND attempts = $2");
        Db.Add(command, id);
        Db.Add(command, (short)attempts);
        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Puts a reservation back as a new row available after <paramref name="delaySeconds"/> (<c>deleteAndRelease</c>),
    /// unless another worker has reserved the job since. The new row keeps the attempts, or one fewer when
    /// <paramref name="countAttempt"/> is false (a job that a shutdown stopped did not use its attempt).
    /// </summary>
    internal async ValueTask<bool> DeleteAndReleaseAsync(long id, int attempts, int delaySeconds, string queue, bool countAttempt = true)
    {
        await using var command = _dataSource.CreateCommand($"""
            WITH gone AS (DELETE FROM {Table} WHERE id = $1 AND attempts = $2 RETURNING queue, payload, attempts)
            INSERT INTO {Table} (queue, payload, attempts, reserved_at, available_at, created_at)
            SELECT queue, payload, GREATEST(attempts - $5, 0), NULL, $3, $4 FROM gone
            """);
        Db.Add(command, id);
        Db.Add(command, (short)attempts);
        Db.Add(command, AvailableAt(TimeSpan.FromSeconds(Math.Max(0, delaySeconds))));
        Db.Add(command, CurrentTime());
        Db.Add(command, (short)(countAttempt ? 0 : 1));
        var released = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        if (released && delaySeconds <= 0)
            Services.GetService<QueueSignal>()?.Notify(ConnectionName, queue);
        return released;
    }

    /// <summary>Stamps the reservation again so it does not expire, unless another worker has reserved the job since.</summary>
    internal async ValueTask<bool> RenewReservationAsync(long id, int attempts)
    {
        await using var command = _dataSource.CreateCommand($"UPDATE {Table} SET reserved_at = $3 WHERE id = $1 AND attempts = $2");
        Db.Add(command, id);
        Db.Add(command, (short)attempts);
        Db.Add(command, CurrentTime());
        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Deletes a reservation and stores it as failed in one statement, when <paramref name="failer"/> is a
    /// <c>failed_jobs</c> table on this database: either both happen or neither. Returns null when the failer is
    /// elsewhere, else whether this worker still held the reservation.
    /// </summary>
    internal async ValueTask<bool?> DeleteAsFailedAsync(long id, int attempts, IFailedJobProvider failer, string queue, string payload, Exception error)
    {
        if (failer is not DatabaseFailedJobProvider database || !await database.IsOnAsync(_dataSource).ConfigureAwait(false))
            return null;
        await using var command = _dataSource.CreateCommand(database.InsertFromDeletedSql(Table));
        Db.Add(command, id);
        Db.Add(command, (short)attempts);
        database.AddInsertParameters(command, ConnectionName, queue, payload, error);
        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
    }

    public override async ValueTask<long> ClearAsync(string? queue = null, CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand($"DELETE FROM {Table} WHERE queue = $1");
        Db.Add(command, GetQueue(queue));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>A job reserved from the database (Laravel's <c>DatabaseJob</c>).</summary>
public sealed class DatabaseQueuedJob : QueuedJob
{
    private readonly DatabaseQueue _queue;
    private readonly long _id;
    private readonly int _attempts;
    private readonly string _payload;

    internal DatabaseQueuedJob(DatabaseQueue queue, IServiceProvider services, long id, int attempts, long reservedAt, string payload, string connectionName, string queueName)
        : base(services, connectionName, queueName)
    {
        _queue = queue;
        _id = id;
        _attempts = attempts;
        ReservedAt = reservedAt;
        _payload = payload;
    }

    public override string JobId => _id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public override string RawBody => _payload;

    public override int Attempts => _attempts;

    /// <summary>When the job was reserved, as Unix seconds.</summary>
    public long ReservedAt { get; }

    /// <inheritdoc/>
    public override int? ReservationLifetime => _queue.RetryAfter;

    protected override ValueTask<bool> DeleteReservedAsync() => _queue.DeleteReservedAsync(_id, _attempts);

    protected override ValueTask<bool> ReleaseReservedAsync(int delaySeconds, bool countAttempt)
        => _queue.DeleteAndReleaseAsync(_id, _attempts, delaySeconds, Queue, countAttempt);

    public override ValueTask<bool> RenewReservationAsync() => _queue.RenewReservationAsync(_id, _attempts);

    protected override async ValueTask<bool> DeleteAsFailedAsync(IFailedJobProvider failer, Exception error)
        => await _queue.DeleteAsFailedAsync(_id, _attempts, failer, Queue, RawBody, error).ConfigureAwait(false)
            ?? await base.DeleteAsFailedAsync(failer, error).ConfigureAwait(false);
}
