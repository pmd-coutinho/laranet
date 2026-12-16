using LaraNet.Core.Broadcasting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Broadcasting;

/// <summary>Registers broadcasting and the websocket server.</summary>
public static class BroadcastServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IBroadcastManager"/>, the channel rules, and the in-process broadcast queue with its worker.
    /// </summary>
    public static IServiceCollection AddBroadcasting(this IServiceCollection services, Action<BroadcastingOptions>? configure = null)
    {
        var options = new BroadcastingOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(static sp =>
        {
            var channels = new BroadcastChannels();
            foreach (var register in sp.GetRequiredService<BroadcastingOptions>().ChannelRegistrations)
                register(channels);
            return channels;
        });
        services.TryAddSingleton(static sp => new BroadcastManager(
            sp.GetRequiredService<BroadcastingOptions>(), sp, sp.GetRequiredService<BroadcastChannels>()));
        services.TryAddSingleton<IBroadcastManager>(static sp => sp.GetRequiredService<BroadcastManager>());
        services.TryAddSingleton(static sp => new BackgroundBroadcastQueue(sp.GetRequiredService<BroadcastingOptions>(), sp.GetService<ILogger<BackgroundBroadcastQueue>>()));
        services.TryAddSingleton<IBroadcastQueue>(static sp => sp.GetRequiredService<BackgroundBroadcastQueue>());
        services.TryAddSingleton(static sp => new BroadcastQueueWorker(
            sp.GetRequiredService<BackgroundBroadcastQueue>(),
            sp.GetRequiredService<IBroadcastManager>(),
            sp.GetService<ILogger<BroadcastQueueWorker>>(),
            sp.GetService<IBroadcastQueue>()));
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<BroadcastQueueWorker>());
        return services;
    }

    /// <summary>
    /// Runs the websocket server in this app: register the routes with <c>router.MapBroadcastServer(server)</c>.
    /// Scaling is in-memory unless an <see cref="IBroadcastScaling"/> (Redis, PostgreSQL) is registered.
    /// </summary>
    public static IServiceCollection AddBroadcastServer(this IServiceCollection services, Action<BroadcastServerOptions> configure)
    {
        var options = new BroadcastServerOptions();
        configure(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IBroadcastScaling>(static _ => new LocalBroadcastScaling());
        services.TryAddSingleton(static sp => new BroadcastServer(
            sp.GetRequiredService<BroadcastServerOptions>(),
            sp.GetRequiredService<IBroadcastScaling>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Broadcasting.Server")));
        services.AddSingleton<IHostedService>(static sp => new BroadcastServerService(sp.GetRequiredService<BroadcastServer>()));
        return services;
    }
}
