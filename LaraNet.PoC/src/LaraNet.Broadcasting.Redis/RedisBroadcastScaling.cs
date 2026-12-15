using System.Globalization;
using LaraNet.Core.Broadcasting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace LaraNet.Broadcasting.Redis;

/// <summary>Where the Redis scaling keeps its state and which pub/sub channel the nodes share.</summary>
public sealed class RedisBroadcastScalingOptions
{
    /// <summary>The pub/sub channel (Reverb's <c>REVERB_SCALING_CHANNEL</c>, default <c>reverb</c>).</summary>
    public string Channel { get; set; } = "reverb";

    /// <summary>The prefix of every state key.</summary>
    public string Prefix { get; set; } = "laranet_broadcast";

    /// <summary>The Redis database of the state keys (pub/sub ignores databases).</summary>
    public int Database { get; set; } = -1;

    /// <summary>This node's id; a random one by default.</summary>
    public string NodeId { get; set; } = "node-" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>How long a node counts as alive after its last heartbeat (the server beats every 5 s by default).</summary>
    public TimeSpan NodeTimeToLive { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Several server processes behind one Redis, as Reverb scales: every node publishes the events it receives on one
/// pub/sub channel and delivers what it reads from it to its own sockets. Presence members, channel and connection
/// counts live in Redis (Lua scripts keep the member limit and <c>member_added</c>/<c>member_removed</c> decisions
/// atomic), so the HTTP API and presence lists are correct across nodes. A node that stops heartbeating is reaped by
/// another node, which announces its members' departure; Reverb has no such step.
/// </summary>
public sealed class RedisBroadcastScaling : IBroadcastScaling
{
    // KEYS: presence hash, sequence, node presence index. ARGV: field, user key, at, member JSON, max members, index entry.
    private const string JoinScript = """
        local entries = redis.call('HVALS', KEYS[1])
        local users = {}
        local unique = 0
        local present = 0
        for _, value in ipairs(entries) do
          local _, _, user = string.find(value, '^[^\n]*\n([^\n]*)\n')
          if user == '' then
            unique = unique + 1
          elseif not users[user] then
            users[user] = true
            unique = unique + 1
          end
          if ARGV[2] ~= '' and user == ARGV[2] then present = 1 end
        end
        local existing = redis.call('HEXISTS', KEYS[1], ARGV[1])
        if present == 0 and existing == 0 and tonumber(ARGV[5]) > 0 and unique >= tonumber(ARGV[5]) then
          return {0, 0, redis.call('HGETALL', KEYS[1])}
        end
        local seq = redis.call('INCR', KEYS[2])
        redis.call('HSET', KEYS[1], ARGV[1], seq .. '\n' .. ARGV[2] .. '\n' .. ARGV[3] .. '\n' .. ARGV[4])
        redis.call('SADD', KEYS[3], ARGV[6])
        return {1, present, redis.call('HGETALL', KEYS[1])}
        """;

    // KEYS: presence hash. ARGV: field, user key, at. Returns 1 when the field was there and the user has no
    // subscription left; 0 when it was already gone (a reaper removed it and announced the departure) or holds a
    // newer subscription of the same socket (another at), which a late leave must not remove.
    private const string LeaveScript = """
        local value = redis.call('HGET', KEYS[1], ARGV[1])
        if not value then return 0 end
        local _, _, at = string.find(value, '^[^\n]*\n[^\n]*\n([^\n]*)\n')
        if at ~= ARGV[3] then return 0 end
        redis.call('HDEL', KEYS[1], ARGV[1])
        if ARGV[2] == '' then return 1 end
        for _, value in ipairs(redis.call('HVALS', KEYS[1])) do
          local _, _, user = string.find(value, '^[^\n]*\n([^\n]*)\n')
          if user == ARGV[2] then return 0 end
        end
        return 1
        """;

    // KEYS: counts hash. ARGV: field, delta.
    private const string AdjustScript = """
        local count = redis.call('HINCRBY', KEYS[1], ARGV[1], ARGV[2])
        if count <= 0 then redis.call('HDEL', KEYS[1], ARGV[1]) end
        return count
        """;

    // Removes a node's state in one step, atomic with every join, leave and heartbeat (MIN-4 of the M12 review).
    // KEYS: the live-node zset. ARGV: node, now (ms), key prefix, '1' to remove the node only while it is expired.
    // Returns app, channel, member triples: the removed members whose user has no subscription left, oldest first.
    // A node whose heartbeat came back first is left alone; one that beats after this ran is told it was reaped.
    private const string RemoveNodeScript = """
        local nodes, node, now, prefix = KEYS[1], ARGV[1], tonumber(ARGV[2]), ARGV[3]
        if ARGV[4] == '1' then
          local score = redis.call('ZSCORE', nodes, node)
          if not score or tonumber(score) >= now then return {} end
        end
        redis.call('ZREM', nodes, node)
        local result = {}
        local index = prefix .. ':node:' .. node .. ':presence'
        local apps = prefix .. ':node:' .. node .. ':apps'
        local mine = node .. '|'
        for _, entry in ipairs(redis.call('SMEMBERS', index)) do
          local nl = string.find(entry, '\n', 1, true)
          local app, channel = string.sub(entry, 1, nl - 1), string.sub(entry, nl + 1)
          local key = prefix .. ':presence:' .. app .. ':' .. channel
          local all = redis.call('HGETALL', key)
          local removed, remaining = {}, {}
          for i = 1, #all, 2 do
            local _, _, seq, user, member = string.find(all[i + 1], '^([^\n]*)\n([^\n]*)\n[^\n]*\n(.*)$')
            if string.sub(all[i], 1, #mine) == mine then
              redis.call('HDEL', key, all[i])
              table.insert(removed, {tonumber(seq), user, member})
            elseif user ~= '' then
              remaining[user] = true
            end
          end
          table.sort(removed, function(a, b) return a[1] < b[1] end)
          local announced = {}
          for _, r in ipairs(removed) do
            if r[2] == '' or (not remaining[r[2]] and not announced[r[2]]) then
              announced[r[2]] = true
              table.insert(result, app)
              table.insert(result, channel)
              table.insert(result, r[3])
            end
          end
        end
        for _, app in ipairs(redis.call('SMEMBERS', apps)) do
          redis.call('DEL', prefix .. ':channels:' .. node .. ':' .. app)
        end
        redis.call('DEL', index, apps, prefix .. ':connections:' .. node)
        return result
        """;

    // Puts back this node's missing presence fields on one channel (an existing field is kept).
    // KEYS: presence hash, sequence, node presence index. ARGV: index entry, then field, user key, at, member per entry.
    // Returns the 0-based positions of the entries whose user had no subscription on the channel.
    private const string RestoreScript = """
        local present = {}
        for _, value in ipairs(redis.call('HVALS', KEYS[1])) do
          local _, _, user = string.find(value, '^[^\n]*\n([^\n]*)\n')
          if user ~= '' then present[user] = true end
        end
        local added = {}
        for i = 2, #ARGV, 4 do
          local field, user = ARGV[i], ARGV[i + 1]
          if redis.call('HEXISTS', KEYS[1], field) == 0 then
            local seq = redis.call('INCR', KEYS[2])
            redis.call('HSET', KEYS[1], field, seq .. '\n' .. user .. '\n' .. ARGV[i + 2] .. '\n' .. ARGV[i + 3])
            if user == '' or not present[user] then
              table.insert(added, (i - 2) / 4)
              if user ~= '' then present[user] = true end
            end
          end
        end
        redis.call('SADD', KEYS[3], ARGV[1])
        return added
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisBroadcastScalingOptions _options;
    private readonly TimeProvider _time;
    private ChannelMessageQueue? _queue;

    public RedisBroadcastScaling(IConnectionMultiplexer redis, RedisBroadcastScalingOptions? options = null, TimeProvider? time = null)
    {
        _redis = redis;
        _options = options ?? new RedisBroadcastScalingOptions();
        _time = time ?? TimeProvider.System;
    }

    public string NodeId => _options.NodeId;

    public bool IsDistributed => true;

    private IDatabase Db => _redis.GetDatabase(_options.Database);

    private RedisChannel PubSub => RedisChannel.Literal(_options.Channel);

    private string Key(string suffix) => _options.Prefix + ":" + suffix;

    private string PresenceKey(string app, string channel) => Key($"presence:{app}:{channel}");

    private string NodeIndexKey(string node) => Key($"node:{node}:presence");

    private string NodeAppsKey(string node) => Key($"node:{node}:apps");

    private string ChannelsKey(string node, string app) => Key($"channels:{node}:{app}");

    private string ConnectionsKey(string node) => Key($"connections:{node}");

    private string NodesKey => Key("nodes");

    public async Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken)
    {
        await HeartbeatAsync(cancellationToken).ConfigureAwait(false);
        _queue = await _redis.GetSubscriber().SubscribeAsync(PubSub).ConfigureAwait(false);
        // A ChannelMessageQueue hands messages over one at a time, in publish order.
        _queue.OnMessage(async message =>
        {
            if (message.Message.HasValue)
                await onMessage((byte[])message.Message!).ConfigureAwait(false);
        });
    }

    public Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        => _redis.GetSubscriber().PublishAsync(PubSub, message.ToArray());

    public async Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken)
    {
        var result = (RedisResult[])(await Db.ScriptEvaluateAsync(JoinScript,
            [PresenceKey(appId, channel), Key("presence-seq"), NodeIndexKey(entry.Node)],
            [Field(entry.Node, entry.SocketId), entry.UserKey, entry.At.ToString(CultureInfo.InvariantCulture), entry.MemberJson, maxMembers, appId + "\n" + channel]).ConfigureAwait(false))!;
        return new PresenceJoinResult((long)result[0] == 1, (long)result[1] == 1, Parse((RedisResult[])result[2]!));
    }

    public async Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken)
        => (long)(await Db.ScriptEvaluateAsync(LeaveScript, [PresenceKey(appId, channel)], [Field(NodeId, socketId), userKey, at.ToString(CultureInfo.InvariantCulture)]).ConfigureAwait(false)) == 1;

    public async Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken)
    {
        var all = await Db.HashGetAllAsync(PresenceKey(appId, channel)).ConfigureAwait(false);
        return Parse(all.SelectMany(e => new[] { RedisResult.Create(e.Name), RedisResult.Create(e.Value) }).ToArray());
    }

    public void AdjustChannel(string appId, string channel, int delta)
    {
        // Fire and forget keeps call order on the multiplexer's connection.
        Db.SetAdd(NodeAppsKey(NodeId), appId, CommandFlags.FireAndForget);
        Db.ScriptEvaluate(AdjustScript, [ChannelsKey(NodeId, appId)], [channel, delta], CommandFlags.FireAndForget);
    }

    public void AdjustConnections(string appId, int delta)
        => Db.ScriptEvaluate(AdjustScript, [ConnectionsKey(NodeId)], [appId, delta], CommandFlags.FireAndForget);

    public async Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var node in await LiveNodesAsync().ConfigureAwait(false))
        {
            foreach (var entry in await Db.HashGetAllAsync(ChannelsKey(node, appId)).ConfigureAwait(false))
                result[entry.Name!] = result.GetValueOrDefault(entry.Name!) + (long)entry.Value;
        }
        return result;
    }

    public async Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken)
    {
        long total = 0;
        foreach (var node in await LiveNodesAsync().ConfigureAwait(false))
            total += (long?)await Db.HashGetAsync(ConnectionsKey(node), appId).ConfigureAwait(false) ?? 0;
        return total;
    }

    /// <summary>True when the node was not in the live set: it is new, or it was reaped (ZADD added it).</summary>
    public Task<bool> HeartbeatAsync(CancellationToken cancellationToken)
        => Db.SortedSetAddAsync(NodesKey, NodeId, (_time.GetUtcNow() + _options.NodeTimeToLive).ToUnixTimeMilliseconds());

    public async Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken)
    {
        var added = new List<NodePresence>();
        foreach (var group in presence.GroupBy(static p => (p.AppId, p.Channel)))
        {
            var items = group.ToArray();
            var args = new List<RedisValue>(1 + items.Length * 4) { group.Key.AppId + "\n" + group.Key.Channel };
            foreach (var item in items)
            {
                args.Add(Field(item.Entry.Node, item.Entry.SocketId));
                args.Add(item.Entry.UserKey);
                args.Add(item.Entry.At.ToString(CultureInfo.InvariantCulture));
                args.Add(item.Entry.MemberJson);
            }
            var result = (RedisResult[])(await Db.ScriptEvaluateAsync(RestoreScript,
                [PresenceKey(group.Key.AppId, group.Key.Channel), Key("presence-seq"), NodeIndexKey(NodeId)], [.. args]).ConfigureAwait(false))!;
            foreach (var position in result)
                added.Add(items[(int)(long)position]);
        }
        return added;
    }

    public void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections)
    {
        // One MULTI/EXEC, queued on the multiplexer in call order with the fire-and-forget adjustments.
        var transaction = Db.CreateTransaction();
        foreach (var app in channels.Select(static c => c.AppId).Concat(connections.Select(static c => c.AppId)).Distinct())
        {
            _ = transaction.KeyDeleteAsync(ChannelsKey(NodeId, app));
            _ = transaction.SetAddAsync(NodeAppsKey(NodeId), app);
        }
        _ = transaction.KeyDeleteAsync(ConnectionsKey(NodeId));
        foreach (var group in channels.Where(static c => c.Count > 0).GroupBy(static c => c.AppId))
            _ = transaction.HashSetAsync(ChannelsKey(NodeId, group.Key), group.Select(static c => new HashEntry(c.Channel, c.Count)).ToArray());
        var counted = connections.Where(static c => c.Count > 0).Select(static c => new HashEntry(c.AppId, c.Count)).ToArray();
        if (counted.Length > 0)
            _ = transaction.HashSetAsync(ConnectionsKey(NodeId), counted);
        _ = transaction.ExecuteAsync(CommandFlags.FireAndForget);
    }

    private async Task<string[]> LiveNodesAsync()
        => (await Db.SortedSetRangeByScoreAsync(NodesKey, _time.GetUtcNow().ToUnixTimeMilliseconds(), double.PositiveInfinity).ConfigureAwait(false))
            .Select(static v => (string)v!).ToArray();

    public async Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken)
    {
        var dead = await Db.SortedSetRangeByScoreAsync(NodesKey, double.NegativeInfinity, _time.GetUtcNow().ToUnixTimeMilliseconds(), Exclude.Stop).ConfigureAwait(false);
        if (dead.Length == 0)
            return [];
        // One node reaps at a time.
        var token = NodeId;
        if (!await Db.LockTakeAsync(Key("reaper"), token, TimeSpan.FromSeconds(30)).ConfigureAwait(false))
            return [];
        try
        {
            var orphans = new List<OrphanedMember>();
            foreach (var node in dead)
                orphans.AddRange(await RemoveNodeAsync((string)node!, onlyIfExpired: true).ConfigureAwait(false));
            return orphans;
        }
        finally
        {
            await Db.LockReleaseAsync(Key("reaper"), token).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken)
        => RemoveNodeAsync(NodeId, onlyIfExpired: false);

    /// <summary>Removes a node's presence entries and counts atomically; returns the members left with no connection.</summary>
    private async Task<IReadOnlyList<OrphanedMember>> RemoveNodeAsync(string node, bool onlyIfExpired)
    {
        var result = (RedisResult[])(await Db.ScriptEvaluateAsync(RemoveNodeScript, [NodesKey],
            [node, _time.GetUtcNow().ToUnixTimeMilliseconds(), _options.Prefix, onlyIfExpired ? "1" : "0"]).ConfigureAwait(false))!;
        var orphans = new List<OrphanedMember>(result.Length / 3);
        for (var i = 0; i + 2 < result.Length; i += 3)
            orphans.Add(new OrphanedMember((string)result[i]!, (string)result[i + 1]!, (string)result[i + 2]!));
        return orphans;
    }

    private static string Field(string node, string socket) => node + "|" + socket;

    /// <summary>HGETALL pairs to entries, ordered by the join sequence.</summary>
    private static IReadOnlyList<PresenceEntry> Parse(RedisResult[] pairs)
    {
        var entries = new List<(long Seq, PresenceEntry Entry)>(pairs.Length / 2);
        for (var i = 0; i + 1 < pairs.Length; i += 2)
        {
            var field = (string)pairs[i]!;
            var value = ((string)pairs[i + 1]!).Split('\n', 4);
            var bar = field.IndexOf('|', StringComparison.Ordinal);
            entries.Add((long.Parse(value[0], CultureInfo.InvariantCulture), new PresenceEntry(
                field[..bar], field[(bar + 1)..], value[1], value[3], long.Parse(value[2], CultureInfo.InvariantCulture))));
        }
        return entries.OrderBy(static e => e.Seq).Select(static e => e.Entry).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_queue is not null)
            await _queue.UnsubscribeAsync().ConfigureAwait(false);
    }
}

/// <summary>Registers the Redis scaling for <c>AddBroadcastServer</c>.</summary>
public static class RedisBroadcastScalingExtensions
{
    /// <summary>
    /// Fans the websocket server out through Redis on the registered <see cref="IConnectionMultiplexer"/> (or
    /// <paramref name="connection"/>). Call before <c>AddBroadcastServer</c>, or instead of its in-memory default.
    /// </summary>
    public static IServiceCollection AddRedisBroadcastScaling(this IServiceCollection services, Action<RedisBroadcastScalingOptions>? configure = null, Func<IServiceProvider, IConnectionMultiplexer>? connection = null)
    {
        var options = new RedisBroadcastScalingOptions();
        configure?.Invoke(options);
        services.RemoveAll<IBroadcastScaling>();
        services.AddSingleton<IBroadcastScaling>(sp => new RedisBroadcastScaling(
            connection?.Invoke(sp) ?? sp.GetRequiredService<IConnectionMultiplexer>(), options, sp.GetService<TimeProvider>()));
        return services;
    }
}
