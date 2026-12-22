using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Maintenance;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Cli;

/// <summary>
/// Reloads the configuration from <c>.env</c> and the configuration files, ignoring the cache (what <c>config:cache</c>
/// serialises). <c>Application.Build</c> registers one.
/// </summary>
internal sealed class ConfigurationReloader(Func<ConfigRepository> load)
{
    /// <summary>A fresh repository.</summary>
    public ConfigRepository Load() => load();
}

/// <summary>Extra lines for <c>about</c> (Laravel's <c>AboutCommand::add</c>), registered in the container.</summary>
public sealed record AboutSection(string Section, Func<IServiceProvider, IEnumerable<KeyValuePair<string, string>>> Data);

/// <summary>
/// The framework's own commands: <c>about</c>, <c>env</c>, <c>key:generate</c>, <c>down</c>, <c>up</c>,
/// <c>config:cache</c>, <c>config:clear</c>, <c>config:show</c>, <c>cache:clear</c>, <c>cache:forget</c> and the
/// <c>queue:*</c> commands, ported from Laravel 12.
/// </summary>
public static partial class FrameworkCommands
{
    /// <summary>Every framework command (Artisan adds them itself).</summary>
    public static IEnumerable<CommandDescriptor> All()
    {
        yield return CommandDescriptor.Parse("about {--only= : The section to display} {--json : Output the information as JSON}",
            static _ => new AboutCommand(), "Display basic information about your application");
        yield return CommandDescriptor.Parse("env", static _ => new EnvironmentCommand(), "Display the current framework environment");
        yield return CommandDescriptor.Parse("key:generate {--show : Display the key instead of modifying files} {--force : Force the operation to run when in production}",
            static _ => new KeyGenerateCommand(), "Set the application key");
        yield return CommandDescriptor.Parse(
            "down {--redirect= : The path that users should be redirected to} {--render= : The view that should be prerendered for display during maintenance mode} " +
            "{--retry= : The number of seconds or the datetime after which the request may be retried} {--refresh= : The number of seconds after which the browser may refresh} " +
            "{--secret= : The secret phrase that may be used to bypass maintenance mode} {--with-secret : Generate a random secret phrase that may be used to bypass maintenance mode} " +
            "{--status=503 : The status code that should be used when returning the maintenance mode response}",
            static _ => new DownCommand(), "Put the application into maintenance / demo mode");
        yield return CommandDescriptor.Parse("up", static _ => new UpCommand(), "Bring the application out of maintenance mode");
        yield return CommandDescriptor.Parse("config:cache", static _ => new ConfigCacheCommand(), "Create a cache file for faster configuration loading");
        yield return CommandDescriptor.Parse("config:clear", static _ => new ConfigClearCommand(), "Remove the configuration cache file");
        yield return CommandDescriptor.Parse("config:show {config : The configuration file or key to show}",
            static _ => new ConfigShowCommand(), "Display all of the values for a given configuration file or key");
        yield return CommandDescriptor.Parse("cache:clear {store? : The name of the store you would like to clear} {--tags= : The cache tags you would like to clear}",
            static _ => new CacheClearCommand(), "Flush the application cache");
        yield return CommandDescriptor.Parse("cache:forget {key : The key to remove from the cache} {store? : The store to remove the key from}",
            static _ => new CacheForgetCommand(), "Remove an item from the cache");
        foreach (var queue in QueueCommandDescriptors())
            yield return queue;
    }

    internal static ApplicationPaths Paths(IServiceProvider services) => services.GetService<ApplicationPaths>() ?? new ApplicationPaths();

    internal static ConfigRepository Config(IServiceProvider services) => services.GetService<ConfigRepository>() ?? new ConfigRepository();

    /// <summary>The application environment (<c>$app['env']</c>): the <c>--env</c> option, else <c>app.env</c>, else production.</summary>
    public static string EnvironmentName(IServiceProvider services)
        => services.GetService<ConfigurationState>()?.Environment ?? ConfigurationBootstrapper.EnvironmentOf(Config(services));

    internal static IMaintenanceMode Maintenance(IServiceProvider services)
        => services.GetService<IMaintenanceMode>() ?? new FileMaintenanceMode(Paths(services));

    /// <summary>
    /// Laravel's <c>ConfirmableTrait::confirmToProceed</c>: in production, without <c>--force</c>, shows a warning and asks.
    /// </summary>
    public static bool ConfirmToProceed(Command command, string warning = "Application In Production")
    {
        ArgumentNullException.ThrowIfNull(command);
        return ConfirmToProceed(command, EnvironmentName(command.Services), warning);
    }

    /// <summary>
    /// <see cref="ConfirmToProceed(Command, string)"/> for a package that resolves the environment itself (Telescope and
    /// Pulse read <see cref="ApplicationEnvironment"/>): asks only when <paramref name="environment"/> is production.
    /// Without an interactive terminal the answer is no, so the command needs <c>--force</c>.
    /// </summary>
    public static bool ConfirmToProceed(Command command, string environment, string warning)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!string.Equals(environment, "production", StringComparison.Ordinal))
            return true;
        if (command.HasOption("force") && command.Flag("force"))
            return true;
        command.Components.Alert(warning);
        if (!command.Confirm("Are you sure you want to run this command?", false))
        {
            command.Components.Warn("Command cancelled.");
            return false;
        }
        return true;
    }

    // ----- about / env -----

    private sealed class EnvironmentCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            Components.Info($"The application environment is [{EnvironmentName(Services)}].");
            return Task.FromResult(Success);
        }
    }

    private sealed class AboutCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            var config = Config(Services);
            string? Text(string key) => config.Get(key) switch
            {
                null => null,
                bool b => b ? "true" : "false",
                var v => Convert.ToString(v, CultureInfo.InvariantCulture),
            };
            var enabled = static (bool value) => value ? "<fg=yellow;options=bold>ENABLED</>" : "OFF";
            var cached = static (bool value) => value ? "<fg=green;options=bold>CACHED</>" : "<fg=yellow;options=bold>NOT CACHED</>";
            var maintenance = Maintenance(Services).Active();
            var debug = config.Get("app.debug") is true;
            var sections = new List<(string Section, List<(string Label, string Console, object? Json)> Items)>
            {
                ("Environment",
                [
                    ("Application Name", Text("app.name") ?? "", Text("app.name")),
                    ("LaraNet Version", Context.Artisan.Version, Context.Artisan.Version),
                    (".NET Version", Environment.Version.ToString(), Environment.Version.ToString()),
                    ("Environment", EnvironmentName(Services), EnvironmentName(Services)),
                    ("Debug Mode", enabled(debug), debug),
                    ("URL", (Text("app.url") ?? "").Replace("http://", "", StringComparison.Ordinal).Replace("https://", "", StringComparison.Ordinal), (Text("app.url") ?? "").Replace("http://", "", StringComparison.Ordinal).Replace("https://", "", StringComparison.Ordinal)),
                    ("Maintenance Mode", enabled(maintenance), maintenance),
                    ("Timezone", Text("app.timezone") ?? "", Text("app.timezone")),
                    ("Locale", Text("app.locale") ?? "", Text("app.locale")),
                ]),
                ("Cache",
                [
                    ("Config", cached(config.LoadedFromCache), config.LoadedFromCache),
                ]),
                ("Drivers",
                [
                    .. new[] { ("Broadcasting", "broadcasting.default"), ("Cache", "cache.default"), ("Database", "database.default"), ("Logs", "logging.default"), ("Mail", "mail.default"), ("Queue", "queue.default"), ("Session", "session.driver") }
                        .Select(p => (p.Item1, Text(p.Item2)))
                        .Where(static p => !string.IsNullOrEmpty(p.Item2))
                        .Select(static p => (p.Item1, p.Item2!, (object?)p.Item2)),
                ]),
            };
            foreach (var extra in Services.GetServices<AboutSection>())
            {
                var index = sections.FindIndex(s => s.Section == extra.Section);
                if (index < 0)
                {
                    sections.Add((extra.Section, []));
                    index = sections.Count - 1;
                }
                sections[index].Items.AddRange(extra.Data(Services).Select(static p => (p.Key, p.Value, (object?)p.Value)));
            }
            sections.RemoveAll(static s => s.Items.Count == 0);
            if (Option("only") is { Length: > 0 } only)
            {
                var wanted = only.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Keyword).ToHashSet(StringComparer.Ordinal);
                sections.RemoveAll(s => !wanted.Contains(Keyword(s.Section)));
            }
            if (Flag("json"))
            {
                using var stream = new MemoryStream();
                using (var json = new Utf8JsonWriter(stream))
                {
                    json.WriteStartObject();
                    foreach (var (section, items) in sections)
                    {
                        json.WritePropertyName(Keyword(section));
                        json.WriteStartObject();
                        foreach (var (label, _, value) in items)
                        {
                            json.WritePropertyName(Keyword(label));
                            switch (value)
                            {
                                case null: json.WriteNullValue(); break;
                                case bool b: json.WriteBooleanValue(b); break;
                                default: json.WriteStringValue(value.ToString()); break;
                            }
                        }
                        json.WriteEndObject();
                    }
                    json.WriteEndObject();
                }
                Output.WriteLine(OutputFormatter.Escape(Encoding.UTF8.GetString(stream.ToArray())));
            }
            else
            {
                foreach (var (section, items) in sections)
                {
                    NewLine();
                    Components.TwoColumnDetail($"  <fg=green;options=bold>{section}</>");
                    var ordered = section == "Environment" ? items : [.. items.OrderBy(static i => i.Label, StringComparer.Ordinal)];
                    foreach (var (label, console, _) in ordered)
                        Components.TwoColumnDetail(label, console);
                }
            }
            NewLine();
            return Task.FromResult(Success);
        }

        // Str::snake(Str::lower) as about uses it for --only and JSON keys.
        private static string Keyword(string text) => Regex.Replace(text.ToLowerInvariant().Trim(), @"[\s\.]+", "_").Trim('_');
    }

    // ----- key:generate -----

    private sealed class KeyGenerateCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            var key = AppKey.Generate();
            if (Flag("show"))
            {
                Line($"<comment>{key}</comment>");
                return Task.FromResult(Success);
            }
            var state = Services.GetService<ConfigurationState>();
            if (state is { LoadsEnvironmentFile: false })
            {
                // The application never reads .env, so a key written there would not be used (and Laravel's pattern,
                // built from an empty app.key, would prepend it to the line). Show it instead and fail.
                Components.Error("Unable to set application key. This application does not load .env (it does not call WithEnvironmentFile()); set APP_KEY in its environment to the key below.");
                Line($"<comment>{key}</comment>");
                return Task.FromResult(Failure);
            }
            var config = Config(Services);
            var current = config.Get("app.key") as string ?? "";
            var path = state?.EnvironmentFile ?? Path.Combine(Paths(Services).EnvironmentPath, ".env");
            var input = File.Exists(path) ? File.ReadAllText(path) : "";
            var line = Regex.Match(input, @"^APP_KEY=([^\r\n]*)", RegexOptions.Multiline);
            // ConfirmableTrait, as Laravel's: a key is set (in the configuration, or on the file's line) in production.
            if ((current.Length != 0 || (line.Success && line.Groups[1].Value.Length != 0)) && !ConfirmToProceed(this))
                return Task.FromResult(Success);
            // Laravel's keyReplacementPattern (^APP_KEY= and the current key), anchored at the end of the line so a key is
            // replaced and never prefixed; with no configured key, the whole line is replaced.
            var pattern = new Regex("^APP_KEY=" + (current.Length != 0 ? Regex.Escape(current) : @"[^\r\n]*") + @"(?=\r?$)", RegexOptions.Multiline);
            var replaced = pattern.Replace(input, "APP_KEY=" + key.Replace("$", "$$", StringComparison.Ordinal));
            if (replaced == input)
            {
                Components.Error(Env.Store.Get("APP_KEY") is not null && !Regex.IsMatch(input, "^APP_KEY=", RegexOptions.Multiline)
                    ? "Unable to set application key. APP_KEY is already present in the environment."
                    : "Unable to set application key. No APP_KEY variable was found in the .env file.");
                return Task.FromResult(Success);
            }
            File.WriteAllText(path, replaced);
            config.Set("app.key", key);
            Components.Info("Application key set successfully.");
            return Task.FromResult(Success);
        }
    }

    // ----- down / up -----

    private sealed class DownCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            try
            {
                if (Option("redirect") is { Length: > 0 } requested && requested.TrimStart('/').StartsWith('\\'))
                {
                    // Browsers read "/\host" as the protocol-relative "//host" and would leave the application. ("//host"
                    // is safe here: the leading slashes are trimmed, so it becomes "/host".)
                    Components.Error("The redirect must be a path on this application, not a protocol-relative URL.");
                    return Failure;
                }
                var mode = Maintenance(Services);
                var wasDown = await mode.ActiveAsync(CancellationToken).ConfigureAwait(false);
                var payload = new MaintenanceModeData
                {
                    Except = Services.GetService<MaintenanceOptions>()?.Except.ToArray() ?? [],
                    Redirect = RedirectPath(),
                    Retry = RetryTime(),
                    Refresh = Option("refresh"),
                    Secret = Option("secret") ?? (Flag("with-secret") ? RandomString(16) : null),
                    Status = int.TryParse(Option("status") ?? "503", NumberStyles.Integer, CultureInfo.InvariantCulture, out var status) ? status : 0,
                    Template = Option("render") is { Length: > 0 } render ? await RenderAsync(render).ConfigureAwait(false) : null,
                };
                await mode.ActivateAsync(payload, CancellationToken).ConfigureAwait(false);
                Components.Info(wasDown ? "Maintenance mode options updated." : "Application is now in maintenance mode.");
                if (payload.Secret is { } secret)
                    Components.Info($"You may bypass maintenance mode via [{Config(Services).Get("app.url")}/{secret}].");
                // Queue workers and the scheduler see the mode either way; requests only with the middleware.
                if (Services.GetService<PreventRequestsDuringMaintenance>() is null)
                    Components.Warn("Requests are still served: the application was built without the maintenance middleware (WithoutMaintenanceMode()).");
                return Success;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Components.Error($"Failed to enter maintenance mode: {e.Message.TrimEnd('.')}.");
                return Failure;
            }
        }

        private string? RedirectPath()
        {
            var redirect = Option("redirect");
            return !string.IsNullOrEmpty(redirect) && redirect != "/" ? "/" + redirect.Trim('/') : redirect;
        }

        private string? RetryTime()
        {
            var retry = Option("retry");
            if (string.IsNullOrEmpty(retry))
                return null;
            if (double.TryParse(retry, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return seconds > 0 ? ((long)seconds).ToString(CultureInfo.InvariantCulture) : null;
            return DateTimeOffset.TryParse(retry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? date.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture)
                : null;
        }

        // --render: the page an IMaintenancePageRenderer makes (LaraNet has no Blade views).
        private async Task<string> RenderAsync(string view)
        {
            if (Services.GetService<IMaintenancePageRenderer>() is not { } renderer)
                throw new InvalidOperationException($"View [{view}] not found: register an IMaintenancePageRenderer to prerender --render pages");
            return await renderer.RenderAsync(view, Option("retry"), CancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class UpCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            try
            {
                var mode = Maintenance(Services);
                if (!await mode.ActiveAsync(CancellationToken).ConfigureAwait(false))
                {
                    Components.Info("Application is already up.");
                    return Success;
                }
                await mode.DeactivateAsync(CancellationToken).ConfigureAwait(false);
                Components.Info("Application is now live.");
                return Success;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Components.Error($"Failed to disable maintenance mode: {e.Message.TrimEnd('.')}.");
                return Failure;
            }
        }
    }

    /// <summary>Laravel's <c>Str::random</c>: letters and digits.</summary>
    internal static string RandomString(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return System.Security.Cryptography.RandomNumberGenerator.GetString(alphabet, length);
    }

    // ----- config:* -----

    private sealed class ConfigCacheCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            await CallSilentlyAsync("config:clear").ConfigureAwait(false);
            var reloader = Services.GetService<ConfigurationReloader>();
            var fresh = reloader?.Load() ?? Config(Services);
            var path = Paths(Services).CachedConfigPath;
            try
            {
                ConfigCache.Write(path, fresh.All());
                ConfigCache.Read(path);
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or JsonException)
            {
                if (File.Exists(path))
                    File.Delete(path);
                throw new InvalidOperationException("Your configuration files are not serializable. " + e.Message, e);
            }
            Components.Info("Configuration cached successfully.");
            if (LegacyConfigFiles.CacheNotice(Paths(Services)) is { } notice)
                Components.Warn(notice);
            return Success;
        }
    }

    private sealed class ConfigClearCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            var path = Paths(Services).CachedConfigPath;
            if (File.Exists(path))
                File.Delete(path);
            Components.Info("Configuration cache cleared successfully.");
            return Task.FromResult(Success);
        }
    }

    private sealed partial class ConfigShowCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            var name = Argument("config")!;
            var config = Config(Services);
            if (!config.Has(name))
            {
                Components.Error($"Configuration file or key <comment>{name}</comment> does not exist.");
                return Task.FromResult(Failure);
            }
            NewLine();
            var data = config.Get(name);
            if (data is not IDictionary<string, object?> tree)
            {
                Title(name, FormatValue(data));
            }
            else
            {
                Title(name);
                foreach (var (key, value) in Dot(tree, ""))
                    Components.TwoColumnDetail(FormatKey(key), FormatValue(value));
            }
            NewLine();
            return Task.FromResult(Success);
        }

        private void Title(string title, string? subtitle = null) => Components.TwoColumnDetail($"<fg=green;options=bold>{title}</>", subtitle);

        // Arr::dot: empty arrays stay as values.
        private static IEnumerable<KeyValuePair<string, object?>> Dot(IDictionary<string, object?> tree, string prefix)
        {
            foreach (var (key, value) in tree)
            {
                if (value is IDictionary<string, object?> { Count: > 0 } child)
                {
                    foreach (var pair in Dot(child, prefix + key + "."))
                        yield return pair;
                }
                else if (value is IList<object?> { Count: > 0 } list)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i] is IDictionary<string, object?> { Count: > 0 } item)
                            foreach (var pair in Dot(item, prefix + key + "." + i.ToString(CultureInfo.InvariantCulture) + "."))
                                yield return pair;
                        else
                            yield return new(prefix + key + "." + i.ToString(CultureInfo.InvariantCulture), list[i]);
                    }
                }
                else
                {
                    yield return new(prefix + key, value);
                }
            }
        }

        private static string FormatKey(string key)
        {
            var dot = key.LastIndexOf('.');
            return dot < 0 ? key : $"<fg=gray>{key[..dot].Replace(".", " ⇁ ", StringComparison.Ordinal)} ⇁</> {key[(dot + 1)..]}";
        }

        private static string FormatValue(object? value) => value switch
        {
            bool b => $"<fg=#ef8414;options=bold>{(b ? "true" : "false")}</>",
            null => "<fg=#ef8414;options=bold>null</>",
            long or int or double => $"<fg=#ef8414;options=bold>{Convert.ToString(value, CultureInfo.InvariantCulture)}</>",
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _) && s.Trim() == s && s.Length > 0 => $"<fg=#ef8414;options=bold>{s}</>",
            IDictionary<string, object?> or IList<object?> => "[]",
            string s => s,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
    }

    // ----- cache:* -----

    private sealed class CacheClearCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var manager = Services.GetService<CacheManager>();
            if (manager is null)
            {
                Components.Error("Failed to clear cache. Make sure you have the appropriate permissions.");
                return Failure;
            }
            var store = manager.Store(Argument("store"));
            bool ok;
            if (Option("tags") is { Length: > 0 } tags)
            {
                await store.Tags(tags.Split(',', StringSplitOptions.RemoveEmptyEntries)).FlushAsync(CancellationToken).ConfigureAwait(false);
                ok = true;
            }
            else
            {
                ok = await store.FlushAsync(CancellationToken).ConfigureAwait(false);
            }
            if (!ok)
            {
                Components.Error("Failed to clear cache. Make sure you have the appropriate permissions.");
                return Failure;
            }
            Components.Info("Application cache cleared successfully.");
            return Success;
        }
    }

    private sealed class CacheForgetCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var manager = Services.GetRequiredService<CacheManager>();
            var key = Argument("key")!;
            await manager.Store(Argument("store")).ForgetAsync(key, CancellationToken).ConfigureAwait(false);
            Components.Info($"The [{key}] key has been removed from the cache.");
            return Success;
        }
    }

    // ----- queue:* -----

    private static IEnumerable<CommandDescriptor> QueueCommandDescriptors()
    {
        (string Signature, string Description)[] commands =
        [
            ("queue:work {connection? : The name of the queue connection to work} {--name=default : The name of the worker} {--queue= : The names of the queues to work} " +
             "{--once : Only process the next job on the queue} {--stop-when-empty : Stop when the queue is empty} {--stop-when-empty-for=0 : Stop when the queue has been empty for this many seconds} " +
             "{--delay=0 : The number of seconds to delay failed jobs (Deprecated)} {--backoff=0 : The number of seconds to wait before retrying a job that encountered an uncaught exception} " +
             "{--max-jobs=0 : The number of jobs to process before stopping} {--max-time=0 : The maximum number of seconds the worker should run} {--force : Force the worker to run even in maintenance mode} " +
             "{--memory=128 : The memory limit in megabytes} {--sleep=3 : Number of seconds to sleep when no job is available} {--rest=0 : Number of seconds to rest between jobs} " +
             "{--timeout=60 : The number of seconds a child process can run} {--tries=1 : Number of times to attempt a job before logging it failed}",
             "Start processing jobs on the queue as a daemon"),
            ("queue:restart", "Restart queue worker daemons after their current job"),
            ("queue:failed {--queue= : The queue to list failed jobs from}", "List all of the failed queue jobs"),
            ("queue:retry {id?* : The ID of the failed job or \"all\" to retry all jobs} {--queue= : Retry all of the failed jobs for the specified queue} {--range=* : Range of job IDs (numeric) to be retried (e.g. 1-5)}",
             "Retry a failed queue job"),
            ("queue:retry-batch {id?* : The ID of the batch whose failed jobs should be retried}", "Retry the failed jobs for a batch"),
            ("queue:forget {id : The ID of the failed job}", "Delete a failed queue job"),
            ("queue:flush {--hours= : The number of hours to retain failed job data}", "Flush all of the failed queue jobs"),
            ("queue:prune-failed {--hours=24 : The number of hours to retain failed jobs data}", "Prune stale entries from the failed jobs table"),
            ("queue:prune-batches {--hours=24 : The number of hours to retain batch data} {--unfinished= : The number of hours to retain unfinished batch data} {--cancelled= : The number of hours to retain cancelled batch data}",
             "Prune stale entries from the batches database"),
            ("queue:clear {connection? : The name of the queue connection to clear} {--queue= : The name of the queue to clear} {--force : Force the operation to run when in production}",
             "Delete all of the jobs from the specified queue"),
            ("queue:pause {queue : The name of the queue that should stop processing}", "Pause job processing for a specific queue"),
            ("queue:resume {queue : The name of the queue that should resume processing}", "Resume job processing for a paused queue"),
        ];
        foreach (var (signature, description) in commands)
            yield return CommandDescriptor.Parse(signature, static _ => new QueueCommand(), description);
    }

    /// <summary>Hands the parsed input back to M16's <c>QueueCommands</c> as the argument list it reads.</summary>
    private sealed class QueueCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            // Laravel's queue:clear uses ConfirmableTrait: in production it asks first, and --force skips the question.
            if (Context.Descriptor.Name == "queue:clear" && !ConfirmToProceed(this))
                return Task.FromResult(Failure);
            var args = new List<string> { Context.Descriptor.Name };
            foreach (var argument in Context.Descriptor.Signature.Arguments)
            {
                if (argument.IsArray)
                    args.AddRange(ArgumentValues(argument.Name));
                else if (Argument(argument.Name) is { } value)
                    args.Add(value);
            }
            foreach (var option in Context.Descriptor.Signature.Options)
            {
                if (!OptionGiven(option.Name))
                    continue;
                if (!option.AcceptsValue)
                {
                    if (Flag(option.Name))
                        args.Add("--" + option.Name);
                }
                else if (option.IsArray)
                {
                    foreach (var value in OptionValues(option.Name))
                        args.Add($"--{option.Name}={value}");
                }
                else if (Option(option.Name) is { } value)
                {
                    args.Add($"--{option.Name}={value}");
                }
            }
            if (Output.IsQuiet && Context.Descriptor.Name == "queue:work")
                args.Add("--quiet");
            return Queue.QueueCommands.RunAsync(Services, [.. args], Output.Writer, CancellationToken);
        }
    }
}

/// <summary>Renders the page <c>down --render=view</c> stores (LaraNet has no Blade: the application supplies it).</summary>
public interface IMaintenancePageRenderer
{
    /// <summary>The page's HTML; <paramref name="retryAfter"/> is the <c>--retry</c> value.</summary>
    ValueTask<string> RenderAsync(string view, string? retryAfter, CancellationToken ct = default);
}
