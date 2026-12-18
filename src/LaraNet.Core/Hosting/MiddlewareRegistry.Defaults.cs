using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Hosting;

/// <summary>
/// M25: what <c>-&gt;withMiddleware(function (Middleware $middleware) { ... })</c> configures in Laravel: the global
/// stack (defaults, prepends, appends, removals, replacements and their options) and the route middleware aliases,
/// groups and priority.
/// </summary>
internal sealed class GlobalMiddlewareStack
{
    private MiddlewareCatalog? _catalog;

    /// <summary>The application's catalog: the shared defaults until the application changes one.</summary>
    public MiddlewareCatalog Catalog => _catalog ?? MiddlewareCatalog.Default;

    public MiddlewareCatalog MutableCatalog => _catalog ??= MiddlewareCatalog.Default.Clone();

    public List<Func<IServiceProvider, IMiddleware>> Prepended { get; } = [];
    public List<Func<IServiceProvider, IMiddleware>>? Use { get; set; }
    public HashSet<Type> Removed { get; } = [];
    public Dictionary<Type, Func<IServiceProvider, IMiddleware>> Replaced { get; } = [];

    public List<string>? ProxiesAt { get; set; }
    public TrustedHeaders ProxyHeaders { get; set; } = TrustedHeaders.LaravelDefault;
    public List<string>? HostsAt { get; set; }
    public bool TrustHostsEnabled { get; set; }
    public bool TrustHostsSubdomains { get; set; } = true;
    public List<string> TrimExcept { get; } = [];
    public List<Func<Request, bool>> TrimSkip { get; } = [];
    public List<Func<Request, bool>> ConvertSkip { get; } = [];
    public List<Func<Request, bool>> CorsSkip { get; } = [];
    public long? PostSize { get; set; }
    public List<string> CsrfExcept { get; } = [];

    /// <summary>Options that live in other services: the CSRF exceptions in <see cref="WebOptions"/>.</summary>
    public void ConfigureServices(IServiceCollection services)
    {
        if (CsrfExcept.Count == 0)
            return;
        if (services.FirstOrDefault(static d => d.ServiceType == typeof(WebOptions))?.ImplementationInstance is WebOptions web)
        {
            foreach (var path in CsrfExcept)
                web.CsrfExcept.Add(path);
        }
        else
        {
            services.AddWeb(options =>
            {
                foreach (var path in CsrfExcept)
                    options.CsrfExcept.Add(path);
            });
        }
    }

    /// <summary>The application's own global middleware, for startup validation.</summary>
    public Func<IServiceProvider, IMiddleware>[] UserMiddleware(List<Func<IServiceProvider, IMiddleware>> appended)
        => Use is { } use ? [.. Prepended, .. use, .. appended] : [.. Prepended, .. appended];

    /// <summary>
    /// <c>Middleware::getGlobalMiddleware</c>: the defaults (or <c>use([...])</c>), less removals, with replacements,
    /// between the prepends and the appends. The framework's middleware are built once here.
    /// </summary>
    public Func<IServiceProvider, IMiddleware>[] Compose(
        IServiceProvider services, Func<IServiceProvider, IMiddleware>? maintenance, List<Func<IServiceProvider, IMiddleware>> appended)
    {
        var middle = new List<(Type? Type, Func<IServiceProvider, IMiddleware> Factory)>();
        if (Use is { } use)
        {
            middle.AddRange(use.Select(static f => (MiddlewareFactory.PriorityTypeOf(f), f)));
            if (maintenance is not null)
                middle.Insert(0, (typeof(Maintenance.PreventRequestsDuringMaintenance), maintenance));
        }
        else
        {
            middle.Add(Instance(ValidatePathEncoding.Instance));
            middle.Add(Instance(new TrustProxies(ProxiesAt, ProxyHeaders)));
            // After TrustProxies, unlike Laravel's list: Symfony checks the host whenever it is read, so a trusted
            // proxy's X-Forwarded-Host is checked too. Checking once, after the proxy is known, does the same.
            if (TrustHostsEnabled)
                middle.Add(Instance(TrustHosts.FromServices(services, HostsAt, TrustHostsSubdomains)));
            middle.Add(Instance(HandleCors.FromServices(services, CorsSkip)));
            if (maintenance is not null)
                middle.Add((typeof(Maintenance.PreventRequestsDuringMaintenance), maintenance));
            middle.Add(Instance(PostSize is { } postSize ? new ValidatePostSize(postSize) : new ValidatePostSize()));
            middle.Add(Instance(new TrimStrings(TrimExcept, TrimSkip)));
            middle.Add(Instance(new ConvertEmptyStringsToNull(ConvertSkip)));
        }

        // array_diff(array_unique(array_merge(prepends, middleware, appends)), removals): removals reach every part.
        var result = new List<Func<IServiceProvider, IMiddleware>>();
        foreach (var factory in Prepended.Concat(middle.Select(m => m.Type is { } t && Replaced.TryGetValue(t, out var r) ? r : m.Factory)).Concat(appended))
        {
            if (MiddlewareFactory.PriorityTypeOf(factory) is { } type && Removed.Contains(type))
                continue;
            if (!result.Contains(factory))
                result.Add(factory);
        }
        return [.. result];
    }

    private static (Type?, Func<IServiceProvider, IMiddleware>) Instance<TMiddleware>(TMiddleware middleware) where TMiddleware : class, IMiddleware
    {
        Func<IServiceProvider, IMiddleware> factory = _ => middleware;
        return (typeof(TMiddleware), MiddlewareFactory.Tag(factory, typeof(TMiddleware)));
    }
}

public sealed partial class MiddlewareRegistry
{
    private GlobalMiddlewareStack? _stack;

    internal MiddlewareRegistry(
        List<Func<IServiceProvider, IMiddleware>> globalMiddlewares,
        List<Action<IServiceCollection>> serviceConfigurators,
        GlobalMiddlewareStack stack) : this(globalMiddlewares, serviceConfigurators) => _stack = stack;

    private GlobalMiddlewareStack Stack => _stack ??= new GlobalMiddlewareStack();

    private List<Func<IServiceProvider, IMiddleware>> Appended => globalMiddlewares;

    /// <summary>Laravel's <c>$middleware-&gt;append(...)</c>: after the default global stack (as <see cref="Use{TMiddleware}"/>).</summary>
    public MiddlewareRegistry Append(params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        Appended.AddRange(middleware);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;prepend(...)</c>: before the default global stack.</summary>
    public MiddlewareRegistry Prepend(params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        Stack.Prepended.AddRange(middleware);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;prepend(Middleware::class)</c> for a middleware the container builds per request.</summary>
    public MiddlewareRegistry Prepend<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>() where TMiddleware : class, IMiddleware
    {
        serviceConfigurators.Add(static s => s.AddScoped<TMiddleware>());
        Stack.Prepended.Add(MiddlewareFactory.For<TMiddleware>());
        return this;
    }

    /// <summary>
    /// Laravel's <c>$middleware-&gt;use([...])</c>: replaces the default global stack. The maintenance check stays first
    /// unless the application turned it off (<c>WithoutMaintenanceMode()</c>).
    /// </summary>
    public MiddlewareRegistry UseOnly(params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        Stack.Use = [.. middleware];
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;remove(TrimStrings::class)</c>: drops a middleware from the global stack.</summary>
    public MiddlewareRegistry Remove<TMiddleware>() where TMiddleware : class, IMiddleware
    {
        Stack.Removed.Add(typeof(TMiddleware));
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;replace(Old::class, New::class)</c> in the global stack.</summary>
    public MiddlewareRegistry Replace<TMiddleware>(Func<IServiceProvider, IMiddleware> replacement) where TMiddleware : class, IMiddleware
    {
        ArgumentNullException.ThrowIfNull(replacement);
        Stack.Replaced[typeof(TMiddleware)] = replacement;
        return this;
    }

    /// <summary>
    /// Laravel's <c>$middleware-&gt;trustProxies(at: [...], headers: ...)</c>: the proxies whose <c>X-Forwarded-*</c>
    /// headers are believed. Addresses, CIDR ranges, or <c>*</c> for the calling peer (only behind a proxy that every
    /// request passes). Nothing is trusted by default.
    /// </summary>
    public MiddlewareRegistry TrustProxies(IEnumerable<string>? at = null, TrustedHeaders? headers = null)
    {
        if (at is not null)
            Stack.ProxiesAt = [.. at];
        if (headers is { } h)
            Stack.ProxyHeaders = h;
        return this;
    }

    /// <summary>
    /// Laravel's <c>$middleware-&gt;trustHosts(at: [...], subdomains: true)</c>: adds <c>TrustHosts</c>, which answers
    /// 404 to a host that is not the application's (<c>app.url</c>, and its subdomains) or one of <paramref name="at"/>
    /// (regular expressions, anchored): the <c>Host</c> header, or a trusted proxy's <c>X-Forwarded-Host</c> (it runs
    /// after <c>TrustProxies</c>). Off in the local and testing environments, as in Laravel.
    /// </summary>
    public MiddlewareRegistry TrustHosts(IEnumerable<string>? at = null, bool subdomains = true)
    {
        Stack.TrustHostsEnabled = true;
        Stack.HostsAt = at is null ? null : [.. at];
        Stack.TrustHostsSubdomains = subdomains;
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;trimStrings(except: [...])</c>: more keys (<c>Str::is</c> patterns) left untrimmed.</summary>
    public MiddlewareRegistry TrimStrings(IEnumerable<string>? except = null, IEnumerable<Func<Request, bool>>? skipWhen = null)
    {
        if (except is not null)
            Stack.TrimExcept.AddRange(except);
        if (skipWhen is not null)
            Stack.TrimSkip.AddRange(skipWhen);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;convertEmptyStringsToNull(except: [fn ($request) =&gt; ...])</c>.</summary>
    public MiddlewareRegistry ConvertEmptyStringsToNull(IEnumerable<Func<Request, bool>>? except = null)
    {
        if (except is not null)
            Stack.ConvertSkip.AddRange(except);
        return this;
    }

    /// <summary><c>HandleCors::skipWhen(...)</c>: requests that get no CORS handling.</summary>
    public MiddlewareRegistry SkipCorsWhen(Func<Request, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Stack.CorsSkip.Add(callback);
        return this;
    }

    /// <summary>
    /// <c>ValidatePostSize</c>'s limit in bytes (PHP's <c>post_max_size</c>): a request whose <c>Content-Length</c> is
    /// larger gets 413 before its body is read, and the server's limit for the request is lowered to it, so a chunked
    /// body stops at the limit. Without this call the server's own limit applies and is never changed; 0 turns the
    /// check off.
    /// </summary>
    public MiddlewareRegistry ValidatePostSize(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        Stack.PostSize = maxBytes;
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;validateCsrfTokens(except: [...])</c>: paths the CSRF check skips.</summary>
    public MiddlewareRegistry ValidateCsrfTokens(IEnumerable<string> except)
    {
        ArgumentNullException.ThrowIfNull(except);
        Stack.CsrfExcept.AddRange(except);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;alias([...])</c>: a name for route middleware, with string parameters.</summary>
    public MiddlewareRegistry Alias(string name, MiddlewareAliasFactory factory)
    {
        Stack.MutableCatalog.Alias(name, factory);
        return this;
    }

    /// <summary>An alias for middleware that takes no parameters.</summary>
    public MiddlewareRegistry Alias(string name, Func<IServiceProvider, IMiddleware> factory)
    {
        Stack.MutableCatalog.Alias(name, factory);
        return this;
    }

    /// <summary>An alias for a middleware type the container builds (register it, for example with <see cref="Use{TMiddleware}"/>'s services).</summary>
    public MiddlewareRegistry Alias<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(string name) where TMiddleware : class, IMiddleware
    {
        serviceConfigurators.Add(static s => s.AddScoped<TMiddleware>());
        Stack.MutableCatalog.Alias<TMiddleware>(name);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;group('name', [...])</c>.</summary>
    public MiddlewareRegistry Group(string name, params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        Stack.MutableCatalog.Group(name, middleware);
        return this;
    }

    /// <summary>A group of middleware names (<c>['auth', 'throttle:60,1']</c>).</summary>
    public MiddlewareRegistry Group(string name, params string[] middleware)
    {
        Stack.MutableCatalog.Group(name, middleware);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;appendToGroup(...)</c>.</summary>
    public MiddlewareRegistry AppendToGroup(string group, params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        Stack.MutableCatalog.AppendToGroup(group, middleware);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;prependToGroup(...)</c>.</summary>
    public MiddlewareRegistry PrependToGroup(string group, params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        Stack.MutableCatalog.PrependToGroup(group, middleware);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;removeFromGroup(...)</c>.</summary>
    public MiddlewareRegistry RemoveFromGroup<TMiddleware>(string group) where TMiddleware : class, IMiddleware
    {
        Stack.MutableCatalog.RemoveFromGroup<TMiddleware>(group);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;replaceInGroup(...)</c>.</summary>
    public MiddlewareRegistry ReplaceInGroup<TMiddleware>(string group, Func<IServiceProvider, IMiddleware> replacement) where TMiddleware : class, IMiddleware
    {
        Stack.MutableCatalog.ReplaceInGroup<TMiddleware>(group, replacement);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;web(append: [...], prepend: [...])</c>.</summary>
    public MiddlewareRegistry Web(IEnumerable<Func<IServiceProvider, IMiddleware>>? append = null, IEnumerable<Func<IServiceProvider, IMiddleware>>? prepend = null)
        => ModifyGroup("web", append, prepend);

    /// <summary>Laravel's <c>$middleware-&gt;api(append: [...], prepend: [...])</c>.</summary>
    public MiddlewareRegistry Api(IEnumerable<Func<IServiceProvider, IMiddleware>>? append = null, IEnumerable<Func<IServiceProvider, IMiddleware>>? prepend = null)
        => ModifyGroup("api", append, prepend);

    private MiddlewareRegistry ModifyGroup(string group, IEnumerable<Func<IServiceProvider, IMiddleware>>? append, IEnumerable<Func<IServiceProvider, IMiddleware>>? prepend)
    {
        if (prepend is not null)
            Stack.MutableCatalog.PrependToGroup(group, [.. prepend]);
        if (append is not null)
            Stack.MutableCatalog.AppendToGroup(group, [.. append]);
        return this;
    }

    /// <summary>
    /// Laravel's <c>$middleware-&gt;statefulApi()</c>: Sanctum's <c>EnsureFrontendRequestsAreStateful</c> first in the
    /// <c>api</c> group, so the application's own SPA authenticates with the session cookie. Needs <c>services.AddSanctum()</c>.
    /// </summary>
    public MiddlewareRegistry StatefulApi()
    {
        Stack.MutableCatalog.PrependToGroup("api", Auth.Requires.Stateful());
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;throttleApi('api')</c>: <c>throttle:api</c> appended to the <c>api</c> group.</summary>
    public MiddlewareRegistry ThrottleApi(string limiter = "api")
    {
        Stack.MutableCatalog.AppendToGroup("api", Cache.Throttle.FromParameters([limiter]));
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;priority([...])</c>: replaces the priority list.</summary>
    public MiddlewareRegistry Priority(params Type[] priority)
    {
        Stack.MutableCatalog.SetPriority(priority);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;prependToPriorityList(before: ..., prepend: ...)</c>.</summary>
    public MiddlewareRegistry PrependToPriorityList(Type before, Type prepend)
    {
        Stack.MutableCatalog.PrependToPriorityList(before, prepend);
        return this;
    }

    /// <summary>Laravel's <c>$middleware-&gt;appendToPriorityList(after: ..., append: ...)</c>.</summary>
    public MiddlewareRegistry AppendToPriorityList(Type after, Type append)
    {
        Stack.MutableCatalog.AppendToPriorityList(after, append);
        return this;
    }

    /// <summary>The aliases, groups and priority directly (<see cref="MiddlewareCatalog"/>).</summary>
    public MiddlewareCatalog Catalog => Stack.MutableCatalog;
}
