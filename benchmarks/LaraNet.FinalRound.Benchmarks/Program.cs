using System.Globalization;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using LaraNet.FinalRound.Benchmarks;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

if (args is ["--m22-cold-child", ..])
    return await M22ColdStartupHarness.RunChildAsync(args[1..]);

if (args is ["--m22-cold-startup", ..])
    return await M22ColdStartupHarness.RunAllAsync(args[1..]);

if (args is ["--m23-server", ..])
    return await M23HttpServer.RunAsync(args[1..]);

if (args is ["--m23-client", ..])
    return await M23HttpClientRunner.RunAsync(args[1..]);

if (args is ["--m24-server", ..])
    return await M24Server.RunAsync(args[1..]);

if (args is ["--m24-http-client", ..])
    return await M24HttpClientBenchmarkRunner.RunAsync(args[1..]);

if (args is ["--m24-http-diag", ..])
    return await M24HttpClientBenchmarkRunner.RunDiagAsync(args[1..]);

if (args is ["--m24-gate-client", ..])
    return await M24GateClientRunner.RunAsync(args[1..]);

if (args is ["--m17-bcrypt-diag", ..])
    return M17BcryptDiag.Run();

var config = DefaultConfig.Instance
    .AddJob(Job.ShortRun
        .WithWarmupCount(3)
        .WithIterationCount(10)
        .WithLaunchCount(1))
    .AddDiagnoser(MemoryDiagnoser.Default);

BenchmarkSwitcher.FromAssembly(typeof(M22ConfigStartupBenchmarks).Assembly).Run(args, config);
return 0;
