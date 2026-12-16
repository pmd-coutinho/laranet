using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Hangfire;
using Hangfire.PostgreSql;
using LaraNet.Core.Queue;
using LaraNet.Queue.Redis;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

namespace Backlog.M16;

/// <summary>
/// M16: the cost of a dispatch on the request path, with no worker running: LaraNet's <c>IBus.Dispatch</c> on the
/// database (one INSERT), redis (one Lua push) and sync (runs the empty job inline) connections, against Hangfire's
/// <c>BackgroundJobClient.Enqueue</c> on the same PostgreSQL. One scope (one request) serves every call, as the IBus
/// of a request does.
/// </summary>
[MemoryDiagnoser]
public class DispatchBenchmarks
{
    private ServiceProvider _provider = null!;
    private AsyncServiceScope _scope;
    private IBus _bus = null!;
    private BackgroundJobClient _hangfire = null!;

    [GlobalSetup]
    public void Setup()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var dataSource = NpgsqlDataSource.Create(Bench.Postgres);
        services.AddSingleton(dataSource);
        var mux = ConnectionMultiplexer.Connect(Bench.Redis);
        services.AddSingleton<IConnectionMultiplexer>(mux);
        services.AddQueue(queue =>
        {
            queue.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>(), o => o.Table = "bench_dispatch_jobs");
            queue.AddRedis("redis", static sp => sp.GetRequiredService<IConnectionMultiplexer>(), o => { o.Database = Bench.RedisDatabase; o.Prefix = Bench.Prefix + "dispatch:"; });
            queue.AddSync();
            queue.UseInMemoryFailedJobs();
            queue.UseInMemoryBatches();
        });
        _provider = services.BuildServiceProvider();
        new DatabaseQueue(_provider, dataSource, new DatabaseQueueOptions { Table = "bench_dispatch_jobs" }).EnsureTableAsync().GetAwaiter().GetResult();
        _scope = _provider.CreateAsyncScope();
        _bus = _scope.ServiceProvider.GetRequiredService<IBus>();

        var storage = GlobalConfiguration.Configuration.UsePostgreSqlStorage(c => c.UseNpgsqlConnection(Bench.Postgres), new PostgreSqlStorageOptions
        {
            SchemaName = "hangfire_dispatch",
            PrepareSchemaIfNecessary = true,
        }).Entry;
        GlobalConfiguration.Configuration.UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings();
        _hangfire = new BackgroundJobClient(storage);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        using var conn = new NpgsqlConnection(Bench.Postgres);
        conn.Open();
        using var drop = new NpgsqlCommand("DROP TABLE IF EXISTS bench_dispatch_jobs; DROP SCHEMA IF EXISTS hangfire_dispatch CASCADE;", conn);
        drop.ExecuteNonQuery();
        var mux = _provider.GetRequiredService<IConnectionMultiplexer>();
        foreach (var key in mux.GetServer(mux.GetEndPoints()[0]).Keys(Bench.RedisDatabase, Bench.Prefix + "dispatch:*"))
            mux.GetDatabase(Bench.RedisDatabase).KeyDelete(key);
        _provider.Dispose();
    }

    [Benchmark] public async Task LaraNetDatabase() => await _bus.Dispatch(new BenchJob(Stopwatch.GetTimestamp())).OnConnection("database");

    [Benchmark] public async Task LaraNetRedis() => await _bus.Dispatch(new BenchJob(Stopwatch.GetTimestamp())).OnConnection("redis");

    [Benchmark] public async Task LaraNetSync() => await _bus.Dispatch(new BenchJob(Stopwatch.GetTimestamp())).OnConnection("sync");

    [Benchmark(Baseline = true)]
    public string HangfirePostgres()
    {
        var at = Stopwatch.GetTimestamp();
        return _hangfire.Enqueue(() => HangfireJobs.Run(at));
    }
}
