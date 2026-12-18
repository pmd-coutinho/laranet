using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Maintenance;
using LaraNet.Core.Queue;
using LaraNet.Core.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: what <c>schedule:run</c>, <c>schedule:test</c>, <c>schedule:interrupt</c> and <c>schedule:clear-cache</c> do.</summary>
public sealed class SchedulerRunM22Tests : IDisposable
{
    // Wednesday 2025-01-15 09:30:00 UTC.
    private static readonly DateTimeOffset Now = new(2025, 1, 15, 9, 30, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-schedule-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Down(bool active) : IMaintenanceMode
    {
        public ValueTask ActivateAsync(MaintenanceModeData data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DeactivateAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<bool> ActiveAsync(CancellationToken ct = default) => ValueTask.FromResult(active);
        public ValueTask<MaintenanceModeData?> DataAsync(CancellationToken ct = default) => ValueTask.FromResult<MaintenanceModeData?>(null);
    }

    /// <summary>A clock that moves on by <paramref name="step"/> every time it is read, so the repeat loop ends.</summary>
    private sealed class TickingClock(DateTimeOffset start, TimeSpan step) : TimeProvider
    {
        private readonly Lock _gate = new();
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                var now = _now;
                _now += step;
                return now;
            }
        }
    }

    private ServiceProvider Services(Action<Schedule> define, TimeProvider? clock = null, string environment = "local", bool down = false, IServiceCollection? shared = null)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddSingleton(clock ?? new ManualTimeProvider(Now));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["timezone"] = "UTC", ["env"] = environment } }));
        services.AddSingleton(new ApplicationPaths(_root));
        if (shared is not null)
            foreach (var descriptor in shared)
                services.Add(descriptor);
        else
            services.AddCache();
        if (down)
            services.AddSingleton<IMaintenanceMode>(new Down(true));
        services.AddSingleton(sp =>
        {
            var schedule = new Schedule(sp);
            define(schedule);
            return schedule;
        });
        services.AddSingleton(sp => new Artisan(sp,
        [
            .. ScheduleCommands.All(),
            CommandDescriptor.Parse("greet {name} {--fail}", static _ => new ClosureCommand(static c =>
            {
                c.Line("Hello " + c.Argument("name"));
                return Task.FromResult(c.Flag("fail") ? 3 : 0);
            })),
        ]));
        return services.BuildServiceProvider();
    }

    private static async Task<string> Run(ServiceProvider services, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 100);
        Assert.Equal(0, await services.GetRequiredService<Artisan>().RunAsync(args, output, new StringReader("")));
        return output.Fetch();
    }

    [Fact]
    public async Task Only_due_events_run_and_an_idle_run_says_so()
    {
        var ran = new List<string>();
        await using var services = Services(s =>
        {
            s.Call(() => ran.Add("minute")).EveryMinute();
            s.Call(() => ran.Add("half-hour")).EveryThirtyMinutes();
            s.Call(() => ran.Add("ten")).DailyAt("10:00");
        });
        var output = await Run(services, "schedule:run");
        Assert.Equal(["minute", "half-hour"], ran);
        Assert.Matches(@"^\n(  2025-01-15 09:30:00 Running \[Callback\] \.+ \d+(\.\d+)?ms DONE\n){2}\n$", output);

        await using var idle = Services(s => s.Call(() => ran.Add("never")).DailyAt("10:00"));
        Assert.Equal("\n   INFO  No scheduled commands are ready to run.  \n\n", await Run(idle, "schedule:run"));
        Assert.Equal("", await Run(idle, "schedule:run", "--whisper"));
    }

    [Fact]
    public async Task Commands_and_shell_commands_write_their_output_to_files()
    {
        var log = Path.Combine(_root, "logs", "greet.log");
        var shell = Path.Combine(_root, "shell.log");
        await using var services = Services(s =>
        {
            s.Command("greet", [new("0", "Taylor")]).EveryMinute().SendOutputTo(log);
            s.Exec("echo from-shell; echo to-stderr >&2").EveryMinute().AppendOutputTo(shell);
        });
        var output = await Run(services, "schedule:run");
        Assert.Contains("Running [artisan greet 'Taylor']", output, StringComparison.Ordinal);
        Assert.Contains("⇂ artisan greet 'Taylor' > '" + log + "' 2>&1", output, StringComparison.Ordinal);
        Assert.Contains("Running [echo from-shell; echo to-stderr >&2]", output, StringComparison.Ordinal);
        Assert.Equal("Hello Taylor\n", File.ReadAllText(log));

        await Run(services, "schedule:run");
        Assert.Equal("Hello Taylor\n", File.ReadAllText(log));
        Assert.Equal("from-shell\nto-stderr\nfrom-shell\nto-stderr\n", File.ReadAllText(shell));
    }

    [Fact]
    public async Task Filters_environments_and_maintenance_mode_decide_what_runs()
    {
        var ran = new List<string>();
        void Define(Schedule s)
        {
            s.Call(() => ran.Add("when-true")).EveryMinute().When(true);
            s.Call(() => ran.Add("when-false")).EveryMinute().When(() => false);
            s.Call(() => ran.Add("skip-true")).EveryMinute().Skip(true);
            s.Call(() => ran.Add("between")).EveryMinute().Between("09:00", "10:00");
            s.Call(() => ran.Add("unless-between")).EveryMinute().UnlessBetween("09:00", "10:00");
            s.Call(() => ran.Add("between-overnight")).EveryMinute().Between("22:00", "10:00");
            s.Call(() => ran.Add("production")).EveryMinute().Environments("production");
            s.Call(() => ran.Add("local")).EveryMinute().Environments("staging", "local");
            s.Call(() => ran.Add("maintenance")).EveryMinute().EvenInMaintenanceMode();
        }
        await using (var services = Services(Define))
            await Run(services, "schedule:run");
        Assert.Equal(["when-true", "between", "between-overnight", "local", "maintenance"], ran);

        ran.Clear();
        await using (var services = Services(Define, environment: "production", down: true))
            await Run(services, "schedule:run");
        Assert.Equal(["maintenance"], ran);
    }

    [Fact]
    public async Task Without_overlapping_skips_while_the_lock_is_held_and_releases_it_after()
    {
        var runs = 0;
        ScheduledEvent task = null!;
        await using var services = Services(s => task = s.Call(() => runs++).Name("reports").EveryMinute().WithoutOverlapping());
        var schedule = services.GetRequiredService<Schedule>();
        Assert.Equal("framework" + Path.DirectorySeparatorChar + "schedule-" + Sha1("reports"), task.MutexName());

        Assert.True(await schedule.EventMutex.CreateAsync(task));
        await Run(services, "schedule:run");
        Assert.Equal(0, runs);
        Assert.True(await schedule.EventMutex.ExistsAsync(task));

        Assert.Contains("Deleting mutex for [", await Run(services, "schedule:clear-cache"), StringComparison.Ordinal);
        Assert.False(await schedule.EventMutex.ExistsAsync(task));
        Assert.Contains("No mutex files were found.", await Run(services, "schedule:clear-cache"), StringComparison.Ordinal);

        await Run(services, "schedule:run");
        Assert.Equal(1, runs);
        Assert.False(await schedule.EventMutex.ExistsAsync(task));
    }

    private static string Sha1(string value) => Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    [Fact]
    public async Task Hooks_run_in_order_and_failures_run_the_failure_hooks()
    {
        var calls = new List<string>();
        string? captured = null;
        var log = Path.Combine(_root, "fail.log");
        await using var services = Services(s =>
        {
            s.Call(() => calls.Add("ok")).EveryMinute()
                .Before(() => calls.Add("ok:before")).After(() => calls.Add("ok:after"))
                .OnSuccess(() => calls.Add("ok:success")).OnFailure(() => calls.Add("ok:failure"));
            s.Call(() => throw new InvalidOperationException("boom")).EveryMinute()
                .OnSuccess(() => calls.Add("throws:success")).OnFailure(() => calls.Add("throws:failure"));
            s.Command("greet Abigail --fail").EveryMinute().SendOutputTo(log)
                .OnFailureWithOutput(text => captured = text);
        });
        var output = await Run(services, "schedule:run");
        Assert.Equal(["ok:before", "ok", "ok:after", "ok:success", "throws:failure"], calls);
        Assert.Equal("Hello Abigail\n", captured);
        // Laravel's schedule:run shows DONE for a failed task (its Task component gets a bool); LaraNet shows FAIL.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(output, " FAIL\n"));
    }

    [Fact]
    public async Task Background_tasks_are_awaited_before_the_run_returns()
    {
        var finished = false;
        var after = false;
        var log = Path.Combine(_root, "background.log");
        await using var services = Services(s => s.Exec("sleep 0.3; echo slept").EveryMinute().RunInBackground().SendOutputTo(log)
            .Then(() => after = finished = File.ReadAllText(log) == "slept\n"));
        var output = await Run(services, "schedule:run");
        Assert.Contains("Running [sleep 0.3; echo slept] in background", output, StringComparison.Ordinal);
        // Closures cannot run in the background, as in Laravel.
        await using var closure = Services(static s => s.Call(static () => { }).EveryMinute().RunInBackground());
        Assert.Throws<InvalidOperationException>(() => closure.GetRequiredService<Schedule>());
        Assert.True(finished);
        Assert.True(after);
    }

    [Fact]
    public async Task On_one_server_runs_once_per_minute_across_schedulers_that_share_a_cache()
    {
        var shared = new ServiceCollection();
        shared.AddCache();
        var cache = shared.BuildServiceProvider().GetRequiredService<CacheManager>();
        var sharedServices = new ServiceCollection();
        sharedServices.AddSingleton(cache);

        var runs = 0;
        await using var first = Services(s => s.Call(() => Interlocked.Increment(ref runs)).Name("billing").EveryMinute().OnOneServer(), shared: sharedServices);
        await using var second = Services(s => s.Call(() => Interlocked.Increment(ref runs)).Name("billing").EveryMinute().OnOneServer(), shared: sharedServices);
        await Run(first, "schedule:run");
        var skipped = await Run(second, "schedule:run");
        Assert.Equal(1, runs);
        Assert.Contains("Skipping [billing] because the command already ran on another server.", skipped, StringComparison.Ordinal);

        // The next minute is a new lock: the second scheduler takes it first, and the first one, whose schedule outlives
        // its runs as under schedule:work, asks again instead of reusing the last minute's answer.
        ((ManualTimeProvider)first.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromMinutes(1));
        ((ManualTimeProvider)second.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromMinutes(1));
        await Run(second, "schedule:run");
        Assert.Equal(2, runs);
        Assert.Contains("Skipping [billing]", await Run(first, "schedule:run"), StringComparison.Ordinal);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Sub_minute_tasks_repeat_until_the_minute_ends_or_an_interrupt()
    {
        var runs = 0;
        await using (var services = Services(s => s.Call(() => runs++).EveryTenSeconds(), clock: new TickingClock(Now, TimeSpan.FromSeconds(1))))
            await Run(services, "schedule:run");
        Assert.InRange(runs, 5, 6);

        runs = 0;
        await using (var services = Services(s => s.Call(() => runs++).EveryTenSeconds().Then(() =>
            {
                if (runs == 2)
                    throw new InvalidOperationException("never");
            }), clock: new TickingClock(Now, TimeSpan.FromSeconds(1))))
        {
            var artisan = services.GetRequiredService<Artisan>();
            var schedule = services.GetRequiredService<Schedule>();
            schedule.Events()[0].Before(() =>
            {
                if (runs == 1)
                    artisan.CallAsync("schedule:interrupt").GetAwaiter().GetResult();
            });
            await Run(services, "schedule:run");
        }
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Schedule_test_runs_one_task_by_name_or_choice()
    {
        var ran = new List<string>();
        await using var services = Services(s =>
        {
            s.Command("greet Taylor").DailyAt("23:00").RunInBackground();
            s.Call(() => ran.Add("callback")).Name("cleanup").Hourly();
        });
        var output = await Run(services, "schedule:test", "--name=greet Taylor");
        Assert.Contains("Running [artisan greet Taylor] normally in background", output, StringComparison.Ordinal);
        Assert.Contains("No matching scheduled command found.", await Run(services, "schedule:test", "--name=nope"), StringComparison.Ordinal);

        var chooser = ConsoleOutput.Buffered(width: 100);
        Assert.Equal(0, await services.GetRequiredService<Artisan>().RunAsync(["schedule:test"], chooser, new StringReader("1\n")));
        Assert.Equal(["callback"], ran);
        Assert.Contains("Running [cleanup]", chooser.Fetch(), StringComparison.Ordinal);

        await using var empty = Services(static _ => { });
        Assert.Contains("No scheduled commands have been defined.", await Run(empty, "schedule:test"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schedule_interrupt_sets_the_flag_until_the_end_of_the_minute()
    {
        await using var services = Services(static _ => { });
        Assert.Equal("\n   INFO  Broadcasting schedule interrupt signal.  \n\n", await Run(services, "schedule:interrupt"));
        var cache = services.GetRequiredService<CacheManager>().Store();
        Assert.True(await cache.BooleanAsync(ScheduleCommands.InterruptKey, false));
    }

    [Fact]
    public async Task Jobs_are_dispatched_to_the_queue_or_run_now()
    {
        var shared = new ServiceCollection();
        shared.AddLogging();
        shared.AddSingleton<LaraNet.Tests.Queue.JobLedger>();
        shared.AddQueue(static q =>
        {
            q.AddSync();
            q.AddNull();
            q.Default = "sync";
        });
        ScheduledEvent queued = null!;
        await using var services = Services(s =>
        {
            queued = s.Job(static _ => new LaraNet.Tests.Queue.RecordJob("queued")).EveryMinute();
            s.Job(static _ => new LaraNet.Tests.Queue.InlineJob("inline")).EveryMinute();
            s.Job(static _ => new LaraNet.Tests.Queue.RecordJob("nowhere"), queue: "reports", connection: "null").EveryMinute();
        }, shared: WithCache(shared));
        var output = await Run(services, "schedule:run");
        Assert.Equal(typeof(LaraNet.Tests.Queue.RecordJob).FullName, queued.Description);
        Assert.Contains($"Running [{typeof(LaraNet.Tests.Queue.RecordJob).FullName}]", output, StringComparison.Ordinal);
        Assert.Equal(["queued", "inline:inline"], services.GetRequiredService<LaraNet.Tests.Queue.JobLedger>().Entries);
    }

    private static IServiceCollection WithCache(IServiceCollection services)
    {
        services.AddCache();
        return services;
    }

    [Fact]
    public async Task Schedule_work_runs_a_tick_at_the_start_of_each_minute_until_stopped()
    {
        var runs = 0;
        // Each read moves the clock a second on, so a minute passes in about 60 of the loop's 100 ms waits.
        var clock = new TickingClock(Now.AddSeconds(-1), TimeSpan.FromSeconds(1));
        await using var services = Services(s => s.Call(() => Interlocked.Increment(ref runs)).EveryMinute(), clock: clock);
        using var stop = new CancellationTokenSource();
        var output = ConsoleOutput.Buffered(width: 100);
        var work = services.GetRequiredService<Artisan>().RunAsync(["schedule:work"], output, TextReader.Null, stop.Token);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref runs) < 2 && DateTime.UtcNow < until)
            await Task.Delay(20);
        await stop.CancelAsync();
        Assert.Equal(0, await work);
        Assert.InRange(runs, 2, 3);
        var text = output.Fetch();
        Assert.StartsWith("\n   INFO  Running scheduled tasks.  \n\n", text, StringComparison.Ordinal);
        Assert.Contains("Running [Callback]", text, StringComparison.Ordinal);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Urls)
                Urls.Add(request.Method + " " + request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task Ping_hooks_send_a_get_at_the_right_moments()
    {
        var handler = new RecordingHandler();
        var shared = new ServiceCollection();
        shared.AddSingleton(new HttpClient(handler));
        await using var services = Services(static s =>
        {
            s.Call(static () => { }).EveryMinute()
                .PingBefore("http://ping.test/before").ThenPing("http://ping.test/then")
                .PingOnSuccess("http://ping.test/success").PingOnFailure("http://ping.test/failure")
                .PingBeforeIf(false, "http://ping.test/never").ThenPingIf(true, "http://ping.test/then-if");
            s.Call(static () => throw new InvalidOperationException("boom")).EveryMinute()
                .PingOnSuccessIf(true, "http://ping.test/failed-success").PingOnFailureIf(true, "http://ping.test/failed-failure");
        }, shared: WithCache(shared));
        await Run(services, "schedule:run");
        Assert.Equal(["GET http://ping.test/before", "GET http://ping.test/then", "GET http://ping.test/success", "GET http://ping.test/then-if", "GET http://ping.test/failed-failure"], handler.Urls);
    }
}
