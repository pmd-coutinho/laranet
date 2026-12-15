using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Localization;
using LaraNet.Core.Queue;
using LaraNet.Mail;

namespace LaraNet.Notifications;

/// <summary>The built-in channel names, for <see cref="Notification.Via"/>.</summary>
public static class NotificationChannels
{
    public const string Mail = "mail";

    public const string Database = "database";

    public const string Broadcast = "broadcast";
}

/// <summary>
/// Laravel's <c>Notification</c>. <see cref="Via"/> names the channels; each channel reads the notification through
/// its interface: <see cref="IMailNotification"/> (or <see cref="IMailableNotification"/>) for <c>mail</c>,
/// <see cref="IDatabaseNotification"/> or <see cref="IArrayNotification"/> for <c>database</c>,
/// <see cref="IBroadcastableNotification"/> or <see cref="IArrayNotification"/> for <c>broadcast</c>. The source
/// generator checks that the channels a literal <c>Via</c> returns have their interface (LN287). Add
/// <see cref="IShouldQueue"/> to send it from a queue worker: its public properties are its payload, written by
/// generated code (LN280–LN286).
/// </summary>
public abstract class Notification
{
    /// <summary>The notification's id: a UUID, set when it is sent (Laravel's <c>$id</c>). One notifiable's channels share it.</summary>
    public string? Id { get; set; }

    /// <summary>The locale to send in (Laravel's <c>$locale</c>, set by <see cref="Locale"/>).</summary>
    public string? LocaleName { get; set; }

    /// <summary>The channels to send on (<c>via($notifiable)</c>): <c>mail</c>, <c>database</c>, <c>broadcast</c> or a registered custom channel.</summary>
    public abstract IReadOnlyList<string> Via(INotifiable notifiable);

    /// <summary>Whether to send on <paramref name="channel"/> (<c>shouldSend($notifiable, $channel)</c>), checked when it is sent, after the queue.</summary>
    public virtual bool ShouldSend(INotifiable notifiable, string channel) => true;

    /// <summary>The <c>type</c> column of the database channel (<c>databaseType()</c>); null is the class name.</summary>
    public virtual string? DatabaseType(INotifiable notifiable) => null;

    /// <summary>The <c>type</c> field of the broadcast payload (<c>broadcastType()</c>); null is the class name.</summary>
    public virtual string? BroadcastType() => null;

    /// <summary>The broadcast event's name (<c>broadcastAs()</c>); null is <c>Illuminate\Notifications\Events\BroadcastNotificationCreated</c>.</summary>
    public virtual string? BroadcastAs() => null;

    /// <summary>The broadcast payload in place of the data plus <c>id</c> and <c>type</c> (<c>broadcastWith()</c>); null keeps that default.</summary>
    public virtual System.Text.Json.Nodes.JsonObject? BroadcastWith() => null;

    /// <summary>The <c>read_at</c> a new database row starts with (<c>initialDatabaseReadAtValue()</c>); null is unread.</summary>
    public virtual DateTime? InitialDatabaseReadAtValue(INotifiable notifiable) => null;

    /// <summary>The channels to broadcast on (<c>broadcastOn()</c>); null asks the notifiable.</summary>
    public virtual IReadOnlyList<Channel>? BroadcastOn() => null;

    /// <summary>Sets the locale (Laravel's <c>locale($locale)</c>).</summary>
    public Notification Locale(string? locale)
    {
        LocaleName = locale;
        return this;
    }

    /// <summary>
    /// The language of the send in progress: the notification's locale, the sender's, then the notifiable's
    /// preference (Laravel runs the channels inside <c>withLocale</c>, so <c>__()</c> in <c>toMail</c> translates).
    /// Outside a send it is the translator's default locale, or <c>en</c> without a translator.
    /// </summary>
    protected Lang Lang => NotificationScope.Current?.Lang ?? new Lang(null, LocaleName ?? "en");

    // ------------------------------------------------------------------------------------------ queueing

    /// <summary>The queue connection (Laravel's <c>$connection</c>).</summary>
    public string? QueueConnection { get; set; }

    /// <summary>The queue (Laravel's <c>$queue</c>).</summary>
    public string? QueueName { get; set; }

    /// <summary>The delay (Laravel's <c>$delay</c>).</summary>
    public TimeSpan? QueueDelay { get; set; }

    /// <summary>Dispatch after the open transaction commits (Laravel's <c>$afterCommit</c>).</summary>
    public bool? QueueAfterCommit { get; set; }

    public virtual int? Tries => null;

    public virtual int? Timeout => null;

    public virtual int? MaxExceptions => null;

    public virtual int[]? Backoff => null;

    public virtual DateTimeOffset? RetryUntil => null;

    /// <summary>The connection per channel (<c>viaConnections()</c>).</summary>
    public virtual IReadOnlyDictionary<string, string?>? ViaConnections() => null;

    /// <summary>The queue per channel (<c>viaQueues()</c>).</summary>
    public virtual IReadOnlyDictionary<string, string?>? ViaQueues() => null;

    /// <summary>The delay for one channel (<c>withDelay($notifiable, $channel)</c>); null keeps <see cref="QueueDelay"/>.</summary>
    public virtual TimeSpan? WithDelay(INotifiable notifiable, string channel) => QueueDelay;

    /// <summary>The job middleware for one channel (<c>middleware($notifiable, $channel)</c>).</summary>
    public virtual IEnumerable<IJobMiddleware> Middleware(INotifiable notifiable, string channel) => [];

    /// <summary>Called when the queued notification fails for good (<c>failed($e)</c>).</summary>
    public virtual void Failed(Exception exception) { }

    public Notification OnConnection(string? connection)
    {
        QueueConnection = connection;
        return this;
    }

    public Notification OnQueue(string? queue)
    {
        QueueName = queue;
        return this;
    }

    public Notification Delay(TimeSpan delay)
    {
        QueueDelay = delay;
        return this;
    }

    public Notification AfterCommit()
    {
        QueueAfterCommit = true;
        return this;
    }

    /// <summary>PHP's <c>clone $notification</c>: a shallow copy.</summary>
    internal Notification Clone() => (Notification)MemberwiseClone();
}

/// <summary>A notification with a <c>mail</c> channel that builds a <see cref="MailMessage"/> (<c>toMail()</c>).</summary>
public interface IMailNotification
{
    MailMessage ToMail(INotifiable notifiable);
}

/// <summary>A notification with a <c>mail</c> channel that sends a <see cref="Mailable"/> (<c>toMail()</c> returning a mailable).</summary>
public interface IMailableNotification
{
    Mailable ToMail(INotifiable notifiable);
}

/// <summary>The <c>database</c> channel's data (<c>toDatabase()</c>).</summary>
public interface IDatabaseNotification
{
    JsonObject ToDatabase(INotifiable notifiable);
}

/// <summary>The data of the <c>database</c> and <c>broadcast</c> channels when they have no own method (<c>toArray()</c>).</summary>
public interface IArrayNotification
{
    JsonObject ToArray(INotifiable notifiable);
}

/// <summary>The <c>broadcast</c> channel's message (<c>toBroadcast()</c>).</summary>
public interface IBroadcastableNotification
{
    BroadcastMessage ToBroadcast(INotifiable notifiable);
}

/// <summary>Laravel's <c>BroadcastMessage</c>: the payload, and the broadcast connection and queue.</summary>
public sealed class BroadcastMessage(JsonObject data)
{
    public JsonObject Data { get; } = data ?? throw new ArgumentNullException(nameof(data));

    public string? Connection { get; private set; }

    public string? Queue { get; private set; }

    public BroadcastMessage OnConnection(string? connection)
    {
        Connection = connection;
        return this;
    }

    public BroadcastMessage OnQueue(string? queue)
    {
        Queue = queue;
        return this;
    }
}

/// <summary>
/// Laravel's <c>Notifiable</c> trait as an interface: something notifications are sent to. Implement
/// <see cref="NotifiableKey"/>; the rest have Laravel's defaults. A notifiable that is also an
/// <see cref="IQueueableEntity{TKey}"/> can receive queued notifications: it is stored as its key and fetched again
/// (the source generator registers it).
/// </summary>
public interface INotifiable
{
    /// <summary>The <c>notifiable_type</c> column (Laravel's morph class); the type's full name by default.</summary>
    string NotifiableType => GetType().FullName ?? GetType().Name;

    /// <summary>The <c>notifiable_id</c> column (<c>getKey()</c>).</summary>
    string? NotifiableKey { get; }

    /// <summary>
    /// The route for <paramref name="channel"/> (<c>routeNotificationFor($channel)</c>): for <c>mail</c> an address, a
    /// string, or a list of either (by default <see cref="IMailRecipient.Email"/>); for <c>database</c> the notifiable
    /// itself; other channels have none. Return null to skip the channel.
    /// </summary>
    object? RouteNotificationFor(string channel, Notification notification) => channel switch
    {
        NotificationChannels.Mail => this is IMailRecipient recipient ? recipient.Email : null,
        NotificationChannels.Database => this,
        _ => null,
    };

    /// <summary>
    /// The broadcast channels (<c>receivesBroadcastNotificationsOn()</c>); null is the private channel of
    /// <see cref="IHasBroadcastChannel.BroadcastChannel"/>, or of <c>{full type name}.{key}</c>.
    /// </summary>
    IReadOnlyList<Channel>? ReceivesBroadcastNotificationsOn(Notification notification) => null;
}

/// <summary>Laravel's <c>AnonymousNotifiable</c> (<c>Notification::route(...)</c>): routes without a model.</summary>
public sealed class AnonymousNotifiable : INotifiable
{
    private readonly INotificationDispatcher? _dispatcher;
    private readonly Dictionary<string, object> _routes = new(StringComparer.Ordinal);

    public AnonymousNotifiable()
    {
    }

    internal AnonymousNotifiable(INotificationDispatcher dispatcher) => _dispatcher = dispatcher;

    public IReadOnlyDictionary<string, object> Routes => _routes;

    public string? NotifiableKey => null;

    /// <summary>Adds a route (<c>route($channel, $route)</c>); the <c>database</c> channel cannot have one.</summary>
    public AnonymousNotifiable Route(string channel, object route)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(route);
        if (channel == NotificationChannels.Database)
            throw new InvalidOperationException("The database channel does not support on-demand notifications.");
        _routes[channel] = route;
        return this;
    }

    public object? RouteNotificationFor(string channel, Notification notification) => _routes.GetValueOrDefault(channel);

    /// <summary>Sends <paramref name="notification"/> (<c>notify()</c>): queued when it is <see cref="IShouldQueue"/>.</summary>
    public Task NotifyAsync(Notification notification, CancellationToken cancellationToken = default)
        => Dispatcher.SendAsync(this, notification, cancellationToken);

    /// <summary>Sends <paramref name="notification"/> now (<c>notifyNow()</c>).</summary>
    public Task NotifyNowAsync(Notification notification, IReadOnlyList<string>? channels = null, CancellationToken cancellationToken = default)
        => Dispatcher.SendNowAsync([this], notification, channels, cancellationToken);

    private INotificationDispatcher Dispatcher => _dispatcher
        ?? throw new InvalidOperationException("This AnonymousNotifiable was not made by INotificationDispatcher.Route; send it with dispatcher.SendAsync(notifiable, notification).");
}
