// M22 OnOneServer host. Arguments: <postgres> <redis> <redis|database> <prefix> <minutes> <first minute, unix seconds> <go file>.
// Waits for the go file, then runs schedule:run once for each of the minutes, with the clock set to that minute. Every
// task that runs inserts (task, minute, process id) into schedule_runs.
using System.Globalization;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

var postgres = args[0];
var redisConfiguration = args[1];
var storeName = args[2];
var prefix = args[3];
var minutes = int.Parse(args[4], CultureInfo.InvariantCulture);
var first = DateTimeOffset.FromUnixTimeSeconds(long.Parse(args[5], CultureInfo.InvariantCulture));
var goFile = args[6];

await using var dataSource = NpgsqlDataSource.Create(postgres);
using var redis = storeName == "redis" ? await ConnectionMultiplexer.ConnectAsync(redisConfiguration) : null;
var clock = new SettableClock(first);
var pid = Environment.ProcessId;

async ValueTask<object?> Record(string task)
{
    await using var command = dataSource.CreateCommand("INSERT INTO schedule_runs (task, minute, pid) VALUES ($1, $2, $3)");
    command.Parameters.AddWithValue(task);
    command.Parameters.AddWithValue(clock.GetUtcNow().ToUnixTimeSeconds());
    command.Parameters.AddWithValue(pid);
    await command.ExecuteNonQueryAsync();
    return null;
}

await using var app = Application.Configure()
    .WithBasePath(AppContext.BaseDirectory)
    .WithEnvironmentStore(new InMemoryEnvironmentStore())
    .WithServices(services =>
    {
        services.AddSingleton<TimeProvider>(clock);
        services.AddCache(cache =>
        {
            cache.Prefix = prefix;
            if (redis is not null)
                cache.AddRedis("redis", _ => redis, database: 3);
            else
                cache.AddDatabase("database", _ => dataSource);
            cache.Default = storeName;
        });
    })
    .WithSchedule(schedule =>
    {
        schedule.Call((_, _) => Record("one-server")).Name("m22-one-server").EveryMinute().OnOneServer();
        schedule.Call((_, _) => Record("one-server-no-overlap")).Name("m22-one-server-no-overlap").EveryMinute().OnOneServer().WithoutOverlapping();
        schedule.Call((_, _) => Record("every-server")).Name("m22-every-server").EveryMinute();
    })
    .Build([]);

Console.WriteLine("ready");
while (!File.Exists(goFile))
    await Task.Delay(10);

for (var i = 0; i < minutes; i++)
{
    clock.Now = first.AddMinutes(i);
    var code = await app.RunConsoleAsync(["schedule:run", "--no-interaction"]);
    if (code != 0)
        return code;
}
return 0;

internal sealed class SettableClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}
