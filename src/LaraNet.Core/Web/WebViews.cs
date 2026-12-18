using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Web;

/// <summary>Renders M10 views for a web request (Laravel's <c>view()</c>).</summary>
public static class WebViews
{
    /// <summary>
    /// Renders <paramref name="view"/> for this request and returns it as an HTML response. The view reads the
    /// session (CSRF token, old input, errors, flash), the signed-in user, named routes and Vite through
    /// <see cref="WebViewEnvironment"/>.
    /// </summary>
    /// <remarks>
    /// The view renders here, inside the route's middleware, into a pooled buffer: an exception while rendering
    /// reaches <c>RenderWebErrors</c> and becomes the HTML 500 page, and every session value is read before
    /// <c>StartSession</c> saves the session. The response copies the buffer into the response pipe, with a
    /// <c>Content-Length</c>, and returns it to the pool, so it can be written once.
    /// </remarks>
    public static Response View(this Request request, Template view, int statusCode = 200)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(view);
        var buffer = new PooledBufferWriter(16 * 1024);
        try
        {
            using var context = new ViewContext(buffer, new WebViewEnvironment(request));
            view.Execute(context);
            context.Complete();
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
        // M19: lets the in-process test client's assertViewHas see the view and its model.
        if (TestingHooks.On)
            TestingHooks.ViewRendered(request, view);
        return Response.Custom(statusCode, ViewRenderer.HtmlContentType, new RenderedPage(buffer).WriteAsync);
    }

    /// <summary>A page rendered into a pooled buffer, written to the response once.</summary>
    private sealed class RenderedPage(PooledBufferWriter buffer)
    {
        private int _written;

        public Task WriteAsync(Microsoft.AspNetCore.Http.HttpResponse response, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _written, 1) != 0)
                throw new InvalidOperationException("A response from request.View(...) is written once: render the view again for another response.");
            ValueTask<System.IO.Pipelines.FlushResult> flush;
            try
            {
                response.ContentLength = buffer.WrittenSpan.Length;
                response.BodyWriter.WriteBytes(buffer.WrittenSpan);
                flush = response.BodyWriter.FlushAsync(cancellationToken);
            }
            finally
            {
                // The bytes are in the pipe now, so the buffer can go back to the pool before the flush completes.
                buffer.Dispose();
            }
            return flush.IsCompletedSuccessfully ? Task.CompletedTask : flush.AsTask();
        }
    }

    /// <summary>
    /// Lets <c>@can</c> and <c>@cannot</c> run the application's policies for the session user. Register the user
    /// type the <see cref="ISessionUserProvider"/> returns: <c>services.AddViewUser&lt;AuthenticatedAuthor&gt;()</c>.
    /// Also registers the <see cref="IAuthorizer"/> if the application has not.
    /// </summary>
    public static IServiceCollection AddViewUser<TUser>(this IServiceCollection services)
        where TUser : class
    {
        services.TryAddScoped<IAuthorizer, ServiceProviderAuthorizer>();
        services.Replace(ServiceDescriptor.Scoped<IViewAuthorizer, ViewAuthorizer<TUser>>());
        return services;
    }
}

/// <summary>Runs a policy for <c>@can</c> with the user type the application registered (<see cref="WebViews.AddViewUser{TUser}"/>).</summary>
public interface IViewAuthorizer
{
    bool Can<TResource>(object user, TResource resource, string ability);
}

// The built-in IViewAuthorizer (AddViewUser): with a gate registered, @can asks the gate instead, which runs the same
// policy through the same RouteAuthorization path as [Can]. An application's own IViewAuthorizer replaces both.
internal interface IBuiltInViewAuthorizer;

internal sealed class ViewAuthorizer<TUser>(IAuthorizer authorizer) : IViewAuthorizer, IBuiltInViewAuthorizer
    where TUser : class
{
    public bool Can<TResource>(object user, TResource resource, string ability)
        => user is TUser typed && authorizer.Authorize(typed, resource, ability).IsAllowed;
}

/// <summary>
/// The <see cref="ViewEnvironment"/> of a web request: M9's session, session user, <see cref="UrlGenerator"/> and
/// <see cref="Vite"/>. Outside the web group (an HTML 404 for an unmatched path) there is no session: old input,
/// errors and session values read as missing, and <c>@csrf</c> throws.
/// </summary>
public sealed class WebViewEnvironment(Request request) : ViewEnvironment
{
    /// <summary>The request the view renders for (M11: <c>@inertia</c> reads its page from it).</summary>
    public Request Request => request;

    public override string CsrfToken => request.Session().Token;

    public override string? Old(string field, string? fallback) => request.IsWeb() ? request.Old(field, fallback) : fallback;

    public override string? Error(string field) => request.IsWeb() ? request.Error(field) : null;

    public override string? Session(string key) => request.IsWeb() ? request.Session().Get(key) : null;

    public override object? User => request.GetItem<object>(AuthRequestExtensions.UserItemKey);

    public override bool Can<TResource>(string ability, TResource resource)
    {
        // M4: an IViewAuthorizer the application registered itself answers @can, as it did before gates.
        var authorizer = request.Services.GetService<IViewAuthorizer>();
        if (authorizer is not null and not IBuiltInViewAuthorizer)
            return User is { } custom && authorizer.Can(custom, resource, ability);
        // M24: otherwise, with a gate, @can is the gate's answer: before and after hooks, then the policy through
        // RouteAuthorization's path (as [Can] and .Can), or the ability, and guest-allowing abilities.
        if (request.Services.GetService<Gate>() is { } gate)
            return gate.Inspect(request.Services, User, ability, resource).IsAllowed;
        if (User is not { } user)
            return false;
        if (authorizer is null)
            throw new InvalidOperationException("@can needs the session user's type: call services.AddViewUser<TUser>().");
        return authorizer.Can(user, resource, ability);
    }

    public override bool Can(string ability)
    {
        var gate = request.Services.GetService<Gate>()
            ?? throw new InvalidOperationException($"@can('{ability}') without a resource needs a gate: call services.AddGate<TUser>(gate => gate.Define(...)).");
        return gate.Inspect(request.Services, User, ability).IsAllowed;
    }

    public override string Route(string name, (string Name, object? Value)[] values)
    {
        var urls = request.Services.GetService<UrlGenerator>()
            ?? throw new InvalidOperationException("route() needs the URL generator: call services.AddWeb().");
        var strings = new (string Name, string? Value)[values.Length];
        for (var i = 0; i < values.Length; i++)
            strings[i] = (values[i].Name, Format(values[i].Value));
        return urls.Route(request, name, strings);
    }

    public override string ViteTags(string[] entries)
    {
        var vite = request.Services.GetService<Vite>()
            ?? throw new InvalidOperationException("@vite needs the Vite integration: call services.AddVite(...).");
        return vite.TagsBehind(request.BaseUrl(), entries);
    }

    public override string? InertiaBody(string id) => Inertia.InertiaViewDirectives.Body(request, id);

    public override string? InertiaHead() => Inertia.InertiaViewDirectives.Head(request);

    private LaraNet.Core.Localization.Lang? _lang;

    /// <summary>The request's locale and translator (M14), read once per render.</summary>
    public override LaraNet.Core.Localization.Lang Lang => _lang ??= LaraNet.Core.Localization.RequestLocalization.Lang(request);

    private static string? Format(object? value) => value switch
    {
        null => null,
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}

/// <summary>
/// The model of an error page view: the status code, its title and the message to show. A 500's message never
/// contains the exception. Build it with <see cref="For"/> in an <see cref="IHtmlErrorPages"/> that renders views.
/// </summary>
public sealed record ErrorPage(int StatusCode, string Title, string Message)
{
    /// <summary>The page for <paramref name="statusCode"/>, with the framework's message when it is safe to show.</summary>
    public static ErrorPage For(int statusCode, string? message)
        => new(statusCode, DefaultHtmlErrorPages.Title(statusCode),
            statusCode >= 500 ? "Something went wrong on our side." : message ?? DefaultHtmlErrorPages.Detail(statusCode));
}
