using LaraNet.Core.Http;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Mail;

public static class MailServiceCollectionExtensions
{
    /// <summary>
    /// Registers mail (Laravel's <c>config/mail.php</c> and the <c>Mail</c> facade): <see cref="IMailManager"/>, and
    /// <see cref="IMailer"/> as the default mailer. Also registers the queued-mail job with M16's queue.
    /// </summary>
    public static IServiceCollection AddMail(this IServiceCollection services, Action<MailOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        SendQueuedMailable.Register();
        var options = new MailOptions();
        configure(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IMailManager>(sp => new MailManager(sp.GetRequiredService<MailOptions>(), sp));
        services.TryAddSingleton<IMailer>(sp => sp.GetRequiredService<IMailManager>().Mailer());
        return services;
    }

    /// <summary>
    /// Registers notifications (the <c>Notification</c> facade): <see cref="INotificationDispatcher"/> with the
    /// <c>mail</c>, <c>database</c> and <c>broadcast</c> channels, the <c>notifications</c> table on the registered
    /// <see cref="System.Data.Common.DbDataSource"/>, and the queued-notification job. Call <see cref="AddMail"/> for
    /// the mail channel and M12's broadcasting for the broadcast channel.
    /// </summary>
    public static IServiceCollection AddNotifications(this IServiceCollection services, Action<NotificationOptions>? configure = null, Action<DatabaseNotificationOptions>? database = null)
    {
        SendQueuedNotifications.Register();
        var options = new NotificationOptions();
        configure?.Invoke(options);
        var databaseOptions = new DatabaseNotificationOptions();
        database?.Invoke(databaseOptions);
        services.TryAddSingleton(options);
        services.TryAddSingleton(databaseOptions);
        services.TryAddSingleton<INotificationDispatcher>(sp => new NotificationDispatcher(sp, sp.GetRequiredService<NotificationOptions>()));
        // M17 phase 2: the ResetPassword and VerifyEmail mails of the password broker and email verification.
        services.TryAddSingleton<LaraNet.Core.Auth.IAuthNotificationSender>(static sp => new NotificationAuthSender(sp));
        services.TryAddSingleton(sp => new DatabaseNotifications(
            sp.GetRequiredService<DatabaseNotificationOptions>().DataSource?.Invoke(sp) ?? sp.GetRequiredService<System.Data.Common.DbDataSource>(),
            sp.GetRequiredService<DatabaseNotificationOptions>(), sp.GetService<TimeProvider>()));
        return services;
    }
}

/// <summary>Laravel's browser preview of a mailable (returning a mailable from a route).</summary>
public static class MailPreview
{
    /// <summary>The mailable's HTML as a <c>text/html</c> response.</summary>
    public static Response Response(Mailable mailable, IServiceProvider services)
        => LaraNet.Core.Http.Response.Html(mailable.Render(services));

    /// <summary>The mailable's HTML as a <c>text/html</c> response, for a web route.</summary>
    public static Response Response(Request request, Mailable mailable) => Response(mailable, request.Services);
}

public static class RequestMailExtensions
{
    /// <summary>The <c>Mail</c> facade for a request.</summary>
    public static IMailManager Mail(this Request request) => request.Services.GetRequiredService<IMailManager>();

    /// <summary>The <c>Notification</c> facade for a request.</summary>
    public static INotificationDispatcher Notifications(this Request request) => request.Services.GetRequiredService<INotificationDispatcher>();
}
