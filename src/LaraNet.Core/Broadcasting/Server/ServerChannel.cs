// Follows Laravel Reverb (laravel/reverb), MIT License, Copyright (c) Taylor Otwell: ChannelBroker and the channel types.
// See THIRD-PARTY-NOTICES.md.
namespace LaraNet.Core.Broadcasting.Server;

/// <summary>Channel types by prefix, in Reverb's <c>ChannelBroker</c> order.</summary>
internal enum ServerChannelKind
{
    Public,
    Private,
    Presence,
    Cache,
    PrivateCache,
    PresenceCache,
}

/// <summary>One subscription: Reverb's <c>ChannelConnection</c> (the connection and its <c>channel_data</c>).</summary>
/// <remarks>
/// Until <see cref="Confirm"/> runs, channel events for the subscription are held back, so that
/// <c>pusher_internal:subscription_succeeded</c> is always the first frame of the channel the client sees (Reverb
/// gets this from running on one thread; here a broadcast can race with the subscribe).
/// </remarks>
internal sealed class ChannelSubscription(ServerConnection connection, PhpArray data, long subscribedAt)
{
    private readonly Lock _gate = new();
    private List<byte[]>? _held;
    private volatile bool _confirmed;

    public ServerConnection Connection { get; } = connection;

    public PhpArray Data { get; } = data;

    public long SubscribedAt { get; } = subscribedAt;

    public object? UserId => Data["user_id"];

    /// <summary>Sends a channel event, or holds it until the subscription is confirmed.</summary>
    public bool Deliver(byte[] frame)
    {
        if (_confirmed)
            return Connection.Send(frame);
        lock (_gate)
        {
            if (_confirmed)
                return Connection.Send(frame);
            if (_held is not null && _held.Count >= Connection.App.MaxSendQueueMessages)
                return Connection.Send(frame); // over the bounds: the connection closes as over capacity
            (_held ??= []).Add(frame);
            return true;
        }
    }

    /// <summary>Sends the confirmation frames, then the events held back meanwhile, in order.</summary>
    public void Confirm(Action sendFirst)
    {
        lock (_gate)
        {
            sendFirst();
            var held = _held;
            _held = null;
            _confirmed = true;
            if (held is not null)
            {
                foreach (var frame in held)
                    Connection.Send(frame);
            }
        }
    }
}

/// <summary>A channel on this node and the local connections subscribed to it.</summary>
internal sealed class ServerChannel(string name)
{
    private readonly Lock _gate = new();
    private readonly List<ChannelSubscription> _subscriptions = [];
    private ChannelSubscription[] _snapshot = [];
    private PhpArray? _cachedPayload;

    public string Name { get; } = name;

    public ServerChannelKind Kind { get; } = KindOf(name);

    public bool IsPresence => Kind is ServerChannelKind.Presence or ServerChannelKind.PresenceCache;

    public bool IsPrivate => Kind is ServerChannelKind.Private or ServerChannelKind.PrivateCache or ServerChannelKind.Presence or ServerChannelKind.PresenceCache;

    public bool IsCache => Kind is ServerChannelKind.Cache or ServerChannelKind.PrivateCache or ServerChannelKind.PresenceCache;

    /// <summary>Set once the channel was removed from its manager: a subscriber must create a new one.</summary>
    public bool Removed { get; private set; }

    /// <summary>The subscriptions, oldest first. Read without a lock; replaced on every change.</summary>
    public ChannelSubscription[] Subscriptions => Volatile.Read(ref _snapshot);

    public PhpArray? CachedPayload => Volatile.Read(ref _cachedPayload);

    public static ServerChannelKind KindOf(string name)
    {
        if (name.StartsWith("private-cache-", StringComparison.Ordinal))
            return ServerChannelKind.PrivateCache;
        if (name.StartsWith("presence-cache-", StringComparison.Ordinal))
            return ServerChannelKind.PresenceCache;
        if (name.StartsWith("cache", StringComparison.Ordinal))
            return ServerChannelKind.Cache;
        if (name.StartsWith("private", StringComparison.Ordinal))
            return ServerChannelKind.Private;
        if (name.StartsWith("presence", StringComparison.Ordinal))
            return ServerChannelKind.Presence;
        return ServerChannelKind.Public;
    }

    public ChannelSubscription? Find(string socketId)
    {
        foreach (var subscription in Subscriptions)
        {
            if (subscription.Connection.Id == socketId)
                return subscription;
        }
        return null;
    }

    /// <summary>Adds or replaces the connection's subscription. False when the channel was removed meanwhile.</summary>
    public bool TryAdd(ChannelSubscription subscription)
    {
        lock (_gate)
        {
            if (Removed)
                return false;
            var index = _subscriptions.FindIndex(s => s.Connection == subscription.Connection);
            if (index >= 0)
                _subscriptions[index] = subscription;
            else
                _subscriptions.Add(subscription);
            Volatile.Write(ref _snapshot, [.. _subscriptions]);
            return true;
        }
    }

    /// <summary>Removes the connection. Returns its subscription; sets <paramref name="empty"/> (and marks the channel removed) when none is left.</summary>
    public ChannelSubscription? Remove(ServerConnection connection, out bool empty)
    {
        lock (_gate)
        {
            var index = _subscriptions.FindIndex(s => s.Connection == connection);
            ChannelSubscription? removed = null;
            if (index >= 0)
            {
                removed = _subscriptions[index];
                _subscriptions.RemoveAt(index);
                Volatile.Write(ref _snapshot, [.. _subscriptions]);
            }
            empty = _subscriptions.Count == 0;
            if (empty)
                Removed = true;
            return removed;
        }
    }

    /// <summary>Marks an empty channel removed (after a failed first subscription).</summary>
    public bool RemoveIfEmpty()
    {
        lock (_gate)
        {
            if (_subscriptions.Count != 0)
                return false;
            Removed = true;
            return true;
        }
    }

    /// <summary>Sends <paramref name="frame"/> to every subscriber but <paramref name="exceptSocketId"/>.</summary>
    public int Broadcast(byte[] frame, string? exceptSocketId)
    {
        var sent = 0;
        foreach (var subscription in Subscriptions)
        {
            if (exceptSocketId is not null && subscription.Connection.Id == exceptSocketId)
                continue;
            if (subscription.Deliver(frame))
                sent++;
        }
        return sent;
    }

    /// <summary>Remembers the last event of a cache channel (not internal events, as Reverb's <c>CacheChannel</c>).</summary>
    public void Cache(PhpArray payload) => Volatile.Write(ref _cachedPayload, payload);
}
