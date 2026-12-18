using System.Buffers;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Events;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

/// <summary>
/// The open database transaction of the current scope (Laravel's <c>db.transactions</c>, the
/// <c>DatabaseTransactionsManager</c>). <c>LaraNet.Data</c> supplies one that follows EF Core transactions;
/// without it nothing is ever in a transaction and callbacks run at once.
/// </summary>
public interface IDatabaseTransactions
{
    /// <summary>True while a transaction is open.</summary>
    bool InTransaction { get; }

    /// <summary>The open connection of the transaction, so the database queue can insert inside it.</summary>
    DbConnection? Connection { get; }

    /// <summary>The open transaction.</summary>
    DbTransaction? Transaction { get; }

    /// <summary>Runs <paramref name="callback"/> after the transaction commits, or at once when there is none (<c>addCallback</c>).</summary>
    ValueTask AddCallbackAsync(Func<ValueTask> callback);

    /// <summary>Runs <paramref name="callback"/> if the transaction rolls back (<c>addCallbackForRollback</c>).</summary>
    void AddCallbackForRollback(Func<ValueTask> callback);
}

/// <summary>No transactions: every after-commit callback runs at once.</summary>
public sealed class NoDatabaseTransactions : IDatabaseTransactions
{
    public static readonly NoDatabaseTransactions Instance = new();

    public bool InTransaction => false;

    public DbConnection? Connection => null;

    public DbTransaction? Transaction => null;

    public ValueTask AddCallbackAsync(Func<ValueTask> callback) => callback();

    public void AddCallbackForRollback(Func<ValueTask> callback)
    {
    }
}

/// <summary>What a push needs from the dispatching scope: its services (for sync jobs) and its open transaction.</summary>
public sealed record EnqueueContext(IServiceProvider? Services, IDatabaseTransactions? Transactions)
{
    public static readonly EnqueueContext None = new(null, null);
}

/// <summary>A queue connection (Laravel's <c>Illuminate\Contracts\Queue\Queue</c>).</summary>
public interface IQueue
{
    /// <summary>The connection name (<c>getConnectionName()</c>).</summary>
    string ConnectionName { get; set; }

    /// <summary>The queue used when none is given.</summary>
    string DefaultQueue { get; }

    /// <summary>Every job on the queue, pending, delayed and reserved (<c>size()</c>).</summary>
    ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default);

    ValueTask<long> PendingSizeAsync(string? queue = null, CancellationToken ct = default);

    ValueTask<long> DelayedSizeAsync(string? queue = null, CancellationToken ct = default);

    ValueTask<long> ReservedSizeAsync(string? queue = null, CancellationToken ct = default);

    /// <summary>When the oldest pending job was created, as Unix seconds (<c>creationTimeOfOldestPendingJob()</c>).</summary>
    ValueTask<long?> CreationTimeOfOldestPendingJobAsync(string? queue = null, CancellationToken ct = default);

    /// <summary>Queues a job (<c>push()</c>); returns its id, or null when the driver has none.</summary>
    ValueTask<string?> PushAsync(Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default);

    /// <summary>Queues a raw payload (<c>pushRaw()</c>).</summary>
    ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default);

    /// <summary>Queues a job to run after <paramref name="delay"/> (<c>later()</c>).</summary>
    ValueTask<string?> LaterAsync(TimeSpan delay, Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default);

    /// <summary>Queues several jobs (<c>bulk()</c>).</summary>
    ValueTask BulkAsync(IEnumerable<Job> jobs, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default);

    /// <summary>Reserves the next job (<c>pop()</c>), or null.</summary>
    ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default);

    /// <summary>Deletes every job on the queue (<c>clear()</c>); returns how many.</summary>
    ValueTask<long> ClearAsync(string? queue = null, CancellationToken ct = default);
}

/// <summary>
/// The common part of the drivers (Laravel's <c>Illuminate\Queue\Queue</c>): payloads, after-commit dispatch and the
/// <c>JobQueueing</c>/<c>JobQueued</c> events.
/// </summary>
public abstract class QueueBase : IQueue
{
    /// <summary>The handler name in every job payload (Laravel's <c>Illuminate\Queue\CallQueuedHandler@call</c>).</summary>
    public const string HandlerName = "LaraNet.Core.Queue.CallQueuedHandler@call";

    private static readonly List<Func<string, string, JsonElement, IReadOnlyDictionary<string, object?>>> PayloadHooks = [];

    protected QueueBase(IServiceProvider services, string defaultQueue = "default", bool dispatchAfterCommit = false, TimeProvider? time = null)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        DefaultQueue = defaultQueue;
        DispatchAfterCommitByDefault = dispatchAfterCommit;
        Time = time ?? services.GetService<TimeProvider>() ?? TimeProvider.System;
    }

    public string ConnectionName { get; set; } = "default";

    public string DefaultQueue { get; }

    /// <summary>The connection's <c>after_commit</c> option.</summary>
    public bool DispatchAfterCommitByDefault { get; }

    /// <summary>The root services (events, signals).</summary>
    protected IServiceProvider Services { get; }

    protected TimeProvider Time { get; }

    /// <summary>The queue name to use (<c>getQueue()</c>).</summary>
    public virtual string GetQueue(string? queue) => string.IsNullOrEmpty(queue) ? DefaultQueue : queue;

    /// <summary>Unix seconds now.</summary>
    protected long CurrentTime() => Time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>Unix seconds when a job delayed by <paramref name="delay"/> becomes available (<c>availableAt()</c>).</summary>
    protected long AvailableAt(TimeSpan? delay) => delay is { } d && d > TimeSpan.Zero
        ? (long)Math.Ceiling((Time.GetUtcNow() + d).ToUnixTimeMilliseconds() / 1000.0)
        : CurrentTime();

    /// <summary>Adds keys to every payload created from now on (<c>Queue::createPayloadUsing</c>); null clears the hooks.</summary>
    public static void CreatePayloadUsing(Func<string, string, JsonElement, IReadOnlyDictionary<string, object?>>? hook)
    {
        lock (PayloadHooks)
        {
            if (hook is null) PayloadHooks.Clear();
            else PayloadHooks.Add(hook);
        }
    }

    /// <summary>
    /// The job's payload in Laravel's shape: <c>uuid</c>, <c>displayName</c>, <c>job</c>, <c>maxTries</c>,
    /// <c>maxExceptions</c>, <c>failOnTimeout</c>, <c>backoff</c>, <c>timeout</c>, <c>retryUntil</c>,
    /// <c>data.commandName</c>, <c>data.command</c> (the job's JSON, where Laravel has its PHP serialization),
    /// <c>data.batchId</c> and <c>createdAt</c>, plus the driver's own keys.
    /// </summary>
    public string CreatePayload(Job job, string queue)
    {
        ArgumentNullException.ThrowIfNull(job);
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, QueueJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("uuid", Guid.NewGuid().ToString());
            w.WriteString("displayName", job.DisplayName);
            w.WriteString("job", HandlerName);
            WriteNullableInt(w, "maxTries", job.Tries);
            WriteNullableInt(w, "maxExceptions", job.MaxExceptions);
            w.WriteBoolean("failOnTimeout", job.FailOnTimeout);
            if (job.Backoff is { Length: > 0 } backoff) w.WriteString("backoff", string.Join(',', backoff));
            else w.WriteNull("backoff");
            WriteNullableInt(w, "timeout", job.Timeout);
            if (job.RetryUntil is { } until) w.WriteNumber("retryUntil", until.ToUnixTimeSeconds());
            else w.WriteNull("retryUntil");
            w.WriteStartObject("data");
            w.WriteString("commandName", QueueRegistry.Get(job.GetType()).Name);
            w.WritePropertyName("command");
            QueueRegistry.WriteCommand(w, job);
            if (job.BatchId is { } batchId) w.WriteString("batchId", batchId);
            else w.WriteNull("batchId");
            w.WriteEndObject();
            w.WriteNumber("createdAt", CurrentTime());
            // M25: Laravel's ContextServiceProvider payload hook: the dispatching code's Context (data and hidden),
            // as JSON of the safe subset, when there is any.
            if (Logging.Context.DehydrateForPayload() is { } dehydrated)
            {
                w.WritePropertyName(Logging.ContextPayload.Key);
                w.WriteRawValue(dehydrated, skipInputValidation: true);
            }
            WriteDriverKeys(w);
            w.WriteEndObject();
        }
        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return ApplyHooks(json, queue);
    }

    private string ApplyHooks(string json, string queue)
    {
        Func<string, string, JsonElement, IReadOnlyDictionary<string, object?>>[] hooks;
        lock (PayloadHooks)
            hooks = [.. PayloadHooks];
        if (hooks.Length == 0)
            return json;
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        foreach (var hook in hooks)
        {
            using var doc = JsonDocument.Parse(node.ToJsonString());
            foreach (var (key, value) in hook(ConnectionName, queue, doc.RootElement))
                node[key] = value switch
                {
                    null => null,
                    string s => s,
                    int i => i,
                    long l => l,
                    bool b => b,
                    double d => d,
                    System.Text.Json.Nodes.JsonNode n => n.DeepClone(),
                    _ => value.ToString(),
                };
        }
        return node.ToJsonString(new JsonSerializerOptions { Encoder = QueueJson.WriterOptions.Encoder, TypeInfoResolver = QueueJsonContext.Default });
    }

    /// <summary>Extra payload keys of the driver (Redis adds <c>id</c> and <c>attempts</c>).</summary>
    protected virtual void WriteDriverKeys(Utf8JsonWriter writer)
    {
    }

    private static void WriteNullableInt(Utf8JsonWriter w, string name, int? value)
    {
        if (value is { } v) w.WriteNumber(name, v);
        else w.WriteNull(name);
    }

    /// <summary>
    /// Pushes through <paramref name="push"/>, after the open transaction commits when the job asks for it
    /// (<c>enqueueUsing</c>), and raises <c>JobQueueing</c> and <c>JobQueued</c>. A unique job's lock is released
    /// if the transaction rolls back.
    /// </summary>
    protected async ValueTask<string?> EnqueueUsingAsync(Job job, string payload, string queue, TimeSpan? delay, EnqueueContext? context,
        Func<string, string, TimeSpan?, EnqueueContext?, ValueTask<string?>> push)
    {
        var transactions = context?.Transactions;
        if (ShouldDispatchAfterCommit(job) && transactions is { InTransaction: true })
        {
            if (job is IShouldBeUnique)
                transactions.AddCallbackForRollback(() => UniqueLock.ReleaseAsync(job, context?.Services ?? Services));
            string? id = null;
            // The job goes in after the commit, outside the transaction.
            var after = context! with { Transactions = null };
            await transactions.AddCallbackAsync(async () =>
            {
                RaiseQueueing(queue, job, payload, delay);
                id = await push(payload, queue, delay, after).ConfigureAwait(false);
                RaiseQueued(queue, id, job, payload, delay);
            }).ConfigureAwait(false);
            return id;
        }
        // A unique job inserted inside the transaction disappears with it on rollback, so its lock must go too
        // (Laravel releases the lock on rollback for after-commit jobs; an enlisted insert is the same case).
        if (job is IShouldBeUnique && transactions is { InTransaction: true } && await WillEnlistAsync(context, CancellationToken.None).ConfigureAwait(false))
            transactions.AddCallbackForRollback(() => UniqueLock.ReleaseAsync(job, context?.Services ?? Services));
        RaiseQueueing(queue, job, payload, delay);
        var jobId = await push(payload, queue, delay, context).ConfigureAwait(false);
        RaiseQueued(queue, jobId, job, payload, delay);
        return jobId;
    }

    /// <summary>True when a push from <paramref name="context"/> becomes part of its open transaction (the database driver on the same database).</summary>
    protected virtual ValueTask<bool> WillEnlistAsync(EnqueueContext? context, CancellationToken ct) => ValueTask.FromResult(false);

    /// <summary>Whether the job waits for the commit (<c>shouldDispatchAfterCommit</c>).</summary>
    protected bool ShouldDispatchAfterCommit(Job job)
    {
        if (job is IShouldQueueAfterCommit)
            return job.DispatchAfterCommit != false;
        return job.DispatchAfterCommit ?? DispatchAfterCommitByDefault;
    }

    private void RaiseQueueing(string queue, Job job, string payload, TimeSpan? delay)
    {
        var events = Services.GetService<IEventDispatcher>();
        if (events?.HasListeners<JobQueueing>() == true)
            events.Dispatch(new JobQueueing(ConnectionName, queue, job, payload, delay));
    }

    private void RaiseQueued(string queue, string? id, Job job, string payload, TimeSpan? delay)
    {
        var events = Services.GetService<IEventDispatcher>();
        if (events?.HasListeners<JobQueued>() == true)
            events.Dispatch(new JobQueued(ConnectionName, queue, id, job, payload, delay));
    }

    public abstract ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default);

    public virtual ValueTask<long> PendingSizeAsync(string? queue = null, CancellationToken ct = default) => SizeAsync(queue, ct);

    public virtual ValueTask<long> DelayedSizeAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(0L);

    public virtual ValueTask<long> ReservedSizeAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(0L);

    public virtual ValueTask<long?> CreationTimeOfOldestPendingJobAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult<long?>(null);

    public virtual ValueTask<string?> PushAsync(Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        return EnqueueUsingAsync(job, CreatePayload(job, name), name, null, context,
            (payload, q, _, c) => PushRawAsync(payload, q, null, c, ct));
    }

    public abstract ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default);

    public virtual ValueTask<string?> LaterAsync(TimeSpan delay, Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        return EnqueueUsingAsync(job, CreatePayload(job, name), name, delay, context,
            (payload, q, d, c) => PushRawAsync(payload, q, d, c, ct));
    }

    public virtual async ValueTask BulkAsync(IEnumerable<Job> jobs, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
    {
        foreach (var job in jobs)
        {
            if (job.QueueDelay is { } delay)
                await LaterAsync(delay, job, queue ?? job.QueueName, context, ct).ConfigureAwait(false);
            else
                await PushAsync(job, queue ?? job.QueueName, context, ct).ConfigureAwait(false);
        }
    }

    public abstract ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default);

    public virtual ValueTask<long> ClearAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(0L);
}

/// <summary>
/// A reserved job (Laravel's <c>Illuminate\Queue\Jobs\Job</c>): its payload, attempt count and the delete,
/// release and fail operations. Drivers subclass it.
/// </summary>
public abstract class QueuedJob
{
    private JsonDocument? _payload;

    protected QueuedJob(IServiceProvider services, string connectionName, string queue)
    {
        Services = services;
        ConnectionName = connectionName;
        Queue = queue;
    }

    /// <summary>The services the job runs with; the worker sets its own scope here.</summary>
    public IServiceProvider Services { get; set; }

    public string ConnectionName { get; }

    public string Queue { get; }

    public abstract string JobId { get; }

    public abstract string RawBody { get; }

    /// <summary>The attempt number of this reservation, starting at 1.</summary>
    public abstract int Attempts { get; }

    public bool IsDeleted { get; private set; }

    public bool IsReleased { get; private set; }

    public bool HasFailed { get; private set; }

    public bool IsDeletedOrReleased => IsDeleted || IsReleased;

    /// <summary>The job instance once resolved (<c>getResolvedJob()</c>).</summary>
    public object? ResolvedJob { get; internal set; }

    /// <summary>
    /// Where the job is stored when it fails for good (the worker sets its <c>failed_jobs</c> provider). Storing
    /// happens before the job's <c>Failed</c> method and the <c>JobFailed</c> event, and together with the delete:
    /// see <see cref="FailAsync"/>.
    /// </summary>
    public IFailedJobProvider? FailedJobs { get; set; }

    /// <summary>
    /// True when a delete or release found that the reservation was no longer this worker's: it expired after
    /// <c>retry_after</c> and another worker reserved the job. Nothing was changed.
    /// </summary>
    public bool ReservationLost { get; private set; }

    /// <summary>True once the worker's timeout fired for this run.</summary>
    public bool TimedOut { get; internal set; }

    /// <summary>
    /// Seconds after which the driver hands an unfinished reservation to another worker (<c>retry_after</c>), or
    /// null when it never does. The worker renews a reservation it must keep, such as a timed-out job that is still
    /// running, well within this.
    /// </summary>
    public virtual int? ReservationLifetime => null;

    /// <summary>The token the running job gets; the worker cancels it on timeout and shutdown.</summary>
    public CancellationToken CancellationToken { get; set; }

    /// <summary>The parsed payload.</summary>
    public JsonElement Payload => (_payload ??= JsonDocument.Parse(RawBody)).RootElement;

    public string? Uuid => QueueJson.ReadString(Payload, "uuid");

    public int? MaxTries => (int?)QueueJson.ReadNullableInt64(Payload, "maxTries");

    public int? MaxExceptions => (int?)QueueJson.ReadNullableInt64(Payload, "maxExceptions");

    public bool ShouldFailOnTimeout => QueueJson.ReadBoolean(Payload, "failOnTimeout");

    /// <summary>The comma-separated backoff (<c>backoff()</c>), or the payload's <c>delay</c>.</summary>
    public string? Backoff => QueueJson.ReadString(Payload, "backoff") ?? QueueJson.ReadString(Payload, "delay");

    public int? Timeout => (int?)QueueJson.ReadNullableInt64(Payload, "timeout");

    /// <summary>Unix seconds until which the job may be retried (<c>retryUntil()</c>).</summary>
    public long? RetryUntil => QueueJson.ReadNullableInt64(Payload, "retryUntil");

    /// <summary>The handler name (<c>getName()</c>).</summary>
    public string Name => QueueJson.ReadString(Payload, "job") ?? string.Empty;

    /// <summary>The display name (<c>resolveName()</c>).</summary>
    public string ResolveName() => QueueJson.ReadString(Payload, "displayName") ?? Name;

    /// <summary>The job's class name (<c>resolveQueuedJobClass()</c>).</summary>
    public string? CommandName => Payload.TryGetProperty("data", out var data) ? QueueJson.ReadString(data, "commandName") : null;

    /// <summary>Runs the job (<c>fire()</c>).</summary>
    public virtual ValueTask FireAsync() => CallQueuedHandler.CallAsync(this);

    /// <summary>
    /// Deletes the job (<c>delete()</c>). Drivers remove this reservation only: when another worker has reserved
    /// the job since, nothing is deleted and <see cref="ReservationLost"/> is set.
    /// </summary>
    public async ValueTask DeleteAsync()
    {
        IsDeleted = true;
        if (!await DeleteReservedAsync().ConfigureAwait(false))
            ReservationLost = true;
    }

    /// <summary>Puts the job back on the queue after <paramref name="delaySeconds"/> (<c>release()</c>), unless the reservation was lost.</summary>
    public async ValueTask ReleaseAsync(int delaySeconds = 0)
    {
        IsReleased = true;
        if (!await ReleaseReservedAsync(delaySeconds, countAttempt: true).ConfigureAwait(false))
            ReservationLost = true;
    }

    /// <summary>
    /// Puts the job back at once without counting this attempt: the worker does this when a shutdown cancelled
    /// the job, so a job on its last attempt is not failed for it (as M5's worker did).
    /// </summary>
    public async ValueTask ReleaseUnattemptedAsync()
    {
        IsReleased = true;
        if (!await ReleaseReservedAsync(0, countAttempt: false).ConfigureAwait(false))
            ReservationLost = true;
    }

    /// <summary>Removes this reservation from storage; false when another worker holds the job now.</summary>
    protected virtual ValueTask<bool> DeleteReservedAsync() => ValueTask.FromResult(true);

    /// <summary>Moves this reservation back to the queue; false when another worker holds the job now.</summary>
    protected virtual ValueTask<bool> ReleaseReservedAsync(int delaySeconds, bool countAttempt) => ValueTask.FromResult(true);

    /// <summary>Extends this reservation by <see cref="ReservationLifetime"/>; false when another worker holds the job now.</summary>
    public virtual ValueTask<bool> RenewReservationAsync() => ValueTask.FromResult(true);

    /// <summary>
    /// Stores the job in <paramref name="failer"/> and deletes it; false when the reservation was lost. The
    /// default stores first and deletes second: a crash between the two leaves the job reserved, so it comes back
    /// after <c>retry_after</c>, fails again and replaces its own row (the uuid is unique). A store that throws
    /// leaves the job reserved too. Drivers that can do both at once override this.
    /// </summary>
    protected virtual async ValueTask<bool> DeleteAsFailedAsync(IFailedJobProvider failer, Exception error)
    {
        // A worker that no longer holds the reservation stores nothing (Laravel stores it anyway, so queue:retry could
        // rerun a job another worker finished). The check renews the reservation, fenced, for a full retry_after, so
        // no other worker can take the job before the delete below.
        if (!await RenewReservationAsync().ConfigureAwait(false))
            return false;
        await failer.LogAsync(ConnectionName, Queue, RawBody, error).ConfigureAwait(false);
        StoredAsFailed?.Invoke(this);
        return await DeleteReservedAsync().ConfigureAwait(false);
    }

    /// <summary>Test hook: runs between storing a failed job and deleting it, in the store-then-delete order.</summary>
    internal static Action<QueuedJob>? StoredAsFailed { get; set; }

    public void MarkAsFailed() => HasFailed = true;

    /// <summary>
    /// Fails the job for good (<c>fail()</c>): stores it in <see cref="FailedJobs"/> and deletes it (in one
    /// transaction on the database driver), then calls the job's <c>Failed</c> method (with the batch failure and the
    /// chain's catch callbacks) and raises <c>JobFailed</c>. If storing throws, the exception reaches the caller and
    /// the job stays reserved, so it is retried after <c>retry_after</c> and is never lost. If another worker
    /// reserved the job since (<see cref="ReservationLost"/>), nothing else happens: that worker owns the job now.
    /// </summary>
    /// <remarks>
    /// Laravel deletes the job, calls <c>failed()</c> and stores it from a <c>JobFailed</c> listener, so a crash in
    /// between loses it. Storing first means <c>Failed</c> runs at most once, after the job is safely stored.
    /// </remarks>
    public async ValueTask FailAsync(Exception? exception = null)
    {
        MarkAsFailed();
        if (IsDeleted)
            return;
        var error = exception ?? new ManuallyFailedException();
        var owned = FailedJobs is { } failer
            ? await DeleteAsFailedAsync(failer, error).ConfigureAwait(false)
            : await DeleteReservedAsync().ConfigureAwait(false);
        IsDeleted = true;
        if (!owned)
        {
            ReservationLost = true;
            return;
        }
        try
        {
            await CallQueuedHandler.FailedAsync(this, error).ConfigureAwait(false);
        }
        finally
        {
            var events = Services.GetService<IEventDispatcher>();
            if (events?.HasListeners<JobFailed>() == true)
                events.Dispatch(new JobFailed(ConnectionName, this, error));
        }
    }
}

/// <summary>Thrown by <c>fail()</c> without an exception (Laravel's <c>ManuallyFailedException</c>).</summary>
public sealed class ManuallyFailedException() : Exception("This job was marked as failed.");

/// <summary>Laravel's <c>MaxAttemptsExceededException</c>.</summary>
public sealed class MaxAttemptsExceededException(string message) : Exception(message)
{
    public QueuedJob? Job { get; init; }

    public static MaxAttemptsExceededException ForJob(QueuedJob job)
        => new($"{job.ResolveName()} has been attempted too many times.") { Job = job };
}

/// <summary>Laravel's <c>TimeoutExceededException</c>.</summary>
public sealed class TimeoutExceededException(string message) : Exception(message)
{
    public QueuedJob? Job { get; init; }

    public static TimeoutExceededException ForJob(QueuedJob job)
        => new($"{job.ResolveName()} has timed out.") { Job = job };
}

/// <summary>
/// Runs jobs at once in the dispatching scope (Laravel's <c>sync</c> driver): a failure fails the job (its
/// <c>Failed</c> method runs) and the exception reaches the caller.
/// </summary>
public sealed class SyncQueue(IServiceProvider services, TimeProvider? time = null, bool dispatchAfterCommit = false)
    : QueueBase(services, "default", dispatchAfterCommit, time)
{
    public override ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(0L);

    public override ValueTask<string?> PushAsync(Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        var payload = CreatePayload(job, name);
        if (ShouldDispatchAfterCommit(job) && context?.Transactions is { InTransaction: true } transactions)
        {
            if (job is IShouldBeUnique)
                transactions.AddCallbackForRollback(() => UniqueLock.ReleaseAsync(job, context.Services ?? Services));
            return AfterCommitAsync(transactions, () => ExecuteAsync(payload, name, context, ct));
        }
        return ExecuteAsync(payload, name, context, ct);
    }

    private static async ValueTask<string?> AfterCommitAsync(IDatabaseTransactions transactions, Func<ValueTask<string?>> run)
    {
        await transactions.AddCallbackAsync(async () => await run().ConfigureAwait(false)).ConfigureAwait(false);
        return null;
    }

    public override ValueTask<string?> LaterAsync(TimeSpan delay, Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
        => PushAsync(job, queue, context, ct);

    public override ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default)
        => ExecuteAsync(payload, GetQueue(queue), context, ct);

    private async ValueTask<string?> ExecuteAsync(string payload, string queue, EnqueueContext? context, CancellationToken ct)
    {
        var job = new SyncQueuedJob(context?.Services ?? Services, payload, ConnectionName, queue) { CancellationToken = ct };
        var events = Services.GetService<IEventDispatcher>();
        // M25: the job runs with the context its payload carries, in its own scope: the dispatching request's
        // context is unchanged afterwards (this method's flow ends here).
        Logging.Context.EnterJob(job.Payload);
        events?.DispatchIfListened(new JobProcessing(ConnectionName, job));
        try
        {
            await job.FireAsync().ConfigureAwait(false);
            events?.DispatchIfListened(new JobProcessed(ConnectionName, job));
        }
        catch (Exception error)
        {
            events?.DispatchIfListened(new JobExceptionOccurred(ConnectionName, job, error));
            await job.FailAsync(error).ConfigureAwait(false);
            throw;
        }
        return null;
    }

    public override ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult<QueuedJob?>(null);
}

/// <summary>The job the sync driver runs (Laravel's <c>SyncJob</c>).</summary>
public sealed class SyncQueuedJob(IServiceProvider services, string payload, string connectionName, string queue)
    : QueuedJob(services, connectionName, queue)
{
    public override string JobId => string.Empty;

    public override string RawBody => payload;

    public override int Attempts => 1;
}

/// <summary>Discards every job (Laravel's <c>null</c> driver).</summary>
public sealed class NullQueue(IServiceProvider services) : QueueBase(services)
{
    public override ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(0L);

    public override ValueTask<string?> PushAsync(Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default) => ValueTask.FromResult<string?>(null);

    public override ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default) => ValueTask.FromResult<string?>(null);

    public override ValueTask<string?> LaterAsync(TimeSpan delay, Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default) => ValueTask.FromResult<string?>(null);

    public override ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult<QueuedJob?>(null);
}
