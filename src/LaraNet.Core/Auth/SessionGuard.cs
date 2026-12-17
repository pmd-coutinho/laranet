// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Auth\SessionGuard.
// See THIRD-PARTY-NOTICES.md.
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>SessionGuard</c>: the user's identifier in the session, a remember-me cookie, and the login, logout
/// and attempt flow, ported from <c>Illuminate\Auth\SessionGuard</c> (Laravel 12). Works on web routes (and API
/// routes made stateful by Sanctum); elsewhere the request has no session and the guard has no user.
/// </summary>
public sealed class SessionGuard : IStatefulGuard
{
    /// <summary>Laravel's <c>sha1(SessionGuard::class)</c>, the suffix of the session key and the remember cookie name.</summary>
    public const string ClassHash = "59ba36addc2b2f9401580f014c7f58ea4e30989d";

    /// <summary>The remember cookie's default lifetime: 576000 minutes (400 days), Laravel's <c>$rememberDuration</c>.</summary>
    public static readonly TimeSpan DefaultRememberDuration = TimeSpan.FromMinutes(576000);

    private readonly AuthManager _auth;
    private readonly GuardDefinition _definition;
    private object? _user;
    private bool _loggedOut;
    private bool _recallAttempted;

    internal SessionGuard(GuardDefinition definition, IUserProvider provider, AuthManager auth)
    {
        _definition = definition;
        Provider = provider;
        _auth = auth;
    }

    public string Name => _definition.Name;

    public IUserProvider Provider { get; }

    /// <summary><c>getLastAttempted()</c>: the user the last attempt found, valid or not.</summary>
    public object? LastAttempted { get; private set; }

    public bool ViaRemember { get; private set; }

    public bool HasUser => _user is not null;

    private Request Request => _auth.Request;

    private CancellationToken Aborted => Request.Aborted;

    /// <summary><c>getName()</c>: the session key that holds the user's identifier, <c>login_web_59ba...</c>.</summary>
    public string SessionKey => _definition.SessionKey;

    /// <summary><c>getRecallerName()</c>: the remember cookie, <c>remember_web_59ba...</c>.</summary>
    public string RecallerName => _definition.RecallerName;

    /// <summary>
    /// The default session guard's user ID as stored in the session (<c>login_web_&lt;sha1&gt;</c>), without loading the
    /// user: for keys such as <c>ThrottleRequests</c>' per-user signature. Null without <c>AddAuth</c> or a session guard.
    /// </summary>
    /// <summary>True when <c>AddAuth</c> is registered and its default guard is a session guard.</summary>
    internal static bool IsDefaultSessionGuard(Request request)
        => request.Services?.GetService(typeof(AuthOptions)) is AuthOptions options
           && options.Guards.TryGetValue(options.DefaultGuard, out var guard) && guard.Driver == GuardDrivers.Session;

    internal static string? SessionUserId(Request request)
    {
        var options = request.Services?.GetService(typeof(AuthOptions)) as AuthOptions;
        if (options is null || !options.Guards.TryGetValue(options.DefaultGuard, out var guard) || guard.Driver != GuardDrivers.Session)
            return null;
        return request.Session().Get(guard.SessionKey);
    }

    /// <summary>The session key of the password hash <c>AuthenticateSession</c> checks: <c>password_hash_web</c>.</summary>
    public string PasswordHashKey => _definition.PasswordHashKey;

    private TimeSpan RememberDuration => _definition.Remember ?? DefaultRememberDuration;

    public ValueTask<object?> UserAsync()
    {
        // P4: no async state machine on the common paths. A user already resolved, a guest, and a user restored by a
        // provider that answers at once all complete synchronously; only a provider that has to wait (a database) or
        // the remember cookie take an async step.
        return TryStartSessionLookup(out var lookup) ? AwaitSessionUserAsync(lookup) : Settled();
    }

    /// <summary>
    /// The first half of <see cref="UserAsync"/>: true when the provider is still looking up the session's user, so
    /// the caller awaits <paramref name="lookup"/> and passes its result to <see cref="FinishSessionLookup"/>. False
    /// when nothing is pending: <see cref="Settled"/> then gives the user. Lets the web group's session
    /// authentication await the provider itself, without an async step of the guard's own.
    /// </summary>
    internal bool TryStartSessionLookup(out ValueTask<object?> lookup)
    {
        lookup = default;
        if (_loggedOut || _user is not null || !Request.IsWeb())
            return false;
        if (Request.Session().Get(SessionKey) is not { } id)
            return false;
        var pending = Provider.RetrieveByIdAsync(id, Aborted);
        if (!pending.IsCompletedSuccessfully)
        {
            lookup = pending;
            return true;
        }
        AcceptSessionUser(pending.Result);
        return false;
    }

    /// <summary>The second half of <see cref="UserAsync"/>, with the user the provider found for the session's identifier.</summary>
    internal ValueTask<object?> FinishSessionLookup(object? user)
    {
        AcceptSessionUser(user);
        return Settled();
    }

    /// <summary>
    /// Once the session's identifier is looked up (<see cref="TryStartSessionLookup"/> returned false): the user, a
    /// guest, or the remember cookie. Does not ask the provider again.
    /// </summary>
    internal ValueTask<object?> Settled()
    {
        if (_loggedOut)
            return default;
        if (_user is not null)
            return new ValueTask<object?>(_user);
        if (!Request.IsWeb())
            return default;
        return RecallAsync();
    }

    private async ValueTask<object?> AwaitSessionUserAsync(ValueTask<object?> lookup)
        => await FinishSessionLookup(await lookup.ConfigureAwait(false)).ConfigureAwait(false);

    // The user the session's identifier names: the guard's user, the request's user, and Authenticated.
    private void AcceptSessionUser(object? user)
    {
        if (user is null)
            return;
        _user = user;
        _auth.OnUser(this, user);
        _auth.Dispatch(Name, user, static (n, u) => new Authenticated(n, u));
    }

    // No user from the session: the remember cookie, when there is one.
    private ValueTask<object?> RecallAsync()
        => Recaller() is { } recaller ? RecallAsync(recaller) : default;

    private async ValueTask<object?> RecallAsync(Recaller recaller)
    {
        _user = await UserFromRecallerAsync(recaller).ConfigureAwait(false);
        if (_user is not null)
        {
            UpdateSession(Provider.GetAuthIdentifier(_user));
            _auth.OnUser(this, _user);
            _auth.Dispatch(Name, _user, static (n, u) => new Login(n, u, true));
        }
        return _user;
    }

    public async ValueTask<string?> IdAsync()
    {
        if (_loggedOut)
            return null;
        return await UserAsync().ConfigureAwait(false) is { } user
            ? Provider.GetAuthIdentifier(user)
            : Request.IsWeb() ? Request.Session().Get(SessionKey) : null;
    }

    public ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials)
        => Timebox.CallAsync(async timebox =>
        {
            var user = LastAttempted = await Provider.RetrieveByCredentialsAsync(credentials, Aborted).ConfigureAwait(false);
            var validated = await HasValidCredentialsAsync(user, credentials).ConfigureAwait(false);
            if (validated)
                timebox.ReturnEarly();
            return validated;
        }, _auth.Options.TimeboxDuration, Time, Aborted);

    public ValueTask<bool> AttemptAsync(IReadOnlyDictionary<string, string?> credentials, bool remember = false)
        => AttemptWhenAsync(credentials, [], remember);

    public ValueTask<bool> AttemptWhenAsync(IReadOnlyDictionary<string, string?> credentials, IEnumerable<Func<object, IStatefulGuard, ValueTask<bool>>> callbacks, bool remember = false)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(callbacks);
        return Timebox.CallAsync(async timebox =>
        {
            _auth.Dispatch(() => new Attempting(Name, AuthManager.WithoutPasswords(credentials), remember));
            var user = LastAttempted = await Provider.RetrieveByCredentialsAsync(credentials, Aborted).ConfigureAwait(false);
            if (await HasValidCredentialsAsync(user, credentials).ConfigureAwait(false) && await ShouldLoginAsync(callbacks, user!).ConfigureAwait(false))
            {
                await RehashPasswordIfRequiredAsync(user!, credentials).ConfigureAwait(false);
                await LoginAsync(user!, remember).ConfigureAwait(false);
                timebox.ReturnEarly();
                return true;
            }
            _auth.Dispatch(() => new Failed(Name, user, AuthManager.WithoutPasswords(credentials)));
            return false;
        }, _auth.Options.TimeboxDuration, Time, Aborted);
    }

    public async ValueTask<bool> OnceAsync(IReadOnlyDictionary<string, string?> credentials)
    {
        _auth.Dispatch(() => new Attempting(Name, AuthManager.WithoutPasswords(credentials), false));
        if (await ValidateAsync(credentials).ConfigureAwait(false))
        {
            await RehashPasswordIfRequiredAsync(LastAttempted!, credentials).ConfigureAwait(false);
            SetUser(LastAttempted!);
            return true;
        }
        var attempted = LastAttempted;
        _auth.Dispatch(() => new Failed(Name, attempted, AuthManager.WithoutPasswords(credentials)));
        return false;
    }

    public async ValueTask<object?> OnceUsingIdAsync(string id)
    {
        if (await Provider.RetrieveByIdAsync(id, Aborted).ConfigureAwait(false) is not { } user)
            return null;
        SetUser(user);
        return user;
    }

    public async ValueTask<object?> LoginUsingIdAsync(string id, bool remember = false)
    {
        if (await Provider.RetrieveByIdAsync(id, Aborted).ConfigureAwait(false) is not { } user)
            return null;
        await LoginAsync(user, remember).ConfigureAwait(false);
        return user;
    }

    /// <summary>
    /// <c>login($user, $remember)</c>: stores the identifier in the session and regenerates the session ID (and, in
    /// LaraNet, the CSRF token, as M9's login always has), keeps an HMAC of the password hash for
    /// <c>AuthenticateSession</c>, and with <paramref name="remember"/> sets a remember token and queues the
    /// remember cookie.
    /// </summary>
    public async ValueTask LoginAsync(object user, bool remember = false)
    {
        ArgumentNullException.ThrowIfNull(user);
        UpdateSession(Provider.GetAuthIdentifier(user));
        var session = Request.Session();
        if (Provider.GetAuthPassword(user) is { Length: > 0 } passwordHash)
            session.Put(PasswordHashKey, HashPasswordForCookie(passwordHash));
        else
            session.Remove(PasswordHashKey);

        if (remember)
        {
            if (string.IsNullOrEmpty(Provider.GetRememberToken(user)))
                await CycleRememberTokenAsync(user).ConfigureAwait(false);
            QueueRecallerCookie(user);
        }

        _auth.Dispatch(Name, user, remember, static (n, u, r) => new Login(n, u, r));
        SetUser(user);
    }

    /// <summary>
    /// <c>logout()</c>: forgets the user, removes the identifier from the session, expires the remember cookie and, when
    /// the user has a remember token, replaces it, so a copy of the old remember cookie stops working.
    /// </summary>
    public async ValueTask LogoutAsync()
    {
        var user = await UserAsync().ConfigureAwait(false);
        ClearUserDataFromStorage();
        if (_user is not null && !string.IsNullOrEmpty(Provider.GetRememberToken(_user)))
            await CycleRememberTokenAsync(_user).ConfigureAwait(false);
        _auth.Dispatch(Name, user, static (n, u) => new Logout(n, u));
        _user = null;
        _loggedOut = true;
        _auth.OnUser(this, null);
    }

    /// <summary><c>logoutCurrentDevice()</c>: like <see cref="LogoutAsync"/> but keeps the remember token, so other devices stay signed in.</summary>
    public async ValueTask LogoutCurrentDeviceAsync()
    {
        var user = await UserAsync().ConfigureAwait(false);
        ClearUserDataFromStorage();
        _auth.Dispatch(Name, user, static (n, u) => new CurrentDeviceLogout(n, u));
        _user = null;
        _loggedOut = true;
        _auth.OnUser(this, null);
    }

    /// <summary>
    /// <c>logoutOtherDevices($password)</c>: checks the password, rehashes it (a new salt, so the hash changes), and
    /// re-issues this device's remember cookie. Every other session then fails <c>AuthenticateSession</c>'s password
    /// check and every other remember cookie fails its password MAC. Throws when the password is wrong.
    /// </summary>
    public async ValueTask LogoutOtherDevicesAsync(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (await UserAsync().ConfigureAwait(false) is not { } user)
            return;
        if (!_auth.Hasher.Check(password, Provider.GetAuthPassword(user)))
            throw new ArgumentException("The given password does not match the current password.", nameof(password));
        await Provider.RehashPasswordIfRequiredAsync(user, Credentials.Of(("password", password)), force: true, Aborted).ConfigureAwait(false);

        if (Recaller() is not null || HasQueuedRecaller())
            QueueRecallerCookie(user);
        // AuthenticateSession stores the new hash after the request; doing it now keeps this device signed in even
        // when the route does not run that middleware.
        if (Provider.GetAuthPassword(user) is { Length: > 0 } hash)
            Request.Session().Put(PasswordHashKey, HashPasswordForCookie(hash));
        _auth.Dispatch(Name, user, static (n, u) => new OtherDeviceLogout(n, u));
    }

    public void SetUser(object user)
    {
        ArgumentNullException.ThrowIfNull(user);
        _user = user;
        _loggedOut = false;
        _auth.OnUser(this, user);
        _auth.Dispatch(Name, user, static (n, u) => new Authenticated(n, u));
    }

    public void ForgetUser()
    {
        _user = null;
        _auth.OnUser(this, null);
    }

    /// <summary>
    /// <c>basic($field)</c>: HTTP Basic authentication that logs in for the session. Null when the request is
    /// authenticated; otherwise the 401 with <c>WWW-Authenticate: Basic</c>.
    /// </summary>
    public async ValueTask<Response?> BasicAsync(string field = "email", IReadOnlyDictionary<string, string?>? extraConditions = null)
    {
        if (await ((IGuard)this).CheckAsync().ConfigureAwait(false))
            return null;
        if (BasicCredentials.Read(Request) is { } basic
            && await AttemptAsync(Merge(field, basic, extraConditions)).ConfigureAwait(false))
            return null;
        return FailedBasicResponse;
    }

    /// <summary><c>onceBasic($field)</c>: HTTP Basic authentication for this request only.</summary>
    public async ValueTask<Response?> OnceBasicAsync(string field = "email", IReadOnlyDictionary<string, string?>? extraConditions = null)
    {
        var basic = BasicCredentials.Read(Request) ?? (string.Empty, string.Empty);
        return await OnceAsync(Merge(field, basic, extraConditions)).ConfigureAwait(false) ? null : FailedBasicResponse;
    }

    private static readonly Response FailedBasicResponse = Response.Error("Invalid credentials.", 401).WithHeader("WWW-Authenticate", "Basic").Freeze();

    private static Dictionary<string, string?> Merge(string field, (string User, string Password) basic, IReadOnlyDictionary<string, string?>? extra)
    {
        var credentials = new Dictionary<string, string?>(StringComparer.Ordinal) { [field] = basic.User, ["password"] = basic.Password };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
                credentials[key] = value;
        }
        return credentials;
    }

    /// <summary>
    /// <c>hashPasswordForCookie($passwordHash)</c>: HMAC-SHA256 of the password hash, keyed with the app key (Laravel
    /// uses <c>app.key</c>), lowercase hex. Without an app key, Laravel's fallback key.
    /// </summary>
    public string HashPasswordForCookie(string? passwordHash)
        => HashPasswordForCookie(passwordHash, Request.Services?.GetService<AppKey>()?.Current);

    /// <summary>The MAC with an explicit key (<paramref name="appKey"/> null: Laravel's <c>base-key-for-password-hash-mac</c>).</summary>
    public static string HashPasswordForCookie(string? passwordHash, string? appKey)
        => Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(appKey ?? "base-key-for-password-hash-mac"),
            Encoding.UTF8.GetBytes(passwordHash ?? string.Empty)));

    private TimeProvider Time => Request.Services?.GetService<TimeProvider>() ?? TimeProvider.System;

    private async ValueTask<bool> HasValidCredentialsAsync(object? user, IReadOnlyDictionary<string, string?> credentials)
    {
        if (user is null)
        {
            // An unknown email costs the same password check as a wrong password (LaraNet; Laravel relies on the
            // timebox alone, which a hash slower than timebox_duration outlasts, telling the two apart).
            CheckAgainstDummyHash(_auth.Hasher, credentials);
            return false;
        }
        var validated = await Provider.ValidateCredentialsAsync(user, credentials, Aborted).ConfigureAwait(false);
        if (validated)
            _auth.Dispatch(Name, user!, static (n, u) => new Validated(n, u));
        return validated;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Hashing.IHasher, string> DummyHashes = new();

    /// <summary>Checks the password against a hash of the configured algorithm and cost, made once per hasher.</summary>
    internal static void CheckAgainstDummyHash(Hashing.IHasher hasher, IReadOnlyDictionary<string, string?> credentials)
    {
        if (!credentials.TryGetValue("password", out var password) || string.IsNullOrEmpty(password))
            return;
        var dummy = DummyHashes.GetValue(hasher, static h => h.Make(Str.Random(40)));
        _ = hasher.Check(password, dummy);
    }

    private async ValueTask<bool> ShouldLoginAsync(IEnumerable<Func<object, IStatefulGuard, ValueTask<bool>>> callbacks, object user)
    {
        foreach (var callback in callbacks)
        {
            if (!await callback(user, this).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    private ValueTask RehashPasswordIfRequiredAsync(object user, IReadOnlyDictionary<string, string?> credentials)
    {
        var rehash = Request.Services?.GetService<Hashing.HashingOptions>()?.RehashOnLogin ?? true;
        return rehash ? Provider.RehashPasswordIfRequiredAsync(user, credentials, false, Aborted) : ValueTask.CompletedTask;
    }

    private async ValueTask<object?> UserFromRecallerAsync(Recaller recaller)
    {
        if (!recaller.IsValid || _recallAttempted)
            return null;
        _recallAttempted = true;
        var user = await Provider.RetrieveByTokenAsync(recaller.Id, recaller.Token, Aborted).ConfigureAwait(false);
        ViaRemember = user is not null;
        if (user is null)
            return null;
        // The cookie carries a MAC of the password hash it was issued with: a changed password ends it.
        var password = Provider.GetAuthPassword(user) ?? string.Empty;
        return FixedTime.AreEqual(HashPasswordForCookie(password), recaller.Hash) || FixedTime.AreEqual(password, recaller.Hash)
            ? user
            : null;
    }

    private Recaller? Recaller()
    {
        if (!Request.IsWeb())
            return null;
        return Request.EncryptedCookie(RecallerName) is { } value ? new Recaller(value) : null;
    }

    private void UpdateSession(string id)
    {
        var session = Request.Session();
        session.Put(SessionKey, id);
        // M9's cookie-login key would otherwise outlive this login and name another user (review n6).
        session.Remove(SessionAuth.UserIdKey);
        session.Regenerate();
    }

    private async ValueTask CycleRememberTokenAsync(object user)
    {
        var token = Str.Random(60);
        Provider.SetRememberToken(user, token);
        await Provider.UpdateRememberTokenAsync(user, token, Aborted).ConfigureAwait(false);
    }

    private void QueueRecallerCookie(object user)
    {
        UnqueueRecaller();
        if (string.IsNullOrEmpty(Provider.GetRememberToken(user)))
        {
            // A user type without a remember token (no RememberToken property, or a provider that does not store
            // it): Laravel queues "id||hash", a cookie that can never sign anyone in. Say so and queue nothing.
            Request.Services?.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Auth.SessionGuard")
                .LogWarning(
                    "Remember me was asked for, but the [{Guard}] guard's provider returned no remember token for {UserType} after setting one: no remember cookie is queued. Give the user type a remember token (getRememberTokenName).",
                    Name, user.GetType().Name);
            return;
        }
        var value = Provider.GetAuthIdentifier(user) + "|" + Provider.GetRememberToken(user) + "|" + HashPasswordForCookie(Provider.GetAuthPassword(user));
        Request.QueueEncryptedCookie(RecallerName, value, RememberDuration);
    }

    private void ClearUserDataFromStorage()
    {
        if (!Request.IsWeb())
            return;
        Request.Session().Remove(SessionKey);
        Request.Session().Remove(SessionAuth.UserIdKey);
        UnqueueRecaller();
        if (Request.Cookie(RecallerName) is not null)
            Request.Queue(Cookies.Build(Request, RecallerName, string.Empty, TimeSpan.Zero));
    }

    private bool HasQueuedRecaller()
    {
        var cookies = Request.WebState?.QueuedCookies;
        if (cookies is null)
            return false;
        var prefix = _definition.RecallerCookiePrefix;
        for (var i = 0; i < cookies.Count; i++)
        {
            if (cookies[i].StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void UnqueueRecaller()
    {
        var cookies = Request.WebState?.QueuedCookies;
        if (cookies is null)
            return;
        var prefix = _definition.RecallerCookiePrefix;
        for (var i = cookies.Count - 1; i >= 0; i--)
        {
            if (cookies[i].StartsWith(prefix, StringComparison.Ordinal))
                cookies.RemoveAt(i);
        }
    }
}

/// <summary>Laravel's <c>Recaller</c>: the remember cookie's <c>id|token|hash</c>.</summary>
public sealed class Recaller(string value)
{
    private readonly string[] _segments = value.Split('|');

    /// <summary>The user identifier.</summary>
    public string Id => _segments[0];

    /// <summary>The remember token.</summary>
    public string Token => _segments.Length > 1 ? _segments[1] : string.Empty;

    /// <summary>The password MAC.</summary>
    public string Hash => _segments.Length > 2 ? _segments[2] : string.Empty;

    /// <summary><c>valid()</c>: three or more segments with a non-blank identifier and token.</summary>
    public bool IsValid => value.Contains('|') && _segments.Length >= 3
                           && _segments[0].Trim().Length > 0 && _segments[1].Trim().Length > 0;
}

/// <summary>Laravel's <c>Timebox</c>: a call that takes at least a fixed time unless it returns early.</summary>
public sealed class Timebox
{
    private bool _earlyReturn;

    /// <summary><c>returnEarly()</c>: the call may return without waiting out its time.</summary>
    public void ReturnEarly() => _earlyReturn = true;

    /// <summary>
    /// <c>call($callback, $microseconds)</c>: runs <paramref name="callback"/> and waits until <paramref name="duration"/>
    /// has passed since it started, unless it called <see cref="ReturnEarly"/>. An exception also waits, then is rethrown.
    /// </summary>
    public static async ValueTask<T> CallAsync<T>(Func<Timebox, ValueTask<T>> callback, TimeSpan duration, TimeProvider? time = null, CancellationToken ct = default)
    {
        time ??= TimeProvider.System;
        var timebox = new Timebox();
        var start = time.GetTimestamp();
        Exception? failure = null;
        T result = default!;
        try
        {
            result = await callback(timebox).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }
        var remainder = duration - time.GetElapsedTime(start);
        if (!timebox._earlyReturn && remainder > TimeSpan.Zero)
            await Task.Delay(remainder, time, ct).ConfigureAwait(false);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return result;
    }
}

/// <summary>Laravel's <c>Str::random</c> and the request helpers the guards share.</summary>
public static class Str
{
    private const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary><c>Str::random($length)</c>: cryptographically random letters and digits.</summary>
    public static string Random(int length) => RandomNumberGenerator.GetString(Alphanumeric, length);
}

/// <summary>Symfony's <c>bearerToken()</c> and <c>getUser()</c>/<c>getPassword()</c> for HTTP Basic.</summary>
public static class BasicCredentials
{
    /// <summary>The user and password of an <c>Authorization: Basic</c> header, or null.</summary>
    public static (string User, string Password)? Read(Request request)
    {
        var header = request.Header("Authorization");
        if (header is null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var colon = decoded.IndexOf(':');
            return colon < 0 ? null : (decoded[..colon], decoded[(colon + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Laravel's <c>$request-&gt;bearerToken()</c>: the text after the last <c>Bearer </c> (case-insensitive) in the
    /// <c>Authorization</c> header, cut at the first comma.
    /// </summary>
    public static string? BearerToken(Request request)
    {
        if (!TryFindBearerToken(request, out var header, out var start, out var length))
            return null;
        return header.Substring(start, length);
    }

    /// <summary>
    /// Where <see cref="BearerToken"/> is in the <c>Authorization</c> header, without copying it out: the token is
    /// <c>header.AsSpan(start, length)</c> (possibly empty). False when there is no <c>Bearer </c>.
    /// </summary>
    internal static bool TryFindBearerToken(Request request, out string header, out int start, out int length)
    {
        header = request.Header("Authorization") ?? string.Empty;
        var position = header.LastIndexOf("Bearer ", StringComparison.OrdinalIgnoreCase);
        if (position < 0)
        {
            start = length = 0;
            return false;
        }
        start = position + 7;
        var comma = header.AsSpan(start).IndexOf(',');
        length = comma >= 0 ? comma : header.Length - start;
        return true;
    }
}
