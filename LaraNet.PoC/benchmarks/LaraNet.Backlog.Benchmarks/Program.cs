using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

// Harness modes (not BenchmarkDotNet): stampede (M13), queue (M16), hash-php (M17 helpers).
if (args is ["queue", ..])
    return await Backlog.M16.QueueHarness.RunAsync(args[1..]);
if (args is ["stampede", ..])
    return await Stampede.RunAsync(args[1..]);

var config = ManualConfig.Create(DefaultConfig.Instance)
    .AddJob(Job.Default.WithWarmupCount(3).WithIterationCount(10).WithLaunchCount(1))
    .WithOptions(ConfigOptions.JoinSummary);
BenchmarkSwitcher.FromAssembly(typeof(Bench).Assembly).Run(args, config);
return 0;

/// <summary>Shared settings: the services every benchmark uses, from the environment.</summary>
static class Bench
{
    public static string Postgres => Environment.GetEnvironmentVariable("BENCH_PG") ?? "Host=127.0.0.1;Port=5432;Database=laranet_bench_backlog;Pooling=true;Maximum Pool Size=16";
    public static string Redis => Environment.GetEnvironmentVariable("BENCH_REDIS") ?? "127.0.0.1:6379,defaultDatabase=11";
    public static int RedisDatabase => int.Parse(Environment.GetEnvironmentVariable("BENCH_REDIS_DB") ?? "11");
    public const string Prefix = "bench-backlog:";
}
