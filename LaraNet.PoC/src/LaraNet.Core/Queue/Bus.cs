using System.Runtime.CompilerServices;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Queue.Events;
using LaraNet.Core.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue;

/// <summary>
/// The command bus (Laravel's <c>Bus</c> facade, <c>Illuminate\Bus\Dispatcher</c>, and the <c>dispatch()</c>
/// helpers). Scoped: it knows the scope's services and open transaction. A <see cref="IShouldQueue"/> job goes to
/// its queue; any other job runs at once.
/// </summary>
public interface IBus
{
    /// <summary>Starts a dispatch (Laravel's <c>Job::dispatch()</c> / <c>dispatch()</c>): configure it, then await it.</summary>
    PendingDispatch Dispatch(Job job);

    /// <summary>Queues or runs the job without the <see cref="PendingDispatch"/> options and unique lock (<c>Bus::dispatch</c>).</summary>
    ValueTask<object?> DispatchAsync(Job job, CancellationToken ct = default);

    /// <summary>Runs the job now, on the <c>sync</c> connection when it is queueable (<c>dispatchSync</c>).</summary>
    ValueTask DispatchSyncAsync(Job job, CancellationToken ct = default);

    /// <summary>Runs the job now in this scope, through the bus pipes (<c>dispatchNow</c>).</summary>
    ValueTask DispatchNowAsync(Job job, QueueInvocation? invocation = null);

    /// <summary>Queues the job on its connection (<c>dispatchToQueue</c>).</summary>
    ValueTask<string?> DispatchToQueueAsync(Job job, CancellationToken ct = default);

    /// <summary>Runs the job after the HTTP response is sent, or at once outside a request (<c>dispatchAfterResponse</c>).</summary>
    ValueTask DispatchAfterResponseAsync(Job job, CancellationToken ct = default);

    /// <summary>A chain of jobs (<c>Bus::chain</c>).</summary>
    PendingChain Chain(IEnumerable<Job> jobs);

    /// <summary>A batch of jobs (<c>Bus::batch</c>); an inner array is a chain inside the batch.</summary>
    PendingBatch Batch(IEnumerable<BatchItem> jobs);

    /// <summary>A stored batch (<c>Bus::findBatch</c>).</summary>
    ValueTask<Batch?> FindBatchAsync(string batchId, CancellationToken ct = default);

    /// <summary>Middleware every job dispatched now runs through (<c>Bus::pipeThrough</c>).</summary>
    IBus PipeThrough(IEnumerable<IJobMiddleware> pipes);
}

/// <summary>One entry of a batch: a job, or a chain of jobs (an inner array in Laravel).</summary>
public readonly struct BatchItem
{
    public BatchItem(Job job) => Jobs = [job];

    public BatchItem(IReadOnlyList<Job> chain) => Jobs = chain;

    public IReadOnlyList<Job> Jobs { get; }

    public bool IsChain => Jobs.Count > 1;

    public static implicit operator BatchItem(Job job) => new(job);

    public static implicit operator BatchItem(Job[] chain) => new(chain);

    public static implicit operator BatchItem(List<Job> chain) => new(chain);
}

/// <summary>The default <see cref="IBus"/>.</summary>
public sealed partial class Dispatcher : IBus
{
    private static readonly List<IJobMiddleware> GlobalPipes = [];
    private readonly IServiceProvider _services;
    private IJobMiddleware[] _pipes = [];

    public Dispatcher(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>The HTTP response of the request this bus belongs to, for <see cref="DispatchAfterResponseAsync"/>.</summary>
    public HttpResponse? Response { get; set; }

    private QueueManager Queues => _services.GetRequiredService<QueueManager>();

    /// <summary>The scope's services and the transaction a dispatch joins now (see <see cref="DatabaseTransactionContext.Resolve"/>).</summary>
    private EnqueueContext Context => new(_services, DatabaseTransactionContext.Resolve(_services));

    public PendingDispatch Dispatch(Job job) => new(this, _services, job ?? throw new ArgumentNullException(nameof(job)));

    public async ValueTask<object?> DispatchAsync(Job job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (TestingHooks.On && RecordedByFake(BusFakeKind.Dispatched, job))
            return null;
        if (job is IShouldQueue)
            return await DispatchToQueueAsync(job, ct).ConfigureAwait(false);
        await DispatchNowAsync(job, new QueueInvocation(_services, ct)).ConfigureAwait(false);
        return null;
    }

    public async ValueTask DispatchSyncAsync(Job job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (TestingHooks.On && RecordedByFake(BusFakeKind.Sync, job))
            return;
        if (job is IShouldQueue)
        {
            job.QueueConnection = "sync";
            await DispatchToQueueAsync(job, ct).ConfigureAwait(false);
            return;
        }
        await DispatchNowAsync(job, new QueueInvocation(_services, ct)).ConfigureAwait(false);
    }

    public async ValueTask DispatchNowAsync(Job job, QueueInvocation? invocation = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (TestingHooks.On && RecordedByFake(BusFakeKind.Dispatched, job))
            return;
        invocation ??= new QueueInvocation(_services, CancellationToken.None);
        var handle = QueueRegistry.Get(job.GetType()).Handle
            ?? throw new InvalidOperationException($"{job.GetType()} has no Handle method.");
        IJobMiddleware[] pipes;
        lock (GlobalPipes)
            pipes = [.. GlobalPipes, .. _pipes];
        Func<Job, ValueTask> next = current => handle(current, invocation);
        for (var i = pipes.Length - 1; i >= 0; i--)
        {
            var pipe = pipes[i];
            var inner = next;
            next = current => pipe.HandleAsync(current, inner);
        }
        await next(job).ConfigureAwait(false);
    }

    public ValueTask<string?> DispatchToQueueAsync(Job job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (TestingHooks.On && !QueuedByFramework(job) && RecordedByFake(BusFakeKind.Dispatched, job))
            return ValueTask.FromResult<string?>(null);
        var queue = Queues.Connection(job.QueueConnection);
        return job.QueueDelay is { } delay && delay > TimeSpan.Zero
            ? queue.LaterAsync(delay, job, job.QueueName, Context, ct)
            : queue.PushAsync(job, job.QueueName, Context, ct);
    }

    public ValueTask DispatchAfterResponseAsync(Job job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (TestingHooks.On && RecordedByFake(BusFakeKind.AfterResponse, job))
            return ValueTask.CompletedTask;
        if (Response is not { } response)
            return DispatchSyncAsync(job, ct);
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        response.OnCompleted(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<IBus>().DispatchSyncAsync(job).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                scope.ServiceProvider.GetService<ILogger<Dispatcher>>()?.LogError(error, "The job {Job} dispatched after the response failed", job.DisplayName);
            }
        });
        return ValueTask.CompletedTask;
    }

    public PendingChain Chain(IEnumerable<Job> jobs) => new(this, [.. jobs]);

    public PendingBatch Batch(IEnumerable<BatchItem> jobs) => new(_services, [.. jobs]);

    public ValueTask<Batch?> FindBatchAsync(string batchId, CancellationToken ct = default)
        => TestingHooks.On && BusFake is { } fake ? fake.FindBatchAsync(batchId, ct)
        : _services.GetService<IBatchRepository>() is { } repository ? repository.FindAsync(batchId, ct) : ValueTask.FromResult<Batch?>(null);

    public IBus PipeThrough(IEnumerable<IJobMiddleware> pipes)
    {
        _pipes = [.. pipes];
        return this;
    }

    /// <summary>Middleware every bus in the process runs jobs through (the app-wide <c>Bus::pipeThrough</c>).</summary>
    public static void PipeThroughGlobally(IEnumerable<IJobMiddleware>? pipes)
    {
        lock (GlobalPipes)
        {
            GlobalPipes.Clear();
            if (pipes is not null)
                GlobalPipes.AddRange(pipes);
        }
    }
}

/// <summary>
/// A dispatch being configured (Laravel's <c>PendingDispatch</c>). Laravel dispatches in the destructor; here the
/// dispatch happens when the object is awaited. A unique job whose lock is taken is not dispatched, and the await
/// returns false.
/// </summary>
public sealed class PendingDispatch
{
    private readonly IBus _bus;
    private readonly IServiceProvider _services;
    private bool _afterResponse;
    private CancellationToken _ct;

    internal PendingDispatch(IBus bus, IServiceProvider services, Job job)
    {
        _bus = bus;
        _services = services;
        Job = job;
    }

    public Job Job { get; }

    public PendingDispatch OnConnection(string? connection)
    {
        Job.OnConnection(connection);
        return this;
    }

    public PendingDispatch OnQueue(string? queue)
    {
        Job.OnQueue(queue);
        return this;
    }

    public PendingDispatch AllOnConnection(string? connection)
    {
        Job.AllOnConnection(connection);
        return this;
    }

    public PendingDispatch AllOnQueue(string? queue)
    {
        Job.AllOnQueue(queue);
        return this;
    }

    public PendingDispatch Delay(int seconds)
    {
        Job.Delay(seconds);
        return this;
    }

    public PendingDispatch Delay(TimeSpan delay)
    {
        Job.Delay(delay);
        return this;
    }

    /// <summary>Delays until <paramref name="at"/> (Laravel's <c>delay($dateTime)</c>).</summary>
    public PendingDispatch Delay(DateTimeOffset at)
    {
        var now = (_services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        Job.Delay(at > now ? at - now : TimeSpan.Zero);
        return this;
    }

    public PendingDispatch WithoutDelay()
    {
        Job.Delay((TimeSpan?)null);
        return this;
    }

    public PendingDispatch AfterCommit()
    {
        Job.AfterCommit();
        return this;
    }

    public PendingDispatch BeforeCommit()
    {
        Job.BeforeCommit();
        return this;
    }

    public PendingDispatch Chain(IEnumerable<Job> jobs)
    {
        Job.Chain(jobs);
        return this;
    }

    /// <summary>Runs the job after the response instead (<c>afterResponse()</c>).</summary>
    public PendingDispatch AfterResponse()
    {
        _afterResponse = true;
        return this;
    }

    public PendingDispatch WithCancellation(CancellationToken ct)
    {
        _ct = ct;
        return this;
    }

    /// <summary>
    /// Dispatches now. False when a unique job's lock was already taken. If the dispatch throws, a unique job's lock
    /// is released, since no job holds it.
    /// </summary>
    public async ValueTask<bool> SendAsync()
    {
        var unique = Job is IShouldBeUnique;
        if (unique && !await UniqueLock.AcquireAsync(Job, _services, _ct).ConfigureAwait(false))
            return false;
        try
        {
            if (_afterResponse)
                await _bus.DispatchAfterResponseAsync(Job, _ct).ConfigureAwait(false);
            else
                await _bus.DispatchAsync(Job, _ct).ConfigureAwait(false);
        }
        catch when (unique && Job is IShouldQueue)
        {
            await UniqueLock.ReleaseAsync(Job, _services).ConfigureAwait(false);
            throw;
        }
        return true;
    }

    public ValueTaskAwaiter<bool> GetAwaiter() => SendAsync().GetAwaiter();
}

/// <summary>A chain being configured (Laravel's <c>PendingChain</c>). Await it, or call <see cref="DispatchAsync"/>.</summary>
public sealed class PendingChain
{
    private readonly IBus _bus;
    private readonly List<Job> _jobs;
    private readonly List<QueueCallback> _catch = [];

    internal PendingChain(IBus bus, List<Job> jobs)
    {
        if (jobs.Count == 0)
            throw new ArgumentException("A chain needs at least one job.", nameof(jobs));
        _bus = bus;
        _jobs = jobs;
    }

    public string? Connection { get; private set; }

    public string? Queue { get; private set; }

    public TimeSpan? DelayValue { get; private set; }

    public PendingChain OnConnection(string? connection)
    {
        Connection = connection;
        return this;
    }

    public PendingChain OnQueue(string? queue)
    {
        Queue = queue;
        return this;
    }

    public PendingChain Delay(TimeSpan delay)
    {
        DelayValue = delay;
        return this;
    }

    /// <summary>Runs <paramref name="callback"/> when a job in the chain fails (<c>catch()</c>).</summary>
    public PendingChain Catch(QueueCallback callback)
    {
        _catch.Add(callback);
        return this;
    }

    public async ValueTask<object?> DispatchAsync(CancellationToken ct = default)
    {
        var first = _jobs[0];
        if (Connection is not null)
        {
            first.ChainConnection = Connection;
            first.QueueConnection ??= Connection;
        }
        if (Queue is not null)
        {
            first.ChainQueue = Queue;
            first.QueueName ??= Queue;
        }
        first.Chain(_jobs.Skip(1));
        if (_catch.Count > 0)
            first.ChainCatchCallbacks = [.. _catch.Select(QueueRegistry.SerializeCommand)];
        if (DelayValue is { } delay)
            first.Delay(delay);
        return await _bus.DispatchAsync(first, ct).ConfigureAwait(false);
    }

    public ValueTask<object?> DispatchIfAsync(bool condition, CancellationToken ct = default)
        => condition ? DispatchAsync(ct) : ValueTask.FromResult<object?>(null);

    public ValueTaskAwaiter<object?> GetAwaiter() => DispatchAsync().GetAwaiter();
}

/// <summary>A batch being configured (Laravel's <c>PendingBatch</c>). Call <see cref="DispatchAsync"/> for the <see cref="Batch"/>.</summary>
public sealed class PendingBatch
{
    private readonly IServiceProvider _services;

    internal PendingBatch(IServiceProvider services, List<BatchItem> jobs)
    {
        _services = services;
        Jobs = jobs;
    }

    public List<BatchItem> Jobs { get; }

    public string Name { get; private set; } = string.Empty;

    public BatchOptions Options { get; } = new();

    /// <summary>Runs once every job succeeded (<c>then()</c>).</summary>
    public PendingBatch Then(QueueCallback callback)
    {
        Options.Then.Add(QueueRegistry.SerializeCommand(callback));
        return this;
    }

    /// <summary>Runs on the first failure (<c>catch()</c>).</summary>
    public PendingBatch Catch(QueueCallback callback)
    {
        Options.Catch.Add(QueueRegistry.SerializeCommand(callback));
        return this;
    }

    /// <summary>Runs once every job ran, whatever the outcome (<c>finally()</c>).</summary>
    public PendingBatch Finally(QueueCallback callback)
    {
        Options.Finally.Add(QueueRegistry.SerializeCommand(callback));
        return this;
    }

    /// <summary>Runs after each job that succeeds (and each failure when failures are allowed) (<c>progress()</c>).</summary>
    public PendingBatch Progress(QueueCallback callback)
    {
        Options.Progress.Add(QueueRegistry.SerializeCommand(callback));
        return this;
    }

    /// <summary>Runs before the jobs are added (<c>before()</c>).</summary>
    public PendingBatch Before(QueueCallback callback)
    {
        Options.Before.Add(QueueRegistry.SerializeCommand(callback));
        return this;
    }

    /// <summary>Keeps the batch going when a job fails (<c>allowFailures()</c>).</summary>
    public PendingBatch AllowFailures(bool allow = true)
    {
        Options.AllowFailures = allow;
        return this;
    }

    public PendingBatch WithName(string name)
    {
        Name = name;
        return this;
    }

    public PendingBatch OnConnection(string? connection)
    {
        Options.Connection = connection;
        return this;
    }

    public PendingBatch OnQueue(string? queue)
    {
        Options.Queue = queue;
        return this;
    }

    /// <summary>
    /// Stores the batch, adds its jobs and raises <c>BatchDispatched</c> (<c>dispatch()</c>). Inside an open
    /// transaction on the batch table's database, the batch and its jobs are written in it and roll back with it.
    /// </summary>
    public async ValueTask<Batch> DispatchAsync(CancellationToken ct = default)
    {
        if (TestingHooks.On && _services.GetService<QueueManager>()?.BusFake is { } fake)
            return await fake.RecordBatchAsync(this, ct).ConfigureAwait(false); // M19: Bus::fake records every batch
        var repository = _services.GetService<IBatchRepository>()
            ?? throw new InvalidOperationException("Batches need a batch repository: call queue.AddDatabaseBatches(...) in services.AddQueue(...).");
        // The batch row joins the caller's transaction, as its jobs do (Laravel's repository uses the app's connection).
        var batch = await repository.StoreAsync(this, DatabaseTransactionContext.Resolve(_services), ct).ConfigureAwait(false);
        if (Options.Before.Count > 0)
            await batch.InvokeCallbacksAsync(Options.Before, _services, null).ConfigureAwait(false);
        batch = await batch.AddAsync(Jobs, _services, ct).ConfigureAwait(false);
        _services.GetService<IEventDispatcher>()?.DispatchIfListened(new BatchDispatched(batch));
        return batch;
    }

    /// <summary>Dispatches only when <paramref name="condition"/> holds (<c>dispatchIf()</c>).</summary>
    public async ValueTask<Batch?> DispatchIfAsync(bool condition, CancellationToken ct = default)
        => condition ? await DispatchAsync(ct).ConfigureAwait(false) : null;
}

/// <summary>Request helpers: <c>request.Bus()</c> is the request's bus, with <c>DispatchAfterResponse</c> tied to its response.</summary>
public static class RequestBusExtensions
{
    public static IBus Bus(this Request request)
    {
        var bus = request.Services.GetRequiredService<IBus>();
        if (bus is Dispatcher dispatcher && request.Raw is { } raw)
            dispatcher.Response = raw.HttpContext.Response;
        return bus;
    }

    /// <summary>Laravel's <c>dispatch($job)</c> helper inside a request.</summary>
    public static PendingDispatch Dispatch(this Request request, Job job) => request.Bus().Dispatch(job);
}
