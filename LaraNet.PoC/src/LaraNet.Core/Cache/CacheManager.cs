using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Cache;

/// <summary>What a store factory receives: the services, the manager (for stores built on other stores) and the clock.</summary>
public sealed record CacheStoreContext(IServiceProvider Services, CacheManager Manager, TimeProvider Time, string Name, string Prefix);

/// <summary>One configured store: Laravel's entry in <c>config/cache.php</c>'s <c>stores</c>.</summary>
public sealed record CacheStoreDefinition(string Driver, Func<CacheStoreContext, ICacheStore> Factory, string? Prefix = null);

/// <summary>
/// The cache configuration, Laravel's <c>config/cache.php</c>: the default store, the key prefix and the stores.
/// <code>
/// services.AddCache(cache =>
/// {
///     cache.Default = "database";
///     cache.Prefix = "myapp_cache_";
///     cache.AddArray("array");
///     cache.AddFile("file", Path.Combine(storage, "framework/cache/data"));
///     cache.AddDatabase("database", sp => sp.GetRequiredService&lt;NpgsqlDataSource&gt;());
///     cache.AddFailover("failover", "database", "array");
///     cache.AddJsonContext(AppJsonContext.Default);
/// });
/// </code>
/// </summary>
public sealed class CacheOptions
{
    private readonly Dictionary<string, Func<CacheStoreContext, ICacheStore>> _drivers = new(StringComparer.Ordinal);

    /// <summary>The store used by <c>CacheManager.Store()</c> and the injected <see cref="CacheRepository"/> (Laravel's <c>default</c>, <c>CACHE_STORE</c>).</summary>
    public string Default { get; set; } = "array";

    /// <summary>
    /// The key prefix for stores that use one (database, redis), unless a store sets its own (Laravel's <c>prefix</c>,
    /// <c>CACHE_PREFIX</c>). The array, file and null stores never prefix, as in Laravel.
    /// </summary>
    public string Prefix { get; set; } = "laranet_cache_";

    /// <summary>The store the <see cref="RateLimiter"/> uses (Laravel's <c>cache.limiter</c>); the default store when null.</summary>
    public string? LimiterStore { get; set; }

    public Dictionary<string, CacheStoreDefinition> Stores { get; } = new(StringComparer.Ordinal);

    /// <summary>The JSON metadata the cache may use, in order. <see cref="CacheJsonContext"/> is always added last.</summary>
    public List<IJsonTypeInfoResolver> JsonResolvers { get; } = [];

    public CacheOptions AddJsonContext(IJsonTypeInfoResolver context)
    {
        ArgumentNullException.ThrowIfNull(context);
        JsonResolvers.Add(context);
        return this;
    }

    public CacheOptions AddStore(string name, CacheStoreDefinition definition)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(definition);
        Stores[name] = definition;
        return this;
    }

    /// <summary>A store of a driver registered with <see cref="Extend"/>.</summary>
    public CacheOptions AddStore(string name, string driver, string? prefix = null)
    {
        if (!_drivers.TryGetValue(driver, out var factory))
            throw new InvalidOperationException($"Driver [{driver}] is not supported.");
        return AddStore(name, new CacheStoreDefinition(driver, factory, prefix));
    }

    /// <summary>Registers a custom driver (Laravel's <c>Cache::extend</c>).</summary>
    public CacheOptions Extend(string driver, Func<CacheStoreContext, ICacheStore> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(driver);
        ArgumentNullException.ThrowIfNull(factory);
        _drivers[driver] = factory;
        return this;
    }

    public CacheOptions AddArray(string name = "array")
        => AddStore(name, new CacheStoreDefinition("array", static c => new ArrayStore(c.Time)));

    /// <param name="name">The store name.</param>
    /// <param name="path">Laravel's <c>path</c> (<c>storage/framework/cache/data</c>).</param>
    /// <param name="lockPath">Laravel's <c>lock_path</c>; <paramref name="path"/> when null.</param>
    /// <param name="permission">Laravel's <c>permission</c>: Unix permissions for new entries.</param>
    public CacheOptions AddFile(string name, string path, string? lockPath = null, UnixFileMode? permission = null)
        => AddStore(name, new CacheStoreDefinition("file", c => new FileStore(path, lockPath, c.Time, permission)));

    /// <param name="name">The store name.</param>
    /// <param name="dataSource">The connection (Laravel's <c>connection</c>); the registered <see cref="DbDataSource"/> when null.</param>
    /// <param name="table">Laravel's <c>table</c>.</param>
    /// <param name="lockTable">Laravel's <c>lock_table</c>.</param>
    /// <param name="prefix">The key prefix; <see cref="Prefix"/> when null.</param>
    /// <param name="lockLottery">Laravel's <c>lock_lottery</c>, 2 in 100 by default.</param>
    /// <param name="lockTimeoutSeconds">Laravel's <c>lock_timeout</c>.</param>
    /// <param name="lockDataSource">Laravel's <c>lock_connection</c>; the cache connection when null.</param>
    /// <param name="pruneLottery">Prune one batch of expired rows on this many writes in that many (1 in 1,000); not in Laravel.</param>
    public CacheOptions AddDatabase(
        string name = "database",
        Func<IServiceProvider, DbDataSource>? dataSource = null,
        string table = "cache",
        string lockTable = "cache_locks",
        string? prefix = null,
        (int Chances, int OutOf)? lockLottery = null,
        int lockTimeoutSeconds = 86400,
        Func<IServiceProvider, DbDataSource>? lockDataSource = null,
        (int Chances, int OutOf)? pruneLottery = null)
        => AddStore(name, new CacheStoreDefinition("database", c => new DatabaseStore(
            dataSource?.Invoke(c.Services) ?? c.Services.GetRequiredService<DbDataSource>(),
            table,
            c.Prefix,
            lockTable,
            lockLottery,
            lockTimeoutSeconds,
            c.Time,
            lockDataSource?.Invoke(c.Services),
            pruneLottery,
            c.Services.GetService<ILoggerFactory>()?.CreateLogger<DatabaseStore>()), prefix));

    public CacheOptions AddNull(string name = "null")
        => AddStore(name, new CacheStoreDefinition("null", static _ => new NullStore()));

    /// <summary>Laravel's <c>failover</c> driver over the named <paramref name="stores"/>, tried in order.</summary>
    public CacheOptions AddFailover(string name, params string[] stores)
        => AddStore(name, new CacheStoreDefinition("failover", c => new FailoverStore(
            n => c.Manager.Store(n), stores, c.Services.GetService<IEventDispatcher>())));
}

/// <summary>
/// Laravel's <c>CacheManager</c>, the <c>Cache</c> facade's root: resolves configured stores by name and keeps one
/// repository per name. Inject <see cref="CacheRepository"/> for the default store, or this for the others.
/// </summary>
public sealed class CacheManager
{
    private readonly CacheOptions _options;
    private readonly IServiceProvider _services;
    private readonly CacheContext _context;
    private readonly ConcurrentDictionary<string, Lazy<CacheRepository>> _stores = new(StringComparer.Ordinal);

    public CacheManager(CacheOptions options, IServiceProvider services, CacheContext context)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        _options = options;
        _services = services;
        _context = context;
        DefaultStoreName = options.Default;
    }

    public CacheContext Context => _context;

    /// <summary>Laravel's <c>getDefaultDriver</c> / <c>setDefaultDriver</c>.</summary>
    public string DefaultStoreName { get; set; }

    /// <summary>The repository for <paramref name="name"/> (the default store when null), built once.</summary>
    public CacheRepository Store(string? name = null)
    {
        name ??= DefaultStoreName;
        return _stores.GetOrAdd(name, n => new Lazy<CacheRepository>(() => Resolve(n))).Value;
    }

    /// <summary>Alias of <see cref="Store"/>.</summary>
    public CacheRepository Driver(string? name = null) => Store(name);

    /// <summary>Builds a new repository for a configured store, without remembering it.</summary>
    public CacheRepository Resolve(string name)
    {
        if (!_options.Stores.TryGetValue(name, out var definition))
            throw new InvalidOperationException($"Cache store [{name}] is not defined.");
        return Build(definition, name);
    }

    /// <summary>A repository for a store that is not in the configuration (Laravel's <c>Cache::build</c>, named <c>ondemand</c>).</summary>
    public CacheRepository Build(CacheStoreDefinition definition, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        name ??= "ondemand";
        var store = definition.Factory(new CacheStoreContext(_services, this, _context.Time, name, definition.Prefix ?? _options.Prefix));
        return Repository(store, name);
    }

    /// <summary>A repository over <paramref name="store"/> (Laravel's <c>Cache::repository</c>).</summary>
    public CacheRepository Repository(ICacheStore store, string? name = null, bool events = true)
        => new(store, name, _context) { Events = events ? _context.Events : null };

    /// <summary>
    /// A new memoized repository over a store (Laravel's <c>Cache::memo</c>). It fires no events of its own. In a request,
    /// use <c>request.CacheMemo()</c>, which keeps one per request.
    /// </summary>
    public CacheRepository CreateMemo(string? name = null)
    {
        name ??= DefaultStoreName;
        return Repository(new MemoizedStore(Store(name)), name, events: false);
    }

    /// <summary>Forgets the built repository, so the next <see cref="Store"/> builds a new one.</summary>
    public CacheManager ForgetDriver(string? name = null)
    {
        _stores.TryRemove(name ?? DefaultStoreName, out _);
        return this;
    }

    /// <summary>Alias of <see cref="ForgetDriver"/>.</summary>
    public void Purge(string? name = null) => ForgetDriver(name);

    /// <summary>The configured store names.</summary>
    public IReadOnlyCollection<string> StoreNames => _options.Stores.Keys;
}

public static class CacheServiceCollectionExtensions
{
    /// <summary>
    /// Registers the cache: <see cref="CacheManager"/>, the default store as <see cref="CacheRepository"/>, the
    /// <see cref="RateLimiter"/> and the shared <see cref="CacheContext"/>. Without any store configured, adds an
    /// <c>array</c> store. Uses the registered <see cref="TimeProvider"/> and <see cref="IEventDispatcher"/> when there are.
    /// </summary>
    public static IServiceCollection AddCache(this IServiceCollection services, Action<CacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.FirstOrDefault(static d => d.ServiceType == typeof(CacheOptions) && d.ImplementationInstance is not null);
        var options = existing?.ImplementationInstance as CacheOptions ?? new CacheOptions();
        configure?.Invoke(options);
        if (existing is not null)
            return services;

        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static sp => new CacheRefreshes(logger: sp.GetService<ILogger<CacheRefreshes>>()));
        services.TryAddSingleton(static sp =>
        {
            var o = sp.GetRequiredService<CacheOptions>();
            if (o.Stores.Count == 0)
                o.AddArray();
            return new CacheContext(
                sp.GetRequiredService<TimeProvider>(),
                new CacheSerializer(o.JsonResolvers),
                sp.GetService<IEventDispatcher>(),
                sp.GetRequiredService<CacheRefreshes>(),
                sp.GetRequiredService<IServiceScopeFactory>());
        });
        services.TryAddSingleton(static sp => new CacheManager(sp.GetRequiredService<CacheOptions>(), sp, sp.GetRequiredService<CacheContext>()));
        services.TryAddSingleton(static sp => sp.GetRequiredService<CacheManager>().Store());
        services.TryAddSingleton(static sp =>
        {
            var manager = sp.GetRequiredService<CacheManager>();
            return new RateLimiter(manager.Store(sp.GetRequiredService<CacheOptions>().LimiterStore));
        });
        services.TryAddSingleton<ThrottleOptions>();
        return services;
    }
}

/// <summary>Laravel's <c>cache()</c> helper and <c>Cache::memo()</c> for the current request.</summary>
public static class RequestCacheExtensions
{
    private const string MemoItemPrefix = "laranet.cache.memo:";

    /// <summary>The default store, or the store <paramref name="name"/> (Laravel's <c>cache()</c> / <c>Cache::store($name)</c>).</summary>
    public static CacheRepository Cache(this Request request, string? name = null)
        => request.Services.GetRequiredService<CacheManager>().Store(name);

    /// <summary>A memoized repository kept for the rest of this request (Laravel's <c>Cache::memo()</c>).</summary>
    public static CacheRepository CacheMemo(this Request request, string? name = null)
    {
        var manager = request.Services.GetRequiredService<CacheManager>();
        var key = MemoItemPrefix + (name ?? manager.DefaultStoreName);
        if (request.GetItem<CacheRepository>(key) is { } memo)
            return memo;
        memo = manager.CreateMemo(name);
        request.SetItem(key, memo);
        return memo;
    }
}
