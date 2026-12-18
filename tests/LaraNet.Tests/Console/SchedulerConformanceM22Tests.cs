using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: the scheduler's frequency helpers, mutex names, diffForHumans and schedule:list against Laravel's.</summary>
public sealed class SchedulerConformanceM22Tests
{
    private static readonly DateTimeOffset Now = new(2025, 3, 14, 10, 17, 23, TimeSpan.Zero);

    // The PHP binary Laravel's recording ran with: schedule:list -v shows commands with it.
    private static string RecordedPrefix()
    {
        var verbose = (string)M22Recording.Laravel["schedule_list"]!["runs"]![1]!["output"]!;
        var start = verbose.IndexOf('\'', StringComparison.Ordinal);
        var end = verbose.IndexOf("'artisan'", StringComparison.Ordinal) + "'artisan'".Length;
        return verbose[start..end];
    }

    private static (ServiceProvider Services, Schedule Schedule) Build(string prefix = "php artisan")
    {
        var config = new ConfigRepository();
        config.Set("app.timezone", "UTC");
        config.Set("app.env", "local");
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new ManualTimeProvider(Now))
            .AddSingleton(config)
            .AddSingleton(sp => new Schedule(sp) { CommandPrefix = prefix, NormalizedPrefix = "php artisan" })
            .BuildServiceProvider();
        return (services, services.GetRequiredService<Schedule>());
    }

    private static ScheduledEvent Apply(ScheduledEvent e, string method, JsonArray args)
    {
        int I(int i) => (int)args[i]!;
        string S(int i) => (string)args[i]!;
        int[] Ints(int i) => args[i]!.AsArray().Select(static n => (int)n!).ToArray();
        bool IsArray(int i) => args.Count > i && args[i] is JsonArray;
        return method switch
        {
            "everySecond" => e.EverySecond(),
            "everyTwoSeconds" => e.EveryTwoSeconds(),
            "everyFiveSeconds" => e.EveryFiveSeconds(),
            "everyTenSeconds" => e.EveryTenSeconds(),
            "everyFifteenSeconds" => e.EveryFifteenSeconds(),
            "everyTwentySeconds" => e.EveryTwentySeconds(),
            "everyThirtySeconds" => e.EveryThirtySeconds(),
            "everyMinute" => e.EveryMinute(),
            "everyTwoMinutes" => e.EveryTwoMinutes(),
            "everyThreeMinutes" => e.EveryThreeMinutes(),
            "everyFourMinutes" => e.EveryFourMinutes(),
            "everyFiveMinutes" => e.EveryFiveMinutes(),
            "everyTenMinutes" => e.EveryTenMinutes(),
            "everyFifteenMinutes" => e.EveryFifteenMinutes(),
            "everyThirtyMinutes" => e.EveryThirtyMinutes(),
            "hourly" => e.Hourly(),
            "hourlyAt" => IsArray(0) ? e.HourlyAt(Ints(0)) : e.HourlyAt(I(0)),
            "everyOddHour" => args.Count > 0 ? e.EveryOddHour(I(0)) : e.EveryOddHour(),
            "everyTwoHours" => args.Count > 0 ? e.EveryTwoHours(I(0)) : e.EveryTwoHours(),
            "everyThreeHours" => args.Count > 0 ? e.EveryThreeHours(I(0)) : e.EveryThreeHours(),
            "everyFourHours" => args.Count > 0 ? e.EveryFourHours(I(0)) : e.EveryFourHours(),
            "everySixHours" => args.Count > 0 ? e.EverySixHours(I(0)) : e.EverySixHours(),
            "daily" => e.Daily(),
            "at" => e.At(S(0)),
            "dailyAt" => e.DailyAt(S(0)),
            "twiceDaily" => args.Count > 0 ? e.TwiceDaily(I(0), I(1)) : e.TwiceDaily(),
            "twiceDailyAt" => e.TwiceDailyAt(I(0), I(1), I(2)),
            "weekdays" => e.Weekdays(),
            "weekends" => e.Weekends(),
            "mondays" => e.Mondays(),
            "tuesdays" => e.Tuesdays(),
            "wednesdays" => e.Wednesdays(),
            "thursdays" => e.Thursdays(),
            "fridays" => e.Fridays(),
            "saturdays" => e.Saturdays(),
            "sundays" => e.Sundays(),
            "weekly" => e.Weekly(),
            "weeklyOn" => IsArray(0) ? e.WeeklyOn(Ints(0), S(1)) : e.WeeklyOn(I(0), S(1)),
            "monthly" => e.Monthly(),
            "monthlyOn" => args.Count switch { 0 => e.MonthlyOn(), 1 => e.MonthlyOn(I(0)), _ => e.MonthlyOn(I(0), S(1)) },
            "twiceMonthly" => args.Count > 0 ? e.TwiceMonthly(I(0), I(1), S(2)) : e.TwiceMonthly(),
            "lastDayOfMonth" => args.Count > 0 ? e.LastDayOfMonth(S(0)) : e.LastDayOfMonth(),
            "quarterly" => e.Quarterly(),
            "quarterlyOn" => e.QuarterlyOn(I(0), S(1)),
            "yearly" => e.Yearly(),
            "yearlyOn" => args.Count > 0 ? e.YearlyOn(I(0), I(1), S(2)) : e.YearlyOn(),
            "days" => IsArray(0) ? e.Days(Ints(0)) : e.Days(args.Select(static n => (int)n!).ToArray()),
            "cron" => e.Cron(S(0)),
            _ => throw new InvalidOperationException("Unmapped frequency " + method),
        };
    }

    [Fact]
    public void Frequency_helpers_match_Laravel()
    {
        // lastDayOfMonth reads the clock: Laravel recorded it in March (31 days); the fake clock is in March too.
        var (services, schedule) = Build();
        using var _ = services;
        var failures = new StringBuilder();
        var frequencies = M22Recording.Laravel["frequencies"]!;
        foreach (var record in frequencies["single"]!.AsArray())
        {
            var e = Apply(schedule.Command("cmd"), (string)record!["method"]!, record["args"]!.AsArray());
            Compare(failures, (string)record["method"]!, record, e);
        }
        foreach (var record in frequencies["chains"]!.AsArray())
        {
            var e = schedule.Command("cmd");
            foreach (var call in record!["calls"]!.AsArray())
            {
                var parts = call!.AsArray();
                e = Apply(e, (string)parts[0]!, new JsonArray(parts.Skip(1).Select(static p => p!.DeepClone()).ToArray()));
            }
            Compare(failures, record["calls"]!.ToJsonString(), record, e);
        }
        foreach (var record in frequencies["errors"]!.AsArray())
        {
            Assert.Null((string?)record!["error"]);
            Apply(schedule.Command("cmd"), (string)record["method"]!, record["args"]!.AsArray()); // accepted, as Laravel accepts it
        }
        Assert.True(failures.Length == 0, failures.ToString());
    }

    private static void Compare(StringBuilder failures, string label, JsonNode record, ScheduledEvent e)
    {
        var expected = (string)record["expression"]!;
        var repeat = (int?)record["repeat_seconds"];
        if (e.Expression != expected || e.RepeatSeconds != repeat)
            failures.AppendLine($"{label}: expected {expected} / {repeat}, got {e.Expression} / {e.RepeatSeconds}");
    }

    [Fact]
    public void Mutex_name_hashes_the_expression_and_normalised_command_as_Laravel_does()
    {
        var (services, schedule) = Build(RecordedPrefix());
        using var _ = services;
        var frequencies = M22Recording.Laravel["frequencies"]!;
        Assert.Equal((string)frequencies["mutex_name"]!, schedule.Command("emails:send --force").MutexName());
    }

    [Fact]
    public void Diff_for_humans_matches_Carbon()
    {
        var recorded = M22Recording.Laravel["diff_for_humans"]!;
        var now = DateTimeOffset.Parse((string)recorded["now"]!, CultureInfo.InvariantCulture);
        foreach (var c in recorded["cases"]!.AsArray())
            Assert.Equal((string)c!["human"]!, HumanTime.DiffForHumans(now.AddSeconds((long)c["seconds"]!), now));
    }

    [Fact]
    public async Task Schedule_list_matches_Laravel_in_every_mode()
    {
        var recorded = M22Recording.Laravel["schedule_list"]!;
        var (services, schedule) = Build(RecordedPrefix());
        await using var _ = services;
        // routes/console.php of the recording.
        schedule.Command("emails:send --force").Daily().Describe("Send the daily emails");
        schedule.Command("reports:build").HourlyAt(30);
        schedule.Command("cache:prune-stale-tags").EveryFiveMinutes();
        schedule.Command("backup:run").WeeklyOn(1, "8:00").InTimezone("America/New_York");
        schedule.Command("invoices:close").MonthlyOn(1, "00:05").WithoutOverlapping();
        schedule.Command("metrics:push").EveryThirtySeconds();
        schedule.Call(() => { }).Name("heartbeat").EveryMinute();
        schedule.Command("yearly:report").YearlyOn(6, 15, "12:00");

        var artisan = new Artisan(services, ScheduleCommands.All());
        foreach (var run in recorded["runs"]!.AsArray())
        {
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
            var verbosity = Verbosity.Normal;
            foreach (var (key, value) in run!["parameters"]!.AsObject())
            {
                if (key == "-v")
                    verbosity = Verbosity.Verbose;
                else
                    parameters[key] = value is JsonValue v && v.TryGetValue<bool>(out var flag) ? flag : (object?)(string?)value;
            }
            if (run["parameters"]!.AsObject().Count == 0 && run != recorded["runs"]![0])
                verbosity = Verbosity.Verbose; // the recorder strips -v from the parameters it records
            var output = ConsoleOutput.Buffered(verbosity, (int)recorded["width"]!);
            var code = await artisan.CallAsync("schedule:list", parameters, output);
            Assert.Equal((int)run["exit_code"]!, code);
            Assert.Equal((string)run["output"]!, output.Fetch());
        }
    }
}
