using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Middleware;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>What the test jobs did, in order. A singleton the jobs take as a Handle parameter.</summary>
public sealed class JobLedger
{
    private readonly ConcurrentQueue<string> _entries = new();

    public void Add(string entry) => _entries.Enqueue(entry);

    public IReadOnlyList<string> Entries => [.. _entries];

    public int Count(string entry) => _entries.Count(e => e == entry);

    public async Task WaitForAsync(Func<IReadOnlyList<string>, bool> condition, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition(Entries))
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("The ledger never got there: " + string.Join(", ", Entries));
            await Task.Delay(20);
        }
    }
}

public sealed record JobPayloadRecord(string Name, int Count, string[] Tags);

[JsonSerializable(typeof(JobPayloadRecord))]
[JsonSerializable(typeof(List<JobPayloadRecord>))]
public sealed partial class QueueTestJsonContext : JsonSerializerContext;

public enum JobColour
{
    Red,
    Green,
    Blue = 7,
}

/// <summary>A queued job that records its message.</summary>
public sealed class RecordJob(string message) : Job, IShouldQueue
{
    public string Message { get; } = message;

    public void Handle(JobLedger ledger) => ledger.Add(Message);
}

/// <summary>A job that runs at once (not IShouldQueue).</summary>
public sealed class InlineJob(string message) : Job
{
    public string Message { get; } = message;

    public void Handle(JobLedger ledger) => ledger.Add("inline:" + Message);
}

/// <summary>Every payload type the generator supports, round-tripped.</summary>
public sealed class EverythingJob : Job, IShouldQueue
{
    public string? Text { get; set; }
    public int Number { get; set; }
    public long Big { get; set; }
    public short Small { get; set; }
    public byte Tiny { get; set; }
    public ulong Huge { get; set; }
    public double Ratio { get; set; }
    public float Single { get; set; }
    public decimal Money { get; set; }
    public bool Flag { get; set; }
    public int? Maybe { get; set; }
    public bool? MaybeFlag { get; set; }
    public Guid Id { get; set; }
    public Guid? MaybeId { get; set; }
    public DateTime When { get; set; }
    public DateTimeOffset At { get; set; }
    public TimeSpan Span { get; set; }
    public char Letter { get; set; }
    public JobColour Colour { get; set; }
    public JobColour? MaybeColour { get; set; }
    public string[]? Tags { get; set; }
    public List<int>? Numbers { get; set; }
    public Dictionary<string, string>? Map { get; set; }
    public JobPayloadRecord? Record { get; set; }
    public List<JobPayloadRecord>? Records { get; set; }

    public static EverythingJob? Last;

    public void Handle() => Last = this;
}

/// <summary>A job that throws until its attempt reaches <see cref="SucceedOn"/>.</summary>
public sealed class FlakyJob(string name, int succeedOn) : Job, IShouldQueue
{
    public string Name { get; } = name;
    public int SucceedOn { get; } = succeedOn;
    public int TriesValue { get; set; } = 3;
    public int[]? BackoffValue { get; set; }

    public override int? Tries => TriesValue;
    public override int[]? Backoff => BackoffValue;

    public void Handle(JobLedger ledger)
    {
        ledger.Add($"{Name}:attempt{Attempts()}");
        if (Attempts() < SucceedOn)
            throw new InvalidOperationException($"{Name} failed on attempt {Attempts()}");
        ledger.Add($"{Name}:done");
    }

    public void Failed(Exception exception, JobLedger ledger) => ledger.Add($"{Name}:failed:{exception.GetType().Name}");
}

/// <summary>A job that releases itself back once, then succeeds.</summary>
public sealed class ReleasingJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public override int? Tries => 5;

    public async Task Handle(JobLedger ledger)
    {
        ledger.Add($"{Name}:attempt{Attempts()}");
        if (Attempts() == 1)
            await ReleaseAsync();
        else
            ledger.Add($"{Name}:done");
    }
}

/// <summary>A job that fails itself on purpose.</summary>
public sealed class ManualFailJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public override int? Tries => 5;

    public async ValueTask HandleAsync(JobLedger ledger)
    {
        ledger.Add($"{Name}:handle");
        await FailAsync("given up");
    }

    public void Failed(Exception? exception, JobLedger ledger) => ledger.Add($"{Name}:failed:{exception?.Message}");
}

/// <summary>A job that waits on its cancellation token, or forever.</summary>
public sealed class SlowJob(string name, int seconds) : Job, IShouldQueue
{
    public string Name { get; } = name;
    public int Seconds { get; } = seconds;
    public int TimeoutValue { get; set; } = 1;
    public bool FailOnTimeoutValue { get; set; }
    public int TriesValue { get; set; } = 1;

    public override int? Timeout => TimeoutValue;
    public override bool FailOnTimeout => FailOnTimeoutValue;
    public override int? Tries => TriesValue;

    public async Task Handle(JobLedger ledger, CancellationToken ct)
    {
        ledger.Add($"{Name}:start{Attempts()}");
        await Task.Delay(TimeSpan.FromSeconds(Seconds), ct);
        ledger.Add($"{Name}:done");
    }

    public void Failed(Exception exception, JobLedger ledger) => ledger.Add($"{Name}:failed:{exception.GetType().Name}");
}

/// <summary>A unique job (ShouldBeUnique) keyed by <see cref="Key"/>.</summary>
public sealed class UniqueRecordJob(string key) : Job, IShouldQueue, IShouldBeUnique
{
    public string Key { get; } = key;

    public override string UniqueId => Key;

    public override int UniqueFor => 60;

    public void Handle(JobLedger ledger) => ledger.Add("unique:" + Key);
}

/// <summary>Unique only until it starts processing.</summary>
public sealed class UniqueUntilProcessingJob(string key) : Job, IShouldQueue, IShouldBeUniqueUntilProcessing
{
    public string Key { get; } = key;

    public override string UniqueId => Key;

    public async Task Handle(JobLedger ledger, IBus bus)
    {
        ledger.Add("until-processing:" + Key);
        // The lock is gone while it runs, so the same job can be queued again.
        ledger.Add("redispatched:" + await bus.Dispatch(new UniqueUntilProcessingJob(Key)));
    }
}

/// <summary>A job behind WithoutOverlapping.</summary>
public sealed class OverlapJob(string key, int milliseconds) : Job, IShouldQueue
{
    public string Key { get; } = key;
    public int Milliseconds { get; } = milliseconds;
    public int ReleaseAfter { get; set; } = 1;

    public override int? Tries => 10;

    public override IEnumerable<IJobMiddleware> Middleware() => [new WithoutOverlapping(Key).ReleaseAfter(ReleaseAfter)];

    public async Task Handle(JobLedger ledger)
    {
        ledger.Add("overlap:start");
        await Task.Delay(Milliseconds);
        ledger.Add("overlap:end");
    }
}

/// <summary>A job that adds itself to its batch's ledger.</summary>
public sealed class BatchedJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;
    public bool Fail { get; set; }

    public async Task Handle(JobLedger ledger)
    {
        if (await BatchCancelledAsync())
        {
            ledger.Add($"{Name}:skipped");
            return;
        }
        if (Fail)
            throw new InvalidOperationException(Name + " failed");
        ledger.Add(Name);
    }
}

/// <summary>A job that adds more jobs to its batch.</summary>
public sealed class AddingBatchJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public async Task Handle(JobLedger ledger, IServiceProvider services)
    {
        ledger.Add(Name);
        var batch = await BatchAsync();
        await batch!.AddAsync([new BatchedJob(Name + ".child")], services);
    }
}

/// <summary>A job that cancels its batch.</summary>
public sealed class CancellingBatchJob : Job, IShouldQueue
{
    public async Task Handle(JobLedger ledger)
    {
        ledger.Add("cancel");
        await (await BatchAsync())!.CancelAsync();
    }
}

/// <summary>A batch or chain callback that records its name and the batch's state.</summary>
public sealed class LedgerCallback(string name) : QueueCallback
{
    public string Name { get; } = name;

    public void Handle(JobLedger ledger, Batch? batch = null, Exception? exception = null)
        => ledger.Add(batch is null
            ? $"{Name}{(exception is null ? string.Empty : ":" + exception.Message)}"
            : $"{Name}:{batch.ProcessedJobs()}/{batch.TotalJobs}:{batch.FailedJobs}{(exception is null ? string.Empty : ":" + exception.Message)}");
}

public sealed class FailingJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public void Handle() => throw new InvalidOperationException(Name + " broke");

    public void Failed(Exception exception, JobLedger ledger) => ledger.Add($"{Name}:failed");
}

/// <summary>A middleware that records around the job.</summary>
public sealed class RecordingMiddleware(string name, JobLedger ledger) : IJobMiddleware
{
    public async ValueTask HandleAsync(Job job, Func<Job, ValueTask> next)
    {
        ledger.Add(name + ":before");
        await next(job);
        ledger.Add(name + ":after");
    }
}

public sealed class MiddlewareJob : Job, IShouldQueue
{
    public static JobLedger? Ledger;

    public override IEnumerable<IJobMiddleware> Middleware() => [new RecordingMiddleware("outer", Ledger!), new RecordingMiddleware("inner", Ledger!)];

    public void Handle(JobLedger ledger) => ledger.Add("middleware-job");
}

/// <summary>A PostgreSQL schema with the queue tables for one test class.</summary>
public sealed class QueueDatabaseFixture : IAsyncLifetime
{
    private PostTestSchema? _schema;
    private NpgsqlDataSource? _dataSource;

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Not initialized.");

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        ConnectionString = new NpgsqlConnectionStringBuilder(_schema.ConnectionString) { Pooling = true }.ConnectionString;
        _dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
        await new DatabaseQueue(new ServiceCollection().BuildServiceProvider(), _dataSource).EnsureTableAsync();
        await new DatabaseFailedJobProvider(_dataSource).EnsureTableAsync();
        await new DatabaseBatchRepository(_dataSource).EnsureTableAsync();
        await new DatabaseStore(_dataSource).EnsureTablesAsync();
    }

    public async Task ResetAsync()
    {
        await using var command = DataSource.CreateCommand("TRUNCATE jobs, failed_jobs, job_batches, cache, cache_locks RESTART IDENTITY");
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
            await _dataSource.DisposeAsync();
        if (_schema is not null)
            await _schema.DisposeAsync();
    }
}

/// <summary>A service provider with the queue, a cache, and the ledger.</summary>
public sealed class QueueHost : IAsyncDisposable
{
    private QueueHost(ServiceProvider services)
    {
        Services = services;
        Scope = services.CreateAsyncScope();
    }

    public ServiceProvider Services { get; }

    public AsyncServiceScope Scope { get; }

    public JobLedger Ledger => Services.GetRequiredService<JobLedger>();

    public IBus Bus => Scope.ServiceProvider.GetRequiredService<IBus>();

    public QueueManager Queue => Services.GetRequiredService<QueueManager>();

    public EventDispatcher Events => Services.GetRequiredService<EventDispatcher>();

    public IFailedJobProvider Failer => Services.GetRequiredService<IFailedJobProvider>();

    public QueueWorker Worker() => new(Services) { ExitOverride = _ => { } };

    public static QueueHost Create(QueueDatabaseFixture? database, Action<QueueOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<JobLedger>();
        collection.AddCache(cache =>
        {
            if (database is null)
                cache.AddArray("array");
            else
                cache.AddDatabase("database", _ => database.DataSource);
            cache.AddArray("array");
        });
        collection.AddQueue(queue =>
        {
            if (database is not null)
            {
                queue.AddDatabase("database", _ => database.DataSource, o => o.RetryAfter = 5);
                queue.UseDatabaseFailedJobs(_ => database.DataSource);
                queue.UseDatabaseBatches(_ => database.DataSource);
            }
            queue.AddSync();
            queue.AddNull();
            configure?.Invoke(queue);
        });
        services?.Invoke(collection);
        return new QueueHost(collection.BuildServiceProvider());
    }

    /// <summary>Works the queue until it is empty.</summary>
    public Task<int> DrainAsync(string connection = "database", string queue = "default", Action<WorkerOptions>? configure = null)
    {
        var options = new WorkerOptions { StopWhenEmpty = true, Sleep = 0, TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob, HandleSignals = false, Memory = 0 };
        // Memory = 0: the test host's heap is every test's, not this worker's.
        configure?.Invoke(options);
        return Worker().DaemonAsync(connection, queue, options);
    }

    public async ValueTask DisposeAsync()
    {
        await Scope.DisposeAsync();
        await Services.DisposeAsync();
    }
}
