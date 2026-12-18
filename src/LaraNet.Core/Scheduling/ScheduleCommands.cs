using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Scheduling.Cron;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Scheduling;

/// <summary>The <c>schedule:*</c> commands, ported from Laravel's <c>Illuminate\Console\Scheduling</c>.</summary>
internal static partial class ScheduleCommands
{
    /// <summary>The cache key <c>schedule:interrupt</c> sets and <c>schedule:run</c> checks.</summary>
    public const string InterruptKey = "illuminate:schedule:interrupt";

    /// <summary>Every <c>schedule:*</c> command.</summary>
    public static IEnumerable<CommandDescriptor> All()
    {
        yield return CommandDescriptor.Parse(
            "schedule:run {--whisper : Do not output message indicating that no jobs were ready to run}",
            static _ => new RunCommand(), "Run the scheduled commands");
        yield return CommandDescriptor.Parse(
            "schedule:work {--run-output-file= : The file to direct <info>schedule:run</info> output to} {--whisper : Do not output message indicating that no jobs were ready to run}",
            static _ => new WorkCommand(), "Start the schedule worker");
        yield return CommandDescriptor.Parse(
            "schedule:list {--timezone= : The timezone that times should be displayed in} {--next : Sort the listed tasks by their next due date} {--json : Output the scheduled tasks as JSON}",
            static _ => new ListCommand(), "List all scheduled tasks");
        yield return CommandDescriptor.Parse(
            "schedule:test {--name= : The name of the scheduled command to run}",
            static _ => new TestCommand(), "Run a scheduled command");
        yield return CommandDescriptor.Parse("schedule:interrupt", static _ => new InterruptCommand(), "Interrupt the current schedule run");
        yield return CommandDescriptor.Parse("schedule:clear-cache", static _ => new ClearCacheCommand(), "Delete the cached mutex files created by scheduler");
    }

    private static Schedule ScheduleOf(IServiceProvider services) => services.GetService<Schedule>() ?? new Schedule(services);

    private static CacheRepository? Cache(IServiceProvider services) => services.GetService<CacheManager>()?.Store(null);

    private static string Display(ScheduledEvent @event) => @event.Kind == ScheduledEventKind.Callback ? @event.SummaryForDisplay() : @event.Command!.Trim();

    // ----- schedule:run -----

    /// <summary>
    /// Runs the due tasks once. Repeatable (sub-minute) tasks keep repeating until the end of the minute the run started in,
    /// unless <c>schedule:interrupt</c> is called. Tasks started with <c>RunInBackground</c> are awaited before it returns.
    /// </summary>
    internal sealed class RunCommand : Command
    {
        private bool _eventsRan;
        private Schedule _schedule = null!;
        private DateTimeOffset _startedAt;

        public override async Task<int> HandleAsync()
        {
            _schedule = ScheduleOf(Services);
            _startedAt = _schedule.Now(Services);
            var events = _schedule.DueEvents(Services, _startedAt);
            var cache = Cache(Services);
            var hasRepeatable = events.Any(static e => e.IsRepeatable);
            if (hasRepeatable && cache is not null)
                await cache.ForgetAsync(InterruptKey, CancellationToken).ConfigureAwait(false);

            foreach (var @event in events)
            {
                if (!await @event.FiltersPassAsync(Services, CancellationToken).ConfigureAwait(false))
                {
                    Dispatch(new ScheduledTaskSkipped(@event));
                    continue;
                }
                if (!_eventsRan)
                    NewLine();
                if (@event.RunsOnOneServer)
                    await RunSingleServerEventAsync(@event).ConfigureAwait(false);
                else
                    await RunEventAsync(@event).ConfigureAwait(false);
                _eventsRan = true;
            }

            if (hasRepeatable)
                await RepeatEventsAsync(events.Where(static e => e.IsRepeatable).ToList(), cache).ConfigureAwait(false);

            await _schedule.WaitForBackgroundAsync().ConfigureAwait(false);

            if (!_eventsRan)
            {
                if (!Flag("whisper"))
                    Components.Info("No scheduled commands are ready to run.");
            }
            else
            {
                NewLine();
            }
            return Success;
        }

        private void Dispatch<T>(T @event) where T : class => Services.GetService<IEventDispatcher>()?.Dispatch(@event);

        private async Task RunSingleServerEventAsync(ScheduledEvent @event)
        {
            if (await _schedule.ServerShouldRunAsync(@event, _startedAt, CancellationToken).ConfigureAwait(false))
                await RunEventAsync(@event).ConfigureAwait(false);
            else
                Components.Info($"Skipping [{@event.SummaryForDisplay()}] because the command already ran on another server.");
        }

        private async Task RunEventAsync(ScheduledEvent @event)
        {
            var now = TimeZoneInfo.ConvertTime(_schedule.Now(Services), _schedule.AppZone);
            var description = $"<fg=gray>{now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}</> Running [{Display(@event)}]{(@event.RunsInBackground ? " in background" : "")}";
            await Components.TaskAsync(description, async () =>
            {
                Dispatch(new ScheduledTaskStarting(@event));
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                int? exitCode = null;
                try
                {
                    exitCode = await @event.RunForExitCodeAsync(Services, CancellationToken).ConfigureAwait(false);
                    Dispatch(new ScheduledTaskFinished(@event, Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, 2)));
                    _eventsRan = true;
                    if (exitCode is { } code && code != 0)
                        throw new InvalidOperationException($"Scheduled command [{@event.Command}] failed with exit code [{code}].");
                }
                // Laravel catches every Throwable per event. Only a cancellation of this run (Ctrl+C, shutdown) stops
                // schedule:run: an OperationCanceledException of the task's own, such as an HttpClient timeout, fails
                // that task alone.
                catch (Exception e) when (!(e is OperationCanceledException && CancellationToken.IsCancellationRequested))
                {
                    Dispatch(new ScheduledTaskFailed(@event, e));
                    Schedule.Report(Services, e);
                    exitCode ??= 1;
                }
                return (exitCode ?? 0) == 0 ? TaskResult.Success : TaskResult.Failure;
            }).ConfigureAwait(false);
            if (@event.Kind != ScheduledEventKind.Callback)
                Components.BulletList([@event.SummaryForDisplay()]);
        }

        private async Task RepeatEventsAsync(List<ScheduledEvent> events, CacheRepository? cache)
        {
            var endOfMinute = StartOfMinute(_startedAt).AddMinutes(1).AddTicks(-1);
            var enteredMaintenance = false;
            while (_schedule.Now(Services) <= endOfMinute)
            {
                foreach (var @event in events)
                {
                    if (cache is not null && await cache.BooleanAsync(InterruptKey, false, CancellationToken).ConfigureAwait(false))
                        return;
                    if (!@event.ShouldRepeatNow(_schedule.Now(Services)))
                        continue;
                    enteredMaintenance = enteredMaintenance || _schedule.IsDownForMaintenance(Services);
                    if (enteredMaintenance && !@event.RunsInMaintenanceMode)
                        continue;
                    if (!await @event.FiltersPassAsync(Services, CancellationToken).ConfigureAwait(false))
                    {
                        Dispatch(new ScheduledTaskSkipped(@event));
                        continue;
                    }
                    if (@event.RunsOnOneServer)
                        await RunSingleServerEventAsync(@event).ConfigureAwait(false);
                    else
                        await RunEventAsync(@event).ConfigureAwait(false);
                    _eventsRan = true;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), _schedule.Clock, CancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static DateTimeOffset StartOfMinute(DateTimeOffset value) => new(value.Ticks - value.Ticks % TimeSpan.TicksPerMinute, value.Offset);

    // ----- schedule:work -----

    /// <summary>
    /// Runs <c>schedule:run</c> at the start of every minute until stopped. Laravel starts a process per minute; LaraNet runs
    /// each tick in-process on its own task, so a long tick never delays the next one.
    /// </summary>
    internal sealed class WorkCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var schedule = ScheduleOf(Services);
            var environment = Services.GetService<ConfigRepository>()?.Get("app.env") as string;
            Components.Info("Running scheduled tasks.", environment == "local" ? Verbosity.Normal : Verbosity.Verbose);
            var lastStarted = StartOfMinute(schedule.Now(Services)).AddMinutes(-10);
            var outputFile = Option("run-output-file");
            var running = new List<Task>();
            try
            {
                while (!CancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), schedule.Clock, CancellationToken).ConfigureAwait(false);
                    var now = schedule.Now(Services);
                    if (now.Second == 0 && StartOfMinute(now) != lastStarted)
                    {
                        lastStarted = StartOfMinute(now);
                        running.Add(TickAsync(outputFile));
                    }
                    running.RemoveAll(t => Observe(t));
                }
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
            }
            foreach (var tick in running)
            {
                try
                {
                    await tick.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    Schedule.Report(Services, e);
                }
            }
            return Success;
        }

        // Removes a finished tick, logging it when it faulted rather than dropping the exception.
        private bool Observe(Task tick)
        {
            if (!tick.IsCompleted)
                return false;
            if (tick.Exception is { } error)
                Schedule.Report(Services, error.InnerExceptions.Count == 1 ? error.InnerExceptions[0] : error);
            return true;
        }

        private async Task TickAsync(string? outputFile)
        {
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (Flag("whisper"))
                parameters["--whisper"] = true;
            if (outputFile is null)
            {
                var buffer = ConsoleOutput.Buffered(Output.Verbosity, Output.Width);
                buffer.Decorated = Output.Decorated;
                await Context.Artisan.CallAsync("schedule:run", parameters, buffer, CancellationToken).ConfigureAwait(false);
                Output.WriteRaw(buffer.Fetch().TrimStart('\n'));
                return;
            }
            await using var writer = new StreamWriter(outputFile, append: true);
            var output = new ConsoleOutput(writer, Output.Verbosity, decorated: false, Output.Width);
            await Context.Artisan.CallAsync("schedule:run", parameters, output, CancellationToken).ConfigureAwait(false);
        }
    }

    // ----- schedule:test -----

    internal sealed class TestCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var schedule = ScheduleOf(Services);
            var events = schedule.Events();
            var names = events.Select(static e => e.Command ?? e.SummaryForDisplay()).ToList();
            if (names.Count == 0)
            {
                Components.Info("No scheduled commands have been defined.");
                return Success;
            }
            int index;
            if (Option("name") is { Length: > 0 } name)
            {
                var prefix = schedule.CommandPrefix;
                var matches = names.Select((n, i) => (n, i)).Where(p => p.n.Replace(prefix, "", StringComparison.Ordinal).Trim() == name).ToList();
                if (matches.Count != 1)
                {
                    Components.Info("No matching scheduled command found.");
                    return Success;
                }
                index = matches[0].i;
            }
            else if (names.Count != names.Distinct(StringComparer.Ordinal).Count())
            {
                var unique = names.Select((n, i) => $"{n} [{i}]").ToList();
                var selected = Choice("Which command would you like to run?", unique);
                index = int.Parse(IndexSuffix().Match(selected).Groups[1].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                index = names.IndexOf(Choice("Which command would you like to run?", names));
            }

            var @event = events[index];
            var description = $"Running [{Display(@event)}]{(@event.RunsInBackground ? " normally in background" : "")}";
            @event.RunsInBackground = false;
            await Components.TaskAsync(description, async () =>
            {
                int? exitCode;
                try
                {
                    exitCode = await @event.RunForExitCodeAsync(Services, CancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (!(e is OperationCanceledException && CancellationToken.IsCancellationRequested))
                {
                    Schedule.Report(Services, e);
                    exitCode = 1;
                }
                return (exitCode ?? 0) == 0 ? TaskResult.Success : TaskResult.Failure;
            }).ConfigureAwait(false);
            if (@event.Kind != ScheduledEventKind.Callback)
                Components.BulletList([@event.SummaryForDisplay()]);
            NewLine();
            return Success;
        }
    }

    [GeneratedRegex(@"\[(\d+)\]")]
    private static partial Regex IndexSuffix();

    // ----- schedule:interrupt / schedule:clear-cache -----

    internal sealed class InterruptCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            if (Cache(Services) is { } cache)
            {
                var now = (Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                await cache.PutAsync(InterruptKey, true, StartOfMinute(now).AddMinutes(1).AddTicks(-1), CancellationToken).ConfigureAwait(false);
            }
            Components.Info("Broadcasting schedule interrupt signal.");
            return Success;
        }
    }

    internal sealed class ClearCacheCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var cleared = false;
            foreach (var @event in ScheduleOf(Services).Events())
            {
                if (await @event.Mutex.ExistsAsync(@event, CancellationToken).ConfigureAwait(false))
                {
                    Components.Info($"Deleting mutex for [{@event.Command}]");
                    await @event.Mutex.ForgetAsync(@event, CancellationToken).ConfigureAwait(false);
                    cleared = true;
                }
            }
            if (!cleared)
                Components.Info("No mutex files were found.");
            return Success;
        }
    }

    // ----- schedule:list -----

    internal sealed class ListCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var schedule = ScheduleOf(Services);
            var events = schedule.Events().ToList();
            if (events.Count == 0)
            {
                if (Flag("json"))
                    Output.WriteLine("[]");
                else
                    Components.Info("No scheduled tasks have been defined.");
                return Success;
            }
            var zoneOption = Option("timezone");
            var display = zoneOption is null ? schedule.AppZone : Schedule.ResolveZone(zoneOption);
            var now = schedule.Now(Services);
            if (Flag("next"))
                events = [.. events.OrderBy(e => NextDueDate(schedule, e, display, now))];
            if (Flag("json"))
                Output.WriteLine(await JsonAsync(schedule, events, zoneOption, display, now).ConfigureAwait(false));
            else
                Output.WriteLines(await CliAsync(schedule, events, display, now).ConfigureAwait(false));
            return Success;
        }

        private string CommandText(Schedule schedule, ScheduledEvent @event)
        {
            var command = @event.Command ?? "";
            if (!Output.IsVerbose)
                command = schedule.NormalizeCommand(command);
            if (@event.Kind == ScheduledEventKind.Callback)
            {
                command = @event.SummaryForDisplay();
                if (command is "Closure" or "Callback")
                    command = "Closure at: " + ClosureLocation(schedule, @event);
            }
            return command;
        }

        private static string ClosureLocation(Schedule schedule, ScheduledEvent @event)
        {
            var location = @event.Location ?? "";
            var basePath = schedule.Paths.BasePath + Path.DirectorySeparatorChar;
            return location.Replace(basePath, "", StringComparison.Ordinal);
        }

        private async Task<string> JsonAsync(Schedule schedule, List<ScheduledEvent> events, string? zoneOption, TimeZoneInfo display, DateTimeOffset now)
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = PhpJsonEncoder.Instance }))
            {
                json.WriteStartArray();
                foreach (var @event in events)
                {
                    var zone = zoneOption is null ? schedule.ZoneFor(@event) : display;
                    var next = NextDueDate(schedule, @event, zone, now);
                    var command = CommandText(schedule, @event);
                    var hasMutex = await @event.Mutex.ExistsAsync(@event, CancellationToken).ConfigureAwait(false);
                    foreach (var expression in CronExpressionTimezoneConverter.ForEvent(@event, zone, now))
                    {
                        json.WriteStartObject();
                        json.WriteString("expression", expression);
                        json.WriteString("command", command);
                        if (@event.Description is { } description)
                            json.WriteString("description", description);
                        else
                            json.WriteNull("description");
                        json.WriteString("next_due_date", FormatDate(next));
                        json.WriteString("next_due_date_human", HumanTime.DiffForHumans(next, now));
                        json.WriteString("timezone", ZoneName(zone));
                        json.WriteBoolean("has_mutex", hasMutex);
                        if (@event.RepeatSeconds is { } repeat)
                            json.WriteNumber("repeat_seconds", repeat);
                        else
                            json.WriteNull("repeat_seconds");
                        json.WriteStartArray("environments");
                        foreach (var environment in @event.EnvironmentNames)
                            json.WriteStringValue(environment);
                        json.WriteEndArray();
                        json.WriteEndObject();
                    }
                }
                json.WriteEndArray();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private async Task<List<string>> CliAsync(Schedule schedule, List<ScheduledEvent> events, TimeZoneInfo display, DateTimeOffset now)
        {
            var width = Output.Width;
            var expressions = events.ToDictionary(e => e, e => CronExpressionTimezoneConverter.ForEvent(e, display, now));
            var rows = expressions.Values.SelectMany(static list => list).Select(static x => Whitespace().Split(x).Select(static s => s.Length).ToArray()).ToList();
            var spacing = rows.Count == 0 ? [] : Enumerable.Range(0, rows[0].Length).Select(i => rows.Max(r => i < r.Length ? r[i] : 0)).ToArray();
            var repeatSpacing = events.Max(static e => RepeatExpression(e).Length);
            var lines = new List<string> { "" };
            foreach (var @event in events)
            {
                foreach (var converted in expressions[@event])
                {
                    var (line, description) = await ListEventAsync(schedule, @event, width, spacing, repeatSpacing, display, converted, now).ConfigureAwait(false);
                    lines.Add(line);
                    if (description.Length > 0)
                        lines.Add(description);
                }
            }
            lines.Add("");
            return lines;
        }

        private async Task<(string Line, string Description)> ListEventAsync(Schedule schedule, ScheduledEvent @event, int width, int[] spacing, int repeatSpacing, TimeZoneInfo display, string converted, DateTimeOffset now)
        {
            var parts = Whitespace().Split(converted);
            var expression = string.Join(' ', spacing.Select((length, i) => (i < parts.Length ? parts[i] : "").PadRight(length)));
            var repeatExpression = RepeatExpression(@event).PadRight(repeatSpacing);
            var command = CommandText(schedule, @event);
            var description = @event.Description ?? "";
            command = command.Length > 1 ? command + " " : "";
            const string label = "Next Due:";
            var next = NextDueDate(schedule, @event, display, now);
            var nextText = Output.IsVerbose ? FormatDate(next) : HumanTime.DiffForHumans(next, now);
            var hasMutex = await @event.Mutex.ExistsAsync(@event, CancellationToken).ConfigureAwait(false) ? "Has Mutex › " : "";
            var dots = new string('.', Math.Max(width - TextWidth.Of(expression + repeatExpression + command + label + nextText + hasMutex) - 8, 0));
            command = Parameters().Replace(command, "$1 <fg=yellow;options=bold>$2</>", 1);
            var line = $"  <fg=yellow>{expression}</> <fg=#6C7280>{repeatExpression}</> {command}<fg=#6C7280>{dots} {hasMutex}{label} {nextText}</>";
            var descriptionLine = Output.IsVerbose && description.Length > 1
                ? $"  <fg=#6C7280>{new string(' ', expression.Length + 2)}⇁ {description}</>"
                : "";
            return (line, descriptionLine);
        }

        private static string RepeatExpression(ScheduledEvent @event) => @event.RepeatSeconds is { } seconds ? seconds.ToString(CultureInfo.InvariantCulture) + "s " : "";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // Laravel highlights "php artisan name args"; LaraNet's normalised prefix may differ, so any "<prefix> name args" works.
    [GeneratedRegex(@"(artisan [\w\-:]+) (.+)")]
    private static partial Regex Parameters();

    /// <summary><c>Y-m-d H:i:s P</c>.</summary>
    internal static string FormatDate(DateTimeOffset date)
        => date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + date.ToString("zzz", CultureInfo.InvariantCulture);

    /// <summary>The zone's name as PHP prints it (<c>UTC</c>, <c>America/New_York</c>).</summary>
    internal static string ZoneName(TimeZoneInfo zone)
        => zone == TimeZoneInfo.Utc ? "UTC" : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;

    /// <summary>
    /// <c>schedule:list</c>'s next due date: the next run in the event's zone, shown in <paramref name="display"/>; a repeatable
    /// event in a minute it runs in is next due at its next repeat.
    /// </summary>
    internal static DateTimeOffset NextDueDate(Schedule schedule, ScheduledEvent @event, TimeZoneInfo display, DateTimeOffset now)
    {
        var zone = schedule.ZoneFor(@event);
        var cron = CronExpression.Parse(@event.Expression);
        var next = TimeZoneInfo.ConvertTime(cron.GetNextRunDate(now, 0, false, zone), display);
        if (@event.RepeatSeconds is not { } repeat)
            return next;
        var previous = cron.GetPreviousRunDate(now, 0, allowCurrentDate: true, zone);
        if (StartOfMinute(now) != previous)
            return next;
        // endOfSecond()->ceilSeconds(repeat): the next multiple of the repeat after the current second.
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var second = local.Second + 1;
        var ceiled = (int)Math.Ceiling(second / (double)repeat) * repeat;
        return new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, local.Offset).AddSeconds(ceiled);
    }

    /// <summary>
    /// PHP's <c>json_encode</c> defaults: <c>/</c> escaped as <c>\/</c>, non-ASCII as <c>\uXXXX</c>.
    /// </summary>
    internal sealed class PhpJsonEncoder : System.Text.Encodings.Web.JavaScriptEncoder
    {
        public static readonly PhpJsonEncoder Instance = new();

        public override int MaxOutputCharactersPerInputCharacter => 12;

        public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
        {
            for (var i = 0; i < textLength; i++)
            {
                if (WillEncode(text[i]))
                    return i;
            }
            return -1;
        }

        public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten)
        {
            string text = unicodeScalar switch
            {
                '/' => "\\/",
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                < 0x10000 => "\\u" + unicodeScalar.ToString("x4", CultureInfo.InvariantCulture),
                _ => Surrogates(unicodeScalar),
            };
            if (text.Length > bufferLength)
            {
                numberOfCharactersWritten = 0;
                return false;
            }
            for (var i = 0; i < text.Length; i++)
                buffer[i] = text[i];
            numberOfCharactersWritten = text.Length;
            return true;
        }

        private static string Surrogates(int scalar)
        {
            var s = char.ConvertFromUtf32(scalar);
            return "\\u" + ((int)s[0]).ToString("x4", CultureInfo.InvariantCulture) + "\\u" + ((int)s[1]).ToString("x4", CultureInfo.InvariantCulture);
        }

        public override bool WillEncode(int unicodeScalar) => unicodeScalar is '/' or '"' or '\\' or < 0x20 or > 0x7e;
    }
}
