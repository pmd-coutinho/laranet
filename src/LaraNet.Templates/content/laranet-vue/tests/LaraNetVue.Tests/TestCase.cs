using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Encryption;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Inertia;
using LaraNet.Core.Queue;
using LaraNet.Core.Web;
using LaraNet.Data;
using LaraNet.Data.Auth;
using LaraNet.Data.Validation;
using LaraNet.Mail;
using LaraNet.Notifications;
using LaraNet.Testing;
using LaraNet.Testing.Database;
using LaraNetVue.App.Http.InertiaPages;
using LaraNetVue.App.Models;
using LaraNetVue.App.Providers;
using LaraNetVue.Database;
using LaraNetVue.Routes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

#if (usePostgres)
using Npgsql;
#else
using Microsoft.Data.Sqlite;
#endif

namespace LaraNetVue.Tests;

/// <summary>
/// Shared test harness mirroring Laravel's <c>TestCase</c> with <c>RefreshDatabase</c>,
/// in-memory array cache/session, sync queue, and <c>APP_KEY</c>.
/// </summary>
public sealed class StarterKitTestApp : IAsyncDisposable
{
    public const string TestAppKey = "base64:MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY=";

#if (usePostgres)
    public required RefreshDatabase Db { get; init; }
    private NpgsqlDataSource? _dataSource;
#else
    public required SqliteRefreshDatabase Db { get; init; }
#endif
    public required TestApplication App { get; init; }
    public required IServiceProvider Services { get; init; }

    public static async Task<StarterKitTestApp> CreateAsync(
        Action<TwoFactorOptions>? configureTwoFactor = null,
        TimeProvider? time = null,
        ConfigTree? config = null,
        string? environment = null)
    {
#if (usePostgres)
        var baseConnStr = Environment.GetEnvironmentVariable("TEST_DB_CONNECTION_STRING")
            ?? AppServiceProvider.ResolveConnectionString();
        var db = await RefreshDatabase.CreateAsync(new RefreshDatabaseOptions
        {
            ConnectionString = baseConnStr,
            Provider = NpgsqlFactory.Instance,
            Migrate = async (cs, ct) =>
            {
                var opts = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options;
                await using var ctx = new AppDbContext(opts);
                await ctx.Database.MigrateAsync(ct).ConfigureAwait(false);
            },
        }).ConfigureAwait(false);
        var connStr = db.ConnectionString;
        var dataSource = NpgsqlDataSource.Create(connStr);
#else
        var db = await SqliteRefreshDatabase.CreateAsync(new SqliteRefreshDatabaseOptions
        {
            Provider = SqliteFactory.Instance,
            Migrate = async (cs, ct) =>
            {
                var opts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(cs).Options;
                await using var ctx = new AppDbContext(opts);
                await ctx.Database.MigrateAsync(ct).ConfigureAwait(false);
            },
        }).ConfigureAwait(false);
        var connStr = db.ConnectionString;
#endif

        var built = Application.Configure()
            .WithServices(services =>
            {
                if (time is not null)
                    services.AddSingleton(time);
#if (usePostgres)
                services.AddSingleton(dataSource);
                services.AddDbContext<AppDbContext>(o => o.UseNpgsql(dataSource));
#else
                services.AddDbContext<AppDbContext>(o => o.UseSqlite(connStr));
#endif
                if (config is not null)
                    services.AddSingleton(new ConfigRepository(config));
                if (environment is not null)
                    services.AddSingleton(new ApplicationEnvironment(environment));
                services.AddScoped<AppInertiaMiddleware>();
                services.AddAppKey(TestAppKey);
                services.AddEvents();
                services.AddEncryption();
                services.AddHashing();
                services.AddCache(c =>
                {
                    c.Default = "array";
                    c.AddArray("array");
                });
                services.AddQueue(q =>
                {
                    q.Default = "sync";
                    q.AddSync("sync");
                });
                services.AddMail(m =>
                {
                    m.Default = "array";
                    m.AddArray("array");
                    m.AddLog("log");
                    m.From = new Address("hello@example.com", "LaraNet");
                });
                services.AddNotifications();
                services.AddWeb(w => w.HomeUrl = "/dashboard");
                services.AddSessionStore(sp => new InMemorySessionStore(sp.GetService<TimeProvider>()));
                services.AddAuth(auth =>
                {
                    auth.TimeboxDuration = TimeSpan.Zero;
                    auth.DefaultGuard = "web";
                    auth.SessionGuard("web");
                    auth.EloquentProvider<AppDbContext, User>("users");
                    auth.Passwords("users", "users", expire: 60, throttle: 60, p => p with
                    {
#if (usePostgres)
                        DataSource = _ => dataSource,
#else
                        ConnectionFactory = _ => new SqliteConnection(connStr),
#endif
                    });
                });
                services.AddTwoFactorAuthentication(tf =>
                {
                    AppServiceProvider.ConfigureTwoFactor(tf, config is null ? null : new ConfigRepository(config));
                    configureTwoFactor?.Invoke(tf);
                });
                services.AddSignedUrls("http://localhost");
                services.AddAuthorizer();
                services.AddGate<User>();
                AppServiceProvider.RegisterAppServices(services);
                services.AddLaraNetPresenceVerifier<AppDbContext>();
                services.AddInertia(i =>
                {
                    i.JsonTypeInfoResolver = AppInertiaJsonContext.Default;
                });
            })
            .WithRoutes(routes =>
            {
                routes.Map(LaraNetVue.Routes.WebRoutes.Map);
                routes.Map(AuthRoutes.Map);
                routes.Map(SettingsRoutes.Map);
            })
            .Build();

        return new StarterKitTestApp
        {
            Db = db,
#if (usePostgres)
            _dataSource = dataSource,
#endif
            App = TestApplication.For(built),
            Services = built.Services,
        };
    }

    public async Task<User> SeedUserAsync(string email = "test@example.com", string password = "password", bool verified = true)
    {
        using var scope = Services.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IHasher>();
        var user = new User
        {
            Name = "Test User",
            Email = email.ToLowerInvariant(),
            Password = hasher.Make(password),
            EmailVerifiedAt = verified ? DateTimeOffset.UtcNow : null,
            RememberToken = Guid.NewGuid().ToString("N"),
        };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync().ConfigureAwait(false);
        return user;
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync().ConfigureAwait(false);
#if (usePostgres)
        if (_dataSource is not null)
            await _dataSource.DisposeAsync().ConfigureAwait(false);
#else
        SqliteConnection.ClearAllPools();
#endif
        await Db.DisposeAsync().ConfigureAwait(false);
    }
}
