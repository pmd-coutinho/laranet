using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Http;

/// <summary>
/// One cached factory per middleware type, remembered so the route listing can name the middleware a
/// <c>Func&lt;IServiceProvider, IMiddleware&gt;</c> resolves. Invoking the factory costs the same as the
/// static lambda it replaces; the lookup table is read only when routes are listed.
/// </summary>
internal static class MiddlewareFactory
{
    private static readonly ConditionalWeakTable<Func<IServiceProvider, IMiddleware>, Type> Types = new();

    public static Func<IServiceProvider, IMiddleware> For<TMiddleware>() where TMiddleware : class, IMiddleware
        => Cache<TMiddleware>.Factory;

    /// <summary>The middleware type a factory from <see cref="For{TMiddleware}"/> resolves, or null for any other factory.</summary>
    public static Type? TypeOf(Func<IServiceProvider, IMiddleware> factory)
        => Types.TryGetValue(factory, out var type) ? type : null;

    // M25: the middleware type of a factory that builds its middleware itself (Requires.Auth, Throttle.With and the
    // aliases), for priority sorting only. TypeOf stays null for them, so the route listing names them as before.
    private static readonly ConditionalWeakTable<Func<IServiceProvider, IMiddleware>, Type> Tags = new();
    private static readonly ConditionalWeakTable<Func<IServiceProvider, IMiddleware>, string> DisplayNames = new();

    /// <summary>Records the type a hand-built factory produces, for middleware priority. Returns the factory.</summary>
    public static Func<IServiceProvider, IMiddleware> Tag(Func<IServiceProvider, IMiddleware> factory, Type type)
    {
        if (!Types.TryGetValue(factory, out _))
            Tags.AddOrUpdate(factory, type);
        return factory;
    }

    /// <summary>The middleware type for priority sorting: the cached factory's type, else the tagged one.</summary>
    public static Type? PriorityTypeOf(Func<IServiceProvider, IMiddleware> factory)
        => Types.TryGetValue(factory, out var type) ? type : Tags.TryGetValue(factory, out var tagged) ? tagged : null;

    /// <summary>
    /// M25: whether <paramref name="factory"/> builds a <paramref name="target"/> (or a subtype), by its registered type or
    /// its tag, so <c>WithoutMiddleware&lt;T&gt;()</c> also removes named and framework middleware, as Laravel's
    /// <c>withoutMiddleware</c> does.
    /// </summary>
    internal static bool Builds(Func<IServiceProvider, IMiddleware> factory, Type target)
        => PriorityTypeOf(factory) is { } type && target.IsAssignableFrom(type);

    /// <summary>The name a factory was resolved from (<c>throttle:60,1</c>), when it came from a middleware alias.</summary>
    public static string? DisplayNameOf(Func<IServiceProvider, IMiddleware> factory)
        => DisplayNames.TryGetValue(factory, out var name) ? name : null;

    internal static void SetDisplayName(Func<IServiceProvider, IMiddleware> factory, string name)
    {
        if (!Types.TryGetValue(factory, out _))
            DisplayNames.AddOrUpdate(factory, name);
    }

    private static class Cache<TMiddleware> where TMiddleware : class, IMiddleware
    {
        public static readonly Func<IServiceProvider, IMiddleware> Factory = Create();

        private static Func<IServiceProvider, IMiddleware> Create()
        {
            Func<IServiceProvider, IMiddleware> factory = static sp => sp.GetRequiredService<TMiddleware>();
            Types.AddOrUpdate(factory, typeof(TMiddleware));
            return factory;
        }
    }
}
