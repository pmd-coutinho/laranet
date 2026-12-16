using System.Text.Json.Nodes;

namespace LaraNet.Core.Broadcasting;

/// <summary>
/// A public channel (Laravel's <c>Illuminate\Broadcasting\Channel</c>). <see cref="Name"/> is the full Pusher name,
/// prefix included; <see cref="ToString"/> returns it, as PHP's <c>(string) $channel</c>. A string converts implicitly.
/// </summary>
public class Channel(string name) : IEquatable<Channel>
{
    /// <summary>The channel name as the broadcaster and the clients see it (<c>private-orders.1</c>).</summary>
    public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));

    public static implicit operator Channel(string name) => new(name);

    public override string ToString() => Name;

    public bool Equals(Channel? other) => other is not null && other.Name == Name;

    public override bool Equals(object? obj) => obj is Channel other && Equals(other);

    public override int GetHashCode() => Name.GetHashCode(StringComparison.Ordinal);

    /// <summary>A model's channel (<c>HasBroadcastChannel::broadcastChannel()</c>) as a private channel.</summary>
    public static PrivateChannel For(IHasBroadcastChannel model) => new(model.BroadcastChannel());
}

/// <summary>A private channel: <c>private-</c> + name (Laravel's <c>PrivateChannel</c>).</summary>
public class PrivateChannel(string name) : Channel("private-" + name)
{
    public PrivateChannel(IHasBroadcastChannel model) : this(model.BroadcastChannel())
    {
    }
}

/// <summary>A presence channel: <c>presence-</c> + name (Laravel's <c>PresenceChannel</c>).</summary>
public sealed class PresenceChannel(string name) : Channel("presence-" + name);

/// <summary>An end-to-end encrypted private channel: <c>private-encrypted-</c> + name (Laravel's <c>EncryptedPrivateChannel</c>).</summary>
public sealed class EncryptedPrivateChannel(string name) : Channel("private-encrypted-" + name);

/// <summary>
/// A model that names its own channel (Laravel's <c>HasBroadcastChannel</c>): <c>broadcastChannel()</c> is the channel
/// for one model (<c>Publishing.App.Post.1</c>), <c>broadcastChannelRoute()</c> the pattern its rule is registered under.
/// </summary>
public interface IHasBroadcastChannel
{
    string BroadcastChannel();

    string BroadcastChannelRoute();
}

/// <summary>
/// An event to broadcast (Laravel's <c>ShouldBroadcast</c>): queued through <see cref="IBroadcastQueue"/>. Every
/// member but <see cref="BroadcastOn"/> has Laravel's default.
/// </summary>
public interface IShouldBroadcast
{
    /// <summary>The channels to broadcast on (<c>broadcastOn()</c>).</summary>
    IReadOnlyList<Channel> BroadcastOn();

    /// <summary>The event name (<c>broadcastAs()</c>); null uses the type's full name with <c>.</c> as <c>\</c>.</summary>
    string? BroadcastAs() => null;

    /// <summary>The payload (<c>broadcastWith()</c>); null serializes the event's public properties.</summary>
    JsonObject? BroadcastWith() => null;

    /// <summary>Whether to broadcast at all (<c>broadcastWhen()</c>).</summary>
    bool BroadcastWhen() => true;

    /// <summary>The queue the broadcast job goes on (<c>broadcastQueue()</c>); never part of the payload.</summary>
    string? BroadcastQueue => null;

    /// <summary>The broadcast connections (<c>broadcastConnections()</c>); null is the default connection.</summary>
    IReadOnlyList<string?>? BroadcastConnections() => null;
}

/// <summary>Broadcast in the calling request, not queued (Laravel's <c>ShouldBroadcastNow</c>).</summary>
public interface IShouldBroadcastNow : IShouldBroadcast;

/// <summary>Laravel's <c>InteractsWithSockets</c>: the socket id <c>toOthers()</c> excludes. Never part of the payload.</summary>
public interface IInteractsWithSockets
{
    string? Socket { get; set; }
}

/// <summary>Laravel's <c>ShouldRescue</c>: a failed broadcast is logged instead of thrown.</summary>
public interface IShouldRescue;

/// <summary>The queued job's <c>$tries</c> and <c>$backoff</c>.</summary>
public interface IBroadcastRetry
{
    int Tries => 1;

    TimeSpan Backoff => TimeSpan.Zero;
}

/// <summary>Laravel's <c>failed(Throwable $e)</c> on a broadcast event: called after the last try.</summary>
public interface IBroadcastFailed
{
    void Failed(Exception exception);
}

/// <summary>A user's identifier in presence channels (<c>getAuthIdentifierForBroadcasting()</c>, else <c>getAuthIdentifier()</c>).</summary>
public interface IBroadcastIdentifiable
{
    string BroadcastIdentifier { get; }
}
