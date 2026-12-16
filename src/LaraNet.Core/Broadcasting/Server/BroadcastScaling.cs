namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// One presence subscription in the shared store: which node and socket holds it, the user it is for and the member
/// JSON (<c>{"user_id":...,"user_info":...}</c>, PHP-encoded, as the client sent it in <c>channel_data</c>).
/// </summary>
/// <param name="Node">The node holding the socket.</param>
/// <param name="SocketId">The socket id.</param>
/// <param name="UserKey">PHP's <c>(string) user_id</c>, empty when the member has none.</param>
/// <param name="MemberJson">The member as JSON.</param>
/// <param name="At">When it subscribed, in Unix milliseconds, made strictly increasing per node so that it also
/// identifies the subscription (a leave names the one it removes).</param>
public sealed record PresenceEntry(string Node, string SocketId, string UserKey, string MemberJson, long At);

/// <summary>The result of adding a presence subscription.</summary>
/// <param name="Accepted">False when the channel is at its member limit and this is a new user.</param>
/// <param name="UserWasPresent">True when the user already had another connection on the channel (no <c>member_added</c>).</param>
/// <param name="Members">Every subscription on the channel after the change, oldest first.</param>
public sealed record PresenceJoinResult(bool Accepted, bool UserWasPresent, IReadOnlyList<PresenceEntry> Members);

/// <summary>A presence member removed because its node died, with no connection left on the channel.</summary>
public sealed record OrphanedMember(string AppId, string Channel, string MemberJson);

/// <summary>One presence subscription this node holds, as <see cref="IBroadcastScaling.RestorePresenceAsync"/> takes it.</summary>
public sealed record NodePresence(string AppId, string Channel, PresenceEntry Entry);

/// <summary>This node's subscription count on one channel.</summary>
public sealed record NodeChannelCount(string AppId, string Channel, long Count);

/// <summary>This node's connection count for one app.</summary>
public sealed record NodeConnectionCount(string AppId, long Count);

/// <summary>
/// How the websocket server shares work between nodes: a pub/sub channel every node receives (Reverb's
/// <c>PubSubProvider</c>), and the shared state that must be correct across nodes (presence members, channel and
/// connection counts, node liveness). <see cref="LocalBroadcastScaling"/> is the single-node implementation; the
/// Redis and PostgreSQL packages provide the distributed ones.
/// </summary>
public interface IBroadcastScaling : IAsyncDisposable
{
    /// <summary>This node's id, unique in the cluster.</summary>
    string NodeId { get; }

    /// <summary>False for the single-node implementation: the server then dispatches without a pub/sub round trip.</summary>
    bool IsDistributed { get; }

    /// <summary>Starts receiving node messages. <paramref name="onMessage"/> is called once per message, in publish order.</summary>
    Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken);

    /// <summary>Sends <paramref name="message"/> to every node, this one included.</summary>
    Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>Adds a presence subscription atomically, refusing a new user when <paramref name="maxMembers"/> users are present (0 = no limit).</summary>
    Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken);

    /// <summary>
    /// Removes this node's presence subscription, only when it is the one joined with <paramref name="at"/> (its
    /// <see cref="PresenceEntry.At"/>): a late leave never removes a newer subscription of the same socket. True when
    /// it was there and <paramref name="userKey"/> has no subscription left on the channel. False when it was already
    /// gone (a reaper removed it and announced it) or was replaced by a newer subscription.
    /// </summary>
    Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken);

    /// <summary>Every subscription on a presence channel, oldest first.</summary>
    Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken);

    /// <summary>Changes this node's subscription count for a channel. Fire and forget, in call order.</summary>
    void AdjustChannel(string appId, string channel, int delta);

    /// <summary>Changes this node's connection count for an app. Fire and forget, in call order.</summary>
    void AdjustConnections(string appId, int delta);

    /// <summary>Subscription counts per channel, summed over the live nodes.</summary>
    Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken);

    /// <summary>Open connections, summed over the live nodes.</summary>
    Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken);

    /// <summary>
    /// Refreshes this node's liveness. True when the node was not registered as alive: it is new, or another node
    /// reaped it after its heartbeat lapsed. The server then restores its state with <see cref="RestorePresenceAsync"/>
    /// and <see cref="RestoreCounts"/>.
    /// </summary>
    Task<bool> HeartbeatAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Re-adds this node's presence subscriptions that are missing from the shared store (an existing one is kept).
    /// Returns the ones whose user had no other subscription on the channel, in the given order, so the caller can
    /// broadcast <c>member_added</c> for them.
    /// </summary>
    Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken);

    /// <summary>Replaces this node's channel and connection counts. Fire and forget, in call order with the adjustments.</summary>
    void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections);

    /// <summary>
    /// Removes the state of nodes whose liveness expired (one node does it, under a lock) and returns the presence
    /// members left with no connection, so the caller can broadcast <c>member_removed</c> for them.
    /// </summary>
    Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken);

    /// <summary>Removes this node's state at shutdown and returns its orphaned presence members.</summary>
    Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken);
}

/// <summary>One node, no pub/sub: presence lives in memory. The default.</summary>
public sealed class LocalBroadcastScaling : IBroadcastScaling
{
    private readonly Dictionary<(string App, string Channel), List<PresenceEntry>> _presence = [];
    private readonly Dictionary<(string App, string Channel), long> _channels = [];
    private readonly Dictionary<string, long> _connections = [];
    private readonly Lock _gate = new();
    private Func<ReadOnlyMemory<byte>, Task>? _onMessage;

    public string NodeId { get; } = "local";

    public bool IsDistributed => false;

    public Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken)
    {
        _onMessage = onMessage;
        return Task.CompletedTask;
    }

    public Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        => _onMessage?.Invoke(message) ?? Task.CompletedTask;

    public Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_presence.TryGetValue((appId, channel), out var list))
                _presence[(appId, channel)] = list = [];
            var present = entry.UserKey.Length > 0 && list.Exists(e => e.UserKey == entry.UserKey);
            if (!present && maxMembers > 0 && UniqueUsers(list) >= maxMembers)
                return Task.FromResult(new PresenceJoinResult(false, false, list.ToArray()));
            list.RemoveAll(e => e.SocketId == entry.SocketId);
            list.Add(entry);
            return Task.FromResult(new PresenceJoinResult(true, present, list.ToArray()));
        }
    }

    /// <summary>Distinct users on a channel; members without a user id count one each.</summary>
    public static int UniqueUsers(IEnumerable<PresenceEntry> list)
    {
        var users = new HashSet<string>(StringComparer.Ordinal);
        var anonymous = 0;
        foreach (var e in list)
        {
            if (e.UserKey.Length == 0)
                anonymous++;
            else
                users.Add(e.UserKey);
        }
        return users.Count + anonymous;
    }

    public Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_presence.TryGetValue((appId, channel), out var list) || list.RemoveAll(e => e.SocketId == socketId && e.At == at) == 0)
                return Task.FromResult(false);
            var gone = userKey.Length == 0 || !list.Exists(e => e.UserKey == userKey);
            if (list.Count == 0)
                _presence.Remove((appId, channel));
            return Task.FromResult(gone);
        }
    }

    public Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<PresenceEntry> result = _presence.TryGetValue((appId, channel), out var list) ? list.ToArray() : [];
            return Task.FromResult(result);
        }
    }

    public void AdjustChannel(string appId, string channel, int delta)
    {
        lock (_gate)
        {
            var count = _channels.GetValueOrDefault((appId, channel)) + delta;
            if (count <= 0)
                _channels.Remove((appId, channel));
            else
                _channels[(appId, channel)] = count;
        }
    }

    public void AdjustConnections(string appId, int delta)
    {
        lock (_gate)
            _connections[appId] = Math.Max(0, _connections.GetValueOrDefault(appId) + delta);
    }

    public Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var ((app, channel), count) in _channels)
            {
                if (app == appId)
                    result[channel] = count;
            }
            return Task.FromResult<IReadOnlyDictionary<string, long>>(result);
        }
    }

    public Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.FromResult(_connections.GetValueOrDefault(appId));
    }

    public Task<bool> HeartbeatAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken)
    {
        var added = new List<NodePresence>();
        lock (_gate)
        {
            foreach (var item in presence)
            {
                if (!_presence.TryGetValue((item.AppId, item.Channel), out var list))
                    _presence[(item.AppId, item.Channel)] = list = [];
                if (list.Exists(e => e.SocketId == item.Entry.SocketId))
                    continue;
                if (item.Entry.UserKey.Length == 0 || !list.Exists(e => e.UserKey == item.Entry.UserKey))
                    added.Add(item);
                list.Add(item.Entry);
            }
        }
        return Task.FromResult<IReadOnlyList<NodePresence>>(added);
    }

    public void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections)
    {
        lock (_gate)
        {
            _channels.Clear();
            foreach (var c in channels)
            {
                if (c.Count > 0)
                    _channels[(c.AppId, c.Channel)] = c.Count;
            }
            _connections.Clear();
            foreach (var c in connections)
                _connections[c.AppId] = c.Count;
        }
    }

    public Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<OrphanedMember>>([]);

    public Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<OrphanedMember>>([]);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
