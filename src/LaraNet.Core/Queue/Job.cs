using LaraNet.Core.Cache;

namespace LaraNet.Core.Queue;

/// <summary>
/// Marks a job, listener or event to be queued rather than run at once (Laravel's <c>ShouldQueue</c>). A
/// <see cref="Job"/> without it runs synchronously when dispatched, as in Laravel.
/// </summary>
public interface IShouldQueue;

/// <summary>Queue only after the open database transaction commits (Laravel's <c>ShouldQueueAfterCommit</c>).</summary>
public interface IShouldQueueAfterCommit : IShouldQueue;

/// <summary>
/// Only one job with the same <see cref="Job.UniqueId"/> may be on the queue at a time (Laravel's
/// <c>ShouldBeUnique</c>); the lock is a cache lock and is released when the job finishes or fails for good.
/// </summary>
public interface IShouldBeUnique;

/// <summary>Like <see cref="IShouldBeUnique"/>, but the lock is released when the job starts (Laravel's <c>ShouldBeUniqueUntilProcessing</c>).</summary>
public interface IShouldBeUniqueUntilProcessing : IShouldBeUnique;

/// <summary>
/// A job (Laravel's job class with the <c>Dispatchable</c>, <c>InteractsWithQueue</c>, <c>Queueable</c>,
/// <c>Batchable</c> and <c>SerializesModels</c> traits). Declare the payload as properties and one <c>Handle</c> or
/// <c>HandleAsync</c> method; its parameters are resolved from the job's DI scope (plus <see cref="CancellationToken"/>
/// and <see cref="QueuedJob"/>). The source generator writes the job's JSON serializer and invoker, so a job never
/// goes through reflection; it must be a non-abstract class with a public constructor (diagnostics LN220–LN239).
/// The configuration members (<see cref="Tries"/>, <see cref="Backoff"/>, ...) are Laravel's job properties and
/// methods; override the ones you need.
/// </summary>
public abstract class Job
{
    // ---- Queueable (serialized by the framework, not the generator) ----------------------------------------

    /// <summary>The connection the job goes to (<c>$connection</c>); null uses the default.</summary>
    public string? QueueConnection { get; set; }

    /// <summary>The queue the job goes to (<c>$queue</c>); null uses the connection's default.</summary>
    public string? QueueName { get; set; }

    /// <summary>How long to wait before the job is available (<c>$delay</c>).</summary>
    public TimeSpan? QueueDelay { get; set; }

    /// <summary>Whether to wait for the open transaction to commit (<c>$afterCommit</c>); null uses the connection's <c>after_commit</c>.</summary>
    public bool? DispatchAfterCommit { get; set; }

    /// <summary>The jobs to run after this one, already serialized (<c>$chained</c>).</summary>
    public List<string>? ChainedJobs { get; set; }

    /// <summary>The connection of the rest of the chain (<c>$chainConnection</c>).</summary>
    public string? ChainConnection { get; set; }

    /// <summary>The queue of the rest of the chain (<c>$chainQueue</c>).</summary>
    public string? ChainQueue { get; set; }

    /// <summary>The callbacks run when a job in the chain fails (<c>$chainCatchCallbacks</c>), already serialized.</summary>
    public List<string>? ChainCatchCallbacks { get; set; }

    /// <summary>The batch the job belongs to (<c>$batchId</c>).</summary>
    public string? BatchId { get; set; }

    // ---- Configuration (Laravel's job properties) ----------------------------------------------------------

    /// <summary>How many times the job may be attempted (<c>$tries</c>); null uses the worker's <c>--tries</c>. 0 is unlimited.</summary>
    public virtual int? Tries => null;

    /// <summary>How many unhandled exceptions to allow before failing (<c>$maxExceptions</c>).</summary>
    public virtual int? MaxExceptions => null;

    /// <summary>Seconds the job may run (<c>$timeout</c>); null uses the worker's <c>--timeout</c>.</summary>
    public virtual int? Timeout => null;

    /// <summary>Fail the job, rather than retry it, when it times out (<c>$failOnTimeout</c>).</summary>
    public virtual bool FailOnTimeout => false;

    /// <summary>Seconds to wait before each retry (<c>$backoff</c> / <c>backoff()</c>); the last entry repeats.</summary>
    public virtual int[]? Backoff => null;

    /// <summary>Retry until this time instead of counting tries (<c>retryUntil()</c>).</summary>
    public virtual DateTimeOffset? RetryUntil => null;

    /// <summary>Delete the job quietly when a model it carries no longer exists (<c>$deleteWhenMissingModels</c>).</summary>
    public virtual bool DeleteWhenMissingModels => false;

    /// <summary>The name shown in logs and failed jobs (<c>displayName()</c>).</summary>
    public virtual string DisplayName => GetType().FullName ?? GetType().Name;

    /// <summary>The middleware the job runs through (<c>middleware()</c>).</summary>
    public virtual IEnumerable<IJobMiddleware> Middleware() => [];

    /// <summary>The unique id of an <see cref="IShouldBeUnique"/> job (<c>uniqueId()</c>); empty by default.</summary>
    public virtual string UniqueId => string.Empty;

    /// <summary>Seconds the unique lock lasts (<c>$uniqueFor</c>); 0 holds it until the job finishes.</summary>
    public virtual int UniqueFor => 0;

    /// <summary>The cache that holds the unique lock (<c>uniqueVia()</c>); null uses the default store.</summary>
    public virtual CacheRepository? UniqueVia(IServiceProvider services) => null;

    // ---- InteractsWithQueue --------------------------------------------------------------------------------

    /// <summary>The queued job this instance is running as (<c>$this->job</c>); null when it runs synchronously without one.</summary>
    public QueuedJob? CurrentJob { get; set; }

    /// <summary>The attempt number, starting at 1 (<c>attempts()</c>).</summary>
    public int Attempts() => CurrentJob?.Attempts ?? 1;

    /// <summary>Deletes the job from the queue (<c>delete()</c>).</summary>
    public ValueTask DeleteAsync() => CurrentJob?.DeleteAsync() ?? ValueTask.CompletedTask;

    /// <summary>Fails the job for good (<c>fail()</c>); a string becomes the exception message.</summary>
    public ValueTask FailAsync(Exception? exception = null) => CurrentJob?.FailAsync(exception) ?? ValueTask.CompletedTask;

    /// <inheritdoc cref="FailAsync(Exception?)"/>
    public ValueTask FailAsync(string message) => FailAsync(new Exception(message));

    /// <summary>Puts the job back on the queue after <paramref name="delaySeconds"/> (<c>release()</c>).</summary>
    public ValueTask ReleaseAsync(int delaySeconds = 0) => CurrentJob?.ReleaseAsync(delaySeconds) ?? ValueTask.CompletedTask;

    /// <inheritdoc cref="ReleaseAsync(int)"/>
    public ValueTask ReleaseAsync(TimeSpan delay) => ReleaseAsync((int)Math.Ceiling(delay.TotalSeconds));

    // ---- Batchable -----------------------------------------------------------------------------------------

    /// <summary>The batch the job belongs to, fresh from the repository (<c>batch()</c>), or null.</summary>
    public async ValueTask<Batch?> BatchAsync(CancellationToken ct = default)
    {
        if (BatchId is null || CurrentJob?.Services.GetService(typeof(IBatchRepository)) is not IBatchRepository repository)
            return null;
        return await repository.FindAsync(BatchId, ct).ConfigureAwait(false);
    }

    /// <summary>True when the job's batch was cancelled (<c>batchCancelled()</c>).</summary>
    public async ValueTask<bool> BatchCancelledAsync(CancellationToken ct = default)
        => (await BatchAsync(ct).ConfigureAwait(false))?.Cancelled == true;

    // ---- Queueable fluent setters --------------------------------------------------------------------------

    public Job OnConnection(string? connection)
    {
        QueueConnection = connection;
        return this;
    }

    public Job OnQueue(string? queue)
    {
        QueueName = queue;
        return this;
    }

    public Job AllOnConnection(string? connection)
    {
        ChainConnection = connection;
        QueueConnection = connection;
        return this;
    }

    public Job AllOnQueue(string? queue)
    {
        ChainQueue = queue;
        QueueName = queue;
        return this;
    }

    public Job Delay(int seconds) => Delay(TimeSpan.FromSeconds(seconds));

    public Job Delay(TimeSpan? delay)
    {
        QueueDelay = delay;
        return this;
    }

    /// <summary>Runs the job only after the open transaction commits (<c>afterCommit()</c>).</summary>
    public Job AfterCommit()
    {
        DispatchAfterCommit = true;
        return this;
    }

    /// <summary>Queues the job at once, even inside a transaction (<c>beforeCommit()</c>).</summary>
    public Job BeforeCommit()
    {
        DispatchAfterCommit = false;
        return this;
    }

    /// <summary>Runs <paramref name="jobs"/> one after another once this job succeeds (<c>chain()</c>).</summary>
    public Job Chain(IEnumerable<Job> jobs)
    {
        ChainedJobs = [.. jobs.Select(job => QueueRegistry.SerializeCommand(job))];
        return this;
    }

    /// <summary>Adds a job to the end of the chain (<c>appendToChain()</c>).</summary>
    public Job AppendToChain(Job job)
    {
        (ChainedJobs ??= []).Add(QueueRegistry.SerializeCommand(job));
        return this;
    }

    /// <summary>Adds a job at the front of the chain (<c>prependToChain()</c>).</summary>
    public Job PrependToChain(Job job)
    {
        (ChainedJobs ??= []).Insert(0, QueueRegistry.SerializeCommand(job));
        return this;
    }
}

/// <summary>
/// A callback stored with a batch or a chain (Laravel's serialized closures in <c>then</c>, <c>catch</c>,
/// <c>finally</c> and the chain's <c>catch</c>). PHP closures can be serialized; C# lambdas cannot, so a callback is
/// a small class with properties and a <c>Handle</c>/<c>HandleAsync</c> method whose parameters may include
/// <see cref="Batch"/>, <see cref="Exception"/>, <see cref="CancellationToken"/> and services. The source generator
/// serializes it like a job.
/// </summary>
public abstract class QueueCallback;

/// <summary>Middleware a job runs through (Laravel's job middleware: <c>handle($job, $next)</c>).</summary>
public interface IJobMiddleware
{
    ValueTask HandleAsync(Job job, Func<Job, ValueTask> next);
}

/// <summary>
/// Model serialization by key (Laravel's <c>SerializesModels</c>): a job property of this type is stored as
/// <c>{"class": ..., "id": ...}</c> and fetched again through <see cref="IQueueModelResolver"/> when the job runs.
/// </summary>
public interface IQueueableEntity<TKey>
{
    /// <summary>The key the entity is fetched by (<c>getQueueableId()</c>).</summary>
    TKey QueueableId { get; }
}

/// <summary>Fetches a model by key for a job (<c>restoreModel()</c>). <c>LaraNet.Data</c> supplies one over EF Core.</summary>
public interface IQueueModelResolver
{
    ValueTask<TModel?> FindAsync<TModel, TKey>(TKey id, CancellationToken ct) where TModel : class;
}

/// <summary>
/// Thrown when a model does not exist (Laravel's <c>ModelNotFoundException</c>): a job's model that was deleted, or
/// <c>FindOrFailAsync</c> and <c>FirstOrFailAsync</c> (M23). The HTTP kernel answers it with a 404.
/// </summary>
public sealed class ModelNotFoundException : Exception
{
    public ModelNotFoundException(string model, string id)
        : this(model, string.IsNullOrEmpty(id) ? [] : [id])
    {
    }

    /// <summary>Laravel's <c>setModel($model, $ids)</c>: the message lists the ids, or ends with a dot when there are none.</summary>
    public ModelNotFoundException(string model, IReadOnlyList<string> ids)
        : base(ids.Count == 0 ? $"No query results for model [{model}]." : $"No query results for model [{model}] {string.Join(", ", ids)}")
    {
        Model = model;
        Ids = ids;
    }

    public string Model { get; }

    /// <summary>The first id, or an empty string when there is none.</summary>
    public string Id => Ids.Count == 0 ? "" : Ids[0];

    /// <summary>The ids that were asked for (<c>getIds()</c>).</summary>
    public IReadOnlyList<string> Ids { get; }
}

/// <summary>
/// Laravel's <c>$deleteWhenMissingModels = true</c>: a job whose model was deleted before it ran is deleted quietly
/// instead of failing. Read by the source generator (overriding <see cref="Job.DeleteWhenMissingModels"/> with a
/// literal <c>true</c> works too).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class DeleteWhenMissingModelsAttribute : Attribute;
