using LaraNet.Core.Cache;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

/// <summary>
/// Runs a queued job from its payload (Laravel's <c>CallQueuedHandler</c>): rebuilds the job, sends it through its
/// middleware, releases its unique lock, dispatches the next job of its chain, records it in its batch and deletes
/// it. On a final failure, calls the job's <c>Failed</c> method, records the batch failure and runs the chain's
/// catch callbacks.
/// </summary>
public static class CallQueuedHandler
{
    public static async ValueTask CallAsync(QueuedJob job)
    {
        var invocation = new QueueInvocation(job.Services, job.CancellationToken) { Job = job };
        object command;
        try
        {
            command = await ResolveCommandAsync(job, invocation).ConfigureAwait(false);
        }
        catch (ModelNotFoundException missing)
        {
            await HandleModelNotFoundAsync(job, missing).ConfigureAwait(false);
            return;
        }

        await DispatchThroughMiddlewareAsync(job, command, invocation).ConfigureAwait(false);

        if (!job.IsReleased && !ShouldBeUniqueUntilProcessing(command))
            await ReleaseUniqueLockAsync(command, job.Services).ConfigureAwait(false);

        if (!job.HasFailed && !job.IsReleased)
        {
            await DispatchNextJobInChainAsync(command, job.Services, job.CancellationToken).ConfigureAwait(false);
            await RecordSuccessfulBatchJobAsync(command, job).ConfigureAwait(false);
        }

        if (!job.IsDeletedOrReleased)
            await job.DeleteAsync().ConfigureAwait(false);
    }

    private static async ValueTask<object> ResolveCommandAsync(QueuedJob job, QueueInvocation invocation)
    {
        var data = job.Payload.GetProperty("data");
        var name = QueueJson.ReadString(data, "commandName") ?? throw new InvalidOperationException("Unable to extract job payload.");
        var command = await QueueRegistry.ReadCommandAsync(name, data.GetProperty("command"), invocation).ConfigureAwait(false);
        if (command is Job instance)
            instance.CurrentJob = job;
        job.ResolvedJob = command;
        return command;
    }

    private static async ValueTask DispatchThroughMiddlewareAsync(QueuedJob job, object command, QueueInvocation invocation)
    {
        var descriptor = QueueRegistry.Get(command.GetType());
        if (descriptor.Handle is not { } handle)
            throw new InvalidOperationException($"{descriptor.Name} has no Handle method.");
        if (command is not Job typed)
        {
            await handle(command, invocation).ConfigureAwait(false);
            return;
        }

        var lockReleased = false;
        var middleware = typed.Middleware().ToArray();
        var bus = job.Services.GetService<IBus>();
        Func<Job, ValueTask> next = async current =>
        {
            if (ShouldBeUniqueUntilProcessing(current))
            {
                await ReleaseUniqueLockAsync(current, job.Services).ConfigureAwait(false);
                lockReleased = true;
            }
            if (bus is not null)
                await bus.DispatchNowAsync(current, invocation).ConfigureAwait(false);
            else
                await handle(current, invocation).ConfigureAwait(false);
        };
        for (var i = middleware.Length - 1; i >= 0; i--)
        {
            var layer = middleware[i];
            var inner = next;
            next = current => layer.HandleAsync(current, inner);
        }
        try
        {
            await next(typed).ConfigureAwait(false);
        }
        finally
        {
            if (!lockReleased && ShouldBeUniqueUntilProcessing(typed) && !job.IsReleased)
                await ReleaseUniqueLockAsync(typed, job.Services).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Dispatches the next job of the chain with the rest of the chain (<c>dispatchNextJobInChain</c>), through a
    /// <see cref="PendingDispatch"/> as Laravel's <c>dispatch()</c> helper does: a unique next job takes its lock,
    /// and is not dispatched when another copy holds it.
    /// </summary>
    public static async ValueTask DispatchNextJobInChainAsync(object command, IServiceProvider services, CancellationToken ct)
    {
        if (command is not Job { ChainedJobs: { Count: > 0 } chained } current)
            return;
        var invocation = new QueueInvocation(services, ct);
        var next = (Job)await QueueRegistry.DeserializeCommandAsync(chained[0], invocation).ConfigureAwait(false);
        next.ChainedJobs = chained.Count > 1 ? chained[1..] : null;
        next.QueueConnection ??= current.ChainConnection;
        next.QueueName ??= current.ChainQueue;
        next.ChainConnection = current.ChainConnection;
        next.ChainQueue = current.ChainQueue;
        next.ChainCatchCallbacks = current.ChainCatchCallbacks;
        await services.GetRequiredService<IBus>().Dispatch(next).WithCancellation(ct).SendAsync().ConfigureAwait(false);
    }

    private static async ValueTask RecordSuccessfulBatchJobAsync(object command, QueuedJob job)
    {
        if (command is not Job { BatchId: not null } batched || job.Uuid is not { } uuid)
            return;
        if (await batched.BatchAsync(job.CancellationToken).ConfigureAwait(false) is { } batch)
            await batch.RecordSuccessfulJobAsync(uuid, job.Services).ConfigureAwait(false);
    }

    private static async ValueTask HandleModelNotFoundAsync(QueuedJob job, ModelNotFoundException missing)
    {
        var descriptor = job.CommandName is { } name ? QueueRegistry.Find(name) : null;
        var shouldDelete = false;
        if (descriptor is not null && descriptor.Kind == QueueableKind.Job)
        {
            // The job cannot be built without its model, so ask a bare instance (Laravel reads the default property).
            shouldDelete = DeleteWhenMissingModelsDefaults.TryGetValue(descriptor.Type, out var value) && value;
        }
        if (shouldDelete)
        {
            var data = job.Payload.GetProperty("data");
            if (QueueJson.ReadString(data, "batchId") is { Length: > 0 } batchId && job.Uuid is { Length: > 0 } uuid
                && job.Services.GetService<IBatchRepository>() is { } repository
                && await repository.FindAsync(batchId, job.CancellationToken).ConfigureAwait(false) is { } batch)
            {
                await batch.RecordSuccessfulJobAsync(uuid, job.Services).ConfigureAwait(false);
            }
            await job.DeleteAsync().ConfigureAwait(false);
            return;
        }
        await job.FailAsync(missing).ConfigureAwait(false);
    }

    /// <summary>
    /// The <see cref="Job.DeleteWhenMissingModels"/> value of each job type, registered by the generator (Laravel
    /// reads the class's default property, since the job cannot be built without its model).
    /// </summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> DeleteWhenMissingModelsDefaults = new();

    /// <summary>The failure path (<c>failed()</c>).</summary>
    public static async ValueTask FailedAsync(QueuedJob job, Exception error)
    {
        var invocation = new QueueInvocation(job.Services, CancellationToken.None) { Job = job, Exception = error };
        object command;
        try
        {
            command = await ResolveCommandAsync(job, invocation).ConfigureAwait(false);
        }
        catch (Exception) when (job.ResolvedJob is not null)
        {
            command = job.ResolvedJob;
        }
        catch (Exception)
        {
            // The command cannot be rebuilt (a missing model or class): nothing more to run.
            return;
        }

        if (!ShouldBeUniqueUntilProcessing(command))
            await ReleaseUniqueLockAsync(command, job.Services).ConfigureAwait(false);

        if (command is Job { BatchId: not null } batched && job.Uuid is { } uuid
            && await batched.BatchAsync(CancellationToken.None).ConfigureAwait(false) is { } batch)
        {
            await batch.RecordFailedJobAsync(uuid, error, job.Services).ConfigureAwait(false);
        }

        if (command is Job { ChainCatchCallbacks: { Count: > 0 } callbacks })
        {
            foreach (var callback in callbacks)
            {
                var instance = await QueueRegistry.DeserializeCommandAsync(callback, invocation).ConfigureAwait(false);
                var handle = QueueRegistry.Get(instance.GetType()).Handle;
                if (handle is not null)
                    await handle(instance, invocation).ConfigureAwait(false);
            }
        }

        var descriptor = QueueRegistry.Get(command.GetType());
        if (descriptor.Failed is { } failed)
            await failed(command, invocation).ConfigureAwait(false);
    }

    private static bool ShouldBeUniqueUntilProcessing(object command) => command is IShouldBeUniqueUntilProcessing;

    private static ValueTask ReleaseUniqueLockAsync(object command, IServiceProvider services)
        => command is Job job and IShouldBeUnique ? UniqueLock.ReleaseAsync(job, services) : ValueTask.CompletedTask;
}

/// <summary>The cache lock of a unique job (Laravel's <c>UniqueLock</c>).</summary>
public static class UniqueLock
{
    /// <summary>The lock key: <c>laravel_unique_job:{class}:{uniqueId}</c>.</summary>
    public static string Key(Job job)
    {
        var type = job.GetType().FullName ?? job.GetType().Name;
        var name = job.DisplayName == type ? type : job.DisplayName;
        return "laravel_unique_job:" + name + ":" + job.UniqueId;
    }

    public static async ValueTask<bool> AcquireAsync(Job job, IServiceProvider services, CancellationToken ct = default)
        => await Cache(job, services).Lock(Key(job), job.UniqueFor).GetAsync(ct).ConfigureAwait(false);

    public static async ValueTask ReleaseAsync(Job job, IServiceProvider services)
        => await Cache(job, services).Lock(Key(job)).ForceReleaseAsync().ConfigureAwait(false);

    private static CacheRepository Cache(Job job, IServiceProvider services)
        => job.UniqueVia(services)
           ?? services.GetService<CacheManager>()?.Store()
           ?? throw new InvalidOperationException($"{job.GetType().Name} is a unique job, which needs a cache for its lock: call services.AddCache().");
}
