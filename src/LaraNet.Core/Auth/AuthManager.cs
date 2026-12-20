using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>Auth</c> facade for one request: <c>request.Auth()</c>. It builds each guard once per request
/// (guards hold the request's user, so nothing is shared between requests) and forwards <c>AttemptAsync</c>,
/// <c>UserAsync</c>, <c>CheckAsync</c>, <c>IdAsync</c>, <c>LoginAsync</c>, <c>LogoutAsync</c> and the rest to the
/// default guard, as <c>Auth::attempt</c> forwards to <c>Auth::guard()</c>.
/// </summary>
public sealed partial class AuthManager
{
    private string? _guard0Name;
    private IGuard? _guard0;

    private string? _provider0Name;
    private IUserProvider? _provider0;

    private string? _defaultGuard;

    // P5: what most requests never need (a second guard or provider, M19's ActingAs hook) is kept in one object, made
    // on first use, so the manager every authenticated request builds is 80 B instead of 104 B.
    private Overflow? _overflow;

    private sealed class Overflow
    {
        internal Dictionary<string, IGuard>? Guards;
        internal Dictionary<string, IUserProvider>? Providers;
        internal ActingAsHook? ActingAs;
        internal bool ActingAsQuiet;
    }

    internal AuthManager(Request request, AuthOptions options)
    {
        Request = request;
        Options = options;
    }

    /// <summary>The request this manager serves.</summary>
    public Request Request { get; }

    /// <summary>The configuration (<c>config/auth.php</c>).</summary>
    public AuthOptions Options { get; }

    /// <summary>The default guard for this request: the configured one, or the one <see cref="ShouldUse"/> chose.</summary>
    public string DefaultGuardName => _defaultGuard ?? Options.DefaultGuard;

    /// <summary><c>Auth::guard($name)</c>: the named guard, or the default one.</summary>
    public IGuard Guard(string? name = null)
    {
        name ??= DefaultGuardName;
        if (_guard0 is not null && string.Equals(_guard0Name, name, StringComparison.Ordinal))
            return _guard0;
        if (_overflow?.Guards is { } overflowGuards && overflowGuards.TryGetValue(name, out var guard))
            return guard;
        if (!Options.Guards.TryGetValue(name, out var definition))
            throw new InvalidOperationException($"Auth guard [{name}] is not defined.");
        guard = Create(definition);
        if (_guard0 is null)
        {
            _guard0Name = name;
            _guard0 = guard;
        }
        else
        {
            ((_overflow ??= new Overflow()).Guards ??= new Dictionary<string, IGuard>(StringComparer.Ordinal))[name] = guard;
        }
        if (TestingHooks.On)
            ActAs(name, guard); // M19: ActingAs sets the test's user on the guard
        return guard;
    }

    /// <summary>The named guard as a stateful (session) guard; throws for a token or request guard.</summary>
    public IStatefulGuard StatefulGuard(string? name = null)
        => Guard(name) as IStatefulGuard ?? throw new InvalidOperationException($"Auth guard [{name ?? DefaultGuardName}] is not a stateful guard; it cannot log users in.");

    /// <summary>
    /// <c>Auth::shouldUse($name)</c>: makes <paramref name="name"/> the default guard for the rest of the request. The
    /// <c>auth</c> middleware calls it with the guard that authenticated the request.
    /// </summary>
    public void ShouldUse(string? name)
    {
        // Laravel's shouldUse(null) takes getDefaultDriver(), which an earlier shouldUse($name) has already changed
        // (setDefaultDriver writes the config), so null keeps the current default guard. (M19 phase 2a: ActingAs on a
        // named guard, then the auth middleware without a guard.)
        name ??= DefaultGuardName;
        _defaultGuard = name;
    }

    /// <summary><c>Auth::createUserProvider($name)</c>: the named provider, built once per request.</summary>
    public IUserProvider? CreateUserProvider(string? name)
    {
        if (name is null)
            return null;
        if (_provider0 is not null && string.Equals(_provider0Name, name, StringComparison.Ordinal))
            return _provider0;
        if (_overflow?.Providers is { } overflowProviders && overflowProviders.TryGetValue(name, out var provider))
            return provider;
        var factory = Options.ProviderFactory(name)
                      ?? throw new InvalidOperationException($"Authentication user provider [{name}] is not defined.");
        provider = factory(Request.Services);
        if (_provider0 is null)
        {
            _provider0Name = name;
            _provider0 = provider;
        }
        else
        {
            ((_overflow ??= new Overflow()).Providers ??= new Dictionary<string, IUserProvider>(StringComparer.Ordinal))[name] = provider;
        }
        return provider;
    }

    /// <summary><c>Auth::user()</c> on the default guard.</summary>
    public ValueTask<object?> UserAsync() => Guard().UserAsync();

    /// <summary><c>Auth::user()</c> on the default guard, as <typeparamref name="TUser"/>.</summary>
    public async ValueTask<TUser?> UserAsync<TUser>() where TUser : class => await Guard().UserAsync().ConfigureAwait(false) as TUser;

    /// <summary><c>Auth::check()</c>.</summary>
    public ValueTask<bool> CheckAsync() => Guard().CheckAsync();

    /// <summary><c>Auth::guest()</c>.</summary>
    public ValueTask<bool> GuestAsync() => Guard().GuestAsync();

    /// <summary><c>Auth::id()</c>.</summary>
    public ValueTask<string?> IdAsync() => Guard().IdAsync();

    /// <summary><c>Auth::validate($credentials)</c>.</summary>
    public ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials) => Guard().ValidateAsync(credentials);

    /// <summary><c>Auth::attempt($credentials, $remember)</c>.</summary>
    public ValueTask<bool> AttemptAsync(IReadOnlyDictionary<string, string?> credentials, bool remember = false)
        => StatefulGuard().AttemptAsync(credentials, remember);

    /// <summary><c>Auth::once($credentials)</c>.</summary>
    public ValueTask<bool> OnceAsync(IReadOnlyDictionary<string, string?> credentials) => StatefulGuard().OnceAsync(credentials);

    /// <summary><c>Auth::login($user, $remember)</c>.</summary>
    public ValueTask LoginAsync(object user, bool remember = false) => StatefulGuard().LoginAsync(user, remember);

    /// <summary><c>Auth::loginUsingId($id, $remember)</c>: the user, or null when there is none.</summary>
    public ValueTask<object?> LoginUsingIdAsync(string id, bool remember = false) => StatefulGuard().LoginUsingIdAsync(id, remember);

    /// <summary><c>Auth::logout()</c>.</summary>
    public ValueTask LogoutAsync() => StatefulGuard().LogoutAsync();

    /// <summary>
    /// <c>Auth::logoutOtherDevices($password)</c> on the default (session) guard: rehashes the password so every
    /// other session fails <c>auth.session</c> and every remember cookie stops working.
    /// </summary>
    public ValueTask LogoutOtherDevicesAsync(string password)
        => (Guard() as SessionGuard ?? throw new InvalidOperationException($"logoutOtherDevices needs a session guard; [{DefaultGuardName}] is not one.")).LogoutOtherDevicesAsync(password);

    /// <summary><c>Auth::viaRemember()</c>.</summary>
    public bool ViaRemember => Guard() is IStatefulGuard { ViaRemember: true };

    /// <summary>Called by a guard when it has a user: the default guard's user becomes the request's user (<c>[CurrentUser]</c>).</summary>
    internal void OnUser(IGuard guard, object? user)
    {
        if (!string.Equals(guard.Name, DefaultGuardName, StringComparison.Ordinal))
            return;
        Request.SetItem(AuthRequestExtensions.UserItemKey, user);
        Request.SetItem(UserIdItemKey, user is not null && guard.Provider is { } provider ? provider.GetAuthIdentifier(user) : null);
    }

    /// <summary>The request item holding the default guard's user identifier, which <c>ThrottleRequests</c> keys signed-in users by.</summary>
    internal const string UserIdItemKey = "LaraNet.Auth.UserId";

    internal void Dispatch<TEvent>(Func<TEvent> create) where TEvent : class
    {
        if (TestingHooks.On && _overflow is { ActingAsQuiet: true })
            return; // M19: ActingAs raised Authenticated once, when it was called, as Laravel's be() does
        if (Request.Services?.GetService(typeof(IEventDispatcher)) is IEventDispatcher events && events.HasListeners<TEvent>())
            events.Dispatch(create());
    }

    internal void Dispatch<TEvent, T1>(T1 arg1, Func<T1, TEvent> create) where TEvent : class
    {
        if (TestingHooks.On && _overflow is { ActingAsQuiet: true })
            return;
        if (Request.Services?.GetService(typeof(IEventDispatcher)) is IEventDispatcher events && events.HasListeners<TEvent>())
            events.Dispatch(create(arg1));
    }

    internal void Dispatch<TEvent, T1, T2>(T1 arg1, T2 arg2, Func<T1, T2, TEvent> create) where TEvent : class
    {
        if (TestingHooks.On && _overflow is { ActingAsQuiet: true })
            return;
        if (Request.Services?.GetService(typeof(IEventDispatcher)) is IEventDispatcher events && events.HasListeners<TEvent>())
            events.Dispatch(create(arg1, arg2));
    }

    internal void Dispatch<TEvent, T1, T2, T3>(T1 arg1, T2 arg2, T3 arg3, Func<T1, T2, T3, TEvent> create) where TEvent : class
    {
        if (TestingHooks.On && _overflow is { ActingAsQuiet: true })
            return;
        if (Request.Services?.GetService(typeof(IEventDispatcher)) is IEventDispatcher events && events.HasListeners<TEvent>())
            events.Dispatch(create(arg1, arg2, arg3));
    }

    internal IHasher Hasher => Request.Services.GetService<IHasher>() ?? DefaultHasher;

    private static readonly HashManager DefaultHasher = new();

    private IGuard Create(GuardDefinition definition)
    {
        var provider = CreateUserProvider(definition.Provider);
        switch (definition.Driver)
        {
            case GuardDrivers.Session:
                return new SessionGuard(definition, provider!, this);
            case GuardDrivers.Token:
                return new TokenGuard(definition, provider!, this);
            case GuardDrivers.Sanctum:
                return new SanctumRequestGuard(definition, provider, this);
        }
        var factory = Options.Driver(definition.Driver)
                      ?? throw new InvalidOperationException($"Auth driver [{definition.Driver}] for guard [{definition.Name}] is not defined.");
        return factory(new GuardContext(definition.Name, definition, Request, provider, this));
    }

    /// <summary>Credentials without any key that contains <c>password</c>, for events.</summary>
    internal static IReadOnlyDictionary<string, string?> WithoutPasswords(IReadOnlyDictionary<string, string?> credentials)
    {
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in credentials)
        {
            if (!key.Contains("password", StringComparison.OrdinalIgnoreCase))
                copy[key] = value;
        }
        return copy;
    }
}

/// <summary>Laravel's <c>Guard</c> contract.</summary>
public interface IGuard
{
    /// <summary>The guard's name (<c>web</c>, <c>api</c>).</summary>
    string Name { get; }

    /// <summary>The guard's user provider, or null for a request guard without one.</summary>
    IUserProvider? Provider { get; }

    /// <summary><c>user()</c>: the authenticated user, resolved once per request.</summary>
    ValueTask<object?> UserAsync();

    /// <summary><c>check()</c>.</summary>
    async ValueTask<bool> CheckAsync() => await UserAsync().ConfigureAwait(false) is not null;

    /// <summary><c>guest()</c>.</summary>
    async ValueTask<bool> GuestAsync() => !await CheckAsync().ConfigureAwait(false);

    /// <summary><c>id()</c>.</summary>
    async ValueTask<string?> IdAsync()
        => await UserAsync().ConfigureAwait(false) is { } user && Provider is { } provider ? provider.GetAuthIdentifier(user) : null;

    /// <summary><c>validate($credentials)</c>: true when the credentials are valid, without logging in.</summary>
    ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials);

    /// <summary><c>hasUser()</c>: true when the user is already resolved, without resolving it.</summary>
    bool HasUser { get; }

    /// <summary><c>setUser($user)</c>.</summary>
    void SetUser(object user);

    /// <summary><c>forgetUser()</c>.</summary>
    void ForgetUser();
}

/// <summary>Laravel's <c>StatefulGuard</c>: a guard that remembers the user between requests.</summary>
public interface IStatefulGuard : IGuard
{
    /// <summary><c>attempt($credentials, $remember)</c>.</summary>
    ValueTask<bool> AttemptAsync(IReadOnlyDictionary<string, string?> credentials, bool remember = false);

    /// <summary><c>attemptWhen($credentials, $callbacks, $remember)</c>: each callback must accept the user.</summary>
    ValueTask<bool> AttemptWhenAsync(IReadOnlyDictionary<string, string?> credentials, IEnumerable<Func<object, IStatefulGuard, ValueTask<bool>>> callbacks, bool remember = false);

    /// <summary><c>once($credentials)</c>: logs in for this request only.</summary>
    ValueTask<bool> OnceAsync(IReadOnlyDictionary<string, string?> credentials);

    /// <summary><c>login($user, $remember)</c>.</summary>
    ValueTask LoginAsync(object user, bool remember = false);

    /// <summary><c>loginUsingId($id, $remember)</c>: the user, or null.</summary>
    ValueTask<object?> LoginUsingIdAsync(string id, bool remember = false);

    /// <summary><c>onceUsingId($id)</c>: the user, or null.</summary>
    ValueTask<object?> OnceUsingIdAsync(string id);

    /// <summary><c>viaRemember()</c>: the user came from the remember cookie.</summary>
    bool ViaRemember { get; }

    /// <summary><c>logout()</c>.</summary>
    ValueTask LogoutAsync();
}

public static class AuthManagerRequestExtensions
{
    /// <summary>
    /// <c>Auth</c> for this request: <c>await request.Auth().AttemptAsync(...)</c>,
    /// <c>request.Auth().Guard("api")</c>. Needs <c>services.AddAuth(...)</c>.
    /// </summary>
    public static AuthManager Auth(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.AuthManager is { } existing)
            return existing;
        var options = request.Services?.GetService(typeof(AuthOptions)) as AuthOptions
                      ?? throw new InvalidOperationException("request.Auth() needs services.AddAuth(...).");
        var manager = new AuthManager(request, options);
        request.AuthManager = manager;
        if (request.InKernel && request.Services is { } services)
            ActiveAuthTable.Set(services, manager);
        else if (request.Services?.GetService(typeof(GuardCurrentPasswordVerifier)) is GuardCurrentPasswordVerifier verifier)
            verifier.Auth = manager;
        if (TestingHooks.On)
            manager.UseActingAsGuard(); // M19: ActingAs's guard becomes the default (Auth::shouldUse)
        return manager;
    }
}

/// <summary>
/// Zero-allocation map from an active request's scoped <see cref="IServiceProvider"/> to its <see cref="AuthManager"/>,
/// so <see cref="GuardCurrentPasswordVerifier"/> works without eager scoped DI resolution on every authenticated request.
/// </summary>
internal static class ActiveAuthTable
{
    private const int Capacity = 1024;
    private const int Mask = Capacity - 1;
    private const int MaxProbe = 16;

    private struct Slot
    {
        public IServiceProvider? Key;
        public AuthManager? Value;
    }

    private static readonly Slot[] s_slots = new Slot[Capacity];
    private static System.Collections.Concurrent.ConcurrentDictionary<IServiceProvider, AuthManager>? s_overflow;

    public static void Set(IServiceProvider key, AuthManager value)
    {
        var start = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key) & Mask;
        var firstEmpty = -1;
        for (var i = 0; i < MaxProbe; i++)
        {
            var idx = (start + i) & Mask;
            var existing = Volatile.Read(ref s_slots[idx].Key);
            if (ReferenceEquals(existing, key))
            {
                Volatile.Write(ref s_slots[idx].Value, value);
                return;
            }
            if (existing is null && firstEmpty < 0)
                firstEmpty = idx;
        }
        if (firstEmpty >= 0
            && Interlocked.CompareExchange(ref s_slots[firstEmpty].Key, key, null) is null)
        {
            Volatile.Write(ref s_slots[firstEmpty].Value, value);
            return;
        }
        for (var i = 0; i < MaxProbe; i++)
        {
            var idx = (start + i) & Mask;
            if (Volatile.Read(ref s_slots[idx].Key) is null
                && Interlocked.CompareExchange(ref s_slots[idx].Key, key, null) is null)
            {
                Volatile.Write(ref s_slots[idx].Value, value);
                return;
            }
        }
        (s_overflow ?? EnsureOverflow())[key] = value;
    }

    public static AuthManager? TryGet(IServiceProvider key)
    {
        var start = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key) & Mask;
        for (var i = 0; i < MaxProbe; i++)
        {
            var idx = (start + i) & Mask;
            if (ReferenceEquals(Volatile.Read(ref s_slots[idx].Key), key))
                return Volatile.Read(ref s_slots[idx].Value);
        }
        return s_overflow is { } overflow && overflow.TryGetValue(key, out var value) ? value : null;
    }

    public static void Remove(IServiceProvider key)
    {
        var start = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key) & Mask;
        for (var i = 0; i < MaxProbe; i++)
        {
            var idx = (start + i) & Mask;
            if (ReferenceEquals(Volatile.Read(ref s_slots[idx].Key), key))
            {
                Volatile.Write(ref s_slots[idx].Value, null);
                Volatile.Write(ref s_slots[idx].Key, null);
                return;
            }
        }
        s_overflow?.TryRemove(key, out _);
    }

    private static System.Collections.Concurrent.ConcurrentDictionary<IServiceProvider, AuthManager> EnsureOverflow()
    {
        var created = new System.Collections.Concurrent.ConcurrentDictionary<IServiceProvider, AuthManager>(ReferenceEqualityComparer.Instance);
        return Interlocked.CompareExchange(ref s_overflow, created, null) ?? created;
    }
}

/// <summary>Builds credential dictionaries: <c>Credentials.Of(("email", email), ("password", password))</c>.</summary>
public static class Credentials
{
    /// <summary>The credentials, in order.</summary>
    public static IReadOnlyDictionary<string, string?> Of(params (string Key, string? Value)[] values)
    {
        var credentials = new Dictionary<string, string?>(values.Length, StringComparer.Ordinal);
        foreach (var (key, value) in values)
            credentials[key] = value;
        return credentials;
    }
}
