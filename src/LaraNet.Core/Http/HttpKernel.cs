using System.Diagnostics;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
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
    private static readonly Response CachedClientClosed = Response.Empty(499).Freeze();

    private readonly IServiceProvider _rootServices;
    private readonly IRouter _router;
    private readonly NextMiddleware _pipeline;
    // Null unless services.AddWeb() ran: an API-only application takes exactly the pre-M9 path.
    private readonly Web.WebOptions? _web;
    private readonly bool _hasWebRoutes;
    private readonly Web.IUnmatchedRequestHandler[] _unmatched;
    private readonly Web.ViteHmrProxy? _viteHmr;
    // M24: Laravel's exception handler: reports and renders what the pipeline throws.
    private readonly Exceptions.ExceptionHandler _exceptions;
    // M28: optional event dispatcher for RequestStarting/RequestHandled observability hooks.
    private readonly IEventDispatcher? _events;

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
        // M25: Vite's HMR WebSocket proxy, registered by AddVite outside production only.
        _viteHmr = rootServices.GetService<Web.ViteHmrProxy>();
        _exceptions = Exceptions.ExceptionHandler.For(rootServices);
        _events = rootServices.GetService<IEventDispatcher>();
        // M24: the flow that builds the kernel (and, through it, Kestrel's connections) starts with this application's
        // handler, so the per-request check below finds it already set and writes nothing: no allocation unless
        // several applications take turns in one flow.
        Exceptions.ExceptionHandler.Enter(_exceptions);
    }

    public async ValueTask<Response> HandleAsync(Request request, CancellationToken ct, HttpResponse? output = null)
    {
        Exceptions.ExceptionHandler.Enter(_exceptions);
        // M25: an empty Context for this request (once the application uses Context; nothing is written before).
        // An async method restores the caller's on return, so it never reaches the next request.
        Logging.Context.EnterRequest();
        await using var scope = _rootServices.CreateAsyncScope();
        request.Services = scope.ServiceProvider;
        request.InKernel = true;
        if (request.GetItem<object>(Auth.AuthRequestExtensions.UserItemKey) is not null)
            RequestContext.Set(request);
        var trackMetrics = LaraNetMetrics.HttpRequestDuration.Enabled || LaraNetMetrics.HttpRequestErrors.Enabled;
        var trackHandled = HasRealListeners<RequestHandled>();
        var startTs = (trackMetrics || trackHandled) ? Stopwatch.GetTimestamp() : 0;
        if (HasRealListeners<RequestStarting>())
            DispatchSafe(_events!, new RequestStarting(request));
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
                response = await HandleErrorAsync(request, error).ConfigureAwait(false);
            }

            // Deferred JSON and custom writers may still need scoped services. A failed
            // write must propagate to Kestrel, since headers may already be committed.
            if (output is not null)
                await response.WriteToAsync(output, ct).ConfigureAwait(false);

            var elapsed = (trackMetrics || trackHandled) ? Stopwatch.GetElapsedTime(startTs) : TimeSpan.Zero;
            if (trackMetrics)
                LaraNetMetrics.RecordHttpRequest(request.Method, request.CurrentRoute?.Template ?? "unmatched", response.StatusCode, elapsed.TotalMilliseconds);
            if (trackHandled)
                DispatchSafe(_events!, new RequestHandled(request, response, elapsed, request.CurrentRoute?.Template, request.CurrentRoute?.ActionName ?? request.CurrentRoute?.Name, GC.GetTotalMemory(false)));

            return response;
        }
        finally
        {
            RequestContext.Clear();
            if (request.AuthManager is not null)
                Auth.ActiveAuthTable.Remove(request.Services);
            request.InKernel = false;
            request.Services = default!;
        }
    }

    internal async Task ProcessHttpAsync(DefaultHttpContext context, ObjectPool<Request> requestPool)
    {
        Exceptions.ExceptionHandler.Enter(_exceptions);
        Logging.Context.EnterRequest();
        if (_viteHmr is not null && Web.ViteHmrProxy.IsHmrRequest(context.Request))
        {
            await _viteHmr.HandleAsync(context).ConfigureAwait(false);
            return;
        }
        var request = requestPool.Get();
        var trackMetrics = LaraNetMetrics.HttpRequestDuration.Enabled || LaraNetMetrics.HttpRequestErrors.Enabled;
        var trackHandled = HasRealListeners<RequestHandled>();
        var startTs = (trackMetrics || trackHandled) ? Stopwatch.GetTimestamp() : 0;
        try
        {
            var ct = context.RequestAborted;
            request.Initialize(context.Request, ct);
            await using var scope = _rootServices.CreateAsyncScope();
            request.Services = scope.ServiceProvider;
            request.InKernel = true;
            if (HasRealListeners<RequestStarting>())
                DispatchSafe(_events!, new RequestStarting(request));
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
                response = await HandleErrorAsync(request, error).ConfigureAwait(false);
            }

            await response.WriteToAsync(context.Response, ct).ConfigureAwait(false);
            var elapsed = (trackMetrics || trackHandled) ? Stopwatch.GetElapsedTime(startTs) : TimeSpan.Zero;
            if (trackMetrics)
                LaraNetMetrics.RecordHttpRequest(request.Method, request.CurrentRoute?.Template ?? "unmatched", response.StatusCode, elapsed.TotalMilliseconds);
            if (trackHandled)
                DispatchSafe(_events!, new RequestHandled(request, response, elapsed, request.CurrentRoute?.Template, request.CurrentRoute?.ActionName ?? request.CurrentRoute?.Name, GC.GetTotalMemory(false)));
        }
        finally
        {
            RequestContext.Clear();
            if (request.AuthManager is not null && request.Services is { } services)
                Auth.ActiveAuthTable.Remove(services);
            requestPool.Return(request);
        }
    }

    private static void DispatchSafe<TEvent>(IEventDispatcher events, TEvent @event) where TEvent : class
    {
        try
        {
            events.Dispatch(@event);
        }
        catch
        {
            // Observability listeners must never fail an HTTP request.
        }
    }

    // M24: a non-web route's exception: reported with a correlation ID unless Laravel leaves it out, then rendered as
    // Laravel's JSON ({"message": "Server Error"} for a 500, the HTTP exception's message otherwise).
    private ValueTask<Response> HandleErrorAsync(Request request, Exception error)
        => _exceptions.HandleAsync(request, error, web: false, request.Services.GetService<ILogger<HttpKernel>>(), "Unhandled request failure {CorrelationId}");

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

    private bool HasRealListeners<TEvent>() where TEvent : class
        => _events is Events.EventDispatcher d && d.HasDirectOrWildcardListeners<TEvent>();
}
