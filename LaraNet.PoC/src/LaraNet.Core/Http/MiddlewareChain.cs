namespace LaraNet.Core.Http;

internal static class MiddlewareChain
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
