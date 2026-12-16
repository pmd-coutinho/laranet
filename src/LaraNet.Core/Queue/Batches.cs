using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue;

/// <summary>A batch's options (Laravel's <c>job_batches.options</c>): queue, connection, failures and the stored callbacks.</summary>
public sealed class BatchOptions
{
    [JsonPropertyName("queue")]
    public string? Queue { get; set; }

    [JsonPropertyName("connection")]
    public string? Connection { get; set; }

    [JsonPropertyName("allowFailures")]
    public bool AllowFailures { get; set; }

    [JsonPropertyName("then")]
    public List<string> Then { get; set; } = [];

    [JsonPropertyName("catch")]
    public List<string> Catch { get; set; } = [];

    [JsonPropertyName("finally")]
    public List<string> Finally { get; set; } = [];

    [JsonPropertyName("progress")]
    public List<string> Progress { get; set; } = [];

    [JsonPropertyName("before")]
    public List<string> Before { get; set; } = [];
}

[JsonSerializable(typeof(BatchOptions))]
[JsonSerializable(typeof(List<string>))]
internal sealed partial class BatchJsonContext : JsonSerializerContext;

/// <summary>The counts after a batch job finished (Laravel's <c>UpdatedBatchJobCounts</c>).</summary>
public readonly record struct UpdatedBatchJobCounts(int PendingJobs, int FailedJobs)
{
    /// <summary>Every job ran at least once: the pending ones are all failed ones (<c>allJobsHaveRanExactlyOnce</c>).</summary>
    public bool AllJobsHaveRanExactlyOnce => PendingJobs - FailedJobs == 0;
}

/// <summary>A stored batch (Laravel's <c>Illuminate\Bus\Batch</c>).</summary>
public sealed class Batch
{
    private readonly IBatchRepository _repository;

    public Batch(IBatchRepository repository, string id, string name, int totalJobs, int pendingJobs, int failedJobs,
        IReadOnlyList<string> failedJobIds, BatchOptions options, DateTimeOffset createdAt, DateTimeOffset? cancelledAt, DateTimeOffset? finishedAt)
    {
        _repository = repository;
        Id = id;
        Name = name;
        TotalJobs = totalJobs;
        PendingJobs = pendingJobs;
        FailedJobs = failedJobs;
        FailedJobIds = failedJobIds;
        Options = options;
        CreatedAt = createdAt;
        CancelledAt = cancelledAt;
        FinishedAt = finishedAt;
    }

    public string Id { get; }

    public string Name { get; }

    public int TotalJobs { get; }

    public int PendingJobs { get; }

    public int FailedJobs { get; }

    public IReadOnlyList<string> FailedJobIds { get; }

    public BatchOptions Options { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset? CancelledAt { get; }

    public DateTimeOffset? FinishedAt { get; }

    /// <summary>Jobs that ran, successfully or not (<c>processedJobs()</c>).</summary>
    public int ProcessedJobs() => TotalJobs - PendingJobs;

    /// <summary>The percentage processed, rounded (<c>progress()</c>).</summary>
    public int Progress() => TotalJobs > 0 ? (int)Math.Round(ProcessedJobs() / (double)TotalJobs * 100, MidpointRounding.AwayFromZero) : 0;

    public bool Finished() => FinishedAt is not null;

    public bool HasThenCallbacks() => Options.Then.Count > 0;

    public bool HasCatchCallbacks() => Options.Catch.Count > 0;

    public bool HasFinallyCallbacks() => Options.Finally.Count > 0;

    public bool HasProgressCallbacks() => Options.Progress.Count > 0;

    public bool AllowsFailures() => Options.AllowFailures;

    public bool HasFailures() => FailedJobs > 0;

    public bool Cancelled => CancelledAt is not null;

    /// <summary>The batch as stored now (<c>fresh()</c>).</summary>
    public async ValueTask<Batch> FreshAsync(CancellationToken ct = default)
        => await _repository.FindAsync(Id, ct).ConfigureAwait(false) ?? this;

    /// <summary>
    /// Adds jobs (<c>add()</c>): each gets the batch id, an inner chain runs in order, the totals grow and the jobs are
    /// pushed to the batch's connection and queue in one repository transaction.
    /// </summary>
    public async ValueTask<Batch> AddAsync(IEnumerable<BatchItem> items, IServiceProvider services, CancellationToken ct = default)
    {
        var count = 0;
        var jobs = new List<Job>();
        foreach (var item in items)
        {
            if (item.IsChain)
            {
                count += item.Jobs.Count;
                foreach (var job in item.Jobs)
                    job.BatchId = Id;
                var first = item.Jobs[0];
                first.AllOnQueue(Options.Queue).AllOnConnection(Options.Connection);
                first.Chain(item.Jobs.Skip(1));
                jobs.Add(first);
            }
            else if (item.Jobs.Count == 1)
            {
                item.Jobs[0].BatchId = Id;
                count++;
                jobs.Add(item.Jobs[0]);
            }
        }
        var queue = services.GetRequiredService<QueueManager>().Connection(Options.Connection);
        // Laravel's $this->repository->transaction(): the count and the jobs commit together, nested in the caller's
        // open transaction when there is one (a savepoint), so a rollback there takes the jobs and the count with it.
        var outer = DatabaseTransactionContext.Resolve(services);
        await _repository.TransactionAsync(async transactions =>
        {
            await _repository.IncrementTotalJobsAsync(Id, count, transactions, ct).ConfigureAwait(false);
            await queue.BulkAsync(jobs, Options.Queue, new EnqueueContext(services, transactions), ct).ConfigureAwait(false);
        }, outer, ct).ConfigureAwait(false);
        return await _repository.FindAsync(Id, outer, ct).ConfigureAwait(false) ?? this;
    }

    /// <inheritdoc cref="AddAsync(IEnumerable{BatchItem}, IServiceProvider, CancellationToken)"/>
    public ValueTask<Batch> AddAsync(IEnumerable<Job> jobs, IServiceProvider services, CancellationToken ct = default)
        => AddAsync(jobs.Select(static j => new BatchItem(j)), services, ct);

    /// <summary>Records a successful job and runs <c>progress</c>, <c>then</c> and <c>finally</c> as they become due (<c>recordSuccessfulJob()</c>).</summary>
    public async ValueTask RecordSuccessfulJobAsync(string jobId, IServiceProvider services)
    {
        var counts = await DecrementPendingJobsAsync(jobId).ConfigureAwait(false);
        if (HasProgressCallbacks())
            await InvokeCallbacksAsync(Options.Progress, services, null).ConfigureAwait(false);
        if (counts.PendingJobs == 0)
            await _repository.MarkAsFinishedAsync(Id).ConfigureAwait(false);
        if (counts.PendingJobs == 0 && HasThenCallbacks())
            await InvokeCallbacksAsync(Options.Then, services, null).ConfigureAwait(false);
        if (counts.AllJobsHaveRanExactlyOnce)
            await InvokeCallbacksAsync(Options.Finally, services, null).ConfigureAwait(false);
    }

    public ValueTask<UpdatedBatchJobCounts> DecrementPendingJobsAsync(string jobId) => _repository.DecrementPendingJobsAsync(Id, jobId);

    /// <summary>Records a failed job: cancels the batch unless failures are allowed, then runs <c>catch</c> and <c>finally</c> (<c>recordFailedJob()</c>).</summary>
    public async ValueTask RecordFailedJobAsync(string jobId, Exception error, IServiceProvider services)
    {
        var counts = await IncrementFailedJobsAsync(jobId).ConfigureAwait(false);
        if (counts.FailedJobs == 1 && !AllowsFailures())
            await CancelAsync().ConfigureAwait(false);
        if (HasProgressCallbacks() && AllowsFailures())
            await InvokeCallbacksAsync(Options.Progress, services, error).ConfigureAwait(false);
        if (counts.FailedJobs == 1 && HasCatchCallbacks())
            await InvokeCallbacksAsync(Options.Catch, services, error).ConfigureAwait(false);
        if (counts.AllJobsHaveRanExactlyOnce)
            await InvokeCallbacksAsync(Options.Finally, services, null).ConfigureAwait(false);
    }

    public ValueTask<UpdatedBatchJobCounts> IncrementFailedJobsAsync(string jobId) => _repository.IncrementFailedJobsAsync(Id, jobId);

    /// <summary>Cancels the batch (<c>cancel()</c>): its jobs see <c>BatchCancelledAsync()</c>.</summary>
    public ValueTask CancelAsync() => _repository.CancelAsync(Id);

    public ValueTask DeleteAsync() => _repository.DeleteAsync(Id);

    /// <summary>
    /// Runs stored callbacks with this batch, fresh (Laravel's <c>invokeHandlerCallback</c>); an exception from a
    /// callback is logged, not thrown.
    /// </summary>
    internal async ValueTask InvokeCallbacksAsync(IReadOnlyList<string> callbacks, IServiceProvider services, Exception? error)
    {
        var batch = await FreshAsync().ConfigureAwait(false);
        foreach (var serialized in callbacks)
        {
            try
            {
                var invocation = new QueueInvocation(services, CancellationToken.None) { Batch = batch, Exception = error };
                var callback = await QueueRegistry.DeserializeCommandAsync(serialized, invocation).ConfigureAwait(false);
                if (QueueRegistry.Get(callback.GetType()).Handle is { } handle)
                    await handle(callback, invocation).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                services.GetService<ILogger<Batch>>()?.LogError(failure, "A callback of batch {Batch} failed", Id);
            }
        }
    }

    /// <summary>The batch as JSON (<c>toArray()</c> / <c>jsonSerialize()</c>).</summary>
    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("id", Id);
            w.WriteString("name", Name);
            w.WriteNumber("totalJobs", TotalJobs);
            w.WriteNumber("pendingJobs", PendingJobs);
            w.WriteNumber("processedJobs", ProcessedJobs());
            w.WriteNumber("progress", Progress());
            w.WriteNumber("failedJobs", FailedJobs);
            w.WritePropertyName("options");
            JsonSerializer.Serialize(w, Options, BatchJsonContext.Default.BatchOptions);
            w.WriteNumber("createdAt", CreatedAt.ToUnixTimeSeconds());
            if (CancelledAt is { } c) w.WriteNumber("cancelledAt", c.ToUnixTimeSeconds()); else w.WriteNull("cancelledAt");
            if (FinishedAt is { } f) w.WriteNumber("finishedAt", f.ToUnixTimeSeconds()); else w.WriteNull("finishedAt");
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static string SerializeOptions(BatchOptions options) => JsonSerializer.Serialize(options, BatchJsonContext.Default.BatchOptions);

    internal static BatchOptions DeserializeOptions(string? json)
        => string.IsNullOrEmpty(json) ? new BatchOptions() : JsonSerializer.Deserialize(json, BatchJsonContext.Default.BatchOptions) ?? new BatchOptions();

    internal static List<string> DeserializeIds(string? json)
        => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize(json, BatchJsonContext.Default.ListString) ?? [];

    internal static string SerializeIds(List<string> ids) => JsonSerializer.Serialize(ids, BatchJsonContext.Default.ListString);
}

/// <summary>Where batches are stored (Laravel's <c>BatchRepository</c> and <c>PrunableBatchRepository</c>).</summary>
public interface IBatchRepository
{
    ValueTask<IReadOnlyList<Batch>> GetAsync(int limit = 50, string? before = null, CancellationToken ct = default);

    ValueTask<Batch?> FindAsync(string batchId, CancellationToken ct = default);

    /// <summary>Finds the batch, reading inside <paramref name="transactions"/> when the repository can (it sees the uncommitted batch).</summary>
    ValueTask<Batch?> FindAsync(string batchId, IDatabaseTransactions? transactions, CancellationToken ct = default) => FindAsync(batchId, ct);

    ValueTask<Batch> StoreAsync(PendingBatch batch, CancellationToken ct = default);

    /// <summary>Stores the batch inside <paramref name="transactions"/> when the repository can, so it rolls back with it.</summary>
    ValueTask<Batch> StoreAsync(PendingBatch batch, IDatabaseTransactions? transactions, CancellationToken ct = default) => StoreAsync(batch, ct);

    ValueTask IncrementTotalJobsAsync(string batchId, int amount, CancellationToken ct = default);

    /// <summary>Adds to the totals inside <paramref name="transactions"/> when the repository can.</summary>
    ValueTask IncrementTotalJobsAsync(string batchId, int amount, IDatabaseTransactions? transactions, CancellationToken ct = default) => IncrementTotalJobsAsync(batchId, amount, ct);

    ValueTask<UpdatedBatchJobCounts> DecrementPendingJobsAsync(string batchId, string jobId);

    ValueTask<UpdatedBatchJobCounts> IncrementFailedJobsAsync(string batchId, string jobId);

    ValueTask MarkAsFinishedAsync(string batchId);

    ValueTask CancelAsync(string batchId);

    ValueTask DeleteAsync(string batchId);

    /// <summary>Runs <paramref name="work"/> in one transaction; the database queue inserts inside it.</summary>
    ValueTask TransactionAsync(Func<IDatabaseTransactions?, ValueTask> work, CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction, nested in <paramref name="outer"/> (a savepoint) when the
    /// repository can join it, as Laravel's nested <c>DB::transaction()</c> does.
    /// </summary>
    ValueTask TransactionAsync(Func<IDatabaseTransactions?, ValueTask> work, IDatabaseTransactions? outer, CancellationToken ct = default) => TransactionAsync(work, ct);

    /// <summary>Deletes finished batches older than <paramref name="before"/>; returns how many (<c>prune()</c>).</summary>
    ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default);

    ValueTask<long> PruneUnfinishedAsync(DateTimeOffset before, CancellationToken ct = default);

    ValueTask<long> PruneCancelledAsync(DateTimeOffset before, CancellationToken ct = default);
}

/// <summary>
/// Batches in PostgreSQL's <c>job_batches</c> table (Laravel's <c>DatabaseBatchRepository</c>). Each count update is
/// one atomic statement. Storing a batch and adding its jobs join the caller's open transaction when it reaches the
/// same table (see <see cref="DatabaseEnlistment"/>), as Laravel's repository shares the app's connection.
/// </summary>
public sealed class DatabaseBatchRepository(DbDataSource dataSource, string table = "job_batches", TimeProvider? time = null) : IBatchRepository
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly DatabaseEnlistment _enlistment = new(dataSource, table, null);
    private const string Columns = "id, name, total_jobs, pending_jobs, failed_jobs, failed_job_ids, options, created_at, cancelled_at, finished_at";

    public string Table { get; } = table;

    /// <summary>Creates the table when missing (Laravel's <c>make:queue-batches-table</c> migration).</summary>
    public async ValueTask EnsureTableAsync(CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {Table} (
                id varchar(255) PRIMARY KEY,
                name varchar(255) NOT NULL,
                total_jobs integer NOT NULL,
                pending_jobs integer NOT NULL,
                failed_jobs integer NOT NULL,
                failed_job_ids text NOT NULL,
                options text NULL,
                cancelled_at bigint NULL,
                created_at bigint NOT NULL,
                finished_at bigint NULL
            )
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Batch>> GetAsync(int limit = 50, string? before = null, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand(before is null
            ? $"SELECT {Columns} FROM {Table} ORDER BY id DESC LIMIT $1"
            : $"SELECT {Columns} FROM {Table} WHERE id < $2 ORDER BY id DESC LIMIT $1");
        Db.Add(command, limit);
        if (before is not null)
            Db.Add(command, before);
        var list = new List<Batch>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ToBatch(reader));
        return list;
    }

    public ValueTask<Batch?> FindAsync(string batchId, CancellationToken ct = default) => FindAsync(batchId, null, ct);

    public async ValueTask<Batch?> FindAsync(string batchId, IDatabaseTransactions? transactions, CancellationToken ct = default)
    {
        await using var command = await CommandAsync($"SELECT {Columns} FROM {Table} WHERE id = $1", transactions, ct).ConfigureAwait(false);
        Db.Add(command, batchId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ToBatch(reader) : null;
    }

    public ValueTask<Batch> StoreAsync(PendingBatch batch, CancellationToken ct = default) => StoreAsync(batch, null, ct);

    public async ValueTask<Batch> StoreAsync(PendingBatch batch, IDatabaseTransactions? transactions, CancellationToken ct = default)
    {
        var id = Guid.CreateVersion7(_time.GetUtcNow()).ToString();
        var createdAt = _time.GetUtcNow().ToUnixTimeSeconds();
        await using var command = await CommandAsync($"""
            INSERT INTO {Table} (id, name, total_jobs, pending_jobs, failed_jobs, failed_job_ids, options, created_at, cancelled_at, finished_at)
            VALUES ($1, $2, 0, 0, 0, '[]', $3, $4, NULL, NULL)
            """, transactions, ct).ConfigureAwait(false);
        Db.Add(command, id);
        Db.Add(command, batch.Name);
        Db.Add(command, Batch.SerializeOptions(batch.Options));
        Db.Add(command, createdAt);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return new Batch(this, id, batch.Name, 0, 0, 0, [], Batch.DeserializeOptions(Batch.SerializeOptions(batch.Options)),
            DateTimeOffset.FromUnixTimeSeconds(createdAt), null, null);
    }

    public ValueTask IncrementTotalJobsAsync(string batchId, int amount, CancellationToken ct = default) => IncrementTotalJobsAsync(batchId, amount, null, ct);

    public async ValueTask IncrementTotalJobsAsync(string batchId, int amount, IDatabaseTransactions? transactions, CancellationToken ct = default)
    {
        await using var command = await CommandAsync(
            $"UPDATE {Table} SET total_jobs = total_jobs + $2, pending_jobs = pending_jobs + $2, finished_at = NULL WHERE id = $1", transactions, ct).ConfigureAwait(false);
        Db.Add(command, batchId);
        Db.Add(command, amount);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A command inside <paramref name="transactions"/> when it reaches this table, else on the data source.</summary>
    private async ValueTask<DbCommand> CommandAsync(string sql, IDatabaseTransactions? transactions, CancellationToken ct)
    {
        if (transactions is not null && await _enlistment.CanEnlistAsync(transactions, null, ct).ConfigureAwait(false))
        {
            var command = transactions.Connection!.CreateCommand();
            command.Transaction = transactions.Transaction;
            command.CommandText = sql;
            return command;
        }
        return dataSource.CreateCommand(sql);
    }

    public async ValueTask<UpdatedBatchJobCounts> DecrementPendingJobsAsync(string batchId, string jobId)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE {Table} SET pending_jobs = pending_jobs - 1,
                failed_job_ids = COALESCE((SELECT json_agg(x)::text FROM json_array_elements_text(failed_job_ids::json) AS x WHERE x <> $2), '[]')
            WHERE id = $1
            RETURNING pending_jobs, failed_jobs
            """);
        Db.Add(command, batchId);
        Db.Add(command, jobId);
        return await CountsAsync(command).ConfigureAwait(false);
    }

    public async ValueTask<UpdatedBatchJobCounts> IncrementFailedJobsAsync(string batchId, string jobId)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE {Table} SET failed_jobs = failed_jobs + 1,
                failed_job_ids = (SELECT json_agg(DISTINCT x)::text FROM (SELECT json_array_elements_text(failed_job_ids::json) AS x UNION ALL SELECT $2) AS ids)
            WHERE id = $1
            RETURNING pending_jobs, failed_jobs
            """);
        Db.Add(command, batchId);
        Db.Add(command, jobId);
        return await CountsAsync(command).ConfigureAwait(false);
    }

    private static async ValueTask<UpdatedBatchJobCounts> CountsAsync(DbCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        return await reader.ReadAsync().ConfigureAwait(false)
            ? new UpdatedBatchJobCounts(reader.GetInt32(0), reader.GetInt32(1))
            : new UpdatedBatchJobCounts(0, 0);
    }

    public ValueTask MarkAsFinishedAsync(string batchId)
        => ExecuteAsync($"UPDATE {Table} SET finished_at = $2 WHERE id = $1", batchId, Now());

    public ValueTask CancelAsync(string batchId)
        => ExecuteAsync($"UPDATE {Table} SET cancelled_at = $2, finished_at = $2 WHERE id = $1", batchId, Now());

    public ValueTask DeleteAsync(string batchId) => ExecuteAsync($"DELETE FROM {Table} WHERE id = $1", batchId, null);

    public ValueTask TransactionAsync(Func<IDatabaseTransactions?, ValueTask> work, CancellationToken ct = default) => TransactionAsync(work, null, ct);

    /// <summary>
    /// A savepoint in <paramref name="outer"/> when it reaches this table (Laravel's nested transaction), else a
    /// transaction of its own on the data source.
    /// </summary>
    public async ValueTask TransactionAsync(Func<IDatabaseTransactions?, ValueTask> work, IDatabaseTransactions? outer, CancellationToken ct = default)
    {
        if (outer is null || !await _enlistment.CanEnlistAsync(outer, null, ct).ConfigureAwait(false))
        {
            await AdoDatabaseTransactions.RunAsync(dataSource, work, ct).ConfigureAwait(false);
            return;
        }
        var transaction = outer.Transaction!;
        var savepoint = "laranet_batch_" + Guid.NewGuid().ToString("N");
        await transaction.SaveAsync(savepoint, ct).ConfigureAwait(false);
        try
        {
            await work(outer).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Keep the original failure.
            }
            throw;
        }
        await transaction.ReleaseAsync(savepoint, ct).ConfigureAwait(false);
    }

    public ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default)
        => PruneWhereAsync("finished_at IS NOT NULL AND finished_at < $1", before, ct);

    public ValueTask<long> PruneUnfinishedAsync(DateTimeOffset before, CancellationToken ct = default)
        => PruneWhereAsync("finished_at IS NULL AND created_at < $1", before, ct);

    public ValueTask<long> PruneCancelledAsync(DateTimeOffset before, CancellationToken ct = default)
        => PruneWhereAsync("cancelled_at IS NOT NULL AND created_at < $1", before, ct);

    private async ValueTask<long> PruneWhereAsync(string where, DateTimeOffset before, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"DELETE FROM {Table} WHERE {where}");
        Db.Add(command, before.ToUnixTimeSeconds());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeSeconds();

    private async ValueTask ExecuteAsync(string sql, string id, long? value)
    {
        await using var command = dataSource.CreateCommand(sql);
        Db.Add(command, id);
        if (value is { } v)
            Db.Add(command, v);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private Batch ToBatch(DbDataReader r) => new(
        this,
        r.GetString(0),
        r.GetString(1),
        r.GetInt32(2),
        r.GetInt32(3),
        r.GetInt32(4),
        Batch.DeserializeIds(r.GetString(5)),
        Batch.DeserializeOptions(r.IsDBNull(6) ? null : r.GetString(6)),
        DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)),
        r.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)),
        r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(9)));
}

/// <summary>Batches in memory, for the <c>sync</c> connection and tests. Gone when the process ends.</summary>
public sealed class InMemoryBatchRepository(TimeProvider? time = null) : IBatchRepository
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    private sealed class Row
    {
        public required string Id;
        public required string Name;
        public int Total, Pending, Failed;
        public List<string> FailedIds = [];
        public required BatchOptions Options;
        public DateTimeOffset Created;
        public DateTimeOffset? Cancelled, Finished;
    }

    private Batch ToBatch(Row r) => new(this, r.Id, r.Name, r.Total, r.Pending, r.Failed, [.. r.FailedIds], r.Options, r.Created, r.Cancelled, r.Finished);

    public ValueTask<IReadOnlyList<Batch>> GetAsync(int limit = 50, string? before = null, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<Batch>>([.. _rows.Values
                .Where(r => before is null || string.CompareOrdinal(r.Id, before) < 0)
                .OrderByDescending(r => r.Id, StringComparer.Ordinal).Take(limit).Select(ToBatch)]);
    }

    public ValueTask<Batch?> FindAsync(string batchId, CancellationToken ct = default)
    {
        lock (_gate)
            return ValueTask.FromResult(_rows.TryGetValue(batchId, out var row) ? ToBatch(row) : null);
    }

    public ValueTask<Batch> StoreAsync(PendingBatch batch, CancellationToken ct = default)
    {
        var row = new Row { Id = Guid.CreateVersion7(_time.GetUtcNow()).ToString(), Name = batch.Name, Options = batch.Options, Created = _time.GetUtcNow() };
        lock (_gate)
            _rows[row.Id] = row;
        return ValueTask.FromResult(ToBatch(row));
    }

    public ValueTask IncrementTotalJobsAsync(string batchId, int amount, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var row = _rows[batchId];
            row.Total += amount;
            row.Pending += amount;
            row.Finished = null;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<UpdatedBatchJobCounts> DecrementPendingJobsAsync(string batchId, string jobId)
    {
        lock (_gate)
        {
            var row = _rows[batchId];
            row.Pending--;
            row.FailedIds.Remove(jobId);
            return ValueTask.FromResult(new UpdatedBatchJobCounts(row.Pending, row.Failed));
        }
    }

    public ValueTask<UpdatedBatchJobCounts> IncrementFailedJobsAsync(string batchId, string jobId)
    {
        lock (_gate)
        {
            var row = _rows[batchId];
            row.Failed++;
            if (!row.FailedIds.Contains(jobId))
                row.FailedIds.Add(jobId);
            return ValueTask.FromResult(new UpdatedBatchJobCounts(row.Pending, row.Failed));
        }
    }

    public ValueTask MarkAsFinishedAsync(string batchId)
    {
        lock (_gate)
            _rows[batchId].Finished = _time.GetUtcNow();
        return ValueTask.CompletedTask;
    }

    public ValueTask CancelAsync(string batchId)
    {
        lock (_gate)
        {
            var row = _rows[batchId];
            row.Cancelled = row.Finished = _time.GetUtcNow();
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string batchId)
    {
        lock (_gate)
            _rows.Remove(batchId);
        return ValueTask.CompletedTask;
    }

    public ValueTask TransactionAsync(Func<IDatabaseTransactions?, ValueTask> work, CancellationToken ct = default) => work(null);

    public ValueTask<long> PruneAsync(DateTimeOffset before, CancellationToken ct = default) => Prune(r => r.Finished is { } f && f < before);

    public ValueTask<long> PruneUnfinishedAsync(DateTimeOffset before, CancellationToken ct = default) => Prune(r => r.Finished is null && r.Created < before);

    public ValueTask<long> PruneCancelledAsync(DateTimeOffset before, CancellationToken ct = default) => Prune(r => r.Cancelled is not null && r.Created < before);

    private ValueTask<long> Prune(Func<Row, bool> predicate)
    {
        lock (_gate)
        {
            var ids = _rows.Values.Where(predicate).Select(r => r.Id).ToList();
            foreach (var id in ids)
                _rows.Remove(id);
            return ValueTask.FromResult((long)ids.Count);
        }
    }
}

/// <summary>Parameter helpers for the ADO.NET drivers.</summary>
internal static class Db
{
    public static void Add<T>(DbCommand command, T value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
