using System.Globalization;
using System.Text.Json;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Telescope.Serialization;
using LaraNet.Telescope.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Telescope.Console;

/// <summary>
/// Registers all 8 Telescope Artisan commands:
/// <c>telescope:install</c>, <c>telescope:publish</c>, <c>telescope:prune</c>, <c>telescope:clear</c>,
/// <c>telescope:pause</c>, <c>telescope:resume</c>, <c>telescope:list</c>, and <c>telescope:show</c>.
/// </summary>
public static class TelescopeCommands
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:install",
            static _ => new TelescopeInstallCommand(),
            "Install the Telescope schema, provider stub and config/telescope.json"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:publish {--force : Overwrite any existing files}",
            static _ => new TelescopePublishCommand(),
            "Publish config/telescope.json"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:prune {--hours=24 : The number of hours to retain Telescope data} {--keep-exceptions : Retain exception data}",
            static _ => new TelescopePruneCommand(),
            "Prune stale entries from the Telescope database"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:clear",
            static _ => new TelescopeClearCommand(),
            "Delete all Telescope data from storage"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:pause",
            static _ => new TelescopePauseCommand(),
            "Pause all Telescope watchers"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:resume",
            static _ => new TelescopeResumeCommand(),
            "Unpause all Telescope watchers"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:list {--type= : Filter by entry type} {--tag= : Filter by tag} {--limit=25 : Maximum entries to list} {--json : Output as JSON}",
            static _ => new TelescopeListCommand(),
            "List recent Telescope entries"));

        services.AddSingleton(CommandDescriptor.Parse(
            "telescope:show {id : The UUID of the Telescope entry} {--json : Output as JSON}",
            static _ => new TelescopeShowCommand(),
            "Display details for a single Telescope entry"));
    }

    /// <summary>
    /// The <c>config/telescope.json</c> that <c>telescope:install</c> writes: Laravel Telescope's <c>config/telescope.php</c> defaults,
    /// which LaraNet loads. <c>{"$env": "X", "default": d}</c> is Laravel's <c>env('X', d)</c>; <c>enabled</c>'s default is <c>null</c> where
    /// Laravel has <c>true</c>: with <c>TELESCOPE_ENABLED</c> unset Telescope records only in local, development and testing.
    /// </summary>
    internal const string DefaultConfigJson = """
        {
          // Laravel: 'enabled' => env('TELESCOPE_ENABLED', true). A default of null leaves it to the environment: on only in
          // local, development and testing. Set the variable (or "default": true) to record elsewhere.
          "enabled": { "$env": "TELESCOPE_ENABLED", "default": null },
          "path": { "$env": "TELESCOPE_PATH", "default": "telescope" },
          "driver": { "$env": "TELESCOPE_DRIVER", "default": "database" },
          "ignore_paths": [
            "telescope*",
            "livewire*",
            "nova-api*",
            "pulse*",
            "_boost*",
            ".well-known*"
          ],
          "watchers": {
            "batch": { "enabled": { "$env": "TELESCOPE_BATCH_WATCHER", "default": true } },
            "cache": { "enabled": { "$env": "TELESCOPE_CACHE_WATCHER", "default": true } },
            "client_request": { "enabled": { "$env": "TELESCOPE_CLIENT_REQUEST_WATCHER", "default": true } },
            "command": { "enabled": { "$env": "TELESCOPE_COMMAND_WATCHER", "default": true } },
            "dump": { "enabled": { "$env": "TELESCOPE_DUMP_WATCHER", "default": true } },
            "event": { "enabled": { "$env": "TELESCOPE_EVENT_WATCHER", "default": true } },
            "exception": { "enabled": { "$env": "TELESCOPE_EXCEPTION_WATCHER", "default": true } },
            "gate": { "enabled": { "$env": "TELESCOPE_GATE_WATCHER", "default": true } },
            "job": { "enabled": { "$env": "TELESCOPE_JOB_WATCHER", "default": true } },
            "log": { "enabled": { "$env": "TELESCOPE_LOG_WATCHER", "default": true }, "level": "error" },
            "mail": { "enabled": { "$env": "TELESCOPE_MAIL_WATCHER", "default": true } },
            "model": { "enabled": { "$env": "TELESCOPE_MODEL_WATCHER", "default": true }, "hydrations": true },
            "notification": { "enabled": { "$env": "TELESCOPE_NOTIFICATION_WATCHER", "default": true } },
            "query": { "enabled": { "$env": "TELESCOPE_QUERY_WATCHER", "default": true }, "slow_ms": { "$env": "TELESCOPE_QUERY_SLOW", "default": 100 } },
            "redis": { "enabled": { "$env": "TELESCOPE_REDIS_WATCHER", "default": true } },
            "request": { "enabled": { "$env": "TELESCOPE_REQUEST_WATCHER", "default": true }, "size_limit_kb": 64 },
            "schedule": { "enabled": { "$env": "TELESCOPE_SCHEDULE_WATCHER", "default": true } },
            "view": { "enabled": { "$env": "TELESCOPE_VIEW_WATCHER", "default": true } }
          }
        }

        """;

    /// <summary>The <c>app/Providers/TelescopeServiceProvider.cs</c> that <c>telescope:install</c> writes, in <paramref name="ns"/>.</summary>
    internal static string ProviderStub(string ns) => $$"""
        using LaraNet.Core.Auth;

        namespace {{ns}};

        /// <summary>
        /// Telescope's authorization (Laravel's <c>TelescopeServiceProvider::gate()</c>). Telescope records only in local,
        /// development and testing unless TELESCOPE_ENABLED=true; outside local every request is denied until viewTelescope allows it.
        /// Call it from AddGate: <c>services.AddGate&lt;User&gt;(gate =&gt; TelescopeServiceProvider.ConfigureGate(gate, user =&gt; user.Email == "admin@example.com"));</c>
        /// </summary>
        public static class TelescopeServiceProvider
        {
            public static void ConfigureGate<TUser>(Gate<TUser> gate, Func<TUser, bool> allow) where TUser : class
            {
                gate.Define("viewTelescope", user => allow(user));
            }
        }

        """;
}

internal sealed class TelescopeInstallCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var paths = Context.Services.GetService<ApplicationPaths>() ?? new ApplicationPaths();
        if (!ApplicationNamespace.TryProviders(paths, out var providersNamespace, out var namespaceError))
        {
            Components.Error(namespaceError);
            return Failure;
        }
        var configDir = Path.Combine(paths.BasePath, "config");
        var providerDir = Path.Combine(paths.BasePath, ApplicationFolders.Resolve(paths, "App"), "Providers");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(providerDir);

        var configPath = Path.Combine(configDir, "telescope.json");
        if (!File.Exists(configPath))
        {
            await File.WriteAllTextAsync(configPath, TelescopeCommands.DefaultConfigJson, Context.CancellationToken).ConfigureAwait(false);
            Info($"Published {configPath}");
        }

        var providerPath = Path.Combine(providerDir, "TelescopeServiceProvider.cs");
        if (!File.Exists(providerPath))
        {
            await File.WriteAllTextAsync(providerPath, TelescopeCommands.ProviderStub(providersNamespace), Context.CancellationToken).ConfigureAwait(false);
            Info($"Published {providerPath}");
        }

        if (Context.Services.GetService<IEntriesRepository>() is { } repo)
        {
            await repo.EnsureSchemaAsync(Context.CancellationToken).ConfigureAwait(false);
            Info("Telescope database tables verified.");
        }

        Info("Telescope scaffolding installed successfully.");
        return 0;
    }
}

internal sealed class TelescopePublishCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var force = Flag("force");
        var paths = Context.Services.GetService<ApplicationPaths>() ?? new ApplicationPaths();
        var configDir = Path.Combine(paths.BasePath, "config");
        Directory.CreateDirectory(configDir);
        var configPath = Path.Combine(configDir, "telescope.json");

        if (File.Exists(configPath) && !force)
        {
            Comment($"File already exists: {configPath} (use --force to overwrite).");
            return 0;
        }

        await File.WriteAllTextAsync(configPath, TelescopeCommands.DefaultConfigJson, Context.CancellationToken).ConfigureAwait(false);
        Info($"Published Telescope configuration to {configPath}. Dashboard assets are embedded in LaraNet.Telescope.");
        return 0;
    }
}

internal sealed class TelescopePruneCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var repo = Context.Services.GetRequiredService<IEntriesRepository>();
        var hoursStr = Option("hours") ?? "24";
        if (!double.TryParse(hoursStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) || hours < 0)
        {
            Error($"Invalid --hours value: {hoursStr}");
            return 1;
        }

        var keepExceptions = Flag("keep-exceptions");
        var cutoff = DateTimeOffset.UtcNow.AddHours(-hours);
        var deleted = await repo.PruneAsync(cutoff, keepExceptions, Context.CancellationToken).ConfigureAwait(false);
        Info($"{deleted} entries pruned.");
        return 0;
    }
}

internal sealed class TelescopeClearCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var repo = Context.Services.GetRequiredService<IEntriesRepository>();
        await repo.ClearAsync(Context.CancellationToken).ConfigureAwait(false);
        Info("Telescope entries cleared!");
        return 0;
    }
}

internal sealed class TelescopePauseCommand : Command
{
    public override Task<int> HandleAsync()
    {
        var telescope = Context.Services.GetRequiredService<Telescope>();
        telescope.StopRecording();
        Info("Telescope watchers paused successfully.");
        return Task.FromResult(0);
    }
}

internal sealed class TelescopeResumeCommand : Command
{
    public override Task<int> HandleAsync()
    {
        var telescope = Context.Services.GetRequiredService<Telescope>();
        telescope.StartRecording();
        Info("Telescope watchers resumed successfully.");
        return Task.FromResult(0);
    }
}

internal sealed class TelescopeListCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var repo = Context.Services.GetRequiredService<IEntriesRepository>();
        var type = Option("type");
        var tag = Option("tag");
        var limit = int.TryParse(Option("limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 25;
        var json = Flag("json");

        var entries = await repo.GetAsync(
            string.IsNullOrWhiteSpace(type) ? null : type,
            new EntryQueryOptions { Tag = tag, Limit = limit },
            Context.CancellationToken).ConfigureAwait(false);

        if (json)
        {
            var dtos = entries.Select(Http.TelescopeRoutes.ToDto).ToList();
            Line(JsonSerializer.Serialize(new TelescopeListResponse { Entries = dtos, Status = "enabled" }, TelescopeJsonContext.Default.TelescopeListResponse));
            return 0;
        }

        if (entries.Count == 0)
        {
            Comment("No Telescope entries found.");
            return 0;
        }

        foreach (var e in entries)
            Line($"{e.Sequence}\t{e.Uuid:D}\t{e.Type}\t{e.CreatedAt:O}");
        return 0;
    }
}

internal sealed class TelescopeShowCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var repo = Context.Services.GetRequiredService<IEntriesRepository>();
        var idStr = Argument("id");
        if (!Guid.TryParse(idStr, out var uuid))
        {
            Error($"Invalid entry UUID: {idStr}");
            return 1;
        }

        var entry = await repo.FindAsync(uuid, Context.CancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            Error($"Entry {uuid:D} not found.");
            return 1;
        }

        var batch = await repo.GetBatchAsync(entry.BatchId, Context.CancellationToken).ConfigureAwait(false);
        if (Flag("json"))
        {
            var resp = new TelescopeDetailResponse
            {
                Entry = Http.TelescopeRoutes.ToDto(entry),
                Batch = batch.Select(Http.TelescopeRoutes.ToDto).ToList(),
            };
            Line(JsonSerializer.Serialize(resp, TelescopeJsonContext.Default.TelescopeDetailResponse));
            return 0;
        }

        Info($"Entry {entry.Uuid:D} ({entry.Type}) — Batch {entry.BatchId:D} — {entry.CreatedAt:O}");
        Line(entry.Content.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}
