using LaraNet.Core.Broadcasting.Server;

/// <summary>
/// Wraps the real scaling; while paused, the node neither heartbeats nor reaps, as when its heartbeat lapses (a
/// partition from the store, a long GC or VM pause) while its sockets stay open. Everything else passes through.
/// </summary>
internal sealed class PausableScaling(IBroadcastScaling inner) : IBroadcastScaling
{
    private volatile bool _paused;

    public void Pause() => _paused = true;

    public void Resume() => _paused = false;

    public string NodeId => inner.NodeId;
    public bool IsDistributed => inner.IsDistributed;
    public Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken) => inner.StartAsync(onMessage, cancellationToken);
    public Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) => inner.PublishAsync(message, cancellationToken);
    public Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken)
        => inner.JoinPresenceAsync(appId, channel, entry, maxMembers, cancellationToken);
    public Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken)
        => inner.LeavePresenceAsync(appId, channel, socketId, userKey, at, cancellationToken);
    public Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken) => inner.PresenceAsync(appId, channel, cancellationToken);
    public void AdjustChannel(string appId, string channel, int delta) => inner.AdjustChannel(appId, channel, delta);
    public void AdjustConnections(string appId, int delta) => inner.AdjustConnections(appId, delta);
    public Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken) => inner.ChannelCountsAsync(appId, cancellationToken);
    public Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken) => inner.ConnectionCountAsync(appId, cancellationToken);
    public Task<bool> HeartbeatAsync(CancellationToken cancellationToken) => _paused ? Task.FromResult(false) : inner.HeartbeatAsync(cancellationToken);
    public Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken)
        => inner.RestorePresenceAsync(presence, cancellationToken);
    public void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections) => inner.RestoreCounts(channels, connections);
    public Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken)
        => _paused ? Task.FromResult<IReadOnlyList<OrphanedMember>>([]) : inner.ReapDeadNodesAsync(cancellationToken);
    public Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken) => inner.LeaveClusterAsync(cancellationToken);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
