using System.Collections.Concurrent;
using System.Text.Json;
using LaraNet.Core.Queue;
using LaraNet.Mail;

namespace LaraNet.Notifications;

/// <summary>
/// Laravel's <c>SendQueuedNotifications</c>: the job a queued notification travels in, one per notifiable and
/// channel. Its payload holds the notifiables (models as their key, fetched again; on-demand notifiables as their
/// routes), the notification (its own properties, written by generated code, plus id and locale) and the channels.
/// </summary>
public sealed class SendQueuedNotifications : Job, IShouldQueue
{
    public SendQueuedNotifications(IReadOnlyList<INotifiable> notifiables, Notification notification, IReadOnlyList<string>? channels = null)
    {
        Notifiables = notifiables ?? throw new ArgumentNullException(nameof(notifiables));
        Notification = notification ?? throw new ArgumentNullException(nameof(notification));
        Channels = channels;
    }

    public IReadOnlyList<INotifiable> Notifiables { get; }

    public Notification Notification { get; }

    public IReadOnlyList<string>? Channels { get; }

    public override int? Tries => Notification.Tries;

    public override int? Timeout => Notification.Timeout;

    public override int? MaxExceptions => Notification.MaxExceptions;

    public override int[]? Backoff => Notification.Backoff;

    public override DateTimeOffset? RetryUntil => Notification.RetryUntil;

    /// <summary>The notification's class, as Laravel's <c>displayName()</c>.</summary>
    public override string DisplayName => Notification.GetType().FullName ?? Notification.GetType().Name;

    /// <summary>The notification's <c>middleware($notifiable, $channel)</c>, rebuilt on the worker.</summary>
    public override IEnumerable<IJobMiddleware> Middleware()
        => Notifiables.Count == 1 && Channels is [var channel] ? Notification.Middleware(Notifiables[0], channel) : [];

    public const string JobName = "LaraNet.Notifications.SendQueuedNotifications";

    internal static readonly QueueableDescriptor Descriptor = new(
        typeof(SendQueuedNotifications),
        JobName,
        QueueableKind.Job,
        write: static (w, o) =>
        {
            var job = (SendQueuedNotifications)o;
            w.WritePropertyName("notifiables");
            w.WriteStartArray();
            foreach (var notifiable in job.Notifiables)
                NotifiableTypes.Write(w, notifiable);
            w.WriteEndArray();
            w.WritePropertyName("notification");
            QueueJson.WriteDescribedValue(w, job.Notification);
            QueueJson.WriteString(w, "notificationId", job.Notification.Id);
            QueueJson.WriteString(w, "locale", job.Notification.LocaleName);
            if (job.Channels is { } channels)
            {
                w.WritePropertyName("channels");
                w.WriteStartArray();
                foreach (var channel in channels)
                    w.WriteStringValue(channel);
                w.WriteEndArray();
            }
        },
        read: static async (e, context) =>
        {
            var notifiables = new List<INotifiable>();
            foreach (var item in e.GetProperty("notifiables").EnumerateArray())
                notifiables.Add(await NotifiableTypes.ReadAsync(item, context).ConfigureAwait(false));
            var notification = (Notification)await QueueJson.ReadDescribedValueAsync(e.GetProperty("notification"), context).ConfigureAwait(false);
            notification.Id = QueueJson.ReadString(e, "notificationId");
            notification.LocaleName = QueueJson.ReadString(e, "locale");
            List<string>? channels = null;
            if (QueueJson.TryGet(e, "channels", out var list))
                channels = [.. list.EnumerateArray().Select(static c => c.GetString()!)];
            return new SendQueuedNotifications(notifiables, notification, channels);
        },
        handle: static (o, context) =>
        {
            var job = (SendQueuedNotifications)o;
            return new ValueTask(context.Service<INotificationDispatcher>()
                .SendNowAsync(job.Notifiables, job.Notification, job.Channels, context.CancellationToken));
        },
        failed: static (o, context) =>
        {
            var job = (SendQueuedNotifications)o;
            job.Notification.Failed(context.Exception ?? new InvalidOperationException("The queued notification failed."));
            return ValueTask.CompletedTask;
        });

    private static int s_registered;

    /// <summary>Registers the job with M16's queue (once; <c>AddNotifications</c> calls it).</summary>
    public static void Register()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
            QueueRegistry.Register(Descriptor);
    }
}

/// <summary>
/// How queued notifications store their notifiables: a model (<see cref="INotifiable"/> and
/// <see cref="IQueueableEntity{TKey}"/>) as its class and key, fetched again through
/// <see cref="IQueueModelResolver"/>, as Laravel's <c>ModelIdentifier</c>; an <see cref="AnonymousNotifiable"/> as its
/// routes. The source generator registers every notifiable model of the app.
/// </summary>
public static class NotifiableTypes
{
    private sealed record Entry(Type Type, Action<Utf8JsonWriter, INotifiable> Write, Func<JsonElement, QueueInvocation, ValueTask<INotifiable>> Read);

    private static readonly ConcurrentDictionary<Type, Entry> s_byType = new();
    private static readonly ConcurrentDictionary<string, Entry> s_byName = new(StringComparer.Ordinal);

    /// <summary>Registers a notifiable model with an <c>int</c>, <c>long</c>, <c>string</c> or <c>Guid</c> key.</summary>
    public static void Register<TModel, TKey>() where TModel : class, INotifiable, IQueueableEntity<TKey>
    {
        var (writeKey, readKey) = KeyCodec<TKey>();
        var entry = new Entry(
            typeof(TModel),
            (w, n) => QueueJson.WriteModel<TModel, TKey>(w, "model", (TModel)n, writeKey),
            async (e, context) => (await QueueJson.ReadModelAsync<TModel, TKey>(e, "model", context, readKey).ConfigureAwait(false))!);
        s_byType[typeof(TModel)] = entry;
        s_byName[typeof(TModel).FullName ?? typeof(TModel).Name] = entry;
    }

    private static (Action<Utf8JsonWriter, TKey>, Func<JsonElement, TKey>) KeyCodec<TKey>()
    {
        if (typeof(TKey) == typeof(int))
            return ((Action<Utf8JsonWriter, TKey>)(object)(Action<Utf8JsonWriter, int>)(static (w, k) => w.WriteNumberValue(k)),
                (Func<JsonElement, TKey>)(object)(Func<JsonElement, int>)QueueJson.KeyInt32);
        if (typeof(TKey) == typeof(long))
            return ((Action<Utf8JsonWriter, TKey>)(object)(Action<Utf8JsonWriter, long>)(static (w, k) => w.WriteNumberValue(k)),
                (Func<JsonElement, TKey>)(object)(Func<JsonElement, long>)QueueJson.KeyInt64);
        if (typeof(TKey) == typeof(string))
            return ((Action<Utf8JsonWriter, TKey>)(object)(Action<Utf8JsonWriter, string>)(static (w, k) => w.WriteStringValue(k)),
                (Func<JsonElement, TKey>)(object)(Func<JsonElement, string>)QueueJson.KeyString);
        if (typeof(TKey) == typeof(Guid))
            return ((Action<Utf8JsonWriter, TKey>)(object)(Action<Utf8JsonWriter, Guid>)(static (w, k) => w.WriteStringValue(k)),
                (Func<JsonElement, TKey>)(object)(Func<JsonElement, Guid>)QueueJson.KeyGuid);
        throw new NotSupportedException($"A queued notifiable's key must be an int, long, string or Guid, not {typeof(TKey).Name}.");
    }

    internal static void Write(Utf8JsonWriter w, INotifiable notifiable)
    {
        w.WriteStartObject();
        if (notifiable is AnonymousNotifiable anonymous)
        {
            w.WritePropertyName("routes");
            w.WriteStartObject();
            foreach (var (channel, route) in anonymous.Routes)
            {
                w.WritePropertyName(channel);
                WriteRoute(w, route);
            }
            w.WriteEndObject();
        }
        else if (s_byType.TryGetValue(notifiable.GetType(), out var entry))
        {
            entry.Write(w, notifiable);
        }
        else
        {
            throw new InvalidOperationException(
                $"{notifiable.GetType().Name} cannot receive queued notifications: a queued notifiable must be an IQueueableEntity<TKey> (the generator then registers it) or an AnonymousNotifiable.");
        }
        w.WriteEndObject();
    }

    internal static async ValueTask<INotifiable> ReadAsync(JsonElement e, QueueInvocation context)
    {
        if (e.TryGetProperty("routes", out var routes))
        {
            var anonymous = new AnonymousNotifiable(context.Service<INotificationDispatcher>());
            foreach (var route in routes.EnumerateObject())
                anonymous.Route(route.Name, ReadRoute(route.Value));
            return anonymous;
        }
        var model = e.GetProperty("model");
        var name = model.GetProperty("class").GetString()!;
        if (!s_byName.TryGetValue(name, out var entry))
            throw new InvalidOperationException($"The queued notifiable [{name}] is not registered with NotifiableTypes.");
        return await entry.Read(e, context).ConfigureAwait(false);
    }

    /// <summary>
    /// A route: a string, an address, a broadcast channel, or a list of them, including Laravel's
    /// <c>[email =&gt; name]</c> form. Anything else cannot be queued and throws when the notification is dispatched.
    /// </summary>
    private static void WriteRoute(Utf8JsonWriter w, object route)
    {
        switch (route)
        {
            case LaraNet.Core.Broadcasting.Channel channel:
                WriteChannel(w, channel);
                break;
            case IEnumerable<LaraNet.Core.Broadcasting.Channel> channels:
                w.WriteStartArray();
                foreach (var channel in channels)
                    WriteChannel(w, channel);
                w.WriteEndArray();
                break;
            case IEnumerable<KeyValuePair<string, string?>> pairs:
                w.WriteStartArray();
                foreach (var (address, name) in pairs)
                    WriteAddress(w, new Address(address, name));
                w.WriteEndArray();
                break;
            case string s:
                w.WriteStringValue(s);
                break;
            case Address a:
                WriteAddress(w, a);
                break;
            case IMailRecipient r:
                WriteAddress(w, new Address(r.Email, r.Name));
                break;
            case Recipients recipients:
                w.WriteStartArray();
                foreach (var a in recipients.Addresses)
                    WriteAddress(w, a);
                w.WriteEndArray();
                break;
            case IEnumerable<Address> list:
                w.WriteStartArray();
                foreach (var a in list)
                    WriteAddress(w, a);
                w.WriteEndArray();
                break;
            case IEnumerable<string> list:
                w.WriteStartArray();
                foreach (var s in list)
                    w.WriteStringValue(s);
                w.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException(
                    $"An on-demand route of type {route.GetType().Name} cannot be queued: use a string, an Address, a broadcast Channel, or a list of them.");
        }
    }

    private static void WriteChannel(Utf8JsonWriter w, LaraNet.Core.Broadcasting.Channel channel)
    {
        w.WriteStartObject();
        w.WriteString("channel", channel.Name);
        w.WriteEndObject();
    }

    private static void WriteAddress(Utf8JsonWriter w, Address a)
    {
        w.WriteStartObject();
        w.WriteString("address", a.Email);
        if (a.Name is not null)
            w.WriteString("name", a.Name);
        w.WriteEndObject();
    }

    private static object ReadRoute(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.Object when e.TryGetProperty("channel", out var name) => new LaraNet.Core.Broadcasting.Channel(name.GetString()!),
        JsonValueKind.Object => ReadAddress(e),
        JsonValueKind.Array when e.EnumerateArray().All(static x => x.ValueKind == JsonValueKind.String)
            => e.EnumerateArray().Select(static x => x.GetString()!).ToList(),
        JsonValueKind.Array when e.EnumerateArray().Any(static x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("channel", out _))
            => e.EnumerateArray().Select(static x => new LaraNet.Core.Broadcasting.Channel(x.GetProperty("channel").GetString()!)).ToList(),
        JsonValueKind.Array => e.EnumerateArray().Select(ReadAddress).ToList(),
        _ => throw new InvalidOperationException($"Unexpected queued route {e.GetRawText()}."),
    };

    private static Address ReadAddress(JsonElement e)
        => e.ValueKind == JsonValueKind.String ? Address.Parse(e.GetString()!)
            : new Address(e.GetProperty("address").GetString()!, e.TryGetProperty("name", out var n) ? n.GetString() : null);
}
