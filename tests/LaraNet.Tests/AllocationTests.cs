using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests;

public sealed class AllocationController
{
    private static readonly Response Ok = Response.Text("OK").Freeze();

    [Get("/cached")]
    public Response Cached() => Ok;

    [Post("/cached")]
    public Response CachedPost() => Ok;
}

public sealed class AllocationTests(ITestOutputHelper output)
{
#if DEBUG
    [Fact(Skip = "Debug builds allocate async state machines even for synchronous completion.")]
#else
    [Fact]
#endif
    public void SynchronousDispatchAndMiddlewareOnlyAllocateTheRequestScope()
    {
        var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<AllocationController>();
                s.AddSingleton<PassThrough>();
            })
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/plain", GeneratedDispatchers.AllocationController_Cached);
                r.Middleware<PassThrough>().Middleware<PassThrough>().Middleware<PassThrough>()
                    .Group(g => g.Get("/chain", GeneratedDispatchers.AllocationController_Cached));
            }))
            .Build();

        var plain = Request.Create("GET", "/plain");
        var chain = Request.Create("GET", "/chain");
        var scopes = Measure(() => app.Services.CreateScope().Dispose());
        var direct = Measure(() => Dispatch(plain));
        var wrapped = Measure(() => Dispatch(chain));
        output.WriteLine($"Scope {scopes} B, direct {direct} B, with middleware {wrapped} B");
        Assert.True(direct <= scopes);
        Assert.True(wrapped <= scopes);

        void Dispatch(Request request)
        {
            var result = app.Kernel.HandleAsync(request, default);
            if (!result.IsCompletedSuccessfully || result.Result.TextBody != "OK")
                throw new InvalidOperationException("Expected a synchronous cached response.");
        }
    }

#if DEBUG
    [Fact(Skip = "Debug builds allocate async state machines even for synchronous completion.")]
#else
    [Fact]
#endif
    public async Task ApiRoutesPayNothingForWebRoutesInTheSameApp()
    {
        var store = new CountingSessionStore();
        var apiOnly = Build(web: false);
        var mixed = Build(web: true);

        // GET through Request.Create, and POSTs on live-shaped requests (Raw set) so the kernel's form/_method check runs:
        // JSON, and a urlencoded form to an API route whose path also has a web PUT route.
        foreach (var (name, request) in new (string, Func<Request>)[]
        {
            ("GET", () => Request.Create("GET", "/cached")),
            ("POST json", () => Raw("application/json")),
            ("POST form", () => Raw("application/x-www-form-urlencoded")),
        })
        {
            var withoutWeb = Measure(apiOnly, request());
            var withWeb = Measure(mixed, request());
            output.WriteLine($"{name}: API-only app {withoutWeb} B, app with web routes {withWeb} B");
            Assert.True(withWeb <= withoutWeb, $"{name}: {withWeb} B with web routes > {withoutWeb} B without");
        }
        Assert.Equal(0, store.Calls); // no session was loaded or saved for an API request

        // The same app does run the web stack on its web route.
        var page = await mixed.Kernel.HandleAsync(Request.Create("GET", "/page"), default);
        Assert.Equal("page", page.TextBody);
        Assert.True(store.Calls > 0);

        Application Build(bool web) => Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<AllocationController>();
                if (web)
                {
                    s.AddWeb();
                    s.AddSessionStore(_ => store);
                }
            })
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Api().Group(api =>
                {
                    api.Get("/cached", GeneratedDispatchers.AllocationController_Cached);
                    api.Post("/cached", GeneratedDispatchers.AllocationController_CachedPost);
                });
                if (web)
                    r.Web().Group(w =>
                    {
                        w.Get("/page", static (_, _) => ValueTask.FromResult(Response.Text("page")));
                        w.Put("/cached", static (_, _) => ValueTask.FromResult(Response.Text("web put")));
                    });
            }))
            .Build();

        static Request Raw(string contentType)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/cached";
            context.Request.ContentType = contentType;
            return new Request(context.Request);
        }

        static long Measure(Application app, Request request) => AllocationTests.Measure(() =>
        {
            var result = app.Kernel.HandleAsync(request, default);
            if (!result.IsCompletedSuccessfully || result.Result.TextBody != "OK")
                throw new InvalidOperationException("Expected a synchronous cached response.");
        });
    }

    /// <summary>
    /// The M9 benchmark found every dynamically built API response 8 B larger than before M9: Response had gained a
    /// field for Set-Cookie values. Cookies now share the overflow header array, so Response has exactly its pre-M9
    /// fields and an API response allocates what it did before (docs/evidence/m9-bench).
    /// </summary>
    [Fact]
    public void Response_HasNoFieldBeyondItsPreM9Layout()
    {
        string[] preM9 =
        [
            "<ContentType>k__BackingField", "<StatusCode>k__BackingField", "_customWriter", "_h0Key", "_h0Val", "_h1Key",
            "_h1Val", "_h2Key", "_h2Val", "_headerCount", "_isFrozen", "_jsonPayload", "_jsonType", "_jsonTypeInfo", "_kind",
            "_overflowHeaders", "_text", "_utf8Bytes"
        ];
        var fields = typeof(Response)
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Select(static f => f.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(preM9, fields);
    }

    [Fact]
    public async Task Cookies_ShareTheOverflowHeaders_WithoutClobberingOrBeingClobbered()
    {
        var response = Response.Text("ok")
            .WithCookie("a=1; path=/")
            .WithHeader("X-One", "1").WithHeader("X-Two", "2").WithHeader("X-Three", "3").WithHeader("X-Four", "4")
            .WithCookie("b=2; path=/")
            .WithHeader("Set-Cookie", "manual=3; path=/")
            .WithHeader("X-Four", "four");

        Assert.Equal(["a=1; path=/", "b=2; path=/"], response.Cookies);
        Assert.Equal("four", response.GetHeader("X-Four"));
        Assert.Equal("manual=3; path=/", response.GetHeader("Set-Cookie"));

        var frozen = response.Freeze().WithCookie("c=3; path=/");
        Assert.Equal(["a=1; path=/", "b=2; path=/", "c=3; path=/"], frozen.Cookies);
        Assert.Equal(2, response.Cookies.Count);

        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await frozen.WriteToAsync(context.Response, default);
        Assert.Equal<string>(["manual=3; path=/", "a=1; path=/", "b=2; path=/", "c=3; path=/"], context.Response.Headers.SetCookie.Select(static v => v!).ToArray());
        Assert.Equal("four", context.Response.Headers["X-Four"].ToString());
        Assert.Empty(Response.Text("plain").Cookies);
    }

    private sealed class CountingSessionStore : ISessionStore
    {
        private readonly InMemorySessionStore _inner = new();
        public int Calls;
        public ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct) { Calls++; return _inner.LoadAsync(cookieValue, ct); }
        public ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct) { Calls++; return _inner.SaveAsync(state, expiresAt, exists, ct); }
        public ValueTask DestroyAsync(string id, CancellationToken ct) { Calls++; return _inner.DestroyAsync(id, ct); }
    }

    private static long Measure(Action action)
    {
        const int count = 64;
        using var isolated = LaraNet.Core.Logging.Context.IsolateForTests();
        for (var i = 0; i < count; i++) action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / count;
    }

    private sealed class PassThrough : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
            => await next(request).ConfigureAwait(false);
    }
}
