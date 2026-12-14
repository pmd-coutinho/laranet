using LaraNet.Core.Auth;
using LaraNet.Data;
using LaraNet.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PoC.App.App.Http.Controllers;
using PoC.App.App.Http.Middleware;
using PoC.App.App.Services;
using PoC.Data;

namespace PoC.App.App.Providers;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    private readonly string? _connectionString;
    private readonly int _maxPoolSize;
    private readonly Action<DbContextOptionsBuilder>? _configureDbContext;

    public AppServiceProvider()
        : this(
            Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING"),
            int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var parsed)
                ? parsed
                : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize)
    {
    }

    public AppServiceProvider(
        string? connectionString,
        int maxPoolSize = PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize,
        Action<DbContextOptionsBuilder>? configureDbContext = null)
    {
        _connectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        _maxPoolSize = maxPoolSize > 0 ? maxPoolSize : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
        _configureDbContext = configureDbContext;
    }

    public override void Register(IServiceCollection services)
    {
        // Register source-generated controllers (zero reflection)
        GeneratedRouteRegistry.RegisterControllers(services);
        // WWW-Authenticate: Bearer on the 401 from AuthorAuthenticationMiddleware and from [CurrentUser]/[Can].
        services.AddAuthenticationChallenge("Bearer");

        // Register application services, route model binders & functional middlewares
        services.AddScoped<IUserService, InMemoryUserService>();

        if (_connectionString is not null)
        {
            services.AddPublishingData(_connectionString, _maxPoolSize, configureDbContext: _configureDbContext);
            services.AddLaraNetData<PublishingDbContext>();
        }
        else
        {
            services.AddInMemoryPublishingData();
        }

        // Stateless adapters/controllers are resolved once per request. Avoid growing the
        // scope's service cache while keeping the store and DbContext request-scoped.
        // (Route model binders and DraftEditPolicy are registered transient by RegisterControllers.)
        services.Replace(ServiceDescriptor.Transient<PostController, PostController>());
        services.Replace(ServiceDescriptor.Transient<DirectPublishingController, DirectPublishingController>());
        services.Replace(ServiceDescriptor.Transient<HelperPublishingController, HelperPublishingController>());

        // These middlewares keep all state on the request or in method locals.
        services.AddSingleton<RequestTimingMiddleware>();
        services.AddSingleton<CorrelationIdMiddleware>();
        services.AddSingleton<AuthMiddleware>();
        services.AddSingleton(_ => new AuthorTokenAuthenticator(
            Environment.GetEnvironmentVariable("LARANET_AUTH_SIGNING_KEY")));
        services.AddSingleton<AuthorAuthenticationMiddleware>();

        // M4: per-request authorizer (zero reflection, no ambient state).
        services.AddAuthorizer();
    }

    public override void Boot(IServiceProvider app)
    {
        // Phase 2 post-build initialization hook
    }
}
