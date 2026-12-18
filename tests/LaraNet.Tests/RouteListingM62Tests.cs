using System.Net;
using System.Net.Sockets;
using LaraNet.Core.Auth;
using LaraNet.Core.DependencyInjection;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Maintenance;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using IMiddleware = LaraNet.Core.Http.IMiddleware;

namespace LaraNet.Tests;

public sealed class M62GlobalMiddleware : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
}

public sealed class M62GroupMiddleware : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
}

/// <summary>Never registered: group middleware is not part of the startup service check, so only the listing shows it.</summary>
public sealed class M62UnregisteredMiddleware : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
}

/// <summary>An explicit singleton that replaces the convention's transient M61DocPolicy.</summary>
[RegisterExplicitly]
public sealed class M62SingletonDocPolicy : IResourcePolicy<M61User, M61Doc>
{
    public PolicyResult Authorize(M61User user, M61Doc doc, string ability) => PolicyResult.Allow();
}

public interface IM62Repo<T>;

public sealed class M62Outer<T>
{
    // Nested in a generic class: its name has no backtick, yet it is an open generic definition.
    public sealed class Repo : IM62Repo<T>;
}

public interface IM62Store<T>;

public sealed class M62Store<T> : IM62Store<T>;

public sealed class M62SelfRepo<T>;

/// <summary>Records what IsListingRoutes said in each phase.</summary>
public sealed class M62RecordingProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public bool? ListingInRegister;
    public bool? ListingInBoot;

    public override void Register(IServiceCollection services) => ListingInRegister = IsListingRoutes;

    public override void Boot(IServiceProvider app) => ListingInBoot = IsListingRoutes;
}

/// <summary>
/// What the generator emits for M61DocsController.Update in an app whose binder is marked [RegisterExplicitly] and whose
/// policy has two implementations (LN012): candidates on the class, the services on the dispatcher.
/// </summary>
[ConventionCandidate(typeof(IRouteModelBinder<M61Doc, int>), "M61DocBinder", "RegisterExplicitly")]
[ConventionCandidate(typeof(IResourcePolicy<M61User, M61Doc>), "DocPolicyA", "Ambiguous")]
[ConventionCandidate(typeof(IResourcePolicy<M61User, M61Doc>), "DocPolicyB", "Ambiguous")]
public static class M62CandidateDispatchers
{
    [RouteAction(typeof(M61DocsController), "Update", typeof(M61Authenticate))]
    [RouteParameter(0, "doc", typeof(M61Doc), "route model", RouteKey = "doc", Service = typeof(IRouteModelBinder<M61Doc, int>))]
    [RoutePolicy(0, "update", "doc", typeof(IResourcePolicy<M61User, M61Doc>))]
    [RouteValueBinding("doc", "M61DocsController.Update", "/docs/{doc:int}")]
    [RequiresService(typeof(IRouteModelBinder<M61Doc, int>), "doc", "M61DocsController.Update")]
    [RequiresService(typeof(IResourcePolicy<M61User, M61Doc>), "[Can] doc", "M61DocsController.Update")]
    [RequiresService(typeof(M61DocsController), "(controller)", "M61DocsController.Update")]
    [RequiresService(typeof(M61Authenticate), "(middleware)", "M61DocsController.Update")]
    public static ValueTask<Response> Update(IServiceProvider services, Request request) => ValueTask.FromResult(Response.Text("never"));
}

// The route listing (Application.DescribeRoutes, --routes) reuses the M6.1 document API: M61DocsController.Update has
// [Middleware<M61Authenticate>], [Can<M61User>("update", nameof(doc))], a convention binder and an IFormRequest body.
public sealed class RouteListingM62Tests
{
    private static Application BuildGroupedApp(Action<IServiceCollection>? configure = null) => Application.Configure()
        .WithMiddleware(m => m.Use<M62GlobalMiddleware>())
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<M61Docs>();
            s.AddScoped<M62GroupMiddleware>();
            configure?.Invoke(s);
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Prefix("api").Middleware<M62GroupMiddleware>().Group(api =>
            {
                api.Put("docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update);
                api.Get("me", GeneratedDispatchers.M61DocsController_Me);
            });
            router.Middleware<M62GroupMiddleware>().Group(g => g.Get("/ping", static (_, _) => ValueTask.FromResult(Response.Text("pong"))));
        }))
        .Build();

    private static RouteDescription Route(IEnumerable<RouteDescription> routes, string method, string template)
        => Assert.Single(routes, r => r.Method == method && r.Template == template);

    [Fact]
    public void AttributeRouteListsUserPolicyBinderBodyAndServices()
    {
        // MapRoutes maps every attribute route in this assembly; describe them without Build's service check.
        var router = new RadixRouter();
        GeneratedRouteRegistry.MapRoutes(router);
        var services = new ServiceCollection();
        GeneratedRouteRegistry.RegisterControllers(services);
        services.AddSingleton<M61Docs>();
        var routes = RouteListing.Describe(router.Endpoints, services.ToList());

        var update = Route(routes, "PUT", "/m61/docs/{doc:int}");
        Assert.True(update.IsGenerated);
        Assert.Equal("M61DocsController.Update", update.Handler);
        Assert.Equal(RouteUserRequirement.Required, update.User);

        var attribute = Assert.Single(update.Middleware);
        Assert.Equal((RouteMiddlewareStage.Attribute, typeof(M61Authenticate)), (attribute.Stage, attribute.Type));
        Assert.Equal(ServiceLifetime.Scoped, attribute.Registration!.Lifetime);

        var policy = Assert.Single(update.Policies);
        Assert.Equal(("update", "doc"), (policy.Ability, policy.Resource));
        Assert.Equal(typeof(IResourcePolicy<M61User, M61Doc>), policy.Policy.ServiceType);
        Assert.Equal(typeof(M61DocPolicy), policy.Policy.ImplementationType);
        Assert.Equal(ServiceLifetime.Transient, policy.Policy.Lifetime);

        Assert.Equal(["form", "doc", "docs"], update.Parameters.Select(static p => p.Name));
        var body = update.Body!;
        Assert.Equal((typeof(M61Form), true), (body.Type, body.IsFormRequest));
        var binder = Assert.Single(update.RouteModels);
        Assert.Equal(("doc", typeof(M61Doc)), (binder.RouteKey, binder.Type));
        Assert.Equal(typeof(IRouteModelBinder<M61Doc, int>), binder.Service!.ServiceType);
        Assert.Equal((typeof(M61DocBinder), ServiceLifetime.Transient), (binder.Service.ImplementationType, binder.Service.Lifetime));
        var store = update.Parameters[2];
        Assert.Equal(("service", ServiceLifetime.Singleton, typeof(M61Docs)), (store.Source, store.Service!.Lifetime, store.Service.ImplementationType));
        Assert.Equal((typeof(M61DocsController), ServiceLifetime.Scoped), (update.Controller!.ImplementationType, update.Controller.Lifetime));

        var storeRoute = Route(routes, "POST", "/m61/docs");
        Assert.Equal(RouteUserRequirement.Required, storeRoute.User);
        var user = Assert.Single(storeRoute.Parameters, static p => p.Source == "current user");
        Assert.Equal((typeof(M61User), false), (user.Type, user.IsNullable));
        Assert.Equal(RouteUserRequirement.Optional, Route(routes, "GET", "/m61/me").User);

        var text = RouteListing.Format([update]);
        Assert.Contains("PUT /m61/docs/{doc:int}  ->  M61DocsController.Update", text);
        Assert.Contains("  middleware  M61Authenticate  attribute  scoped", text);
        Assert.Contains("  user        required: M61User (401 if no middleware called SetUser)", text);
        // A 403 traces to the class: the ability, the resource, the policy interface and what serves it.
        Assert.Contains("  can         \"update\" on doc (M61Doc)  IResourcePolicy<M61User, M61Doc>  -> transient M61DocPolicy", text);
        Assert.Contains("form  body, IFormRequest  M61Form", text);
        Assert.Contains("doc   route model {doc}   M61Doc   via IRouteModelBinder<M61Doc, int>  -> transient M61DocBinder", text);
        Assert.Contains("docs  service             M61Docs  singleton", text);
        Assert.Contains("  controller  M61DocsController  scoped", text);
    }

    [Fact]
    public void ExplicitGroupedRouteListsMiddlewareInTheOrderItRuns()
    {
        using var app = BuildGroupedApp();
        var routes = app.DescribeRoutes();

        var update = Route(routes, "PUT", "/api/docs/{doc:int}");
        Assert.Equal("M61DocsController.Update", update.Handler);
        Assert.Equal(
            // M22: maintenance mode is on by default. M25: Laravel's default global stack around it, then the application's.
            [(RouteMiddlewareStage.Global, typeof(LaraNet.Core.Http.Middleware.ValidatePathEncoding)), (RouteMiddlewareStage.Global, typeof(LaraNet.Core.Http.Middleware.TrustProxies)), (RouteMiddlewareStage.Global, typeof(LaraNet.Core.Http.Middleware.HandleCors)),
             (RouteMiddlewareStage.Global, typeof(PreventRequestsDuringMaintenance)), (RouteMiddlewareStage.Global, typeof(LaraNet.Core.Http.Middleware.ValidatePostSize)),
             (RouteMiddlewareStage.Global, typeof(LaraNet.Core.Http.Middleware.TrimStrings)), (RouteMiddlewareStage.Global, typeof(LaraNet.Core.Http.Middleware.ConvertEmptyStringsToNull)),
             (RouteMiddlewareStage.Global, typeof(M62GlobalMiddleware)), (RouteMiddlewareStage.Route, typeof(M62GroupMiddleware)), (RouteMiddlewareStage.Attribute, typeof(M61Authenticate))],
            update.Middleware.Select(static m => (m.Stage, m.Type)));
        Assert.Single(update.Policies);

        // A hand-written handler: method, template and middleware only.
        var ping = Route(routes, "GET", "/ping");
        Assert.False(ping.IsGenerated);
        Assert.Equal(RouteUserRequirement.Unknown, ping.User);
        Assert.Empty(ping.Parameters);
        Assert.Equal("lambda in RouteListingM62Tests.BuildGroupedApp", ping.Handler);

        var output = new StringWriter();
        app.WriteRoutes(output);
        var text = output.ToString();
        Assert.StartsWith("3 routes.", text);
        Assert.Contains(
            """
            PUT /api/docs/{doc:int}  ->  M61DocsController.Update
              middleware  ValidatePathEncoding              global     framework
                          TrustProxies                      global     framework
                          HandleCors                        global     framework
                          PreventRequestsDuringMaintenance  global     singleton
                          ValidatePostSize                  global     framework
                          TrimStrings                       global     framework
                          ConvertEmptyStringsToNull         global     framework
                          M62GlobalMiddleware               global     scoped
                          M62GroupMiddleware                route      scoped
                          M61Authenticate                   attribute  scoped
            """.ReplaceLineEndings(), text);
        Assert.Contains("GET /ping  ->  lambda in RouteListingM62Tests", text);
        Assert.Contains("(not generated)", text);
        Assert.Contains("  (hand-written handler: user, [Can] checks, parameters and services are unknown)", text);
    }

    [Fact]
    public void PolicyShowsTheConventionOrTheExplicitRegistration()
    {
        using var byConvention = BuildGroupedApp();
        var convention = Assert.Single(Route(byConvention.DescribeRoutes(), "PUT", "/api/docs/{doc:int}").Policies).Policy;
        Assert.Equal((typeof(M61DocPolicy), ServiceLifetime.Transient, 0), (convention.ImplementationType, convention.Lifetime, convention.OverriddenRegistrations));

        // Registered after RegisterControllers: the container resolves the last registration, a singleton.
        using var explicitly = BuildGroupedApp(s => s.AddPolicy<M61User, M61Doc, M62SingletonDocPolicy>());
        var replaced = Assert.Single(Route(explicitly.DescribeRoutes(), "PUT", "/api/docs/{doc:int}").Policies).Policy;
        Assert.Equal((typeof(M62SingletonDocPolicy), ServiceLifetime.Singleton, 1), (replaced.ImplementationType, replaced.Lifetime, replaced.OverriddenRegistrations));
        var output = new StringWriter();
        explicitly.WriteRoutes(output);
        Assert.Contains("IResourcePolicy<M61User, M61Doc>  -> singleton M62SingletonDocPolicy (replaces 1 earlier registration)", output.ToString());

        // Registered before RegisterControllers: TryAdd keeps it and adds nothing.
        using var before = Application.Configure()
            .WithServices(s =>
            {
                s.AddPolicy<M61User, M61Doc, M62SingletonDocPolicy>();
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddSingleton<M61Docs>();
            })
            .WithRoutes(r => r.Map(router => router.Put("/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update)))
            .Build();
        var kept = Assert.Single(Assert.Single(before.DescribeRoutes()).Policies).Policy;
        Assert.Equal((typeof(M62SingletonDocPolicy), ServiceLifetime.Singleton, 0), (kept.ImplementationType, kept.Lifetime, kept.OverriddenRegistrations));
    }

    // What the generator emits on a dispatcher that needs a user and has no [Middleware<T>] of its own.
    [RequiresAuthenticatedUser("M62Controller.Unguarded")]
    private static ValueTask<Response> UnguardedDispatcher(IServiceProvider services, Request request)
        => ValueTask.FromResult(Response.Text("never"));

    // Four startup validation errors: an explicit template that cannot bind {doc}, a missing binder and policy,
    // unregistered group middleware and a route that needs a user but runs no middleware.
    private static ApplicationBuilder BrokenApp() => Application.Configure()
        .WithServices(s =>
        {
            s.AddScoped<M61DocsController>();
            s.AddScoped<M61Authenticate>();
            s.AddSingleton<M61Docs>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Put("/bad/{id:int}", GeneratedDispatchers.M61DocsController_Update);
            router.Put("/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update);
            router.Middleware<M62UnregisteredMiddleware>().Group(g => g.Get("/ping", static (_, _) => ValueTask.FromResult(Response.Text("pong"))));
            router.Post("/unguarded", UnguardedDispatcher);
        }));

    [Fact]
    public async Task RoutesFlagListsAnApplicationThatFailsValidation()
    {
        // Build() without args throws as before (tests, embedders); Build(args) keeps the errors for the command line.
        Assert.Throws<InvalidOperationException>(() => BrokenApp().Build());

        await using var app = BrokenApp().Build(["--routes"]);
        Assert.Equal(4, app.ValidationErrors.Count);
        Assert.Contains("Route 'PUT /bad/{id:int}' cannot bind 'doc'", app.ValidationErrors[0]);
        Assert.StartsWith("Some routes resolve services that are not registered", app.ValidationErrors[1]);
        Assert.StartsWith("Some middleware is not registered", app.ValidationErrors[2]);
        Assert.StartsWith("Some routes need an authenticated user", app.ValidationErrors[3]);

        // The mismatched route is still mapped, so the listing shows it, with NOT REGISTERED rows where they apply.
        var routes = app.DescribeRoutes();
        Assert.Equal(["/bad/{id:int}", "/docs/{doc:int}", "/ping", "/unguarded"], routes.Select(static r => r.Template));
        var update = Route(routes, "PUT", "/docs/{doc:int}");
        Assert.False(update.Policies[0].Policy.IsRegistered);
        Assert.False(update.RouteModels.Single().Service!.IsRegistered);
        Assert.True(update.Controller!.IsRegistered);
        Assert.False(Route(routes, "GET", "/ping").Middleware.Single(static m => m.Stage != RouteMiddlewareStage.Global).Registration!.IsRegistered);

        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(1, app.WriteRoutes(output, errors));
        Assert.Contains("IResourcePolicy<M61User, M61Doc>  NOT REGISTERED", output.ToString());
        Assert.Contains("via IRouteModelBinder<M61Doc, int>  NOT REGISTERED", output.ToString());
        Assert.Contains("M62UnregisteredMiddleware         route   NOT REGISTERED", output.ToString());
        Assert.StartsWith(Environment.NewLine + "4 startup checks failed, so the application cannot start:", errors.ToString());
        foreach (var error in app.ValidationErrors)
            Assert.Contains(error, errors.ToString());

        // The kept errors never serve requests.
        Assert.Throws<InvalidOperationException>(() => { _ = app.RunAsync(5080); });

        // RunAsync(args) sets the process exit code to 1. Restore it so the test run is not reported as failed.
        try
        {
            await app.RunAsync(["--routes"]);
            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = 0;
        }

        using var valid = BuildGroupedApp();
        Assert.Empty(valid.ValidationErrors);
        Assert.Equal(0, valid.WriteRoutes(new StringWriter()));
    }

    [Fact]
    public async Task UnregisteredGroupOrGlobalMiddlewareFailsAtStartup()
    {
        // Before M6.2 this built, and every request through the group failed in GetRequiredService: a logged 500.
        // app.Kernel refuses an invalid application, so build a kernel over its router to show the old behaviour.
        await using var deferred = BrokenApp().Build(["--routes"]);
        var kernel = new HttpKernel(deferred.Services, deferred.Router);
        var response = await kernel.HandleAsync(Request.Create("GET", "/ping"), CancellationToken.None);
        Assert.Equal(500, response.StatusCode);

        var group = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithRoutes(r => r.Map(router =>
            {
                router.Middleware<M62UnregisteredMiddleware>().Group(g =>
                {
                    g.Get("/a", static (_, _) => ValueTask.FromResult(Response.Text("a")));
                    g.Put("/b", static (_, _) => ValueTask.FromResult(Response.Text("b")));
                });
            }))
            .Build());
        Assert.Equal(
            "Some middleware is not registered, so every request through it would fail with 500:" + Environment.NewLine +
            "  M62UnregisteredMiddleware (route middleware) on GET /a, PUT /b: router.Middleware<M62UnregisteredMiddleware>() does not register it. " +
            "Call services.AddScoped<M62UnregisteredMiddleware>(), or services.AddSingleton<M62UnregisteredMiddleware>() when it keeps no per-request state, in a provider or WithServices.",
            group.Message);

        // Use<T> registers the type; removing the registration afterwards is caught too.
        var global = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithMiddleware(m => m.Use<M62UnregisteredMiddleware>())
            .WithServices(s => s.RemoveAll<M62UnregisteredMiddleware>())
            .WithRoutes(r => r.Map(router => router.Get("/a", static (_, _) => ValueTask.FromResult(Response.Text("a")))))
            .Build());
        Assert.Contains("  M62UnregisteredMiddleware (global middleware): register it with WithMiddleware(m => m.Use<M62UnregisteredMiddleware>())", global.Message);

        // Registered middleware passes, and a hand-written factory is not checked: its type is unknown.
        using var registered = Application.Configure()
            .WithServices(s => s.AddSingleton<M62UnregisteredMiddleware>())
            .WithRoutes(r => r.Map(router => router.Middleware<M62UnregisteredMiddleware>().Group(g => g.Get("/a", static (_, _) => ValueTask.FromResult(Response.Text("a"))))))
            .Build();
        using var factory = Application.Configure()
            .WithRoutes(r => r.Map(router => router.Get("/a", static (_, _) => ValueTask.FromResult(Response.Text("a")), static _ => new M62UnregisteredMiddleware())))
            .Build();
        Assert.Null(Assert.Single(Assert.Single(factory.DescribeRoutes()).Middleware, static m => m.Stage != RouteMiddlewareStage.Global).Type);
        Assert.Contains("custom factory", RouteListing.Format(factory.DescribeRoutes()));
    }

    [Fact]
    public async Task RoutesFlagPrintsAndReturnsWithoutBindingThePort()
    {
        Assert.True(Application.IsRouteListingRequested(["--port", "5080", "--routes"]));
        Assert.False(Application.IsRouteListingRequested(["--port", "5080"]));

        // Hold the port: starting the server would fail to bind it, or keep running until cancelled.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var app = BuildGroupedApp();

        var run = app.RunAsync(["--routes", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(run, finished);
        await run;
    }

    // Listing metadata as the generator emits it, for services registered as open generics.
    [RouteAction(typeof(M61DocsController), "Repos")]
    [RouteParameter(0, "nested", typeof(IM62Repo<int>), "service", Service = typeof(IM62Repo<int>))]
    [RouteParameter(1, "store", typeof(IM62Store<string>), "service", Service = typeof(IM62Store<string>))]
    [RouteParameter(2, "self", typeof(M62SelfRepo<int>), "service", Service = typeof(M62SelfRepo<int>))]
    [RouteParameter(3, "closedNested", typeof(M62Outer<long>.Repo), "service", Service = typeof(M62Outer<long>.Repo))]
    private static ValueTask<Response> ReposDispatcher(IServiceProvider services, Request request)
        => ValueTask.FromResult(Response.Text("never"));

    [Fact]
    public void OpenGenericRegistrationsAreNamedAsTheContainerClosesThem()
    {
        var router = new RadixRouter();
        router.Get("/repos", ReposDispatcher);
        var services = new ServiceCollection();
        services.AddScoped<M61DocsController>();
        services.AddScoped(typeof(IM62Repo<>), typeof(M62Outer<>.Repo));   // review #4: crashed the listing
        services.AddScoped(typeof(IM62Store<>), typeof(M62Store<>));
        services.AddScoped(typeof(M62SelfRepo<>));                          // review #14: listed as served by another class
        services.AddSingleton<M62Outer<long>.Repo>();

        var route = Assert.Single(RouteListing.Describe(router.Endpoints, services.ToList()));
        var self = route.Parameters[2].Service!;
        Assert.Equal((typeof(M62SelfRepo<int>), ServiceLifetime.Scoped), (self.ImplementationType, self.Lifetime));

        var text = RouteListing.Format([route]);
        Assert.Contains("nested        service  IM62Repo<int>        -> scoped M62Outer<int>.Repo", text);
        Assert.Contains("store         service  IM62Store<string>    -> scoped M62Store<string>", text);
        Assert.Contains("self          service  M62SelfRepo<int>     scoped", text);
        Assert.Contains("closedNested  service  M62Outer<long>.Repo  singleton", text);
    }

    [Fact]
    public void ProvidersSeeWhetherRoutesAreBeingListed()
    {
        // Register and Boot both run under --routes; IsListingRoutes lets Boot skip work the listing does not need.
        foreach (var (args, expected) in new (string[]? Args, bool Expected)[] { (null, false), (["--port", "5080"], false), (["--routes"], true) })
        {
            var provider = new M62RecordingProvider();
            var builder = Application.Configure().WithProviders(p => p.Add(provider));
            using var app = args is null ? builder.Build() : builder.Build(args);
            Assert.Equal((expected, expected), (provider.ListingInRegister, provider.ListingInBoot));
        }
    }

    [Fact]
    public async Task CommandLineBuildPrintsStartupErrorsAndExitsWithoutAStackTrace()
    {
        // Round 4: a failed startup check ended in "Unhandled exception", framework frames and a core dump.
        await using var app = BrokenApp().Build(["--port", "5080"]);
        Assert.Equal(4, app.ValidationErrors.Count);

        var errors = new StringWriter();
        Assert.Equal(1, app.WriteValidationErrors(errors));
        var text = errors.ToString();
        Assert.StartsWith("4 startup checks failed, so the application cannot start:" + Environment.NewLine + Environment.NewLine, text);
        foreach (var error in app.ValidationErrors)
            Assert.Contains(error, text);
        Assert.DoesNotContain("   at ", text);
        Assert.DoesNotContain("Exception", text);

        // Nothing can serve requests: the kernel and RunAsync(port) refuse, with the same messages.
        var kernel = Assert.Throws<InvalidOperationException>(() => app.Kernel);
        Assert.Equal(text.TrimEnd(), kernel.Message.ReplaceLineEndings().TrimEnd());
        Assert.Throws<InvalidOperationException>(() => { _ = app.RunAsync(5080); });

        // RunAsync(args) prints and returns with exit code 1 without binding its port.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var run = app.RunAsync(["--port", port]);
            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
            await run;
            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = 0;
        }

        // The kept message is the one Build() throws.
        var single = Application.Configure()
            .WithServices(s => s.AddScoped<M61DocsController>().AddScoped<M61Authenticate>().AddSingleton<M61Docs>()
                .AddPolicy<M61User, M61Doc, M62SingletonDocPolicy>())
            .WithRoutes(r => r.Map(router => router.Put("/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update)));
        var thrown = Assert.Throws<InvalidOperationException>(() => single.Build());
        using var kept = single.Build([]);
        Assert.Equal(thrown.Message, Assert.Single(kept.ValidationErrors));

        // Round 4: one spelling, the C# keyword, as in --routes and the README.
        Assert.Contains("IRouteModelBinder<M61Doc, int> is not registered. Call services.AddRouteModelBinder<M61Doc, int, YourBinder>()", thrown.Message);
        Assert.DoesNotContain("Int32", thrown.Message);
    }

    [Fact]
    public void StartupErrorNamesTheBinderOrPolicyTheConventionSkipped()
    {
        var builder = Application.Configure()
            .WithServices(s => s.AddScoped<M61DocsController>().AddScoped<M61Authenticate>().AddSingleton<M61Docs>())
            .WithRoutes(r => r.Map(router => router.Put("/docs/{doc:int}", M62CandidateDispatchers.Update)));
        var message = Assert.Throws<InvalidOperationException>(() => builder.Build()).Message;

        Assert.Contains(
            "parameter 'doc' needs a route model binder: IRouteModelBinder<M61Doc, int> is not registered. " +
            "M61DocBinder implements it but is marked [RegisterExplicitly], so RegisterControllers skips it. " +
            "Register it with services.AddRouteModelBinder<M61Doc, int, M61DocBinder>(), or remove [RegisterExplicitly] from M61DocBinder.",
            message);
        Assert.Contains(
            "[Can<M61User>] on 'doc' needs a policy: IResourcePolicy<M61User, M61Doc> is not registered. " +
            "DocPolicyA and DocPolicyB both implement it, so RegisterControllers registers none of them (warning LN012). " +
            "Register the one to use, for example services.AddPolicy<M61User, M61Doc, DocPolicyA>(), and mark the others [RegisterExplicitly].",
            message);
        Assert.DoesNotContain("add a class that implements it", message);

        using var app = builder.Build(["--routes"]);
        var listing = RouteListing.Format(app.DescribeRoutes());
        Assert.Contains("NOT REGISTERED (M61DocBinder implements it but is marked [RegisterExplicitly], so RegisterControllers skips it)", listing);
        Assert.Contains("NOT REGISTERED (DocPolicyA and DocPolicyB both implement it, so RegisterControllers registers none of them (warning LN012))", listing);
    }

    [Fact]
    public void GeneratorEmitsTheClassesTheConventionSkipped()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class Note { }
            [LaraNet.Core.DependencyInjection.RegisterExplicitly]
            public sealed class NoteBinder : IRouteModelBinder<Note, int>
            {
                public ValueTask<Note?> BindAsync(int key, CancellationToken ct = default) => new((Note?)null);
            }
            public sealed class PolicyA : IResourcePolicy<User, Note> { public PolicyResult Authorize(User u, Note n, string a) => PolicyResult.Allow(); }
            public sealed class PolicyB : IResourcePolicy<User, Note> { public PolicyResult Authorize(User u, Note n, string a) => PolicyResult.Allow(); }
            public sealed class Hidden : IRouteModelBinder<User, int>
            {
                private Hidden() { }
                public ValueTask<User?> BindAsync(int key, CancellationToken ct = default) => new((User?)null);
            }
            public sealed class Registered { public sealed class Binder : IRouteModelBinder<Note, string> { public ValueTask<Note?> BindAsync(string key, CancellationToken ct = default) => new((Note?)null); } }
            public sealed class NotesController
            {
                [Put("/notes/{note:int}")]
                [Middleware<Auth>]
                [Can<User>("update", nameof(note))]
                public Response Update(Note note) => Response.Text("ok");

                [Get("/users/{user:int}")]
                public Response Show(User user) => Response.Text("ok");

                [Get("/notes/{slug}")]
                public Response BySlug(Note slug) => Response.Text("ok");
            }
            public sealed class Auth : IMiddleware { public ValueTask<Response> HandleAsync(Request r, NextMiddleware n) => n(r); }
            """);

        Assert.DoesNotContain(diagnostics, static d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("[global::LaraNet.Core.Routing.ConventionCandidate(typeof(global::LaraNet.Core.Routing.IRouteModelBinder<global::Note, int>), \"NoteBinder\", \"RegisterExplicitly\")]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.ConventionCandidate(typeof(global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Note>), \"PolicyA\", \"Ambiguous\")]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.ConventionCandidate(typeof(global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Note>), \"PolicyB\", \"Ambiguous\")]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.ConventionCandidate(typeof(global::LaraNet.Core.Routing.IRouteModelBinder<global::User, int>), \"Hidden\", \"NoPublicConstructor\")]", source);
        // A service the convention registers has no candidates.
        Assert.DoesNotContain("Registered.Binder\"", source);
        Assert.Contains("internal static class GeneratedDispatchers", source[source.IndexOf("ConventionCandidate", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void GeneratorEmitsListingMetadataOnTheDispatcher()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class Note { public int Id { get; set; } }
            public sealed class Form { public string? Text { get; set; } }
            public sealed class Notes { }
            public sealed class Trace : IMiddleware
            {
                public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
            }
            public sealed class NoteBinder : IRouteModelBinder<Note, int>
            {
                public ValueTask<Note?> BindAsync(int key, CancellationToken ct = default) => new((Note?)null);
            }
            public sealed class NotePolicy : IResourcePolicy<User, Note>
            {
                public PolicyResult Authorize(User user, Note note, string ability) => PolicyResult.Allow();
            }
            [Middleware<Trace>]
            public sealed class NotesController
            {
                [Put("/notes/{note:int}")]
                [Can<User>("update", nameof(note))]
                public Response Update([FromBody] Form form, Note note, Notes notes, [CurrentUser] User? user) => Response.Text("ok");
            }
            """);

        Assert.DoesNotContain(diagnostics, static d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteAction(typeof(global::NotesController), \"Update\", typeof(global::Trace))]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteParameter(0, \"form\", typeof(global::Form), \"body\")]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteParameter(1, \"note\", typeof(global::Note), \"route model\", RouteKey = \"note\", Service = typeof(global::LaraNet.Core.Routing.IRouteModelBinder<global::Note, int>))]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteParameter(2, \"notes\", typeof(global::Notes), \"service\", Service = typeof(global::Notes))]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteParameter(3, \"user\", typeof(global::User), \"current user\", IsNullable = true)]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.RoutePolicy(0, \"update\", \"note\", typeof(global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Note>))]", source);
    }

    private const string Prelude = """
        using System.Threading;
        using System.Threading.Tasks;
        using LaraNet.Core.Auth;
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;
        public sealed class User { }

        """;

    private static (System.Collections.Immutable.ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M62Listing",
            [CSharpSyntaxTree.ParseText(Prelude + code, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var source = string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        // The generated code, metadata attributes included, must compile.
        var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        return (diagnostics, source);
    }
}
