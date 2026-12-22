using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Pulse.Console;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Recorders;
using LaraNet.Pulse.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Pulse;

/// <summary>DI registration for <c>LaraNet.Pulse</c> (off by default in production unless explicitly enabled).</summary>
public static class PulseServiceCollectionExtensions
{
    public static IServiceCollection AddPulse(
        this IServiceCollection services,
        Action<PulseOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<EventDispatcher>();
        services.TryAddSingleton<IEventDispatcher>(sp => sp.GetRequiredService<EventDispatcher>());
        services.TryAddSingleton<ServerMetricsCollector>();
        services.TryAddSingleton<Http.PulseAuthorization>();
        services.TryAddSingleton<Http.AuthorizePulseMiddleware>();
        services.TryAddSingleton<Http.PulseInertiaMiddleware>();

        services.TryAddSingleton(sp =>
        {
            var opts = new PulseOptions();
            opts.ApplyConfig(sp.GetService<ConfigRepository>());

            var appKey = Environment.GetEnvironmentVariable("APP_KEY");
            if (!string.IsNullOrWhiteSpace(appKey))
                opts.SecretsToScrub.Add(appKey);

            configure?.Invoke(opts);
            return opts;
        });

        // The startup warning (or error, in production) for PULSE_ENABLED=off and the like, and the same in `about`.
        services.AddSingleton(new StartupNoticeSource("Pulse", static sp => PulseNotices(sp)));
        services.AddSingleton(new AboutSection("Pulse", static sp => PulseAbout(sp)));

        services.TryAddSingleton(sp => new PulseScrubber(sp.GetRequiredService<PulseOptions>()));

        services.TryAddSingleton<IPulseStorage>(sp =>
        {
            var opts = sp.GetRequiredService<PulseOptions>();
            if (opts.ConnectionFactory is { } factory)
                return new DatabasePulseStorage(() => factory(sp), opts.ChunkSize, sp.GetService<TimeProvider>());
            throw new InvalidOperationException(
                "No Pulse storage configured. Set PulseOptions.ConnectionFactory or register an IPulseStorage.");
        });

        services.TryAddSingleton<IPulseIngest>(sp =>
        {
            var opts = sp.GetRequiredService<PulseOptions>();
            return string.Equals(opts.IngestDriver, "null", StringComparison.OrdinalIgnoreCase)
                ? new NullPulseIngest()
                : new StoragePulseIngest(sp.GetRequiredService<IPulseStorage>());
        });

        services.TryAddSingleton(sp =>
            new PulseBuffer(
                sp.GetRequiredService<IPulseIngest>(),
                sp.GetRequiredService<PulseOptions>(),
                sp.GetService<ILogger<PulseBuffer>>()));

        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<PulseBuffer>());
        services.AddSingleton<IHostedService, PulseActivationHostedService>();
        services.TryAddSingleton(sp => new Cards.PulseCardProvider(sp.GetRequiredService<Pulse>()));

        services.TryAddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<PulseOptions>();
            var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
            var config = sp.GetService<ConfigRepository>();
            var enabled = opts.ResolveEnabled(env, config);

            var pulse = new Pulse(
                opts,
                sp.GetRequiredService<PulseBuffer>(),
                sp.GetRequiredService<PulseScrubber>(),
                sp.GetRequiredService<IPulseStorage>(),
                sp.GetRequiredService<IPulseIngest>(),
                enabled,
                sp.GetService<TimeProvider>(),
                sp.GetService<IPulseUserResolver>());

            if (enabled)
            {
                var events = sp.GetRequiredService<EventDispatcher>();
                var collector = sp.GetRequiredService<ServerMetricsCollector>();
                var recorders = RegisterRecorders(pulse, events, collector);
                pulse.AttachRecorders(recorders);
            }

            return pulse;
        });

        PulseCommands.Register(services);
        return services;
    }

    internal static IReadOnlyList<IPulseRecorder> RegisterRecorders(
        Pulse pulse,
        EventDispatcher events,
        ServerMetricsCollector collector)
    {
        IPulseRecorder[] recorders =
        [
            new ServersRecorder(collector),
            new SlowRequestsRecorder(),
            new SlowQueriesRecorder(),
            new SlowJobsRecorder(),
            new SlowOutgoingRequestsRecorder(),
            new ExceptionsRecorder(),
            new QueuesRecorder(),
            new CacheInteractionsRecorder(),
            new UserRequestsRecorder(),
            new UserJobsRecorder(),
        ];

        foreach (var recorder in recorders)
            recorder.Register(pulse, events);

        return recorders;
    }

    private static IEnumerable<StartupNotice> PulseNotices(IServiceProvider sp)
    {
        var opts = sp.GetRequiredService<PulseOptions>();
        var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
        if (opts.EnabledNotice(env, sp.GetService<ConfigRepository>()) is { } notice)
            yield return notice;
    }

    private static IEnumerable<KeyValuePair<string, string>> PulseAbout(IServiceProvider sp)
    {
        var opts = sp.GetRequiredService<PulseOptions>();
        var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
        var config = sp.GetService<ConfigRepository>();
        yield return new("Enabled", opts.ResolveEnabled(env, config) ? "ON" : "OFF");
        if (opts.EnabledNotice(env, config) is { } notice)
            yield return new(notice.Error ? "Error" : "Warning", notice.Message);
    }
}

/// <summary>Ensures the <see cref="Pulse"/> singleton is materialized at host startup so recorders subscribe immediately.</summary>
internal sealed class PulseActivationHostedService(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<Pulse>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
