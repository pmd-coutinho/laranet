using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Scheduling.Cron;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Scheduling;

/// <summary>What a scheduled event runs.</summary>
public enum ScheduledEventKind
{
    /// <summary>An Artisan command, run in this process.</summary>
    Command,

    /// <summary>A shell command (<c>Schedule.Exec</c>).</summary>
    Exec,

    /// <summary>A delegate or a queued job (Laravel's <c>CallbackEvent</c>).</summary>
    Callback,
}

/// <summary>
/// One task in the schedule (Laravel's <c>Illuminate\Console\Scheduling\Event</c> and <c>CallbackEvent</c>): its cron
/// expression, built with the frequency helpers, and its constraints (<c>When</c>, <c>Skip</c>, <c>Between</c>,
/// <c>Environments</c>, <c>EvenInMaintenanceMode</c>), locks (<c>WithoutOverlapping</c>, <c>OnOneServer</c>), hooks and output.
/// </summary>
public sealed class ScheduledEvent
{
    private readonly List<Func<IServiceProvider, CancellationToken, ValueTask>> _before = [];
    private readonly List<Func<IServiceProvider, CancellationToken, ValueTask>> _after = [];
    private readonly List<Func<IServiceProvider, CancellationToken, ValueTask<bool>>> _filters = [];
    private readonly List<Func<IServiceProvider, CancellationToken, ValueTask<bool>>> _rejects = [];
    private readonly Func<IServiceProvider, CancellationToken, ValueTask<object?>>? _callback;
    // The exit code of the run this async flow belongs to, for OnSuccess and OnFailure: schedule:work can run the same
    // event in two overlapping ticks, so the shared ExitCode may belong to the other run.
    private readonly AsyncLocal<int?> _runExitCode = new();

    internal ScheduledEvent(Schedule schedule, ScheduledEventKind kind, string? command, Func<IServiceProvider, CancellationToken, ValueTask<object?>>? callback, string? timezone, string? location = null)
    {
        Schedule = schedule;
        Kind = kind;
        Command = command;
        _callback = callback;
        Timezone = timezone;
        Location = location;
        Mutex = schedule.EventMutex;
        Output = DefaultOutput;
    }

    /// <summary>Where output goes when nothing captures it.</summary>
    public const string DefaultOutput = "/dev/null";

    internal Schedule Schedule { get; }

    public ScheduledEventKind Kind { get; }

    /// <summary>The command line (with the console prefix) for command and exec events; null for callbacks.</summary>
    public string? Command { get; }

    /// <summary>Where the delegate was defined (<c>file:line</c>), shown by <c>schedule:list</c> for unnamed closures.</summary>
    public string? Location { get; }

    /// <summary>The cron expression; <c>* * * * *</c> until a frequency is set.</summary>
    public string Expression { get; private set; } = "* * * * *";

    /// <summary>Seconds between runs within the minute (<c>EverySecond</c> … <c>EveryThirtySeconds</c>), or null.</summary>
    public int? RepeatSeconds { get; private set; }

    /// <summary>The time zone the expression is evaluated in (an IANA or Windows id), or null for the app's.</summary>
    public string? Timezone { get; private set; }

    /// <summary>The user a shell command runs as (exec events only).</summary>
    public string? User { get; private set; }

    public IReadOnlyList<string> EnvironmentNames { get; private set; } = [];

    public bool RunsInMaintenanceMode { get; private set; }

    public bool PreventsOverlaps { get; private set; }

    public bool RunsOnOneServer { get; private set; }

    /// <summary>Minutes an overlap lock lives (1440 by default).</summary>
    public int ExpiresAt { get; private set; } = 1440;

    public bool RunsInBackground { get; set; }

    /// <summary>The name (<c>Name</c>/<c>Description</c>).</summary>
    public string? Description { get; private set; }

    /// <summary>The output file, or <see cref="DefaultOutput"/>.</summary>
    public string Output { get; private set; }

    public bool AppendsOutput { get; private set; }

    /// <summary>The exit code of the last finished run; null before it finishes, and after a run skipped by the overlap lock.</summary>
    public int? ExitCode { get; private set; }

    /// <summary>The value the callback returned on its last run.</summary>
    public object? Result { get; private set; }

    public IEventMutex Mutex { get; private set; }

    private Func<ScheduledEvent, string>? _mutexNameResolver;

    internal DateTimeOffset? LastChecked { get; private set; }

    public bool IsRepeatable => RepeatSeconds is not null;

    // ----- ManagesFrequencies -----

    /// <summary>Sets the cron expression.</summary>
    public ScheduledEvent Cron(string expression)
    {
        Expression = expression ?? throw new ArgumentNullException(nameof(expression));
        return this;
    }

    /// <summary>Only between two times of day (<c>"8:00"</c>, <c>"17:00"</c>) in the event's time zone; wraps past midnight.</summary>
    public ScheduledEvent Between(string startTime, string endTime) => When(InTimeInterval(startTime, endTime));

    /// <summary>Not between two times of day.</summary>
    public ScheduledEvent UnlessBetween(string startTime, string endTime) => Skip(InTimeInterval(startTime, endTime));

    private Func<IServiceProvider, CancellationToken, ValueTask<bool>> InTimeInterval(string startTime, string endTime)
        => (services, _) =>
        {
            var zone = Schedule.ZoneFor(this);
            var now = TimeZoneInfo.ConvertTime(Schedule.Now(services), zone);
            var start = TimeOfDay(now, startTime, zone);
            var end = TimeOfDay(now, endTime, zone);
            if (end < start)
            {
                if (start > now)
                    start = start.AddDays(-1);
                else
                    end = end.AddDays(1);
            }
            return ValueTask.FromResult(now >= start && now <= end);
        };

    private static DateTimeOffset TimeOfDay(DateTimeOffset now, string time, TimeZoneInfo zone)
    {
        var parts = time.Split(':');
        var hour = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var minute = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        var second = parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0;
        var local = new DateTime(now.Year, now.Month, now.Day, hour, minute, second, DateTimeKind.Unspecified);
        var instant = PhpDateTime.Resolve(zone, (long)(local - DateTime.UnixEpoch).TotalSeconds, dstFlag: false);
        return TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(instant), zone);
    }

    public ScheduledEvent EverySecond() => RepeatEvery(1);
    public ScheduledEvent EveryTwoSeconds() => RepeatEvery(2);
    public ScheduledEvent EveryFiveSeconds() => RepeatEvery(5);
    public ScheduledEvent EveryTenSeconds() => RepeatEvery(10);
    public ScheduledEvent EveryFifteenSeconds() => RepeatEvery(15);
    public ScheduledEvent EveryTwentySeconds() => RepeatEvery(20);
    public ScheduledEvent EveryThirtySeconds() => RepeatEvery(30);

    private ScheduledEvent RepeatEvery(int seconds)
    {
        if (seconds <= 0)
            throw new ArgumentException($"The seconds [{seconds}] must be greater than zero.", nameof(seconds));
        if (60 % seconds != 0)
            throw new ArgumentException($"The seconds [{seconds}] are not evenly divisible by 60.", nameof(seconds));
        RepeatSeconds = seconds;
        return EveryMinute();
    }

    public ScheduledEvent EveryMinute() => Splice(1, "*");
    public ScheduledEvent EveryTwoMinutes() => Splice(1, "*/2");
    public ScheduledEvent EveryThreeMinutes() => Splice(1, "*/3");
    public ScheduledEvent EveryFourMinutes() => Splice(1, "*/4");
    public ScheduledEvent EveryFiveMinutes() => Splice(1, "*/5");
    public ScheduledEvent EveryTenMinutes() => Splice(1, "*/10");
    public ScheduledEvent EveryFifteenMinutes() => Splice(1, "*/15");
    public ScheduledEvent EveryThirtyMinutes() => Splice(1, "*/30");
    public ScheduledEvent Hourly() => Splice(1, "0");

    /// <summary>At <paramref name="minutes"/> past every hour (one or several minutes).</summary>
    public ScheduledEvent HourlyAt(params int[] minutes) => HourBased(Join(minutes), "*");

    public ScheduledEvent EveryOddHour(int offset = 0) => HourBased(Text(offset), "1-23/2");
    public ScheduledEvent EveryTwoHours(int offset = 0) => HourBased(Text(offset), "*/2");
    public ScheduledEvent EveryThreeHours(int offset = 0) => HourBased(Text(offset), "*/3");
    public ScheduledEvent EveryFourHours(int offset = 0) => HourBased(Text(offset), "*/4");
    public ScheduledEvent EverySixHours(int offset = 0) => HourBased(Text(offset), "*/6");
    public ScheduledEvent Daily() => HourBased("0", "0");

    /// <summary>Daily at <c>"13:00"</c>.</summary>
    public ScheduledEvent At(string time) => DailyAt(time);

    /// <summary>Daily at <c>"13:00"</c> (<c>"13"</c> is 13:00; text that is not a number counts as 0, as PHP's <c>(int)</c>).</summary>
    public ScheduledEvent DailyAt(string time)
    {
        var segments = (time ?? "").Split(':');
        return HourBased(segments.Length >= 2 ? Text(PhpInt(segments[1])) : "0", Text(PhpInt(segments[0])));
    }

    public ScheduledEvent TwiceDaily(int first = 1, int second = 13) => TwiceDailyAt(first, second, 0);
    public ScheduledEvent TwiceDailyAt(int first = 1, int second = 13, int offset = 0) => HourBased(Text(offset), Text(first) + "," + Text(second));

    private ScheduledEvent HourBased(string minutes, string hours) => Splice(1, minutes).Splice(2, hours);

    public ScheduledEvent Weekdays() => Days("1-5");
    public ScheduledEvent Weekends() => Days("6,0");
    public ScheduledEvent Mondays() => Days("1");
    public ScheduledEvent Tuesdays() => Days("2");
    public ScheduledEvent Wednesdays() => Days("3");
    public ScheduledEvent Thursdays() => Days("4");
    public ScheduledEvent Fridays() => Days("5");
    public ScheduledEvent Saturdays() => Days("6");
    public ScheduledEvent Sundays() => Days("0");
    public ScheduledEvent Weekly() => Splice(1, "0").Splice(2, "0").Splice(5, "0");

    /// <summary>Weekly on a day (0 Sunday … 6 Saturday) at a time.</summary>
    public ScheduledEvent WeeklyOn(int dayOfWeek, string time = "0:0") => DailyAt(time).Days(Text(dayOfWeek));

    /// <summary>Weekly on several days at a time.</summary>
    public ScheduledEvent WeeklyOn(int[] daysOfWeek, string time = "0:0") => DailyAt(time).Days(Join(daysOfWeek));

    public ScheduledEvent Monthly() => Splice(1, "0").Splice(2, "0").Splice(3, "1");
    public ScheduledEvent MonthlyOn(int dayOfMonth = 1, string time = "0:0") => DailyAt(time).Splice(3, Text(dayOfMonth));
    public ScheduledEvent TwiceMonthly(int first = 1, int second = 16, string time = "0:0") => DailyAt(time).Splice(3, Text(first) + "," + Text(second));

    /// <summary>On the last day of the month — computed now, as Laravel does (<c>Carbon::now()-&gt;endOfMonth()-&gt;day</c>).</summary>
    public ScheduledEvent LastDayOfMonth(string time = "0:0")
    {
        DailyAt(time);
        // Carbon::now() is in the application's time zone, so near a month's end the month can differ from UTC's.
        var now = TimeZoneInfo.ConvertTime(Schedule.Clock.GetUtcNow(), Schedule.AppZone);
        return Splice(3, Text(DateTime.DaysInMonth(now.Year, now.Month)));
    }

    public ScheduledEvent DaysOfMonth(params int[] days) => DailyAt("0:0").Splice(3, Join(days));
    public ScheduledEvent Quarterly() => Splice(1, "0").Splice(2, "0").Splice(3, "1").Splice(4, "1-12/3");
    public ScheduledEvent QuarterlyOn(int dayOfQuarter = 1, string time = "0:0") => DailyAt(time).Splice(3, Text(dayOfQuarter)).Splice(4, "1-12/3");
    public ScheduledEvent Yearly() => Splice(1, "0").Splice(2, "0").Splice(3, "1").Splice(4, "1");
    public ScheduledEvent YearlyOn(int month = 1, int dayOfMonth = 1, string time = "0:0") => DailyAt(time).Splice(3, Text(dayOfMonth)).Splice(4, Text(month));

    /// <summary>On these days of the week (0 Sunday … 6 Saturday).</summary>
    public ScheduledEvent Days(params int[] days) => Days(Join(days));

    /// <summary>On these days of the week, as cron text (<c>"1-5"</c>).</summary>
    public ScheduledEvent Days(string days) => Splice(5, days);

    /// <summary>Evaluates the expression in <paramref name="timezone"/> (Laravel's <c>timezone()</c>).</summary>
    public ScheduledEvent InTimezone(string timezone)
    {
        Timezone = timezone;
        return this;
    }

    private ScheduledEvent Splice(int position, string value)
    {
        var segments = System.Text.RegularExpressions.Regex.Split(Expression, @"\s+");
        if (segments.Length < position)
            Array.Resize(ref segments, position);
        segments[position - 1] = value;
        return Cron(string.Join(' ', segments));
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Join(int[] values) => string.Join(',', values.Select(Text));

    private static int PhpInt(string value) => (int)Php.ToInt(value);

    // ----- ManagesAttributes -----

    /// <summary>Runs shell commands as this user (<c>sudo -u</c>); exec events only.</summary>
    public ScheduledEvent AsUser(string user)
    {
        User = user;
        return this;
    }

    /// <summary>Only in these environments (<c>app.env</c>).</summary>
    public ScheduledEvent Environments(params string[] environments)
    {
        EnvironmentNames = environments;
        return this;
    }

    /// <summary>Runs while the application is down for maintenance too.</summary>
    public ScheduledEvent EvenInMaintenanceMode()
    {
        RunsInMaintenanceMode = true;
        return this;
    }

    /// <summary>Skips a run while the previous one still holds its lock (kept <paramref name="expiresAt"/> minutes at most).</summary>
    public ScheduledEvent WithoutOverlapping(int expiresAt = 1440)
    {
        if (Kind == ScheduledEventKind.Callback && Description is null)
            throw new InvalidOperationException("A scheduled event name is required to prevent overlapping. Use the 'name' method before 'withoutOverlapping'.");
        PreventsOverlaps = true;
        ExpiresAt = expiresAt;
        return Skip((_, ct) => Mutex.ExistsAsync(this, ct));
    }

    /// <summary>Runs on one server only, through a lock in the shared cache.</summary>
    public ScheduledEvent OnOneServer()
    {
        if (Kind == ScheduledEventKind.Callback && Description is null)
            throw new InvalidOperationException("A scheduled event name is required to only run on one server. Use the 'name' method before 'onOneServer'.");
        RunsOnOneServer = true;
        return this;
    }

    /// <summary>Starts the task and goes on without waiting (<c>schedule:run</c> waits for it before it exits).</summary>
    public ScheduledEvent RunInBackground()
    {
        if (Kind == ScheduledEventKind.Callback)
            throw new InvalidOperationException("Scheduled closures can not be run in the background.");
        RunsInBackground = true;
        return this;
    }

    /// <summary>Runs only when <paramref name="condition"/> is true.</summary>
    public ScheduledEvent When(Func<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return When((_, _) => ValueTask.FromResult(condition()));
    }

    /// <summary>Runs only when the condition is true.</summary>
    public ScheduledEvent When(bool condition) => When(() => condition);

    /// <summary>Runs only when the condition, given the services, is true.</summary>
    public ScheduledEvent When(Func<IServiceProvider, CancellationToken, ValueTask<bool>> condition)
    {
        _filters.Add(condition ?? throw new ArgumentNullException(nameof(condition)));
        return this;
    }

    /// <summary>Skips the run when <paramref name="condition"/> is true.</summary>
    public ScheduledEvent Skip(Func<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return Skip((_, _) => ValueTask.FromResult(condition()));
    }

    public ScheduledEvent Skip(bool condition) => Skip(() => condition);

    public ScheduledEvent Skip(Func<IServiceProvider, CancellationToken, ValueTask<bool>> condition)
    {
        _rejects.Add(condition ?? throw new ArgumentNullException(nameof(condition)));
        return this;
    }

    /// <summary>Names the task (Laravel's <c>name</c>).</summary>
    public ScheduledEvent Name(string description) => Describe(description);

    /// <summary>Describes the task (Laravel's <c>description</c>).</summary>
    public ScheduledEvent Describe(string description)
    {
        Description = description;
        return this;
    }

    // ----- Output -----

    /// <summary>Keeps the output in <c>storage/logs/schedule-{sha1}.log</c>.</summary>
    public ScheduledEvent StoreOutput()
    {
        EnsureOutputIsBeingCaptured();
        return this;
    }

    /// <summary>Writes the output to <paramref name="location"/>, replacing it (or appending).</summary>
    public ScheduledEvent SendOutputTo(string location, bool append = false)
    {
        Output = location ?? throw new ArgumentNullException(nameof(location));
        AppendsOutput = append;
        return this;
    }

    /// <summary>Appends the output to <paramref name="location"/>.</summary>
    public ScheduledEvent AppendOutputTo(string location) => SendOutputTo(location, append: true);

    private void EnsureOutputIsBeingCaptured()
    {
        if (Output == DefaultOutput)
            SendOutputTo(Path.Combine(Schedule.Paths.StoragePath, "logs", "schedule-" + Sha1(MutexName()) + ".log"));
    }

    // ----- Hooks -----

    /// <summary>Runs before the task.</summary>
    public ScheduledEvent Before(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Before((_, _) => { callback(); return ValueTask.CompletedTask; });
    }

    public ScheduledEvent Before(Func<IServiceProvider, CancellationToken, ValueTask> callback)
    {
        _before.Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary>Runs after the task (Laravel's <c>after</c>/<c>then</c>).</summary>
    public ScheduledEvent After(Action callback) => Then(callback);

    public ScheduledEvent After(Func<IServiceProvider, CancellationToken, ValueTask> callback) => Then(callback);

    public ScheduledEvent Then(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Then((_, _) => { callback(); return ValueTask.CompletedTask; });
    }

    public ScheduledEvent Then(Func<IServiceProvider, CancellationToken, ValueTask> callback)
    {
        _after.Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary>Runs after the task with what it wrote (the output is captured to a file).</summary>
    public ScheduledEvent ThenWithOutput(Action<string> callback, bool onlyIfOutputExists = false)
    {
        EnsureOutputIsBeingCaptured();
        return Then(WithOutput(callback, onlyIfOutputExists));
    }

    /// <summary>Runs after a successful run (exit code 0).</summary>
    public ScheduledEvent OnSuccess(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return OnSuccess((_, _) => { callback(); return ValueTask.CompletedTask; });
    }

    public ScheduledEvent OnSuccess(Func<IServiceProvider, CancellationToken, ValueTask> callback)
        => Then((services, ct) => (_runExitCode.Value ?? ExitCode) == 0 ? callback(services, ct) : ValueTask.CompletedTask);

    public ScheduledEvent OnSuccessWithOutput(Action<string> callback, bool onlyIfOutputExists = false)
    {
        EnsureOutputIsBeingCaptured();
        return OnSuccess(WithOutput(callback, onlyIfOutputExists));
    }

    /// <summary>Runs after a failed run (exit code other than 0).</summary>
    public ScheduledEvent OnFailure(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return OnFailure((_, _) => { callback(); return ValueTask.CompletedTask; });
    }

    public ScheduledEvent OnFailure(Func<IServiceProvider, CancellationToken, ValueTask> callback)
        => Then((services, ct) => (_runExitCode.Value ?? ExitCode) != 0 ? callback(services, ct) : ValueTask.CompletedTask);

    public ScheduledEvent OnFailureWithOutput(Action<string> callback, bool onlyIfOutputExists = false)
    {
        EnsureOutputIsBeingCaptured();
        return OnFailure(WithOutput(callback, onlyIfOutputExists));
    }

    private Func<IServiceProvider, CancellationToken, ValueTask> WithOutput(Action<string> callback, bool onlyIfOutputExists)
        => (_, _) =>
        {
            var output = File.Exists(Output) ? File.ReadAllText(Output) : "";
            if (!(onlyIfOutputExists && output.Length == 0))
                callback(output);
            return ValueTask.CompletedTask;
        };

    /// <summary>GETs <paramref name="url"/> before the task.</summary>
    public ScheduledEvent PingBefore(string url) => Before(Ping(url));

    public ScheduledEvent PingBeforeIf(bool value, string url) => value ? PingBefore(url) : this;

    /// <summary>GETs <paramref name="url"/> after the task.</summary>
    public ScheduledEvent ThenPing(string url) => Then(Ping(url));

    public ScheduledEvent ThenPingIf(bool value, string url) => value ? ThenPing(url) : this;

    public ScheduledEvent PingOnSuccess(string url) => OnSuccess(Ping(url));

    public ScheduledEvent PingOnSuccessIf(bool value, string url) => value ? PingOnSuccess(url) : this;

    public ScheduledEvent PingOnFailure(string url) => OnFailure(Ping(url));

    public ScheduledEvent PingOnFailureIf(bool value, string url) => value ? PingOnFailure(url) : this;

    private static Func<IServiceProvider, CancellationToken, ValueTask> Ping(string url)
        => async (services, ct) =>
        {
            var client = services.GetService<HttpClient>();
            var owned = client is null;
            client ??= new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            try
            {
                using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                Schedule.Report(services, e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                Schedule.Report(services, e);
            }
            finally
            {
                if (owned)
                    client.Dispose();
            }
        };

    // ----- Mutexes -----

    /// <summary>Uses another overlap lock.</summary>
    public ScheduledEvent PreventOverlapsUsing(IEventMutex mutex)
    {
        Mutex = mutex ?? throw new ArgumentNullException(nameof(mutex));
        return this;
    }

    /// <summary>Names the overlap and one-server locks.</summary>
    public ScheduledEvent CreateMutexNameUsing(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _mutexNameResolver = _ => name;
        return this;
    }

    public ScheduledEvent CreateMutexNameUsing(Func<ScheduledEvent, string> resolver)
    {
        _mutexNameResolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        return this;
    }

    /// <summary><c>framework/schedule-{sha1(expression + command)}</c>, or <c>sha1(name)</c> for callbacks.</summary>
    public string MutexName()
    {
        if (_mutexNameResolver is not null)
            return _mutexNameResolver(this);
        return Kind == ScheduledEventKind.Callback
            ? "framework/schedule-" + Sha1(Description ?? "")
            : "framework/schedule-" + Sha1(Expression + Schedule.NormalizeCommand(Command ?? ""));
    }

    internal static string Sha1(string text) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text)));

    // ----- Display -----

    /// <summary>The description, else the command as it would run (Laravel's <c>getSummaryForDisplay</c>).</summary>
    public string SummaryForDisplay()
    {
        if (Description is not null)
            return Description;
        return Kind == ScheduledEventKind.Callback ? "Callback" : BuildCommand();
    }

    /// <summary>Laravel's <c>CommandBuilder</c>: the command with its output redirection, as the shell would see it.</summary>
    public string BuildCommand()
    {
        var output = EscapeArgument(Output);
        var redirect = AppendsOutput ? " >> " : " > ";
        if (RunsInBackground)
            return "(" + Command + redirect + output + " 2>&1 ; " + Schedule.NormalizedPrefix + " schedule:finish \"" + MutexName() + "\" \"$?\") > " + EscapeArgument(DefaultOutput) + " 2>&1 &";
        var command = Command + redirect + output + " 2>&1";
        return User is not null ? "sudo -u " + User + " -- sh -c '" + command + "'" : command;
    }

    /// <summary>Laravel's <c>ProcessUtils::escapeArgument</c> on Unix.</summary>
    public static string EscapeArgument(string argument) => "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // ----- Running -----

    /// <summary>The next run after <paramref name="from"/> in the event's time zone.</summary>
    public DateTimeOffset NextRunDate(DateTimeOffset from, int nth = 0, bool allowCurrentDate = false)
        => CronExpression.Parse(Expression).GetNextRunDate(from, nth, allowCurrentDate, Schedule.ZoneFor(this));

    /// <summary>
    /// Laravel's <c>isDue</c>: not in maintenance mode (unless allowed), the expression matches the current minute and the
    /// environment is allowed.
    /// </summary>
    public bool IsDue(IServiceProvider services, DateTimeOffset now)
    {
        if (!RunsInMaintenanceMode && Schedule.IsDownForMaintenance(services))
            return false;
        return ExpressionPasses(now) && RunsInEnvironment(Schedule.EnvironmentName(services));
    }

    /// <summary>
    /// Laravel evaluates the expression against the event-zone wall time read as the app's zone
    /// (<c>isDue($date-&gt;toDateTimeString())</c>).
    /// </summary>
    internal bool ExpressionPasses(DateTimeOffset now)
    {
        var appZone = Schedule.AppZone;
        var local = TimeZoneInfo.ConvertTime(now, Timezone is null ? appZone : Schedule.ZoneFor(this));
        var wall = (long)(local.DateTime - DateTime.UnixEpoch).TotalSeconds;
        var instant = PhpDateTime.Resolve(appZone, wall, dstFlag: false);
        return CronExpression.Parse(Expression).IsDue(DateTimeOffset.FromUnixTimeSeconds(instant), appZone);
    }

    public bool RunsInEnvironment(string environment) => EnvironmentNames.Count == 0 || EnvironmentNames.Contains(environment);

    /// <summary>Laravel's <c>filtersPass</c>: every <c>When</c> is true and no <c>Skip</c> is.</summary>
    public async ValueTask<bool> FiltersPassAsync(IServiceProvider services, CancellationToken ct = default)
    {
        LastChecked = Schedule.Now(services);
        foreach (var filter in _filters)
        {
            if (!await filter(services, ct).ConfigureAwait(false))
                return false;
        }
        foreach (var reject in _rejects)
        {
            if (await reject(services, ct).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    internal bool ShouldRepeatNow(DateTimeOffset now)
        => IsRepeatable && LastChecked is { } last && (now - last).TotalSeconds >= RepeatSeconds!.Value;

    /// <summary>
    /// Runs the task: takes the overlap lock, calls the before hooks, runs it, then (unless it runs in the background)
    /// records the exit code, calls the after hooks and releases the lock. A background run finishes on its own task,
    /// which <see cref="Schedule.WaitForBackgroundAsync"/> awaits. An exception thrown by a callback is rethrown after the
    /// after hooks, as Laravel's <c>CallbackEvent</c> does.
    /// </summary>
    public Task RunAsync(IServiceProvider services, CancellationToken ct = default) => RunForExitCodeAsync(services, ct);

    /// <summary>
    /// <see cref="RunAsync"/>, returning this run's exit code: null when the overlap lock skipped it or it runs in the
    /// background. The code comes from this run, not from <see cref="ExitCode"/>, which an overlapping run can change.
    /// </summary>
    internal async Task<int?> RunForExitCodeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        ExitCode = null;
        Result = null;
        if (PreventsOverlaps && !await Mutex.CreateAsync(this, ct).ConfigureAwait(false))
            return null;
        if (RunsInBackground)
        {
            _ = Schedule.TrackBackground(Task.Run(async () =>
            {
                (int Code, Exception? Error) run;
                try
                {
                    run = await StartAsync(services, ct).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    Schedule.Report(services, e);
                    return;
                }
                await FinishAsync(services, run.Code, ct).ConfigureAwait(false);
                if (run.Error is not null)
                    Schedule.Report(services, run.Error);
            }, CancellationToken.None));
            return null;
        }
        var (exitCode, error) = await StartAsync(services, ct).ConfigureAwait(false);
        await FinishAsync(services, exitCode, ct).ConfigureAwait(false);
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return exitCode;
    }

    private async Task<(int Code, Exception? Error)> StartAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            foreach (var before in _before)
                await before(services, ct).ConfigureAwait(false);
            return await ExecuteAsync(services, ct).ConfigureAwait(false);
        }
        catch
        {
            await RemoveMutexAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Laravel's <c>finish</c>: the exit code, the after hooks, then the lock released.</summary>
    public async Task FinishAsync(IServiceProvider services, int exitCode, CancellationToken ct = default)
    {
        ExitCode = exitCode;
        _runExitCode.Value = exitCode;
        try
        {
            foreach (var after in _after)
                await after(services, ct).ConfigureAwait(false);
        }
        finally
        {
            await RemoveMutexAsync().ConfigureAwait(false);
        }
    }

    // Releases the overlap lock even when the run was cancelled: with the run's token a cancelled delete (the database
    // store honours it) would leave the lock for ExpiresAt minutes and skip the task until then.
    private async Task RemoveMutexAsync()
    {
        if (!PreventsOverlaps || (Kind == ScheduledEventKind.Callback && Description is null))
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Mutex.ForgetAsync(this, timeout.Token).ConfigureAwait(false);
    }

    private async Task<(int Code, Exception? Error)> ExecuteAsync(IServiceProvider services, CancellationToken ct)
    {
        switch (Kind)
        {
            case ScheduledEventKind.Callback:
                try
                {
                    Result = await _callback!(services, ct).ConfigureAwait(false);
                    return (Result is false ? 1 : 0, null);
                }
                catch (Exception e)
                {
                    return (1, e);
                }
            case ScheduledEventKind.Command:
            {
                using var writer = OpenOutput();
                var output = new ConsoleOutput(writer, decorated: false);
                var artisan = services.GetRequiredService<Artisan>();
                // The command line is what Laravel hands to the shell, so it is split with the shell's quoting rules.
                var tokens = ShellWords.Split(Schedule.StripPrefix(Command!));
                return (await artisan.RunCommandLineAsync(tokens, output, ct).ConfigureAwait(false), null);
            }
            default:
                return (await ExecShellAsync(ct).ConfigureAwait(false), null);
        }
    }

    private TextWriter OpenOutput()
    {
        if (Output == DefaultOutput)
            return TextWriter.Null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(Output));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        return new StreamWriter(Output, AppendsOutput, new UTF8Encoding(false)) { AutoFlush = true };
    }

    // The sudo AsUser runs; a test points it at a script that records its arguments.
    internal static string SudoExecutable { get; set; } = "sudo";

    private async Task<int> ExecShellAsync(CancellationToken ct)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            // The child gets an empty, closed stdin: one that reads it must not block the scheduler or take the
            // terminal's input under schedule:work.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Schedule.Paths.BasePath,
        };
        if (User is not null)
        {
            // -n: fail instead of waiting for a password no one can type. The output file is still opened by the
            // scheduler's user; Laravel's redirect runs inside `sudo -u user sh -c`, as the target user.
            start.FileName = SudoExecutable;
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add("-u");
            start.ArgumentList.Add(User);
            start.ArgumentList.Add("--");
            start.ArgumentList.Add("sh");
        }
        start.ArgumentList.Add("-c");
        // Laravel runs `command > file 2>&1`: the shell merges stderr into stdout, so the file keeps the order the
        // command wrote in. Reading two pipes cannot keep that order, so the shell merges them here too. The stderr pipe
        // is still read, for what sudo itself writes before the shell starts.
        start.ArgumentList.Add("exec 2>&1\n" + Command!);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start /bin/sh.");
        process.StandardInput.Close();
        using var writer = OpenOutput();
        var gate = new Lock();
        async Task Pump(StreamReader reader)
        {
            var buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                lock (gate)
                    writer.Write(buffer, 0, read);
            }
        }
        var pumps = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stop the shell and its children before the caller releases the overlap lock, so a second copy cannot start
            // while this one still runs.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await pumps.ConfigureAwait(false);
            throw;
        }
        await pumps.ConfigureAwait(false);
        return process.ExitCode;
    }
}
