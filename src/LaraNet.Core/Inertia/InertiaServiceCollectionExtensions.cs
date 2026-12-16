using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Inertia;

/// <summary>Registers the Inertia adapter.</summary>
public static class InertiaServiceCollectionExtensions
{
    /// <summary>
    /// Registers the adapter: <see cref="InertiaOptions"/>, the SSR gateway, <see cref="EncryptHistoryMiddleware"/>
    /// and <see cref="HandlePrecognitiveRequests"/>. Register your <see cref="HandleInertiaRequests"/> subclass with
    /// <see cref="AddInertiaMiddleware{TMiddleware}"/>. Needs <c>services.AddWeb()</c>.
    /// </summary>
    public static IServiceCollection AddInertia(this IServiceCollection services, Action<InertiaOptions>? configure = null)
    {
        var options = new InertiaOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IInertiaSsrGateway>(static sp => new HttpInertiaSsrGateway(
            sp.GetRequiredService<InertiaOptions>(),
            new HttpClient(),
            sp.GetService<Vite>(),
            sp.GetService<ILogger<HttpInertiaSsrGateway>>()));
        services.TryAddSingleton<EncryptHistoryMiddleware>();
        services.TryAddSingleton<HandlePrecognitiveRequests>();
        return services;
    }

    /// <summary>Registers the application's Inertia middleware, a <see cref="HandleInertiaRequests"/> subclass (or the base).</summary>
    public static IServiceCollection AddInertiaMiddleware<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(this IServiceCollection services)
        where TMiddleware : HandleInertiaRequests
    {
        services.TryAddSingleton<TMiddleware>();
        if (typeof(TMiddleware) != typeof(HandleInertiaRequests))
            services.TryAddSingleton<HandleInertiaRequests>(static sp => sp.GetRequiredService<TMiddleware>());
        return services;
    }

    /// <summary>
    /// Renders the web group's error pages through Inertia (Laravel's <c>Inertia::handleExceptionsUsing()</c>), for
    /// requests that ran the Inertia middleware or are Inertia visits. <paramref name="render"/> picks the component and
    /// props for a status, or returns null to keep the HTML page. The middleware's shared props, version and root view
    /// apply (Laravel's <c>withSharedData()</c>). Call it after <c>AddWeb()</c> and after registering other error pages.
    /// </summary>
    public static IServiceCollection AddInertiaErrorPages(this IServiceCollection services, Func<int, Request, string?, InertiaErrorPage?> render)
    {
        ArgumentNullException.ThrowIfNull(render);
        var inner = services.LastOrDefault(static d => d.ServiceType == typeof(IHtmlErrorPages))
            ?? throw new InvalidOperationException("Call services.AddWeb() before AddInertiaErrorPages(...).");
        services.Remove(inner);
        services.AddSingleton<IHtmlErrorPages>(sp => new InertiaErrorPages(Resolve(sp, inner), render));
        return services;
    }

    private static IHtmlErrorPages Resolve(IServiceProvider services, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is IHtmlErrorPages instance)
            return instance;
        if (descriptor.ImplementationFactory is { } factory)
            return (IHtmlErrorPages)factory(services);
        if (descriptor.ImplementationType == typeof(DefaultHtmlErrorPages))
            return new DefaultHtmlErrorPages();
        return (IHtmlErrorPages)ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);
    }
}

/// <summary>The Inertia page for an error status: a component and its props.</summary>
public sealed record InertiaErrorPage(string Component, InertiaProps? Props = null);

/// <summary>
/// The web group's error pages, rendered as Inertia pages where the application asks for one, with the middleware's
/// shared props. Other requests and statuses keep the inner (HTML) pages.
/// </summary>
internal sealed class InertiaErrorPages(IHtmlErrorPages inner, Func<int, Request, string?, InertiaErrorPage?> render) : IAsyncHtmlErrorPages
{
    // The synchronous entry point (callers outside the web group): SSR is skipped so no network call blocks the
    // thread. The web group and the kernel's HTML 404 use RenderAsync, which keeps SSR.
    public Response Render(int statusCode, Request request, string? message)
    {
        if (Prepare(statusCode, request, message) is not { } page)
            return inner.Render(statusCode, request, message);
        Inertia.DisableSsr(request);
        var task = RenderInertiaAsync(page, statusCode, request, message);
        return task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
    }

    public ValueTask<Response> RenderAsync(int statusCode, Request request, string? message)
        => Prepare(statusCode, request, message) is { } page
            ? RenderInertiaAsync(page, statusCode, request, message)
            : inner.RenderPageAsync(statusCode, request, message);

    private InertiaErrorPage? Prepare(int statusCode, Request request, string? message)
    {
        var state = InertiaRequestState.Get(request);
        if ((state?.Middleware is null && !request.IsInertia()) || render(statusCode, request, message) is not { } page)
            return null;

        // An error from before the middleware ran (or an unmatched Inertia visit): apply the middleware as Laravel's
        // ExceptionResponse does, for the version, root view and shared props.
        state ??= InertiaRequestState.GetOrCreate(request);
        if (state.Middleware is null && request.Services?.GetService<HandleInertiaRequests>() is { } middleware)
        {
            state.Middleware = middleware;
            state.Version = () => middleware.Version(request) ?? string.Empty;
            state.Shared.Merge(middleware.Share(request));
            state.RootView = middleware.RootView(request);
        }
        return page;
    }

    // When the Inertia page itself fails (a broken root view, a missing Vite manifest), the inner HTML page answers.
    private async ValueTask<Response> RenderInertiaAsync(InertiaErrorPage page, int statusCode, Request request, string? message)
    {
        Response response;
        try
        {
            response = await Inertia.Render(request, page.Component, page.Props, statusCode).ConfigureAwait(false);
        }
        catch (Exception) when (statusCode >= 500)
        {
            return await inner.RenderPageAsync(statusCode, request, message).ConfigureAwait(false);
        }
        return HandleInertiaRequests.AppendVary(response, InertiaHeaders.Inertia);
    }
}
