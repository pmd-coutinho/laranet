using LaraNet.Core.Configuration.DotEnv;

namespace LaraNet.Core.Configuration;

/// <summary>
/// The application's directories, as Laravel's <c>base_path()</c>, <c>storage_path()</c>, <c>config_path()</c> …: the
/// base path is the directory that holds <c>.env</c>, <c>bootstrap/cache</c> and <c>storage</c>.
/// </summary>
public sealed class ApplicationPaths
{
    /// <summary>Paths under <paramref name="basePath"/> (default: the current directory, or <c>LARANET_BASE_PATH</c> when set).</summary>
    public ApplicationPaths(string? basePath = null)
    {
        BasePath = Path.GetFullPath(string.IsNullOrEmpty(basePath)
            ? Environment.GetEnvironmentVariable("LARANET_BASE_PATH") is { Length: > 0 } fromEnvironment ? fromEnvironment : Directory.GetCurrentDirectory()
            : basePath);
    }

    /// <summary><c>base_path()</c>.</summary>
    public string BasePath { get; }

    /// <summary><c>storage_path()</c>: <c>{base}/storage</c>.</summary>
    public string StoragePath => Path.Combine(BasePath, "storage");

    /// <summary><c>bootstrap_path()</c>: <c>{base}/bootstrap</c>.</summary>
    public string BootstrapPath => Path.Combine(BasePath, "bootstrap");

    /// <summary><c>config_path()</c>: <c>{base}/config</c>, where <c>stub:publish</c>-style files live.</summary>
    public string ConfigPath => Path.Combine(BasePath, "config");

    /// <summary>The directory that holds the environment files: the base path.</summary>
    public string EnvironmentPath => BasePath;

    /// <summary>Resolves a path below the base path.</summary>
    public string Base(string relative) => Path.Combine(BasePath, relative);

    /// <summary>Resolves a path below the storage path.</summary>
    public string Storage(string relative) => Path.Combine(StoragePath, relative);

    /// <summary>
    /// Laravel's <c>getCachedConfigPath()</c>: <c>APP_CONFIG_CACHE</c> when set (relative to the base path unless
    /// absolute), else <c>bootstrap/cache/config.json</c>.
    /// </summary>
    public string CachedConfigPath
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("APP_CONFIG_CACHE");
            if (string.IsNullOrEmpty(configured))
                return Path.Combine(BootstrapPath, "cache", "config.json");
            return Path.IsPathRooted(configured) ? configured : Path.Combine(BasePath, configured);
        }
    }
}

/// <summary>What the configuration bootstrap did, for <c>about</c> and the tests.</summary>
internal sealed class ConfigurationState
{
    /// <summary>The environment file that was loaded, or null (none found, or the configuration was cached).</summary>
    public string? EnvironmentFile { get; init; }

    /// <summary>True when the application loads <c>.env</c> (<c>WithEnvironmentFile()</c>), whether or not a file was found.</summary>
    public bool LoadsEnvironmentFile { get; init; } = true;

    /// <summary>True when the configuration came from <c>config:cache</c>'s file.</summary>
    public bool LoadedFromCache { get; init; }

    /// <summary>The cache file's path, whether or not it exists.</summary>
    public required string CachedConfigPath { get; init; }

    /// <summary>The environment the application runs in (<c>app.env</c>, or <c>--env</c>).</summary>
    public required string Environment { get; init; }

    /// <summary>
    /// Why the configuration could not load (an invalid <c>.env</c> or cache) when the application was built with
    /// <c>Build(args)</c>; every console command then prints it and exits with code 1, as Laravel does.
    /// </summary>
    public string? Error { get; init; }
}

/// <summary>
/// Laravel's <c>LoadEnvironmentVariables</c> and <c>LoadConfiguration</c> bootstrappers. With a configuration cache, it
/// loads that file and nothing else: no <c>.env</c>, no configuration files. Otherwise it picks the environment file
/// (<c>.env.{--env}</c>, else <c>.env.{APP_ENV}</c> when that file exists, else <c>.env</c>), loads it without
/// overwriting variables that are already set, and builds the repository from the framework defaults, the legacy
/// <c>appsettings</c> values of <see cref="AppConfig"/>, and every registered <see cref="IConfigFile"/>.
/// </summary>
internal static class ConfigurationBootstrapper
{
    /// <summary>Runs the bootstrap. Throws <see cref="InvalidOperationException"/> for an invalid environment file or cache.</summary>
    public static (ConfigRepository Repository, ConfigurationState State) Bootstrap(
        ApplicationPaths paths,
        IEnvironmentStore environment,
        string[]? args = null,
        AppConfig? legacy = null,
        IEnumerable<(string Name, Func<ConfigTree> Define)>? extraFiles = null,
        bool loadEnvironmentFile = true)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(environment);
        var cliEnvironment = EnvironmentOption(args);
        var cachePath = paths.CachedConfigPath;
        if (File.Exists(cachePath))
        {
            var cached = new ConfigRepository(ConfigCache.Read(cachePath)) { LoadedFromCache = true };
            return (cached, new ConfigurationState
            {
                LoadedFromCache = true,
                LoadsEnvironmentFile = loadEnvironmentFile,
                CachedConfigPath = cachePath,
                Environment = cliEnvironment ?? EnvironmentOf(cached),
            });
        }

        string? loadedFile = null;
        if (loadEnvironmentFile)
        {
            var file = EnvironmentFile(paths, environment, cliEnvironment);
            if (File.Exists(file))
            {
                try
                {
                    Env.LoadFile(file, environment);
                }
                catch (DotEnvParseException error)
                {
                    // Laravel writes "The environment file is invalid!" and the parser's message, then exits with code 1.
                    throw new InvalidOperationException("The environment file is invalid!" + System.Environment.NewLine + error.Message, error);
                }
                loadedFile = file;
            }
        }

        ConfigRepository repository;
        using (Env.UseStore(environment))
            repository = Load(legacy, extraFiles, paths);
        return (repository, new ConfigurationState
        {
            EnvironmentFile = loadedFile,
            LoadsEnvironmentFile = loadEnvironmentFile,
            CachedConfigPath = cachePath,
            Environment = cliEnvironment ?? EnvironmentOf(repository),
        });
    }

    /// <summary>The <c>app.env</c> value, or <c>production</c>.</summary>
    public static string EnvironmentOf(ConfigRepository repository)
        => repository.Get("app.env") is string { Length: > 0 } name ? name : "production";

    /// <summary>
    /// Builds a repository from, in this order (a later source wins, nested arrays merging key by key): the framework defaults,
    /// the legacy <paramref name="legacy"/> values, the registered <see cref="IConfigFile"/> classes, then
    /// <c>config/*.json</c> under <paramref name="paths"/> (<see cref="JsonConfigFiles"/>). Reads <see cref="Env"/>'s current store.
    /// </summary>
    public static ConfigRepository Load(AppConfig? legacy = null, IEnumerable<(string Name, Func<ConfigTree> Define)>? extraFiles = null, ApplicationPaths? paths = null)
    {
        var files = new Dictionary<string, Func<ConfigTree>>(StringComparer.Ordinal);
        foreach (var (name, define) in ConfigFiles.All)
            files[name] = define;
        foreach (var (name, define) in extraFiles ?? [])
            files[name] = define;

        var repository = new ConfigRepository();
        var defaults = FrameworkConfig.Defaults(legacy?.Values.FirstOrDefault(static p => p.Key == "APP_ENV").Value);
        // Framework files the app does not override.
        foreach (var (name, tree) in defaults)
            if (!files.ContainsKey(name))
                repository.Set(name, tree);
        // The legacy appsettings values, under their JSON paths (Section:Key becomes section.key as written).
        if (legacy is not null)
            foreach (var (key, value) in legacy.Values)
                repository.Set(key.Replace(':', '.'), value);
        foreach (var (name, define) in files.OrderBy(static f => f.Key, StringComparer.Ordinal))
        {
            var tree = define() ?? new ConfigTree();
            if (defaults.TryGetValue(name, out var baseTree))
                tree = Merge(name, (ConfigTree)ConfigRepository.Normalize(baseTree)!, (ConfigTree)ConfigRepository.Normalize(tree)!);
            var existing = repository.Get(name) as ConfigTree;
            repository.Set(name, existing is null ? tree : MergeTop(existing, tree));
        }
        // config/*.json: the deployed files, over the compiled defaults and classes.
        if (paths is not null)
        {
            foreach (var (name, tree) in JsonConfigFiles.Load(paths))
                repository.Set(name, repository.Get(name) is ConfigTree existing ? DeepMerge(existing, tree) : tree);
        }
        return repository;
    }

    // Nested arrays merge key by key; any other value (a scalar, a list, null) is replaced by the later one.
    private static ConfigTree DeepMerge(ConfigTree first, ConfigTree second)
    {
        var merged = new ConfigTree(first);
        foreach (var (key, value) in second)
            merged[key] = value is ConfigTree child && merged.TryGetValue(key, out var current) && current is ConfigTree currentTree ? DeepMerge(currentTree, child) : value;
        return merged;
    }

    // LoadConfiguration::loadConfigurationFile: array_merge($base, $app), then the mergeable options one level deeper.
    private static ConfigTree Merge(string name, ConfigTree baseTree, ConfigTree app)
    {
        var merged = MergeTop(baseTree, app);
        foreach (var option in MergeableOptions(name))
            if (app.TryGetValue(option, out var appOption) && appOption is ConfigTree appTree && baseTree.TryGetValue(option, out var baseOption) && baseOption is ConfigTree baseOptionTree)
                merged[option] = MergeTop(baseOptionTree, appTree);
        return merged;
    }

    private static ConfigTree MergeTop(ConfigTree first, ConfigTree second)
    {
        var merged = new ConfigTree(first);
        foreach (var (key, value) in second)
            merged[key] = value;
        return merged;
    }

    private static string[] MergeableOptions(string name) => name switch
    {
        "auth" => ["guards", "providers", "passwords"],
        "broadcasting" => ["connections"],
        "cache" => ["stores"],
        "database" => ["connections"],
        "filesystems" => ["disks"],
        "logging" => ["channels"],
        "mail" => ["mailers"],
        "queue" => ["connections"],
        _ => [],
    };

    /// <summary>The value of <c>--env=x</c> or <c>--env x</c> in <paramref name="args"/>, or null.</summary>
    public static string? EnvironmentOption(string[]? args)
    {
        if (args is null)
            return null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--")
                return null;
            if (args[i].StartsWith("--env=", StringComparison.Ordinal))
                return args[i]["--env=".Length..];
            if (args[i] == "--env" && i + 1 < args.Length)
                return args[i + 1];
        }
        return null;
    }

    /// <summary>
    /// LoadEnvironmentVariables::checkForSpecificEnvironmentFile: <c>.env.{--env}</c> when it exists, else
    /// <c>.env.{APP_ENV}</c> when <c>APP_ENV</c> is set and that file exists, else <c>.env</c>.
    /// </summary>
    public static string EnvironmentFile(ApplicationPaths paths, IEnvironmentStore environment, string? cliEnvironment)
    {
        var baseFile = Path.Combine(paths.EnvironmentPath, ".env");
        if (!string.IsNullOrEmpty(cliEnvironment) && File.Exists(baseFile + "." + cliEnvironment))
            return baseFile + "." + cliEnvironment;
        // Env::get('APP_ENV'): converted, so "null" or "false" select no file.
        if (environment.Get("APP_ENV") is { } raw && Env.Convert(raw) is string { Length: > 0 } appEnv && File.Exists(baseFile + "." + appEnv))
            return baseFile + "." + appEnv;
        return baseFile;
    }
}

/// <summary>The framework's own configuration files, merged under the application's as Laravel 11+ does.</summary>
internal static class FrameworkConfig
{
    /// <summary>
    /// <c>app.env</c>: <c>APP_ENV</c>, as in Laravel; then, as LaraNet's <c>APP_KEY</c> check read it before M22,
    /// <c>APP_ENV</c> in appsettings, <c>DOTNET_ENVIRONMENT</c> and <c>ASPNETCORE_ENVIRONMENT</c> (a blank value counts as
    /// unset); else <c>production</c>. One answer for the console, the scheduler and the startup checks.
    /// </summary>
    internal static string DefaultEnvironment(string? configuredEnvironment)
    {
        foreach (var candidate in new[] { Env.String("APP_ENV"), configuredEnvironment, Env.String("DOTNET_ENVIRONMENT"), Env.String("ASPNETCORE_ENVIRONMENT") })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        }
        return "production";
    }

    /// <summary>
    /// The defaults, evaluated now (they read <see cref="Env"/>). <paramref name="configuredEnvironment"/> is <c>APP_ENV</c>
    /// from the application's appsettings, which <c>app.env</c> falls back to.
    /// </summary>
    public static IReadOnlyDictionary<string, ConfigTree> Defaults(string? configuredEnvironment = null) => new Dictionary<string, ConfigTree>(StringComparer.Ordinal)
    {
        ["app"] = new()
        {
            ["name"] = Env.Get("APP_NAME", "LaraNet"),
            ["env"] = DefaultEnvironment(configuredEnvironment),
            ["debug"] = Env.Get("APP_DEBUG", false) is bool debug ? debug : Env.Bool("APP_DEBUG"),
            ["url"] = Env.Get("APP_URL", "http://localhost"),
            ["frontend_url"] = Env.Get("FRONTEND_URL", "http://localhost:3000"),
            ["asset_url"] = Env.Get("ASSET_URL"),
            ["timezone"] = Env.Get("APP_TIMEZONE", "UTC"),
            ["locale"] = Env.Get("APP_LOCALE", "en"),
            ["fallback_locale"] = Env.Get("APP_FALLBACK_LOCALE", "en"),
            ["faker_locale"] = Env.Get("APP_FAKER_LOCALE", "en_US"),
            ["cipher"] = "AES-256-CBC",
            ["key"] = Env.Get("APP_KEY"),
            ["previous_keys"] = (Env.String("APP_PREVIOUS_KEYS") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Cast<object?>().ToList(),
            ["maintenance"] = new ConfigTree
            {
                ["driver"] = Env.Get("APP_MAINTENANCE_DRIVER", "file"),
                ["store"] = Env.Get("APP_MAINTENANCE_STORE", "database"),
            },
        },
    };
}
