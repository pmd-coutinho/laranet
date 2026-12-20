using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Scheduling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.FinalRound.Benchmarks;

internal static class M22BenchFixtures
{
    public static string CreateEnvContent()
    {
        var lines = new List<string>
        {
            "APP_NAME=\"LaraNet Benchmark App\"",
            "APP_ENV=production",
            "APP_DEBUG=false",
            "APP_URL=https://app.example.test",
            "APP_TIMEZONE=UTC",
            "DB_CONNECTION=pgsql",
            "DB_HOST=127.0.0.1",
            "DB_PORT=5432",
            "DB_DATABASE=laranet_app",
            "DB_USERNAME=laranet",
            "CACHE_STORE=redis",
            "REDIS_HOST=127.0.0.1",
            "REDIS_PORT=6379",
            "QUEUE_CONNECTION=database",
            "MAIL_MAILER=smtp",
            "MAIL_HOST=127.0.0.1",
            "MAIL_PORT=19390",
        };
        for (var i = 1; i <= 27; i++)
            lines.Add($"SERVICE_{i:D2}_URL=\"${{APP_URL}}/svc/{i:D2}?app=${{APP_NAME}}\"");
        return string.Join('\n', lines) + "\n";
    }

    public static ConfigTree AppConfigFile() => new()
    {
        ["name"] = Env.Get("APP_NAME", "LaraNet"),
        ["env"] = Env.Get("APP_ENV", "production"),
        ["debug"] = Env.Get("APP_DEBUG", false),
        ["url"] = Env.Get("APP_URL", "http://localhost"),
        ["timezone"] = Env.Get("APP_TIMEZONE", "UTC"),
    };

    public static ConfigTree DatabaseConfigFile() => new()
    {
        ["default"] = Env.Get("DB_CONNECTION", "pgsql"),
        ["connections"] = new ConfigTree
        {
            ["pgsql"] = new ConfigTree
            {
                ["host"] = Env.Get("DB_HOST", "127.0.0.1"),
                ["port"] = Env.Get("DB_PORT", "5432"),
                ["database"] = Env.Get("DB_DATABASE", "laranet"),
                ["username"] = Env.Get("DB_USERNAME", "postgres"),
            }
        }
    };

    public static ConfigTree ServicesConfigFile()
    {
        var tree = new ConfigTree();
        for (var i = 1; i <= 27; i++)
            tree[$"service_{i:D2}"] = new ConfigTree { ["url"] = Env.Get($"SERVICE_{i:D2}_URL", "") };
        return tree;
    }

    public static string CreateEquivalentJson()
    {
        var services = new Dictionary<string, object>();
        for (var i = 1; i <= 27; i++)
            services[$"service_{i:D2}"] = new Dictionary<string, string>
            {
                ["url"] = $"https://app.example.test/svc/{i:D2}?app=LaraNet Benchmark App"
            };
        var root = new Dictionary<string, object>
        {
            ["app"] = new Dictionary<string, object>
            {
                ["name"] = "LaraNet Benchmark App",
                ["env"] = "production",
                ["debug"] = false,
                ["url"] = "https://app.example.test",
                ["timezone"] = "UTC",
            },
            ["database"] = new Dictionary<string, object>
            {
                ["default"] = "pgsql",
                ["connections"] = new Dictionary<string, object>
                {
                    ["pgsql"] = new Dictionary<string, string>
                    {
                        ["host"] = "127.0.0.1",
                        ["port"] = "5432",
                        ["database"] = "laranet_app",
                        ["username"] = "laranet",
                    }
                }
            },
            ["services"] = services,
        };
        return JsonSerializer.Serialize(root);
    }

    public static Application BuildPlain(string basePath)
        => Application.Configure()
            .WithBasePath(basePath)
            .WithRoutes(static r => r.Map(static g => g.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("OK")))))
            .Build();

    public static Application BuildWithDotEnvAndConfig(string basePath, IEnvironmentStore? store = null)
    {
        var builder = Application.Configure()
            .WithBasePath(basePath)
            .WithEnvironmentFile();
        if (store is not null)
            builder = builder.WithEnvironmentStore(store);
        return builder
            .WithConfigFile("app", AppConfigFile)
            .WithConfigFile("database", DatabaseConfigFile)
            .WithConfigFile("services", ServicesConfigFile)
            .WithRoutes(static r => r.Map(static g => g.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("OK")))))
            .Build();
    }

    public static async Task PopulateCacheAsync(string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, ".env"), CreateEnvContent());
        await using var app = BuildWithDotEnvAndConfig(cacheDir, new InMemoryEnvironmentStore());
        var output = ConsoleOutput.Buffered();
        var code = await app.Artisan.RunAsync(["config:cache"], output, TextReader.Null);
        if (code != 0)
            throw new InvalidOperationException("config:cache failed: " + output.Fetch());
    }
}

public class M22ConfigStartupBenchmarks
{
    private string _emptyDir = null!;
    private string _dotenvDir = null!;
    private string _cacheDir = null!;
    private string _jsonDir = null!;
    private ConfigRepository _laraConfig = null!;
    private IConfigurationRoot _msConfig = null!;

    [GlobalSetup]
    public void Setup()
    {
        var root = Path.Combine(Path.GetTempPath(), "laranet-m22-bdn-" + Guid.NewGuid().ToString("N")[..8]);
        _emptyDir = Path.Combine(root, "empty");
        _dotenvDir = Path.Combine(root, "dotenv");
        _cacheDir = Path.Combine(root, "cached");
        _jsonDir = Path.Combine(root, "msjson");
        Directory.CreateDirectory(_emptyDir);
        Directory.CreateDirectory(_dotenvDir);
        Directory.CreateDirectory(_cacheDir);
        Directory.CreateDirectory(_jsonDir);

        File.WriteAllText(Path.Combine(_dotenvDir, ".env"), M22BenchFixtures.CreateEnvContent());
        M22BenchFixtures.PopulateCacheAsync(_cacheDir).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_jsonDir, "appsettings.json"), M22BenchFixtures.CreateEquivalentJson());

        using var laraApp = M22BenchFixtures.BuildWithDotEnvAndConfig(_dotenvDir, new InMemoryEnvironmentStore());
        _laraConfig = laraApp.Services.GetRequiredService<ConfigRepository>();
        _msConfig = new ConfigurationBuilder()
            .SetBasePath(_jsonDir)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        var parent = Path.GetDirectoryName(_emptyDir);
        if (parent is not null && Directory.Exists(parent))
            Directory.Delete(parent, recursive: true);
    }

    [Benchmark(Baseline = true)]
    public string Build_MsConfiguration_JsonAndEnv()
    {
        var cfg = new ConfigurationBuilder()
            .SetBasePath(_jsonDir)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
        return cfg["services:service_27:url"]!;
    }

    [Benchmark]
    public string Build_LaraNet_NoEnvNoConfig()
    {
        using var app = M22BenchFixtures.BuildPlain(_emptyDir);
        return app.Services.GetRequiredService<ConfigRepository>().String("app.env");
    }

    [Benchmark]
    public string Build_LaraNet_DotEnvAndConfig()
    {
        using var app = M22BenchFixtures.BuildWithDotEnvAndConfig(_dotenvDir, new InMemoryEnvironmentStore());
        return app.Services.GetRequiredService<ConfigRepository>().String("services.service_27.url");
    }

    [Benchmark]
    public string Build_LaraNet_ConfigCache()
    {
        using var app = M22BenchFixtures.BuildWithDotEnvAndConfig(_cacheDir, new InMemoryEnvironmentStore());
        return app.Services.GetRequiredService<ConfigRepository>().String("services.service_27.url");
    }

    [Benchmark]
    public string Read_MsConfiguration() => _msConfig["services:service_27:url"]!;

    [Benchmark]
    public string Read_LaraNet_ConfigRepository() => _laraConfig.String("services.service_27.url");
}

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

public class M22SchedulerTickBenchmarks
{
    private static readonly DateTimeOffset IdleTime = new(2026, 12, 20, 14, 17, 0, TimeSpan.Zero); // Sunday 14:17 UTC
    private static readonly DateTimeOffset ActiveTime = new(2026, 12, 20, 14, 0, 0, TimeSpan.Zero); // Sunday 14:00 UTC

    private Application _app10None = null!;
    private Application _app100None = null!;
    private Application _app100TenDue = null!;
    private Application _app10CommandsDue = null!;
    private Schedule _sched10None = null!;
    private Schedule _sched100None = null!;
    private Schedule _sched100TenDue = null!;
    private (int Minute, int Hour, Action Work)[] _handWritten100 = null!;
    private int _counter;

    [GlobalSetup]
    public void Setup()
    {
        _app10None = BuildScheduledApp(10, IdleTime, useCommands: false);
        _app100None = BuildScheduledApp(100, IdleTime, useCommands: false);
        _app100TenDue = BuildScheduledApp(100, ActiveTime, useCommands: false);
        _app10CommandsDue = BuildScheduledApp(10, ActiveTime, useCommands: true);

        _sched10None = _app10None.Services.GetRequiredService<Schedule>();
        _sched100None = _app100None.Services.GetRequiredService<Schedule>();
        _sched100TenDue = _app100TenDue.Services.GetRequiredService<Schedule>();

        _handWritten100 = new (int, int, Action)[100];
        for (var i = 0; i < 100; i++)
        {
            var minute = i < 10 ? 0 : (i % 59) + 1;
            if (minute == 17) minute = 18;
            var hour = i < 10 ? -1 : (i % 24);
            _handWritten100[i] = (minute, hour, () => _counter++);
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _app10None.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _app100None.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _app100TenDue.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _app10CommandsDue.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private Application BuildScheduledApp(int count, DateTimeOffset clockTime, bool useCommands)
    {
        var builder = Application.Configure()
            .WithServices(s => s.AddSingleton<TimeProvider>(new FixedTimeProvider(clockTime)))
            .WithCommand("bench:noop", _ =>
            {
                _counter++;
                return Task.FromResult(0);
            }, "No-op benchmark command")
            .WithSchedule(schedule =>
            {
                for (var i = 0; i < count; i++)
                {
                    var ev = useCommands
                        ? schedule.Command("bench:noop")
                        : schedule.Call(() => { _counter++; }).Name($"task-{i}");
                    if (i < 10)
                        ev.Hourly();
                    else
                    {
                        var min = ((i * 7) % 58) + 1;
                        if (min == 17) min = 18;
                        var hr = i % 24;
                        ev.Cron($"{min} {hr} * * *");
                    }
                }
            });
        return builder.Build();
    }

    [Benchmark(Baseline = true)]
    public int HandWritten_100Tasks_NoneDue()
    {
        var due = 0;
        var m = IdleTime.Minute;
        var h = IdleTime.Hour;
        foreach (var task in _handWritten100)
        {
            if (task.Minute == m && (task.Hour == -1 || task.Hour == h))
            {
                task.Work();
                due++;
            }
        }
        return due;
    }

    [Benchmark]
    public int HandWritten_100Tasks_10Due()
    {
        var due = 0;
        var m = ActiveTime.Minute;
        var h = ActiveTime.Hour;
        foreach (var task in _handWritten100)
        {
            if (task.Minute == m && (task.Hour == -1 || task.Hour == h))
            {
                task.Work();
                due++;
            }
        }
        return due;
    }

    [Benchmark]
    public int DueEvents_10Tasks_NoneDue()
        => _sched10None.DueEvents(_app10None.Services, IdleTime).Count;

    [Benchmark]
    public int DueEvents_100Tasks_NoneDue()
        => _sched100None.DueEvents(_app100None.Services, IdleTime).Count;

    [Benchmark]
    public int DueEvents_100Tasks_10Due()
        => _sched100TenDue.DueEvents(_app100TenDue.Services, ActiveTime).Count;

    [Benchmark]
    public async Task<int> ScheduleRun_10Tasks_NoneDue()
    {
        var output = ConsoleOutput.Buffered();
        return await _app10None.Artisan.RunAsync(["schedule:run", "--whisper"], output, TextReader.Null);
    }

    [Benchmark]
    public async Task<int> ScheduleRun_100Tasks_NoneDue()
    {
        var output = ConsoleOutput.Buffered();
        return await _app100None.Artisan.RunAsync(["schedule:run", "--whisper"], output, TextReader.Null);
    }

    [Benchmark]
    public async Task<int> ScheduleRun_100Tasks_10Due_Callbacks()
    {
        var output = ConsoleOutput.Buffered();
        return await _app100TenDue.Artisan.RunAsync(["schedule:run"], output, TextReader.Null);
    }

    [Benchmark]
    public async Task<int> ScheduleRun_10Tasks_10Due_Commands()
    {
        var output = ConsoleOutput.Buffered();
        return await _app10CommandsDue.Artisan.RunAsync(["schedule:run"], output, TextReader.Null);
    }
}

internal static class M22ColdStartupHarness
{
    public static async Task<int> RunChildAsync(string[] args)
    {
        var mode = args[0];
        var dir = args[1];
        var sw = Stopwatch.StartNew();
        string value;
        switch (mode)
        {
            case "none":
            {
                await using var app = M22BenchFixtures.BuildPlain(dir);
                value = app.Services.GetRequiredService<ConfigRepository>().String("app.env");
                break;
            }
            case "dotenv":
            {
                await using var app = M22BenchFixtures.BuildWithDotEnvAndConfig(dir, new InMemoryEnvironmentStore());
                value = app.Services.GetRequiredService<ConfigRepository>().String("services.service_27.url");
                break;
            }
            case "cache":
            {
                await using var app = M22BenchFixtures.BuildWithDotEnvAndConfig(dir, new InMemoryEnvironmentStore());
                value = app.Services.GetRequiredService<ConfigRepository>().String("services.service_27.url");
                break;
            }
            case "ms-config":
            {
                var cfg = new ConfigurationBuilder()
                    .SetBasePath(dir)
                    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
                    .AddEnvironmentVariables()
                    .Build();
                value = cfg["services:service_27:url"]!;
                break;
            }
            default:
                throw new ArgumentException("Unknown mode: " + mode);
        }
        sw.Stop();
        Console.WriteLine(FormattableString.Invariant($"BUILD_MS={sw.Elapsed.TotalMilliseconds:F3} LEN={value.Length}"));
        return 0;
    }

    public static async Task<int> RunAllAsync(string[] args)
    {
        var rounds = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 12;
        var root = Path.Combine(Path.GetTempPath(), "laranet-m22-cold-" + Guid.NewGuid().ToString("N")[..8]);
        var emptyDir = Path.Combine(root, "empty");
        var dotenvDir = Path.Combine(root, "dotenv");
        var cacheDir = Path.Combine(root, "cached");
        var jsonDir = Path.Combine(root, "msjson");
        Directory.CreateDirectory(emptyDir);
        Directory.CreateDirectory(dotenvDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(jsonDir);
        File.WriteAllText(Path.Combine(dotenvDir, ".env"), M22BenchFixtures.CreateEnvContent());
        await M22BenchFixtures.PopulateCacheAsync(cacheDir);
        File.WriteAllText(Path.Combine(jsonDir, "appsettings.json"), M22BenchFixtures.CreateEquivalentJson());

        var dll = typeof(M22ColdStartupHarness).Assembly.Location;
        var modes = new (string Name, string Dir)[]
        {
            ("ms-config", jsonDir),
            ("none", emptyDir),
            ("dotenv", dotenvDir),
            ("cache", cacheDir),
        };
        var buildMs = modes.ToDictionary(m => m.Name, _ => new List<double>());
        var wallMs = modes.ToDictionary(m => m.Name, _ => new List<double>());

        try
        {
            foreach (var (name, dir) in modes)
                await RunOneAsync(dll, name, dir);

            Console.WriteLine($"# M22 cold process startup ({rounds} interleaved rounds, pinned to current CPU affinity)");
            Console.WriteLine("| Round | Order | Mode | In-process Build (ms) | Full Process Wall (ms) |");
            Console.WriteLine("|---:|---|---|---:|---:|");

            for (var r = 1; r <= rounds; r++)
            {
                var ordered = (r % 2 == 1) ? modes : modes.Reverse().ToArray();
                var orderLabel = (r % 2 == 1) ? "fwd" : "rev";
                foreach (var (name, dir) in ordered)
                {
                    var (build, wall) = await RunOneAsync(dll, name, dir);
                    buildMs[name].Add(build);
                    wallMs[name].Add(wall);
                    Console.WriteLine(FormattableString.Invariant($"| {r} | {orderLabel} | {name} | {build:F3} | {wall:F3} |"));
                }
            }

            Console.WriteLine();
            Console.WriteLine("## Summary (medians and ranges across rounds)");
            Console.WriteLine("| Mode | In-process Build median (min–max) ms | Delta vs `none` | Full Process Wall median (min–max) ms | Delta vs `none` |");
            Console.WriteLine("|---|---:|---:|---:|---:|");
            var baseBuild = Median(buildMs["none"]);
            var baseWall = Median(wallMs["none"]);
            foreach (var (name, _) in modes)
            {
                var bm = Median(buildMs[name]);
                var wm = Median(wallMs[name]);
                Console.WriteLine(FormattableString.Invariant(
                    $"| {name} | {bm:F2} ({buildMs[name].Min():F2}–{buildMs[name].Max():F2}) | {bm - baseBuild:+0.00;-0.00;0.00} ms | {wm:F2} ({wallMs[name].Min():F2}–{wallMs[name].Max():F2}) | {wm - baseWall:+0.00;-0.00;0.00} ms |"));
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        return 0;
    }

    private static async Task<(double BuildMs, double WallMs)> RunOneAsync(string dll, string mode, string dir)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add("--m22-cold-child");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add(dir);

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        sw.Stop();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Child {mode} exited {proc.ExitCode}: {stderr}");
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last(l => l.StartsWith("BUILD_MS=", StringComparison.Ordinal));
        var parts = line.Split(' ');
        var build = double.Parse(parts[0]["BUILD_MS=".Length..], CultureInfo.InvariantCulture);
        return (build, sw.Elapsed.TotalMilliseconds);
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2.0;
    }
}
