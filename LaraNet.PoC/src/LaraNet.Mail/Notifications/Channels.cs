using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Notifications;

/// <summary>Laravel's <c>MailChannel</c>.</summary>
public sealed class MailChannel(IServiceProvider services) : INotificationChannel
{
    public async Task<object?> SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken)
    {
        var locale = NotificationScope.Current?.LocaleName;
        var manager = services.GetRequiredService<IMailManager>();
        var route = notifiable.RouteNotificationFor(NotificationChannels.Mail, notification);
        if (notification is IMailableNotification mailableNotification)
        {
            // A mailable addresses itself; Laravel sends it even without a mail route.
            var mailable = mailableNotification.ToMail(notifiable);
            if (mailable.LocaleName is null && locale is not null)
                mailable.Locale(locale);
            if (MailFaked(manager))
            {
                // Laravel's Mailable::send prepares the mailable (build, envelope) before the fake drops its view.
                mailable.Prepare();
                return null;
            }
            return await manager.Mailer(mailable.MailerName).SendNowAsync(mailable.Mailer(null), cancellationToken).ConfigureAwait(false);
        }
        if (notification is not IMailNotification mailNotification)
            throw new InvalidOperationException($"{notification.GetType().Name} is sent on the mail channel but implements neither IMailNotification nor IMailableNotification.");
        var message = mailNotification.ToMail(notifiable);
        if (MailFaked(manager))
            return null;
        var recipients = NotifiableExtensions.MailRecipients(route);
        if (recipients.Count == 0)
            return null;
        var mailer = (Mailer)manager.Mailer(message.MailerName);
        return await mailer.SendNotificationAsync(message, notification, recipients, locale, cancellationToken).ConfigureAwait(false);
    }

    // M19: under Mail.Fake the channel's mail is dropped once built, as Laravel's channel builds it (toMail) and then
    // hands MailFake a view, which it drops. TestingHooks.On is tested first and alone, so the trimmer removes the rest.
    private static bool MailFaked(IMailManager manager)
    {
        if (!LaraNet.Core.Http.TestingHooks.On)
            return false;
        return manager is MailManager { Fake: not null };
    }
}

/// <summary>Laravel's <c>DatabaseChannel</c>: a row in the <c>notifications</c> table.</summary>
public sealed class DatabaseChannel(IServiceProvider services) : INotificationChannel
{
    public async Task<object?> SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken)
    {
        var route = notifiable.RouteNotificationFor(NotificationChannels.Database, notification) as INotifiable
            ?? throw new InvalidOperationException($"{notifiable.GetType().Name} has no database route: RouteNotificationFor(\"database\") must return the notifiable.");
        var store = services.GetRequiredService<DatabaseNotifications>();
        var row = new DatabaseNotification(
            notification.Id ?? Guid.NewGuid().ToString(),
            notification.DatabaseType(notifiable) ?? ClassName(notification),
            route.NotifiableType,
            route.NotifiableKey ?? throw new InvalidOperationException($"{notifiable.GetType().Name} has no key, so its notifications cannot be stored."),
            Data(notifiable, notification),
            notification.InitialDatabaseReadAtValue(notifiable),
            default,
            default);
        return await store.CreateAsync(row, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>toDatabase()</c>, else <c>toArray()</c>.</summary>
    private static JsonObject Data(INotifiable notifiable, Notification notification) => notification switch
    {
        IDatabaseNotification database => database.ToDatabase(notifiable),
        IArrayNotification array => array.ToArray(notifiable),
        _ => throw new InvalidOperationException("Notification is missing toDatabase / toArray method."),
    };

    /// <summary>PHP's <c>get_class</c>: the full name with <c>\</c> between namespaces.</summary>
    internal static string ClassName(object value) => BroadcastManager.DefaultEventName(value.GetType());
}

/// <summary>Laravel's <c>BroadcastChannel</c>: a <c>BroadcastNotificationCreated</c> event through M12's broadcasting.</summary>
public sealed class BroadcastChannel(IServiceProvider services) : INotificationChannel
{
    public async Task<object?> SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken)
    {
        BroadcastMessage message = notification switch
        {
            IBroadcastableNotification broadcastable => broadcastable.ToBroadcast(notifiable),
            IArrayNotification array => new BroadcastMessage(array.ToArray(notifiable)),
            _ => throw new InvalidOperationException("Notification is missing toBroadcast / toArray method."),
        };
        var created = new NotificationBroadcastCreated(notifiable, notification, message);
        var manager = services.GetRequiredService<IBroadcastManager>();
        await manager.QueueAsync(created, message.Connection is null ? null : [message.Connection], cancellationToken).ConfigureAwait(false);
        return null;
    }
}

/// <summary>
/// Laravel's <c>BroadcastNotificationCreated</c> for a notification: the event Echo's <c>.notification()</c> listens
/// for, on the notifiable's private channel, with the data and the notification's <c>id</c> and <c>type</c>.
/// </summary>
public sealed class NotificationBroadcastCreated(INotifiable notifiable, Notification notification, BroadcastMessage message) : IShouldBroadcast
{
    public INotifiable Notifiable { get; } = notifiable;

    public Notification Notification { get; } = notification;

    public BroadcastMessage Message { get; } = message;

    public IReadOnlyList<Channel> BroadcastOn()
    {
        // As Laravel: an on-demand notifiable's broadcast route wins, used as given (a name is a channel by that name).
        if (Notifiable is AnonymousNotifiable anonymous && anonymous.RouteNotificationFor(NotificationChannels.Broadcast, Notification) is { } route)
        {
            if (AnonymousChannels(route) is { Count: > 0 } routed)
                return routed;
        }
        else if (Notification.BroadcastOn() is { Count: > 0 } own)
        {
            return own;
        }
        if (Notifiable.ReceivesBroadcastNotificationsOn(Notification) is { Count: > 0 } channels)
            return channels;
        return [new PrivateChannel(ChannelName())];
    }

    /// <summary><c>App.Models.User.1</c>: the type with <c>.</c> and the key, or the model's own broadcast channel.</summary>
    private string ChannelName() => Notifiable is IHasBroadcastChannel model
        ? model.BroadcastChannel()
        : (Notifiable.GetType().FullName ?? Notifiable.GetType().Name).Replace('+', '.') + "." + Notifiable.NotifiableKey;

    /// <summary>Laravel's <c>Arr::wrap($route)</c>: a channel, a name, or a list of either.</summary>
    private static List<Channel> AnonymousChannels(object route) => route switch
    {
        Channel channel => [channel],
        string name => [new Channel(name)],
        IEnumerable<Channel> channels => [.. channels],
        IEnumerable<string> names => [.. names.Select(static n => new Channel(n))],
        System.Collections.IEnumerable items => [.. items.Cast<object>().Select(static i => i as Channel ?? new Channel(Convert.ToString(i, System.Globalization.CultureInfo.InvariantCulture)!))],
        _ => [new Channel(Convert.ToString(route, System.Globalization.CultureInfo.InvariantCulture)!)],
    };

    public string? BroadcastAs() => Notification.BroadcastAs() ?? BroadcastNotificationCreated.DefaultName;

    public JsonObject? BroadcastWith()
    {
        if (Notification.BroadcastWith() is { } own)
            return own;
        var payload = (JsonObject)Message.Data.DeepClone();
        payload["id"] = Notification.Id;
        payload["type"] = Notification.BroadcastType() ?? DatabaseChannel.ClassName(Notification);
        return payload;
    }

    public string? BroadcastQueue => Message.Queue;
}
