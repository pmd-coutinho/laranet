using LaraNet.Mail;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Publishing.Data;

namespace Publishing.App.App.Notifications;

/// <summary>
/// M18: mail and notifications for the publishing app (Laravel's <c>config/mail.php</c> from the same environment
/// variables): MAIL_MAILER (log by default, as in Laravel; smtp, array or failover), MAIL_URL, MAIL_SCHEME,
/// MAIL_HOST, MAIL_PORT, MAIL_USERNAME, MAIL_PASSWORD, MAIL_REQUIRE_TLS, MAIL_FROM_ADDRESS, MAIL_FROM_NAME, APP_NAME
/// and APP_URL. In production set MAIL_REQUIRE_TLS=true (or MAIL_SCHEME=smtps): with STARTTLS only when offered, as
/// Laravel's default, an attacker who strips STARTTLS would see the credentials.
/// </summary>
public static class AppNotifications
{
    public static void Register(IServiceCollection services, bool withDatabase)
    {
        var appName = Environment.GetEnvironmentVariable("APP_NAME") ?? "LaraNet";
        var appUrl = AppUrlFromEnvironment();
        services.AddSingleton(new AppUrl(appUrl));
        services.AddMail(mail =>
        {
            mail.AppName = appName;
            mail.AppUrl = appUrl;
            mail.Default = Environment.GetEnvironmentVariable("MAIL_MAILER") ?? "log";
            mail.From = new Address(Environment.GetEnvironmentVariable("MAIL_FROM_ADDRESS") ?? "hello@example.com",
                Environment.GetEnvironmentVariable("MAIL_FROM_NAME") ?? appName);
            // The author's name and the post title go into Markdown: escape '[', ']' and '\' in echoed values.
            mail.Markdown.SecuredEncoding = true;
            mail.AddSmtp("smtp", smtp => ConfigureSmtp(smtp, Environment.GetEnvironmentVariable));
            mail.AddLog();
            mail.AddArray();
            mail.AddFailover("failover", ["smtp", "log"]);
        });
        services.AddNotifications(database: database =>
        {
            if (withDatabase)
                database.DataSource = static sp => sp.GetRequiredService<Npgsql.NpgsqlDataSource>();
        });
        if (withDatabase)
            services.Replace(ServiceDescriptor.Singleton<INotificationReceiver, PublishedPostNotifier>());
    }

    /// <summary>APP_URL without a trailing slash (http://localhost:8080 by default): the root of every link in a mail.</summary>
    public static string AppUrlFromEnvironment() => (Environment.GetEnvironmentVariable("APP_URL") ?? "http://localhost:8080").TrimEnd('/');

    /// <summary>The <c>smtp</c> mailer from MAIL_* variables (Laravel's <c>mailers.smtp</c>).</summary>
    public static void ConfigureSmtp(LaraNet.Mail.Transport.SmtpOptions smtp, Func<string, string?> env)
    {
        smtp.Url = env("MAIL_URL");
        smtp.Scheme = env("MAIL_SCHEME");
        smtp.Host = env("MAIL_HOST") ?? "127.0.0.1";
        smtp.Port = int.TryParse(env("MAIL_PORT"), out var port) ? port : 2525;
        smtp.Username = env("MAIL_USERNAME");
        smtp.Password = env("MAIL_PASSWORD");
        smtp.RequireTls = LaraNet.Mail.Transport.SmtpOptions.IsTrue(env("MAIL_REQUIRE_TLS"));
        smtp.Timeout = int.TryParse(env("MAIL_TIMEOUT"), out var timeout) && timeout > 0 ? timeout : 10;
    }
}
