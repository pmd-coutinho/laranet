using System.Globalization;
using System.Text.Json;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's middleware aliases as factories for route groups and routes:
/// <c>web.Middleware(Requires.Auth("api", "web"))</c> is <c>-&gt;middleware('auth:api,web')</c>.
/// </summary>
public static class Requires
{
    /// <summary><c>auth</c> / <c>auth:guard1,guard2</c>: the first guard with a user authenticates the request; none is 401 (a redirect to <c>login</c> on web routes).</summary>
    public static Func<IServiceProvider, IMiddleware> Auth(params string[] guards)
    {
        var middleware = new Authenticate(guards);
        return MiddlewareFactory.Tag(_ => middleware, typeof(Authenticate));
    }

    /// <summary><c>guest</c> / <c>guest:guard</c>: a signed-in user is redirected to <c>dashboard</c>, <c>home</c> or <c>/</c>.</summary>
    public static Func<IServiceProvider, IMiddleware> Guest(params string[] guards)
    {
        var middleware = new RedirectIfAuthenticated(guards);
        return MiddlewareFactory.Tag(_ => middleware, typeof(RedirectIfAuthenticated));
    }

    /// <summary>
    /// <c>password.confirm</c> / <c>password.confirm:route,seconds</c>: asks for the password again when the last
    /// confirmation is older than the timeout (three hours by default).
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> PasswordConfirm(string? redirectToRoute = null, int? timeoutSeconds = null)
    {
        var middleware = new RequirePassword(redirectToRoute, timeoutSeconds);
        return MiddlewareFactory.Tag(_ => middleware, typeof(RequirePassword));
    }

    /// <summary>
    /// <c>verified</c> / <c>verified:route</c>: a user who must verify their email and has not is sent to
    /// <c>verification.notice</c> (or <paramref name="redirectToRoute"/>); a JSON request gets 403.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> Verified(string? redirectToRoute = null)
    {
        var middleware = new EnsureEmailIsVerified(redirectToRoute);
        return MiddlewareFactory.Tag(_ => middleware, typeof(EnsureEmailIsVerified));
    }

    /// <summary><c>auth.session</c>: signs the session out when the user's password hash changed (after <c>logoutOtherDevices</c>).</summary>
    public static Func<IServiceProvider, IMiddleware> Session() => SessionFactory;

    private static readonly Func<IServiceProvider, IMiddleware> SessionFactory
        = MiddlewareFactory.Tag(static _ => AuthenticateSessionPassword.Instance, typeof(AuthenticateSessionPassword));

    /// <summary><c>signed</c> / <c>signed:relative</c>: 403 unless the URL carries a valid, unexpired signature.</summary>
    public static Func<IServiceProvider, IMiddleware> Signed(bool relative = false, params string[] ignoreQuery)
    {
        var middleware = new ValidateSignature(relative, ignoreQuery);
        return MiddlewareFactory.Tag(_ => middleware, typeof(ValidateSignature));
    }

    /// <summary>
    /// M24: Laravel's <c>can:ability</c> for an ability without a model: the gate must allow it for the request's user
    /// (or a guest). Routes with a model use <c>.Can&lt;TUser, TResource&gt;(ability, parameter)</c> or <c>[Can]</c>.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> Can(string ability)
    {
        ArgumentException.ThrowIfNullOrEmpty(ability);
        var middleware = new GateAbilityMiddleware(ability);
        return MiddlewareFactory.Tag(_ => middleware, typeof(GateAbilityMiddleware));
    }

    /// <summary>
    /// M25: Laravel's <c>can:update,post</c>: the gate (and the policy of the bound model's type) decides
    /// <paramref name="ability"/> with the route parameters <paramref name="models"/> as arguments. A parameter the
    /// route's generated dispatcher binds to a model is checked against that model once it is bound; any other is
    /// passed as its string value, as Laravel passes an unbound route parameter.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> Can(string ability, params string[] models)
    {
        ArgumentException.ThrowIfNullOrEmpty(ability);
        ArgumentNullException.ThrowIfNull(models);
        if (models.Length == 0)
            return Can(ability);
        var middleware = new GateModelMiddleware(ability, models);
        return MiddlewareFactory.Tag(_ => middleware, typeof(GateModelMiddleware));
    }

    /// <summary>Sanctum's <c>abilities:a,b</c>: the token must have every ability.</summary>
    public static Func<IServiceProvider, IMiddleware> Abilities(params string[] abilities)
    {
        var middleware = new CheckAbilities(abilities, any: false);
        return MiddlewareFactory.Tag(_ => middleware, typeof(CheckAbilities));
    }

    /// <summary>Sanctum's <c>ability:a,b</c>: the token must have at least one of the abilities.</summary>
    public static Func<IServiceProvider, IMiddleware> Ability(params string[] abilities)
    {
        var middleware = new CheckAbilities(abilities, any: true);
        return MiddlewareFactory.Tag(_ => middleware, typeof(CheckAbilities));
    }

    /// <summary>Sanctum's <c>EnsureFrontendRequestsAreStateful</c>, for API routes an SPA calls with the session cookie.</summary>
    public static Func<IServiceProvider, IMiddleware> Stateful() => static sp => sp.GetRequiredService<EnsureFrontendRequestsAreStateful>();

    /// <summary><c>auth.basic</c> / <c>auth.basic:guard,field</c>: HTTP Basic authentication through a session guard.</summary>
    public static Func<IServiceProvider, IMiddleware> Basic(string? guard = null, string field = "email")
    {
        var middleware = new AuthenticateWithBasicAuth(guard, field);
        return MiddlewareFactory.Tag(_ => middleware, typeof(AuthenticateWithBasicAuth));
    }

    /// <summary><c>{"message": "..."}</c>, Laravel's JSON error shape for these middleware.</summary>
    internal static Response JsonMessage(string message, int status)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("message", message);
            writer.WriteEndObject();
        }
        return Response.Utf8(buffer.ToArray(), "application/json; charset=utf-8", status);
    }
}

/// <summary>
/// Laravel's <c>Authenticate</c> (<c>auth</c>): tries each guard in order (the default guard when none is given);
/// the first with a user becomes the request's guard (<c>Auth::shouldUse</c>) and its user the request's user.
/// Without a user it returns the application's 401, which a web route turns into a redirect to the <c>login</c>
/// route remembering the intended URL.
/// </summary>
public sealed class Authenticate : IMiddleware, Http.Middleware.IAuthenticatesRequests
{
    private readonly string?[] _guards;

    /// <summary>The default guard (<c>[Middleware&lt;Authenticate&gt;]</c>).</summary>
    public Authenticate() => _guards = [null];

    /// <summary>The named guards, tried in order.</summary>
    public Authenticate(params string[] guards) => _guards = guards is { Length: > 0 } ? (string?[])guards : [null];

    /// <summary>The guards, in order (null is the default guard).</summary>
    public IReadOnlyList<string?> Guards => _guards;

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var auth = request.Auth();
        foreach (var name in _guards)
        {
            if (await auth.Guard(name).UserAsync().ConfigureAwait(false) is { } user)
            {
                auth.ShouldUse(name);
                request.SetUser(user);
                // The guard resolved the user before it became the default: record it now (the identifier
                // ThrottleRequests keys signed-in users by, Laravel's $request->user()).
                auth.OnUser(auth.Guard(name), user);
                return await next(request).ConfigureAwait(false);
            }
        }
        return request.Unauthenticated();
    }
}

/// <summary>
/// Laravel's <c>RedirectIfAuthenticated</c> (<c>guest</c>): a signed-in user goes to the route named <c>dashboard</c>
/// or <c>home</c>, else to a <c>/dashboard</c> or <c>/home</c> GET route, else to <c>/</c>.
/// </summary>
public sealed class RedirectIfAuthenticated : IMiddleware
{
    private readonly string?[] _guards;

    public RedirectIfAuthenticated() => _guards = [null];

    public RedirectIfAuthenticated(params string[] guards) => _guards = guards is { Length: > 0 } ? (string?[])guards : [null];

    /// <summary>Laravel's <c>redirectUsing</c>: where to send a signed-in user. Null uses the default.</summary>
    public Func<Request, string>? RedirectTo { get; init; }

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var auth = request.Auth();
        foreach (var name in _guards)
        {
            if (await auth.Guard(name).CheckAsync().ConfigureAwait(false))
                return Response.Redirect(RedirectTo?.Invoke(request) ?? DefaultRedirectUri(request));
        }
        return await next(request).ConfigureAwait(false);
    }

    private static string DefaultRedirectUri(Request request)
    {
        if (request.Services.GetService<UrlGenerator>() is { } urls)
        {
            foreach (var name in (ReadOnlySpan<string>)["dashboard", "home"])
            {
                if (urls.Has(name))
                    return urls.Route(request, name);
            }
        }
        if (request.Services.GetService<IRouter>() is { } router)
        {
            foreach (var path in (ReadOnlySpan<string>)["/dashboard", "/home"])
            {
                if (router.Endpoints.Any(e => e.Method == "GET" && e.Template == path))
                    return path;
            }
        }
        return "/";
    }
}

/// <summary>
/// Laravel's <c>RequirePassword</c> (<c>password.confirm</c>): when the session's <c>auth.password_confirmed_at</c>
/// is older than the timeout, a JSON request gets 423 <c>{"message":"Password confirmation required."}</c> and a
/// browser is redirected to <c>password.confirm</c>, remembering the page.
/// </summary>
public sealed class RequirePassword(string? redirectToRoute = null, int? timeoutSeconds = null) : IMiddleware
{
    /// <summary>The session key that holds the confirmation time, in Unix seconds.</summary>
    public const string ConfirmedAtKey = "auth.password_confirmed_at";

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var options = request.Services.GetService<AuthOptions>();
        var timeout = timeoutSeconds ?? (int)(options?.PasswordTimeout ?? TimeSpan.FromSeconds(10800)).TotalSeconds;
        var session = request.Session();
        var now = (request.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        var confirmedAt = long.TryParse(session.Get(ConfirmedAtKey), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var at) ? at : 0;
        if (now - confirmedAt <= timeout)
            return next(request);

        if (WebRequests.ExpectsJson(request))
            return ValueTask.FromResult(Requires.JsonMessage("Password confirmation required.", 423));

        // Redirector::guest: the intended URL is this page for a GET, otherwise the previous page.
        if (request.Method == "GET")
            session.Put("url.intended", WebRequests.BrowserPathAndQuery(request));
        else if (session.Get("_previous.url") is { } previous)
            session.Put("url.intended", previous);
        var urls = request.Services.GetRequiredService<UrlGenerator>();
        return ValueTask.FromResult(Response.Redirect(urls.Route(request, redirectToRoute ?? "password.confirm")));
    }
}

public static class PasswordConfirmationExtensions
{
    /// <summary>
    /// Laravel's <c>$request-&gt;session()-&gt;passwordConfirmed()</c>: records that the user just confirmed their
    /// password, so <c>password.confirm</c> routes open for the timeout.
    /// </summary>
    public static void PasswordConfirmed(this Request request)
    {
        var now = (request.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        request.Session().Put(RequirePassword.ConfirmedAtKey, now.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Laravel's <c>AuthenticateSession</c> (<c>auth.session</c>; LaraNet's web-group <c>AuthenticateSession</c> is the
/// session user restore, so this one has its own name). The session keeps an HMAC of the user's password hash; when
/// the hash no longer matches (the password changed, or <c>logoutOtherDevices</c> ran on another device) the session
/// is signed out and flushed, and the request gets the 401 (a redirect to <c>login</c>).
/// </summary>
public sealed class AuthenticateSessionPassword : IMiddleware, Http.Middleware.IAuthenticatesSessions
{
    internal static readonly AuthenticateSessionPassword Instance = new();

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (!request.IsWeb() || request.Services.GetService<AuthOptions>() is null
            || request.Auth().Guard() is not SessionGuard guard
            || await guard.UserAsync().ConfigureAwait(false) is not { } user
            || guard.Provider.GetAuthPassword(user) is not { Length: > 0 } password)
            return await next(request).ConfigureAwait(false);

        var session = request.Session();
        if (guard.ViaRemember)
        {
            var fromCookie = request.EncryptedCookie(guard.RecallerName) is { } recaller ? new Recaller(recaller).Hash : null;
            if (string.IsNullOrEmpty(fromCookie) || !Validate(guard, password, fromCookie))
                return await LogoutAsync(request, guard).ConfigureAwait(false);
        }

        if (!session.Has(guard.PasswordHashKey))
            session.Put(guard.PasswordHashKey, guard.HashPasswordForCookie(password));
        if (!Validate(guard, password, session.Get(guard.PasswordHashKey)!))
            return await LogoutAsync(request, guard).ConfigureAwait(false);

        var response = await next(request).ConfigureAwait(false);
        if (guard.HasUser && await guard.UserAsync().ConfigureAwait(false) is { } current && guard.Provider.GetAuthPassword(current) is { } latest)
            request.Session().Put(guard.PasswordHashKey, guard.HashPasswordForCookie(latest));
        return response;
    }

    private static bool Validate(SessionGuard guard, string passwordHash, string stored)
        => FixedTime.AreEqual(guard.HashPasswordForCookie(passwordHash), stored) || FixedTime.AreEqual(passwordHash, stored);

    private static async ValueTask<Response> LogoutAsync(Request request, SessionGuard guard)
    {
        await guard.LogoutCurrentDeviceAsync().ConfigureAwait(false);
        request.Session().Invalidate();
        return request.Unauthenticated();
    }
}

/// <summary>Sanctum's <c>CheckAbilities</c> (<c>abilities</c>) and <c>CheckForAnyAbility</c> (<c>ability</c>).</summary>
public sealed class CheckAbilities(string[] abilities, bool any) : IMiddleware
{
    private static readonly PolicyResult Missing = PolicyResult.Deny("Invalid ability provided.", 403);

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (request.GetItem<object>(AuthRequestExtensions.UserItemKey) is null || request.CurrentAccessToken() is null)
            return ValueTask.FromResult(request.Unauthenticated());
        if (any)
        {
            foreach (var ability in abilities)
            {
                if (request.TokenCan(ability))
                    return next(request);
            }
            return ValueTask.FromResult(RouteAuthorization.Denied(request.Services, request, Missing));
        }
        foreach (var ability in abilities)
        {
            if (!request.TokenCan(ability))
                return ValueTask.FromResult(RouteAuthorization.Denied(request.Services, request, Missing));
        }
        return next(request);
    }
}

/// <summary>Laravel's <c>AuthenticateWithBasicAuth</c> (<c>auth.basic</c>).</summary>
public sealed class AuthenticateWithBasicAuth(string? guard = null, string field = "email") : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var auth = request.Auth();
        if (auth.Guard(guard) is not SessionGuard session)
            throw new InvalidOperationException($"auth.basic needs a session guard; [{guard ?? auth.DefaultGuardName}] is not one.");
        if (await session.BasicAsync(field).ConfigureAwait(false) is { } failed)
            return failed;
        if (await session.UserAsync().ConfigureAwait(false) is { } user)
            request.SetUser(user);
        return await next(request).ConfigureAwait(false);
    }
}

/// <summary>
/// Sanctum's <c>EnsureFrontendRequestsAreStateful</c>: a request whose <c>Referer</c> (or <c>Origin</c>) is one of
/// <see cref="SanctumOptions.Stateful"/> runs the session and CSRF middleware before the route, so a first-party SPA
/// authenticates with the session cookie. Other requests (mobile apps, scripts) pass through stateless and use tokens.
/// </summary>
public sealed class EnsureFrontendRequestsAreStateful(AuthOptions options, StartSession session, VerifyCsrfToken csrf) : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (!FromFrontend(request, options.Sanctum))
            return next(request);
        request.SetItem("sanctum", true);
        // Sanctum's default middleware list: StartSession, ValidateCsrfToken, then its AuthenticateSession.
        // M25: sanctum.middleware.validate_csrf_token and .authenticate_session can be turned off.
        var sanctum = options.Sanctum;
        NextMiddleware inner = sanctum.AuthenticateSession ? s => AuthenticateSessionPassword.Instance.HandleAsync(s, next) : next;
        NextMiddleware afterSession = sanctum.ValidateCsrfToken ? r => csrf.HandleAsync(r, inner) : inner;
        return session.HandleAsync(request, afterSession);
    }

    /// <summary><c>fromFrontend($request)</c>.</summary>
    public static bool FromFrontend(Request request, SanctumOptions options)
    {
        var domain = request.Header("Referer");
        if (string.IsNullOrEmpty(domain))
            domain = request.Header("Origin");
        if (string.IsNullOrEmpty(domain))
            return false;
        domain = ReplaceFirst(ReplaceFirst(domain, "https://"), "http://");
        if (!domain.EndsWith('/'))
            domain += "/";
        foreach (var entry in options.Stateful)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            // M25: getHttpHost(), through TrustProxies, as Sanctum reads it.
            var uri = entry == "__SANCTUM_CURRENT_REQUEST_HOST__" ? CurrentHost(request) : entry;
            if (StrIs(uri.Trim() + "/*", domain))
                return true;
        }
        return false;
    }

    private static string CurrentHost(Request request)
    {
        try
        {
            return Http.RequestUrlExtensions.HttpHost(request);
        }
        catch (Exceptions.NotFoundHttpException)
        {
            return string.Empty;
        }
    }

    private static string ReplaceFirst(string value, string search)
    {
        var index = value.IndexOf(search, StringComparison.Ordinal);
        return index < 0 ? value : value.Remove(index, search.Length);
    }

    // Str::is: '*' matches anything (including '/'), everything else literally, the whole value, case-sensitive.
    private static bool StrIs(string pattern, string value)
    {
        var star = pattern.IndexOf('*');
        if (star < 0)
            return string.Equals(pattern, value, StringComparison.Ordinal);
        var prefix = pattern[..star];
        var rest = pattern[(star + 1)..];
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        for (var i = prefix.Length; i <= value.Length; i++)
        {
            if (StrIs(rest, value[i..]))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Login throttling as Laravel's starter kits do it (Breeze's <c>LoginRequest::ensureIsNotRateLimited</c>) over M13's
/// <see cref="RateLimiter"/>: five failed attempts a minute per lowercased email and IP address, then the
/// <c>auth.throttle</c> message on the email field and a <see cref="Lockout"/> event.
/// </summary>
public sealed class LoginRateLimiter(RateLimiter limiter)
{
    /// <summary>Failed attempts allowed before the lockout. 5.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>How long a failed attempt counts. 60 seconds.</summary>
    public int DecaySeconds { get; init; } = 60;

    /// <summary><c>throttleKey()</c>: <c>Str::transliterate(Str::lower($email).'|'.$ip)</c>.</summary>
    public static string ThrottleKey(Request request, string email)
        => Transliterate(email.ToLowerInvariant() + "|" + ClientIp(request));

    /// <summary>
    /// <c>ensureIsNotRateLimited()</c>: null when the request may try; otherwise the validation errors to return
    /// (<c>email =&gt; auth.throttle</c>), after dispatching <see cref="Lockout"/>.
    /// </summary>
    public async ValueTask<Dictionary<string, string[]>?> EnsureIsNotRateLimitedAsync(Request request, string email, string field = "email")
    {
        var key = ThrottleKey(request, email);
        if (!await limiter.TooManyAttemptsAsync(key, MaxAttempts, request.Aborted).ConfigureAwait(false))
            return null;
        if (request.Services.GetService<IEventDispatcher>() is { } events && events.HasListeners<Lockout>())
            events.Dispatch(new Lockout(request));
        var seconds = await limiter.AvailableInAsync(key, request.Aborted).ConfigureAwait(false);
        var message = request.Trans("auth.throttle", ("seconds", seconds), ("minutes", (long)Math.Ceiling(seconds / 60.0)));
        return new Dictionary<string, string[]> { [field] = [message] };
    }

    /// <summary><c>RateLimiter::hit($key)</c> after a failed attempt.</summary>
    public async ValueTask HitAsync(Request request, string email)
        => await limiter.HitAsync(ThrottleKey(request, email), Ttl.FromSeconds(DecaySeconds), request.Aborted).ConfigureAwait(false);

    /// <summary><c>RateLimiter::clear($key)</c> after a successful login.</summary>
    public ValueTask ClearAsync(Request request, string email) => limiter.ClearAsync(ThrottleKey(request, email), request.Aborted);

    // Laravel's $request->ip(): X-Forwarded-For through WebOptions.TrustedProxies, never the proxy's own address.
    private static string ClientIp(Request request) => request.ClientIp() ?? "127.0.0.1";

    // Str::transliterate (voku/portable-ascii) is approximated by removing diacritics and replacing other non-ASCII
    // characters with '?', its default for unknown characters.
    private static string Transliterate(string value)
    {
        var decomposed = value.Normalize(System.Text.NormalizationForm.FormD);
        var builder = new System.Text.StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            builder.Append(c < 128 ? c : '?');
        }
        return builder.ToString();
    }
}
