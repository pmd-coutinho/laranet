// Ported from inertia-laravel (inertiajs/inertia-laravel), MIT License, Copyright (c) Jonathan Reinink: Middleware.
// See THIRD-PARTY-NOTICES.md.
using System.Security.Cryptography;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Inertia;

/// <summary>
/// The Inertia middleware, a port of the Laravel adapter's <c>Middleware</c>. Subclass it to set the asset version,
/// the shared props and the root view, and add it to the Inertia routes inside <c>router.Web()</c>:
/// <c>router.Web().Middleware&lt;AppInertiaMiddleware&gt;().Group(...)</c>.
/// </summary>
/// <remarks>
/// <para>On the way in it records the version, the shared props and the root view on the request. On the way out
/// it adds <c>Vary: X-Inertia</c> to every response, keeps the flash data on redirects, and for Inertia visits:
/// answers a GET whose <c>X-Inertia-Version</c> differs with 409 and <c>X-Inertia-Location</c>, redirects back on
/// an empty 200, turns a 302 after PUT, PATCH, DELETE or QUERY into a 303, and turns a redirect to a URL with a
/// fragment into 409 with <c>X-Inertia-Redirect</c> (prefetches keep the redirect).</para>
/// <para>Laravel renders a validation failure or an authentication failure where it is thrown, inside this
/// middleware. LaraNet's web group turns them into redirects later, in <c>StartSession</c>; so that this middleware
/// sees the redirect as Laravel's does (and turns it into a 303), it converts a 422 validation failure (back, with
/// the errors and old input flashed) and a 401 (to the login route) itself, for requests that do not expect JSON.</para>
/// </remarks>
public class HandleInertiaRequests : IMiddleware
{
    private static readonly int[] RedirectStatuses = [201, 301, 302, 303, 307, 308];

    /// <summary>
    /// The asset version (Laravel's <c>version()</c>): by default a hash of the Vite manifest when it exists, else
    /// null (sent as an empty string).
    /// </summary>
    public virtual string? Version(Request request)
        => request.Services?.GetService<Vite>() is { } vite ? ManifestHash.Of(vite.ManifestPath) : null;

    /// <summary>
    /// The props shared with every page (Laravel's <c>share()</c>). The base shares <c>errors</c> as an always prop:
    /// the validation errors flashed by the last failed form, <c>{}</c> when there are none. Call it and add yours:
    /// <c>base.Share(request).Merge(new AppSharedProps { ... })</c>.
    /// </summary>
    public virtual InertiaProps Share(Request request)
        => new() { { "errors", Inertia.Always(ResolveValidationErrors(request)) } };

    /// <summary>Props shared once and remembered across visits (Laravel's <c>shareOnce()</c>). Plain values become once props.</summary>
    public virtual InertiaProps ShareOnce(Request request) => new();

    /// <summary>The root view for first visits, or null for <see cref="InertiaOptions.RootView"/>.</summary>
    public virtual Func<Request, InertiaRootModel, Response>? RootView(Request request) => null;

    /// <summary>Computes the page URL, or null for the default (Laravel's <c>urlResolver()</c>).</summary>
    public virtual Func<Request, string>? UrlResolver() => null;

    /// <summary>Paths rendered without SSR (Laravel's <c>$withoutSsr</c>).</summary>
    protected virtual IReadOnlyList<string> WithoutSsr => [];

    /// <summary>Send every message per field instead of the first (Laravel's <c>$withAllErrors</c>).</summary>
    protected virtual bool WithAllErrors => false;

    /// <summary>The route a 401 redirects to; null for <see cref="WebOptions.LoginRouteName"/>.</summary>
    protected virtual string? LoginRouteName => null;

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var state = InertiaRequestState.GetOrCreate(request);
        state.Middleware = this;
        state.Version = () => Version(request) ?? string.Empty;
        state.Shared.Merge(Share(request));
        foreach (var (key, value) in ShareOnce(request))
            state.Shared.Set(key, value is InertiaProp { IsOnceable: true } once ? once.Once() : AsOnce(value));
        state.RootView = RootView(request);
        if (UrlResolver() is { } urlResolver)
            state.UrlResolver = urlResolver;
        if (WithoutSsr.Count > 0)
            (state.WithoutSsr ??= []).AddRange(WithoutSsr);

        var response = await next(request).ConfigureAwait(false);
        response = await ConvertWebFailuresAsync(request, response).ConfigureAwait(false);

        response = AppendVary(response, InertiaHeaders.Inertia);

        var isRedirect = IsRedirect(response);
        if (isRedirect || IsLocationResponse(response))
            Reflash(request);

        if (!request.IsInertia())
            return response;

        StoreCurrentUrl(request, response);

        if (request.Method == "GET" && (request.Header(InertiaHeaders.Version) ?? string.Empty) != state.ResolveVersion())
            response = OnVersionChange(request, state);

        if (response.StatusCode == 200 && IsEmpty(response))
        {
            response = OnEmptyResponse(request, response);
            if (IsRedirect(response))
                Reflash(request);
        }

        if (response.StatusCode == 302 && request.Method is "PUT" or "PATCH" or "DELETE" or "QUERY")
            response = response.WithStatus(303);

        if (isRedirect && response.GetHeader("Location") is { } location && location.Contains('#') && !request.IsPrefetch())
            response = OnRedirectWithFragment(request, response);

        return response;
    }

    /// <summary>Laravel's <c>onEmptyResponse()</c>: an empty 200 goes back to the previous page.</summary>
    public virtual Response OnEmptyResponse(Request request, Response response) => Redirect.Back(request);

    /// <summary>Laravel's <c>onRedirectWithFragment()</c>: 409 with <c>X-Inertia-Redirect</c>, which the client visits.</summary>
    public virtual Response OnRedirectWithFragment(Request request, Response response)
        => Response.Empty(409).WithHeader(InertiaHeaders.Redirect, response.GetHeader("Location")!);

    /// <summary>
    /// The validation errors for the client (Laravel's <c>resolveValidationErrors()</c>): the first message per field,
    /// under the name in <c>X-Inertia-Error-Bag</c> when the request sends one, <c>{}</c> when there are none.
    /// </summary>
    public object ResolveValidationErrors(Request request)
    {
        if (!request.IsWeb() || request.Errors() is not { Count: > 0 } errors)
            return new Dictionary<string, string>();

        var errorBag = request.Header(InertiaHeaders.ErrorBag) is { Length: > 0 } headerBag
            ? headerBag
            : request.Session().ErrorBag;
        if (WithAllErrors)
        {
            var all = errors.ToDictionary(static e => e.Key, static e => e.Value, StringComparer.Ordinal);
            return errorBag is { Length: > 0 } bag
                ? new Dictionary<string, Dictionary<string, string[]>> { [bag] = all }
                : all;
        }

        var first = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, messages) in errors)
        {
            if (messages.Length > 0)
                first[field] = messages[0];
        }
        return errorBag is { Length: > 0 } name
            ? new Dictionary<string, Dictionary<string, string>> { [name] = first }
            : first;
    }

    private Response OnVersionChange(Request request, InertiaRequestState state)
    {
        if (request.IsWeb())
        {
            var session = request.Session();
            session.Reflash();
            // The rendered page is discarded for a full page load: put back the flash data it pulled.
            if (state.PulledFlashJson is { } pulled)
                session.Flash(InertiaSessionKeys.FlashData, Inertia.MergeObjects(pulled, Inertia.GetFlashed(session)).ToJsonString());
        }
        return Inertia.Location(request, request.InertiaFullUrl())
            .WithHeader(InertiaHeaders.Version, state.ResolveVersion());
    }

    private static void Reflash(Request request)
    {
        if (request.IsWeb() && Inertia.GetFlashed(request.Session()) is { Count: > 0 } flashed)
            request.Session().Flash(InertiaSessionKeys.FlashData, flashed.ToJsonString());
    }

    private void StoreCurrentUrl(Request request, Response response)
    {
        if (!Inertia.Options(request).StorePreviousUrl || !request.IsWeb() || request.Method != "GET"
            || !WebRequests.IsAjax(request) || request.IsPrefetch() || Precognition.IsPrecognitive(request))
            return;
        if (request.Header(InertiaHeaders.PartialComponent) is { Length: > 0 } && response.GetHeader(InertiaHeaders.Inertia) == "true")
            return;
        request.Session().Put(Session.PreviousUrlKey, WebRequests.BrowserPathAndQuery(request));
    }

    private async ValueTask<Response> ConvertWebFailuresAsync(Request request, Response response)
    {
        if (!request.IsWeb() || WebRequests.ExpectsJson(request) || Precognition.IsPrecognitive(request))
            return response;
        if (response.StatusCode == 422 && WebRequests.ValidationErrors(response) is { } errors)
            return await StartSession.RedirectBackWithErrorsAsync(request, request.Session(), errors).ConfigureAwait(false);
        if (response.StatusCode == 401)
        {
            var urls = request.Services.GetRequiredService<UrlGenerator>();
            var login = LoginRouteName ?? Cookies.WebState(request).Options.LoginRouteName;
            if (urls.Has(login))
            {
                var redirect = StartSession.RedirectToLogin(request, request.Session(), urls.Route(request, login));
                // Laravel's redirect()->guest() keeps the intended URL for any GET that does not expect JSON; an
                // Inertia visit is an XHR that does not, so it is kept too (M9 skips XHRs).
                if (request.Method == "GET" && request.IsInertia())
                    request.Session().Put(Session.IntendedUrlKey, WebRequests.BrowserPathAndQuery(request));
                return redirect;
            }
        }
        return response;
    }

    private static InertiaProp AsOnce(object? value) => value switch
    {
        PlainValue plain => new InertiaProp<object?>(InertiaPropKind.Once, plain.Value) { OnceEnabled = true },
        InertiaProp prop => new InertiaProp<object?>(InertiaPropKind.Once, prop.ResolveAsync) { OnceEnabled = true },
        _ => new InertiaProp<object?>(InertiaPropKind.Once, value) { OnceEnabled = true },
    };

    internal static Response AppendVary(Response response, string value)
    {
        var existing = response.GetHeader("Vary");
        if (string.IsNullOrEmpty(existing))
            return response.WithHeader("Vary", value);
        var tokens = existing.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!tokens.Contains(value, StringComparer.OrdinalIgnoreCase))
            tokens.Add(value);
        return response.WithHeader("Vary", string.Join(", ", tokens));
    }

    // Symfony's isRedirect(): 201, 301, 302, 303, 307 and 308, with or without a Location.
    private static bool IsRedirect(Response response)
        => Array.IndexOf(RedirectStatuses, response.StatusCode) >= 0;

    private static bool IsLocationResponse(Response response)
        => response.StatusCode == 409 && response.GetHeader(InertiaHeaders.Location) is not null;

    private static bool IsEmpty(Response response)
        => response.TextBody is "" || (response.TextBody is null && response.ContentType.Length == 0 && response.JsonPayload is null);
}

/// <summary>Sets <c>encryptHistory</c> on every page of a route (Laravel's <c>EncryptHistory</c> middleware).</summary>
public sealed class EncryptHistoryMiddleware : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        Inertia.EncryptHistory(request);
        return next(request);
    }
}

/// <summary>A cached hash of the Vite manifest, recomputed when the file changes.</summary>
internal static class ManifestHash
{
    private static readonly Lock Gate = new();
    private static string? _path;
    private static DateTime _stamp;
    private static long _length;
    private static string? _hash;

    public static string? Of(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return null;
        lock (Gate)
        {
            if (_path == path && _stamp == info.LastWriteTimeUtc && _length == info.Length)
                return _hash;
            // Laravel hashes the manifest with xxh128; any stable digest of the file works as a version.
            _hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))[..32];
            _path = path;
            _stamp = info.LastWriteTimeUtc;
            _length = info.Length;
            return _hash;
        }
    }
}
