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
    // Null unless services.AddWeb() ran: an API-only application takes exactly the pre-M9 path.
    private readonly Web.WebOptions? _web;
    private readonly bool _hasWebRoutes;
    private readonly Web.IUnmatchedRequestHandler[] _unmatched;

    public HttpKernel(
        IServiceProvider rootServices,
        IRouter router,
        Func<IServiceProvider, IMiddleware>[]? globalMiddlewares = null)
    {
        _rootServices = rootServices;
        _router = router;
        _pipeline = MiddlewareChain.Build(globalMiddlewares ?? [], DispatchMatchedRouteAsync);
        _web = rootServices.GetService<Web.WebOptions>();
        _hasWebRoutes = _web is not null && router.Endpoints.Any(static e => e.IsWeb);
        _unmatched = rootServices.GetServices<Web.IUnmatchedRequestHandler>().ToArray();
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
                response = HttpExceptionRenderer.TryRender(error, out var rendered) ? rendered : ReportError(request, error);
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
                response = HttpExceptionRenderer.TryRender(error, out var rendered) ? rendered : ReportError(request, error);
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
        RouteParameterConstraint.BeginRequest();
        // A form POST may carry _method. Only checked when the application has web routes, with two string
        // comparisons that allocate nothing, so a JSON API request pays nothing measurable.
        if (_hasWebRoutes && request.Raw is { } raw && request.Method == "POST" &&
            Web.FormBinding.IsFormContentType(raw.ContentType))
            return DispatchFormPostAsync(request, raw);

        var match = _router.Match(request.Method, request.Path);
        if (!match.IsMatch)
            return DispatchUnmatchedAsync(request);

        request.CurrentRoute = match.Endpoint;
        request.RouteValues = match.Values;
        return match.Endpoint!.Pipeline(request);
    }

    /// <summary>
    /// Laravel's method spoofing: a web form POST with <c>_method</c> set to PUT, PATCH or DELETE is routed as that
    /// method, but only to a web route. An API route never sees a spoofed method, and an API form POST is not read.
    /// </summary>
    private async ValueTask<Response> DispatchFormPostAsync(Request request, HttpRequest raw)
    {
        var post = _router.Match("POST", request.Path);
        if (!(post.IsMatch && !post.Endpoint!.IsWeb) && HasWebRouteForSpoofing(request.Path))
        {
            IFormCollection? form = null;
            try
            {
                form = await Web.FormBinding.ReadRawAsync(raw, _web!, request.Aborted).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidDataException or BadHttpRequestException or IOException or InvalidOperationException)
            {
                // Unreadable, too large or a content type the form reader refuses: route as POST. The CSRF check reads
                // the form again and answers 413 or 400.
            }

            if (form is not null && form.TryGetValue("_method", out var values) && values.Count == 1 &&
                SpoofableMethod(values[0]) is { } method &&
                _router.Match(method, request.Path) is { IsMatch: true } spoofed && spoofed.Endpoint!.IsWeb)
            {
                request.OverrideMethod(method);
                request.CurrentRoute = spoofed.Endpoint;
                request.RouteValues = spoofed.Values;
                return await spoofed.Endpoint.Pipeline(request).ConfigureAwait(false);
            }
        }

        if (!post.IsMatch)
            return await DispatchUnmatchedAsync(request).ConfigureAwait(false);
        request.CurrentRoute = post.Endpoint;
        request.RouteValues = post.Values;
        return await post.Endpoint!.Pipeline(request).ConfigureAwait(false);
    }

    private bool HasWebRouteForSpoofing(string path)
        => _router.Match("PUT", path) is { IsMatch: true } put && put.Endpoint!.IsWeb ||
           _router.Match("PATCH", path) is { IsMatch: true } patch && patch.Endpoint!.IsWeb ||
           _router.Match("DELETE", path) is { IsMatch: true } delete && delete.Endpoint!.IsWeb;

    private static string? SpoofableMethod(string? value)
    {
        if (string.Equals(value, "PUT", StringComparison.OrdinalIgnoreCase)) return "PUT";
        if (string.Equals(value, "PATCH", StringComparison.OrdinalIgnoreCase)) return "PATCH";
        if (string.Equals(value, "DELETE", StringComparison.OrdinalIgnoreCase)) return "DELETE";
        return null;
    }

    /// <summary>
    /// No route matched: static files and the Vite dev proxy get a chance, then a browser navigation (Accept: text/html)
    /// in an application with web routes gets the HTML 404 page. Everything else keeps the plain-text 404.
    /// </summary>
    private ValueTask<Response> DispatchUnmatchedAsync(Request request)
    {
        if (_unmatched.Length == 0 && !_hasWebRoutes && _router is not RadixRouter)
            return ValueTask.FromResult(CachedNotFound);
        return DispatchUnmatchedSlowAsync(request);
    }

    private async ValueTask<Response> DispatchUnmatchedSlowAsync(Request request)
    {
        foreach (var handler in _unmatched)
        {
            if (await handler.TryHandleAsync(request).ConfigureAwait(false) is { } handled)
                return handled;
        }

        if (_router is RadixRouter radix)
        {
            if (request.Method is "GET" or "HEAD" && radix.MatchFallback(request.Path) is { Endpoint: { } fallback } match)
            {
                request.CurrentRoute = fallback;
                request.RouteValues = match.Values;
                return await fallback.Pipeline(request).ConfigureAwait(false);
            }
            if (radix.GetAllowedMethods(request.Path, request.Method != "OPTIONS") is { } allow)
            {
                if (request.Method == "OPTIONS") return Response.Empty(200).WithHeader("Allow", allow);
                var path = request.Path == "/" ? "/" : request.Path.Trim('/');
                var message = $"The {request.Method} method is not supported for route {path}. Supported methods: {allow}.";
                var response = _hasWebRoutes && Web.WebRequests.AcceptsHtml(request) && !Web.WebRequests.ExpectsJson(request)
                    ? await Web.HtmlErrorPagesExtensions.RenderPageAsync(request.Services.GetRequiredService<Web.IHtmlErrorPages>(), 405, request, message).ConfigureAwait(false)
                    : Response.Json(new System.Text.Json.Nodes.JsonObject { ["message"] = message }, JsonEncodingOptions.Default, 405);
                return response.WithHeader("Allow", allow);
            }
        }

        if (_hasWebRoutes && request.Method is "GET" or "HEAD" && Web.WebRequests.AcceptsHtml(request))
            return await Web.HtmlErrorPagesExtensions.RenderPageAsync(request.Services.GetRequiredService<Web.IHtmlErrorPages>(), 404, request, null).ConfigureAwait(false);
        return CachedNotFound;
    }
}
