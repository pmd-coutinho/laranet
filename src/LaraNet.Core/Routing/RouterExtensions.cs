using System.Text;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

/// <summary>
/// Laravel-style route registration helpers (<c>Match</c>, <c>Any</c>, <c>Options</c>, <c>Redirect</c>,
/// <c>PermanentRedirect</c>, <c>View</c>, <c>Fallback</c>, <c>Pattern</c>) and fluent per-route modifiers
/// (<c>Where*</c>, <c>Defaults</c>, <c>Missing</c>, <c>WithTrashed</c>, <c>ScopeBindings</c>,
/// <c>WithoutMiddleware</c>, <c>Can</c>) on <see cref="IRouter"/> and <see cref="ScopedRouter"/>.
/// </summary>
public static class RouterExtensions
{
    private static readonly string[] AllVerbs = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    // -------------------------------------------------------------------------
    // Additional HTTP verb helpers, Match, Any, Redirect, View, Fallback, Pattern
    // -------------------------------------------------------------------------

    public static IRouter Options(this IRouter router, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        router.Map("OPTIONS", template, handler, middlewares);
        return router;
    }

    public static IRouter Match(this IRouter router, IEnumerable<string> methods, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        ArgumentNullException.ThrowIfNull(methods);
        var mapped = new List<RouteEndpoint>();
        foreach (var method in methods)
        {
            router.Map(method, template, handler, middlewares);
            mapped.Add(router.Endpoints[^1]);
        }
        if (router is RadixRouter radix)
            radix.SetLastBatch(mapped);
        return router;
    }

    public static ScopedRouter Match(this ScopedRouter router, IEnumerable<string> methods, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        ArgumentNullException.ThrowIfNull(methods);
        var mapped = new List<RouteEndpoint>();
        foreach (var method in methods)
        {
            router.Map(method, template, handler, middlewares);
            mapped.Add(router.Root.Endpoints[^1]);
        }
        router.SetLastBatch(mapped);
        return router;
    }

    public static IRouter Any(this IRouter router, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
        => router.Match(AllVerbs, template, handler, middlewares);

    public static ScopedRouter Any(this ScopedRouter router, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
        => router.Match(AllVerbs, template, handler, middlewares);

    /// <summary>
    /// Maps a redirect route on all HTTP verbs (matching Laravel's <c>Route::redirect($uri, $destination, $status)</c>).
    /// Route parameters in <paramref name="destination"/> (for example <c>/new/{id}</c>) are substituted from the matched request.
    /// </summary>
    public static IRouter Redirect(this IRouter router, string uri, string destination, int status = 302)
    {
        var handler = CreateRedirectHandler(destination, status);
        return router.Any(uri, handler);
    }

    public static ScopedRouter Redirect(this ScopedRouter router, string uri, string destination, int status = 302)
    {
        var handler = CreateRedirectHandler(destination, status);
        return router.Any(uri, handler);
    }

    /// <summary>Maps a 301 permanent redirect route (Laravel's <c>Route::permanentRedirect</c>).</summary>
    public static IRouter PermanentRedirect(this IRouter router, string uri, string destination)
        => router.Redirect(uri, destination, 301);

    public static ScopedRouter PermanentRedirect(this ScopedRouter router, string uri, string destination)
        => router.Redirect(uri, destination, 301);

    /// <summary>
    /// Maps a GET route that renders a view (Laravel's <c>Route::view</c>). Because LaraNet views are compiled
    /// at build time (M10), pass a typed render delegate such as <c>req => Views.Welcome.Render(req)</c>.
    /// </summary>
    public static IRouter View(
        this IRouter router,
        string uri,
        Func<Request, Response> render,
        int status = 200,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        var handler = CreateViewHandler(render, status, headers);
        return router.Get(uri, handler);
    }

    public static ScopedRouter View(
        this ScopedRouter router,
        string uri,
        Func<Request, Response> render,
        int status = 200,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        var handler = CreateViewHandler(render, status, headers);
        return router.Get(uri, handler);
    }

    /// <summary>Registers a fallback handler for unmatched GET/HEAD requests (Laravel's <c>Route::fallback</c>).</summary>
    public static IRouter Fallback(this IRouter router, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        if (router is not RadixRouter radix)
            throw new NotSupportedException("Fallback routes require RadixRouter.");
        radix.SetFallback(handler, middlewares);
        return router;
    }

    public static ScopedRouter Fallback(this ScopedRouter router, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        if (router.Root is not RadixRouter radix)
            throw new NotSupportedException("Fallback routes require RadixRouter.");
        var combined = router.GroupMiddlewares.Count == 0
            ? middlewares
            : router.GroupMiddlewares.Concat(middlewares).ToArray();
        var fallback = radix.GroupFallback(router.PrefixPath, handler, combined);
        router.ApplyGroupSettings(fallback);
        router.SetLastBatch([fallback]);
        return router;
    }

    /// <summary>Registers a global parameter regex constraint (Laravel's <c>Route::pattern</c>).</summary>
    public static IRouter Pattern(this IRouter router, string parameterName, string regex)
    {
        if (router is not RadixRouter radix)
            throw new NotSupportedException("Global route patterns require RadixRouter.");
        radix.Pattern(parameterName, regex);
        return router;
    }

    /// <summary>Registers multiple global parameter regex constraints (Laravel's <c>Route::patterns</c>).</summary>
    public static IRouter Patterns(this IRouter router, params (string ParameterName, string Regex)[] patterns)
    {
        foreach (var (name, regex) in patterns)
            router.Pattern(name, regex);
        return router;
    }

    /// <summary>Starts a route group whose route names are prefixed with <paramref name="namePrefix"/> (Laravel's <c>Route::name('admin.')</c>).</summary>
    public static RouteGroupBuilder NameGroup(this IRouter router, string namePrefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(namePrefix);
        return new RouteGroupBuilder(router, string.Empty, [], namePrefix);
    }

    /// <summary>Starts a route group whose route names are prefixed with <paramref name="namePrefix"/> (Laravel's <c>as</c>).</summary>
    public static RouteGroupBuilder As(this IRouter router, string namePrefix) => router.NameGroup(namePrefix);

    /// <summary>Starts a route group with scoped route model bindings enabled.</summary>
    public static RouteGroupBuilder ScopeBindingsGroup(this IRouter router)
        => new(router, string.Empty, [], string.Empty, scopeBindings: true);

    /// <summary>Starts a route group with a policy authorization check (Laravel's <c>Route::can()</c>).</summary>
    public static RouteGroupBuilder CanGroup<TUser, TResource>(this IRouter router, string ability, string resourceParam)
        where TUser : class
        where TResource : class
        => new(router, string.Empty, [RouteBinding.CanMiddleware<TUser, TResource>(ability, resourceParam)]);

    // -------------------------------------------------------------------------
    // Fluent per-route constraints (IRouter & ScopedRouter)
    // -------------------------------------------------------------------------

    public static IRouter Where(this IRouter router, string parameterName, string pattern)
        => ApplyConstraint(router, parameterName, RouteParameterConstraint.FromRegex(pattern));

    public static ScopedRouter Where(this ScopedRouter router, string parameterName, string pattern)
        => ApplyConstraint(router, parameterName, RouteParameterConstraint.FromRegex(pattern));

    public static IRouter Where(this IRouter router, params (string ParameterName, string Pattern)[] constraints)
    {
        foreach (var (name, pattern) in constraints)
            router.Where(name, pattern);
        return router;
    }

    public static ScopedRouter Where(this ScopedRouter router, params (string ParameterName, string Pattern)[] constraints)
    {
        foreach (var (name, pattern) in constraints)
            router.Where(name, pattern);
        return router;
    }

    public static IRouter WhereNumber(this IRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Number);

    public static ScopedRouter WhereNumber(this ScopedRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Number);

    public static IRouter WhereAlpha(this IRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Alpha);

    public static ScopedRouter WhereAlpha(this ScopedRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Alpha);

    public static IRouter WhereAlphaNumeric(this IRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.AlphaNumeric);

    public static ScopedRouter WhereAlphaNumeric(this ScopedRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.AlphaNumeric);

    public static IRouter WhereUuid(this IRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Uuid);

    public static ScopedRouter WhereUuid(this ScopedRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Uuid);

    public static IRouter WhereUlid(this IRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Ulid);

    public static ScopedRouter WhereUlid(this ScopedRouter router, params string[] parameterNames)
        => ApplyConstraint(router, parameterNames, RouteParameterConstraint.Ulid);

    public static IRouter WhereIn(this IRouter router, string parameterName, IEnumerable<string> values)
        => ApplyConstraint(router, parameterName, RouteParameterConstraint.In(values));

    public static ScopedRouter WhereIn(this ScopedRouter router, string parameterName, IEnumerable<string> values)
        => ApplyConstraint(router, parameterName, RouteParameterConstraint.In(values));

    public static IRouter WhereIn(this IRouter router, string parameterName, params string[] values)
        => ApplyConstraint(router, parameterName, RouteParameterConstraint.In(values));

    public static ScopedRouter WhereIn(this ScopedRouter router, string parameterName, params string[] values)
        => ApplyConstraint(router, parameterName, RouteParameterConstraint.In(values));

    // -------------------------------------------------------------------------
    // Fluent per-route defaults, Missing, WithTrashed, ScopeBindings, WithoutMiddleware, Can
    // -------------------------------------------------------------------------

    public static IRouter Defaults(this IRouter router, string key, string value)
    {
        foreach (var ep in LastEndpoints(router))
            ep.SetDefault(key, value);
        return router;
    }

    public static ScopedRouter Defaults(this ScopedRouter router, string key, string value)
    {
        foreach (var ep in LastEndpoints(router))
            ep.SetDefault(key, value);
        return router;
    }

    public static IRouter Missing(this IRouter router, Func<Request, ValueTask<Response>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        foreach (var ep in LastEndpoints(router))
            ep.MissingHandler = handler;
        return router;
    }

    public static IRouter Missing(this IRouter router, Func<Request, Response> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return router.Missing(req => ValueTask.FromResult(handler(req)));
    }

    public static ScopedRouter Missing(this ScopedRouter router, Func<Request, ValueTask<Response>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        foreach (var ep in LastEndpoints(router))
            ep.MissingHandler = handler;
        return router;
    }

    public static ScopedRouter Missing(this ScopedRouter router, Func<Request, Response> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return router.Missing(req => ValueTask.FromResult(handler(req)));
    }

    public static IRouter WithTrashed(this IRouter router, bool withTrashed = true)
    {
        foreach (var ep in LastEndpoints(router))
            ep.AllowsTrashedBindings = withTrashed;
        return router;
    }

    public static ScopedRouter WithTrashed(this ScopedRouter router, bool withTrashed = true)
    {
        foreach (var ep in LastEndpoints(router))
            ep.AllowsTrashedBindings = withTrashed;
        return router;
    }

    public static IRouter ScopeBindings(this IRouter router)
    {
        foreach (var ep in LastEndpoints(router))
            ep.ScopeBindingsEnabled = true;
        return router;
    }

    public static IRouter WithoutScopedBindings(this IRouter router)
    {
        foreach (var ep in LastEndpoints(router))
            ep.ScopeBindingsEnabled = false;
        return router;
    }

    /// <summary>
    /// M25: a group with middleware by name, Laravel's <c>Route::middleware(['auth', 'throttle:60,1'])-&gt;group(...)</c>.
    /// For one route, pass <c>RouteMiddleware.Named("auth")</c> with its handler.
    /// </summary>
    public static RouteGroupBuilder Middleware(this IRouter router, params string[] names)
        => new(router, string.Empty, [Http.Middleware.RouteMiddleware.Named(names)]);

    /// <summary>M25: adds middleware by name to the route mapped last (Laravel's <c>Route::get(...)-&gt;middleware('auth')</c>).</summary>
    public static IRouter WithMiddleware(this IRouter router, params string[] names)
    {
        var mw = Http.Middleware.RouteMiddleware.Named(names);
        foreach (var ep in LastEndpoints(router))
            ep.AppendMiddleware(mw);
        return router;
    }

    /// <inheritdoc cref="WithMiddleware(IRouter, string[])"/>
    public static ScopedRouter WithMiddleware(this ScopedRouter router, params string[] names)
    {
        var mw = Http.Middleware.RouteMiddleware.Named(names);
        foreach (var ep in LastEndpoints(router))
            ep.AppendMiddleware(mw);
        return router;
    }

    public static IRouter WithoutMiddleware<TMiddleware>(this IRouter router) where TMiddleware : class, IMiddleware
    {
        foreach (var ep in LastEndpoints(router))
            ep.RemoveMiddleware<TMiddleware>();
        return router;
    }

    public static ScopedRouter WithoutRouteMiddleware<TMiddleware>(this ScopedRouter router) where TMiddleware : class, IMiddleware
    {
        foreach (var ep in LastEndpoints(router))
            ep.RemoveMiddleware<TMiddleware>();
        return router;
    }

    /// <summary>M24: <c>-&gt;can('ability')</c> without a model: the gate must allow the ability (see <see cref="Auth.Requires.Can(string)"/>).</summary>
    public static IRouter Can(this IRouter router, string ability)
    {
        var mw = Auth.Requires.Can(ability);
        foreach (var ep in LastEndpoints(router))
            ep.AppendMiddleware(mw);
        return router;
    }

    /// <inheritdoc cref="Can(IRouter, string)"/>
    public static ScopedRouter Can(this ScopedRouter router, string ability)
    {
        var mw = Auth.Requires.Can(ability);
        foreach (var ep in LastEndpoints(router))
            ep.AppendMiddleware(mw);
        return router;
    }

    public static IRouter Can<TUser, TResource>(this IRouter router, string ability, string resourceParam)
        where TUser : class
        where TResource : class
    {
        var mw = RouteBinding.CanMiddleware<TUser, TResource>(ability, resourceParam);
        foreach (var ep in LastEndpoints(router))
            ep.AppendMiddleware(mw);
        return router;
    }

    public static ScopedRouter Can<TUser, TResource>(this ScopedRouter router, string ability, string resourceParam)
        where TUser : class
        where TResource : class
    {
        var mw = RouteBinding.CanMiddleware<TUser, TResource>(ability, resourceParam);
        foreach (var ep in LastEndpoints(router))
            ep.AppendMiddleware(mw);
        return router;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static IRouter ApplyConstraint(IRouter router, string parameterName, RouteParameterConstraint constraint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        foreach (var ep in LastEndpoints(router))
            ep.SetConstraint(parameterName, constraint);
        return router;
    }

    private static ScopedRouter ApplyConstraint(ScopedRouter router, string parameterName, RouteParameterConstraint constraint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        foreach (var ep in LastEndpoints(router))
            ep.SetConstraint(parameterName, constraint);
        return router;
    }

    private static IRouter ApplyConstraint(IRouter router, string[] parameterNames, RouteParameterConstraint constraint)
    {
        foreach (var name in parameterNames)
            ApplyConstraint(router, name, constraint);
        return router;
    }

    private static ScopedRouter ApplyConstraint(ScopedRouter router, string[] parameterNames, RouteParameterConstraint constraint)
    {
        foreach (var name in parameterNames)
            ApplyConstraint(router, name, constraint);
        return router;
    }

    private static IReadOnlyList<RouteEndpoint> LastEndpoints(IRouter router)
    {
        if (router is RadixRouter radix)
        {
            var last = radix.LastMappedEndpoints;
            if (last.Count == 0)
                throw new InvalidOperationException("No route has been mapped yet.");
            return last;
        }
        if (router.Endpoints.Count == 0)
            throw new InvalidOperationException("No route has been mapped yet.");
        return [router.Endpoints[^1]];
    }

    private static IReadOnlyList<RouteEndpoint> LastEndpoints(ScopedRouter router)
    {
        var last = router.LastEndpoints;
        if (last.Count == 0)
            throw new InvalidOperationException("No route has been mapped yet in this group.");
        return last;
    }

    private static RouteHandler CreateRedirectHandler(string destination, int status)
    {
        ArgumentException.ThrowIfNullOrEmpty(destination);
        if (status is < 300 or > 399)
            throw new ArgumentOutOfRangeException(nameof(status), status, "Redirect status must be 3xx.");

        var hasParams = destination.Contains('{');
        if (!hasParams)
        {
            var frozen = Response.Redirect(destination, status).Freeze();
            return (_, _) => ValueTask.FromResult(frozen);
        }

        return (_, request) =>
        {
            var target = SubstituteRouteParams(destination, request);
            return ValueTask.FromResult(Response.Redirect(target, status));
        };
    }

    private static string SubstituteRouteParams(string template, Request request)
    {
        var sb = new StringBuilder(template.Length + 16);
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf('{', i);
            if (open < 0)
            {
                sb.Append(template, i, template.Length - i);
                break;
            }
            sb.Append(template, i, open - i);
            var close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                sb.Append(template, open, template.Length - open);
                break;
            }
            var key = template.Substring(open + 1, close - open - 1).TrimEnd('?');
            var colon = key.IndexOf(':');
            if (colon >= 0) key = key[..colon];
            if (request.RouteParam(key) is { } val)
                sb.Append(Uri.EscapeDataString(val));
            i = close + 1;
        }
        return sb.ToString();
    }

    private static RouteHandler CreateViewHandler(Func<Request, Response> render, int status, IReadOnlyDictionary<string, string>? headers)
    {
        return (_, request) =>
        {
            var response = render(request);
            if (status != 200)
                response = response.WithStatus(status);
            if (headers is not null)
            {
                foreach (var (k, v) in headers)
                    response = response.WithHeader(k, v);
            }
            return ValueTask.FromResult(response);
        };
    }
}
