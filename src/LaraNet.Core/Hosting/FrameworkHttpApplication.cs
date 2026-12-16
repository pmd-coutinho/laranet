using LaraNet.Core.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.ObjectPool;

namespace LaraNet.Core.Hosting;

public sealed class FrameworkHttpApplication(IHttpKernel kernel) : IHttpApplication<DefaultHttpContext>
{
    private readonly ObjectPool<Request> _requestPool = new DefaultObjectPool<Request>(
        new RequestPooledObjectPolicy(),
        maximumRetained: Math.Max(64, Environment.ProcessorCount * 4));

    public DefaultHttpContext CreateContext(IFeatureCollection contextFeatures)
    {
        // Kestrel owns the reuse slot and supplies fresh features for each request.
        if (contextFeatures is not IHostContextContainer<DefaultHttpContext> container)
            return new DefaultHttpContext(contextFeatures);

        if (container.HostContext is not { } context)
            return container.HostContext = new DefaultHttpContext(contextFeatures);

        context.Initialize(contextFeatures);
        return context;
    }

    public Task ProcessRequestAsync(DefaultHttpContext context)
    {
        if (kernel is HttpKernel concreteKernel)
            return concreteKernel.ProcessHttpAsync(context, _requestPool);

        return ProcessFallbackAsync(context);
    }

    private async Task ProcessFallbackAsync(DefaultHttpContext context)
    {
        var request = _requestPool.Get();
        try
        {
            var aborted = context.RequestAborted;
            request.Initialize(context.Request, aborted);
            await kernel.HandleAsync(request, aborted, context.Response).ConfigureAwait(false);
        }
        finally
        {
            _requestPool.Return(request);
        }
    }

    public void DisposeContext(DefaultHttpContext context, Exception? exception)
        => context.Uninitialize();

    private sealed class RequestPooledObjectPolicy : PooledObjectPolicy<Request>
    {
        public override Request Create() => new();

        public override bool Return(Request obj)
        {
            obj.Reset();
            return true;
        }
    }
}
