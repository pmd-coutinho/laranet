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
public sealed partial class Application : IAsyncDisposable, IDisposable
{
    public IServiceProvider Services { get; }
    public IRouter Router { get; }
    /// <summary>
    /// The request pipeline. Throws <see cref="InvalidOperationException"/> when the application failed its startup
    /// checks (<see cref="ValidationErrors"/> is not empty), so an invalid application can never handle a request.
    /// </summary>
    public IHttpKernel Kernel => _validationErrors.Count == 0 ? _kernel : throw StartupChecksFailed();

    private readonly IHttpKernel _kernel;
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
        _kernel = kernel;
        Config = config;
        _registrations = registrations;
        _globalMiddleware = globalMiddleware;
        _validationErrors = validationErrors;
    }

    /// <summary>
    /// The startup validation errors that <see cref="ApplicationBuilder.Build(string[])"/> kept instead of throwing, so
    /// <c>RunAsync(args)</c> can print them and exit with code 1. Always empty for an application built with <c>Build()</c>,
    /// which throws instead. While it is not empty, <see cref="Kernel"/> and <c>RunAsync(port)</c> throw; <see cref="Services"/>
    /// and <see cref="Router"/> stay usable.
    /// </summary>
    public IReadOnlyList<string> ValidationErrors => _validationErrors;

    private InvalidOperationException StartupChecksFailed()
        => new(Header() + System.Environment.NewLine + System.Environment.NewLine + string.Join(System.Environment.NewLine + System.Environment.NewLine, _validationErrors));

    private string Header() => _validationErrors.Count == 1
        ? "1 startup check failed, so the application cannot start:"
        : $"{_validationErrors.Count} startup checks failed, so the application cannot start:";

    public static ApplicationBuilder Configure() => new();

    /// <summary>Starts Kestrel and the workers. Throws when <see cref="ValidationErrors"/> is not empty.</summary>
    public Task RunAsync(int port = 8080, CancellationToken ct = default)
        => RunAsync(port, options: null, ct);

    /// <summary>Starts Kestrel and the workers with custom <see cref="ServerOptions"/>. Throws when <see cref="ValidationErrors"/> is not empty.</summary>
    public Task RunAsync(int port, ServerOptions? options, CancellationToken ct = default)
    {
        // M24: the static report helpers use this application's exception handler in the server and its workers.
        Exceptions.ExceptionHandler.Enter(Exceptions.ExceptionHandler.For(Services));
        Configuration.StartupNotices.Report(Services, console: false);
        return ServerBootstrap.RunAsync(Kernel, port, Services.GetServices<IHostedService>(), options, ct);
    }

    /// <summary>
    /// Runs the application as its command line asks, in this order:
    /// <list type="number">
    /// <item><c>--routes</c> (deprecated): prints a notice on standard error, then runs <c>route:list -vv</c>.</item>
    /// <item>A first argument that does not start with <c>-</c> is a console command (<c>migrate</c>, <c>queue:work</c>,
    /// <c>schedule:run</c>; see <see cref="RunConsoleAsync"/>). When the application was built with <c>Build(args)</c> and
    /// failed its startup checks, the command does not run: the errors go to standard error and the exit code is 1,
    /// except for the commands that inspect or repair an application (<c>route:list</c>, which lists the routes and then
    /// the errors, <c>list</c>, <c>help</c>, <c>about</c>, <c>env</c>, <c>key:generate</c>, <c>config:clear</c>,
    /// <c>down</c>, <c>up</c>, the <c>make:*</c> generators and <c>stub:publish</c>).</item>
    /// <item>Otherwise the server: with <see cref="ValidationErrors"/>, they go to standard error, the exit code is 1 and
    /// nothing starts (a configuration error, not a crash with a stack trace); without, Kestrel and the workers start on
    /// the port given as <c>--port 5080</c> or <c>--port=5080</c>, or on <paramref name="defaultPort"/>. An invalid port
    /// throws <see cref="ArgumentException"/>.</item>
    /// </list>
    /// The application was already built, so every provider's <c>Register</c> and <c>Boot</c> has run (see
    /// <see cref="DependencyInjection.ServiceProvider.IsListingRoutes"/> to skip expensive <c>Boot</c> work for a listing).
    /// The process exit code is set from the command's.
    /// </summary>
    public Task RunAsync(string[] args, int defaultPort = 8080, CancellationToken ct = default)
        => RunAsync(args, defaultPort, options: null, ct);

    public Task RunAsync(string[] args, int defaultPort, ServerOptions? options, CancellationToken ct = default)
    {
        if (IsRouteListingRequested(args))
        {
            // Deprecated in M22: the same command as route:list -vv, so the two print the same thing on every path.
            Console.Error.WriteLine("The --routes flag is deprecated; use route:list -vv.");
            return RunConsoleCommandAsync(["route:list", "-vv"], ct);
        }
        // M22: a command line (migrate, route:list, queue:work, schedule:run, ...) runs on the console instead of the
        // server. RunConsoleAsync applies the startup checks, except to the commands that inspect a broken application.
        if (IsConsoleCommand(args))
            return RunConsoleCommandAsync(args, ct);
        if (WriteValidationErrors(Console.Error) != 0)
        {
            System.Environment.ExitCode = 1;
            return Task.CompletedTask;
        }
        return RunAsync(ParsePort(args, defaultPort), options, ct);
    }

    private async Task RunConsoleCommandAsync(string[] args, CancellationToken ct)
    {
        Exceptions.ExceptionHandler.Enter(Exceptions.ExceptionHandler.For(Services));
        System.Environment.ExitCode = await RunConsoleAsync(args, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes <see cref="ValidationErrors"/>, each message as <c>Build()</c> would have thrown it, without a stack trace.
    /// Returns 0 when there are none (and writes nothing), otherwise 1.
    /// </summary>
    public int WriteValidationErrors(TextWriter errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (_validationErrors.Count == 0)
            return 0;
        errors.WriteLine(Header());
        foreach (var error in _validationErrors)
        {
            errors.WriteLine();
            errors.WriteLine(error);
        }
        errors.Flush();
        return 1;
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
        return WriteValidationErrors(errors);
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

public sealed partial class ApplicationBuilder
{
    private readonly List<LaraServiceProvider> _providers = [];
    private readonly List<Action<IServiceCollection>> _serviceConfigurators = [];
    private readonly List<Func<IServiceProvider, IMiddleware>> _globalMiddlewares = [];
    // M25: Laravel's default global stack, its options, prepends, removals, and the aliases, groups and priority.
    private readonly GlobalMiddlewareStack _middlewareStack = new();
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

    /// <summary>
    /// M24: Laravel's <c>-&gt;withExceptions(function (Exceptions $exceptions) { ... })</c>: reporting, rendering,
    /// <c>dontReport</c>, <c>throttle</c>, <c>context</c>, <c>level</c>, <c>map</c> and <c>respond</c> for the
    /// application's exception handler.
    /// </summary>
    public ApplicationBuilder WithExceptions(Action<Exceptions.Exceptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _serviceConfigurators.Add(services => Exceptions.ExceptionHandlingServiceCollectionExtensions.AddExceptionHandling(services, configure));
        return this;
    }

    public ApplicationBuilder WithMiddleware(Action<MiddlewareRegistry> configure)
    {
        var registry = new MiddlewareRegistry(_globalMiddlewares, _serviceConfigurators, _middlewareStack);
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
    /// Builds the application for a command line, like <see cref="Build()"/> except that startup validation errors are
    /// kept in <see cref="Application.ValidationErrors"/> instead of thrown. <c>RunAsync(args)</c> then prints them to
    /// standard error (after the route listing with <c>--routes</c>) and exits with code 1, without a stack trace.
    /// On such an application <see cref="Application.Kernel"/> and <c>RunAsync(port)</c> throw; code you run between
    /// <c>Build(args)</c> and <c>RunAsync(args)</c> still runs, so check <see cref="Application.ValidationErrors"/>
    /// before doing work there. Exceptions from your own providers and route definitions still throw.
    /// Under <c>--routes</c> the container is built and every provider's <c>Register</c> and <c>Boot</c> runs as usual,
    /// with <see cref="DependencyInjection.ServiceProvider.IsListingRoutes"/> set to true so <c>Boot</c> can skip work the
    /// listing does not need (migrations, warm-up, connections).
    /// </summary>
    public Application Build(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var listing = Application.IsRouteListingRequested(args) || (args.Length > 0 && args[0] == "route:list");
        return Build(deferValidation: true, listing, args);
    }

    private Application Build(bool deferValidation, bool listing = false, string[]? args = null)
    {
        var config = _config ?? AppConfig.Load();
        var services = new ServiceCollection();
        var router = new RadixRouter { Catalog = _middlewareStack.Catalog };
        var validationErrors = new List<string>();
        if (deferValidation)
            router.DeferredValidationErrors = validationErrors;

        services.AddSingleton(config);
        services.AddSingleton<IRouter>(router);
        services.AddSingleton(_middlewareStack.Catalog);
        // M22: .env, the configuration repository, the console, the schedule and maintenance mode.
        var console = BootstrapConsole(config, args, services, deferValidation ? validationErrors : null);

        // Phase 1: Register all ServiceProviders and service bindings
        foreach (var provider in _providers)
            provider.IsListingRoutes = listing;
        foreach (var provider in _providers)
            provider.Register(services);

        foreach (var configureServices in _serviceConfigurators)
            configureServices(services);

        _middlewareStack.ConfigureServices(services);
        // M25: config/session.php, when the application has one.
        Web.SessionConfig.Apply(services);
        var serviceProvider = services.BuildServiceProvider();

        // Phase 2: Boot all ServiceProviders (safe to resolve registered services)
        foreach (var provider in _providers)
            provider.Boot(serviceProvider);

        // Register routes
        foreach (var configureRoutes in _routeConfigurators)
            configureRoutes(router);

        router.DeferredValidationErrors = null;
        // The application's own global middleware (prepended and appended): the defaults below are framework instances.
        var globalMiddlewares = _middlewareStack.UserMiddleware(_globalMiddlewares);

        // Fail at startup, not on the first request, when a route needs an unregistered service or middleware.
        Validate(() => RouteBindingValidator.ValidateServices(router.Endpoints, serviceProvider));
        Validate(() => RouteBindingValidator.ValidateMiddleware(router.Endpoints, globalMiddlewares, serviceProvider));
        // M25: can:ability,Namespace\Type names a model class a policy is registered for; an unknown one fails here.
        Validate(() => Auth.GateModelMiddleware.BindAll(router.Endpoints, serviceProvider, globalMiddlewares));
        Validate(() => RouteBindingValidator.ValidateAuthentication(router.Endpoints, hasGlobalMiddleware: globalMiddlewares.Length > 0));
        Validate(() => Web.UrlGenerator.Build(router.Endpoints));
        // M17: no APP_KEY outside local/development/testing fails here, as Laravel's MissingAppKeyException.
        // M22: the same environment as the console (--env, .env, app.env); AppKeyStartup.EnvironmentName without the console.
        Validate(() => Configuration.AppKeyStartup.Validate(serviceProvider,
            serviceProvider.GetService<Configuration.ApplicationEnvironment>()?.Name ?? Configuration.AppKeyStartup.EnvironmentName(config)));
        // M24: the encrypter's key form (base64:), length and cipher, at startup rather than on first use.
        Validate(() => Encryption.EncryptionStartup.Validate(serviceProvider));
        // M24: the exception handler's debug mode, and a warning when APP_DEBUG is on where it is ignored.
        Validate(() => Exceptions.ExceptionHandlerStartup.Validate(serviceProvider));

        // M25: Laravel's global stack around the application's: ValidatePathEncoding, TrustProxies, TrustHosts (when enabled), HandleCors,
        // the maintenance check, ValidatePostSize, TrimStrings, ConvertEmptyStringsToNull. None of them counts as
        // authentication middleware above.
        Validate(() => globalMiddlewares = _middlewareStack.Compose(serviceProvider, console.Maintenance, _globalMiddlewares));
        console.Errors.Errors = validationErrors;

        var kernel = new HttpKernel(serviceProvider, router, globalMiddlewares);
        var application = new Application(serviceProvider, router, kernel, config, services.ToArray(), globalMiddlewares, validationErrors);
        console.Errors.Describe = application.DescribeRoutes;
        console.Errors.WriteErrors = errors => application.WriteValidationErrors(errors);
        return application;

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

public sealed partial class MiddlewareRegistry(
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
