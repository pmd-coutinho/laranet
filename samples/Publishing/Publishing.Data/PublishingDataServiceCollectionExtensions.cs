using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Publishing.Data;

public static class PublishingDataServiceCollectionExtensions
{
    public const int DefaultMaxPoolSize = 32;
    public const int DefaultTimeoutSeconds = 15;

    public static string NormalizeConnectionString(
        string connectionString,
        int maxPoolSize = DefaultMaxPoolSize,
        int timeoutSeconds = DefaultTimeoutSeconds)
    {
        var csb = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = maxPoolSize,
            Timeout = timeoutSeconds,
            CommandTimeout = timeoutSeconds,
            Enlist = false
        };
        return csb.ConnectionString;
    }

    public static IServiceCollection AddPublishingData(
        this IServiceCollection services,
        string connectionString,
        int maxPoolSize = DefaultMaxPoolSize,
        int timeoutSeconds = DefaultTimeoutSeconds,
        Action<DbContextOptionsBuilder>? configureDbContext = null,
        Action<IServiceProvider, DbContextOptionsBuilder>? configureDbContextWithServices = null)
    {
        var normalized = NormalizeConnectionString(connectionString, maxPoolSize, timeoutSeconds);

        // The container disposes both resources. Start listening before opening any connections.
        services.AddSingleton(_ => new DbDiagnosticsTracker(enabled: true, maxPoolSize: maxPoolSize));
        services.AddSingleton(sp => new NpgsqlDataSourceBuilder(normalized)
        {
            Name = sp.GetRequiredService<DbDiagnosticsTracker>().PoolName
        }.Build());

        services.AddDbContextPool<PublishingDbContext>((sp, options) =>
        {
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>());
            configureDbContext?.Invoke(options);
            // M16: e.g. LaraNet.Data's interceptors (model events, after-commit callbacks).
            configureDbContextWithServices?.Invoke(sp, options);
        }, poolSize: Math.Max(128, maxPoolSize * 4));

        services.AddScoped<IPostStore, EfPostStore>();
        services.TryAddSingleton<IPublishFailureInjector>(NoOpPublishFailureInjector.Instance);
        services.TryAddSingleton<INotificationWorkerFailureInjector>(NoOpNotificationWorkerFailureInjector.Instance);
        services.TryAddSingleton<DeduplicatingNotificationReceiver>();
        services.TryAddSingleton<INotificationReceiver>(static sp => sp.GetRequiredService<DeduplicatingNotificationReceiver>());
        services.TryAddSingleton<NotificationWorkerSignal>();
        services.TryAddSingleton<NotificationWorkerOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PublicationNotificationWorker>();
        return services;
    }

    public static IServiceCollection AddInMemoryPublishingData(this IServiceCollection services)
    {
        services.AddSingleton(_ => new DbDiagnosticsTracker(enabled: false, maxPoolSize: 0));
        services.AddSingleton<IPostStore, InMemoryPostStore>();
        services.TryAddSingleton<IPublishFailureInjector>(NoOpPublishFailureInjector.Instance);
        services.TryAddSingleton<INotificationWorkerFailureInjector>(NoOpNotificationWorkerFailureInjector.Instance);
        services.TryAddSingleton<DeduplicatingNotificationReceiver>();
        services.TryAddSingleton<INotificationReceiver>(static sp => sp.GetRequiredService<DeduplicatingNotificationReceiver>());
        services.TryAddSingleton<NotificationWorkerSignal>();
        return services;
    }
}
