using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Xunit;

namespace LaraNet.Tests;

public sealed class RadixRouterTests
{
    private static readonly RouteHandler DummyHandler = static (_, _) => ValueTask.FromResult(Response.Text("ok"));

    [Fact]
    public void MatchesStaticRoutesAndSplitsCommonPrefixes()
    {
        var router = new RadixRouter();
        router.Get("/health", DummyHandler);
        router.Get("/api/v1/users", DummyHandler);
        router.Get("/api/v1/users/me", DummyHandler);
        router.Get("/api/v1/posts", DummyHandler);

        Assert.True(router.Match("GET", "/health").IsMatch);
        Assert.True(router.Match("GET", "/api/v1/users").IsMatch);
        Assert.True(router.Match("GET", "/api/v1/users/").IsMatch); // trailing slash
        Assert.True(router.Match("GET", "/api/v1/users/me").IsMatch);
        Assert.True(router.Match("GET", "/api/v1/posts").IsMatch);
        Assert.False(router.Match("GET", "/api/v1/unknown").IsMatch);
        Assert.False(router.Match("POST", "/health").IsMatch); // method isolation
    }

    [Fact]
    public void ExtractsTypedRouteParametersAndEnforcesConstraints()
    {
        var router = new RadixRouter();
        router.Get("/api/v1/users/{id:int}", DummyHandler);
        router.Get("/api/v1/users/{id:int}/posts/{postId:long}", DummyHandler);
        router.Get("/api/v1/orders/{orderId:guid}", DummyHandler);
        router.Get("/blog/{slug}", DummyHandler);

        var intMatch = router.Match("GET", "/api/v1/users/42");
        Assert.True(intMatch.IsMatch);
        Assert.Equal(42, intMatch.Values.GetInt("id"));

        Assert.False(router.Match("GET", "/api/v1/users/not-an-int").IsMatch);

        var multiMatch = router.Match("GET", "/api/v1/users/7/posts/9999999999");
        Assert.True(multiMatch.IsMatch);
        Assert.Equal(7, multiMatch.Values.GetInt("id"));
        Assert.Equal(9999999999L, multiMatch.Values.GetLong("postId"));

        var guid = Guid.NewGuid();
        var guidMatch = router.Match("GET", $"/api/v1/orders/{guid}");
        Assert.True(guidMatch.IsMatch);
        Assert.Equal(guid, guidMatch.Values.GetGuid("orderId"));
        Assert.False(router.Match("GET", "/api/v1/orders/not-a-guid").IsMatch);

        var slugMatch = router.Match("GET", "/blog/hello-laranet");
        Assert.True(slugMatch.IsMatch);
        Assert.Equal("hello-laranet", slugMatch.Values.GetString("slug"));
    }

    [Fact]
    public void StaticRouteTakesPriorityOverParameterRoute()
    {
        var router = new RadixRouter();
        RouteHandler staticHandler = static (_, _) => ValueTask.FromResult(Response.Text("me"));
        RouteHandler paramHandler = static (_, _) => ValueTask.FromResult(Response.Text("param"));

        router.Get("/users/{slug}", paramHandler);
        router.Get("/users/me", staticHandler);

        var meMatch = router.Match("GET", "/users/me");
        Assert.True(meMatch.IsMatch);
        Assert.Same(staticHandler, meMatch.Endpoint!.Handler);

        var otherMatch = router.Match("GET", "/users/alice");
        Assert.True(otherMatch.IsMatch);
        Assert.Same(paramHandler, otherMatch.Endpoint!.Handler);
        Assert.Equal("alice", otherMatch.Values.GetString("slug"));
    }

    [Fact]
    public void FluentGroupsAccumulatePrefixesAndMiddlewares()
    {
        var router = new RadixRouter();
        router.Prefix("api/v1")
            .Middleware<MarkerMiddlewareA>()
            .Group(api =>
            {
                api.Get("public", DummyHandler);
                api.Middleware<MarkerMiddlewareB>().Group(secured =>
                {
                    secured.Post("users", DummyHandler);
                });
            });

        var pub = router.Match("GET", "/api/v1/public");
        Assert.True(pub.IsMatch);
        Assert.Single(pub.Endpoint!.RouteMiddlewares);

        var sec = router.Match("POST", "/api/v1/users");
        Assert.True(sec.IsMatch);
        Assert.Equal(2, sec.Endpoint!.RouteMiddlewares.Length);
    }

    private sealed class MarkerMiddlewareA : IMiddleware
    {
        public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
    }

    private sealed class MarkerMiddlewareB : IMiddleware
    {
        public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
    }
}
