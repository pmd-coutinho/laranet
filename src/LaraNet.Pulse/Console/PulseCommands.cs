using System.Text;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Pulse.Console;

/// <summary>
/// Registers all Pulse Artisan commands mirroring Laravel Pulse v1.12.0:
/// <c>pulse:check</c>, <c>pulse:work</c>, <c>pulse:clear</c> (with <c>pulse:purge</c> alias),
/// <c>pulse:restart</c>, and <c>pulse:install</c>.
/// </summary>
public static class PulseCommands
{
    public const string RestartCacheKey = "laravel:pulse:restart";

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton(CommandDescriptor.Parse(
            "pulse:check {--once : Run a single server metrics check and exit}",
            static _ => new PulseCheckCommand(),
            "Take a snapshot of the current server's pulse (CPU, memory, disk)"));

        services.AddSingleton(CommandDescriptor.Parse(
            "pulse:work {--stop-when-empty : Stop when the ingest stream is empty}",
            static _ => new PulseWorkCommand(),
            "Process incoming Pulse data from the ingest stream"));

        services.AddSingleton(CommandDescriptor.Parse(
            "pulse:clear {--type= : Comma-separated entry types to purge} {--force : Force the operation without confirmation}",
            static _ => new PulseClearCommand(),
            "Delete all Pulse data from storage"));

        services.AddSingleton(CommandDescriptor.Parse(
            "pulse:purge {--type= : Comma-separated entry types to purge} {--force : Force the operation without confirmation}",
            static _ => new PulseClearCommand(),
            "Alias for pulse:clear — delete Pulse data from storage"));

        services.AddSingleton(CommandDescriptor.Parse(
            "pulse:restart",
            static _ => new PulseRestartCommand(),
            "Restart any running pulse:check and pulse:work daemon processes"));

        services.AddSingleton(CommandDescriptor.Parse(
            "pulse:install {--force : Overwrite existing files}",
            static _ => new PulseInstallCommand(),
            "Scaffold app/Providers/PulseServiceProvider.cs and a reference copy of Laravel's config/pulse.json"));
    }

    /// <summary>Printed when <c>pulse:install</c> writes <c>config/pulse.json</c>, so nobody expects edits to it to take effect.</summary>
    internal const string ReferenceCopyNote =
        "config/pulse.json is a reference copy of Laravel Pulse's defaults: LaraNet does not load config/*.json, so editing it changes nothing. "
        + "Set options in AddPulse(options => ...) or put pulse.* keys in an IConfigFile.";

    internal static async Task<long> ReadRestartTimestampAsync(ICacheStore? cache, CancellationToken ct)
    {
        if (cache is null)
            return 0;
        try
        {
            var bytes = await cache.GetAsync(RestartCacheKey, ct).ConfigureAwait(false);
            if (bytes is { Length: > 0 } && long.TryParse(Encoding.UTF8.GetString(bytes), out var ts))
                return ts;
        }
        catch { }
        return 0;
    }
}

internal sealed class PulseCheckCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var pulse = Context.Services.GetRequiredService<Pulse>();
        var events = Context.Services.GetRequiredService<EventDispatcher>();
        var cache = Context.Services.GetService<ICacheStore>();
        var ct = Context.CancellationToken;
        var once = Flag("once");
        var startedAt = await PulseCommands.ReadRestartTimestampAsync(cache, ct).ConfigureAwait(false);
        var instance = Environment.MachineName;
        var baseDelay = pulse.Options.WorkerRetryBaseDelay <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(250)
            : pulse.Options.WorkerRetryBaseDelay;
        var consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                events.Dispatch(new PulseSharedBeat(now, instance));
                events.Dispatch(new PulseIsolatedBeat(now, instance));
                await pulse.FlushAsync(ct).ConfigureAwait(false);

                if (consecutiveFailures > 0)
                {
                    Info("pulse:check recovered after transient outage.");
                    consecutiveFailures = 0;
                }

                if (once)
                    break;

                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                pulse.ReportException(ex);
                if (consecutiveFailures == 1)
                    Warn($"pulse:check encountered an outage ({ex.Message}); retrying with back-off.");

                if (once)
                    break;

                var delay = ComputeBackoff(baseDelay, consecutiveFailures);
                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }

            var currentRestart = await PulseCommands.ReadRestartTimestampAsync(cache, ct).ConfigureAwait(false);
            if (currentRestart != startedAt)
            {
                Info("Restart signal received; exiting pulse:check.");
                break;
            }
        }

        Info("Pulse server check complete.");
        return 0;
    }

    internal static TimeSpan ComputeBackoff(TimeSpan baseDelay, int failureCount)
    {
        var multiplier = 1 << Math.Min(failureCount - 1, 5);
        var ms = Math.Min(5000, baseDelay.TotalMilliseconds * multiplier);
        return TimeSpan.FromMilliseconds(Math.Max(10, ms));
    }
}

internal sealed class PulseWorkCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var pulse = Context.Services.GetRequiredService<Pulse>();
        var cache = Context.Services.GetService<ICacheStore>();
        var ct = Context.CancellationToken;
        var stopWhenEmpty = Flag("stop-when-empty");
        var startedAt = await PulseCommands.ReadRestartTimestampAsync(cache, ct).ConfigureAwait(false);
        var baseDelay = pulse.Options.WorkerRetryBaseDelay <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(250)
            : pulse.Options.WorkerRetryBaseDelay;
        var total = 0;
        var consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            var digested = 0;
            try
            {
                digested = await pulse.Ingest.DigestAsync(pulse.Storage, ct).ConfigureAwait(false);
                total += digested;

                if (consecutiveFailures > 0)
                {
                    Info("pulse:work recovered after transient outage.");
                    consecutiveFailures = 0;
                }

                if (digested > 0)
                {
                    var (chances, outOf) = pulse.Options.TrimLottery;
                    if (chances > 0 && outOf > 0 && Random.Shared.Next(outOf) < chances)
                        await pulse.Storage.TrimAsync(pulse.Options.TrimKeep, ct).ConfigureAwait(false);
                }

                if (stopWhenEmpty && digested == 0)
                    break;

                if (digested == 0)
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                pulse.ReportException(ex);
                if (consecutiveFailures == 1)
                    Warn($"pulse:work encountered an outage ({ex.Message}); retrying with back-off.");

                var delay = PulseCheckCommand.ComputeBackoff(baseDelay, consecutiveFailures);
                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }

            var currentRestart = await PulseCommands.ReadRestartTimestampAsync(cache, ct).ConfigureAwait(false);
            if (currentRestart != startedAt)
            {
                Info("Restart signal received; exiting pulse:work.");
                break;
            }
        }

        Info($"Pulse worker digested {total} item(s).");
        return 0;
    }
}

internal sealed class PulseClearCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        // Laravel Pulse's ClearCommand uses ConfirmableTrait: in production it asks unless --force is passed.
        // The console host registers ApplicationEnvironment from --env / app.env; without it, use core's resolution.
        var environment = Context.Services.GetService<ApplicationEnvironment>()?.Name
            ?? FrameworkCommands.EnvironmentName(Context.Services);
        if (!FrameworkCommands.ConfirmToProceed(this, environment, "Application In Production"))
            return Failure;

        var pulse = Context.Services.GetRequiredService<Pulse>();
        var rawType = Option("type");
        List<string>? types = string.IsNullOrWhiteSpace(rawType)
            ? null
            : rawType.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        await pulse.Storage.PurgeAsync(types, Context.CancellationToken).ConfigureAwait(false);
        Info(types is null
            ? "All Pulse data has been cleared."
            : $"Cleared Pulse data for types: {string.Join(", ", types)}.");
        return 0;
    }
}

internal sealed class PulseRestartCommand : Command
{
    public override async Task<int> HandleAsync()
    {
        var cache = Context.Services.GetService<ICacheStore>();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        if (cache is not null)
            await cache.ForeverAsync(PulseCommands.RestartCacheKey, Encoding.UTF8.GetBytes(ts), Context.CancellationToken).ConfigureAwait(false);

        Info("Broadcasting Pulse restart signal.");
        return 0;
    }
}

internal sealed class PulseInstallCommand : Command
{
    /// <summary>
    /// The <c>config/pulse.json</c> that <c>pulse:install</c> writes: Laravel Pulse's <c>config/pulse.php</c> defaults, as
    /// a reference copy. LaraNet does not load <c>config/*.json</c>; the command says so when it writes the file.
    /// <c>enabled</c> is <c>null</c> where Laravel has <c>env('PULSE_ENABLED', true)</c>: unset, Pulse follows
    /// <c>PULSE_ENABLED</c> and is otherwise on everywhere except <c>APP_ENV=production</c>.
    /// </summary>
    internal const string ConfigJson = """
        {
          "pulse": {
            "enabled": null,
            "path": "pulse",
            "domain": null,
            "ingest": {
              "driver": "storage",
              "buffer": 5000
            },
            "storage": {
              "database": {
                "chunk": 1000
              }
            },
            "recorders": {
              "slow_requests": { "threshold": 1000 },
              "slow_queries": { "threshold": 1000 },
              "slow_jobs": { "threshold": 1000 },
              "slow_outgoing_requests": { "threshold": 1000 }
            }
          }
        }

        """;

    /// <summary>The <c>app/Providers/PulseServiceProvider.cs</c> that <c>pulse:install</c> writes, in <paramref name="ns"/>.</summary>
    internal static string ProviderStub(string ns) => $$"""
        using LaraNet.Core.Auth;

        namespace {{ns}};

        /// <summary>
        /// Pulse's authorization (Laravel's <c>Gate::define('viewPulse', ...)</c>). Pulse is off in production unless
        /// PULSE_ENABLED=true; outside the local environment every request is denied until viewPulse allows it.
        /// Call it from AddGate: <c>services.AddGate&lt;User&gt;(gate =&gt; PulseServiceProvider.ConfigureGate(gate, user =&gt; user.Email == "admin@example.com"));</c>
        /// </summary>
        public static class PulseServiceProvider
        {
            public static void ConfigureGate<TUser>(Gate<TUser> gate, Func<TUser, bool> isAllowed) where TUser : class
            {
                gate.Define("viewPulse", user => isAllowed(user));
            }
        }

        """;

    public override async Task<int> HandleAsync()
    {
        var force = Flag("force");
        var paths = Context.Services.GetService<ApplicationPaths>() ?? new ApplicationPaths();
        var ct = Context.CancellationToken;
        if (!ApplicationNamespace.TryProviders(paths, out var providersNamespace, out var namespaceError))
        {
            Components.Error(namespaceError);
            return Failure;
        }

        var configDir = Path.Combine(paths.BasePath, "config");
        Directory.CreateDirectory(configDir);
        var configPath = Path.Combine(configDir, "pulse.json");
        if (force || !File.Exists(configPath))
        {
            await File.WriteAllTextAsync(configPath, ConfigJson, ct).ConfigureAwait(false);
            Info($"Created {configPath}");
            Comment(PulseCommands.ReferenceCopyNote);
        }

        var providerDir = Path.Combine(paths.BasePath, "app", "Providers");
        Directory.CreateDirectory(providerDir);
        var providerPath = Path.Combine(providerDir, "PulseServiceProvider.cs");
        if (force || !File.Exists(providerPath))
        {
            await File.WriteAllTextAsync(providerPath, ProviderStub(providersNamespace), ct).ConfigureAwait(false);
            Info($"Created {providerPath}");
        }

        Info("Pulse installed. Register services.AddPulse(...) and router.MapPulse(...) in Program.cs.");
        return 0;
    }
}
