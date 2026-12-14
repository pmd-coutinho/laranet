using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using LaraServiceProvider = LaraNet.Core.DependencyInjection.ServiceProvider;

namespace LaraNet.Core.Hosting;

/// <summary>
/// Fluent Laravel-inspired application bootstrapper implementing two-phase ServiceProvider initialization.
/// </summary>
public sealed class Application : IAsyncDisposable, IDisposable
{
    public IServiceProvider Services { get; }
    public IRouter Router { get; }
    public IHttpKernel Kernel { get; }
    public AppConfig Config { get; }

    private readonly IReadOnlyList<ServiceDescriptor> _registrations;
    private readonly Func<IServiceProvider, IMiddleware>[] _globalMiddleware;
    private readonly IReadOnlyList<string> _validationErrors;

    internal Application(
        IServiceProvider services,
        IRouter router,
        IHttpKernel kernel,
        AppConfig config,
        IReadOnlyList<ServiceDescriptor> registrations,
        Func<IServiceProvider, IMiddleware>[] globalMiddleware,
        IReadOnlyList<string> validationErrors)
    {
        Services = services;
        Router = router;
        Kernel = kernel;
        Config = config;
        _registrations = registrations;
        _globalMiddleware = globalMiddleware;
        _validationErrors = validationErrors;
    }

    /// <summary>
    /// The startup validation errors that <see cref="ApplicationBuilder.Build(string[])"/> kept instead of throwing,
    /// because the process was started with <c>--routes</c>. Always empty for an application built with <c>Build()</c>.
    /// </summary>
    public IReadOnlyList<string> ValidationErrors => _validationErrors;

    public static ApplicationBuilder Configure() => new();

    public Task RunAsync(int port = 8080, CancellationToken ct = default)
    {
        // Built with Build(args) and --routes: the validation errors were kept for the listing, never serve requests.
        if (_validationErrors.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine + Environment.NewLine, _validationErrors));
        return ServerBootstrap.RunAsync(Kernel, port, Services.GetServices<IHostedService>(), ct);
    }

    /// <summary>
    /// Runs on the port given as <c>--port 5080</c> or <c>--port=5080</c> in <paramref name="args"/>, or on
    /// <paramref name="defaultPort"/>. Other arguments are ignored. An invalid port throws <see cref="ArgumentException"/>.
    /// With <c>--routes</c>, writes the route listing (<see cref="WriteRoutes"/>) to standard output and returns
    /// without starting Kestrel or any <c>IHostedService</c> worker. The application was already built by then, so
    /// every provider's <c>Register</c> and <c>Boot</c> has run (see <see cref="DependencyInjection.ServiceProvider.IsListingRoutes"/>
    /// to skip expensive <c>Boot</c> work). When the application was built with <c>Build(args)</c> and failed
    /// validation, the validation errors follow the listing on standard error and the exit code is 1.
    /// </summary>
    public Task RunAsync(string[] args, int defaultPort = 8080, CancellationToken ct = default)
    {
        if (IsRouteListingRequested(args))
        {
            if (WriteRoutes(Console.Out, Console.Error) != 0)
                Environment.ExitCode = 1;
            return Task.CompletedTask;
        }
        return RunAsync(ParsePort(args, defaultPort), ct);
    }

    /// <summary>True when <paramref name="args"/> contains <c>--routes</c>.</summary>
    public static bool IsRouteListingRequested(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Array.IndexOf(args, "--routes") >= 0;
    }

    /// <summary>
    /// Describes every mapped route: method, template, action, middleware in the order it runs, whether it needs a user,
    /// its <c>[Can]</c> checks, its parameters and the class and lifetime registered for each service it resolves.
    /// Uses reflection over the metadata the source generator emits; call it from tooling, not per request.
    /// </summary>
    public IReadOnlyList<RouteDescription> DescribeRoutes()
        => RouteListing.Describe(Router.Endpoints, _registrations, Services, _globalMiddleware);

    /// <summary>
    /// Writes <see cref="DescribeRoutes"/> as plain text, one block per route, then any <see cref="ValidationErrors"/>
    /// to <paramref name="errors"/> (or to <paramref name="output"/> when it is null). Returns 0, or 1 when there are validation errors.
    /// </summary>
    public int WriteRoutes(TextWriter output, TextWriter? errors = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Write(RouteListing.Format(DescribeRoutes()));
        output.Flush();
        if (_validationErrors.Count == 0)
            return 0;

        errors ??= output;
        errors.WriteLine();
        errors.WriteLine(_validationErrors.Count == 1
            ? "Build() would have thrown this startup validation error:"
            : $"Build() would have thrown on these {_validationErrors.Count} startup validation errors:");
        foreach (var error in _validationErrors)
        {
            errors.WriteLine();
            errors.WriteLine(error);
        }
        errors.Flush();
        return 1;
    }

    /// <summary>Reads <c>--port N</c> or <c>--port=N</c> from command-line arguments.</summary>
    public static int ParsePort(string[] args, int defaultPort = 8080)
    {
        ArgumentNullException.ThrowIfNull(args);
        var port = defaultPort;
        for (var i = 0; i < args.Length; i++)
        {
            string? value = null;
            if (args[i] == "--port")
                value = i + 1 < args.Length ? args[++i] : throw new ArgumentException("--port requires a value.", nameof(args));
            else if (args[i].StartsWith("--port=", StringComparison.Ordinal))
                value = args[i]["--port=".Length..];
            else
                continue;

            if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) ||
                port is < 1 or > 65535)
                throw new ArgumentException($"--port must be a number from 1 to 65535 (got '{value}').", nameof(args));
        }
        return port;
    }

    public ValueTask DisposeAsync()
        => Services is IAsyncDisposable asyncDisposable
            ? asyncDisposable.DisposeAsync()
            : ValueTask.CompletedTask;

    public void Dispose()
    {
        if (Services is IDisposable disposable)
            disposable.Dispose();
    }
}

public sealed class ApplicationBuilder
{
    private readonly List<LaraServiceProvider> _providers = [];
    private readonly List<Action<IServiceCollection>> _serviceConfigurators = [];
    private readonly List<Func<IServiceProvider, IMiddleware>> _globalMiddlewares = [];
    private readonly List<Action<IRouter>> _routeConfigurators = [];
    private AppConfig? _config;

    public ApplicationBuilder WithConfig(string? jsonFilePath = null)
    {
        _config = AppConfig.Load(jsonFilePath);
        return this;
    }

    public ApplicationBuilder WithConfig(AppConfig config)
    {
        _config = config;
        return this;
    }

    public ApplicationBuilder WithProviders(Action<ProviderRegistry> configure)
    {
        var registry = new ProviderRegistry(_providers);
        configure(registry);
        return this;
    }

    public ApplicationBuilder WithServices(Action<IServiceCollection> configure)
    {
        _serviceConfigurators.Add(configure);
        return this;
    }

    public ApplicationBuilder WithWorker<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWorker>() where TWorker : class, IHostedService
    {
        _serviceConfigurators.Add(static services =>
        {
            services.TryAddSingleton<TWorker>();
            services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<TWorker>());
        });
        return this;
    }

    public ApplicationBuilder WithWorker<TWorker>(Func<IServiceProvider, TWorker> factory) where TWorker : class, IHostedService
    {
        ArgumentNullException.ThrowIfNull(factory);
        _serviceConfigurators.Add(services =>
        {
            services.AddSingleton<IHostedService>(sp => factory(sp));
        });
        return this;
    }

    public ApplicationBuilder WithMiddleware(Action<MiddlewareRegistry> configure)
    {
        var registry = new MiddlewareRegistry(_globalMiddlewares, _serviceConfigurators);
        configure(registry);
        return this;
    }

    public ApplicationBuilder WithRoutes(Action<RouteRegistry> configure)
    {
        var registry = new RouteRegistry(_routeConfigurators);
        configure(registry);
        return this;
    }

    /// <summary>
    /// Builds the application. Throws <see cref="InvalidOperationException"/> when a route fails startup validation:
    /// a missing service or middleware registration, a route that needs a user but runs no middleware, or an explicit
    /// template that cannot supply a route value.
    /// </summary>
    public Application Build() => Build(deferValidation: false);

    /// <summary>
    /// Builds the application like <see cref="Build()"/>, except that when <paramref name="args"/> contains
    /// <c>--routes</c> the startup validation errors are kept in <see cref="Application.ValidationErrors"/> instead
    /// of thrown, so <c>RunAsync(args)</c> can list the routes, print the errors and exit with code 1.
    /// Exceptions from your own providers and route definitions still throw.
    /// Under <c>--routes</c> the container is built and every provider's <c>Register</c> and <c>Boot</c> runs as usual,
    /// with <see cref="DependencyInjection.ServiceProvider.IsListingRoutes"/> set to true so <c>Boot</c> can skip work the
    /// listing does not need (migrations, warm-up, connections).
    /// </summary>
    public Application Build(string[] args) => Build(deferValidation: Application.IsRouteListingRequested(args));

    private Application Build(bool deferValidation)
    {
        var config = _config ?? AppConfig.Load();
        var services = new ServiceCollection();
        var router = new RadixRouter();
        var validationErrors = new List<string>();
        if (deferValidation)
            router.DeferredValidationErrors = validationErrors;

        services.AddSingleton(config);
        services.AddSingleton<IRouter>(router);

        // Phase 1: Register all ServiceProviders and service bindings
        foreach (var provider in _providers)
            provider.IsListingRoutes = deferValidation;
        foreach (var provider in _providers)
            provider.Register(services);

        foreach (var configureServices in _serviceConfigurators)
            configureServices(services);

        var serviceProvider = services.BuildServiceProvider();

        // Phase 2: Boot all ServiceProviders (safe to resolve registered services)
        foreach (var provider in _providers)
            provider.Boot(serviceProvider);

        // Register routes
        foreach (var configureRoutes in _routeConfigurators)
            configureRoutes(router);

        router.DeferredValidationErrors = null;
        var globalMiddlewares = _globalMiddlewares.ToArray();

        // Fail at startup, not on the first request, when a route needs an unregistered service or middleware.
        Validate(() => RouteBindingValidator.ValidateServices(router.Endpoints, serviceProvider));
        Validate(() => RouteBindingValidator.ValidateMiddleware(router.Endpoints, globalMiddlewares, serviceProvider));
        Validate(() => RouteBindingValidator.ValidateAuthentication(router.Endpoints, hasGlobalMiddleware: globalMiddlewares.Length > 0));

        var kernel = new HttpKernel(serviceProvider, router, globalMiddlewares);
        return new Application(serviceProvider, router, kernel, config, services.ToArray(), globalMiddlewares, validationErrors);

        void Validate(Action check)
        {
            if (!deferValidation)
            {
                check();
                return;
            }
            try
            {
                check();
            }
            catch (InvalidOperationException error)
            {
                validationErrors.Add(error.Message);
            }
        }
    }
}

public sealed class ProviderRegistry(List<LaraServiceProvider> providers)
{
    public ProviderRegistry Add<TProvider>() where TProvider : LaraServiceProvider, new()
    {
        providers.Add(new TProvider());
        return this;
    }

    public ProviderRegistry Add(LaraServiceProvider provider)
    {
        providers.Add(provider);
        return this;
    }
}

public sealed class MiddlewareRegistry(
    List<Func<IServiceProvider, IMiddleware>> globalMiddlewares,
    List<Action<IServiceCollection>> serviceConfigurators)
{
    public MiddlewareRegistry Use<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>() where TMiddleware : class, IMiddleware
    {
        serviceConfigurators.Add(static s => s.AddScoped<TMiddleware>());
        globalMiddlewares.Add(MiddlewareFactory.For<TMiddleware>());
        return this;
    }

    public MiddlewareRegistry UseSingleton<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>() where TMiddleware : class, IMiddleware
    {
        serviceConfigurators.Add(static s => s.AddSingleton<TMiddleware>());
        globalMiddlewares.Add(MiddlewareFactory.For<TMiddleware>());
        return this;
    }
}

public sealed class RouteRegistry(List<Action<IRouter>> routeConfigurators)
{
    public RouteRegistry Load<TRoutes>() where TRoutes : IRouteDefinition
    {
        routeConfigurators.Add(static router => TRoutes.Define(router));
        return this;
    }

    public RouteRegistry Map(Action<IRouter> configure)
    {
        routeConfigurators.Add(configure);
        return this;
    }
}
