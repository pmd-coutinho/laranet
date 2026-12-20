using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Cache;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Web;
using LaraNet.Core.Queue;
using LaraNet.Data;
using LaraNet.Data.Events;
using LaraNet.Data.Queue;
using LaraNet.Data.Validation;
using LaraNet.Generated;
using LaraNet.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Publishing.App.App.Http.Controllers;
using Publishing.App.App.Http.Middleware;
using Publishing.App.App.Services;
using Publishing.Data;

namespace Publishing.App.App.Providers;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    private readonly string? _connectionString;
    private readonly int _maxPoolSize;
    private readonly Action<DbContextOptionsBuilder>? _configureDbContext;
    private readonly string _sessionStore;
    private readonly string _cacheStore;
    private readonly int _queueRetryAfterSeconds;
    private readonly bool _enableMetrics;

    public AppServiceProvider()
        : this(
            Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING"),
            int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var parsed)
                ? parsed
                : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize)
    {
    }

    public AppServiceProvider(
        string? connectionString,
        int maxPoolSize = PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize,
        Action<DbContextOptionsBuilder>? configureDbContext = null,
        string? sessionStore = null,
        string? cacheStore = null,
        int queueRetryAfterSeconds = 30,
        bool enableMetrics = false)
    {
        _connectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        _queueRetryAfterSeconds = queueRetryAfterSeconds > 0 ? queueRetryAfterSeconds : 30;
        _enableMetrics = enableMetrics;
        // M9: sessions live in PostgreSQL when there is a database, otherwise in the encrypted cookie.
        _sessionStore = (sessionStore ?? Environment.GetEnvironmentVariable("LARANET_SESSION_STORE"))?.ToLowerInvariant() switch
        {
            "cookie" => "cookie",
            "cache" => "cache",
            "database" when _connectionString is not null => "database",
            "database" => throw new ArgumentException("The database session store needs a connection string."),
            null or "" => _connectionString is null ? "cookie" : "database",
            var other => throw new ArgumentException($"Unsupported session store '{other}'. Use: cookie, database, cache.")
        };
        // M13: the default cache store. The array store keeps the cached post list in process.
        _cacheStore = (cacheStore ?? Environment.GetEnvironmentVariable("LARANET_CACHE_STORE"))?.ToLowerInvariant() switch
        {
            null or "" or "array" => "array",
            "file" => "file",
            "null" => "null",
            "database" when _connectionString is not null => "database",
            "database" => throw new ArgumentException("The database cache store needs a connection string."),
            var other => throw new ArgumentException($"Unsupported cache store '{other}'. Use: array, file, database, null.")
        };
        _maxPoolSize = maxPoolSize > 0 ? maxPoolSize : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
        _configureDbContext = configureDbContext;
    }

    public override void Register(IServiceCollection services)
    {
        // Register source-generated controllers (zero reflection)
        GeneratedRouteRegistry.RegisterControllers(services);
        // WWW-Authenticate: Bearer on the 401 from AuthorAuthenticationMiddleware and from [CurrentUser]/[Can].
        services.AddAuthenticationChallenge("Bearer");

        // Register application services, route model binders & functional middlewares
        services.AddScoped<IUserService, InMemoryUserService>();
        services.AddSingleton(new PilotMetricsCollector(_enableMetrics));

        if (_connectionString is not null)
        {
            services.AddPublishingData(_connectionString, _maxPoolSize, configureDbContext: _configureDbContext,
                configureDbContextWithServices: static (sp, options) => options.AddLaraNetInterceptors(sp));
            services.AddLaraNetData<PublishingDbContext>();
            // M16: the queue (config/queue.php) on PostgreSQL. Queued broadcasts go to the "default" queue, worked by
            // a worker in this process; publication notifications go to "notifications", worked when the app runs
            // with --enable-worker (or by a separate `queue:work database --queue=notifications` process).
            var retryAfter = _queueRetryAfterSeconds;
            services.AddQueue(queue =>
            {
                queue.AddDatabase("database", static sp => sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), opts => opts.RetryAfter = retryAfter);
                queue.AddSync();
            });
            services.AddQueueData<PublishingDbContext>();
            services.AddModelObserver<PostNotificationEntity, Publishing.App.App.Jobs.PublicationNotificationObserver>();
            services.AddQueueWorker(static worker =>
            {
                worker.Queue = "default";
                worker.Options.Sleep = 1;
            });
        }
        else
        {
            services.AddInMemoryPublishingData();
        }

        // Stateless adapters/controllers are resolved once per request. Avoid growing the
        // scope's service cache while keeping the store and DbContext request-scoped.
        // (Route model binders and DraftEditPolicy are registered transient by RegisterControllers.)
        services.Replace(ServiceDescriptor.Transient<PostController, PostController>());
        services.Replace(ServiceDescriptor.Transient<DirectPublishingController, DirectPublishingController>());
        services.Replace(ServiceDescriptor.Transient<HelperPublishingController, HelperPublishingController>());

        // These middlewares keep all state on the request or in method locals.
        services.AddSingleton<RequestTimingMiddleware>();
        services.AddSingleton<CorrelationIdMiddleware>();
        services.AddSingleton<AuthMiddleware>();
        services.AddSingleton(_ => new AuthorTokenAuthenticator(
            Environment.GetEnvironmentVariable("LARANET_AUTH_SIGNING_KEY")));
        services.AddSingleton<AuthorAuthenticationMiddleware>();

        // M4: per-request authorizer (zero reflection, no ambient state).
        services.AddAuthorizer();

        // M9: the web group. API routes never resolve any of it.
        services.AddWeb(options => options.KeysDirectory = Environment.GetEnvironmentVariable("LARANET_KEYS_DIRECTORY"));
        // M17: the session guard over the seeded authors (config/auth.php); the web group restores its user.
        // M17 phase 2: with PostgreSQL the users are the authors table (AuthorAccounts): they register, reset their
        // password (the password_reset_tokens table, Laravel's skeleton expire and throttle of 60) and verify their
        // email. Without a database the seeded authors stay fixed, as in phase 1.
        var withDatabase = _connectionString is not null;
        services.AddAuth(auth =>
        {
            auth.SingletonProvider("users", withDatabase
                ? static sp => new AuthorAccounts(sp.GetRequiredService<LaraNet.Core.Hashing.IHasher>(), sp.GetRequiredService<Npgsql.NpgsqlDataSource>())
                : static sp => new SessionAuthors(sp.GetRequiredService<LaraNet.Core.Hashing.IHasher>()))
                .SessionGuard("web");
            // config/auth.php's timebox_duration (Laravel's default is 200 ms). The broker hashes the new token with
            // bcrypt inside the timebox (about 180 ms at cost 12 here), so 200 ms barely covers it. At 500 ms a sent
            // link, an unknown address and a throttled one answer in the same time; the mail itself goes after the
            // response (AuthorAccount). Without a database there is no broker, and the sign-in keeps Laravel's 200 ms.
            if (withDatabase)
            {
                auth.TimeboxDuration = TimeSpan.FromMilliseconds(500);
                auth.Passwords("users", provider: "users", expire: 60, throttle: 60, configure: static broker => broker with
                {
                    DataSource = static sp => sp.GetRequiredService<Npgsql.NpgsqlDataSource>(),
                });
            }
        });
        // The verification link is a temporary signed URL rooted at APP_URL, like every link in the mails.
        services.AddSignedUrls(Publishing.App.App.Notifications.AppNotifications.AppUrlFromEnvironment());
        if (withDatabase)
            services.AddLaraNetPresenceVerifier<PublishingDbContext>();
        // M10: the pages and error pages are Blade-style views; @can runs the policies for the session author.
        services.AddViewUser<AuthenticatedAuthor>();
        services.Replace(ServiceDescriptor.Singleton<IHtmlErrorPages, Publishing.App.App.Http.Views.ViewErrorPages>());
        // M14: the lang/ files are embedded at build time; the pages and validation messages are in English and Portuguese.
        services.AddTranslator(options =>
        {
            options.AddAssembly(typeof(AppServiceProvider).Assembly);
            foreach (var locale in Publishing.App.App.Http.Requests.LocaleRequest.Supported)
                options.SupportedLocales.Add(locale);
        });
        if (_sessionStore == "database")
            services.AddPostgresSessions(static sp => sp.GetRequiredService<Npgsql.NpgsqlDataSource>());

        // M13: the cache (config/cache.php), the cached post list, and optionally cache-backed sessions.
        services.AddCache(options =>
        {
            options.Default = _cacheStore;
            options.AddArray();
            options.AddNull();
            options.AddFile("file", Environment.GetEnvironmentVariable("LARANET_CACHE_PATH")
                ?? Path.Combine(Path.GetTempPath(), "laranet-cache"));
            if (_connectionString is not null)
                options.AddDatabase(dataSource: static sp => sp.GetRequiredService<Npgsql.NpgsqlDataSource>());
            options.AddJsonContext(PublishedPostsCacheJsonContext.Default);
        });
        services.AddSingleton<PublishedPostsCache>();
        // M18: mail (config/mail.php) and notifications; a published post notifies its author by mail and in the database.
        Publishing.App.App.Notifications.AppNotifications.Register(services, withDatabase: _connectionString is not null);
        if (_sessionStore == "cache")
            services.AddCacheSessions();
        var publicDirectory = Path.Combine(AppContext.BaseDirectory, "public");
        if (Directory.Exists(publicDirectory))
            services.AddStaticFiles(publicDirectory);

        // M11: the Vue pages under /inertia. SSR is on when LARANET_INERTIA_SSR=1 (node bootstrap/ssr/app.js).
        services.AddVite(new ViteOptions { PublicPath = publicDirectory });
        services.AddInertia(options =>
        {
            options.JsonTypeInfoResolver = Publishing.App.App.Http.InertiaPages.AppInertiaJsonContext.Default;
            options.Ssr.Enabled = Environment.GetEnvironmentVariable("LARANET_INERTIA_SSR") is "1" or "true";
            options.Ssr.EnsureBundleExists = false;
        });
        services.AddInertiaMiddleware<Publishing.App.App.Http.InertiaPages.AppInertiaMiddleware>();
        services.AddInertiaErrorPages(Publishing.App.App.Http.Controllers.Vue.InertiaErrors.Render);

        // M12: broadcasting (config/broadcasting.php and config/reverb.php). The websocket server runs in this process on
        // the app's port; the "reverb" connection broadcasts to it directly. The channel rules are the [BroadcastChannel]
        // classes, mapped by the source generator.
        var broadcastApp = BroadcastApp();
        services.AddBroadcastServer(options => options.Apps.Add(broadcastApp));
        services.AddBroadcasting(options =>
        {
            options.AddServer("reverb", broadcastApp);
            options.Default = "reverb";
            options.JsonTypeInfoResolver = Publishing.App.App.Broadcasting.LiveBroadcastJsonContext.Default;
            options.UserIdentifier = static user => (user as Publishing.Data.AuthenticatedAuthor)?.IdText;
            options.Channels(static channels => channels.Map());
        });

        // M20: file storage (local private disk + public disk for post cover images). The public disk is reached at
        // /storage through the public/storage link, which Boot creates (storage:link) when it is missing.
        var storageRoot = Environment.GetEnvironmentVariable("LARANET_STORAGE_ROOT")
            ?? Path.Combine(AppContext.BaseDirectory, "storage");
        _storageLinks[Path.Combine(publicDirectory, "storage")] = Path.Combine(storageRoot, "app", "public");
        services.AddStorage(storage =>
        {
            storage.Default = "local";
            storage.AddLocal("local", o =>
            {
                o.Root = Path.Combine(storageRoot, "app", "private");
                o.Serve = true;
            });
            storage.AddPublic("public", o =>
            {
                o.Root = Path.Combine(storageRoot, "app", "public");
                o.Url = "/storage";
            });
            foreach (var (link, target) in _storageLinks)
                storage.Links[link] = target;
        });
    }

    /// <summary>
    /// The broadcasting app (REVERB_APP_ID, REVERB_APP_KEY, REVERB_APP_SECRET). The key is public (the Vue pages
    /// connect with it); without a configured secret each process makes its own, as only this process signs.
    /// </summary>
    private static LaraNet.Core.Broadcasting.Server.BroadcastApplication BroadcastApp() => new()
    {
        Id = Environment.GetEnvironmentVariable("REVERB_APP_ID") ?? "laranet",
        Key = Environment.GetEnvironmentVariable("REVERB_APP_KEY") ?? "laranet-key",
        Secret = Environment.GetEnvironmentVariable("REVERB_APP_SECRET") ?? Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)),
    };

    /// <summary>"cookie", "database" or "cache".</summary>
    public string SessionStore => _sessionStore;

    /// <summary>The default cache store: "array", "file", "database" or "null".</summary>
    public string CacheStore => _cacheStore;

    public override void Boot(IServiceProvider app)
    {
        // M20: storage:link, so a fresh checkout serves the URLs the public disk advertises. An existing link is kept.
        // One that does not reach the configured disk (or a directory standing in its place) is reported, never
        // repointed here: static files refuse to serve through it until `storage:link --force` repairs it. A link that
        // cannot be made safely (for example a symlinked ancestor) is logged, not followed.
        var links = new StorageOptions();
        foreach (var (link, target) in _storageLinks)
            links.Links[link] = target;
        try
        {
            foreach (var result in StorageLinkCommand.Run(links).Where(static r => r.TargetMismatch))
                app.GetService<Microsoft.Extensions.Logging.ILogger<AppServiceProvider>>()?.LogWarning(
                    "{Message} Files under it are not served until it is repaired.", result.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_storageLinks.Keys.All(static link => new FileInfo(link).LinkTarget is not null))
                app.GetService<Microsoft.Extensions.Logging.ILogger<AppServiceProvider>>()?.LogWarning(ex, "storage:link failed; /storage URLs will not be served until it is run.");
        }
    }

    private readonly Dictionary<string, string> _storageLinks = new(StringComparer.Ordinal);
}
