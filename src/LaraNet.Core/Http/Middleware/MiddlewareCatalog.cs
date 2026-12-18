using System.Runtime.CompilerServices;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// Builds the middleware an alias names, from the parameters after the colon (<c>throttle:60,1</c> gives
/// <c>["60", "1"]</c>; no colon gives an empty array). Called once, when the route is mapped.
/// </summary>
public delegate Func<IServiceProvider, IMiddleware> MiddlewareAliasFactory(string[] parameters);

/// <summary>Marks Laravel's <c>AuthenticatesRequests</c> contract, for middleware priority (the <c>auth</c> middleware).</summary>
public interface IAuthenticatesRequests;

/// <summary>Marks Laravel's <c>AuthenticatesSessions</c> contract, for middleware priority (<c>auth.session</c>).</summary>
public interface IAuthenticatesSessions;

/// <summary>Marks Laravel's <c>Authorize</c> middleware, for middleware priority (<c>can</c>).</summary>
public interface IAuthorizesRequests;

/// <summary>
/// Laravel's middleware aliases, groups and priority (<c>Illuminate\Foundation\Configuration\Middleware</c>,
/// <c>MiddlewareNameResolver</c> and <c>SortedMiddleware</c>). Routes name middleware by string
/// (<c>router.Middleware("auth", "throttle:60,1")</c>); the names are resolved, their parameters parsed and the
/// route's middleware sorted by priority once, when the route is mapped, never per request.
/// </summary>
public sealed class MiddlewareCatalog
{
    private readonly Dictionary<string, MiddlewareAliasFactory> _aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Func<IServiceProvider, IMiddleware>>> _groups = new(StringComparer.Ordinal);
    private readonly List<Type> _priority = [];

    /// <summary>A catalog with Laravel's default aliases, the <c>web</c> and <c>api</c> groups and the default priority.</summary>
    public MiddlewareCatalog() => DefaultMiddleware.Configure(this);

    private MiddlewareCatalog(bool empty)
    {
        _ = empty;
    }

    /// <summary>A catalog with no aliases, groups or priority.</summary>
    public static MiddlewareCatalog Empty() => new(empty: true);

    /// <summary>The catalog of a router that was not given one (Laravel's defaults).</summary>
    internal static MiddlewareCatalog Default { get; } = new();

    /// <summary>The aliases, by name.</summary>
    public IReadOnlyCollection<string> Aliases => _aliases.Keys;

    /// <summary>The group names.</summary>
    public IReadOnlyCollection<string> Groups => _groups.Keys;

    /// <summary>The priority list (Laravel's <c>$middlewarePriority</c>), most urgent first.</summary>
    public IReadOnlyList<Type> Priority => _priority;

    /// <summary><c>$middleware-&gt;alias([...])</c>: a parameterised alias.</summary>
    public MiddlewareCatalog Alias(string name, MiddlewareAliasFactory factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(factory);
        if (name.Contains(':'))
            throw new ArgumentException("An alias name cannot contain ':', which separates its parameters.", nameof(name));
        _aliases[name] = factory;
        return this;
    }

    /// <summary>An alias for a middleware without parameters (parameters given to it are ignored, as PHP ignores extra arguments).</summary>
    public MiddlewareCatalog Alias(string name, Func<IServiceProvider, IMiddleware> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return Alias(name, _ => factory);
    }

    /// <summary>An alias for <typeparamref name="TMiddleware"/>, resolved from the container (register it yourself).</summary>
    public MiddlewareCatalog Alias<TMiddleware>(string name) where TMiddleware : class, IMiddleware
        => Alias(name, MiddlewareFactory.For<TMiddleware>());

    /// <summary>True when <paramref name="name"/> is an alias.</summary>
    public bool HasAlias(string name) => _aliases.ContainsKey(name);

    /// <summary><c>$middleware-&gt;group(name, [...])</c>: defines or replaces a group. Entries are middleware or <see cref="RouteMiddleware.Named"/> names.</summary>
    public MiddlewareCatalog Group(string name, params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _groups[name] = [.. middleware];
        return this;
    }

    /// <summary>Defines or replaces a group from names (<c>['auth', 'throttle:api']</c>).</summary>
    public MiddlewareCatalog Group(string name, params string[] middleware)
        => Group(name, middleware.Select(static m => RouteMiddleware.Named(m)).ToArray());

    /// <summary>True when <paramref name="name"/> is a group.</summary>
    public bool HasGroup(string name) => _groups.ContainsKey(name);

    /// <summary><c>appendToGroup</c>.</summary>
    public MiddlewareCatalog AppendToGroup(string group, params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        GroupList(group).AddRange(middleware);
        return this;
    }

    /// <summary><c>prependToGroup</c>.</summary>
    public MiddlewareCatalog PrependToGroup(string group, params Func<IServiceProvider, IMiddleware>[] middleware)
    {
        GroupList(group).InsertRange(0, middleware);
        return this;
    }

    /// <summary><c>removeFromGroup</c>: removes every entry of <typeparamref name="TMiddleware"/>.</summary>
    public MiddlewareCatalog RemoveFromGroup<TMiddleware>(string group) where TMiddleware : class, IMiddleware
    {
        GroupList(group).RemoveAll(static f => MiddlewareFactory.PriorityTypeOf(f) == typeof(TMiddleware));
        return this;
    }

    /// <summary><c>replaceInGroup</c>.</summary>
    public MiddlewareCatalog ReplaceInGroup<TMiddleware>(string group, Func<IServiceProvider, IMiddleware> replacement) where TMiddleware : class, IMiddleware
    {
        var list = GroupList(group);
        for (var i = 0; i < list.Count; i++)
        {
            if (MiddlewareFactory.PriorityTypeOf(list[i]) == typeof(TMiddleware))
                list[i] = replacement;
        }
        return this;
    }

    private List<Func<IServiceProvider, IMiddleware>> GroupList(string group)
    {
        if (!_groups.TryGetValue(group, out var list))
            _groups[group] = list = [];
        return list;
    }

    /// <summary><c>$middleware-&gt;priority([...])</c>: replaces the priority list. Interfaces and base classes match their implementations.</summary>
    public MiddlewareCatalog SetPriority(params Type[] priority)
    {
        _priority.Clear();
        _priority.AddRange(priority);
        return this;
    }

    /// <summary><c>prependToPriorityList(before, prepend)</c>: puts <paramref name="prepend"/> just before <paramref name="before"/>.</summary>
    public MiddlewareCatalog PrependToPriorityList(Type before, Type prepend)
    {
        var index = _priority.IndexOf(before);
        if (index < 0)
            _priority.Add(prepend);
        else
            _priority.Insert(index, prepend);
        return this;
    }

    /// <summary><c>appendToPriorityList(after, append)</c>: puts <paramref name="append"/> just after <paramref name="after"/>.</summary>
    public MiddlewareCatalog AppendToPriorityList(Type after, Type append)
    {
        var index = _priority.IndexOf(after);
        if (index < 0)
            _priority.Add(append);
        else
            _priority.Insert(index + 1, append);
        return this;
    }

    /// <summary>
    /// Resolves one name, as <c>MiddlewareNameResolver::resolve</c> does: a group expands (recursively, its entries
    /// in order), an alias is built with its parameters (<c>name:a,b</c>). An unknown name throws, as Laravel's
    /// container does ("Target class [name] does not exist.").
    /// </summary>
    public IReadOnlyList<Func<IServiceProvider, IMiddleware>> Resolve(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var result = new List<Func<IServiceProvider, IMiddleware>>();
        Resolve(name, result, depth: 0);
        return result;
    }

    private void Resolve(string name, List<Func<IServiceProvider, IMiddleware>> result, int depth)
    {
        if (depth > 32)
            throw new InvalidOperationException($"Middleware group [{name}] refers to itself.");
        if (_groups.TryGetValue(name, out var group))
        {
            foreach (var entry in group)
            {
                if (RouteMiddleware.NamesOf(entry) is { } names)
                {
                    foreach (var inner in names)
                        Resolve(inner, result, depth + 1);
                }
                else
                {
                    result.Add(entry);
                }
            }
            return;
        }

        var (alias, parameters) = Parse(name);
        if (!_aliases.TryGetValue(alias, out var factory))
            throw new InvalidOperationException($"Target class [{alias}] does not exist. Middleware names must be aliases or groups registered in WithMiddleware (m.Alias(...), m.Group(...)).");
        var built = factory(parameters);
        MiddlewareFactory.SetDisplayName(built, name);
        result.Add(built);
    }

    /// <summary>
    /// Splits <c>name:param1,param2</c> as Laravel does: the name ends at the first colon; the rest is split on commas
    /// (<c>explode(',', ...)</c>, so empty parameters are kept): <c>name:</c> has one empty parameter, as
    /// <c>Pipeline::parsePipeString</c> gives it.
    /// </summary>
    public static (string Name, string[] Parameters) Parse(string middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        var colon = middleware.IndexOf(':');
        if (colon < 0)
            return (middleware, []);
        var parameters = middleware[(colon + 1)..];
        return (middleware[..colon], parameters.Split(','));
    }

    /// <summary>
    /// What a route runs, in order: names expanded, duplicates removed (<c>Router::uniqueMiddleware</c>: the same
    /// middleware factory or the same name only once), then sorted by priority (<c>SortedMiddleware</c>).
    /// </summary>
    public Func<IServiceProvider, IMiddleware>[] Prepare(IReadOnlyList<Func<IServiceProvider, IMiddleware>> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        var expanded = new List<Func<IServiceProvider, IMiddleware>>(middleware.Count);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in middleware)
        {
            if (RouteMiddleware.NamesOf(entry) is { } names)
            {
                foreach (var name in names)
                {
                    // Laravel removes duplicate names before it resolves them.
                    if (seenNames.Add(name))
                        expanded.AddRange(Resolve(name));
                }
            }
            else
            {
                expanded.Add(entry);
            }
        }
        return Sort(Unique(expanded)).ToArray();
    }

    private static List<Func<IServiceProvider, IMiddleware>> Unique(List<Func<IServiceProvider, IMiddleware>> middleware)
    {
        var seen = new HashSet<Func<IServiceProvider, IMiddleware>>(ReferenceEqualityComparer.Instance);
        var unique = new List<Func<IServiceProvider, IMiddleware>>(middleware.Count);
        foreach (var entry in middleware)
        {
            if (seen.Add(entry))
                unique.Add(entry);
        }
        return unique;
    }

    /// <summary>
    /// <c>SortedMiddleware::sortMiddleware</c>: walks the list and, when a middleware with priority comes after one
    /// of lower priority, moves it just before that one and starts again. Middleware without priority keep their
    /// places relative to each other.
    /// </summary>
    public List<Func<IServiceProvider, IMiddleware>> Sort(List<Func<IServiceProvider, IMiddleware>> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        if (_priority.Count == 0)
            return middleware;
        var list = new List<Func<IServiceProvider, IMiddleware>>(middleware);
        for (var guard = 0; guard < 10_000; guard++)
        {
            var lastIndex = 0;
            int? lastPriority = null;
            var moved = false;
            for (var index = 0; index < list.Count; index++)
            {
                if (PriorityIndex(list[index]) is not { } priority)
                    continue;
                if (lastPriority is { } previous && priority < previous)
                {
                    var item = list[index];
                    list.RemoveAt(index);
                    list.Insert(lastIndex, item);
                    moved = true;
                    break;
                }
                lastIndex = index;
                lastPriority = priority;
            }
            if (!moved)
                return list;
        }
        return list;
    }

    private int? PriorityIndex(Func<IServiceProvider, IMiddleware> factory)
    {
        if (MiddlewareFactory.PriorityTypeOf(factory) is not { } type)
            return null;
        for (var i = 0; i < _priority.Count; i++)
        {
            if (_priority[i] == type || _priority[i].IsAssignableFrom(type))
                return i;
        }
        return null;
    }

    /// <summary>A copy, so an application's changes do not reach the shared defaults.</summary>
    internal MiddlewareCatalog Clone()
    {
        var copy = Empty();
        foreach (var (name, factory) in _aliases)
            copy._aliases[name] = factory;
        foreach (var (name, list) in _groups)
            copy._groups[name] = [.. list];
        copy._priority.AddRange(_priority);
        return copy;
    }
}

/// <summary>
/// Middleware referred to by name, for routes and groups: <c>router.Get("/", handler, RouteMiddleware.Named("auth"))</c>
/// is Laravel's <c>Route::get('/', ...)-&gt;middleware('auth')</c>. The router resolves the names against its
/// <see cref="MiddlewareCatalog"/> when the route is mapped.
/// </summary>
public static class RouteMiddleware
{
    private static readonly ConditionalWeakTable<Func<IServiceProvider, IMiddleware>, string[]> Names = new();

    /// <summary>A placeholder for the named middleware (aliases with parameters, or groups), expanded when the route is mapped.</summary>
    public static Func<IServiceProvider, IMiddleware> Named(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        foreach (var name in names)
            ArgumentException.ThrowIfNullOrEmpty(name, nameof(names));
        string[] copy = [.. names];
        // Captures the names: a static lambda would be one cached delegate shared by every placeholder.
        Func<IServiceProvider, IMiddleware> placeholder = _ =>
            throw new InvalidOperationException($"Named middleware [{string.Join(", ", copy)}] is resolved when its route is mapped; it cannot run on its own.");
        Names.AddOrUpdate(placeholder, copy);
        return placeholder;
    }

    /// <summary>The names a placeholder from <see cref="Named"/> stands for, or null for real middleware.</summary>
    internal static string[]? NamesOf(Func<IServiceProvider, IMiddleware> factory)
        => Names.TryGetValue(factory, out var names) ? names : null;

    internal static bool HasNames(IReadOnlyList<Func<IServiceProvider, IMiddleware>> middleware)
    {
        foreach (var entry in middleware)
        {
            if (Names.TryGetValue(entry, out _))
                return true;
        }
        return false;
    }
}
