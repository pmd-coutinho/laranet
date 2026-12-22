using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Encryption;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Queue;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Data;
using LaraNet.Data.Auth;
using LaraNet.Data.Cli;
using LaraNet.Data.Validation;
using LaraNet.Mail;
using LaraNet.Notifications;
using LaraNetVue.App.Models;
using LaraNetVue.App.Support;
using LaraNetVue.Database;
using LaraNetVue.Database.Seeders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

#if (usePostgres)
using Npgsql;
#else
using Microsoft.Data.Sqlite;
#endif

namespace LaraNetVue.App.Providers;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        // config/*.json, already merged with the environment through its {"$env": ...} values.
        var config = KitConfig.Of(services);
        var dbConnStr = ResolveConnectionString(config);

#if (usePostgres)
        services.AddSingleton(_ => NpgsqlDataSource.Create(dbConnStr));
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(dbConnStr));
#else
        EnsureSqliteDirectory(dbConnStr);
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(dbConnStr));
#endif

        services.AddSeeder<DatabaseSeeder>();
        services.AddScoped<LaraNetVue.App.Http.InertiaPages.AppInertiaMiddleware>();
        services.AddMigrationCommands<AppDbContext>();
        services.AddEvents();
        services.AddEncryption();
        services.AddHashing();
        services.AddCache(c =>
        {
            c.Default = KitConfig.Text(config, "cache.default", "file");
            c.AddArray("array");
            c.AddFile("file", Path.Combine(Directory.GetCurrentDirectory(), KitConfig.Text(config, "cache.stores.file.path", "storage/framework/cache/data")));
        });

        services.AddQueue(q =>
        {
            q.Default = KitConfig.Text(config, "queue.default", "database");
            q.AddSync("sync");
#if (usePostgres)
            q.AddDatabase("database", sp => sp.GetRequiredService<NpgsqlDataSource>());
            q.UseDatabaseFailedJobs(sp => sp.GetRequiredService<NpgsqlDataSource>());
#else
            q.AddSqliteDatabase("database", _ => new SqliteConnection(dbConnStr));
            q.UseSqliteFailedJobs(_ => new SqliteConnection(dbConnStr));
#endif
        });

        services.AddMail(m =>
        {
            var mailer = KitConfig.Text(config, "mail.default", "log");
            m.Default = mailer;
            m.AddLog("log");
            if (mailer == "smtp")
            {
                m.AddSmtp("smtp", smtp =>
                {
                    smtp.Host = KitConfig.Text(config, "mail.mailers.smtp.host", "127.0.0.1");
                    smtp.Port = KitConfig.Int(config, "mail.mailers.smtp.port", smtp.Port);
                    smtp.Username = KitConfig.OptionalText(config, "mail.mailers.smtp.username") is { } mailUser && mailUser != "null" ? mailUser : null;
                    smtp.Password = KitConfig.OptionalText(config, "mail.mailers.smtp.password") is { } mailPass && mailPass != "null" ? mailPass : null;
                    // MAIL_AUTO_TLS is not a Laravel variable: keep the SMTP transport's own reading (1, true, on, yes are true).
                    if (KitConfig.OptionalText(config, "mail.mailers.smtp.auto_tls") is { } autoTls)
                        smtp.AutoTls = LaraNet.Mail.Transport.SmtpOptions.IsTrue(autoTls);
                });
            }
            m.From = new Address(
                KitConfig.Text(config, "mail.from.address", "hello@example.com"),
                KitConfig.Text(config, "mail.from.name", "LaraNet"));
        });
        services.AddNotifications();

        services.AddWeb(w =>
        {
            w.HomeUrl = "/dashboard";
            w.SessionCookieName = KitConfig.Text(config, "session.cookie", "laranet_session");
        });

        var sessionDriver = KitConfig.Text(config, "session.driver", "database");
        if (sessionDriver == "database")
        {
#if (usePostgres)
            services.AddPostgresSessions(sp => sp.GetRequiredService<NpgsqlDataSource>(), table: "sessions");
#else
            services.AddSqliteSessions(_ => new SqliteConnection(dbConnStr), table: "sessions");
#endif
        }
        else if (sessionDriver == "array")
        {
            services.AddSessionStore(sp => new InMemorySessionStore(sp.GetService<TimeProvider>()));
        }
        else
        {
            services.AddFileSessions();
        }

        services.AddAuth(auth =>
        {
            auth.TimeboxDuration = TimeSpan.FromMilliseconds(KitConfig.Int(config, "auth.timebox_duration", 500));
            auth.DefaultGuard = KitConfig.Text(config, "auth.defaults.guard", "web");
            auth.SessionGuard("web");
            auth.EloquentProvider<AppDbContext, User>("users");
            auth.Passwords("users", "users",
                expire: KitConfig.Int(config, "auth.passwords.users.expire", 60),
                throttle: KitConfig.Int(config, "auth.passwords.users.throttle", 60), p => p with
            {
#if (usePostgres)
                DataSource = sp => sp.GetRequiredService<NpgsqlDataSource>(),
#else
                ConnectionFactory = _ => new SqliteConnection(dbConnStr),
#endif
            });
        });

        services.AddTwoFactorAuthentication(tf => ConfigureTwoFactor(tf, config));

        services.AddSignedUrls(KitConfig.Text(config, "app.url", "http://localhost:5000"));
        services.AddAuthorizer();
        services.AddGate<User>();
        services.AddLaraNetPresenceVerifier<AppDbContext>();

        var publicDirectory = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
        if (Directory.Exists(publicDirectory))
            services.AddStaticFiles(publicDirectory);

        services.AddVite(new ViteOptions
        {
            BuildDirectory = "build",
            PublicPath = publicDirectory,
        });

        services.AddInertia(inertia =>
        {
            inertia.JsonTypeInfoResolver = LaraNetVue.App.Http.InertiaPages.AppInertiaJsonContext.Default;
        });

        RegisterAppServices(services);
    }

    /// <summary>
    /// Laravel Fortify's <c>Features::twoFactorAuthentication([...])</c>: the <c>two_factor_authentication</c> keys of
    /// <c>config/fortify.json</c>. The tests call this too, so they run the same binding.
    /// </summary>
    public static void ConfigureTwoFactor(TwoFactorOptions tf, ConfigRepository? config)
    {
        tf.Issuer = KitConfig.Text(config, "app.name", "LaraNet");
#if (noTwoFactor)
        tf.Enabled = KitConfig.Flag(config, "fortify.two_factor_authentication.enabled", false);
#else
        tf.Enabled = KitConfig.Flag(config, "fortify.two_factor_authentication.enabled", true);
#endif
        tf.Confirm = KitConfig.Flag(config, "fortify.two_factor_authentication.confirm", true);
        tf.ConfirmPassword = KitConfig.Flag(config, "fortify.two_factor_authentication.confirm_password", true);
        tf.Window = 1;
    }

    /// <summary>Register application-specific policies, controllers, and services here so both the app and tests share them.</summary>
    public static void RegisterAppServices(IServiceCollection services)
    {
    }

    /// <summary>
    /// The connection string: <c>database.connections.*.url</c> (<c>DB_CONNECTION_STRING</c>) when set, else built from the
    /// connection's settings in <c>config/database.json</c>. Without a configuration (design time) the environment variables are read directly.
    /// </summary>
    public static string ResolveConnectionString(ConfigRepository? config = null)
    {
#if (usePostgres)
        const string connection = "pgsql";
#else
        const string connection = "sqlite";
#endif
        var explicitCs = config is null
            ? Environment.GetEnvironmentVariable("DB_CONNECTION_STRING")
            : KitConfig.OptionalText(config, $"database.connections.{connection}.url");
        if (!string.IsNullOrWhiteSpace(explicitCs))
            return explicitCs;

#if (usePostgres)
        string Setting(string key, string environmentName, string fallback)
            => config is null ? Environment.GetEnvironmentVariable(environmentName) ?? fallback : KitConfig.Text(config, $"database.connections.pgsql.{key}", fallback);
        var host = Setting("host", "DB_HOST", "127.0.0.1");
        var port = Setting("port", "DB_PORT", "5432");
        var db = Setting("database", "DB_DATABASE", "laranet");
        var user = Setting("username", "DB_USERNAME", "postgres");
        var pass = Setting("password", "DB_PASSWORD", "");
        return $"Host={host};Port={port};Database={db};Username={user};Password={pass}";
#else
        var dbFile = config is null
            ? Environment.GetEnvironmentVariable("DB_DATABASE") ?? "database/database.sqlite"
            : KitConfig.Text(config, "database.connections.sqlite.database", "database/database.sqlite");
        var fullPath = Path.IsPathRooted(dbFile) ? dbFile : Path.Combine(Directory.GetCurrentDirectory(), dbFile);
        return $"Data Source={fullPath}";
#endif
    }

#if (useSqlite)
    private static void EnsureSqliteDirectory(string connectionString)
    {
        const string prefix = "Data Source=";
        var idx = connectionString.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return;
        var pathPart = connectionString[(idx + prefix.Length)..].Split(';', 2)[0].Trim();
        if (pathPart is ":memory:" or "")
            return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(pathPart));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }
#endif
}
