using System.Globalization;
using System.Runtime.CompilerServices;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Maintenance;
using LaraNet.Core.Queue;
using LaraNet.Core.Scheduling.Cron;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Scheduling;

/// <summary>The lock that keeps a task from overlapping itself (Laravel's <c>EventMutex</c>).</summary>
public interface IEventMutex
{
    ValueTask<bool> CreateAsync(ScheduledEvent @event, CancellationToken ct = default);

    ValueTask<bool> ExistsAsync(ScheduledEvent @event, CancellationToken ct = default);

    ValueTask ForgetAsync(ScheduledEvent @event, CancellationToken ct = default);
}

/// <summary>The lock that lets one server run a task in a given minute (Laravel's <c>SchedulingMutex</c>).</summary>
public interface ISchedulingMutex
{
    ValueTask<bool> CreateAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default);

    ValueTask<bool> ExistsAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default);
}

/// <summary>
/// The overlap lock on an M13 cache store: a cache lock named after the task, held for <c>ExpiresAt</c> minutes
/// (Laravel's <c>CacheEventMutex</c>); stores without locks use <c>add</c>.
/// </summary>
public sealed class CacheEventMutex(CacheManager cache) : IEventMutex
{
    /// <summary>The store to use, or null for the default one (<c>Schedule.UseCache</c>).</summary>
    public string? Store { get; set; }

    private CacheRepository Repository => cache.Store(Store);

    public async ValueTask<bool> CreateAsync(ScheduledEvent @event, CancellationToken ct = default)
    {
        var repository = Repository;
        if (repository.Store is ILockProvider)
            return await repository.Lock(@event.MutexName(), @event.ExpiresAt * 60).AcquireAsync(ct).ConfigureAwait(false);
        return await repository.AddAsync(@event.MutexName(), true, @event.ExpiresAt * 60, ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> ExistsAsync(ScheduledEvent @event, CancellationToken ct = default)
    {
        var repository = Repository;
        if (repository.Store is ILockProvider)
            return !await repository.Lock(@event.MutexName(), @event.ExpiresAt * 60).GetAsync(static _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
        return await repository.HasAsync(@event.MutexName(), ct).ConfigureAwait(false);
    }

    public async ValueTask ForgetAsync(ScheduledEvent @event, CancellationToken ct = default)
    {
        var repository = Repository;
        if (repository.Store is ILockProvider)
        {
            await repository.Lock(@event.MutexName(), @event.ExpiresAt * 60).ForceReleaseAsync(ct).ConfigureAwait(false);
            return;
        }
        await repository.ForgetAsync(@event.MutexName(), ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The one-server lock on an M13 cache store: <c>{mutex name}{HHmm}</c> held for an hour, so the first server to take it
/// in a minute runs the task (Laravel's <c>CacheSchedulingMutex</c>).
/// </summary>
public sealed class CacheSchedulingMutex(CacheManager cache) : ISchedulingMutex
{
    public string? Store { get; set; }

    private CacheRepository Repository => cache.Store(Store);

    private static string Name(ScheduledEvent @event, DateTimeOffset time) => @event.MutexName() + time.ToString("HHmm", CultureInfo.InvariantCulture);

    public async ValueTask<bool> CreateAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default)
    {
        var repository = Repository;
        if (repository.Store is ILockProvider)
            return await repository.Lock(Name(@event, time), 3600).AcquireAsync(ct).ConfigureAwait(false);
        return await repository.AddAsync(Name(@event, time), true, 3600, ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> ExistsAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default)
    {
        var repository = Repository;
        if (repository.Store is ILockProvider)
            return !await repository.Lock(Name(@event, time), 3600).GetAsync(static _ => ValueTask.CompletedTask, ct).ConfigureAwait(false);
        return await repository.HasAsync(Name(@event, time), ct).ConfigureAwait(false);
    }
}

/// <summary>A scheduled task is about to run.</summary>
public sealed record ScheduledTaskStarting(ScheduledEvent Task);

/// <summary>A scheduled task finished (<paramref name="Runtime"/> in seconds).</summary>
public sealed record ScheduledTaskFinished(ScheduledEvent Task, double Runtime);

/// <summary>A scheduled task failed.</summary>
public sealed record ScheduledTaskFailed(ScheduledEvent Task, Exception Exception);

/// <summary>A due task's filters did not pass.</summary>
public sealed record ScheduledTaskSkipped(ScheduledEvent Task);

/// <summary>
/// The schedule (Laravel's <c>Illuminate\Console\Scheduling\Schedule</c>): Artisan commands, shell commands, queued jobs and
/// closures, each a <see cref="ScheduledEvent"/>. Define it with <c>ApplicationBuilder.WithSchedule(schedule =&gt; ...)</c>.
/// </summary>
public sealed class Schedule
{
    private readonly List<ScheduledEvent> _events = [];
    private readonly Dictionary<string, (DateTimeOffset Time, bool Created)> _mutexCache = new(StringComparer.Ordinal);
    private readonly List<Task> _background = [];
    private readonly Lock _gate = new();
    private readonly IServiceProvider _services;
    private Func<ScheduledEvent, ScheduledEvent>? _pending;
    private readonly List<Func<ScheduledEvent, ScheduledEvent>> _groups = [];

    public const int Sunday = 0, Monday = 1, Tuesday = 2, Wednesday = 3, Thursday = 4, Friday = 5, Saturday = 6;

    /// <summary>A schedule over the application's services (cache, clock, configuration, paths).</summary>
    public Schedule(IServiceProvider services, string? timezone = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        Clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
        Paths = services.GetService<ApplicationPaths>() ?? new ApplicationPaths();
        var config = services.GetService<ConfigRepository>();
        var appTimezone = config?.Get("app.timezone") as string ?? "UTC";
        AppZone = ResolveZone(appTimezone);
        // Laravel's console kernel: new Schedule(config('app.schedule_timezone', config('app.timezone'))).
        DefaultTimezone = timezone ?? config?.Get("app.schedule_timezone") as string ?? appTimezone;
        var cache = services.GetService<CacheManager>();
        EventMutex = services.GetService<IEventMutex>() ?? (cache is null ? new NullEventMutex() : new CacheEventMutex(cache));
        SchedulingMutex = services.GetService<ISchedulingMutex>() ?? (cache is null ? new NullSchedulingMutex() : new CacheSchedulingMutex(cache));
    }

    /// <summary>
    /// The time zone events get unless they set their own: the constructor's, else <c>app.schedule_timezone</c>, else
    /// <c>app.timezone</c>.
    /// </summary>
    public string? DefaultTimezone { get; set; }

    public TimeProvider Clock { get; }

    public ApplicationPaths Paths { get; }

    /// <summary>The application's time zone (<c>app.timezone</c>).</summary>
    public TimeZoneInfo AppZone { get; }

    public IEventMutex EventMutex { get; }

    public ISchedulingMutex SchedulingMutex { get; }

    /// <summary>
    /// What scheduled Artisan commands start with, as Laravel's <c>'/usr/bin/php' 'artisan'</c>: <c>artisan</c> by default.
    /// <c>schedule:list -v</c> shows it as is.
    /// </summary>
    public string CommandPrefix { get; set; } = "artisan";

    /// <summary>The prefix as <c>schedule:list</c> shows it and mutex names hash it (Laravel's <c>php artisan</c>).</summary>
    public string NormalizedPrefix { get; set; } = "artisan";

    /// <summary>The scheduled events, in definition order.</summary>
    public IReadOnlyList<ScheduledEvent> Events()
    {
        lock (_gate)
            return [.. _events];
    }

    // ----- Defining -----

    /// <summary>
    /// Schedules an Artisan command line (<c>"emails:send --force"</c>), with optional parameters appended as Laravel's
    /// <c>compileParameters</c> does: numeric keys are positional, <c>--option</c> keys become <c>--option=value</c>.
    /// </summary>
    public ScheduledEvent Command(string command, IEnumerable<KeyValuePair<string, object?>>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Exec(CommandPrefix + " " + command, parameters, ScheduledEventKind.Command);
    }

    /// <summary>Schedules the command class <typeparamref name="TCommand"/> by its name, with its description.</summary>
    public ScheduledEvent Command<TCommand>(IEnumerable<KeyValuePair<string, object?>>? parameters = null) where TCommand : Cli.Command
    {
        var descriptor = Descriptors().FirstOrDefault(static d => d.Type == typeof(TCommand))
            ?? throw new InvalidOperationException($"{typeof(TCommand).Name} is not a registered command: give it a [Signature] attribute.");
        return Command(descriptor.Name, parameters).Describe(descriptor.Description);
    }

    /// <summary>Schedules a shell command (Laravel's <c>exec</c>).</summary>
    public ScheduledEvent Exec(string command, IEnumerable<KeyValuePair<string, object?>>? parameters = null)
        => Exec(command, parameters, ScheduledEventKind.Exec);

    private ScheduledEvent Exec(string command, IEnumerable<KeyValuePair<string, object?>>? parameters, ScheduledEventKind kind)
    {
        var list = parameters?.ToList();
        if (list is { Count: > 0 })
            command += " " + CompileParameters(list);
        return Add(new ScheduledEvent(this, kind, command, null, DefaultTimezone));
    }

    /// <summary>Schedules a delegate (Laravel's <c>call</c>); returning <c>false</c> counts as a failure.</summary>
    public ScheduledEvent Call(Func<IServiceProvider, CancellationToken, ValueTask<object?>> callback, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(new ScheduledEvent(this, ScheduledEventKind.Callback, null, callback, DefaultTimezone, Location(file, line)));
    }

    /// <summary>Schedules an action.</summary>
    public ScheduledEvent Call(Action callback, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Call((_, _) => { callback(); return ValueTask.FromResult<object?>(null); }, file, line);
    }

    /// <summary>Schedules an asynchronous delegate.</summary>
    public ScheduledEvent Call(Func<IServiceProvider, CancellationToken, Task> callback, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Call(async (services, ct) => { await callback(services, ct).ConfigureAwait(false); return null; }, file, line);
    }

    /// <summary>
    /// Schedules a job (Laravel's <c>job</c>): each run creates it with <paramref name="factory"/> and dispatches it — to the
    /// queue for an <see cref="IShouldQueue"/> job (on <paramref name="queue"/>/<paramref name="connection"/> when given), now
    /// otherwise. The task is named after the job class.
    /// </summary>
    public ScheduledEvent Job<TJob>(Func<IServiceProvider, TJob> factory, string? queue = null, string? connection = null) where TJob : Job
    {
        ArgumentNullException.ThrowIfNull(factory);
        var scheduled = Add(new ScheduledEvent(this, ScheduledEventKind.Callback, null, async (services, ct) =>
        {
            var job = factory(services);
            if (queue is not null)
                job.QueueName = queue;
            if (connection is not null)
                job.QueueConnection = connection;
            await using var scope = services.CreateAsyncScope();
            var bus = scope.ServiceProvider.GetRequiredService<IBus>();
            if (job is IShouldQueue)
                await bus.DispatchToQueueAsync(job, ct).ConfigureAwait(false);
            else
                await bus.DispatchNowAsync(job).ConfigureAwait(false);
            return null;
        }, DefaultTimezone));
        return scheduled.Name(typeof(TJob).FullName ?? typeof(TJob).Name);
    }

    /// <summary>
    /// Laravel's schedule groups: <paramref name="attributes"/> (frequencies, constraints) apply to every event
    /// <paramref name="events"/> defines.
    /// </summary>
    public void Group(Func<ScheduledEvent, ScheduledEvent> attributes, Action<Schedule> events)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        ArgumentNullException.ThrowIfNull(events);
        _groups.Add(attributes);
        try
        {
            events(this);
        }
        finally
        {
            _groups.RemoveAt(_groups.Count - 1);
        }
    }

    /// <summary>Attributes for the next event only (Laravel's <c>Schedule::daily()-&gt;command(...)</c> chains).</summary>
    public Schedule WithAttributes(Func<ScheduledEvent, ScheduledEvent> attributes)
    {
        _pending = attributes ?? throw new ArgumentNullException(nameof(attributes));
        return this;
    }

    /// <summary>Uses another cache store for the overlap and one-server locks.</summary>
    public Schedule UseCache(string store)
    {
        if (EventMutex is CacheEventMutex events)
            events.Store = store;
        if (SchedulingMutex is CacheSchedulingMutex scheduling)
            scheduling.Store = store;
        return this;
    }

    private ScheduledEvent Add(ScheduledEvent scheduled)
    {
        lock (_gate)
            _events.Add(scheduled);
        foreach (var group in _groups)
            group(scheduled);
        if (_pending is { } pending)
        {
            _pending = null;
            pending(scheduled);
        }
        return scheduled;
    }

    private string Location(string file, int line)
    {
        var path = file;
        var basePath = Paths.BasePath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (path.StartsWith(basePath, StringComparison.Ordinal))
            path = path[basePath.Length..];
        return path + ":" + line.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Laravel's <c>compileParameters</c>.</summary>
    public static string CompileParameters(IEnumerable<KeyValuePair<string, object?>> parameters)
    {
        var parts = new List<string>();
        foreach (var (key, raw) in parameters)
        {
            var positional = int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            if (raw is System.Collections.IEnumerable sequence and not string)
            {
                var values = sequence.Cast<object?>().Select(v => ScheduledEvent.EscapeArgument(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "")).ToList();
                if (key.StartsWith("--", StringComparison.Ordinal))
                    parts.AddRange(values.Select(v => key + "=" + v));
                else if (key.StartsWith('-'))
                    parts.AddRange(values.Select(v => key + " " + v));
                else
                    parts.AddRange(values);
                continue;
            }
            var value = raw switch
            {
                null => "",
                bool b => b ? "1" : "",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => raw.ToString() ?? "",
            };
            // is_numeric(true) is false, so PHP quotes a boolean: --force='1'.
            if (raw is bool || (!Php.IsNumeric(value) && !System.Text.RegularExpressions.Regex.IsMatch(value, "^(-.$|--.*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                value = ScheduledEvent.EscapeArgument(value);
            parts.Add(positional ? value : key + "=" + value);
        }
        return string.Join(' ', parts);
    }

    // ----- Running -----

    /// <summary>The events due now (Laravel's <c>dueEvents</c>).</summary>
    public IReadOnlyList<ScheduledEvent> DueEvents(IServiceProvider services, DateTimeOffset now)
        => Events().Where(e => e.IsDue(services, now)).ToList();

    /// <summary>True when this server takes the task's one-server lock for <paramref name="time"/> (cached per run).</summary>
    public async ValueTask<bool> ServerShouldRunAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default)
    {
        // Laravel caches by mutex name for one schedule:run process. The schedule here outlives a run (schedule:work ticks
        // in-process), so the answer is kept with the run's start time: a repeat in the same run reuses it, the next
        // minute's run asks again. One entry per event, so the cache does not grow.
        var name = @event.MutexName();
        lock (_gate)
        {
            if (_mutexCache.TryGetValue(name, out var known) && known.Time == time)
                return known.Created;
        }
        var created = await SchedulingMutex.CreateAsync(@event, time, ct).ConfigureAwait(false);
        lock (_gate)
            _mutexCache[name] = (time, created);
        return created;
    }

    internal Task TrackBackground(Task task)
    {
        lock (_gate)
            _background.Add(task);
        return task;
    }

    /// <summary>Waits for the tasks started with <c>RunInBackground</c>.</summary>
    public async Task WaitForBackgroundAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            pending = [.. _background];
            _background.Clear();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    internal DateTimeOffset Now(IServiceProvider services) => (services.GetService<TimeProvider>() ?? Clock).GetUtcNow();

    internal TimeZoneInfo ZoneFor(ScheduledEvent @event) => @event.Timezone is { } id ? ResolveZone(id) : AppZone;

    /// <summary>A zone by IANA or Windows id.</summary>
    public static TimeZoneInfo ResolveZone(string id)
        => id is "UTC" or "utc" ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(id);

    internal bool IsDownForMaintenance(IServiceProvider services) => services.GetService<IMaintenanceMode>()?.Active() ?? false;

    internal string EnvironmentName(IServiceProvider services)
        => services.GetService<ApplicationEnvironment>()?.Name ?? services.GetService<ConfigRepository>()?.Get("app.env") as string ?? "production";

    /// <summary>Replaces the command prefix with the normalised one (Laravel's <c>normalizeCommand</c>).</summary>
    public string NormalizeCommand(string command)
        => CommandPrefix == NormalizedPrefix ? command : command.Replace(CommandPrefix, NormalizedPrefix, StringComparison.Ordinal);

    internal string StripPrefix(string command)
    {
        if (command.StartsWith(CommandPrefix + " ", StringComparison.Ordinal))
            return command[(CommandPrefix.Length + 1)..];
        return command;
    }

    internal IEnumerable<CommandDescriptor> Descriptors()
        => CommandRegistry.All.Concat(_services.GetServices<CommandDescriptor>());

    internal static void Report(IServiceProvider services, Exception exception)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Scheduling");
        if (logger is not null)
            logger.LogError(exception, "A scheduled task failed.");
        else
            System.Console.Error.WriteLine(exception);
    }

    private sealed class NullEventMutex : IEventMutex
    {
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);

        public ValueTask<bool> CreateAsync(ScheduledEvent @event, CancellationToken ct = default)
        {
            lock (_held)
                return ValueTask.FromResult(_held.Add(@event.MutexName()));
        }

        public ValueTask<bool> ExistsAsync(ScheduledEvent @event, CancellationToken ct = default)
        {
            lock (_held)
                return ValueTask.FromResult(_held.Contains(@event.MutexName()));
        }

        public ValueTask ForgetAsync(ScheduledEvent @event, CancellationToken ct = default)
        {
            lock (_held)
                _held.Remove(@event.MutexName());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NullSchedulingMutex : ISchedulingMutex
    {
        public ValueTask<bool> CreateAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default) => ValueTask.FromResult(true);

        public ValueTask<bool> ExistsAsync(ScheduledEvent @event, DateTimeOffset time, CancellationToken ct = default) => ValueTask.FromResult(false);
    }
}
