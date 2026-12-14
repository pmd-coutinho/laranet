using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace LaraNet.Core.Web;

/// <summary>
/// Laravel's <c>web</c> and <c>api</c> route groups. <c>router.Web()</c> runs, in order, <see cref="RenderWebErrors"/>,
/// <see cref="StartSession"/>, <see cref="VerifyCsrfToken"/> and <see cref="AuthenticateSession"/> before the route's own
/// middleware. Routes outside it are API routes: no session, no cookies, no CSRF, JSON errors, and none of these
/// middleware is resolved or allocated for them.
/// </summary>
public static class WebRoutes
{
    internal static readonly Func<IServiceProvider, IMiddleware> SessionFactory = MiddlewareFactory.For<StartSession>();

    private static List<Func<IServiceProvider, IMiddleware>> WebGroup() =>
    [
        MiddlewareFactory.For<RenderWebErrors>(),
        SessionFactory,
        MiddlewareFactory.For<VerifyCsrfToken>(),
        MiddlewareFactory.For<AuthenticateSession>()
    ];

    /// <summary>The web group: browser routes with sessions, CSRF protection and HTML error pages. Needs <c>services.AddWeb()</c>.</summary>
    public static RouteGroupBuilder Web(this IRouter router) => new(router, string.Empty, WebGroup());

    /// <summary>The API group: no web middleware. Equivalent to mapping on the router directly; use it to make the split explicit.</summary>
    public static RouteGroupBuilder Api(this IRouter router) => new(router, string.Empty, []);
}

/// <summary>Route naming on the root router.</summary>
public static class RouteNaming
{
    /// <summary>Names the route mapped last on <paramref name="router"/>: <c>router.Get("/", handler).Name("home")</c>.</summary>
    public static IRouter Name(this IRouter router, string name)
    {
        SetName(router.Endpoints.Count > 0 ? router.Endpoints[^1] : null, name);
        return router;
    }

    internal static void SetName(RouteEndpoint? endpoint, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (endpoint is null)
            throw new InvalidOperationException("Name(...) names the route mapped just before it, and none has been mapped.");
        if (endpoint.Name is not null)
            throw new InvalidOperationException($"{endpoint.Method} {endpoint.Template} is already named '{endpoint.Name}'.");
        endpoint.Name = name;
    }
}
