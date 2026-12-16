using System.Text.Json.Nodes;

namespace LaraNet.Core.Broadcasting;

/// <summary>A notifiable that receives broadcast notifications (Laravel's <c>Notifiable</c> model).</summary>
public interface IBroadcastNotifiable : IHasBroadcastChannel
{
    /// <summary>
    /// The channels its notifications go to (<c>receivesBroadcastNotificationsOn()</c>); null is
    /// <c>private-{BroadcastChannel()}</c>, Laravel's <c>private-App.Models.User.1</c>.
    /// </summary>
    IReadOnlyList<Channel>? ReceivesBroadcastNotificationsOn(IBroadcastNotification notification) => null;
}

/// <summary>A notification with a <c>broadcast</c> channel (<c>toBroadcast()</c>/<c>toArray()</c>).</summary>
public interface IBroadcastNotification
{
    /// <summary>The notification's id (a UUID in Laravel).</summary>
    string Id { get; }

    /// <summary>The payload (<c>toBroadcast()</c>, else <c>toArray()</c>).</summary>
    JsonObject ToBroadcast();

    /// <summary>The <c>type</c> field and event name (<c>broadcastType()</c>); null is the class name.</summary>
    string? BroadcastType() => null;
}

/// <summary>
/// Laravel's <c>BroadcastNotificationCreated</c>: what Echo's <c>.notification()</c> listens for. Send it with
/// <c>Broadcast.Event(new BroadcastNotificationCreated(user, notification))</c>.
/// </summary>
public sealed class BroadcastNotificationCreated(IBroadcastNotifiable notifiable, IBroadcastNotification notification) : IShouldBroadcast
{
    /// <summary>The event name Echo's <c>.notification()</c> subscribes to.</summary>
    public const string DefaultName = @"Illuminate\Notifications\Events\BroadcastNotificationCreated";

    public IBroadcastNotifiable Notifiable { get; } = notifiable;

    public IBroadcastNotification Notification { get; } = notification;

    public IReadOnlyList<Channel> BroadcastOn()
        => Notifiable.ReceivesBroadcastNotificationsOn(Notification) ?? [new PrivateChannel(Notifiable)];

    public string? BroadcastAs() => Notification.BroadcastType() ?? DefaultName;

    /// <summary><c>array_merge($data, ['id' => ..., 'type' => ...])</c>.</summary>
    public JsonObject? BroadcastWith()
    {
        var payload = (JsonObject)Notification.ToBroadcast().DeepClone();
        payload["id"] = Notification.Id;
        payload["type"] = Notification.BroadcastType() ?? BroadcastManager.DefaultEventName(Notification.GetType());
        return payload;
    }
}

/// <summary>A model that broadcasts its changes (Laravel's <c>BroadcastsEvents</c>).</summary>
public interface IBroadcastsEvents : IHasBroadcastChannel
{
    /// <summary>The model's attributes (<c>toArray()</c>): the <c>model</c> field of the payload.</summary>
    JsonObject ToBroadcastArray();

    /// <summary>The channels for <paramref name="event"/> (<c>broadcastOn($event)</c>); null is the model's private channel.</summary>
    IReadOnlyList<Channel>? BroadcastOn(string @event) => null;

    /// <summary><c>broadcastAs($event)</c>; null is <c>{ModelName}{Event}</c> (<c>PostUpdated</c>).</summary>
    string? BroadcastAs(string @event) => null;

    /// <summary><c>broadcastWith($event)</c>; null is <c>{"model": ToBroadcastArray()}</c>.</summary>
    JsonObject? BroadcastWith(string @event) => null;
}

/// <summary>
/// Laravel's <c>BroadcastableModelEventOccurred</c>. LaraNet has no model events, so the app sends it after saving:
/// <c>await broadcast.Event(ModelBroadcast.Updated(post)).ToOthers(request)</c>.
/// </summary>
public sealed class ModelBroadcast : IShouldBroadcast, IInteractsWithSockets
{
    private ModelBroadcast(IBroadcastsEvents model, string @event)
    {
        Model = model;
        Event = @event;
    }

    public IBroadcastsEvents Model { get; }

    /// <summary><c>created</c>, <c>updated</c>, <c>deleted</c>, <c>trashed</c> or <c>restored</c>.</summary>
    public string Event { get; }

    public string? Socket { get; set; }

    public static ModelBroadcast Created(IBroadcastsEvents model) => new(model, "created");

    public static ModelBroadcast Updated(IBroadcastsEvents model) => new(model, "updated");

    public static ModelBroadcast Deleted(IBroadcastsEvents model) => new(model, "deleted");

    public static ModelBroadcast Trashed(IBroadcastsEvents model) => new(model, "trashed");

    public static ModelBroadcast Restored(IBroadcastsEvents model) => new(model, "restored");

    public IReadOnlyList<Channel> BroadcastOn() => Model.BroadcastOn(Event) ?? [new PrivateChannel(Model)];

    public string? BroadcastAs()
        => Model.BroadcastAs(Event) ?? Model.GetType().Name + char.ToUpperInvariant(Event[0]) + Event[1..];

    public JsonObject? BroadcastWith() => Model.BroadcastWith(Event) ?? new JsonObject { ["model"] = Model.ToBroadcastArray() };
}
