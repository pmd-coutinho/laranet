using LaraNet.Core.Http;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel's <c>config/auth.php</c>: the default guard, the guards and the user providers. Built by
/// <c>services.AddAuth(o =&gt; ...)</c>, or by the generated <c>GeneratedAuthRegistry.AddAuth</c> from the
/// <c>[Authenticatable]</c> user.
/// </summary>
public sealed class AuthOptions
{
    private readonly Dictionary<string, GuardDefinition> _guards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<IServiceProvider, IUserProvider>> _providers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<IServiceProvider, IUserProvider>> _singletonProviders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<GuardContext, IGuard>> _drivers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PasswordBrokerDefinition> _passwords = new(StringComparer.Ordinal);

    /// <summary><c>defaults.guard</c>. <c>web</c>.</summary>
    public string DefaultGuard { get; set; } = "web";

    /// <summary><c>password_timeout</c>: how long a password confirmation lasts. 10800 seconds (three hours).</summary>
    public TimeSpan PasswordTimeout { get; set; } = TimeSpan.FromSeconds(10800);

    /// <summary>
    /// <c>timebox_duration</c>: the least time a failed <c>Attempt</c> or <c>Validate</c> takes, so a response does not
    /// show whether the email exists. 200 ms, Laravel's value. A successful attempt returns as soon as it is done.
    /// </summary>
    public TimeSpan TimeboxDuration { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>The guards, by name.</summary>
    public IReadOnlyDictionary<string, GuardDefinition> Guards => _guards;

    /// <summary><c>defaults.passwords</c>: the default password broker. <c>users</c>.</summary>
    public string DefaultPasswords { get; set; } = "users";

    /// <summary><c>passwords</c>: the password brokers, by name.</summary>
    public IReadOnlyDictionary<string, PasswordBrokerDefinition> PasswordBrokers => _passwords;

    /// <summary><c>verification.expire</c>: minutes a verification link is valid. 60.</summary>
    public int VerificationExpire { get; set; } = 60;

    /// <summary>
    /// Adds a password broker (<c>auth.passwords.users</c>): tokens in the <c>password_reset_tokens</c> table of the
    /// registered database, valid <paramref name="expire"/> minutes, one per <paramref name="throttle"/> seconds.
    /// Laravel's skeleton values are 60 and 60. <paramref name="configure"/> sets the rest (the cache driver, another
    /// table or database).
    /// </summary>
    public AuthOptions Passwords(string name = "users", string provider = "users", int expire = 60, int throttle = 60, Func<PasswordBrokerDefinition, PasswordBrokerDefinition>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var definition = new PasswordBrokerDefinition(name, provider) { Expire = expire, Throttle = throttle };
        _passwords[name] = configure is null ? definition : configure(definition);
        return this;
    }

    /// <summary>The user provider names.</summary>
    public IReadOnlyCollection<string> Providers => _providers.Keys;

    /// <summary>Adds a session guard (<c>'driver' =&gt; 'session'</c>).</summary>
    public AuthOptions SessionGuard(string name, string provider = "users", TimeSpan? remember = null)
        => Guard(new GuardDefinition(name, GuardDrivers.Session, provider) { Remember = remember });

    /// <summary>
    /// Adds Laravel's <c>token</c> guard: the token is read from the <c>api_token</c> query value, form field, Bearer
    /// header or Basic password, and matched against the user's <paramref name="storageKey"/> column, SHA-256 hashed
    /// first when <paramref name="hash"/> is set.
    /// </summary>
    public AuthOptions TokenGuard(string name, string provider = "users", string inputKey = "api_token", string storageKey = "api_token", bool hash = false)
        => Guard(new GuardDefinition(name, GuardDrivers.Token, provider) { InputKey = inputKey, StorageKey = storageKey, Hash = hash });

    /// <summary>
    /// Adds Sanctum's guard (<c>auth:sanctum</c>): the users of <see cref="SanctumOptions.Guards"/> (the session for a
    /// first-party SPA), then a personal access token from the Bearer header. <paramref name="provider"/> finds the
    /// token's user.
    /// </summary>
    public AuthOptions SanctumGuard(string name = "sanctum", string provider = "users")
        => Guard(new GuardDefinition(name, GuardDrivers.Sanctum, provider));

    /// <summary>
    /// <c>Auth::viaRequest($driver, $callback)</c>: a guard whose user is whatever <paramref name="callback"/> returns
    /// for the request (Laravel's <c>RequestGuard</c>).
    /// </summary>
    public AuthOptions RequestGuard(string name, Func<Request, IUserProvider?, ValueTask<object?>> callback, string? provider = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var driver = "request:" + name;
        _drivers[driver] = context => new RequestGuard(context.Name, callback, context.Request, context.Provider);
        return Guard(new GuardDefinition(name, driver, provider));
    }

    /// <summary>Adds a guard.</summary>
    public AuthOptions Guard(GuardDefinition guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        _guards[guard.Name] = guard;
        return this;
    }

    /// <summary>
    /// <c>Auth::extend($driver, $callback)</c>: a custom guard driver. Use it in a <see cref="GuardDefinition"/>.
    /// </summary>
    public AuthOptions Extend(string driver, Func<GuardContext, IGuard> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(driver);
        _drivers[driver] = factory ?? throw new ArgumentNullException(nameof(factory));
        return this;
    }

    /// <summary>
    /// <c>Auth::provider($name, $callback)</c> and <c>providers.users</c>: a named user provider, built once per request
    /// scope from <paramref name="factory"/> (it may take scoped services such as a <c>DbContext</c>).
    /// </summary>
    public AuthOptions Provider(string name, Func<IServiceProvider, IUserProvider> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _providers[name] = factory ?? throw new ArgumentNullException(nameof(factory));
        _singletonProviders.Remove(name);
        return this;
    }

    /// <summary>
    /// A named user provider that is one shared instance for the whole application: it must be stateless and
    /// thread-safe, since concurrent requests use it.
    /// </summary>
    public AuthOptions Provider(string name, IUserProvider provider)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(provider);
        _providers[name] = _ => provider;
        _singletonProviders.Remove(name);
        return this;
    }

    /// <summary>
    /// A named user provider built once for the whole application, the first time a request needs it. The factory
    /// gets the application's root service provider, never a request's: build the provider from singleton services
    /// only (a hasher, a data source), and keep it stateless and thread-safe, since concurrent requests share it. A
    /// provider that needs scoped services, such as a <c>DbContext</c>, belongs in
    /// <see cref="Provider(string, Func{IServiceProvider, IUserProvider})"/>.
    /// </summary>
    public AuthOptions SingletonProvider(string name, Func<IServiceProvider, IUserProvider> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(factory);
        _singletonProviders[name] = factory;
        _providers[name] = sp => (sp.GetService(typeof(SingletonUserProviders)) as SingletonUserProviders
                                  ?? throw new InvalidOperationException("SingletonProvider needs services.AddAuth(...)."))
            .Get(name);
        return this;
    }

    internal Func<IServiceProvider, IUserProvider>? SingletonProviderFactory(string name)
        => _singletonProviders.TryGetValue(name, out var factory) ? factory : null;

    /// <summary>True when a provider has this name.</summary>
    public bool HasProvider(string name) => _providers.ContainsKey(name);

    /// <summary>Sanctum's <c>config/sanctum.php</c>.</summary>
    public SanctumOptions Sanctum { get; } = new();

    internal Func<IServiceProvider, IUserProvider>? ProviderFactory(string? name)
        => name is not null && _providers.TryGetValue(name, out var factory) ? factory : null;

    internal Func<GuardContext, IGuard>? Driver(string driver) => _drivers.TryGetValue(driver, out var factory) ? factory : null;

    /// <summary>Problems with the configuration: an unknown default guard, provider or driver. <c>Build()</c> reports them.</summary>
    public IEnumerable<string> Problems()
    {
        if (!_guards.ContainsKey(DefaultGuard))
            yield return _guards.Count == 0
                ? $"Auth guard [{DefaultGuard}] is not defined. Add it, for example AuthOptions.SessionGuard(\"{DefaultGuard}\")."
                : $"Auth guard [{DefaultGuard}] is not defined. Set AuthOptions.DefaultGuard to one of: {string.Join(", ", _guards.Keys)}.";
        foreach (var guard in _guards.Values)
        {
            if (guard.Driver is not (GuardDrivers.Session or GuardDrivers.Token or GuardDrivers.Sanctum) && !_drivers.ContainsKey(guard.Driver))
                yield return $"Auth driver [{guard.Driver}] for guard [{guard.Name}] is not defined. Register it with AuthOptions.Extend.";
            if (guard.Driver is GuardDrivers.Session or GuardDrivers.Token or GuardDrivers.Sanctum && (guard.Provider is null || !_providers.ContainsKey(guard.Provider)))
                yield return $"Authentication user provider [{guard.Provider}] for guard [{guard.Name}] is not defined. Register it with AuthOptions.Provider.";
        }
        foreach (var broker in _passwords.Values)
        {
            if (!_providers.ContainsKey(broker.Provider))
                yield return $"Authentication user provider [{broker.Provider}] for password broker [{broker.Name}] is not defined. Register it with AuthOptions.Provider.";
            if (broker.Driver is not ("database" or "cache"))
                yield return $"Password broker [{broker.Name}] has the driver [{broker.Driver}]; use database or cache.";
        }
        foreach (var name in _guards.Values.Any(static g => g.Driver == GuardDrivers.Sanctum) ? Sanctum.Guards : [])
        {
            if (!_guards.ContainsKey(name))
                yield return $"Sanctum guard [{name}] (AuthOptions.Sanctum.Guards) is not defined.";
        }
    }
}

/// <summary>The built-in guard drivers.</summary>
public static class GuardDrivers
{
    public const string Session = "session";
    public const string Token = "token";
    public const string Sanctum = "sanctum";
}

/// <summary>One entry of <c>auth.guards</c>.</summary>
public sealed record GuardDefinition(string Name, string Driver, string? Provider)
{
    /// <summary>Session guard: the remember cookie's lifetime (<c>'remember' =&gt; minutes</c>). 576000 minutes (400 days) by default.</summary>
    public TimeSpan? Remember { get; init; }

    /// <summary>Token guard: the request key (<c>input_key</c>).</summary>
    public string InputKey { get; init; } = "api_token";

    /// <summary>Token guard: the user column (<c>storage_key</c>).</summary>
    public string StorageKey { get; init; } = "api_token";

    /// <summary>Token guard: store and compare SHA-256 hashes (<c>hash</c>).</summary>
    public bool Hash { get; init; }

    private string? _sessionKey;
    private string? _recallerName;
    private string? _recallerCookiePrefix;
    private string? _passwordHashKey;

    internal string SessionKey => _sessionKey ??= "login_" + Name + "_" + SessionGuard.ClassHash;
    internal string RecallerName => _recallerName ??= "remember_" + Name + "_" + SessionGuard.ClassHash;
    internal string RecallerCookiePrefix => _recallerCookiePrefix ??= RecallerName + "=";
    internal string PasswordHashKey => _passwordHashKey ??= "password_hash_" + Name;
}

/// <summary>What a custom guard driver gets (<see cref="AuthOptions.Extend"/>).</summary>
public sealed record GuardContext(string Name, GuardDefinition Definition, Request Request, IUserProvider? Provider, AuthManager Auth);

/// <summary>Sanctum's <c>config/sanctum.php</c>.</summary>
public sealed class SanctumOptions
{
    /// <summary>
    /// <c>stateful</c>: the hosts (with port) whose requests get session authentication through
    /// <c>EnsureFrontendRequestsAreStateful</c>. Sanctum's default list; add the application's own host.
    /// </summary>
    public IList<string> Stateful { get; } = new List<string> { "localhost", "localhost:3000", "127.0.0.1", "127.0.0.1:8000", "::1" };

    /// <summary><c>guard</c>: the guards Sanctum asks before looking for a token. <c>["web"]</c>.</summary>
    public IList<string> Guards { get; } = new List<string> { "web" };

    /// <summary><c>expiration</c>: minutes after creation when every token expires, or null (only <c>expires_at</c> applies).</summary>
    public int? Expiration { get; set; }

    /// <summary><c>token_prefix</c>: prepended to new tokens, for secret scanners.</summary>
    public string TokenPrefix { get; set; } = string.Empty;

    /// <summary>The <c>tokenable_type</c> stored with tokens of each user type. Defaults to the provider name.</summary>
    public string? TokenableType { get; set; }

    /// <summary>
    /// M25: <c>middleware.validate_csrf_token</c>: stateful requests check the CSRF token (Sanctum's default). Turn it
    /// off only when another layer checks it.
    /// </summary>
    public bool ValidateCsrfToken { get; set; } = true;

    /// <summary>M25: <c>middleware.authenticate_session</c>: stateful requests end when the password changes (Sanctum's default).</summary>
    public bool AuthenticateSession { get; set; } = true;

    /// <summary>Update <c>last_used_at</c> when a token authenticates (Sanctum's default).</summary>
    public bool TrackLastUsedAt { get; set; } = true;
}
