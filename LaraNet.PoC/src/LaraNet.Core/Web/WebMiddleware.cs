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
            var correlationId = request.Raw?.HttpContext.TraceIdentifier ?? Guid.NewGuid().ToString("N");
            if (logger is not null)
                logger.LogError(error, "Unhandled web request failure {CorrelationId}", correlationId);
            else
                Console.Error.WriteLine($"Unhandled web request failure {correlationId} {error}");
            return pages.Render(500, request, null).WithHeader("X-Correlation-Id", correlationId);
        }

        if (response.StatusCode < 400 || WebRequests.IsHtml(response) || WebRequests.ExpectsJson(request))
            return response;

        var page = pages.Render(response.StatusCode, request, WebRequests.ErrorMessage(response));
        foreach (var name in PreservedHeaders)
        {
            if (response.GetHeader(name) is { } value)
                page = page.WithHeader(name, value);
        }
        foreach (var cookie in response.Cookies)
            page = page.WithCookie(cookie);
        return page;
    }

    private static readonly string[] PreservedHeaders = ["WWW-Authenticate", "Retry-After", "X-Correlation-Id", "Allow", "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset"];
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

        var response = await next(request).ConfigureAwait(false);

        if (!WebRequests.ExpectsJson(request))
        {
            if (response.StatusCode == 422 && WebRequests.ValidationErrors(response) is { } errors)
                response = await RedirectBackWithErrorsAsync(request, session, errors).ConfigureAwait(false);
            else if (response.StatusCode == 401 && urls.Has(options.LoginRouteName))
                response = RedirectToLogin(request, session);
        }

        // Laravel's _previous.url: the last page the browser displayed, for Redirect.Back without a usable Referer.
        if (request.Method == "GET" && !WebRequests.IsAjax(request) && response.StatusCode == 200 && WebRequests.IsHtml(response))
            session.Put(Session.PreviousUrlKey, WebRequests.PathAndQuery(request));

        var saved = session.ToState(now);
        var cookieValue = await store.SaveAsync(saved, now + options.IdleTimeout, session.Exists, request.Aborted).ConfigureAwait(false);
        if (session.RetiredIds is { } retired)
        {
            foreach (var id in retired)
                await store.DestroyAsync(id, request.Aborted).ConfigureAwait(false);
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

    private async ValueTask<Response> RedirectBackWithErrorsAsync(Request request, Session session, Dictionary<string, string[]> errors)
    {
        session.FlashErrors(errors);
        if (await FormBinding.TryReadAsync(request).ConfigureAwait(false) is { } form)
            session.FlashInput(FormBinding.OldInput(form, options));
        return Redirect.Back(request);
    }

    private Response RedirectToLogin(Request request, Session session)
    {
        if (request.Method == "GET" && !WebRequests.IsAjax(request))
            session.Put(Session.IntendedUrlKey, WebRequests.PathAndQuery(request));
        return Response.Redirect(urls.Route(options.LoginRouteName));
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
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var session = request.Session();
        if (users is not null && session.Get(SessionAuth.UserIdKey) is { } id)
        {
            var user = await users.FindAsync(id, request.Services, request.Aborted).ConfigureAwait(false);
            if (user is null)
                session.Remove(SessionAuth.UserIdKey);
            else
                request.SetItem(AuthRequestExtensions.UserItemKey, user);
        }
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

    /// <summary>The signed-in user's ID from the session, or null.</summary>
    public static string? UserId(this Request request) => request.Session().Get(UserIdKey);
}
