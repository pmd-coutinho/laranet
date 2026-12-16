using LaraNet.Core.Events;
using LaraNet.Core.Localization;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Notifications;

/// <summary>A notification channel (Laravel's channel driver): sends one notification to one notifiable.</summary>
public interface INotificationChannel
{
    /// <summary>Sends; the result is the <see cref="NotificationSent.Response"/>.</summary>
    Task<object?> SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken);
}

/// <summary>Laravel's <c>NotificationSending</c>: a listener that returns false (through <c>Until</c>) stops the channel.</summary>
public sealed record NotificationSending(INotifiable Notifiable, Notification Notification, string Channel);

/// <summary>Laravel's <c>NotificationSent</c>.</summary>
public sealed record NotificationSent(INotifiable Notifiable, Notification Notification, string Channel, object? Response);

/// <summary>Laravel's <c>NotificationFailed</c>: dispatched before the channel's exception is thrown on.</summary>
public sealed record NotificationFailed(INotifiable Notifiable, Notification Notification, string Channel, Exception Exception);

/// <summary>The notification options: custom channels (Laravel's <c>Notification::extend</c>).</summary>
public sealed class NotificationOptions
{
    internal Dictionary<string, Func<IServiceProvider, INotificationChannel>> Channels { get; } = new(StringComparer.Ordinal);

    /// <summary>Registers a channel under <paramref name="name"/>, for <see cref="Notification.Via"/>.</summary>
    public NotificationOptions Extend(string name, Func<IServiceProvider, INotificationChannel> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Channels[name] = factory ?? throw new ArgumentNullException(nameof(factory));
        return this;
    }
}

/// <summary>The <c>Notification</c> facade (Laravel's <c>ChannelManager</c> and <c>NotificationSender</c>).</summary>
public interface INotificationDispatcher
{
    /// <summary>Sends to one notifiable: queued when the notification is <see cref="IShouldQueue"/> (<c>send()</c>).</summary>
    Task SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken = default);

    /// <summary>Sends to each notifiable: queued when the notification is <see cref="IShouldQueue"/> (<c>send()</c>).</summary>
    Task SendAsync(IEnumerable<INotifiable> notifiables, Notification notification, CancellationToken cancellationToken = default);

    /// <summary>Sends now, on <paramref name="channels"/> or the notification's own (<c>sendNow()</c>).</summary>
    Task SendNowAsync(IEnumerable<INotifiable> notifiables, Notification notification, IReadOnlyList<string>? channels = null, CancellationToken cancellationToken = default);

    /// <summary>An on-demand notifiable with one route (<c>Notification::route($channel, $route)</c>).</summary>
    AnonymousNotifiable Route(string channel, object route);

    /// <summary>A dispatcher that sends in <paramref name="locale"/> (<c>Notification::locale($locale)</c>).</summary>
    INotificationDispatcher Locale(string? locale);

    /// <summary>The channel named <paramref name="name"/> (<c>Notification::channel($name)</c>).</summary>
    INotificationChannel Channel(string name);
}

/// <summary>The send in progress: its locale, for <see cref="Notification"/>'s <c>Lang</c> (Laravel's <c>withLocale</c>).</summary>
internal sealed class NotificationScope
{
    private static readonly AsyncLocal<NotificationScope?> s_current = new();

    private NotificationScope(string? locale, Lang lang, IServiceProvider? services)
    {
        LocaleName = locale;
        Lang = lang;
        Services = services;
    }

    public static NotificationScope? Current => s_current.Value;

    public string? LocaleName { get; }

    public Lang Lang { get; }

    /// <summary>The dispatcher's services (M17 phase 2: ResetPassword and VerifyEmail build their links with them).</summary>
    public IServiceProvider? Services { get; }

    public static IDisposable Enter(string? locale, Translator? translator, IServiceProvider? services = null)
    {
        var previous = s_current.Value;
        s_current.Value = new NotificationScope(locale, new Lang(translator, locale ?? translator?.Locale ?? "en"), services);
        return new Restore(previous);
    }

    private sealed class Restore(NotificationScope? previous) : IDisposable
    {
        public void Dispose() => s_current.Value = previous;
    }
}

/// <summary>The default <see cref="INotificationDispatcher"/>.</summary>
public sealed class NotificationDispatcher : INotificationDispatcher
{
    private readonly IServiceProvider _services;
    private readonly NotificationOptions _options;
    private readonly string? _locale;
    private readonly Dictionary<string, INotificationChannel> _channels;
    private readonly NotificationDispatcher _root;
    private volatile INotificationFakeSeam? _fake;

    public NotificationDispatcher(IServiceProvider services, NotificationOptions options)
        : this(services, options, null, new Dictionary<string, INotificationChannel>(StringComparer.Ordinal), null)
    {
    }

    private NotificationDispatcher(IServiceProvider services, NotificationOptions options, string? locale, Dictionary<string, INotificationChannel> channels, NotificationDispatcher? root)
    {
        _services = services;
        _options = options;
        _locale = locale;
        _channels = channels;
        _root = root ?? this;
    }

    public INotificationDispatcher Locale(string? locale) => new NotificationDispatcher(_services, _options, locale, _channels, _root);

    /// <summary>
    /// M19: the test's notification fake (<c>Notification.Fake</c>). It is kept on the root dispatcher, so the
    /// dispatchers <see cref="Locale"/> returns share it; read only behind <c>TestingHooks.On</c>.
    /// </summary>
    internal INotificationFakeSeam? Fake
    {
        get => _root._fake;
        set => _root._fake = value;
    }

    /// <summary>M19: under <c>Notification.Fake</c>, records the notification instead of sending or queuing it. False outside tests.</summary>
    private bool Faked(IEnumerable<INotifiable> notifiables, Notification notification, IReadOnlyList<string>? channels)
    {
        // TestingHooks.On first and alone: the trimmer folds it to false and removes the rest.
        if (!LaraNet.Core.Http.TestingHooks.On)
            return false;
        if (_root._fake is not { } fake)
            return false;
        fake.Record(notifiables as IReadOnlyList<INotifiable> ?? [.. notifiables], notification, channels, _locale);
        return true;
    }

    public AnonymousNotifiable Route(string channel, object route) => new AnonymousNotifiable(this).Route(channel, route);

    public INotificationChannel Channel(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (_channels)
        {
            if (_channels.TryGetValue(name, out var existing))
                return existing;
            INotificationChannel channel = name switch
            {
                _ when _options.Channels.TryGetValue(name, out var factory) => factory(_services),
                NotificationChannels.Mail => new MailChannel(_services),
                NotificationChannels.Database => new DatabaseChannel(_services),
                NotificationChannels.Broadcast => new BroadcastChannel(_services),
                _ => throw new InvalidOperationException($"Driver [{name}] not supported."),
            };
            _channels[name] = channel;
            return channel;
        }
    }

    public Task SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken = default)
        => SendAsync([notifiable], notification, cancellationToken);

    public Task SendAsync(IEnumerable<INotifiable> notifiables, Notification notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notifiables);
        ArgumentNullException.ThrowIfNull(notification);
        if (Faked(notifiables, notification, null))
            return Task.CompletedTask;
        return notification is IShouldQueue
            ? QueueAsync([.. notifiables], notification, cancellationToken)
            : SendNowAsync(notifiables, notification, null, cancellationToken);
    }

    public async Task SendNowAsync(IEnumerable<INotifiable> notifiables, Notification notification, IReadOnlyList<string>? channels = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notifiables);
        ArgumentNullException.ThrowIfNull(notification);
        if (Faked(notifiables, notification, channels))
            return;
        var original = notification.Clone();
        var translator = _services.GetService<Translator>();
        var list = notifiables as IReadOnlyList<INotifiable> ?? [.. notifiables];
        for (var index = 0; index < list.Count; index++)
        {
            var notifiable = list[index];
            var via = channels is { Count: > 0 } ? channels : original.Via(notifiable);
            if (via is null || via.Count == 0)
                continue;
            using (NotificationScope.Enter(PreferredLocale(notifiable, notification), translator, _services))
            {
                var notificationId = NotificationIds.For(original.Id, notifiable, index, list.Count);
                foreach (var channel in via)
                {
                    if (notifiable is AnonymousNotifiable && channel == NotificationChannels.Database)
                        continue;
                    var copy = original.Clone();
                    copy.Id = notificationId;
                    await SendToNotifiableAsync(notifiable, copy, channel, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary><c>$notification->locale ?? $this->locale ?? $notifiable->preferredLocale()</c>.</summary>
    private string? PreferredLocale(INotifiable notifiable, Notification notification)
        => notification.LocaleName ?? _locale ?? (notifiable as IHasLocalePreference)?.PreferredLocale();

    private async Task SendToNotifiableAsync(INotifiable notifiable, Notification notification, string channel, CancellationToken cancellationToken)
    {
        if (!ShouldSend(notifiable, notification, channel))
            return;
        var events = _services.GetService<IEventDispatcher>();
        object? response;
        try
        {
            response = await Channel(channel).SendAsync(notifiable, notification, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            events?.Dispatch(new NotificationFailed(notifiable, notification, channel, e));
            throw;
        }
        events?.Dispatch(new NotificationSent(notifiable, notification, channel, response));
    }

    private bool ShouldSend(INotifiable notifiable, Notification notification, string channel)
    {
        if (!notification.ShouldSend(notifiable, channel))
            return false;
        var events = _services.GetService<IEventDispatcher>();
        if (events is null || !events.HasListeners<NotificationSending>())
            return true;
        var sending = new NotificationSending(notifiable, notification, channel);
        if (events is EventDispatcher dispatcher)
            return dispatcher.Until(sending) is not false;
        events.Dispatch(sending);
        return true;
    }

    /// <summary>Laravel's <c>queueNotification</c>: one job per notifiable and channel.</summary>
    private async Task QueueAsync(IReadOnlyList<INotifiable> notifiables, Notification notification, CancellationToken cancellationToken)
    {
        var bus = _services.GetService<IBus>()
            ?? throw new InvalidOperationException("Queued notifications need the queue: call services.AddQueue(...) (M16).");
        var original = notification.Clone();
        for (var index = 0; index < notifiables.Count; index++)
        {
            var notifiable = notifiables[index];
            var notificationId = NotificationIds.For(original.Id, notifiable, index, notifiables.Count);
            foreach (var channel in original.Via(notifiable))
            {
                var copy = original.Clone();
                copy.Id = notificationId;
                if (_locale is not null)
                    copy.LocaleName = _locale;
                var connection = copy.ViaConnections() is { } connections && connections.TryGetValue(channel, out var c) ? c : copy.QueueConnection;
                var queue = copy.ViaQueues() is { } queues && queues.TryGetValue(channel, out var q) ? q : copy.QueueName;
                var delay = copy.WithDelay(notifiable, channel);
                var dispatch = bus.Dispatch(new SendQueuedNotifications([notifiable], copy, [channel]))
                    .OnConnection(connection)
                    .OnQueue(queue)
                    .WithCancellation(cancellationToken);
                if (delay is { } d)
                    dispatch = dispatch.Delay(d);
                if (copy.QueueAfterCommit == true)
                    dispatch = dispatch.AfterCommit();
                await dispatch.SendAsync().ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Laravel's <c>notify()</c> and <c>notifyNow()</c> on a notifiable.</summary>
public static class NotifiableExtensions
{
    /// <summary>Sends <paramref name="notification"/> (<c>$user->notify(...)</c>): queued when it is <see cref="IShouldQueue"/>.</summary>
    public static Task NotifyAsync(this INotifiable notifiable, INotificationDispatcher notifications, Notification notification, CancellationToken cancellationToken = default)
        => notifications.SendAsync(notifiable, notification, cancellationToken);

    /// <summary>Sends <paramref name="notification"/> now (<c>$user->notifyNow(...)</c>).</summary>
    public static Task NotifyNowAsync(this INotifiable notifiable, INotificationDispatcher notifications, Notification notification, IReadOnlyList<string>? channels = null, CancellationToken cancellationToken = default)
        => notifications.SendNowAsync([notifiable], notification, channels, cancellationToken);

    /// <summary>A <c>mail</c> route, as addresses.</summary>
    internal static IReadOnlyList<Address> MailRecipients(object? route) => route switch
    {
        null => [],
        string s => [Address.Parse(s)],
        Address a => [a],
        IMailRecipient r => [new Address(r.Email, r.Name)],
        Recipients r => r.Addresses,
        IEnumerable<Address> list => [.. list],
        IEnumerable<string> list => [.. list.Select(Address.Parse)],
        IEnumerable<KeyValuePair<string, string?>> pairs => [.. pairs.Select(static p => new Address(p.Key, p.Value))],
        _ => throw new InvalidOperationException($"A mail route must be an address, a string or a list of them, not {route.GetType().Name}."),
    };
}

/// <summary>
/// The id of a notification for one notifiable. Laravel's <c>NotificationSender</c> gives each notifiable its own UUID
/// (it clones the notification per notifiable) and keeps an id that is already set. LaraNet does the same, except
/// that an id set in advance and sent to several notifiables becomes one id per notifiable: a name-based UUID (RFC
/// 9562 version 5) of the given id and the notifiable's type and key. A retry of the same send gives the same ids,
/// so the database channel still stores each row once, and no notifiable's row is lost to another's.
/// </summary>
internal static class NotificationIds
{
    public static string For(string? preset, INotifiable notifiable, int index, int count)
    {
        if (preset is null)
            return Guid.NewGuid().ToString();
        if (count == 1)
            return preset;
        var key = notifiable.NotifiableKey ?? "#" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return NameBased(preset, notifiable.NotifiableType + "\0" + key).ToString();
    }

    /// <summary>A version 5 UUID: SHA-1 of the namespace (the preset id's bytes, or its text) and the name.</summary>
    internal static Guid NameBased(string ns, string name)
    {
        var nsBytes = Guid.TryParse(ns, out var g) ? g.ToByteArray(bigEndian: true) : System.Text.Encoding.UTF8.GetBytes(ns);
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        var input = new byte[nsBytes.Length + nameBytes.Length];
        nsBytes.CopyTo(input, 0);
        nameBytes.CopyTo(input, nsBytes.Length);
#pragma warning disable CA5350 // RFC 9562 version 5 is defined over SHA-1; it is an identifier, not a security hash.
        var hash = System.Security.Cryptography.SHA1.HashData(input);
#pragma warning restore CA5350
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
