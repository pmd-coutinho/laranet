using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Maintenance;
using LaraNet.Core.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Hosting;

/// <summary>M22: configuration, the console, the scheduler and maintenance mode on the application builder.</summary>
public sealed partial class ApplicationBuilder
{
    private string? _basePath;
    private IEnvironmentStore? _environmentStore;
    private bool _loadEnvironmentFile;
    private readonly List<(string Name, Func<ConfigTree> Define)> _configFiles = [];
    private readonly List<CommandDescriptor> _commands = [];
    private readonly List<Action<Schedule>> _schedules = [];
    private Action<MaintenanceOptions>? _maintenance;
    private bool _maintenanceEnabled = true;

    /// <summary>
    /// The application's root (<c>base_path()</c>): where <c>.env</c>, <c>storage/</c> and <c>bootstrap/cache/</c> are. The
    /// default is <c>LARANET_BASE_PATH</c>, else the current directory.
    /// </summary>
    public ApplicationBuilder WithBasePath(string basePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(basePath);
        _basePath = basePath;
        return this;
    }

    /// <summary>
    /// Where <c>.env</c> values go and <c>env()</c> reads: the process environment by default. Tests give an
    /// <see cref="InMemoryEnvironmentStore"/> so they do not change the process.
    /// </summary>
    public ApplicationBuilder WithEnvironmentStore(IEnvironmentStore store)
    {
        _environmentStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// Loads <c>.env</c> (and <c>.env.{APP_ENV}</c>) from the base path with phpdotenv's rules, as Laravel does; a missing
    /// file is not an error, an invalid one is. Off by default: many .NET repositories keep a docker-compose <c>.env</c>
    /// that is not valid phpdotenv (an unquoted space), and loading it would stop an existing application from starting.
    /// </summary>
    public ApplicationBuilder WithEnvironmentFile()
    {
        _loadEnvironmentFile = true;
        return this;
    }

    /// <summary>Adds a configuration file (<c>config/{name}.php</c>) whose values <paramref name="define"/> builds from <c>Env</c>.</summary>
    public ApplicationBuilder WithConfigFile(string name, Func<ConfigTree> define)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(define);
        _configFiles.Add((name, define));
        return this;
    }

    /// <summary>Adds commands (generated <c>[Signature]</c> commands register themselves; these are extra ones).</summary>
    public ApplicationBuilder WithCommands(params CommandDescriptor[] commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _commands.AddRange(commands);
        return this;
    }

    /// <summary>A closure command (Laravel's <c>Artisan::command</c> in <c>routes/console.php</c>).</summary>
    public ApplicationBuilder WithCommand(string signature, Func<ClosureCommand, Task<int>> handler, string description = "")
    {
        ArgumentNullException.ThrowIfNull(handler);
        _commands.Add(CommandDescriptor.Parse(signature, _ => new ClosureCommand(handler), description));
        return this;
    }

    /// <summary>Defines the scheduled tasks (Laravel's <c>withSchedule</c>).</summary>
    public ApplicationBuilder WithSchedule(Action<Schedule> define)
    {
        ArgumentNullException.ThrowIfNull(define);
        _schedules.Add(define);
        return this;
    }

    /// <summary>
    /// Configures maintenance mode. While the application is down (<c>artisan down</c>), Laravel's
    /// <c>PreventRequestsDuringMaintenance</c>, first in the pipeline, answers requests with 503, letting through the paths
    /// in <see cref="MaintenanceOptions.Except"/>. It is on by default, as in Laravel; this adds options.
    /// </summary>
    public ApplicationBuilder WithMaintenanceMode(Action<MaintenanceOptions>? configure = null)
    {
        _maintenanceEnabled = true;
        _maintenance += configure;
        return this;
    }

    /// <summary>
    /// Leaves the maintenance middleware out of the pipeline: <c>down</c> then stops queue workers and the scheduler but
    /// not requests, and says so.
    /// </summary>
    public ApplicationBuilder WithoutMaintenanceMode()
    {
        _maintenanceEnabled = false;
        return this;
    }

    // Runs before the providers register: loads .env and the configuration, then registers the console services.
    private ConsoleSetup BootstrapConsole(AppConfig config, string[]? args, IServiceCollection services, List<string>? deferredErrors)
    {
        var paths = new ApplicationPaths(_basePath);
        var store = _environmentStore ?? ProcessEnvironmentStore.Instance;
        ConfigRepository repository;
        ConfigurationState state;
        try
        {
            (repository, state) = ConfigurationBootstrapper.Bootstrap(paths, store, args, config, _configFiles, _loadEnvironmentFile);
        }
        catch (InvalidOperationException error) when (deferredErrors is not null)
        {
            deferredErrors.Add(error.Message);
            repository = new ConfigRepository();
            state = new ConfigurationState { CachedConfigPath = paths.CachedConfigPath, Environment = "production", Error = error.Message, LoadsEnvironmentFile = _loadEnvironmentFile };
        }
        config.Repository = repository;

        services.AddSingleton(paths);
        services.AddSingleton(repository);
        services.AddSingleton(state);
        services.AddSingleton(new ApplicationEnvironment(state.Environment));
        var configFiles = _configFiles.ToArray();
        var loadFile = _loadEnvironmentFile;
        // config:cache clears the cache first, so this reads .env and the configuration files.
        services.AddSingleton(new ConfigurationReloader(() => ConfigurationBootstrapper.Bootstrap(paths, store, args, config, configFiles, loadFile).Repository));
        var errors = new RouteValidationErrors();
        services.AddSingleton(errors);

        var commands = _commands.ToArray();
        // The framework's own commands, by instance: an application command with the same name replaces one in Artisan,
        // and is then not a framework command for the startup-check allow-list.
        var builtIns = new FrameworkCommandSet([.. FrameworkCommands.All(), .. ScheduleCommands.All(), RouteListCommand.Descriptor(), .. MakeCommands.All()]);
        services.AddSingleton(builtIns);
        services.TryAddSingleton(sp => new Artisan(sp,
        [
            .. builtIns.Descriptors,
            .. CommandRegistry.All,
            .. sp.GetServices<CommandDescriptor>(),
            .. commands,
        ]));

        var schedules = _schedules.ToArray();
        services.TryAddSingleton(sp =>
        {
            var schedule = new Schedule(sp);
            foreach (var define in schedules)
                define(schedule);
            return schedule;
        });

        services.TryAddSingleton<IMaintenanceMode>(sp =>
        {
            var driver = repository.Get("app.maintenance.driver") as string ?? "file";
            return driver == "cache"
                ? new CacheMaintenanceMode(sp.GetRequiredService<CacheManager>(), repository.Get("app.maintenance.store") as string)
                : new FileMaintenanceMode(paths);
        });

        Func<IServiceProvider, IMiddleware>? maintenance = null;
        if (_maintenanceEnabled)
        {
            var options = new MaintenanceOptions();
            _maintenance?.Invoke(options);
            services.TryAddSingleton(options);
            services.TryAddSingleton<PreventRequestsDuringMaintenance>();
            maintenance = MiddlewareFactory.For<PreventRequestsDuringMaintenance>();
        }
        return new ConsoleSetup(maintenance, errors);
    }

    private sealed record ConsoleSetup(Func<IServiceProvider, IMiddleware>? Maintenance, RouteValidationErrors Errors);
}

public sealed partial class Application
{
    /// <summary>
    /// True when <paramref name="args"/> name a console command: the first argument does not start with <c>-</c>
    /// (<c>migrate</c>, <c>route:list</c>, <c>queue:work</c>). Without one, <c>RunAsync(args)</c> starts the server.
    /// </summary>
    public static bool IsConsoleCommand(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Length > 0 && args[0].Length > 0 && args[0][0] != '-';
    }

    /// <summary>The environment the application runs in (<c>App::environment()</c>, <c>isLocal()</c>, <c>isProduction()</c>).</summary>
    public ApplicationEnvironment Environment => Services.GetRequiredService<ApplicationEnvironment>();

    /// <summary>The application's console (<c>artisan</c>).</summary>
    public Artisan Artisan => Services.GetRequiredService<Artisan>();

    /// <summary>Runs a command line on <see cref="Artisan"/> and returns its exit code.</summary>
    public Task<int> RunConsoleAsync(string[] args, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (Services.GetService<ConfigurationState>()?.Error is { } error)
        {
            System.Console.Error.WriteLine(error);
            return Task.FromResult(1);
        }
        // The startup checks apply to commands as they do to the server (queue:work exited on them before M22). Only the
        // commands that inspect or repair a broken application run despite them; route:list then reports them itself.
        if (ValidationErrors.Count > 0 && !RunsDespiteFailedChecks(args))
        {
            WriteValidationErrors(System.Console.Error);
            return Task.FromResult(1);
        }
        Configuration.StartupNotices.Report(Services, console: true);
        return Artisan.RunAsync(args, cancellationToken: ct);
    }

    // Commands that must work while the startup checks fail: listing and help, reading the routes and the environment,
    // generating a key, clearing a stale configuration cache, maintenance mode and the code generators.
    private static readonly HashSet<string> BrokenApplicationCommands = new(StringComparer.Ordinal)
    {
        "list", "help", "about", "env", "route:list", "key:generate", "config:clear", "down", "up", "stub:publish",
    };

    internal bool RunsDespiteFailedChecks(string[] args)
    {
        // The same test Artisan uses: --help or --version before "--" prints help or the version and runs nothing.
        if (Artisan.HasParameterOption(args, "--help", "-h", "--version", "-V"))
            return true;
        var index = Artisan.FirstArgument(args);
        if (index < 0)
            return true; // list
        CommandDescriptor descriptor;
        try
        {
            descriptor = Artisan.Find(args[index]);
        }
        catch (CommandNotFoundException)
        {
            return true; // Artisan reports the unknown command.
        }
        // Only the framework's own commands: an application's make:invoices or down is checked like any other command.
        return (Artisan.IsBuiltIn(descriptor) || Services.GetService<FrameworkCommandSet>()?.Contains(descriptor) == true)
            && (BrokenApplicationCommands.Contains(descriptor.Name) || descriptor.Name.StartsWith("make:", StringComparison.Ordinal));
    }
}

/// <summary>The command descriptors the framework registers itself, compared by instance.</summary>
internal sealed class FrameworkCommandSet(IReadOnlyList<CommandDescriptor> descriptors)
{
    private readonly HashSet<CommandDescriptor> _set = new(descriptors, ReferenceEqualityComparer.Instance);

    public IReadOnlyList<CommandDescriptor> Descriptors { get; } = descriptors;

    public bool Contains(CommandDescriptor descriptor) => _set.Contains(descriptor);
}
