using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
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

    private static long Measure(Action action)
    {
        const int count = 64;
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
