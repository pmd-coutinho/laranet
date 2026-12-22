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
        var dbConnStr = ResolveConnectionString();

#if (usePostgres)
        services.AddSingleton(_ => NpgsqlDataSource.Create(dbConnStr));
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(dbConnStr));
#else
        EnsureSqliteDirectory(dbConnStr);
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(dbConnStr));
#endif

        services.AddScoped<DatabaseSeeder>();
        services.AddScoped<LaraNetVue.App.Http.InertiaPages.AppInertiaMiddleware>();
        services.AddMigrationCommands<AppDbContext>();
        services.AddEvents();
        services.AddEncryption();
        services.AddHashing();
        services.AddCache(c =>
        {
            c.Default = Environment.GetEnvironmentVariable("CACHE_STORE") ?? "file";
            c.AddArray("array");
            c.AddFile("file", Path.Combine(Directory.GetCurrentDirectory(), "storage", "framework", "cache", "data"));
        });

        services.AddQueue(q =>
        {
            q.Default = Environment.GetEnvironmentVariable("QUEUE_CONNECTION") ?? "database";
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
            var mailer = Environment.GetEnvironmentVariable("MAIL_MAILER") ?? "log";
            m.Default = mailer;
            m.AddLog("log");
            if (mailer == "smtp")
            {
                m.AddSmtp("smtp", smtp =>
                {
                    smtp.Host = Environment.GetEnvironmentVariable("MAIL_HOST") ?? "127.0.0.1";
                    if (int.TryParse(Environment.GetEnvironmentVariable("MAIL_PORT"), out var port))
                        smtp.Port = port;
                    var mailUser = Environment.GetEnvironmentVariable("MAIL_USERNAME");
                    var mailPass = Environment.GetEnvironmentVariable("MAIL_PASSWORD");
                    smtp.Username = string.IsNullOrEmpty(mailUser) || mailUser == "null" ? null : mailUser;
                    smtp.Password = string.IsNullOrEmpty(mailPass) || mailPass == "null" ? null : mailPass;
                    if (Environment.GetEnvironmentVariable("MAIL_AUTO_TLS") is { Length: > 0 } autoTls)
                        smtp.AutoTls = LaraNet.Mail.Transport.SmtpOptions.IsTrue(autoTls);
                });
            }
            m.From = new Address(
                Environment.GetEnvironmentVariable("MAIL_FROM_ADDRESS") ?? "hello@example.com",
                Environment.GetEnvironmentVariable("MAIL_FROM_NAME") ?? "LaraNet");
        });
        services.AddNotifications();

        services.AddWeb(w =>
        {
            w.HomeUrl = "/dashboard";
            w.SessionCookieName = "laranet_session";
        });

        var sessionDriver = Environment.GetEnvironmentVariable("SESSION_DRIVER") ?? "database";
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
            auth.TimeboxDuration = TimeSpan.FromMilliseconds(500);
            auth.DefaultGuard = "web";
            auth.SessionGuard("web");
            auth.EloquentProvider<AppDbContext, User>("users");
            auth.Passwords("users", "users", expire: 60, throttle: 60, p => p with
            {
#if (usePostgres)
                DataSource = sp => sp.GetRequiredService<NpgsqlDataSource>(),
#else
                ConnectionFactory = _ => new SqliteConnection(dbConnStr),
#endif
            });
        });

        services.AddTwoFactorAuthentication(tf =>
        {
            tf.Issuer = Environment.GetEnvironmentVariable("APP_NAME") ?? "LaraNet";
#if (noTwoFactor)
            tf.Enabled = false;
#else
            tf.Enabled = true;
#endif
            tf.Confirm = true;
            tf.ConfirmPassword = true;
            tf.Window = 1;
        });

        services.AddSignedUrls(Environment.GetEnvironmentVariable("APP_URL") ?? "http://localhost:5000");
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

    /// <summary>Register application-specific policies, controllers, and services here so both the app and tests share them.</summary>
    public static void RegisterAppServices(IServiceCollection services)
    {
    }

    public static string ResolveConnectionString()
    {
        var explicitCs = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(explicitCs))
            return explicitCs;

#if (usePostgres)
        var host = Environment.GetEnvironmentVariable("DB_HOST") ?? "127.0.0.1";
        var port = Environment.GetEnvironmentVariable("DB_PORT") ?? "5432";
        var db = Environment.GetEnvironmentVariable("DB_DATABASE") ?? "laranet";
        var user = Environment.GetEnvironmentVariable("DB_USERNAME") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("DB_PASSWORD") ?? "";
        return $"Host={host};Port={port};Database={db};Username={user};Password={pass}";
#else
        var dbFile = Environment.GetEnvironmentVariable("DB_DATABASE") ?? "database/database.sqlite";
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
