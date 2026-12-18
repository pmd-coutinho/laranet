using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Web;

/// <summary>
/// The web group's first middleware: renders HTML error pages for browsers. An exception becomes the 500 page
/// (logged with a correlation ID, like the kernel's JSON 500); a framework error response (401, 403, 404, 413, 419,
/// 500 and others) becomes the page for its status, unless the request expects JSON or the response is already HTML.
/// </summary>
public sealed class RenderWebErrors(IHtmlErrorPages pages, ILogger<RenderWebErrors>? logger = null) : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        Response response;
        try
        {
            response = await next(request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Aborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            // M24: the exception handler reports it (with a correlation ID) unless Laravel leaves it out, and renders
            // it: the page of its status (errors/{status} views first), the debug page in development with
            // APP_DEBUG on, or Laravel's JSON when the request expects JSON.
            return await Exceptions.ExceptionHandler.For(request.Services)
                .HandleAsync(request, error, web: true, logger, "Unhandled web request failure {CorrelationId}").ConfigureAwait(false);
        }

        if (response.StatusCode < 400 || WebRequests.IsHtml(response) || WebRequests.ExpectsJson(request) || IsProtocolResponse(response))
            return response;

        var page = await pages.RenderPageAsync(response.StatusCode, request, WebRequests.ErrorMessage(response)).ConfigureAwait(false);
        foreach (var name in PreservedHeaders)
        {
            if (response.GetHeader(name) is { } value)
                page = page.WithHeader(name, value);
        }
        foreach (var cookie in response.Cookies)
            page = page.WithCookie(cookie);
        return page;
    }

    // Vary (M11): the page still varies on what the response did, for example X-Inertia from the Inertia middleware.
    private static readonly string[] PreservedHeaders = ["WWW-Authenticate", "Retry-After", "X-Correlation-Id", "Allow", "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset", "Vary"];

    // M11: an Inertia 409 (X-Inertia-Location, X-Inertia-Redirect) or a Precognition answer is read by the client
    // script, not shown, so it keeps its headers and body. So does an Inertia page (X-Inertia: true) rendered with an
    // error status: the client renders any response that carries X-Inertia as a page, whatever its status, and the
    // Laravel adapter never replaces one (Response::toResponse: `return new JsonResponse($page, 200, [Header::INERTIA
    // => 'true']);`, its status then set by the application).
    private static bool IsProtocolResponse(Response response)
        => response.GetHeader("X-Inertia-Location") is not null || response.GetHeader("X-Inertia-Redirect") is not null
           || response.GetHeader("Precognition") is not null
           || string.Equals(response.GetHeader("X-Inertia"), "true", StringComparison.Ordinal);
}

/// <summary>
/// Loads the session before the action and saves it after, then sets the session cookie. On the way out it turns
/// a 422 validation failure into a redirect back with the errors and the old input flashed, and a 401 into a
/// redirect to the login route (remembering the intended URL), unless the request expects JSON.
/// </summary>
public sealed class StartSession(
    WebOptions options,
    ISessionStore store,
    CookieProtector protector,
    UrlGenerator urls,
    TimeProvider? time = null) : IMiddleware
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var state = new WebRequestState(options);
        WebRequests.ResolveOrigin(request, options, state);
        request.WebState = state;
        var now = _time.GetUtcNow();
        var session = new Session(await LoadAsync(request, now).ConfigureAwait(false), now);
        state.Session = session;

        Response response;
        try
        {
            response = await next(request).ConfigureAwait(false);
        }
        catch (Validation.ValidationException invalid)
        {
            // M24: a thrown ValidationException ($validator->validate()) is the 422 below: a redirect back with the
            // errors and old input, or the JSON errors, as Laravel's handler renders it.
            response = Response.ValidationFailed(invalid.Errors);
        }

        if (!WebRequests.ExpectsJson(request) && !Precognition.IsPrecognitive(request))
        {
            if (response.StatusCode == 422 && WebRequests.ValidationErrors(response) is { } errors)
                response = await RedirectBackWithErrorsAsync(request, session, errors).ConfigureAwait(false);
            else if (response.StatusCode == 401 && urls.Has(options.LoginRouteName))
                response = RedirectToLogin(request, session, urls.Route(request, options.LoginRouteName));
        }

        // M11: Inertia's EnsureGetOnRedirect. A 302 after an Inertia PUT, PATCH or DELETE becomes 303, also when an
        // earlier middleware returned it, so the browser follows it with a GET.
        if (response.StatusCode == 302 && request.Method is "PUT" or "PATCH" or "DELETE"
            && !string.IsNullOrEmpty(request.Header(Inertia.InertiaHeaders.Inertia)))
            response = response.WithStatus(303);

        // Laravel's _previous.url: the last page the browser displayed, for Redirect.Back without a usable Referer.
        if (request.Method == "GET" && !WebRequests.IsAjax(request) && response.StatusCode == 200 && WebRequests.IsHtml(response))
            session.Put(Session.PreviousUrlKey, WebRequests.BrowserPathAndQuery(request));

        var saved = session.ToState(now);
        var cookieValue = await store.SaveAsync(saved, now + options.IdleTimeout, session.ExistsInStore, request.Aborted).ConfigureAwait(false);
        if (session.RetiredIds is { } retired)
        {
            foreach (var id in retired)
                await store.DestroyAsync(id, request.Aborted).ConfigureAwait(false);
        }
        // M25: Laravel's collectGarbage, on the configured share of requests, for stores that can.
        if (store is ISessionGarbageCollector collector &&
            FileSessionStore.HitsLottery(options.SessionLotteryChances, options.SessionLotteryOutOf))
        {
            try
            {
                await collector.CollectGarbageAsync(options.IdleTimeout, request.Aborted).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // A failed sweep must not fail the response; the next lottery win tries again.
            }
        }

        // Null: another request revoked this session (logout, regeneration) while this one ran. Send no session or
        // XSRF cookie, so this response cannot overwrite the cookies that request set or bring the session back.
        if (cookieValue is not null)
        {
            response = response.WithCookie(Cookies.Build(
                request, options.SessionCookieName, protector.Encrypt(options.SessionCookieName, cookieValue), options.IdleTimeout));
        }
        if (state.QueuedCookies is { } queued)
        {
            foreach (var cookie in queued)
            {
                if (cookieValue is null && cookie.StartsWith(VerifyCsrfToken.CookieName + "=", StringComparison.Ordinal))
                    continue;
                response = response.WithCookie(cookie);
            }
        }
        return response;
    }

    private async ValueTask<SessionState?> LoadAsync(Request request, DateTimeOffset now)
    {
        if (!protector.TryDecrypt(options.SessionCookieName, request.Cookie(options.SessionCookieName), out var reference))
            return null;

        // A server-side store gets only IDs we issued; the cookie store checks its own payload.
        if (store is not CookieSessionStore && !Session.IsWellFormedId(reference))
            return null;

        var loaded = await store.LoadAsync(reference, request.Aborted).ConfigureAwait(false);
        if (loaded is null)
            return null;

        var idle = now - DateTimeOffset.FromUnixTimeMilliseconds(loaded.LastActivity);
        var age = now - DateTimeOffset.FromUnixTimeMilliseconds(loaded.CreatedAt);
        if (idle <= options.IdleTimeout && age <= options.AbsoluteTimeout && idle >= TimeSpan.FromMinutes(-5))
            return loaded;

        // Expired: start over, and remove the stale record now rather than waiting for the store to prune it.
        await store.DestroyAsync(loaded.Id, request.Aborted).ConfigureAwait(false);
        return null;
    }

    // Shared with the Inertia middleware (M11), which converts these before its own redirect handling.
    internal static async ValueTask<Response> RedirectBackWithErrorsAsync(Request request, Session session, Dictionary<string, string[]> errors)
    {
        session.FlashErrors(errors);
        if (await FormBinding.TryReadAsync(request).ConfigureAwait(false) is { } form)
            session.FlashInput(FormBinding.OldInput(form, Cookies.WebState(request).Options));
        return Redirect.Back(request);
    }

    internal static Response RedirectToLogin(Request request, Session session, string loginUrl)
    {
        if (request.Method == "GET" && !WebRequests.IsAjax(request))
            session.Put(Session.IntendedUrlKey, WebRequests.BrowserPathAndQuery(request));
        return Response.Redirect(loginUrl);
    }
}

/// <summary>
/// Checks the CSRF token on POST, PUT, PATCH and DELETE (and any other unsafe method), and sets the
/// <c>XSRF-TOKEN</c> cookie that Inertia and axios echo back. The token is accepted from, in order, the
/// <c>_token</c> form field, the <c>X-CSRF-TOKEN</c> header (the plain token) and the <c>X-XSRF-TOKEN</c> header
/// (the encrypted cookie value). A missing or wrong token is 419, before the action or its body binding runs.
/// </summary>
public sealed class VerifyCsrfToken(WebOptions options, CookieProtector protector) : IMiddleware
{
    public const string CookieName = "XSRF-TOKEN";
    public const string FieldName = "_token";
    private static readonly Response Mismatch = Response.Error("CSRF token mismatch.", 419).Freeze();

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var session = request.Session();
        if (!IsReading(request.Method) && !IsExcepted(request.Path))
        {
            // An unreadable or oversized form is its own error (413, 400), not a token mismatch.
            if (FormBinding.HasFormContentType(request) && (await FormBinding.ReadAsync(request).ConfigureAwait(false)).Error is { } formError)
                return formError;
            var token = await ReadTokenAsync(request).ConfigureAwait(false);
            if (token is null || !TokensMatch(token, session.Token))
                return Mismatch;
        }

        var response = await next(request).ConfigureAwait(false);
        // Read the token after the action: a login regenerates it. JavaScript must read this cookie, so not HttpOnly.
        request.Queue(Cookies.Build(request, CookieName, protector.Encrypt(CookieName, session.Token), options.IdleTimeout, httpOnly: false));
        return response;
    }

    private async ValueTask<string?> ReadTokenAsync(Request request)
    {
        if (FormBinding.HasFormContentType(request))
        {
            var form = await FormBinding.ReadAsync(request).ConfigureAwait(false);
            if (form.Form is { } fields && fields.TryGetValue(FieldName, out var field) && field.Count == 1 && !string.IsNullOrEmpty(field[0]))
                return field[0];
        }

        if (request.Header("X-CSRF-TOKEN") is { Length: > 0 } header)
            return header;

        return protector.TryDecrypt(CookieName, request.Header("X-XSRF-TOKEN"), out var decrypted) ? decrypted : null;
    }

    private static bool TokensMatch(string given, string expected)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    private static bool IsReading(string method) => method is "GET" or "HEAD" or "OPTIONS" or "TRACE";

    private bool IsExcepted(string path)
    {
        foreach (var pattern in options.CsrfExcept)
        {
            if (pattern.EndsWith('*')
                    ? path.StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.Ordinal)
                    : string.Equals(path, pattern, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Finds the user a session belongs to. Register one with <c>services.AddSessionUsers&lt;TProvider&gt;()</c>.
/// Return null when the ID no longer names a user; the session is then signed out.
/// </summary>
public interface ISessionUserProvider
{
    ValueTask<object?> FindAsync(string userId, IServiceProvider services, CancellationToken ct);
}

/// <summary>
/// Restores the signed-in user from the session with <c>request.SetUser</c>, so <c>[CurrentUser]</c> and
/// <c>[Can]</c> work on web routes exactly as they do behind Bearer authentication. Does nothing without an
/// <see cref="ISessionUserProvider"/>.
/// </summary>
public sealed class AuthenticateSession(ISessionUserProvider? users = null) : IMiddleware
{
    // M17: with AddAuth and a default session guard, the guard restores the user (session, then remember cookie).
    private readonly LaraNet.Core.Auth.GuardDefinition? _defaultSessionGuard;

    internal AuthenticateSession(LaraNet.Core.Auth.AuthOptions? auth, ISessionUserProvider? users) : this(users)
    {
        if (auth is not null && auth.Guards.TryGetValue(auth.DefaultGuard, out var guard) && guard.Driver == LaraNet.Core.Auth.GuardDrivers.Session)
            _defaultSessionGuard = guard;
    }

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (_defaultSessionGuard is { } guard)
        {
            // Fast path for guests: if neither the session login key nor the remember cookie is present
            // (and M19 TestingHooks is off), avoid creating AuthManager, SessionGuard, or calling the provider factory.
            if (!TestingHooks.On && request.AuthManager is null &&
                request.Session().Get(guard.SessionKey) is null &&
                request.Cookie(guard.RecallerName) is null)
            {
                return next(request);
            }
            return HandleGuardAsync(request, next);
        }
        if (users is not null && request.Session().Get(SessionAuth.UserIdKey) is { } id)
            return HandleLegacyAsync(request, next, id);
        return next(request);
    }

    private static ValueTask<Response> HandleGuardAsync(Request request, NextMiddleware next)
    {
        // P4: a user the provider returns at once (or a guest) goes straight on, with no async step of its own; a
        // provider that has to wait (a database) is awaited here, in this method's one async step.
        var guard = LaraNet.Core.Auth.AuthManagerRequestExtensions.Auth(request).Guard();
        ValueTask<object?> restoring;
        if (guard is LaraNet.Core.Auth.SessionGuard session)
        {
            if (session.TryStartSessionLookup(out var lookup))
                return AwaitLookupThenNextAsync(session, lookup, request, next);
            restoring = session.Settled(); // the lookup is done: never ask the provider twice
        }
        else
        {
            restoring = guard.UserAsync();
        }
        if (!restoring.IsCompletedSuccessfully)
            return AwaitGuardThenNextAsync(restoring, request, next);
        _ = restoring.Result;
        return next(request);
    }

    private static async ValueTask<Response> AwaitLookupThenNextAsync(
        LaraNet.Core.Auth.SessionGuard guard, ValueTask<object?> lookup, Request request, NextMiddleware next)
    {
        await guard.FinishSessionLookup(await lookup.ConfigureAwait(false)).ConfigureAwait(false);
        return await next(request).ConfigureAwait(false);
    }

    private static async ValueTask<Response> AwaitGuardThenNextAsync(ValueTask<object?> restoring, Request request, NextMiddleware next)
    {
        await restoring.ConfigureAwait(false);
        return await next(request).ConfigureAwait(false);
    }

    private async ValueTask<Response> HandleLegacyAsync(Request request, NextMiddleware next, string id)
    {
        var user = await users!.FindAsync(id, request.Services, request.Aborted).ConfigureAwait(false);
        if (user is null)
            request.Session().Remove(SessionAuth.UserIdKey);
        else
            request.SetItem(AuthRequestExtensions.UserItemKey, user);
        return await next(request).ConfigureAwait(false);
    }
}

/// <summary>Cookie login and logout for web routes.</summary>
public static class SessionAuth
{
    internal const string UserIdKey = "_auth_id";

    /// <summary>
    /// Signs <paramref name="user"/> in: regenerates the session ID and CSRF token (so an ID planted before login
    /// is worthless), stores <paramref name="userId"/> for <see cref="AuthenticateSession"/>, and sets the user for
    /// the rest of this request.
    /// </summary>
    public static void Login<TUser>(this Request request, TUser user, string userId) where TUser : class
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrEmpty(userId);
        if (LaraNet.Core.Auth.SessionGuard.IsDefaultSessionGuard(request))
            throw new InvalidOperationException("With AddAuth and a session guard, sign in with request.Auth().LoginAsync(user) (Auth::login): request.Login writes M9's key, which the guard does not read."); // M17 review n6
        var session = request.Session();
        session.Regenerate();
        session.Put(UserIdKey, userId);
        request.SetUser(user);
    }

    /// <summary>Signs out: clears the session, regenerates its ID and token, and removes the user from this request.</summary>
    public static void Logout(this Request request)
    {
        request.Session().Invalidate();
        request.SetItem(AuthRequestExtensions.UserItemKey, null);
    }

    /// <summary>The signed-in user's ID from the session (<c>Login</c>'s, or the default session guard's), or null.</summary>
    public static string? UserId(this Request request)
        => LaraNet.Core.Auth.SessionGuard.SessionUserId(request) ?? request.Session().Get(UserIdKey); // M17: the session guard's key first
}
