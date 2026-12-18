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
    public Func<IServiceProvider, IMiddleware>[] RouteMiddlewares { get; private set; }

    /// <summary>The route's name for URL generation (<c>UrlGenerator.Route</c>), set with <c>.Name("...")</c>.</summary>
    public string? Name { get; internal set; }

    /// <summary>Optional controller action label (for example <c>PhotoController.Show</c>), used by resource routes and listings.</summary>
    public string? ActionName { get; internal set; }

    /// <summary>True when <c>.WithTrashed()</c> was enabled on this route or its resource.</summary>
    public bool AllowsTrashedBindings { get; internal set; }

    /// <summary>Explicit scoped-bindings setting (<c>.ScopeBindings()</c> / <c>.WithoutScopedBindings()</c>), or null for default (auto-scope on custom key).</summary>
    public bool? ScopeBindingsEnabled { get; internal set; }

    /// <summary>Custom handler invoked when a route model binder returns null (<c>.Missing(...)</c>).</summary>
    public Func<Request, ValueTask<Response>>? MissingHandler { get; internal set; }

    /// <summary>True when this endpoint was registered via <c>Fallback(...)</c>.</summary>
    public bool IsFallback { get; internal set; }

    /// <summary>Default parameter values set via <c>.Defaults(...)</c>.</summary>
    public IReadOnlyDictionary<string, string>? DefaultValues => _defaults;
    private Dictionary<string, string>? _defaults;

    /// <summary>Per-parameter constraints set via <c>.Where*</c> or global <c>router.Pattern</c>.</summary>
    internal Dictionary<string, RouteParameterConstraint>? ParameterConstraints { get; private set; }

    /// <summary>Custom model binding fields declared in the template (<c>{post:slug}</c>).</summary>
    internal Dictionary<string, string>? BindingFields { get; private set; }

    internal bool HasRegex(string name) => ParameterConstraints?.GetValueOrDefault(name)?.IsRegex == true;

    internal Dictionary<string, Type>? ModelTypes { get; set; }
    internal bool HasModel(string name, Type? type = null) =>
        ModelTypes?.TryGetValue(name, out var modelType) == true && (type == null || type == modelType);

    internal HashSet<Type>? ExcludedMiddleware { get; private set; }

    internal bool HasConstraints => ParameterConstraints is { Count: > 0 };

    /// <summary>
    /// True when the route runs the web group (it was mapped inside <c>router.Web()</c>): sessions, CSRF and HTML
    /// error pages. Everything else is an API route and never touches them.
    /// </summary>
    public bool IsWeb { get; private set; }

    internal NextMiddleware Pipeline { get; private set; }

    public RouteEndpoint(
        string method,
        string template,
        RouteHandler handler,
        Func<IServiceProvider, IMiddleware>[]? routeMiddlewares = null)
    {
        Method = method;
        Template = template;
        RouteMiddlewares = routeMiddlewares ?? [];
        // M25: names (RouteMiddleware.Named, router.Web()) the router did not resolve: Laravel's default catalog.
        if (Http.Middleware.RouteMiddleware.HasNames(RouteMiddlewares))
            RouteMiddlewares = Http.Middleware.MiddlewareCatalog.Default.Prepare(RouteMiddlewares);
        IsWeb = Array.IndexOf(RouteMiddlewares, Web.WebRoutes.SessionFactory) >= 0;
        // A web route runs the generated dispatcher's form-capable twin, when it has one; API routes never do.
        if (IsWeb)
            handler = Web.WebFormDispatchers.ForWeb(handler);
        Handler = handler;
        Pipeline = BuildPipeline(handler, RouteMiddlewares);
    }

    internal void SetConstraint(string parameterName, RouteParameterConstraint constraint)
    {
        ParameterConstraints ??= new Dictionary<string, RouteParameterConstraint>(StringComparer.OrdinalIgnoreCase);
        ParameterConstraints[parameterName] = constraint;
    }

    internal void SetDefault(string parameterName, string value)
    {
        _defaults ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _defaults[parameterName] = value;
    }

    internal void SetBindingField(string parameterName, string field)
    {
        BindingFields ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        BindingFields[parameterName] = field;
    }

    internal string? GetBindingField(string parameterName)
        => BindingFields is not null && BindingFields.TryGetValue(parameterName, out var field) ? field : null;

    internal bool SatisfiesConstraints(in RouteValues values)
    {
        var constraints = ParameterConstraints;
        if (constraints is null || constraints.Count == 0)
            return true;

        foreach (var (param, constraint) in constraints)
        {
            if (values.TryGetSpan(param, out var span))
            {
                if (!constraint.IsMatch(span))
                    return false;
            }
        }
        return true;
    }

    /// <summary>M25: the catalog the router resolved this route's middleware names with, for middleware added later.</summary>
    internal Http.Middleware.MiddlewareCatalog? Catalog { get; set; }

    internal void AppendMiddleware(Func<IServiceProvider, IMiddleware> middleware)
    {
        var next = new Func<IServiceProvider, IMiddleware>[RouteMiddlewares.Length + 1];
        Array.Copy(RouteMiddlewares, next, RouteMiddlewares.Length);
        next[^1] = middleware;
        // M25: Laravel gathers and sorts a route's middleware however it was added (->middleware() after ->get()).
        RouteMiddlewares = (Catalog ?? Http.Middleware.MiddlewareCatalog.Default).Prepare(next);
        IsWeb = Array.IndexOf(RouteMiddlewares, Web.WebRoutes.SessionFactory) >= 0;
        Pipeline = BuildPipeline(Handler, RouteMiddlewares);
    }

    internal void RemoveMiddleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        RemoveMiddleware(typeof(TMiddleware));
    }

    internal void RemoveMiddleware(Type target)
    {
        (ExcludedMiddleware ??= []).Add(target);
        var kept = new List<Func<IServiceProvider, IMiddleware>>(RouteMiddlewares.Length);
        for (var i = 0; i < RouteMiddlewares.Length; i++)
        {
            if (!MiddlewareFactory.Builds(RouteMiddlewares[i], target))
                kept.Add(RouteMiddlewares[i]);
        }
        if (kept.Count == RouteMiddlewares.Length)
            return;
        RouteMiddlewares = kept.ToArray();
        IsWeb = Array.IndexOf(RouteMiddlewares, Web.WebRoutes.SessionFactory) >= 0;
        Pipeline = BuildPipeline(Handler, RouteMiddlewares);
    }

    private static NextMiddleware BuildPipeline(RouteHandler handler, Func<IServiceProvider, IMiddleware>[] routeMiddlewares)
    {
        // A precognitive request never runs an action, on any route (Laravel's HandlePrecognitiveRequests swaps in
        // PrecognitionControllerDispatcher and PrecognitionCallableDispatcher, which resolve the parameters and return
        // without calling the controller). A generated dispatcher answers after binding, validation and policies; any
        // other handler is answered before it runs.
        return Web.Precognition.InterceptsItself(handler)
            ? MiddlewareChain.Build(routeMiddlewares, request =>
            {
                if (Web.Precognition.IsPrecognitive(request))
                    Web.Precognition.Guard(request);
                return handler(request.Services, request);
            })
            : MiddlewareChain.Build(routeMiddlewares, request => Web.Precognition.Intercept(request) is { } answer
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
    private readonly string _namePrefix;
    private readonly bool? _scopeBindings;
    private readonly Type[] _excluded;

    internal RouteGroupBuilder(
        IRouter root,
        string prefix,
        List<Func<IServiceProvider, IMiddleware>> middlewares,
        string namePrefix = "",
        bool? scopeBindings = null, Type[]? excluded = null)
    {
        _root = root;
        _prefix = NormalizePrefix(prefix);
        _middlewares = middlewares;
        _namePrefix = namePrefix;
        _scopeBindings = scopeBindings;
        _excluded = excluded ?? [];
    }

    public RouteGroupBuilder Prefix(string prefix)
    {
        var combined = CombinePaths(_prefix, prefix);
        return new RouteGroupBuilder(_root, combined, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix, _scopeBindings, _excluded);
    }

    /// <summary>Prefixes every route name mapped inside this group (Laravel's <c>Route::name('admin.')</c>).</summary>
    public RouteGroupBuilder Name(string namePrefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(namePrefix);
        return new RouteGroupBuilder(_root, _prefix, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix + namePrefix, _scopeBindings, _excluded);
    }

    /// <summary>Alias for <see cref="Name(string)"/> (Laravel's <c>as</c> group attribute).</summary>
    public RouteGroupBuilder As(string namePrefix) => Name(namePrefix);

    public RouteGroupBuilder Middleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares)
        {
            MiddlewareFactory.For<TMiddleware>()
        };
        return new RouteGroupBuilder(_root, _prefix, next, _namePrefix, _scopeBindings, _excluded);
    }

    /// <summary>
    /// Adds a middleware built by a factory, for middleware that takes arguments, such as
    /// <c>Throttle.Using("api")</c>. Whatever the factory resolves must be registered.
    /// </summary>
    public RouteGroupBuilder Middleware(Func<IServiceProvider, IMiddleware> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares) { factory };
        return new RouteGroupBuilder(_root, _prefix, next, _namePrefix, _scopeBindings, _excluded);
    }

    /// <summary>
    /// M25: middleware by name, Laravel's <c>Route::middleware(['auth', 'throttle:60,1'])</c>: aliases with their
    /// parameters, or groups. Resolved against the router's <see cref="Http.Middleware.MiddlewareCatalog"/> when each
    /// route is mapped.
    /// </summary>
    public RouteGroupBuilder Middleware(params string[] names)
        => Middleware(Http.Middleware.RouteMiddleware.Named(names));

    /// <summary>Removes a middleware type inherited from an outer group.</summary>
    public RouteGroupBuilder WithoutMiddleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        var target = typeof(TMiddleware);
        var next = _middlewares.Where(m => !MiddlewareFactory.Builds(m, target)).ToList();
        return new RouteGroupBuilder(_root, _prefix, next, _namePrefix, _scopeBindings, [.._excluded, target]);
    }

    /// <summary>Enables scoped route model bindings for all routes in this group.</summary>
    public RouteGroupBuilder ScopeBindings()
        => new(_root, _prefix, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix, scopeBindings: true, excluded: _excluded);

    /// <summary>Disables scoped route model bindings for all routes in this group.</summary>
    public RouteGroupBuilder WithoutScopedBindings()
        => new(_root, _prefix, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix, scopeBindings: false, excluded: _excluded);

    /// <summary>Attaches a policy authorization check to every route in this group (Laravel's <c>->can()</c>).</summary>
    public RouteGroupBuilder Can<TUser, TResource>(string ability, string resourceParam)
        where TUser : class
        where TResource : class
        => Middleware(RouteBinding.CanMiddleware<TUser, TResource>(ability, resourceParam));

    public void Group(Action<ScopedRouter> configure)
    {
        var scoped = new ScopedRouter(_root, _prefix, _middlewares, _namePrefix, _scopeBindings, _excluded);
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
    private readonly string _namePrefix;
    private readonly bool? _scopeBindings;
    private readonly Type[] _excluded;
    private RouteEndpoint? _last;
    private List<RouteEndpoint>? _lastBatch;

    internal IRouter Root => _root;
    internal string PrefixPath => _prefix;
    internal IReadOnlyList<Func<IServiceProvider, IMiddleware>> GroupMiddlewares => _middlewares;
    internal string NamePrefix => _namePrefix;
    internal IReadOnlyList<RouteEndpoint> LastEndpoints => _lastBatch is not null ? _lastBatch : (_last is not null ? [_last] : []);

    internal ScopedRouter(
        IRouter root,
        string prefix,
        List<Func<IServiceProvider, IMiddleware>> middlewares,
        string namePrefix = "",
        bool? scopeBindings = null, Type[]? excluded = null)
    {
        _root = root;
        _prefix = prefix;
        _middlewares = middlewares;
        _namePrefix = namePrefix;
        _scopeBindings = scopeBindings;
        _excluded = excluded ?? [];
    }

    public ScopedRouter Map(string method, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
    {
        var fullTemplate = RouteGroupBuilder.CombinePaths(_prefix, template);
        var combined = Combine(_middlewares, extraMiddlewares);
        _root.Map(method, fullTemplate, handler, combined);
        _last = _root.Endpoints[^1];
        ApplyGroupSettings(_last);
        _lastBatch = null;
        return this;
    }

    internal void ApplyGroupSettings(RouteEndpoint endpoint)
    {
        if (_scopeBindings.HasValue) endpoint.ScopeBindingsEnabled = _scopeBindings;
        foreach (var type in _excluded) endpoint.RemoveMiddleware(type);
    }

    internal void SetLastBatch(List<RouteEndpoint> endpoints)
    {
        _lastBatch = endpoints;
        _last = endpoints.Count > 0 ? endpoints[^1] : null;
    }

    /// <summary>Names the route this group mapped last, for <c>UrlGenerator.Route</c> and <c>Redirect.Route</c>.</summary>
    public ScopedRouter Name(string name)
    {
        var fullName = string.IsNullOrEmpty(_namePrefix) ? name : _namePrefix + name;
        Web.RouteNaming.SetName(_last, fullName);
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

    public ScopedRouter Options(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] extraMiddlewares)
        => Map("OPTIONS", template, handler, extraMiddlewares);

    public RouteGroupBuilder Prefix(string prefix)
        => new(_root, RouteGroupBuilder.CombinePaths(_prefix, prefix), new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix, _scopeBindings, _excluded);

    public RouteGroupBuilder Middleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares)
        {
            MiddlewareFactory.For<TMiddleware>()
        };
        return new RouteGroupBuilder(_root, _prefix, next, _namePrefix, _scopeBindings, _excluded);
    }

    public RouteGroupBuilder Middleware(Func<IServiceProvider, IMiddleware> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var next = new List<Func<IServiceProvider, IMiddleware>>(_middlewares) { factory };
        return new RouteGroupBuilder(_root, _prefix, next, _namePrefix, _scopeBindings, _excluded);
    }

    /// <summary>M25: middleware by name (aliases with parameters, or groups) for a nested group.</summary>
    public RouteGroupBuilder Middleware(params string[] names)
        => Middleware(Http.Middleware.RouteMiddleware.Named(names));

    public RouteGroupBuilder WithoutMiddleware<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        var target = typeof(TMiddleware);
        var next = _middlewares.Where(m => !MiddlewareFactory.Builds(m, target)).ToList();
        return new RouteGroupBuilder(_root, _prefix, next, _namePrefix, _scopeBindings, [.._excluded, target]);
    }

    public RouteGroupBuilder NameGroup(string namePrefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(namePrefix);
        return new RouteGroupBuilder(_root, _prefix, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix + namePrefix, _scopeBindings, _excluded);
    }

    public RouteGroupBuilder ScopeBindings()
        => new(_root, _prefix, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix, scopeBindings: true, excluded: _excluded);

    public RouteGroupBuilder WithoutScopedBindings()
        => new(_root, _prefix, new List<Func<IServiceProvider, IMiddleware>>(_middlewares), _namePrefix, scopeBindings: false, excluded: _excluded);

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
