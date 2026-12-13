using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using PoC.App.App.Http.Middleware;
using PoC.App.App.Services;
using PoC.Data;

namespace PoC.App.App.Providers;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    private readonly string? _connectionString;
    private readonly int _maxPoolSize;

    public AppServiceProvider()
        : this(
            Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING"),
            int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var parsed)
                ? parsed
                : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize)
    {
    }

    public AppServiceProvider(string? connectionString, int maxPoolSize = PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize)
    {
        _connectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        _maxPoolSize = maxPoolSize > 0 ? maxPoolSize : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
    }

    public override void Register(IServiceCollection services)
    {
        // Register source-generated controllers (zero reflection)
        GeneratedRouteRegistry.RegisterControllers(services);

        // Register application services, route model binders & functional middlewares
        services.AddScoped<IUserService, InMemoryUserService>();

        if (_connectionString is not null)
        {
            services.AddPublishingData(_connectionString, _maxPoolSize);
            services.AddRouteModelBinder<Post, string, DatabasePostRouteModelBinder>();
        }
        else
        {
            services.AddInMemoryPublishingData();
            services.AddRouteModelBinder<Post, string, InMemoryPostRepository>();
        }

        // These middlewares keep all state on the request or in method locals.
        services.AddSingleton<RequestTimingMiddleware>();
        services.AddSingleton<CorrelationIdMiddleware>();
        services.AddSingleton<AuthMiddleware>();
    }

    public override void Boot(IServiceProvider app)
    {
        // Phase 2 post-build initialization hook
    }
}
