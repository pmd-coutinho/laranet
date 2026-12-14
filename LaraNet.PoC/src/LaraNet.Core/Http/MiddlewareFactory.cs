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
