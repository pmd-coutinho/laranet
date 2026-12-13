using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.ObjectPool;

namespace LaraNet.Core.Http;

public interface IHttpKernel
{
    ValueTask<Response> HandleAsync(Request request, CancellationToken ct, HttpResponse? output = null);
}

/// <summary>
/// Central request lifecycle orchestrator (Onion Architecture):
///   1. Per-request DI scope + top-level exception boundary
///   2. Global middleware pipeline
///   3. Radix Tree route matching &amp; parameter extraction
///   4. Route-level middleware pipeline
///   5. Source-generated controller/action invocation
/// </summary>
public sealed class HttpKernel : IHttpKernel
{
    private static readonly Response CachedNotFound = Response.NotFound("404 Not Found").Freeze();
    private static readonly Response CachedServerError = Response.InternalServerError("500 Internal Server Error").Freeze();
    private static readonly Response CachedClientClosed = Response.Empty(499).Freeze();

    private readonly IServiceProvider _rootServices;
    private readonly IRouter _router;
    private readonly NextMiddleware _pipeline;

    public HttpKernel(
        IServiceProvider rootServices,
        IRouter router,
        Func<IServiceProvider, IMiddleware>[]? globalMiddlewares = null)
    {
        _rootServices = rootServices;
        _router = router;
        _pipeline = MiddlewareChain.Build(globalMiddlewares ?? [], DispatchMatchedRouteAsync);
    }

    public async ValueTask<Response> HandleAsync(Request request, CancellationToken ct, HttpResponse? output = null)
    {
        await using var scope = _rootServices.CreateAsyncScope();
        request.Services = scope.ServiceProvider;
        Response response;
        try
        {
            response = await _pipeline(request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            response = CachedClientClosed;
        }
        catch (Exception)
        {
            response = CachedServerError;
        }

        // Deferred JSON and custom writers may still need scoped services. A failed
        // write must propagate to Kestrel, since headers may already be committed.
        if (output is not null)
            await response.WriteToAsync(output, ct).ConfigureAwait(false);

        return response;
    }

    internal async Task ProcessHttpAsync(DefaultHttpContext context, ObjectPool<Request> requestPool)
    {
        var request = requestPool.Get();
        var ct = context.RequestAborted;
        request.Initialize(context.Request, ct);
        try
        {
            await using var scope = _rootServices.CreateAsyncScope();
            request.Services = scope.ServiceProvider;
            Response response;
            try
            {
                response = await _pipeline(request).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                response = CachedClientClosed;
            }
            catch (Exception)
            {
                response = CachedServerError;
            }

            await response.WriteToAsync(context.Response, ct).ConfigureAwait(false);
        }
        finally
        {
            requestPool.Return(request);
        }
    }

    private ValueTask<Response> DispatchMatchedRouteAsync(Request request)
    {
        var match = _router.Match(request.Method, request.Path);
        if (!match.IsMatch)
            return ValueTask.FromResult(CachedNotFound);

        request.RouteValues = match.Values;
        return match.Endpoint!.Pipeline(request);
    }
}
