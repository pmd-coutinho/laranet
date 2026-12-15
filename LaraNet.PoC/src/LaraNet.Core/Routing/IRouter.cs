using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

public delegate ValueTask<Response> RouteHandler(IServiceProvider services, Request request);

/// <summary>
/// Compiled route endpoint containing its handler and pre-resolved route-level middleware factories.
/// </summary>
public sealed class RouteEndpoint
{
    public string Method { get; }
    public string Template { get; }
    public RouteHandler Handler { get; }
    public Func<IServiceProvider, IMiddleware>[] RouteMiddlewares { get; }

    /// <summary>The route's name for URL generation (<c>UrlGenerator.Route</c>), set with <c>.Name("...")</c>.</summary>
    public string? Name { get; internal set; }

    /// <summary>
    /// True when the route runs the web group (it was mapped inside <c>router.Web()</c>): sessions, CSRF and HTML
    /// error pages. Everything else is an API route and never touches them.
    /// </summary>
    public bool IsWeb { get; }

    internal NextMiddleware Pipeline { get; }

    public RouteEndpoint(
        string method,
        string template,
        RouteHandler handler,
        Func<IServiceProvider, IMiddleware>[]? routeMiddlewares = null)
    {
        Method = method;
        Template = template;
        RouteMiddlewares = routeMiddlewares ?? [];
        IsWeb = Array.IndexOf(RouteMiddlewares, Web.WebRoutes.SessionFactory) >= 0;
        // A web route runs the generated dispatcher's form-capable twin, when it has one; API routes never do.
        if (IsWeb)
            handler = Web.WebFormDispatchers.ForWeb(handler);
        Handler = handler;
        // A precognitive request never runs an action, on any route (Laravel's HandlePrecognitiveRequests swaps in
        // PrecognitionControllerDispatcher and PrecognitionCallableDispatcher, which resolve the parameters and return
        // without calling the controller). A generated dispatcher answers after binding, validation and policies; any
        // other handler is answered before it runs.
        Pipeline = Web.Precognition.InterceptsItself(handler)
            ? MiddlewareChain.Build(RouteMiddlewares, request =>
            {
                if (Web.Precognition.IsPrecognitive(request))
                    Web.Precognition.Guard(request);
                return handler(request.Services, request);
            })
            : MiddlewareChain.Build(RouteMiddlewares, request => Web.Precognition.Intercept(request) is { } answer
                ? new ValueTask<Response>(answer)
                : handler(request.Services, request));
    }
}

public readonly struct RouteMatch
{
    public RouteEndpoint? Endpoint { get; }
    public RouteValues Values { get; }
    public bool IsMatch => Endpoint is not null;

    public RouteMatch(RouteEndpoint endpoint, RouteValues values)
    {
        Endpoint = endpoint;
        Values = values;
    }
}

public interface IRouteDefinition
{
    static abstract void Define(IRouter router);
}

public interface IRouter
{
    void Map(string method, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares);

    RouteMatch Match(string method, string path);

    IRouter Get(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares);
    IRouter Post(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares);
    IRouter Put(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares);
    IRouter Patch(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares);
    IRouter Delete(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares);

    RouteGroupBuilder Prefix(string prefix);
    RouteGroupBuilder Middleware<TMiddleware>() where TMiddleware : class, IMiddleware;

    IReadOnlyList<RouteEndpoint> Endpoints { get; }
}

/// <summary>
/// Fluent Laravel-style route group builder supporting nested prefixes and route-level middleware.
/// Example:
///   router.Prefix("api/v1").Middleware&lt;ApiLoggingMiddleware&gt;().Group(api =&gt; { ... });
/// </summary>
public sealed class RouteGroupBuilder
{
    private readonly IRouter _root;
    private readonly string _prefix;
    private readonly List<Func<IServiceProvider, IMiddleware>> _middlewares;

    internal RouteGroupBuilder(IRouter root, string prefix, List<Func<IServiceProvider, IMiddleware>> middlewares)
    {
        _root = root;
        _prefix = NormalizePrefix(prefix);
        _middlewares = middlewares;
    }

    public RouteGroupBuilder Prefix(string prefix)
    {
        var combined = CombinePaths(_prefix, prefix);
        return new RouteGroupBuilder(_root, combined, new List<Func<IServiceProvider, IMiddleware>>(_middlewares));
    }

    public RouteGroupBuilder Middleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares)
        {
            MiddlewareFactory.For<TMiddleware>()
        };
        return new RouteGroupBuilder(_root, _prefix, next);
    }

    /// <summary>
    /// Adds a middleware built by a factory, for middleware that takes arguments, such as
    /// <c>Throttle.Using("api")</c>. Whatever the factory resolves must be registered.
    /// </summary>
    public RouteGroupBuilder Middleware(Func<IServiceProvider, IMiddleware> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares) { factory };
        return new RouteGroupBuilder(_root, _prefix, next);
    }

    public void Group(Action<ScopedRouter> configure)
    {
        var scoped = new ScopedRouter(_root, _prefix, _middlewares);
        configure(scoped);
    }

    internal static string NormalizePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix == "/")
            return string.Empty;

        var trimmed = prefix.Trim('/');
        return "/" + trimmed;
    }

    internal static string CombinePaths(string prefix, string template)
    {
        var cleanPrefix = NormalizePrefix(prefix);
        var cleanTemplate = string.IsNullOrWhiteSpace(template) || template == "/"
            ? string.Empty
            : "/" + template.Trim('/');

        var combined = cleanPrefix + cleanTemplate;
        return combined.Length == 0 ? "/" : combined;
    }
}

/// <summary>
/// Scoped router passed into RouteGroupBuilder.Group(...) callbacks.
/// Automatically prepends the group's prefix and attaches accumulated middleware.
/// </summary>
public sealed class ScopedRouter
{
    private readonly IRouter _root;
    private readonly string _prefix;
    private readonly List<Func<IServiceProvider, IMiddleware>> _middlewares;
    private RouteEndpoint? _last;

    internal ScopedRouter(IRouter root, string prefix, List<Func<IServiceProvider, IMiddleware>> middlewares)
    {
        _root = root;
        _prefix = prefix;
        _middlewares = middlewares;
    }

    public ScopedRouter Map(string method, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
    {
        var fullTemplate = RouteGroupBuilder.CombinePaths(_prefix, template);
        var combined = Combine(_middlewares, extraMiddlewares);
        _root.Map(method, fullTemplate, handler, combined);
        _last = _root.Endpoints[^1];
        return this;
    }

    /// <summary>Names the route this group mapped last, for <c>UrlGenerator.Route</c> and <c>Redirect.Route</c>.</summary>
    public ScopedRouter Name(string name)
    {
        Web.RouteNaming.SetName(_last, name);
        return this;
    }

    public ScopedRouter Get(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
        => Map("GET", template, handler, extraMiddlewares);

    public ScopedRouter Post(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
        => Map("POST", template, handler, extraMiddlewares);

    public ScopedRouter Put(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
        => Map("PUT", template, handler, extraMiddlewares);

    public ScopedRouter Patch(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
        => Map("PATCH", template, handler, extraMiddlewares);

    public ScopedRouter Delete(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
        => Map("DELETE", template, handler, extraMiddlewares);

    public RouteGroupBuilder Prefix(string prefix)
        => new(_root, RouteGroupBuilder.CombinePaths(_prefix, prefix), new List<Func<IServiceProvider, IMiddleware>>(_middlewares));

    public RouteGroupBuilder Middleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares)
        {
            MiddlewareFactory.For<TMiddleware>()
        };
        return new RouteGroupBuilder(_root, _prefix, next);
    }

    private static Func<IServiceProvider, IMiddleware>[] Combine(
        List<Func<IServiceProvider, IMiddleware>> groupMiddlewares,
        Func<IServiceProvider, IMiddleware>[] extra)
    {
        if (groupMiddlewares.Count == 0) return extra;
        if (extra.Length == 0) return groupMiddlewares.ToArray();

        var result = new Func<IServiceProvider, IMiddleware>[groupMiddlewares.Count + extra.Length];
        groupMiddlewares.CopyTo(result, 0);
        Array.Copy(extra, 0, result, groupMiddlewares.Count, extra.Length);
        return result;
    }
}
