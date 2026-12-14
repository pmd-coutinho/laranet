using System.ComponentModel;

namespace LaraNet.Core.Http;

/// <summary>Composes middleware around a handler. Used by the router and by generated dispatchers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MiddlewareChain
{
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
            pipeline = request => factory(request.Services).HandleAsync(request, next);
        }

        return pipeline;
    }
}
