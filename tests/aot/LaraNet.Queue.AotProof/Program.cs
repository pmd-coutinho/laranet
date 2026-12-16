using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json.Serialization;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// M16 AOT proof: jobs dispatched to the database queue on PostgreSQL and run by the worker, with generated payloads
// and no reflection: typed JSON, an enum, a unique job, a chain, a batch with callbacks, a queued listener and a job
// that fails into failed_jobs.
var connectionString = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";
var schema = "laranet_queue_aot_" + Guid.NewGuid().ToString("N");
await using (var admin = new NpgsqlConnection(connectionString))
{
    await admin.OpenAsync();
    await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin);
    await create.ExecuteNonQueryAsync();
}

var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
await using var dataSource = new NpgsqlSlimDataSourceBuilder(scoped).Build();
try
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<Ledger>();
    services.AddSingleton<DbDataSource>(dataSource);
    services.AddCache(cache =>
    {
        cache.AddDatabase("database", static sp => sp.GetRequiredService<DbDataSource>());
        cache.Default = "database";
    });
    services.AddQueue(queue => queue.AddDatabase("database", static sp => sp.GetRequiredService<DbDataSource>()));
    await using var provider = services.BuildServiceProvider();

    await new DatabaseQueue(provider, dataSource).EnsureTableAsync();
    await new DatabaseFailedJobProvider(dataSource).EnsureTableAsync();
    await new DatabaseBatchRepository(dataSource).EnsureTableAsync();
    await new DatabaseStore(dataSource).EnsureTablesAsync();

    var events = provider.GetRequiredService<EventDispatcher>();
    events.Listen(typeof(QueuedOrderListener));
    var ledger = provider.GetRequiredService<Ledger>();

    await using (var scope = provider.CreateAsyncScope())
    {
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();
        Check(await bus.Dispatch(new ShipOrder(new ProofOrder(7, "Ada", ["book", "pen"]), Priority.High)), "dispatch");
        Check(await bus.Dispatch(new UniqueReport("daily")) && !await bus.Dispatch(new UniqueReport("daily")), "unique job");
        await bus.Chain([new Step("one"), new Step("two"), new Step("three")]).Catch(new Note("chain-caught"));
        await bus.Batch([new Step("b1"), new Step("b2")]).Then(new Note("batch-then")).Finally(new Note("batch-finally")).DispatchAsync();
        await bus.Dispatch(new Broken());
        await events.DispatchAsync(new OrderPlaced(42, "queued"), scope.ServiceProvider);
    }

    var worker = new QueueWorker(provider);
    var status = await worker.DaemonAsync("database", "default", new WorkerOptions
    {
        StopWhenEmpty = true,
        Sleep = 0,
        TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob,
        HandleSignals = false,
    });
    Check(status == 0, "worker exit status");

    var entries = ledger.Entries;
    Check(entries.Contains("ship:7:Ada:book,pen:High"), "typed payload round trip: " + string.Join(", ", entries));
    Check(entries.Count(e => e == "report:daily") == 1, "unique job ran once");
    var steps = entries.Where(e => e is "one" or "two" or "three").ToList();
    Check(steps.SequenceEqual(["one", "two", "three"]), "chain order");
    Check(entries.Contains("b1") && entries.Contains("b2") && entries.Contains("batch-then") && entries.Contains("batch-finally"), "batch callbacks");
    Check(entries.Contains("listener:42:queued"), "queued listener");
    Check(entries.Contains("broken-failed"), "failed() called");
    Check((await provider.GetRequiredService<IFailedJobProvider>().AllAsync()).Count == 1, "failed_jobs row");
    Check(await provider.GetRequiredService<QueueManager>().Connection("database").SizeAsync() == 0, "queue drained");
}
finally
{
    await using var admin = new NpgsqlConnection(connectionString);
    await admin.OpenAsync();
    await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
    await drop.ExecuteNonQueryAsync();
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("FAILED: " + string.Join("; ", failures));
    return 1;
}
Console.WriteLine("OK: database queue with generated payloads, unique job, chain, batch, queued listener and failed job");
return 0;

public sealed class Ledger
{
    private readonly ConcurrentQueue<string> _entries = new();

    public void Add(string entry) => _entries.Enqueue(entry);

    public IReadOnlyList<string> Entries => [.. _entries];
}

public enum Priority
{
    Low,
    High,
}

public sealed record ProofOrder(int Id, string Customer, string[] Items);

[JsonSerializable(typeof(ProofOrder))]
public sealed partial class ProofJsonContext : JsonSerializerContext;

public sealed class ShipOrder(ProofOrder order, Priority priority) : Job, IShouldQueue
{
    public ProofOrder Order { get; } = order;

    public Priority Priority { get; } = priority;

    public void Handle(Ledger ledger) => ledger.Add($"ship:{Order.Id}:{Order.Customer}:{string.Join(',', Order.Items)}:{Priority}");
}

public sealed class UniqueReport(string name) : Job, IShouldQueue, IShouldBeUnique
{
    public string Name { get; } = name;

    public override string UniqueId => Name;

    public void Handle(Ledger ledger) => ledger.Add("report:" + Name);
}

public sealed class Step(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public void Handle(Ledger ledger) => ledger.Add(Name);
}

public sealed class Broken : Job, IShouldQueue
{
    public void Handle() => throw new InvalidOperationException("broken on purpose");

    public void Failed(Exception exception, Ledger ledger) => ledger.Add("broken-failed");
}

public sealed class Note(string name) : QueueCallback
{
    public string Name { get; } = name;

    public void Handle(Ledger ledger) => ledger.Add(Name);
}

public sealed class OrderPlaced(int id, string note)
{
    public int Id { get; } = id;

    public string Note { get; } = note;
}

public sealed class QueuedOrderListener(Ledger ledger) : IListener, IShouldQueue
{
    public void Handle(OrderPlaced e) => ledger.Add($"listener:{e.Id}:{e.Note}");
}
