using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// What keeps the server's state right when the shared store fails or a node is reaped:
/// <list type="bullet">
/// <item>connection slots reserved atomically against <c>max_connections</c>;</item>
/// <item>local unsubscription first, then the shared-store work, with failures retried on the maintenance timer;</item>
/// <item>this node's counts mirrored in memory, so they can be written back whole;</item>
/// <item>the restore after a reap: a node whose heartbeat lapsed puts its presence members and counts back.</item>
/// </list>
/// </summary>
public sealed partial class BroadcastServer
{
    /// <summary>The most store operations kept for a retry; older ones are dropped (and logged) beyond it.</summary>
    internal const int MaxPendingRetries = 100_000;

    private readonly ConcurrentDictionary<string, StrongBox<int>> _admitted = new(StringComparer.Ordinal);
    private readonly Lock _countsGate = new();
    private readonly Dictionary<(string App, string Channel), long> _channelCounts = [];
    private readonly Dictionary<string, long> _connectionCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Func<Task>> _pending = new();
    private int _countsDirty;
    private int _restoreNeeded;
    private long _lastSubscribedAt;

    /// <summary>Store operations waiting for a retry (tests and diagnostics).</summary>
    internal int PendingRetries => _pending.Count;

    // ---------------------------------------------------------------- connection slots

    /// <summary>Takes one of the app's connection slots; false (nothing taken) when <c>max_connections</c> are open.</summary>
    private bool TryReserveSlot(BroadcastApplication app)
    {
        var slot = _admitted.GetOrAdd(app.Id, static _ => new StrongBox<int>());
        var count = Interlocked.Increment(ref slot.Value);
        if (app.MaxConnections is { } max && count > max)
        {
            Interlocked.Decrement(ref slot.Value);
            return false;
        }
        return true;
    }

    private void ReleaseSlot(BroadcastApplication app)
    {
        if (_admitted.TryGetValue(app.Id, out var slot))
            Interlocked.Decrement(ref slot.Value);
    }

    /// <summary>
    /// The time in Unix milliseconds, made strictly increasing on this node: a subscription's <c>At</c>, which names it
    /// in the shared store, so a late leave cannot remove a newer subscription of the same socket (V1-MIN-9).
    /// </summary>
    private long NextSubscribedAt()
    {
        var now = Options.Time.GetUtcNow().ToUnixTimeMilliseconds();
        while (true)
        {
            var last = Volatile.Read(ref _lastSubscribedAt);
            var next = Math.Max(now, last + 1);
            if (Interlocked.CompareExchange(ref _lastSubscribedAt, next, last) == last)
                return next;
        }
    }

    // ---------------------------------------------------------------- counts

    private void AdjustChannelCount(string appId, string channel, int delta)
    {
        lock (_countsGate)
        {
            var count = _channelCounts.GetValueOrDefault((appId, channel)) + delta;
            if (count <= 0)
                _channelCounts.Remove((appId, channel));
            else
                _channelCounts[(appId, channel)] = count;
            try
            {
                Scaling.AdjustChannel(appId, channel, delta);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Volatile.Write(ref _countsDirty, 1);
                LogError("Changing a channel count failed; the counts are written again on the next heartbeat", error);
            }
        }
    }

    private void AdjustConnectionCount(string appId, int delta)
    {
        lock (_countsGate)
        {
            _connectionCounts[appId] = Math.Max(0, _connectionCounts.GetValueOrDefault(appId) + delta);
            try
            {
                Scaling.AdjustConnections(appId, delta);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Volatile.Write(ref _countsDirty, 1);
                LogError("Changing a connection count failed; the counts are written again on the next heartbeat", error);
            }
        }
    }

    /// <summary>Writes this node's counts back whole, in order with the adjustments (they share the lock).</summary>
    private void RestoreCounts()
    {
        lock (_countsGate)
        {
            var channels = _channelCounts.Select(static c => new NodeChannelCount(c.Key.App, c.Key.Channel, c.Value)).ToArray();
            var connections = _connectionCounts.Select(static c => new NodeConnectionCount(c.Key, c.Value)).ToArray();
            Scaling.RestoreCounts(channels, connections);
            Volatile.Write(ref _countsDirty, 0);
        }
    }

    // ---------------------------------------------------------------- unsubscribing

    /// <summary>
    /// Removes the connection from a channel on this node only: the subscription, the empty channel and the count.
    /// Returns the removed subscription when the channel is a presence channel (its shared-store leave is still to do).
    /// </summary>
    private ChannelSubscription? RemoveLocally(ServerConnection connection, string name)
    {
        var channels = ChannelsOf(connection.App.Id);
        ChannelSubscription? removed = null;
        var isPresence = false;
        if (channels.TryGetValue(name, out var channel))
        {
            removed = channel.Remove(connection, out var empty);
            if (empty)
                channels.TryRemove(new KeyValuePair<string, ServerChannel>(name, channel));
            isPresence = channel.IsPresence;
        }
        if (connection.RemoveChannel(name))
            AdjustChannelCount(connection.App.Id, name, -1);
        return isPresence ? removed : null;
    }

    /// <summary>
    /// Leaves a presence channel in the shared store: only the subscription joined with <paramref name="at"/>, so a
    /// retried leave never removes a newer subscription of the same socket (V1-MIN-9). Announces
    /// <c>member_removed</c> when the user is gone, unless <paramref name="announce"/> is false. A failure is logged
    /// and retried on the maintenance timer; it never reaches the caller.
    /// </summary>
    private async Task LeaveSharedAsync(BroadcastApplication app, string channel, string socketId, long at, object? userId, bool announce = true)
    {
        var userKey = UserKeyOf(userId);
        bool gone;
        try
        {
            gone = await Scaling.LeavePresenceAsync(app.Id, channel, socketId, userKey, at, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogError($"Leaving presence channel [{channel}] in the shared store failed; it is retried", error);
            EnqueueRetry(() => LeaveSharedAsync(app, channel, socketId, at, userId, announce));
            return;
        }
        if (!announce || userKey.Length == 0 || !gone)
            return;
        var data = new PhpArray(1);
        data.Set("user_id", userId);
        // A retried departure is sent only while it is still true: not once the user has joined again (V1-MIN-10).
        await DispatchOrRetryAsync(app, Obj(
            ("event", "pusher_internal:member_removed"),
            ("data", PhpJson.Encode(data)),
            ("channel", channel)), socketId,
            async () => !(await Scaling.PresenceAsync(app.Id, channel, CancellationToken.None).ConfigureAwait(false))
                .Any(e => e.UserKey == userKey)).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatches a presence change; on failure it is retried on the maintenance timer while
    /// <paramref name="stillWanted"/> holds (asked at retry time; when asking fails, the retry waits for the next one).
    /// </summary>
    private async Task DispatchOrRetryAsync(BroadcastApplication app, PhpArray payload, string? exceptSocketId, Func<Task<bool>>? stillWanted = null)
    {
        try
        {
            await DispatchAsync(app, payload, exceptSocketId).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogError("Broadcasting a presence change failed; it is retried", error);
            EnqueueRetry(Retry);
        }

        async Task Retry()
        {
            bool wanted;
            try
            {
                wanted = stillWanted is null || await stillWanted().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                LogError("Checking a presence change before its retry failed; it is retried later", error);
                EnqueueRetry(Retry);
                return;
            }
            if (wanted)
                await DispatchOrRetryAsync(app, payload, exceptSocketId, stillWanted).ConfigureAwait(false);
        }
    }

    private void EnqueueRetry(Func<Task> work)
    {
        _pending.Enqueue(work);
        if (_pending.Count > MaxPendingRetries && _pending.TryDequeue(out _))
            LogError("Too many shared-store operations wait for a retry; the oldest was dropped", new InvalidOperationException("Retry queue full."));
    }

    /// <summary>Runs the operations waiting for a retry once each (the ones that fail again go back in the queue).</summary>
    internal async Task RetryPendingAsync()
    {
        for (var count = _pending.Count; count > 0 && _pending.TryDequeue(out var work); count--)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                LogError("Retrying a shared-store operation failed", error);
            }
        }
    }

    // ---------------------------------------------------------------- restoring after a reap

    private bool IsSubscribedLocally(string appId, string channel, string socketId)
        => ChannelsOf(appId).TryGetValue(channel, out var c) && c.Find(socketId) is not null;

    /// <summary>
    /// Puts this node's state back into the shared store from memory: the counts, then the presence subscriptions.
    /// Called after the heartbeat finds that another node reaped this one (its heartbeat lapsed past the TTL), and
    /// after a count change failed. The reaper announced this node's users as gone; the ones still connected are
    /// announced again with <c>member_added</c> to every socket, their own included (the reaper told them too), so
    /// every client ends with the right member list.
    /// </summary>
    internal async Task RestoreNodeAsync()
    {
        RestoreCounts();

        var presence = new List<NodePresence>();
        var subscriptions = new Dictionary<NodePresence, ChannelSubscription>(ReferenceEqualityComparer.Instance);
        foreach (var (appId, channels) in _channels)
        {
            foreach (var channel in channels.Values)
            {
                if (!channel.IsPresence)
                    continue;
                foreach (var subscription in channel.Subscriptions)
                {
                    var item = new NodePresence(appId, channel.Name, new PresenceEntry(
                        Scaling.NodeId, subscription.Connection.Id, UserKeyOf(subscription.UserId),
                        PhpJson.Encode(MemberOf(subscription.Data)), subscription.SubscribedAt));
                    presence.Add(item);
                    subscriptions[item] = subscription;
                }
            }
        }
        if (presence.Count == 0)
            return;

        var added = await Scaling.RestorePresenceAsync(presence, _stopping.Token).ConfigureAwait(false);
        var addedButSilent = new HashSet<NodePresence>(ReferenceEqualityComparer.Instance);
        foreach (var item in added)
        {
            if (FindAppById(item.AppId) is not { } app || !IsSubscribedLocally(item.AppId, item.Channel, item.Entry.SocketId))
            {
                addedButSilent.Add(item);
                continue;
            }
            var socketId = item.Entry.SocketId;
            await DispatchOrRetryAsync(app, Obj(
                ("event", "pusher_internal:member_added"),
                ("data", PhpJson.Encode(ForceObject(subscriptions[item].Data))),
                ("channel", item.Channel)), null,
                () => Task.FromResult(IsSubscribedLocally(item.AppId, item.Channel, socketId))).ConfigureAwait(false);
        }
        // A socket that left while the restore ran may have been put back from the snapshot: take it out again. When
        // the restore added that user without announcing it (the socket had already left), the reaper's departure
        // stands and the leave is silent: no second member_removed (V1-NIT-4).
        foreach (var item in presence)
        {
            if (FindAppById(item.AppId) is { } app && !IsSubscribedLocally(item.AppId, item.Channel, item.Entry.SocketId))
                await LeaveSharedAsync(app, item.Channel, item.Entry.SocketId, item.Entry.At, subscriptions[item].UserId,
                    announce: !addedButSilent.Contains(item)).ConfigureAwait(false);
        }
    }

    private static string UserKeyOf(object? userId)
        => PhpJson.IsTruthy(userId) ? PhpJson.ToPhpString(userId) ?? string.Empty : string.Empty;
}
