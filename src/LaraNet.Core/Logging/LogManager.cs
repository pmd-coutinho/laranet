using System.Collections.Concurrent;
using System.Globalization;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Logging;

/// <summary>
/// M25: Laravel's <c>LogManager</c>: the channels of <c>config/logging.php</c> (<c>logging.default</c>,
/// <c>logging.channels.*</c>) built on first use, stacks, on-demand channels, and the log context helpers
/// (<see cref="WithContext"/>, <see cref="ShareContext"/>).
/// </summary>
/// <remarks>
/// Drivers: <c>single</c>, <c>daily</c>, <c>stack</c>, <c>syslog</c>, <c>errorlog</c> (standard error, where PHP's
/// error_log goes under a server), <c>monolog</c> with Monolog's <c>StreamHandler</c> on <c>php://stderr</c> or
/// <c>php://stdout</c> (Laravel's <c>stderr</c> channel) or <c>NullHandler</c> (the <c>null</c> channel), and
/// <c>custom</c> drivers registered with <see cref="Extend"/>. <c>slack</c>, <c>papertrail</c> and other Monolog
/// handlers are documented only: using one throws, and the emergency channel takes the record.
/// <para>Context added with <see cref="WithContext"/> and <see cref="ShareContext"/> belongs to the current request or
/// job, as Laravel's does to a PHP request: it never reaches the next one.</para>
/// </remarks>
public sealed class LogManager : IDisposable
{
    private static LogManager? s_current;
    private readonly ConfigRepository? _config;
    private readonly string _environment;
    private readonly string _storagePath;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, ResolvedChannel> _channels = new(StringComparer.Ordinal);

    /// <summary>The local syslog socket the <c>syslog</c> driver writes to (tests point it elsewhere).</summary>
    internal string SyslogSocketPath { get; init; } = "/dev/log";

    /// <summary>Optional event dispatcher for <see cref="MessageLogged"/> notifications.</summary>
    public IEventDispatcher? Events { get; set; }

    private readonly ConcurrentDictionary<string, Func<IReadOnlyDictionary<string, object?>, IReadOnlyList<ILogHandler>>> _custom = new(StringComparer.Ordinal);

    /// <param name="config">The configuration; Laravel's default <c>logging.php</c> where it has no <c>logging</c> keys.</param>
    /// <param name="environment">The environment name, which records carry as their channel (<c>production.ERROR</c>).</param>
    /// <param name="storagePath">Laravel's <c>storage_path()</c>, for the default file paths.</param>
    /// <param name="time">The clock.</param>
    public LogManager(ConfigRepository? config = null, string? environment = null, string? storagePath = null, TimeProvider? time = null)
    {
        _config = config;
        _environment = environment ?? config?.Get("app.env") as string ?? "production";
        _storagePath = storagePath ?? new ApplicationPaths().StoragePath;
        _time = time ?? TimeProvider.System;
        Volatile.Write(ref s_current, this);
    }

    /// <summary>The manager the <see cref="Log"/> facade uses: the one built last (each application builds one).</summary>
    public static LogManager Current
    {
        get => Volatile.Read(ref s_current) ?? new LogManager();
        set => Volatile.Write(ref s_current, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary><c>logging.default</c> (<c>LOG_CHANNEL</c>, else <c>stack</c>).</summary>
    public string DefaultChannelName => _config?.Get("logging.default") as string ?? Env.String("LOG_CHANNEL") ?? "stack";

    /// <summary>The default channel (<c>Log::driver()</c>).</summary>
    public LogChannel Channel() => Channel(DefaultChannelName);

    /// <summary><c>Log::channel($name)</c>.</summary>
    public LogChannel Channel(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return new LogChannel(this, name, _channels.GetOrAdd(name, Resolve));
    }

    /// <summary><c>Log::stack([...])</c>: a channel writing to each of <paramref name="channels"/>.</summary>
    public LogChannel Stack(IEnumerable<string> channels, string? name = null)
    {
        var handlers = channels.SelectMany(c => _channels.GetOrAdd(c, Resolve).Handlers).ToArray();
        var key = "ondemand:stack:" + string.Join(",", channels);
        return new LogChannel(this, key, new ResolvedChannel(name ?? _environment, handlers, ReplacePlaceholders: false, IgnoreExceptions: false));
    }

    /// <summary><c>Log::build([...])</c>: an on-demand channel from configuration given in code.</summary>
    public LogChannel Build(IReadOnlyDictionary<string, object?> config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new LogChannel(this, "ondemand", Create("ondemand", config));
    }

    /// <summary><c>Log::extend($driver, ...)</c>: a <c>custom</c> driver (<c>'driver' =&gt; 'custom', 'via' =&gt; name</c>) or a new driver name.</summary>
    public LogManager Extend(string driver, Func<IReadOnlyDictionary<string, object?>, IReadOnlyList<ILogHandler>> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(driver);
        _custom[driver] = factory ?? throw new ArgumentNullException(nameof(factory));
        foreach (var name in _channels.Keys)
            _channels.TryRemove(name, out _);
        return this;
    }

    /// <summary>
    /// <c>Log::withContext()</c>: context every later record of the default channel carries, for the rest of the
    /// current request or job.
    /// </summary>
    public LogManager WithContext(IReadOnlyDictionary<string, object?> context)
    {
        Channel().WithContext(context);
        return this;
    }

    /// <summary><c>Log::withoutContext()</c>: drops the default channel's context (only <paramref name="keys"/> when given).</summary>
    public LogManager WithoutContext(params string[] keys)
    {
        Channel().WithoutContext(keys);
        return this;
    }

    /// <summary>
    /// <c>Log::shareContext()</c>: context for every channel, those used already and those used later, for the rest
    /// of the current request or job.
    /// </summary>
    public LogManager ShareContext(IReadOnlyDictionary<string, object?> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var state = LogContextState.Current;
        foreach (var (key, value) in context)
            state.Shared[key] = value;
        foreach (var channel in state.Channels.Values)
        {
            foreach (var (key, value) in context)
                channel[key] = value;
        }
        return this;
    }

    /// <summary><c>Log::sharedContext()</c>.</summary>
    public IReadOnlyDictionary<string, object?> SharedContext() => LogContextState.Peek?.Shared ?? EmptyContext;

    /// <summary><c>Log::flushSharedContext()</c>.</summary>
    public LogManager FlushSharedContext()
    {
        LogContextState.Peek?.Shared.Clear();
        return this;
    }

    internal static readonly IReadOnlyDictionary<string, object?> EmptyContext = new Dictionary<string, object?>();

    internal DateTimeOffset Now => _time.GetUtcNow();

    private ResolvedChannel Resolve(string name)
    {
        var config = _config?.Get("logging.channels." + name) as IReadOnlyDictionary<string, object?> ?? DefaultChannels(name);
        if (config is null)
            return Emergency($"Log [{name}] is not defined.");
        try
        {
            return Create(name, config);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return Emergency(error.Message);
        }
    }

    /// <summary>
    /// Laravel's emergency logger: when a channel cannot be built, records go to <c>logging.channels.emergency.path</c>
    /// (<c>storage/logs/laravel.log</c>), after a line saying why.
    /// </summary>
    private ResolvedChannel Emergency(string reason)
    {
        var path = _config?.Get("logging.channels.emergency.path") as string ?? Path.Combine(_storagePath, "logs", "laravel.log");
        var handler = new FileLogHandler(path, LogSeverity.Debug);
        handler.Write(new LogRecord(Now, "laravel", LogSeverity.Emergency, "Unable to create configured logger. Using emergency logger.",
            new Dictionary<string, object?> { ["exception"] = reason }, EmptyContext));
        return new ResolvedChannel("laravel", [handler], ReplacePlaceholders: false, IgnoreExceptions: false);
    }

    private ResolvedChannel Create(string name, IReadOnlyDictionary<string, object?> config)
    {
        var channelName = config.GetValueOrDefault("name") as string ?? _environment;
        var placeholders = Truthy(config.GetValueOrDefault("replace_placeholders"));
        var driver = config.GetValueOrDefault("driver") as string ?? throw new InvalidOperationException($"Log [{name}] is not defined.");
        if (driver == "custom" && config.GetValueOrDefault("via") is string via && _custom.TryGetValue(via, out var viaFactory))
            return new ResolvedChannel(channelName, viaFactory(config), placeholders, IgnoreExceptions: false);
        if (_custom.TryGetValue(driver, out var factory))
            return new ResolvedChannel(channelName, factory(config), placeholders, IgnoreExceptions: false);

        var level = LogSeverities.Parse(config.GetValueOrDefault("level") as string);
        var permission = config.GetValueOrDefault("permission") is long mode ? (UnixFileMode?)(UnixFileMode)mode : null;
        ILogHandler[] handlers = driver switch
        {
            "single" => [new FileLogHandler(PathOf(config), level, permission: permission)],
            "daily" => [new DailyFileLogHandler(PathOf(config), (int)Integer(config.GetValueOrDefault("days"), 7), level, _time, permission: permission)],
            "stack" => StackHandlers(name, config),
            // Laravel's createSyslogDriver: Str::snake(app.name, '-') as the ident, and its default line formatter.
            "syslog" => [new SyslogLogHandler(Validation.RuleSyntax.Snake(_config?.Get("app.name") as string ?? "Laravel", '-'),
                SyslogLogHandler.Facility(Facility(config.GetValueOrDefault("facility"))), level, SyslogSocketPath, static r => LineFormatter.Format(r))],
            "errorlog" => [new StreamLogHandler(Console.Error, level)],
            "monolog" => MonologHandlers(name, config, level),
            "slack" or "papertrail" => throw new NotSupportedException($"The [{driver}] log driver is documented only in LaraNet; register a handler with LogManager.Extend(\"{driver}\", ...)."),
            _ => throw new InvalidOperationException($"Driver [{driver}] is not supported."),
        };
        // A stack takes its channels' processors too (Laravel's createStackDriver), so a channel's
        // replace_placeholders applies to every record of the stack.
        if (driver == "stack")
            placeholders |= StackChannels(name, config).Any(c => _channels.GetOrAdd(c, Resolve).ReplacePlaceholders);
        return new ResolvedChannel(channelName, handlers, placeholders, driver == "stack" && Truthy(config.GetValueOrDefault("ignore_exceptions")));
    }

    private ILogHandler[] StackHandlers(string name, IReadOnlyDictionary<string, object?> config)
        => StackChannels(name, config).SelectMany(c => _channels.GetOrAdd(c, Resolve).Handlers).ToArray();

    private static IEnumerable<string> StackChannels(string name, IReadOnlyDictionary<string, object?> config)
    {
        var channels = config.GetValueOrDefault("channels") switch
        {
            IEnumerable<object?> list => list.OfType<string>().ToArray(),
            string s => s.Split(','),
            _ => [],
        };
        return channels.Where(c => c != name);
    }

    private static ILogHandler[] MonologHandlers(string name, IReadOnlyDictionary<string, object?> config, LogSeverity level)
    {
        var handler = config.GetValueOrDefault("handler") as string ?? string.Empty;
        if (handler.EndsWith("NullHandler", StringComparison.Ordinal))
            return [NullLogHandler.Instance];
        if (handler.EndsWith("StreamHandler", StringComparison.Ordinal))
        {
            var with = config.GetValueOrDefault("handler_with") as IReadOnlyDictionary<string, object?> ?? config.GetValueOrDefault("with") as IReadOnlyDictionary<string, object?>;
            return (with?.GetValueOrDefault("stream") as string) switch
            {
                "php://stderr" => [new StreamLogHandler(Console.Error, level)],
                "php://stdout" or "php://output" => [new StreamLogHandler(Console.Out, level)],
                string path => [new FileLogHandler(path, level)],
                null => throw new InvalidOperationException($"Log [{name}]: StreamHandler needs handler_with.stream."),
            };
        }
        throw new NotSupportedException($"Log [{name}]: the Monolog handler [{handler}] is documented only in LaraNet; register one with LogManager.Extend.");
    }

    private string PathOf(IReadOnlyDictionary<string, object?> config)
        => config.GetValueOrDefault("path") as string ?? Path.Combine(_storagePath, "logs", "laravel.log");

    private static string? Facility(object? value) => value switch
    {
        string s => s,
        long l => l switch { 8 => "LOG_USER", 24 => "LOG_DAEMON", >= 128 and <= 184 when l % 8 == 0 => "LOG_LOCAL" + ((l - 128) / 8).ToString(CultureInfo.InvariantCulture), _ => "LOG_USER" },
        _ => null,
    };

    private static long Integer(object? value, long fallback) => value switch
    {
        long l => l,
        double d => (long)d,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => fallback,
    };

    private static bool Truthy(object? value) => value is true or "true" or "1" or 1L;

    /// <summary>Laravel 12's <c>config/logging.php</c> channels, for an application without its own.</summary>
    private IReadOnlyDictionary<string, object?>? DefaultChannels(string name)
    {
        var level = Env.String("LOG_LEVEL") ?? "debug";
        var path = Path.Combine(_storagePath, "logs", "laravel.log");
        return name switch
        {
            "stack" => new Dictionary<string, object?> { ["driver"] = "stack", ["channels"] = (Env.String("LOG_STACK") ?? "single").Split(',').Cast<object?>().ToList(), ["ignore_exceptions"] = false },
            "single" => new Dictionary<string, object?> { ["driver"] = "single", ["path"] = path, ["level"] = level, ["replace_placeholders"] = true },
            "daily" => new Dictionary<string, object?> { ["driver"] = "daily", ["path"] = path, ["level"] = level, ["days"] = Integer(Env.String("LOG_DAILY_DAYS"), 14), ["replace_placeholders"] = true },
            "stderr" => new Dictionary<string, object?> { ["driver"] = "monolog", ["level"] = level, ["handler"] = "Monolog\\Handler\\StreamHandler", ["handler_with"] = new Dictionary<string, object?> { ["stream"] = "php://stderr" }, ["replace_placeholders"] = true },
            "syslog" => new Dictionary<string, object?> { ["driver"] = "syslog", ["level"] = level, ["facility"] = Env.String("LOG_SYSLOG_FACILITY") ?? "LOG_USER", ["replace_placeholders"] = true },
            "errorlog" => new Dictionary<string, object?> { ["driver"] = "errorlog", ["level"] = level, ["replace_placeholders"] = true },
            "null" => new Dictionary<string, object?> { ["driver"] = "monolog", ["handler"] = "Monolog\\Handler\\NullHandler" },
            "emergency" => new Dictionary<string, object?> { ["driver"] = "single", ["path"] = path },
            _ => null,
        };
    }

    public void Dispose()
    {
        foreach (var channel in _channels.Values)
        {
            foreach (var handler in channel.Handlers)
                (handler as IDisposable)?.Dispose();
        }
        _channels.Clear();
    }

    internal sealed record ResolvedChannel(string Name, IReadOnlyList<ILogHandler> Handlers, bool ReplacePlaceholders, bool IgnoreExceptions)
    {
        public LogSeverity MinimumLevel { get; } = Handlers.Count == 0 ? LogSeverity.Emergency + 1 : Handlers.Min(static h => h.Level);
    }
}

/// <summary>
/// One channel (Laravel's <c>Illuminate\Log\Logger</c>): writes records with the channel's context, the call's
/// context, and the current <see cref="Context"/> (never its hidden values) as <c>extra</c>.
/// </summary>
public sealed class LogChannel
{
    private readonly LogManager _manager;
    private readonly string _key;
    private readonly LogManager.ResolvedChannel _channel;
    [ThreadStatic]
    private static bool t_dispatching;

    internal LogChannel(LogManager manager, string key, LogManager.ResolvedChannel channel)
    {
        _manager = manager;
        _key = key;
        _channel = channel;
    }

    /// <summary>The name records carry.</summary>
    public string Name => _channel.Name;

    /// <summary>The lowest level any of the channel's handlers writes.</summary>
    public LogSeverity MinimumLevel => _channel.MinimumLevel;

    /// <summary><c>withContext()</c>: for the rest of the current request or job.</summary>
    public LogChannel WithContext(IReadOnlyDictionary<string, object?> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var own = LogContextState.Current.ChannelContext(_key);
        foreach (var (key, value) in context)
            own[key] = value;
        return this;
    }

    /// <summary><c>withoutContext()</c>: all of the channel's context, or only <paramref name="keys"/>.</summary>
    public LogChannel WithoutContext(params string[] keys)
    {
        if (LogContextState.Peek is not { } state)
            return this;
        var own = state.ChannelContext(_key);
        if (keys.Length == 0)
            own.Clear();
        foreach (var key in keys)
            own.Remove(key);
        return this;
    }

    /// <summary>The channel's context in the current request or job.</summary>
    public IReadOnlyDictionary<string, object?> SharedContext() => LogContextState.Peek?.ChannelContextOrNull(_key) ?? LogManager.EmptyContext;

    public void Emergency(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Emergency, message, context);
    public void Alert(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Alert, message, context);
    public void Critical(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Critical, message, context);
    public void Error(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Error, message, context);
    public void Warning(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Warning, message, context);
    public void Notice(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Notice, message, context);
    public void Info(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Info, message, context);
    public void Debug(string message, IReadOnlyDictionary<string, object?>? context = null) => Write(LogSeverity.Debug, message, context);

    /// <summary><c>log($level, ...)</c>.</summary>
    public void Log(LogSeverity level, string message, IReadOnlyDictionary<string, object?>? context = null) => Write(level, message, context);

    /// <summary>Writes a record at <paramref name="level"/> to every handler that takes it.</summary>
    public void Write(LogSeverity level, string message, IReadOnlyDictionary<string, object?>? context = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (level < _channel.MinimumLevel)
            return;
        IReadOnlyDictionary<string, object?> merged;
        var own = LogContextState.Peek?.ChannelContextOrNull(_key) ?? LogContextState.Peek?.Shared;
        if (own is { Count: > 0 })
        {
            var combined = new Dictionary<string, object?>(own, StringComparer.Ordinal);
            if (context is not null)
            {
                foreach (var (key, value) in context)
                    combined[key] = value;
            }
            merged = combined;
        }
        else
        {
            merged = context ?? LogManager.EmptyContext;
        }

        // Laravel's ContextLogProcessor: Context::all() as extra. Hidden values never.
        var extra = Logging.Context.Peek is { } current && current.All().Count > 0
            ? new Dictionary<string, object?>(current.All(), StringComparer.Ordinal)
            : LogManager.EmptyContext;
        var text = _channel.ReplacePlaceholders ? LineFormatter.ReplacePlaceholders(message, merged) : message;
        var record = new LogRecord(_manager.Now, _channel.Name, level, text, merged, extra);
        if (_manager.Events is { } events && events.HasListeners<MessageLogged>() && !t_dispatching)
        {
            t_dispatching = true;
            try
            {
                events.Dispatch(new MessageLogged(level, text, merged, extra, _channel.Name, record.Time));
            }
            catch
            {
                // Observability must never break logging.
            }
            finally
            {
                t_dispatching = false;
            }
        }
        foreach (var handler in _channel.Handlers)
        {
            if (level < handler.Level)
                continue;
            if (!_channel.IgnoreExceptions)
            {
                handler.Write(record);
                continue;
            }
            try
            {
                handler.Write(record);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // ignore_exceptions: a failing handler does not stop the others.
            }
        }
    }
}

/// <summary>The request's or job's log context (<c>withContext</c>, <c>shareContext</c>), kept beside its <see cref="Context"/>.</summary>
internal sealed class LogContextState
{
    public Dictionary<string, object?> Shared { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, object?>> Channels { get; } = new(StringComparer.Ordinal);

    public static LogContextState Current => Context.Current.LogState ??= new LogContextState();

    public static LogContextState? Peek => Context.Peek?.LogState;

    public Dictionary<string, object?> ChannelContext(string channel)
    {
        if (!Channels.TryGetValue(channel, out var context))
            Channels[channel] = context = new Dictionary<string, object?>(Shared, StringComparer.Ordinal);
        return context;
    }

    public Dictionary<string, object?>? ChannelContextOrNull(string channel)
        => Channels.TryGetValue(channel, out var context) ? context : Shared.Count > 0 ? Shared : null;
}

/// <summary>M25: Laravel's <c>Log</c> facade, over <see cref="LogManager.Current"/>.</summary>
public static class Log
{
    /// <summary><c>Log::channel()</c>.</summary>
    public static LogChannel Channel(string? name = null) => name is null ? LogManager.Current.Channel() : LogManager.Current.Channel(name);

    /// <summary><c>Log::stack()</c>.</summary>
    public static LogChannel Stack(IEnumerable<string> channels, string? name = null) => LogManager.Current.Stack(channels, name);

    /// <summary><c>Log::build()</c>.</summary>
    public static LogChannel Build(IReadOnlyDictionary<string, object?> config) => LogManager.Current.Build(config);

    /// <inheritdoc cref="LogManager.WithContext"/>
    public static LogManager WithContext(IReadOnlyDictionary<string, object?> context) => LogManager.Current.WithContext(context);

    /// <inheritdoc cref="LogManager.WithoutContext"/>
    public static LogManager WithoutContext(params string[] keys) => LogManager.Current.WithoutContext(keys);

    /// <inheritdoc cref="LogManager.ShareContext"/>
    public static LogManager ShareContext(IReadOnlyDictionary<string, object?> context) => LogManager.Current.ShareContext(context);

    /// <inheritdoc cref="LogManager.SharedContext"/>
    public static IReadOnlyDictionary<string, object?> SharedContext() => LogManager.Current.SharedContext();

    /// <inheritdoc cref="LogManager.FlushSharedContext"/>
    public static LogManager FlushSharedContext() => LogManager.Current.FlushSharedContext();

    public static void Emergency(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Emergency(message, context);
    public static void Alert(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Alert(message, context);
    public static void Critical(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Critical(message, context);
    public static void Error(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Error(message, context);
    public static void Warning(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Warning(message, context);
    public static void Notice(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Notice(message, context);
    public static void Info(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Info(message, context);
    public static void Debug(string message, IReadOnlyDictionary<string, object?>? context = null) => Channel().Debug(message, context);
}

/// <summary>
/// M25: sends every <see cref="ILogger"/> record (the framework's and the application's) to the default Laravel
/// channel, so <c>config/logging.php</c> decides where they go, with the current <see cref="Context"/> as extra. The
/// message is formatted by Microsoft.Extensions.Logging; its structured values become the record's context.
/// </summary>
public sealed class LogChannelLoggerProvider(LogManager manager) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ChannelLogger(manager);

    public void Dispose()
    {
    }

    private sealed class ChannelLogger(LogManager manager) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel)
            => logLevel != LogLevel.None && LogSeverities.FromLogLevel(logLevel) >= manager.Channel().MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            Dictionary<string, object?>? context = null;
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                foreach (var (key, value) in values)
                {
                    if (key == "{OriginalFormat}")
                        continue;
                    (context ??= new Dictionary<string, object?>(StringComparer.Ordinal))[key] = value;
                }
            }
            if (exception is not null)
                (context ??= new Dictionary<string, object?>(StringComparer.Ordinal))["exception"] = exception;
            manager.Channel().Write(LogSeverities.FromLogLevel(logLevel), formatter(state, exception), context);
        }
    }
}

/// <summary>Registration for Laravel's log channels.</summary>
public static class LoggingServiceCollectionExtensions
{
    /// <summary>
    /// M25: Laravel's logging: <see cref="LogManager"/> over the <c>logging</c> configuration (Laravel's defaults where
    /// it has none) and a <see cref="LogChannelLoggerProvider"/>, so <c>ILogger</c> records go to the default channel
    /// too. The <see cref="Log"/> facade uses this application's manager.
    /// </summary>
    public static IServiceCollection AddLogChannels(this IServiceCollection services, Action<LogManager>? configure = null)
    {
        services.TryAddSingleton(sp =>
        {
            var manager = new LogManager(
                sp.GetService<ConfigRepository>(),
                sp.GetService<ApplicationEnvironment>()?.Name,
                sp.GetService<ApplicationPaths>()?.StoragePath,
                sp.GetService<TimeProvider>())
            {
                Events = sp.GetService<IEventDispatcher>(),
            };
            configure?.Invoke(manager);
            return manager;
        });
        services.AddLogging();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, LogChannelLoggerProvider>());
        return services;
    }
}
