using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: schedule groups, pending attributes, <c>UseCache</c>, command classes, <c>AsUser</c> and the scheduler's events.</summary>
public sealed class SchedulerApiM22Tests
{
    private static readonly DateTimeOffset Now = new(2025, 1, 15, 9, 30, 0, TimeSpan.Zero);

    private sealed class RecordingDispatcher : IEventDispatcher
    {
        public List<string> Events { get; } = [];

        public void Dispatch<TEvent>(TEvent @event) where TEvent : class
        {
            var task = @event switch
            {
                ScheduledTaskStarting e => e.Task,
                ScheduledTaskFinished e => e.Task,
                ScheduledTaskFailed e => e.Task,
                ScheduledTaskSkipped e => e.Task,
                _ => null,
            };
            Events.Add(typeof(TEvent).Name + ":" + task?.Description);
        }

        public bool HasListeners<TEvent>() where TEvent : class => true;
    }

    private static ServiceProvider Services(Action<Schedule> define, Action<IServiceCollection>? extra = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new ManualTimeProvider(Now));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["timezone"] = "UTC", ["env"] = "production" } }));
        services.AddCache(static c =>
        {
            c.AddArray("array");
            c.AddArray("second");
        });
        services.AddSingleton<GreetingFormatterM22>();
        extra?.Invoke(services);
        services.AddSingleton(sp =>
        {
            var schedule = new Schedule(sp);
            define(schedule);
            return schedule;
        });
        services.AddSingleton(sp => new Artisan(sp, [.. ScheduleCommands.All(), .. CommandRegistry.All]));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Groups_and_pending_attributes_apply_to_the_events_they_cover()
    {
        using var services = Services(static s =>
        {
            s.Group(static e => e.Daily().Environments("production"), static g =>
            {
                g.Call(static () => { }).Name("in-group");
                g.Call(static () => { }).Name("in-group-hourly").Hourly();
            });
            s.WithAttributes(static e => e.EveryFiveMinutes()).Call(static () => { }).Name("pending");
            s.Call(static () => { }).Name("plain");
        });
        var events = services.GetRequiredService<Schedule>().Events().ToDictionary(static e => e.Description!);
        Assert.Equal("0 0 * * *", events["in-group"].Expression);
        Assert.Equal(["production"], events["in-group"].EnvironmentNames);
        // The chain runs after the group: hourly() only sets the minute, so daily()'s hour stays, as in Laravel.
        Assert.Equal("0 0 * * *", events["in-group-hourly"].Expression);
        Assert.Equal("*/5 * * * *", events["pending"].Expression);
        Assert.Equal("* * * * *", events["plain"].Expression);
        Assert.Empty(events["plain"].EnvironmentNames);
    }

    [Fact]
    public async Task Use_cache_moves_the_locks_to_another_store()
    {
        ScheduledEvent task = null!;
        using var services = Services(s => task = s.UseCache("second").Call(static () => { }).Name("locked").WithoutOverlapping());
        var schedule = services.GetRequiredService<Schedule>();
        var cache = services.GetRequiredService<CacheManager>();
        Assert.True(await schedule.EventMutex.CreateAsync(task));
        Assert.True(await new CacheEventMutex(cache) { Store = "second" }.ExistsAsync(task));
        Assert.False(await new CacheEventMutex(cache).ExistsAsync(task));
    }

    [Fact]
    public void A_command_class_is_scheduled_by_its_name_and_description()
    {
        using var services = Services(static s => s.Command<GreetCommandM22>([new("0", "Taylor")]).Daily());
        var scheduled = Assert.Single(services.GetRequiredService<Schedule>().Events());
        Assert.Equal("artisan m22:greet 'Taylor'", scheduled.Command);
        Assert.Equal("Greet someone", scheduled.Description);
    }

    [Fact]
    public void As_user_runs_the_shell_command_through_sudo()
    {
        using var services = Services(static s => s.Exec("whoami").AsUser("deploy"));
        var scheduled = Assert.Single(services.GetRequiredService<Schedule>().Events());
        Assert.Equal("sudo -u deploy -- sh -c 'whoami > '/dev/null' 2>&1'", scheduled.BuildCommand());
    }

    [Fact]
    public async Task Schedule_run_dispatches_the_task_events()
    {
        var dispatcher = new RecordingDispatcher();
        using var services = Services(static s =>
        {
            s.Call(static () => { }).Name("ok");
            s.Call(static () => { }).Name("skipped").When(false);
            s.Call(static () => throw new InvalidOperationException("boom")).Name("fails");
        }, s => s.AddSingleton<IEventDispatcher>(dispatcher));
        Assert.Equal(0, await services.GetRequiredService<Artisan>().RunAsync(["schedule:run"], ConsoleOutput.Buffered(), TextReader.Null));
        Assert.Equal(
            ["ScheduledTaskStarting:ok", "ScheduledTaskFinished:ok", "ScheduledTaskSkipped:skipped", "ScheduledTaskStarting:fails", "ScheduledTaskFailed:fails"],
            dispatcher.Events);
    }
}
