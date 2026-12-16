using System.Data.Common;
using LaraNet.Core.Cache;
using LaraNet.Core.Queue;
using LaraNet.Queue.WorkerHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// dotnet LaraNet.Queue.WorkerHost.dll <connection string> setup
// dotnet LaraNet.Queue.WorkerHost.dll <connection string> dispatch <effect|stuck|poison|fatal> <count> [milliseconds]
// dotnet LaraNet.Queue.WorkerHost.dll <connection string> queue:work database --queue=default --timeout=... (LaraNet's queue:work)
// QUEUE_RETRY_AFTER sets the connection's retry_after (seconds, default 3). QUEUE_KILL_AFTER_FAILED_STORE=1 makes
// the process kill itself between storing a failed job and deleting it (store-then-delete order).
var connectionString = args[0];
var command = args[1..];

var services = new ServiceCollection();
services.AddLogging();
var dataSource = NpgsqlDataSource.Create(connectionString);
services.AddSingleton(dataSource);
services.AddSingleton<DbDataSource>(dataSource);
services.AddCache(cache =>
{
    cache.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>());
    cache.Default = "database";
});
services.AddQueue(queue =>
{
    queue.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>(),
        o => o.RetryAfter = int.Parse(Environment.GetEnvironmentVariable("QUEUE_RETRY_AFTER") ?? "3", System.Globalization.CultureInfo.InvariantCulture));
    if (Environment.GetEnvironmentVariable("QUEUE_KILL_AFTER_FAILED_STORE") == "1")
        queue.Failed = static sp => new KillAfterStoreFailer(new DatabaseFailedJobProvider(sp.GetRequiredService<NpgsqlDataSource>()));
});
await using var provider = services.BuildServiceProvider();

switch (command[0])
{
    case "setup":
        await new DatabaseQueue(provider, dataSource).EnsureTableAsync();
        await new DatabaseFailedJobProvider(dataSource).EnsureTableAsync();
        await new DatabaseBatchRepository(dataSource).EnsureTableAsync();
        await new DatabaseStore(dataSource).EnsureTablesAsync();
        await using (var create = dataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS job_runs (id bigserial PRIMARY KEY, key text NOT NULL, pid integer NOT NULL, attempt integer NOT NULL, finished boolean NOT NULL DEFAULT false);
            CREATE TABLE IF NOT EXISTS job_effects (key text PRIMARY KEY, applied integer NOT NULL DEFAULT 1);
            """))
            await create.ExecuteNonQueryAsync();
        Console.WriteLine("ready");
        return 0;
    case "dispatch":
    {
        var kind = command[1];
        var count = int.Parse(command[2], System.Globalization.CultureInfo.InvariantCulture);
        var milliseconds = command.Length > 3 ? int.Parse(command[3], System.Globalization.CultureInfo.InvariantCulture) : 0;
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();
        for (var i = 0; i < count; i++)
        {
            Job job = kind switch
            {
                "effect" => new EffectJob($"effect-{i}", milliseconds),
                "stuck" => new StuckJob($"stuck-{i}"),
                "poison" => new PoisonJob($"poison-{i}"),
                "fatal" => new FatalJob($"fatal-{i}"),
                _ => throw new ArgumentException("Unknown job kind " + kind),
            };
            await bus.Dispatch(job);
        }
        Console.WriteLine("dispatched " + count);
        return 0;
    }
    default:
        return await QueueCommands.RunAsync(provider, command);
}
