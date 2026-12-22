using LaraNet.Core.Cli;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Data.Events;
using LaraNet.Telescope.Console;
using LaraNet.Telescope.Http;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using LaraNet.Telescope.Watchers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Telescope;

/// <summary>
/// DI registration for LaraNet Telescope (<c>services.AddTelescope(...)</c>).
/// </summary>
public static class TelescopeServiceCollectionExtensions
{
    private static IEnumerable<StartupNotice> TelescopeNotices(IServiceProvider sp)
    {
        var opts = sp.GetRequiredService<TelescopeOptions>();
        var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
        if (opts.EnabledNotice(env, sp.GetService<ConfigRepository>()) is { } notice)
            yield return notice;
    }

    private static IEnumerable<KeyValuePair<string, string>> TelescopeAbout(IServiceProvider sp)
    {
        var opts = sp.GetRequiredService<TelescopeOptions>();
        var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
        var config = sp.GetService<ConfigRepository>();
        yield return new("Enabled", opts.ResolveEnabled(env, config) ? "ON" : "OFF");
        if (opts.EnabledNotice(env, config) is { } notice)
            yield return new(notice.Error ? "Error" : "Warning", notice.Message);
    }

    /// <summary>
    /// Registers LaraNet Telescope services, watchers, commands, authorization middleware, and background buffer writer.
    /// Off by default in <c>production</c> unless explicitly enabled via <see cref="TelescopeOptions.Enabled"/> or
    /// <c>TELESCOPE_ENABLED=true</c>.
    /// </summary>
    public static IServiceCollection AddTelescope(
        this IServiceCollection services,
        Action<TelescopeOptions>? configure = null,
        Action<TelescopeAuthorization>? configureAuth = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var authorization = new TelescopeAuthorization();
        configureAuth?.Invoke(authorization);

        services.AddSingleton(sp =>
        {
            var options = new TelescopeOptions();
            options.ApplyConfig(sp.GetService<ConfigRepository>());
            configure?.Invoke(options);
            PopulateDefaultSecrets(options);
            if (sp.GetService<ConfigRepository>()?.Get("app.key") is string appKey &&
                !string.IsNullOrEmpty(appKey) &&
                !options.SecretsToScrub.Contains(appKey))
                options.SecretsToScrub.Add(appKey);
            return options;
        });
        services.AddSingleton(authorization);
        // The startup warning (or error, in production) for TELESCOPE_ENABLED=no and the like, and the same in `about`.
        services.AddSingleton(new StartupNoticeSource("Telescope", static sp => TelescopeNotices(sp)));
        services.AddSingleton(new AboutSection("Telescope", static sp => TelescopeAbout(sp)));
        services.TryAddSingleton<AuthorizeTelescopeMiddleware>();
        services.TryAddSingleton<TelescopeInertiaMiddleware>();
        services.TryAddSingleton<EmbeddedAssetHandler>();
        services.TryAddSingleton<TelescopeScrubber>();

        // Ensure an EventDispatcher exists for watchers.
        services.TryAddSingleton<EventDispatcher>();
        services.TryAddSingleton<IEventDispatcher>(sp => sp.GetRequiredService<EventDispatcher>());

        // Storage repository: use configured ConnectionFactory if provided; callers can also register a custom IEntriesRepository.
        services.TryAddSingleton<IEntriesRepository>(sp =>
        {
            var opts = sp.GetRequiredService<TelescopeOptions>();
            if (opts.ConnectionFactory is { } factory)
                return new AdoNetEntriesRepository(() => factory(sp), opts.ChunkSize);
            throw new InvalidOperationException(
                "No Telescope storage repository is configured. Set TelescopeOptions.ConnectionFactory or register an IEntriesRepository.");
        });

        services.TryAddSingleton(sp =>
            new TelescopeBuffer(
                sp.GetRequiredService<IEntriesRepository>(),
                sp.GetRequiredService<TelescopeOptions>(),
                sp.GetService<ILogger<TelescopeBuffer>>()));

        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<TelescopeBuffer>());
        services.AddSingleton<IHostedService, TelescopeActivationHostedService>();

        // Telescope's model watcher subscribes to ModelHydrated when Telescope is first resolved, which can be after the first
        // DbContext was built; AddLaraNetObservability asks here so that context still gets the hydration interceptor.
        services.AddSingleton<IModelHydrationDemand>(sp => new TelescopeHydrationDemand(sp));

        services.TryAddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<TelescopeOptions>();
            var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
            var config = sp.GetService<ConfigRepository>();
            var enabled = opts.ResolveEnabled(env, config);

            var telescope = new Telescope(
                opts,
                sp.GetRequiredService<TelescopeBuffer>(),
                sp.GetRequiredService<TelescopeScrubber>(),
                sp.GetRequiredService<IEntriesRepository>(),
                enabled,
                sp.GetService<ICacheStore>());

            if (enabled)
            {
                var events = sp.GetRequiredService<EventDispatcher>();
                var watchers = RegisterWatchers(telescope, events);
                telescope.AttachWatchers(watchers);
            }

            return telescope;
        });

        // Register all 8 Artisan commands.
        TelescopeCommands.Register(services);

        return services;
    }

    /// <summary>Activates all 18 watchers on <paramref name="events"/> when Telescope is enabled.</summary>
    internal static IReadOnlyList<ITelescopeWatcher> RegisterWatchers(Telescope telescope, EventDispatcher events)
    {
        ITelescopeWatcher[] watchers =
        [
            new RequestWatcher(),
            new CommandWatcher(),
            new ScheduleWatcher(),
            new JobWatcher(),
            new BatchWatcher(),
            new ExceptionWatcher(),
            new LogWatcher(),
            new DumpWatcher(),
            new QueryWatcher(),
            new ModelWatcher(),
            new EventWatcher(),
            new MailWatcher(),
            new NotificationWatcher(),
            new GateWatcher(),
            new CacheWatcher(),
            new RedisWatcher(),
            new ViewWatcher(),
            new ClientRequestWatcher(),
        ];

        foreach (var watcher in watchers)
            watcher.Register(telescope, events);

        return watchers;
    }

    private static void PopulateDefaultSecrets(TelescopeOptions options)
    {
        string?[] envSecrets =
        [
            Env.String("APP_KEY"),
            Env.String("DATABASE_URL"),
            Env.String("DB_PASSWORD"),
            Env.String("REDIS_PASSWORD"),
            Env.String("LARANET_TEST_CONNECTION_STRING"),
        ];

        foreach (var secret in envSecrets)
        {
            if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 4 && !options.SecretsToScrub.Contains(secret))
                options.SecretsToScrub.Add(secret);
        }
    }
}

/// <summary>True when Telescope is enabled and its model watcher records hydrations (the watcher's own conditions).</summary>
internal sealed class TelescopeHydrationDemand(IServiceProvider services) : IModelHydrationDemand
{
    public bool Wanted
    {
        get
        {
            var options = services.GetService<TelescopeOptions>();
            if (options is null || !options.Watchers.Model.Enabled || !options.Watchers.Model.Hydrations)
                return false;
            var env = services.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
            return options.ResolveEnabled(env, services.GetService<ConfigRepository>());
        }
    }
}

internal sealed class TelescopeActivationHostedService(Telescope telescope) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (telescope.IsEnabled)
            await telescope.RefreshMonitoredTagsAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
