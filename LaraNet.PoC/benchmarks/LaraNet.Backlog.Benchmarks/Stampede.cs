using Community.Microsoft.Extensions.Caching.PostgreSql;
using System.Diagnostics;
using Backlog.M13;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

/// <summary>
/// M13 stampede check: for each store, N "nodes" (separate service providers, so separate caches and single-flight
/// tables, as separate processes would have) share the store; C callers per node call <c>remember</c> on one missing
/// key at the same moment; the factory takes 50 ms. Counts the factory runs per trial (the target: at most one per
/// node) and the time until every caller has the value. HybridCache on the same IDistributedCache for reference.
/// Usage: stampede [trials] [callers per node]
/// </summary>
static class Stampede
{
    public static async Task<int> RunAsync(string[] args)
    {
        var trials = args.Length > 0 ? int.Parse(args[0]) : 20;
        var callers = args.Length > 1 ? int.Parse(args[1]) : 64;
        var mux = await ConnectionMultiplexer.ConnectAsync(Bench.Redis);
        var dataSource = NpgsqlDataSource.Create(Bench.Postgres);
        await new DatabaseStore(dataSource).EnsureTablesAsync();
        Console.WriteLine($"# stampede | trials {trials} | callers per node {callers} | factory 50 ms | {DateTimeOffset.UtcNow:O}");
        Console.WriteLine("| Store | Implementation | Nodes | Callers | Factory runs per trial (min/median/max) | Trials over 1 per node | Time to all values, median (ms) |");
        Console.WriteLine("|---|---|---:|---:|---|---:|---:|");
        foreach (var (store, nodes) in new[] { ("array", 1), ("file", 2), ("database", 2), ("redis", 2) })
        {
            await RunOneAsync(store, nodes, "LaraNet remember", trials, callers, mux, dataSource, hybrid: false);
            if (store is "array" or "database" or "redis")
                await RunOneAsync(store, nodes, "HybridCache GetOrCreate", trials, callers, mux, dataSource, hybrid: true);
        }
        return 0;
    }

    private static async Task RunOneAsync(string store, int nodes, string label, int trials, int callers, IConnectionMultiplexer mux, NpgsqlDataSource dataSource, bool hybrid)
    {
        var providers = Enumerable.Range(0, nodes).Select(_ => Build(store, mux, dataSource, hybrid)).ToArray();
        var runs = new List<int>();
        var times = new List<double>();
        for (var t = 0; t < trials; t++)
        {
            var key = $"{Bench.Prefix}stampede:{store}:{Guid.NewGuid():N}";
            var count = 0;
            using var gate = new ManualResetEventSlim(false);
            var tasks = new List<Task<BenchPost>>();
            foreach (var sp in providers)
            {
                var repo = hybrid ? null : sp.GetRequiredService<CacheManager>().Store(store);
                var hc = hybrid ? sp.GetRequiredService<HybridCache>() : null;
                for (var c = 0; c < callers; c++)
                {
                    tasks.Add(Task.Run(async () =>
                    {
                        gate.Wait();
                        async ValueTask<BenchPost> Factory(CancellationToken ct)
                        {
                            Interlocked.Increment(ref count);
                            await Task.Delay(50, ct);
                            return new BenchPost(1, "stampede", "Stampede", "Ada");
                        }
                        return hc is not null
                            ? await hc.GetOrCreateAsync(key, Factory)
                            : await repo!.RememberAsync(key, 60, Factory);
                    }));
                }
            }
            await Task.Delay(50);
            var watch = Stopwatch.StartNew();
            gate.Set();
            var values = await Task.WhenAll(tasks);
            times.Add(watch.Elapsed.TotalMilliseconds);
            if (values.Any(static v => v.Slug != "stampede"))
                throw new InvalidOperationException("wrong value");
            runs.Add(count);
        }
        runs.Sort();
        times.Sort();
        Console.WriteLine($"| {store} | {label} | {nodes} | {callers * nodes} | {runs[0]}/{runs[runs.Count / 2]}/{runs[^1]} | {runs.Count(r => r > nodes)} | {times[times.Count / 2]:F1} |");
        foreach (var sp in providers)
            await sp.DisposeAsync();
    }

    private static ServiceProvider Build(string store, IConnectionMultiplexer mux, NpgsqlDataSource dataSource, bool hybrid)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(mux);
        services.AddSingleton(dataSource);
        services.AddCache(cache =>
        {
            cache.Prefix = "";
            cache.AddJsonContext(BenchCacheJson.Default);
            cache.AddArray();
            cache.AddFile("file", Path.Combine(Path.GetTempPath(), "laranet-bench-backlog-stampede"));
            cache.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>());
            cache.AddRedis("redis", database: Bench.RedisDatabase);
        });
        if (hybrid)
        {
            switch (store)
            {
                case "array": services.AddDistributedMemoryCache(); break;
                case "redis":
                    services.AddStackExchangeRedisCache(o =>
                    {
                        o.ConnectionMultiplexerFactory = () => Task.FromResult(mux);
                        o.InstanceName = Bench.Prefix + "dc:";
                    });
                    break;
                case "database":
                    services.AddDistributedPostgreSqlCache(o =>
                    {
                        o.ConnectionString = Bench.Postgres;
                        o.SchemaName = "public";
                        o.TableName = "bench_distributed_cache";
                        o.CreateInfrastructure = true;
                    });
                    break;
            }
            services.AddHybridCache().AddSerializer<BenchPost, StjHybridSerializer>();
        }
        return services.BuildServiceProvider();
    }
}
