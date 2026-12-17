using System.ComponentModel;

namespace LaraNet.Core.Http;

/// <summary>Composes middleware around a handler. Used by the router and by generated dispatchers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MiddlewareChain
{
    /// <summary>
    /// The cached factory for <typeparamref name="TMiddleware"/>, which records the middleware's type. Generated
    /// dispatchers use it for <c>[Middleware&lt;T&gt;]</c>, so the route listing and M19's
    /// <c>WithoutMiddleware&lt;T&gt;()</c> can name the middleware; it costs the same as a static lambda.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> Factory<TMiddleware>() where TMiddleware : class, IMiddleware
        => MiddlewareFactory.For<TMiddleware>();

    // Compose once at registration. Only the factories and continuations are shared.
    public static NextMiddleware Build(
        Func<IServiceProvider, IMiddleware>[] factories,
        NextMiddleware terminal)
    {
        var pipeline = terminal;
        for (var i = factories.Length - 1; i >= 0; i--)
        {
            var factory = factories[i];
            var next = pipeline;
            // M19: TestingHooks.On is false outside tests (two static reads per middleware) and the constant false in trimmed output.
            var type = MiddlewareFactory.TypeOf(factory);
            pipeline = request => (type != null && request.CurrentRoute?.ExcludedMiddleware?.Contains(type) == true)
                || (TestingHooks.On && TestingHooks.Skips(request, factory))
                ? next(request)
                : factory(request.Services).HandleAsync(request, next);
        }

        return pipeline;
    }
}
