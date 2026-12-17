// Follows Laravel Reverb (laravel/reverb), MIT License, Copyright (c) Taylor Otwell: Protocols\Pusher\Server, EventHandler and the channel managers.
// See THIRD-PARTY-NOTICES.md.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// The websocket server: Reverb's Pusher protocol (<c>Protocols\Pusher\Server</c>, <c>EventHandler</c>,
/// <c>ClientEvent</c>, <c>EventDispatcher</c> and the channel managers) on raw Kestrel. Run it inside an app
/// (<c>router.MapBroadcastServer(server)</c>) or on its own port (<see cref="BroadcastServerHost"/>), like
/// <c>php artisan reverb:start</c>. The contract is <c>docs/guide/broadcasting-protocol.md</c>.
/// </summary>
public sealed partial class BroadcastServer : IAsyncDisposable
{
    private readonly Dictionary<string, BroadcastApplication> _appsByKey;
    private readonly Dictionary<string, BroadcastApplication> _appsById;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ServerConnection>> _connections = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ServerChannel>> _channels = new();
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Cancelled at the very end of <see cref="StopAsync"/>: departures and publishes made while the sockets close
    /// still reach the other nodes (<see cref="_stopping"/> is already cancelled by then).
    /// </summary>
    private readonly CancellationTokenSource _halted = new();
    private Task? _maintenance;
    private Task? _heartbeat;
    private int _started;
    private int _stopped;

    public BroadcastServer(BroadcastServerOptions options, IBroadcastScaling? scaling = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Apps.Count == 0)
            throw new ArgumentException("The broadcast server needs at least one application.", nameof(options));
        Options = options;
        Scaling = scaling ?? new LocalBroadcastScaling();
        _logger = logger;
        _appsByKey = options.Apps.ToDictionary(a => a.Key, StringComparer.Ordinal);
        _appsById = options.Apps.ToDictionary(a => a.Id, StringComparer.Ordinal);
    }

    public BroadcastServerOptions Options { get; }

    public IBroadcastScaling Scaling { get; }

    /// <summary>Counters for tests and diagnostics.</summary>
    public BroadcastServerDiagnostics Diagnostics { get; } = new();

    internal long NowSeconds => Options.Time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>True once <see cref="StopAsync"/> began: new connections are refused.</summary>
    public bool IsStopping => _stopping.IsCancellationRequested;

    public BroadcastApplication? FindAppByKey(string key) => _appsByKey.GetValueOrDefault(key);

    public BroadcastApplication? FindAppById(string id) => _appsById.GetValueOrDefault(id);

    /// <summary>Open connections of <paramref name="appId"/> on this node.</summary>
    public int LocalConnectionCount(string appId) => _connections.TryGetValue(appId, out var c) ? c.Count : 0;

    /// <summary>
    /// Starts node messaging and the maintenance timers (ping and prune every <c>MaintenanceInterval</c>, node
    /// heartbeat). Called by the hosts; safe to call more than once.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;
        await Scaling.StartAsync(HandleNodeMessageAsync, cancellationToken).ConfigureAwait(false);
        await Scaling.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
        _maintenance = RunPeriodicallyAsync(Options.MaintenanceInterval, RunMaintenanceAsync);
        if (Scaling.IsDistributed)
            _heartbeat = RunPeriodicallyAsync(Options.HeartbeatInterval, HeartbeatAsync);
    }

    private async Task RunPeriodicallyAsync(TimeSpan interval, Func<Task> work)
    {
        using var timer = new PeriodicTimer(interval, Options.Time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    LogError("Broadcast server maintenance failed", error);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---------------------------------------------------------------- connections

    /// <summary>Reverb's <c>Server::open</c>: checks the connection limit and origin, registers it and acknowledges it.</summary>
    internal void Open(ServerConnection connection)
    {
        var app = connection.App;
        var registry = _connections.GetOrAdd(app.Id, static _ => new ConcurrentDictionary<string, ServerConnection>(StringComparer.Ordinal));
        if (IsStopping)
        {
            connection.Close(WebSocketProtocol.CloseGoingAway);
            return;
        }
        // The slot is taken atomically: concurrent opens never admit more than max_connections.
        if (!TryReserveSlot(app))
        {
            connection.Close(4004, ErrorMessage(4004, "Application is over connection quota"));
            return;
        }
        if (!OriginAllowed(app, connection.Origin))
        {
            ReleaseSlot(app);
            connection.Close(4009, ErrorMessage(4009, "Origin not allowed"));
            return;
        }
        connection.Touch();
        registry[connection.Id] = connection;
        connection.Registered = true;
        AdjustConnectionCount(app.Id, +1);
        Diagnostics.CountOpened();
        connection.Send(FormatPayload("connection_established", Obj(
            ("socket_id", connection.Id),
            ("activity_timeout", (long)app.ActivityTimeout))));
    }

    /// <summary>
    /// Reverb's <c>Server::close</c>: unregisters the connection and leaves every channel. Never throws: the local
    /// state is cleaned up whatever the shared store does.
    /// </summary>
    internal async Task CloseAsync(ServerConnection connection)
    {
        if (!connection.TryUnregister())
            return;
        if (_connections.TryGetValue(connection.App.Id, out var registry))
            registry.TryRemove(connection.Id, out _);
        ReleaseSlot(connection.App);
        AdjustConnectionCount(connection.App.Id, -1);
        Diagnostics.CountClosed();
        await UnsubscribeFromAllAsync(connection).ConfigureAwait(false);
    }

    private static bool OriginAllowed(BroadcastApplication app, string? origin)
    {
        if (app.AllowedOrigins.Contains("*"))
            return true;
        if (origin is null || !Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host;
        foreach (var allowed in app.AllowedOrigins)
        {
            if (StrIs(allowed, host))
                return true;
        }
        return false;
    }

    /// <summary>Laravel's <c>Str::is</c>: <c>*</c> matches anything, case-sensitive, whole string.</summary>
    internal static bool StrIs(string pattern, string value)
    {
        if (pattern == value)
            return true;
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    // ---------------------------------------------------------------- messages

    /// <summary>Reverb's <c>Server::message</c>.</summary>
    internal async Task HandleMessageAsync(ServerConnection from, ReadOnlyMemory<byte> utf8)
    {
        Diagnostics.Received();
        try
        {
            if (from.App.RateLimiting.Enabled && !from.TryHitRateLimit())
            {
                if (from.App.RateLimiting.TerminateOnLimit)
                {
                    // The 4301 error says why; the close code is one pusher-js reconnects after (4100-4199: back off).
                    // A 4300+ close would make it give up for good (D4 in docs/parity/broadcasting-differences.md).
                    from.Close(RateLimitCloseCode, ErrorMessage(4301, "Rate limit exceeded"));
                    return;
                }
                from.Send(ErrorMessage(4301, "Rate limit exceeded"));
                return;
            }

            if (PhpJson.Decode(utf8.Span) is not PhpArray message)
                throw new FormatException("Not an object.");
            if (message["data"] is string dataString && PhpJson.TryDecode(dataString, out var decoded))
                message.Set("data", decoded);
            if (message["event"] is not string eventName)
                throw new FormatException("The event field is required.");

            if (eventName.StartsWith("pusher:", StringComparison.Ordinal))
            {
                var data = message["data"];
                var payload = PhpJson.IsTruthy(data) ? data as PhpArray ?? throw new FormatException("Data is not an array.") : new PhpArray();
                await HandlePusherEventAsync(from, eventName["pusher:".Length..], payload).ConfigureAwait(false);
            }
            else
            {
                await HandleClientEventAsync(from, message).ConfigureAwait(false);
            }
        }
        catch (PusherErrorException error)
        {
            from.Send(ErrorMessage(error.Code, error.Message));
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidCastException or KeyNotFoundException)
        {
            from.Send(ErrorMessage(4200, "Invalid message format"));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Reverb's Server::error: any other failure (the shared store is down, a publish failed) answers 4200 and
            // the connection stays open.
            LogError($"A message from connection [{from.Id}] failed", error);
            from.Send(ErrorMessage(4200, "Invalid message format"));
        }
    }

    /// <summary>The close code after the 4301 error when <c>terminate_on_limit</c> is set: pusher-js backs off and reconnects.</summary>
    internal const int RateLimitCloseCode = 4100;

    /// <summary>Reverb's <c>EventHandler::handle</c>.</summary>
    private Task HandlePusherEventAsync(ServerConnection connection, string name, PhpArray payload)
    {
        switch (name)
        {
            case "subscribe":
                return SubscribeAsync(connection, payload);
            case "unsubscribe":
                return payload["channel"] is string channel ? UnsubscribeAsync(connection, channel) : throw new FormatException("channel");
            case "ping":
                connection.Send(FormatPayload("pong", null));
                return Task.CompletedTask;
            case "pong":
                connection.Touch();
                return Task.CompletedTask;
            default:
                throw new FormatException("Unknown Pusher event: " + name);
        }
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task SubscribeAsync(ServerConnection connection, PhpArray payload)
    {
        if (payload["channel"] is not string name)
            throw new FormatException("The channel must be a string.");
        var auth = payload["auth"];
        if (auth is not null and not string)
            throw new FormatException("The auth must be a string.");
        var channelData = payload["channel_data"];
        if (channelData is not null && (channelData is not string cd || !PhpJson.TryDecode(cd, out _)))
            throw new FormatException("The channel data must be JSON.");

        if (name.EnumerateRunes().Count() > 164)
        {
            SendSubscriptionError(connection, name, "InvalidChannelName", "Channel name is too long");
            return;
        }
        if (!connection.CanSubscribeTo(name))
        {
            SendSubscriptionError(connection, name, "LimitReached", "Connection is over channel quota");
            return;
        }

        var kind = ServerChannel.KindOf(name);
        var isPrivate = kind != ServerChannelKind.Public && kind != ServerChannelKind.Cache;
        if (isPrivate)
            Verify(connection, name, auth as string, channelData as string);

        // channel_data is only trusted when it was signed: on a public channel it is ignored, so a client cannot
        // claim a user_id that client events would then relay.
        var data = isPrivate && channelData is string json && PhpJson.Decode(json) is var value
            ? value as PhpArray ?? (PhpJson.IsTruthy(value) ? throw new FormatException("The channel data must be an object.") : new PhpArray(0))
            : new PhpArray(0);
        // A subscription's At identifies it in the shared store (a leave removes only the entry it names). Subscribing
        // again to a channel the socket is on keeps the At, since the store's entry is replaced in place.
        var subscribedAt = ChannelsOf(connection.App.Id).TryGetValue(name, out var current) && current.Find(connection.Id) is { } existing
            ? existing.SubscribedAt
            : NextSubscribedAt();
        var subscription = new ChannelSubscription(connection, data, subscribedAt);
        var isPresence = kind is ServerChannelKind.Presence or ServerChannelKind.PresenceCache;

        PresenceJoinResult? join = null;
        if (isPresence)
        {
            var userId = data["user_id"];
            var entry = new PresenceEntry(Scaling.NodeId, connection.Id, UserKeyOf(userId), PhpJson.Encode(MemberOf(data)), subscription.SubscribedAt);
            try
            {
                join = await Scaling.JoinPresenceAsync(connection.App.Id, name, entry, connection.App.MaxPresenceMembers, _stopping.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // The join may have been written before the failure: leave again (retried until the store answers).
                // The client gets 4200 and is not subscribed.
                if (!connection.HasChannel(name))
                    await LeaveSharedAsync(connection.App, name, connection.Id, entry.At, null).ConfigureAwait(false);
                throw;
            }
            if (!join.Accepted)
            {
                SendSubscriptionError(connection, name, "LimitReached", "Presence channel is over member quota");
                return;
            }
        }

        var channels = ChannelsOf(connection.App.Id);
        ServerChannel channel;
        while (true)
        {
            channel = channels.GetOrAdd(name, static n => new ServerChannel(n));
            if (channel.TryAdd(subscription))
                break;
            channels.TryRemove(new KeyValuePair<string, ServerChannel>(name, channel));
        }
        if (connection.AddChannel(name))
            AdjustChannelCount(connection.App.Id, name, +1);

        if (join is not null && !join.UserWasPresent)
        {
            // A failed publish is retried while the socket stays subscribed; the subscription succeeds either way.
            await DispatchOrRetryAsync(connection.App, Obj(
                ("event", "pusher_internal:member_added"),
                ("data", PhpJson.Encode(ForceObject(data))),
                ("channel", name)), connection.Id,
                () => Task.FromResult(IsSubscribedLocally(connection.App.Id, name, connection.Id))).ConfigureAwait(false);
        }
        subscription.Confirm(() =>
        {
            connection.Send(FormatInternalPayload("subscription_succeeded", join is null ? new PhpArray() : PresenceData(join.Members), name));
            if (channel.IsCache)
            {
                if (channel.CachedPayload is { } cached)
                    connection.Send(PhpJson.Encode(cached));
                else
                    connection.Send(FormatPayload("cache_miss", null, name));
            }
        });
    }

    private static PhpArray MemberOf(PhpArray data)
    {
        var member = new PhpArray(2);
        member.Set("user_id", data["user_id"]);
        if (data.ContainsKey("user_info"))
            member.Set("user_info", data["user_info"]);
        return member;
    }

    private static PhpArray ForceObject(PhpArray array)
    {
        var copy = new PhpArray(array.Count) { ForceObject = true };
        foreach (var (key, value) in array.Items)
            copy.Set(key, value);
        return copy;
    }

    /// <summary>Reverb's <c>InteractsWithPrivateChannels::verify</c>: the part of <c>auth</c> after the first colon.</summary>
    private static void Verify(ServerConnection connection, string channel, string? auth, string? channelData)
    {
        var signed = connection.Id + ":" + channel + (string.IsNullOrEmpty(channelData) ? string.Empty : ":" + channelData);
        var expected = BroadcastSignatures.HmacSha256Hex(connection.App.Secret, signed);
        var colon = auth?.IndexOf(':') ?? -1;
        var given = auth is null ? string.Empty : colon >= 0 ? auth[(colon + 1)..] : auth;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
            throw new PusherErrorException(4009, "Connection is unauthorized");
    }

    /// <summary>Reverb's <c>InteractsWithPresenceChannels::data</c>.</summary>
    private static PhpArray PresenceData(IReadOnlyList<PresenceEntry> entries)
    {
        var ids = new PhpArray();
        var hash = new PhpArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var anonymous = false;
        foreach (var entry in entries)
        {
            var member = PhpJson.Decode(entry.MemberJson) as PhpArray ?? new PhpArray();
            var userId = member["user_id"];
            if (userId is null)
            {
                anonymous = true;
                break;
            }
            if (!seen.Add(PhpJson.ToPhpString(userId) ?? string.Empty))
                continue;
            ids.Add(userId);
            var info = member["user_info"] ?? new PhpArray { ForceObject = true };
            hash.Set(userId is string s ? s : userId, info);
        }
        var presence = new PhpArray(3);
        if (anonymous)
        {
            presence.Set("count", 0L);
            presence.Set("ids", new PhpArray());
            presence.Set("hash", new PhpArray());
        }
        else
        {
            presence.Set("count", (long)ids.Count);
            presence.Set("ids", ids);
            presence.Set("hash", hash);
        }
        var data = new PhpArray(1);
        data.Set("presence", presence);
        return data;
    }

    private async Task UnsubscribeAsync(ServerConnection connection, string name)
    {
        if (RemoveLocally(connection, name) is { } removed)
            await LeaveSharedAsync(connection.App, name, connection.Id, removed.SubscribedAt, removed.UserId).ConfigureAwait(false);
    }

    /// <summary>
    /// Reverb's <c>ChannelManager::unsubscribeFromAll</c>: every local subscription goes first, unconditionally;
    /// then the shared-store leaves, each on its own (a failure is logged and retried, and the others still run).
    /// </summary>
    private async Task UnsubscribeFromAllAsync(ServerConnection connection)
    {
        var leaves = new List<(string Channel, ChannelSubscription Subscription)>();
        foreach (var name in connection.ChannelsSnapshot())
        {
            if (RemoveLocally(connection, name) is { } removed)
                leaves.Add((name, removed));
        }
        foreach (var (name, removed) in leaves)
            await LeaveSharedAsync(connection.App, name, connection.Id, removed.SubscribedAt, removed.UserId).ConfigureAwait(false);
    }

    private void SendSubscriptionError(ServerConnection connection, string channel, string type, string error)
        => connection.Send(FormatPayload("subscription_error", Obj(("type", type), ("error", error), ("status", 4300L)), channel));

    // ---------------------------------------------------------------- client events

    /// <summary>Reverb's <c>ClientEvent::handle</c>.</summary>
    private async Task HandleClientEventAsync(ServerConnection connection, PhpArray message)
    {
        var eventName = (string)message["event"]!;
        if (message["channel"] is not string channelName)
            throw new FormatException("The channel field is required.");
        var data = message["data"];
        if (data is not null and not PhpArray)
            throw new FormatException("The data must be an array.");
        if (!eventName.StartsWith("client-", StringComparison.Ordinal))
            return;

        var mode = connection.App.AcceptClientEventsFrom;
        if (mode is not ("all" or "members"))
        {
            connection.Send(ErrorMessage(4301, "The app does not have client messaging enabled."));
            return;
        }

        var rebroadcast = message;
        if (mode == "members")
        {
            var subscription = ChannelsOf(connection.App.Id).TryGetValue(channelName, out var channel) ? channel.Find(connection.Id) : null;
            if (subscription is null)
            {
                connection.Send(ErrorMessage(4009, "The client is not a member of the specified channel."));
                return;
            }
            rebroadcast = Obj(("event", eventName), ("channel", channelName), ("data", data));
            if (PhpJson.IsTruthy(subscription.UserId))
                rebroadcast.Set("user_id", subscription.UserId);
        }
        await DispatchAsync(connection.App, rebroadcast, connection.Id).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- dispatch

    /// <summary>
    /// Reverb's <c>EventDispatcher::dispatch</c>: through the node pub/sub when clustered, straight to the local
    /// channels otherwise. <paramref name="payload"/> holds <c>event</c>, <c>data</c> and <c>channel</c> or
    /// <c>channels</c>; <paramref name="exceptSocketId"/> is skipped on whichever node holds it.
    /// </summary>
    internal Task DispatchAsync(BroadcastApplication app, PhpArray payload, string? exceptSocketId)
    {
        if (!Scaling.IsDistributed)
        {
            DispatchLocally(app, payload, exceptSocketId);
            return Task.CompletedTask;
        }
        var envelope = Obj(("type", "message"), ("app", app.Id), ("payload", payload));
        if (exceptSocketId is not null)
            envelope.Set("socket_id", exceptSocketId);
        return Scaling.PublishAsync(PhpJson.EncodeUtf8(envelope), _halted.Token);
    }

    /// <summary>Reverb's <c>EventDispatcher::dispatchSynchronously</c>: each channel gets the payload with its own name.</summary>
    internal void DispatchLocally(BroadcastApplication app, PhpArray payload, string? exceptSocketId)
    {
        var channels = new List<string>(1);
        var target = payload["channels"] ?? payload["channel"];
        if (target is string single)
            channels.Add(single);
        else if (target is PhpArray list)
        {
            foreach (var (_, value) in list.Items)
            {
                if (value is string s)
                    channels.Add(s);
            }
        }
        if (channels.Count == 0)
            return;

        var managed = ChannelsOf(app.Id);
        var isInternal = payload["event"] is string e && e.StartsWith("pusher_internal:", StringComparison.Ordinal);
        foreach (var name in channels)
        {
            if (!managed.TryGetValue(name, out var channel))
                continue;
            var copy = new PhpArray(payload.Count);
            foreach (var (key, value) in payload.Items)
            {
                if (!Equals(key, "channels"))
                    copy.Set(key, value);
            }
            copy.Set("channel", channel.Name);
            if (channel.IsCache && !isInternal)
                channel.Cache(copy);
            var frame = WebSocketProtocol.TextFrame(PhpJson.Encode(copy));
            Diagnostics.Broadcasted(channel.Broadcast(frame, exceptSocketId));
        }
    }

    /// <summary>A node message from the pub/sub (Reverb's <c>PusherPubSubIncomingMessageHandler</c>).</summary>
    private async Task HandleNodeMessageAsync(ReadOnlyMemory<byte> message)
    {
        if (PhpJson.Decode(message.Span) is not PhpArray envelope || envelope["app"] is not string appId || FindAppById(appId) is not { } app)
            return;
        switch (envelope["type"])
        {
            case "message" when envelope["payload"] is PhpArray payload:
                DispatchLocally(app, payload, envelope["socket_id"] as string);
                break;
            case "terminate" when envelope["user_id"] is string userId:
                TerminateLocally(app, userId);
                break;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Closes every local connection of <paramref name="userId"/> (any channel's <c>user_id</c>).</summary>
    private void TerminateLocally(BroadcastApplication app, string userId)
    {
        foreach (var connection in LocalConnectionsWithUser(app, userId))
            connection.Close(WebSocketProtocol.CloseNormal);
    }

    private List<ServerConnection> LocalConnectionsWithUser(BroadcastApplication app, string userId)
    {
        var result = new List<ServerConnection>();
        foreach (var channel in ChannelsOf(app.Id).Values)
        {
            foreach (var subscription in channel.Subscriptions)
            {
                if (PhpJson.ToPhpString(subscription.UserId) == userId && !result.Contains(subscription.Connection))
                    result.Add(subscription.Connection);
            }
        }
        return result;
    }

    /// <summary>Terminates a user's connections on every node (<c>POST /apps/{id}/users/{user}/terminate_connections</c>).</summary>
    internal Task TerminateUserAsync(BroadcastApplication app, string userId)
    {
        if (!Scaling.IsDistributed)
        {
            TerminateLocally(app, userId);
            return Task.CompletedTask;
        }
        return Scaling.PublishAsync(PhpJson.EncodeUtf8(Obj(("type", "terminate"), ("app", app.Id), ("user_id", userId))), _halted.Token);
    }

    /// <summary>
    /// Broadcasts an event from inside the process, as the HTTP API's <c>events</c> endpoint does: the in-process
    /// broadcaster calls this.
    /// </summary>
    public Task TriggerAsync(string appId, IReadOnlyList<string> channels, string eventName, string data, string? exceptSocketId = null)
    {
        var app = FindAppById(appId) ?? throw new ArgumentException($"No application with id [{appId}].", nameof(appId));
        var list = new PhpArray(channels.Count);
        foreach (var channel in channels)
            list.Add(channel);
        return DispatchAsync(app, Obj(("event", eventName), ("channels", list), ("data", data)), exceptSocketId);
    }

    // ---------------------------------------------------------------- maintenance

    /// <summary>Reverb's <c>PruneStaleConnections</c> then <c>PingInactiveConnections</c>.</summary>
    internal async Task RunMaintenanceAsync()
    {
        foreach (var registry in _connections.Values)
        {
            foreach (var connection in registry.Values)
            {
                if (!connection.IsStale)
                    continue;
                Diagnostics.Pruned();
                connection.Close(4201, ErrorMessage(4201, "Pong reply not received in time"));
                await CloseAsync(connection).ConfigureAwait(false);
            }
        }
        foreach (var registry in _connections.Values)
        {
            foreach (var connection in registry.Values)
            {
                if (connection.IsActive)
                    continue;
                if (connection.UsesControlFrames)
                    connection.SendPingFrame();
                else
                    connection.Send(FormatPayload("ping", null));
                connection.MarkPinged();
            }
        }
        await RetryPendingAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes this node's liveness, restores its state when another node reaped it meanwhile (or a count change
    /// failed), then reaps the nodes that stopped heartbeating.
    /// </summary>
    internal async Task HeartbeatAsync()
    {
        if (await Scaling.HeartbeatAsync(_stopping.Token).ConfigureAwait(false))
            Volatile.Write(ref _restoreNeeded, 1);
        if (Volatile.Read(ref _restoreNeeded) == 1 || Volatile.Read(ref _countsDirty) == 1)
        {
            // Cleared first: a reap noticed while the restore runs asks for another one.
            Volatile.Write(ref _restoreNeeded, 0);
            try
            {
                await RestoreNodeAsync().ConfigureAwait(false);
            }
            catch
            {
                Volatile.Write(ref _restoreNeeded, 1);
                throw;
            }
        }
        await RetryPendingAsync().ConfigureAwait(false);
        var orphans = await Scaling.ReapDeadNodesAsync(_stopping.Token).ConfigureAwait(false);
        await BroadcastOrphansAsync(orphans).ConfigureAwait(false);
    }

    private async Task BroadcastOrphansAsync(IReadOnlyList<OrphanedMember> orphans)
    {
        foreach (var orphan in orphans)
        {
            if (FindAppById(orphan.AppId) is not { } app || PhpJson.Decode(orphan.MemberJson) is not PhpArray member)
                continue;
            var data = new PhpArray(1);
            data.Set("user_id", member["user_id"]);
            var userKey = UserKeyOf(member["user_id"]);
            // As for a leave: a retried departure is dropped once the user is back on the channel (V1-MIN-10).
            await DispatchOrRetryAsync(app, Obj(
                ("event", "pusher_internal:member_removed"),
                ("data", PhpJson.Encode(data)),
                ("channel", orphan.Channel)), null,
                userKey.Length == 0 ? null : async () => !(await Scaling.PresenceAsync(app.Id, orphan.Channel, CancellationToken.None).ConfigureAwait(false))
                    .Any(e => e.UserKey == userKey)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the server: refuses new connections, sends every socket a 1001 close frame, waits for them up to
    /// <c>ShutdownTimeout</c>, then leaves the cluster (its presence members are removed and announced).
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
            return;
        await _stopping.CancelAsync().ConfigureAwait(false);
        var open = _connections.Values.SelectMany(r => r.Values).ToArray();
        foreach (var connection in open)
            connection.Close(WebSocketProtocol.CloseGoingAway, abortAfter: Options.ShutdownTimeout);
        var deadline = Options.Time.GetUtcNow() + Options.ShutdownTimeout;
        while (_connections.Values.Any(r => !r.IsEmpty) && Options.Time.GetUtcNow() < deadline && !cancellationToken.IsCancellationRequested)
            await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
        // Sockets that did not answer the close in time are dropped and unregistered here, so StopAsync returns with
        // none left (their read loops may end later; CloseAsync runs once per connection either way).
        foreach (var connection in _connections.Values.SelectMany(r => r.Values).ToArray())
        {
            connection.Abort();
            await CloseAsync(connection).ConfigureAwait(false);
        }
        try
        {
            var orphans = await Scaling.LeaveClusterAsync(cancellationToken).ConfigureAwait(false);
            await BroadcastOrphansAsync(orphans).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogError("Leaving the broadcast cluster failed", error);
        }
        await _halted.CancelAsync().ConfigureAwait(false);
        foreach (var task in new[] { _maintenance, _heartbeat })
        {
            if (task is not null)
                await task.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await Scaling.DisposeAsync().ConfigureAwait(false);
        _stopping.Dispose();
        _halted.Dispose();
    }

    // ---------------------------------------------------------------- helpers

    internal ConcurrentDictionary<string, ServerChannel> ChannelsOf(string appId)
        => _channels.GetOrAdd(appId, static _ => new ConcurrentDictionary<string, ServerChannel>(StringComparer.Ordinal));

    internal IEnumerable<ServerConnection> LocalConnections(string appId)
        => _connections.TryGetValue(appId, out var registry) ? registry.Values : [];

    internal static PhpArray Obj(params (string Key, object? Value)[] items)
    {
        var array = new PhpArray(items.Length);
        foreach (var (key, value) in items)
            array.Set(key, value);
        return array;
    }

    /// <summary>Reverb's <c>formatPayload</c>: <c>array_filter</c> drops a null or empty <c>data</c> and a null channel.</summary>
    internal static string FormatPayload(string eventName, PhpArray? data, string? channel = null, string prefix = "pusher:")
    {
        var payload = new PhpArray(3);
        payload.Set("event", prefix + eventName);
        if (data is { Count: > 0 })
            payload.Set("data", PhpJson.Encode(data));
        if (!string.IsNullOrEmpty(channel))
            payload.Set("channel", channel);
        return PhpJson.Encode(payload);
    }

    /// <summary>Reverb's <c>formatInternalPayload</c>: <c>data</c> is always an object.</summary>
    internal static string FormatInternalPayload(string eventName, PhpArray data, string? channel)
    {
        var payload = new PhpArray(3);
        payload.Set("event", "pusher_internal:" + eventName);
        payload.Set("data", PhpJson.Encode(ForceObject(data)));
        if (!string.IsNullOrEmpty(channel))
            payload.Set("channel", channel);
        return PhpJson.Encode(payload);
    }

    /// <summary>A <c>pusher:error</c> message.</summary>
    internal static string ErrorMessage(int code, string message)
        => PhpJson.Encode(Obj(("event", "pusher:error"), ("data", PhpJson.Encode(Obj(("code", (long)code), ("message", message))))));

    internal void LogError(string message, Exception error)
    {
        if (_logger is not null)
            _logger.LogError(error, "{Message}", message);
        else
            Console.Error.WriteLine($"{message}: {error}");
    }
}

/// <summary>A Pusher protocol error sent to the client (Reverb's <c>PusherException</c>).</summary>
internal sealed class PusherErrorException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>Live counters of a <see cref="BroadcastServer"/>.</summary>
public sealed class BroadcastServerDiagnostics
{
    private long _opened;
    private long _closed;
    private long _received;
    private long _delivered;
    private long _overCapacity;
    private long _sendTimeouts;
    private long _pruned;

    public long Opened => Interlocked.Read(ref _opened);
    public long Closed => Interlocked.Read(ref _closed);
    public long MessagesReceived => Interlocked.Read(ref _received);
    public long MessagesDelivered => Interlocked.Read(ref _delivered);
    public long OverCapacityDisconnects => Interlocked.Read(ref _overCapacity);
    public long SendTimeouts => Interlocked.Read(ref _sendTimeouts);
    public long PrunedConnections => Interlocked.Read(ref _pruned);

    internal void CountOpened() => Interlocked.Increment(ref _opened);
    internal void CountClosed() => Interlocked.Increment(ref _closed);
    internal void Received() => Interlocked.Increment(ref _received);
    internal void Broadcasted(int count) => Interlocked.Add(ref _delivered, count);
    internal void OverCapacity() => Interlocked.Increment(ref _overCapacity);
    internal void SendTimeout() => Interlocked.Increment(ref _sendTimeouts);
    internal void Pruned() => Interlocked.Increment(ref _pruned);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"opened={Opened} closed={Closed} received={MessagesReceived} delivered={MessagesDelivered} overCapacity={OverCapacityDisconnects} pruned={PrunedConnections}");
}
