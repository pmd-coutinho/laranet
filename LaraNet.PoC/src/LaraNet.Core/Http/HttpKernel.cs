using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Logging;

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
    private static readonly Response CachedServerError = Response.Json(
        new RequestError("Internal Server Error"), RequestJsonContext.Default.RequestError, 500).Freeze();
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
        try
        {
            Response response;
            try
            {
                response = await _pipeline(request).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                response = CachedClientClosed;
            }
            catch (Exception error)
            {
                response = ReportError(request, error);
            }

            // Deferred JSON and custom writers may still need scoped services. A failed
            // write must propagate to Kestrel, since headers may already be committed.
            if (output is not null)
                await response.WriteToAsync(output, ct).ConfigureAwait(false);

            return response;
        }
        finally
        {
            request.Services = default!;
        }
    }

    internal async Task ProcessHttpAsync(DefaultHttpContext context, ObjectPool<Request> requestPool)
    {
        var request = requestPool.Get();
        try
        {
            var ct = context.RequestAborted;
            request.Initialize(context.Request, ct);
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
            catch (Exception error)
            {
                response = ReportError(request, error);
            }

            await response.WriteToAsync(context.Response, ct).ConfigureAwait(false);
        }
        finally
        {
            requestPool.Return(request);
        }
    }

    private static Response ReportError(Request request, Exception error)
    {
        var correlationId = request.Header("X-Correlation-Id");
        if (string.IsNullOrEmpty(correlationId) || correlationId.Length > 128 ||
            correlationId.AsSpan().ContainsAnyExceptInRange('!', '~'))
            correlationId = request.Raw?.HttpContext.TraceIdentifier ?? Guid.NewGuid().ToString("N");

        var logger = request.Services.GetService<ILogger<HttpKernel>>();
        if (logger is not null)
            logger.LogError(error, "Unhandled request failure {CorrelationId}", correlationId);
        else
            Console.Error.WriteLine($"Unhandled request failure {correlationId} {error}");

        return CachedServerError.WithHeader("X-Correlation-Id", correlationId);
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
