using System.Diagnostics;
using System.Globalization;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Maintenance;
using LaraNet.Core.Scheduling;
using LaraNet.Testing;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>
/// M22 review: a regression test for each finding that the pre-review code got wrong. Each uses only APIs that code
/// already had, so each fails on it. The new APIs the fixes added are tested in <see cref="ReviewAdditionsM22Tests"/>.
/// </summary>
public sealed class ReviewRegressionM22Tests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2025, 1, 15, 9, 30, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-review-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ServiceProvider Services(Action<Schedule> define, Action<CacheOptions>? cache = null, string timezone = "UTC", TimeProvider? clock = null)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddSingleton(clock ?? new ManualTimeProvider(Now));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["timezone"] = timezone, ["env"] = "local" } }));
        services.AddSingleton(new ApplicationPaths(_root));
        services.AddCache(cache);
        services.AddSingleton(sp =>
        {
            var schedule = new Schedule(sp);
            define(schedule);
            return schedule;
        });
        services.AddSingleton(sp => new Artisan(sp,
        [
            .. ScheduleCommands.All(),
            CommandDescriptor.Parse("greet {name}", static _ => new ClosureCommand(static c =>
            {
                c.Line("Hello [" + c.Argument("name") + "]");
                return Task.FromResult(0);
            })),
        ]));
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<Schedule>(); // Defines the events, so the tests can hold one.
        return provider;
    }

    private static async Task<(int Code, string Output)> Run(ServiceProvider services, CancellationToken ct, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await services.GetRequiredService<Artisan>().RunAsync(args, output, new StringReader(""), ct);
        return (code, output.Fetch());
    }

    // ----- M1 -----

    [Fact]
    public async Task Schedule_run_does_not_run_when_the_startup_checks_fail()
    {
        var ran = false;
        await using var app = Application.Configure().WithBasePath(_root)
            .WithRoutes(static routes => routes.Map(static r => r.Middleware<M62UnregisteredMiddleware>().Group(static g => g.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home"))))))
            .WithSchedule(s => s.Call(() => ran = true).Name("billing").EveryMinute())
            .Build(["schedule:run"]);
        Assert.NotEmpty(app.ValidationErrors);

        // As the server does, and as queue:work did before M22: the errors go to standard error and nothing runs.
        Assert.Equal(1, await app.RunConsoleAsync(["schedule:run"]));
        Assert.False(ran);
    }

    // ----- M2 -----

    [Fact]
    public async Task An_OperationCanceledException_from_a_task_fails_that_task_alone()
    {
        var ran = new List<string>();
        await using var services = Services(s =>
        {
            // An HttpClient timeout throws TaskCanceledException while the run itself is not cancelled.
            s.Call(() => { ran.Add("first"); throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."); }).Name("times-out").EveryMinute();
            s.Call(() => ran.Add("second")).Name("second").EveryMinute();
        });
        var (code, output) = await Run(services, default, "schedule:run");
        Assert.Equal(0, code);
        Assert.Equal(["first", "second"], ran);
        Assert.Contains("Running [times-out]", output, StringComparison.Ordinal);
        Assert.Matches(@"Running \[times-out\] \.+ \d+(\.\d+)?ms FAIL", output);
    }

    // ----- M3 -----

    [Theory]
    [InlineData("array")]
    [InlineData("database")]
    public async Task A_cancelled_run_releases_its_overlap_lock(string store)
    {
        await using var schema = store == "database" ? await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString) : null;
        await using var dataSource = schema is null ? null : NpgsqlDataSource.Create(schema.ConnectionString);
        if (dataSource is not null)
            await new DatabaseStore(dataSource).EnsureTablesAsync();
        using var cancel = new CancellationTokenSource();
        ScheduledEvent task = null!;
        await using var services = Services(
            s => task = s.Call(async (_, ct) =>
            {
                // Ctrl+C or a deploy's SIGTERM arrives while the task runs.
                await cancel.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return null;
            }).Name("long-report").EveryMinute().WithoutOverlapping(),
            cache =>
            {
                if (dataSource is not null)
                    cache.AddDatabase("database", _ => dataSource);
                else
                    cache.AddArray("array");
                cache.Default = store;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(services, cancel.Token, "schedule:run"));
        Assert.False(await services.GetRequiredService<Schedule>().EventMutex.ExistsAsync(task));
    }

    // ----- m2 -----

    [Fact]
    public async Task A_cancelled_shell_task_stops_its_processes()
    {
        var pids = Path.Combine(_root, "pids");
        await using var services = Services(s => s.Exec($"sleep 30 & echo $$ $! > '{pids}'; wait").EveryMinute());
        using var cancel = new CancellationTokenSource();
        var run = Run(services, cancel.Token, "schedule:run");
        var started = Stopwatch.StartNew();
        while (!File.Exists(pids) || File.ReadAllText(pids).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2)
        {
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), "the shell task never started");
            await Task.Delay(20);
        }
        var processes = File.ReadAllText(pids).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static p => int.Parse(p, CultureInfo.InvariantCulture)).ToList();
        try
        {
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            foreach (var pid in processes)
                Assert.False(IsRunning(pid), $"process {pid} still runs after the cancelled run");
        }
        finally
        {
            // Only the processes this test started.
            foreach (var pid in processes)
            {
                try
                {
                    Process.GetProcessById(pid).Kill();
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
        }
    }

    // A process that exited is gone, or a zombie until its parent reaps it.
    private static bool IsRunning(int pid)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            var stat = $"/proc/{pid}/stat";
            if (!File.Exists(stat))
                return false;
            string text;
            try
            {
                text = File.ReadAllText(stat);
            }
            catch (IOException)
            {
                return false;
            }
            if (text[(text.LastIndexOf(')') + 2)..].StartsWith('Z'))
                return false;
            Thread.Sleep(20);
        }
        return true;
    }

    // ----- m3 -----

    [Fact]
    public async Task A_run_skipped_by_the_overlap_lock_has_no_exit_code()
    {
        var fail = true;
        ScheduledEvent task = null!;
        await using var services = Services(s => task = s.Call((_, _) => ValueTask.FromResult<object?>(fail ? false : null)).Name("flaky").EveryMinute().WithoutOverlapping());
        await task.RunAsync(services);
        Assert.Equal(1, task.ExitCode);

        // Another server's run holds the lock: this run is skipped and must not report the last run's failure.
        fail = false;
        await services.GetRequiredService<Schedule>().EventMutex.CreateAsync(task);
        await task.RunAsync(services);
        Assert.Null(task.ExitCode);
    }

    [Fact]
    public async Task A_background_run_has_no_exit_code_until_it_finishes()
    {
        var gate = Path.Combine(_root, "gate");
        ScheduledEvent task = null!;
        await using var services = Services(s => task = s.Exec($"while [ ! -f '{gate}' ]; do sleep 0.02; done").EveryMinute().RunInBackground());
        await task.RunAsync(services);
        Assert.Null(task.ExitCode);
        await File.WriteAllTextAsync(gate, "go");
        await services.GetRequiredService<Schedule>().WaitForBackgroundAsync();
        Assert.Equal(0, task.ExitCode);
    }

    // ----- m4 -----

    [Fact]
    public async Task Overlapping_runs_of_one_event_each_see_their_own_exit_code()
    {
        // schedule:work can run one event in two ticks at once. The first run fails and waits in its first after hook;
        // the second succeeds meanwhile. Each run's OnSuccess/OnFailure must see its own exit code.
        var runs = 0;
        var hooks = 0;
        var firstHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successes = 0;
        var failures = 0;
        ScheduledEvent task = null!;
        await using var services = Services(s => task = s.Call((_, _) => ValueTask.FromResult<object?>(Interlocked.Increment(ref runs) == 1 ? false : null))
            .Name("report").EveryMinute()
            .Then(async (_, _) =>
            {
                if (Interlocked.Increment(ref hooks) == 1)
                {
                    firstHook.SetResult();
                    await release.Task;
                }
            })
            .OnSuccess(() => Interlocked.Increment(ref successes))
            .OnFailure(() => Interlocked.Increment(ref failures)));

        var first = task.RunAsync(services);
        await firstHook.Task;
        await task.RunAsync(services);
        release.SetResult();
        await first;
        Assert.Equal(1, successes);
        Assert.Equal(1, failures);
    }

    // ----- m1 -----

    [Fact]
    public async Task A_quoted_parameter_reaches_the_command_as_written()
    {
        var log = Path.Combine(_root, "greet.log");
        await using var services = Services(s => s.Command("greet", [new("0", "it's \"quoted\" $HOME")]).EveryMinute().SendOutputTo(log));
        await Run(services, default, "schedule:run");
        Assert.Equal("Hello [it's \"quoted\" $HOME]\n", File.ReadAllText(log));
    }

    // ----- m10 -----

    [Fact]
    public void Last_day_of_month_is_the_application_time_zones_month()
    {
        // 2025-01-31 12:00 UTC is already 1 February in Auckland, whose February has 28 days.
        using var services = Services(_ => { }, timezone: "Pacific/Auckland", clock: new ManualTimeProvider(new DateTimeOffset(2025, 1, 31, 12, 0, 0, TimeSpan.Zero)));
        var schedule = services.GetRequiredService<Schedule>();
        Assert.Equal("0 0 28 * *", schedule.Call(static () => { }).LastDayOfMonth().Expression);
    }

    // ----- M4 -----

    [Fact]
    public async Task Down_takes_an_application_down_without_further_setup()
    {
        await using var test = TestApplication.Create(Application.Configure().WithBasePath(_root)
            .WithEnvironmentStore(new InMemoryEnvironmentStore([KeyValuePair.Create("APP_ENV", "local")]))
            .WithRoutes(static routes => routes.Map(static r => r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home"))))));
        Assert.Equal(200, (await test.GetAsync("/")).StatusCode);
        Assert.Equal(0, await test.Application.Artisan.CallAsync("down"));
        Assert.Equal(503, (await test.GetAsync("/")).StatusCode);
        Assert.Equal(0, await test.Application.Artisan.CallAsync("up"));
        Assert.Equal(200, (await test.GetAsync("/")).StatusCode);
    }

    // ----- m6 -----

    [Fact]
    public async Task A_protocol_relative_redirect_is_refused()
    {
        await using var test = TestApplication.Create(Application.Configure().WithBasePath(_root)
            .WithEnvironmentStore(new InMemoryEnvironmentStore([KeyValuePair.Create("APP_ENV", "local")]))
            .WithMaintenanceMode()
            .WithRoutes(static routes => routes.Map(static r => r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home"))))));
        Assert.Equal(1, await test.Application.Artisan.CallAsync("down", [new("--redirect", "/\\evil.example")]));
        Assert.Contains("The redirect must be a path on this application", test.Application.Artisan.Output(), StringComparison.Ordinal);

        // A down file written elsewhere (an older version, by hand) is not followed off the site either.
        await test.Application.Services.GetRequiredService<IMaintenanceMode>().ActivateAsync(new MaintenanceModeData { Redirect = "/\\evil.example" });
        var response = await test.GetAsync("/elsewhere");
        Assert.Equal("/", response.Location);
    }

    // ----- M5 -----

    [Fact]
    public async Task A_docker_compose_env_file_does_not_stop_an_existing_application()
    {
        File.WriteAllText(Path.Combine(_root, ".env"), "COMPOSE_PROJECT_NAME=shop\nGREETING=hello world\n");
        var store = new InMemoryEnvironmentStore();
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(store)
            .WithRoutes(static routes => routes.Map(static r => r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home")))))
            .Build();
        Assert.Null(store.Get("COMPOSE_PROJECT_NAME"));
    }

    // ----- m9 -----

    [Fact]
    public async Task The_key_check_uses_the_applications_environment()
    {
        // APP_ENV=production from the application's environment (.env, --env, the store), not only the process: the
        // key check must see production, as the console does, and refuse to start without APP_KEY.
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_KEY")), "APP_KEY is set in the test process");
        var builder = Application.Configure().WithBasePath(_root)
            .WithEnvironmentStore(new InMemoryEnvironmentStore([KeyValuePair.Create("APP_ENV", "production")]))
            .WithServices(static s => s.AddAppKey());
        var error = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("No application encryption key has been specified", error.Message, StringComparison.Ordinal);

        // The console keeps the error for its commands to report, and names the same environment.
        await using var console = builder.Build(["about"]);
        Assert.True(console.Environment.IsProduction());
        Assert.Contains(console.ValidationErrors, static e => e.Contains("APP_KEY", StringComparison.Ordinal));
    }

    // ----- m5 -----

    [Fact]
    public async Task Route_list_very_verbose_reports_failed_checks_as_the_routes_flag_does()
    {
        await using var app = Application.Configure().WithBasePath(_root)
            .WithRoutes(static routes => routes.Map(static r => r.Middleware<M62UnregisteredMiddleware>().Group(static g => g.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home"))))))
            .Build(["route:list"]);
        Assert.NotEmpty(app.ValidationErrors);
        var expected = new StringWriter();
        var expectedErrors = new StringWriter();
        Assert.Equal(1, app.WriteRoutes(expected, expectedErrors));

        var output = ConsoleOutput.Buffered(width: 120);
        var errors = ConsoleOutput.Buffered(width: 120);
        output.ErrorOutput = errors;
        Assert.Equal(1, await app.Artisan.RunAsync(["route:list", "-vv"], output, TextReader.Null));
        Assert.Equal(expected.ToString(), output.Fetch());
        Assert.Equal(expectedErrors.ToString(), errors.Fetch());
    }

    // ----- N1 -----

    [Fact]
    public void A_repeated_identical_option_is_one_option()
    {
        var signature = SignatureParser.Parse("cmd {--a : first} {--b} {--a : second}");
        Assert.Equal(["a", "b"], signature.Options.Select(static o => o.Name));
        Assert.Equal("second", signature.Options[0].Description);
        Assert.Equal("An option named \"a\" already exists.", Assert.Throws<SignatureException>(() => SignatureParser.Parse("cmd {--a} {--a=}")).Message);
    }

    // ----- N5 -----

    [Fact]
    public async Task Make_policy_refuses_a_model_that_is_not_a_type_name()
    {
        File.WriteAllText(Path.Combine(_root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(new InMemoryEnvironmentStore()).Build([]);
        var output = ConsoleOutput.Buffered(width: 120);
        Assert.Equal(1, await app.Artisan.RunAsync(["make:policy", "PostPolicy", "--model=Post; System.Environment.Exit(1)"], output, TextReader.Null));
        Assert.Contains("is not a valid C# type name", output.Fetch(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "App", "Policies", "PostPolicy.cs")));

        Assert.Equal(0, await app.Artisan.RunAsync(["make:policy", "PostPolicy", "--model=App.Models.Post"], ConsoleOutput.Buffered(), TextReader.Null));
        Assert.Contains("PolicyResult Authorize(User user, App.Models.Post post, string ability)", File.ReadAllText(Path.Combine(_root, "App", "Policies", "PostPolicy.cs")), StringComparison.Ordinal);
    }
}

/// <summary>M22 review, m5: <c>--routes</c> writes its deprecation notice on standard error (captured, so nothing else runs meanwhile).</summary>
[Collection(ConsoleStreamsCollection.Name)]
public sealed class RoutesFlagDeprecationM22Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-routes-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task The_routes_flag_says_it_is_deprecated_and_prints_what_route_list_very_verbose_prints()
    {
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(new InMemoryEnvironmentStore())
            .WithRoutes(static routes => routes.Map(static r => r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home")))))
            .Build(["--routes"]);
        var expected = new StringWriter();
        Assert.Equal(0, app.WriteRoutes(expected));

        var (stdout, stderr) = (System.Console.Out, System.Console.Error);
        var output = new StringWriter();
        var errors = new StringWriter();
        try
        {
            System.Console.SetOut(output);
            System.Console.SetError(errors);
            await app.RunAsync(["--routes"]);
        }
        finally
        {
            System.Console.SetOut(stdout);
            System.Console.SetError(stderr);
        }
        Assert.Equal(expected.ToString(), output.ToString());
        Assert.Equal("The --routes flag is deprecated; use route:list -vv." + Environment.NewLine, errors.ToString());
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleStreamsCollection
{
    public const string Name = "ConsoleStreams";
}
