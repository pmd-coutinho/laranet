using System.Collections.Concurrent;
using System.Data.Common;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Testing;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue;

/// <summary>The queue configuration (Laravel's <c>config/queue.php</c>): connections, failed jobs and batches.</summary>
public sealed class QueueOptions
{
    private string? _default;

    /// <summary>The default connection (<c>default</c>); the first one added when not set, else <c>sync</c>.</summary>
    public string Default
    {
        get => _default ?? Connections.Keys.FirstOrDefault() ?? "sync";
        set => _default = value;
    }

    /// <summary>The connections by name.</summary>
    public Dictionary<string, Func<IServiceProvider, IQueue>> Connections { get; } = new(StringComparer.Ordinal);

    /// <summary>Where failed jobs go (<c>failed</c>); null keeps them in memory, or in the first database connection's data source.</summary>
    public Func<IServiceProvider, IFailedJobProvider>? Failed { get; set; }

    /// <summary>Where batches are stored (<c>batching</c>); null uses the first database connection's data source, else memory.</summary>
    public Func<IServiceProvider, IBatchRepository>? Batching { get; set; }

    internal Func<IServiceProvider, DbDataSource>? FirstDatabase { get; private set; }

    public QueueOptions Add(string name, Func<IServiceProvider, IQueue> factory)
    {
        Connections[name] = factory;
        return this;
    }

    /// <summary>The <c>sync</c> driver: jobs run at once.</summary>
    public QueueOptions AddSync(string name = "sync", bool afterCommit = false)
        => Add(name, sp => new SyncQueue(sp, sp.GetService<TimeProvider>(), afterCommit));

    /// <summary>The <c>null</c> driver: jobs are discarded.</summary>
    public QueueOptions AddNull(string name = "null") => Add(name, sp => new NullQueue(sp));

    /// <summary>The <c>database</c> driver on PostgreSQL.</summary>
    public QueueOptions AddDatabase(string name, Func<IServiceProvider, DbDataSource> dataSource, Action<DatabaseQueueOptions>? configure = null)
    {
        var options = new DatabaseQueueOptions();
        configure?.Invoke(options);
        FirstDatabase ??= dataSource;
        return Add(name, sp => new DatabaseQueue(sp, dataSource(sp), options, sp.GetService<TimeProvider>()));
    }

    /// <inheritdoc cref="AddDatabase(string, Func{IServiceProvider, DbDataSource}, Action{DatabaseQueueOptions}?)"/>
    public QueueOptions AddDatabase(string name, DbDataSource dataSource, Action<DatabaseQueueOptions>? configure = null)
        => AddDatabase(name, _ => dataSource, configure);

    /// <summary>The <c>database</c> driver on SQLite (or any ADO.NET <see cref="DbConnection"/> factory).</summary>
    public QueueOptions AddSqliteDatabase(string name, Func<IServiceProvider, DbConnection> connectionFactory, Action<DatabaseQueueOptions>? configure = null)
    {
        var options = new DatabaseQueueOptions();
        configure?.Invoke(options);
        return Add(name, sp => new SqliteQueue(sp, () => connectionFactory(sp), options, sp.GetService<TimeProvider>()));
    }

    /// <summary>Failed jobs in SQLite's <c>failed_jobs</c> table.</summary>
    public QueueOptions UseSqliteFailedJobs(Func<IServiceProvider, DbConnection> connectionFactory, string table = "failed_jobs")
    {
        Failed = sp => new SqliteFailedJobProvider(() => connectionFactory(sp), table, sp.GetService<TimeProvider>());
        return this;
    }

    /// <summary>Failed jobs in PostgreSQL's <c>failed_jobs</c> (<c>database-uuids</c>).</summary>
    public QueueOptions UseDatabaseFailedJobs(Func<IServiceProvider, DbDataSource> dataSource, string table = "failed_jobs")
    {
        Failed = sp => new DatabaseFailedJobProvider(dataSource(sp), table, sp.GetService<TimeProvider>());
        return this;
    }

    /// <summary>Failed jobs are discarded (<c>null</c>).</summary>
    public QueueOptions UseNullFailedJobs()
    {
        Failed = _ => new NullFailedJobProvider();
        return this;
    }

    /// <summary>Failed jobs in this process's memory, on purpose (no warning): gone on restart, unseen by other processes.</summary>
    public QueueOptions UseInMemoryFailedJobs()
    {
        Failed = sp => new InMemoryFailedJobProvider(sp.GetService<TimeProvider>());
        return this;
    }

    /// <summary>Batches in this process's memory, on purpose (no warning): only a worker in the same process sees them.</summary>
    public QueueOptions UseInMemoryBatches()
    {
        Batching = sp => new InMemoryBatchRepository(sp.GetService<TimeProvider>());
        return this;
    }

    /// <summary>Batches in PostgreSQL's <c>job_batches</c>.</summary>
    public QueueOptions UseDatabaseBatches(Func<IServiceProvider, DbDataSource> dataSource, string table = "job_batches")
    {
        Batching = sp => new DatabaseBatchRepository(dataSource(sp), table, sp.GetService<TimeProvider>());
        return this;
    }
}

/// <summary>
/// The queue connections (Laravel's <c>QueueManager</c> behind the <c>Queue</c> facade). Also registers the worker
/// hooks <c>Before</c>, <c>After</c>, <c>ExceptionOccurred</c>, <c>Looping</c>, <c>Failing</c> and
/// <c>Stopping</c>, and pauses and resumes queues through the cache.
/// </summary>
public sealed partial class QueueManager
{
    private readonly QueueOptions _options;
    private readonly IServiceProvider _services;
    private readonly ConcurrentDictionary<string, IQueue> _connections = new(StringComparer.Ordinal);

    public QueueManager(QueueOptions options, IServiceProvider services)
    {
        _options = options;
        _services = services;
        if (services.GetService<EventDispatcher>() is { } events)
            events.ScopeFactory ??= services.GetService<IServiceScopeFactory>();
    }

    /// <summary>The default connection name (<c>getDefaultDriver()</c>).</summary>
    public string DefaultConnection
    {
        get => _options.Default;
        set => _options.Default = value;
    }

    public IReadOnlyCollection<string> ConnectionNames => _options.Connections.Keys;

    /// <summary>A connection by name, or the default (<c>connection()</c>).</summary>
    public IQueue Connection(string? name = null)
    {
        name ??= DefaultConnection;
        if (TestingHooks.On && QueueFake is { } fake)
            return fake.Connection(name, this); // M19: Queue::fake stands in for every connection
        return RealConnection(name);
    }

    /// <summary>The connection itself, never a fake's stand-in.</summary>
    internal IQueue RealConnection(string name)
    {
        return _connections.GetOrAdd(name, n =>
        {
            if (!_options.Connections.TryGetValue(n, out var factory))
            {
                if (n == "sync")
                    factory = sp => new SyncQueue(sp, sp.GetService<TimeProvider>());
                else
                    throw new InvalidOperationException($"Queue connection [{n}] is not defined.");
            }
            var queue = factory(_services);
            queue.ConnectionName = n;
            return queue;
        });
    }

    /// <summary>Whether a connection is resolved (<c>connected()</c>).</summary>
    public bool Connected(string? name = null) => _connections.ContainsKey(name ?? DefaultConnection);

    private EventDispatcher Events => _services.GetRequiredService<EventDispatcher>();

    /// <summary>Before each job runs (<c>Queue::before</c>).</summary>
    public void Before(Action<JobProcessing> callback) => Events.Listen(callback);

    /// <summary>After each job that ran without an exception (<c>Queue::after</c>).</summary>
    public void After(Action<JobProcessed> callback) => Events.Listen(callback);

    /// <summary>When a job throws (<c>Queue::exceptionOccurred</c>).</summary>
    public void ExceptionOccurred(Action<JobExceptionOccurred> callback) => Events.Listen(callback);

    /// <summary>Before the worker looks for a job (<c>Queue::looping</c>).</summary>
    public void Looping(Action<Looping> callback) => Events.Listen(callback);

    /// <summary>When a job fails for good (<c>Queue::failing</c>).</summary>
    public void Failing(Action<JobFailed> callback) => Events.Listen(callback);

    /// <summary>When a worker stops (<c>Queue::stopping</c>).</summary>
    public void Stopping(Action<WorkerStopping> callback) => Events.Listen(callback);

    private CacheRepository? Cache => _services.GetService<CacheManager>()?.Store();

    private static string PauseKey(string connection, string queue) => $"illuminate:queue:paused:{connection}:{queue}";

    /// <summary>Pauses a queue: workers skip it (<c>Queue::pause</c>, <c>queue:pause</c>). Needs a cache shared by the workers.</summary>
    public async ValueTask PauseAsync(string connection, string queue, CancellationToken ct = default)
        => await RequireCache().ForeverAsync(PauseKey(connection, queue), true, ct).ConfigureAwait(false);

    /// <summary>Pauses a queue for <paramref name="duration"/> (<c>Queue::pauseFor</c>).</summary>
    public async ValueTask PauseForAsync(string connection, string queue, TimeSpan duration, CancellationToken ct = default)
        => await RequireCache().PutAsync(PauseKey(connection, queue), true, duration, ct).ConfigureAwait(false);

    /// <summary>Resumes a paused queue (<c>Queue::resume</c>, <c>queue:resume</c>).</summary>
    public async ValueTask ResumeAsync(string connection, string queue, CancellationToken ct = default)
        => await RequireCache().ForgetAsync(PauseKey(connection, queue), ct).ConfigureAwait(false);

    /// <summary>True when the queue is paused (<c>Queue::isPaused</c>).</summary>
    public async ValueTask<bool> IsPausedAsync(string connection, string queue, CancellationToken ct = default)
        => Cache is { } cache && await cache.GetAsync<bool>(PauseKey(connection, queue), ct).ConfigureAwait(false);

    private CacheRepository RequireCache()
        => Cache ?? throw new InvalidOperationException("Pausing queues needs a cache shared by the workers: call services.AddCache(...).");
}

/// <summary>Wakes the workers of this process when a job is pushed, so they need not wait out <c>--sleep</c>.</summary>
public sealed class QueueSignal
{
    private readonly Lock _gate = new();
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Notify(string connection, string queue)
    {
        TaskCompletionSource current;
        lock (_gate)
        {
            current = _next;
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        current.TrySetResult();
    }

    /// <summary>Waits for the next push or the timeout.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task next;
        lock (_gate)
            next = _next.Task;
        try
        {
            await next.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }
}

public static class QueueServiceCollectionExtensions
{
    /// <summary>
    /// Registers the queue (Laravel's <c>QueueServiceProvider</c> and <c>BusServiceProvider</c>): the connections,
    /// <see cref="QueueManager"/>, the scoped <see cref="IBus"/>, failed jobs, batches and the event dispatcher.
    /// </summary>
    public static IServiceCollection AddQueue(this IServiceCollection services, Action<QueueOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.FirstOrDefault(static d => d.ServiceType == typeof(QueueOptions) && d.ImplementationInstance is not null);
        var options = existing?.ImplementationInstance as QueueOptions ?? new QueueOptions();
        configure?.Invoke(options);
        if (existing is not null)
            return services;

        services.AddSingleton(options);
        services.AddEvents();
        services.TryAddSingleton(static sp => new QueueManager(sp.GetRequiredService<QueueOptions>(), sp));
        services.TryAddSingleton<QueueSignal>();
        services.TryAddScoped<IBus>(static sp => new Dispatcher(sp));
        services.TryAddScoped<IDatabaseTransactions>(static _ => NoDatabaseTransactions.Instance);
        services.TryAddSingleton<IFailedJobProvider>(static sp =>
        {
            var o = sp.GetRequiredService<QueueOptions>();
            if (o.Failed is { } failed)
                return failed(sp);
            if (o.FirstDatabase is { } db)
                return new DatabaseFailedJobProvider(db(sp), time: sp.GetService<TimeProvider>());
            WarnIfOutOfProcess(sp, "Failed jobs", "o.UseDatabaseFailedJobs(...)", "o.UseInMemoryFailedJobs()");
            return new InMemoryFailedJobProvider(sp.GetService<TimeProvider>());
        });
        services.TryAddSingleton<IBatchRepository>(static sp =>
        {
            var o = sp.GetRequiredService<QueueOptions>();
            if (o.Batching is { } batching)
                return batching(sp);
            if (o.FirstDatabase is { } db)
                return new DatabaseBatchRepository(db(sp), time: sp.GetService<TimeProvider>());
            WarnIfOutOfProcess(sp, "Batches", "o.UseDatabaseBatches(...)", "o.UseInMemoryBatches()");
            return new InMemoryBatchRepository(sp.GetService<TimeProvider>());
        });
        // M16: queued broadcasts go to the queue (durable on database and redis), whichever of AddQueue and
        // AddBroadcasting comes first; AddBroadcasting only adds its in-memory queue when none is registered.
        services.RemoveAll<Broadcasting.IBroadcastQueue>();
        services.AddSingleton<Broadcasting.IBroadcastQueue>(static sp => new Broadcasting.QueueBroadcastQueue(sp));
        return services;
    }

    /// <summary>
    /// Laravel keeps failed jobs and batches in the database. With no database connection they fall back to memory,
    /// which a separate worker process (Redis, say) never sees: say so once, when the store is first used.
    /// </summary>
    private static void WarnIfOutOfProcess(IServiceProvider services, string what, string durable, string inMemory)
    {
        var options = services.GetRequiredService<QueueOptions>();
        var manager = services.GetRequiredService<QueueManager>();
        var shared = options.Connections.Keys.Where(IsShared).ToList();
        if (shared.Count == 0)
            return;
        services.GetService<ILoggerFactory>()?.CreateLogger<QueueManager>().LogWarning(
            "{What} are kept in this process's memory, but the queue connections {Connections} can be worked by other processes: "
            + "those will not see them, and they are lost on restart. Call {Durable} in AddQueue, or {InMemory} to keep them in memory on purpose.",
            what, string.Join(", ", shared), durable, inMemory);

        bool IsShared(string name)
        {
            try
            {
                return manager.Connection(name) is not (SyncQueue or NullQueue);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
