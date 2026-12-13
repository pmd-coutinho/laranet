using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using LaraServiceProvider = LaraNet.Core.DependencyInjection.ServiceProvider;

namespace LaraNet.Tests;

public sealed class MiddlewareAndKernelTests
{
    [Fact]
    public async Task MiddlewareCanBeUnitTestedInIsolationWithoutHttpContext()
    {
        var middleware = new HeaderTagMiddleware("X-Test", "passed");
        var req = Request.Create("GET", "/isolated");

        var res = await middleware.HandleAsync(req, static _ => ValueTask.FromResult(Response.Text("inner")));

        Assert.Equal(200, res.StatusCode);
        Assert.Equal("inner", res.TextBody);
        Assert.Equal("passed", res.GetHeader("X-Test"));
    }

    [Fact]
    public async Task KernelExecutesGlobalAndRouteMiddlewareInOrderWithPerRequestScope()
    {
        var events = new List<string>();
        var seenScopeIds = new HashSet<Guid>();

        var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton(events);
                s.AddScoped<ScopedTracker>();
                s.AddScoped<OrderMiddleware1>();
                s.AddScoped<OrderMiddleware2>();
            })
            .WithMiddleware(mw => mw.Use<GlobalOrderMiddleware>())
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Middleware<OrderMiddleware1>()
                 .Middleware<OrderMiddleware2>()
                 .Group(g =>
                 {
                     g.Get("/scoped", (sp, req) =>
                     {
                         var tracker = sp.GetRequiredService<ScopedTracker>();
                         seenScopeIds.Add(tracker.Id);
                         events.Add("handler");
                         return ValueTask.FromResult(Response.Text(tracker.Id.ToString()));
                     });
                 });
            }))
            .Build();

        var res1 = await app.Kernel.HandleAsync(Request.Create("GET", "/scoped"), CancellationToken.None);
        var res2 = await app.Kernel.HandleAsync(Request.Create("GET", "/scoped"), CancellationToken.None);

        Assert.Equal(200, res1.StatusCode);
        Assert.Equal(200, res2.StatusCode);
        Assert.Equal(2, seenScopeIds.Count); // Each request got its own isolated DI scope
        Assert.Equal("global", res1.GetHeader("X-Global"));
        Assert.Equal("m1", res1.GetHeader("X-M1"));
        Assert.Equal("m2", res1.GetHeader("X-M2"));

        Assert.Equal(
            ["global:before", "m1:before", "m2:before", "handler", "m2:after", "m1:after", "global:after"],
            events.Take(7).ToArray());
    }

    [Fact]
    public async Task SharedPipelineKeepsOverlappingRequestsAndTheirScopesSeparate()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddScoped<ScopedTracker>();
                s.AddSingleton<ScopeMiddleware>();
            })
            .WithRoutes(routes => routes.Map(r => r.Middleware<ScopeMiddleware>().Group(g =>
                g.Get("/overlap", async (services, _) =>
                {
                    await release.Task;
                    return Response.Text(services.GetRequiredService<ScopedTracker>().Id.ToString());
                }))))
            .Build();

        var first = app.Kernel.HandleAsync(Request.Create("GET", "/overlap"), default);
        var second = app.Kernel.HandleAsync(Request.Create("GET", "/overlap"), default);
        release.SetResult();
        var a = await first;
        var b = await second;

        Assert.NotEqual(a.TextBody, b.TextBody);
        Assert.Equal(a.TextBody, a.GetHeader("X-Scope"));
        Assert.Equal(b.TextBody, b.GetHeader("X-Scope"));
    }

    private sealed class ScopeMiddleware : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            var id = request.Services.GetRequiredService<ScopedTracker>().Id;
            var response = await next(request);
            return response.WithHeader("X-Scope", id.ToString());
        }
    }

    [Fact]
    public async Task KernelCatchesUnhandledExceptionsAndReturns500()
    {
        var app = Application.Configure()
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/boom", static (_, _) => throw new InvalidOperationException("kaboom"));
            }))
            .Build();

        var res = await app.Kernel.HandleAsync(Request.Create("GET", "/boom"), CancellationToken.None);
        Assert.Equal(500, res.StatusCode);
    }

    [Fact]
    public void TwoPhaseServiceProviderRunsRegisterBeforeBoot()
    {
        var phases = new List<string>();
        var provider = new TrackingProvider(phases);

        var app = Application.Configure()
            .WithProviders(p => p.Add(provider))
            .Build();

        Assert.Equal(["register", "boot:resolved"], phases);
        Assert.NotNull(app.Services.GetService<ScopedTracker>());
    }

    private sealed class ScopedTracker
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed class HeaderTagMiddleware(string key, string value) : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            var res = await next(request);
            return res.WithHeader(key, value);
        }
    }

    private sealed class GlobalOrderMiddleware(List<string> events) : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            events.Add("global:before");
            var res = await next(request);
            events.Add("global:after");
            return res.WithHeader("X-Global", "global");
        }
    }

    private sealed class OrderMiddleware1(List<string> events) : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            events.Add("m1:before");
            var res = await next(request);
            events.Add("m1:after");
            return res.WithHeader("X-M1", "m1");
        }
    }

    private sealed class OrderMiddleware2(List<string> events) : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            events.Add("m2:before");
            var res = await next(request);
            events.Add("m2:after");
            return res.WithHeader("X-M2", "m2");
        }
    }

    private sealed class TrackingProvider(List<string> phases) : LaraServiceProvider
    {
        public override void Register(IServiceCollection services)
        {
            phases.Add("register");
            services.AddSingleton<ScopedTracker>();
        }

        public override void Boot(IServiceProvider app)
        {
            var resolved = app.GetRequiredService<ScopedTracker>();
            phases.Add(resolved is not null ? "boot:resolved" : "boot:missing");
        }
    }
}
