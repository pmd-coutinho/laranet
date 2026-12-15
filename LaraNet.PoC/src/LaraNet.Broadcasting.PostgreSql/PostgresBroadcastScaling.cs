using System.Globalization;
using System.Text;
using LaraNet.Core.Broadcasting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace LaraNet.Broadcasting.PostgreSql;

/// <summary>Where the PostgreSQL scaling keeps its state and which channel the nodes LISTEN on.</summary>
public sealed class PostgresBroadcastScalingOptions
{
    /// <summary>The LISTEN/NOTIFY channel.</summary>
    public string Channel { get; set; } = "laranet_broadcast";

    /// <summary>The prefix of the tables (in the connection's search path).</summary>
    public string TablePrefix { get; set; } = "laranet_broadcast";

    /// <summary>This node's id; a random one by default.</summary>
    public string NodeId { get; set; } = "node-" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>How long a node counts as alive after its last heartbeat (the server beats every 5 s by default).</summary>
    public TimeSpan NodeTimeToLive { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Messages longer than this go through a table and the notification carries their id: NOTIFY payloads are
    /// limited to 8000 bytes.
    /// </summary>
    public int MaxNotifyPayload { get; set; } = 7900;

    /// <summary>Creates the tables at start when missing.</summary>
    public bool CreateTables { get; set; } = true;
}

/// <summary>
/// Several server processes behind one PostgreSQL, for apps without Redis: events fan out through LISTEN/NOTIFY on
/// a dedicated connection, presence members and counts live in tables (an advisory lock per channel keeps member
/// limits and join/leave decisions atomic), and dead nodes are reaped like the Redis scaling does.
/// </summary>
public sealed class PostgresBroadcastScaling : IBroadcastScaling
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly PostgresBroadcastScalingOptions _options;
    private readonly System.Threading.Channels.Channel<Func<Task>> _writes =
        System.Threading.Channels.Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _stopping = new();
    private Task? _listener;
    private Task? _writer;
    private readonly string _nodes;
    private readonly string _presence;
    private readonly string _channels;
    private readonly string _connections;
    private readonly string _messages;

    public PostgresBroadcastScaling(NpgsqlDataSource dataSource, PostgresBroadcastScalingOptions? options = null)
    {
        _dataSource = dataSource;
        _options = options ?? new PostgresBroadcastScalingOptions();
        var p = _options.TablePrefix;
        (_nodes, _presence, _channels, _connections, _messages) = (p + "_nodes", p + "_presence", p + "_channels", p + "_connections", p + "_messages");
    }

    public string NodeId => _options.NodeId;

    public bool IsDistributed => true;

    /// <summary>Creates the tables if they do not exist.</summary>
    public async Task EnsureTablesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            CREATE TABLE IF NOT EXISTS {_nodes} (node text PRIMARY KEY, expires_at timestamptz NOT NULL);
            CREATE TABLE IF NOT EXISTS {_presence} (
                app text NOT NULL, channel text NOT NULL, node text NOT NULL, socket text NOT NULL,
                user_key text NOT NULL, member text NOT NULL, at bigint NOT NULL, seq bigserial,
                PRIMARY KEY (app, channel, node, socket));
            CREATE INDEX IF NOT EXISTS {_presence}_node ON {_presence} (node);
            CREATE TABLE IF NOT EXISTS {_channels} (node text NOT NULL, app text NOT NULL, channel text NOT NULL, count bigint NOT NULL, PRIMARY KEY (node, app, channel));
            CREATE TABLE IF NOT EXISTS {_connections} (node text NOT NULL, app text NOT NULL, count bigint NOT NULL, PRIMARY KEY (node, app));
            CREATE TABLE IF NOT EXISTS {_messages} (id bigserial PRIMARY KEY, payload bytea NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
            """, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StartAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, CancellationToken cancellationToken)
    {
        if (_options.CreateTables)
            await EnsureTablesAsync(cancellationToken).ConfigureAwait(false);
        await HeartbeatAsync(cancellationToken).ConfigureAwait(false);
        _writer = Task.Run(() => RunWritesAsync(_stopping.Token), CancellationToken.None);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _listener = Task.Run(() => ListenAsync(onMessage, ready, _stopping.Token), CancellationToken.None);
        await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>LISTEN on a dedicated connection; notifications are handled one at a time, in order. Reconnects on failure.</summary>
    private async Task ListenAsync(Func<ReadOnlyMemory<byte>, Task> onMessage, TaskCompletionSource ready, CancellationToken stopping)
    {
        var inbox = System.Threading.Channels.Channel.CreateUnbounded<string>(new() { SingleReader = true, SingleWriter = true });
        var handler = Task.Run(async () =>
        {
            await foreach (var payload in inbox.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                try
                {
                    var bytes = payload.StartsWith('@')
                        ? await LoadMessageAsync(long.Parse(payload.AsSpan(1), CultureInfo.InvariantCulture)).ConfigureAwait(false)
                        : Encoding.UTF8.GetBytes(payload);
                    if (bytes is not null)
                        await onMessage(bytes).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"LaraNet.Broadcasting.PostgreSql: a node message failed: {error.Message}");
                }
            }
        }, CancellationToken.None);

        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _dataSource.OpenConnectionAsync(stopping).ConfigureAwait(false);
                connection.Notification += (_, e) => inbox.Writer.TryWrite(e.Payload);
                await using (var listen = new NpgsqlCommand($"LISTEN \"{_options.Channel}\"", connection))
                    await listen.ExecuteNonQueryAsync(stopping).ConfigureAwait(false);
                ready.TrySetResult();
                while (!stopping.IsCancellationRequested)
                    await connection.WaitAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                // Messages published while disconnected are lost, as with Redis pub/sub.
                Console.Error.WriteLine($"LaraNet.Broadcasting.PostgreSql: LISTEN failed, reconnecting: {error.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        inbox.Writer.TryComplete();
        await handler.ConfigureAwait(false);
    }

    private async Task<byte[]?> LoadMessageAsync(long id)
    {
        await using var command = _dataSource.CreateCommand($"SELECT payload FROM {_messages} WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = id });
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as byte[];
    }

    public async Task PublishAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        string payload;
        if (message.Length <= _options.MaxNotifyPayload)
        {
            payload = Encoding.UTF8.GetString(message.Span);
        }
        else
        {
            await using var insert = _dataSource.CreateCommand($"INSERT INTO {_messages} (payload) VALUES ($1) RETURNING id");
            insert.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = message.ToArray() });
            payload = "@" + ((long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!).ToString(CultureInfo.InvariantCulture);
        }
        await using var notify = _dataSource.CreateCommand("SELECT pg_notify($1, $2)");
        notify.Parameters.Add(new NpgsqlParameter<string> { TypedValue = _options.Channel });
        notify.Parameters.Add(new NpgsqlParameter<string> { TypedValue = payload });
        await notify.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PresenceJoinResult> JoinPresenceAsync(string appId, string channel, PresenceEntry entry, int maxMembers, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(connection, transaction, appId, channel, cancellationToken).ConfigureAwait(false);
        var members = await MembersAsync(connection, appId, channel, cancellationToken).ConfigureAwait(false);
        var present = entry.UserKey.Length > 0 && members.Any(m => m.UserKey == entry.UserKey);
        var existing = members.Any(m => m.Node == entry.Node && m.SocketId == entry.SocketId);
        if (!present && !existing && maxMembers > 0 && LocalBroadcastScaling.UniqueUsers(members) >= maxMembers)
            return new PresenceJoinResult(false, false, members);
        await using (var upsert = new NpgsqlCommand($"""
            INSERT INTO {_presence} (app, channel, node, socket, user_key, member, at) VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (app, channel, node, socket) DO UPDATE SET user_key = EXCLUDED.user_key, member = EXCLUDED.member, at = EXCLUDED.at, seq = nextval(pg_get_serial_sequence('{_presence}', 'seq'))
            """, connection, transaction))
        {
            Add(upsert, appId, channel, entry.Node, entry.SocketId, entry.UserKey, entry.MemberJson);
            upsert.Parameters.Add(new NpgsqlParameter<long> { TypedValue = entry.At });
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        members = await MembersAsync(connection, appId, channel, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PresenceJoinResult(true, present, members);
    }

    public async Task<bool> LeavePresenceAsync(string appId, string channel, string socketId, string userKey, long at, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(connection, transaction, appId, channel, cancellationToken).ConfigureAwait(false);
        await using (var delete = new NpgsqlCommand($"DELETE FROM {_presence} WHERE app = $1 AND channel = $2 AND node = $3 AND socket = $4 AND at = $5", connection, transaction))
        {
            Add(delete, appId, channel, NodeId, socketId);
            delete.Parameters.Add(new NpgsqlParameter<long> { TypedValue = at });
            // Already gone (a reaper removed it and announced the departure), or a newer subscription of the socket.
            if (await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                return false;
        }
        var gone = true;
        if (userKey.Length > 0)
        {
            await using var left = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {_presence} WHERE app = $1 AND channel = $2 AND user_key = $3)", connection, transaction);
            Add(left, appId, channel, userKey);
            gone = !(bool)(await left.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return gone;
    }

    public async Task<IReadOnlyList<PresenceEntry>> PresenceAsync(string appId, string channel, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await MembersAsync(connection, appId, channel, cancellationToken).ConfigureAwait(false);
    }

    public void AdjustChannel(string appId, string channel, int delta)
        => Enqueue($"""
            INSERT INTO {_channels} (node, app, channel, count) VALUES ($1, $2, $3, $4)
            ON CONFLICT (node, app, channel) DO UPDATE SET count = {_channels}.count + EXCLUDED.count
            """, $"DELETE FROM {_channels} WHERE node = $1 AND app = $2 AND channel = $3 AND count <= 0", appId, channel, delta);

    public void AdjustConnections(string appId, int delta)
        => Enqueue($"""
            INSERT INTO {_connections} (node, app, count) VALUES ($1, $2, $3)
            ON CONFLICT (node, app) DO UPDATE SET count = GREATEST(0, {_connections}.count + EXCLUDED.count)
            """, null, appId, null, delta);

    /// <summary>Count changes run in call order on one background writer (fire and forget, as with Redis).</summary>
    private void Enqueue(string upsert, string? cleanup, string app, string? channel, int delta)
        => _writes.Writer.TryWrite(async () =>
        {
            await using var batch = _dataSource.CreateBatch();
            var first = new NpgsqlBatchCommand(upsert);
            first.Parameters.Add(new NpgsqlParameter<string> { TypedValue = NodeId });
            first.Parameters.Add(new NpgsqlParameter<string> { TypedValue = app });
            if (channel is not null)
                first.Parameters.Add(new NpgsqlParameter<string> { TypedValue = channel });
            first.Parameters.Add(new NpgsqlParameter<long> { TypedValue = delta });
            batch.BatchCommands.Add(first);
            if (cleanup is not null)
            {
                var second = new NpgsqlBatchCommand(cleanup);
                second.Parameters.Add(new NpgsqlParameter<string> { TypedValue = NodeId });
                second.Parameters.Add(new NpgsqlParameter<string> { TypedValue = app });
                second.Parameters.Add(new NpgsqlParameter<string> { TypedValue = channel! });
                batch.BatchCommands.Add(second);
            }
            await batch.ExecuteNonQueryAsync().ConfigureAwait(false);
        });

    private async Task RunWritesAsync(CancellationToken stopping)
    {
        await foreach (var write in _writes.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                await write().ConfigureAwait(false);
            }
            catch (Exception error) when (!stopping.IsCancellationRequested)
            {
                Console.Error.WriteLine($"LaraNet.Broadcasting.PostgreSql: a count update failed: {error.Message}");
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Waits until the count changes queued so far are written (tests, shutdown).</summary>
    public async Task FlushAsync()
    {
        if (_writer is null)
            return; // Not started: nothing runs the queue.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_writes.Writer.TryWrite(() => { done.TrySetResult(); return Task.CompletedTask; }))
            return;
        await done.Task.ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, long>> ChannelCountsAsync(string appId, CancellationToken cancellationToken)
    {
        await FlushAsync().ConfigureAwait(false);
        await using var command = _dataSource.CreateCommand($"""
            SELECT c.channel, sum(c.count)::bigint FROM {_channels} c JOIN {_nodes} n ON n.node = c.node
            WHERE c.app = $1 AND n.expires_at > now() GROUP BY c.channel HAVING sum(c.count) > 0
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = appId });
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result[reader.GetString(0)] = reader.GetInt64(1);
        return result;
    }

    public async Task<long> ConnectionCountAsync(string appId, CancellationToken cancellationToken)
    {
        await FlushAsync().ConfigureAwait(false);
        await using var command = _dataSource.CreateCommand($"""
            SELECT coalesce(sum(c.count), 0)::bigint FROM {_connections} c JOIN {_nodes} n ON n.node = c.node
            WHERE c.app = $1 AND n.expires_at > now()
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = appId });
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>True when the node row was inserted (<c>xmax = 0</c>): the node is new, or it was reaped.</summary>
    public async Task<bool> HeartbeatAsync(CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand($"""
            INSERT INTO {_nodes} (node, expires_at) VALUES ($1, now() + $2)
            ON CONFLICT (node) DO UPDATE SET expires_at = EXCLUDED.expires_at
            RETURNING (xmax = 0)
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = NodeId });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = _options.NodeTimeToLive });
        var inserted = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        await using var prune = _dataSource.CreateCommand($"DELETE FROM {_messages} WHERE created_at < now() - interval '5 minutes'");
        await prune.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return inserted;
    }

    public async Task<IReadOnlyList<NodePresence>> RestorePresenceAsync(IReadOnlyList<NodePresence> presence, CancellationToken cancellationToken)
    {
        // The counts restored just before (on the writer) are written first: the members are announced after both.
        await FlushAsync().ConfigureAwait(false);
        var added = new List<NodePresence>();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The channel locks in one sorted pass, as the reaper takes them (all its dead nodes' channels at once), so
        // the two cannot deadlock.
        foreach (var group in presence.GroupBy(static p => (p.AppId, p.Channel)).OrderBy(static g => g.Key.AppId + "\n" + g.Key.Channel, StringComparer.Ordinal))
        {
            await LockAsync(connection, transaction, group.Key.AppId, group.Key.Channel, cancellationToken).ConfigureAwait(false);
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in await MembersAsync(connection, group.Key.AppId, group.Key.Channel, cancellationToken).ConfigureAwait(false))
            {
                if (member.UserKey.Length > 0)
                    present.Add(member.UserKey);
            }
            foreach (var item in group)
            {
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO {_presence} (app, channel, node, socket, user_key, member, at) VALUES ($1, $2, $3, $4, $5, $6, $7)
                    ON CONFLICT (app, channel, node, socket) DO NOTHING
                    """, connection, transaction);
                Add(insert, item.AppId, item.Channel, item.Entry.Node, item.Entry.SocketId, item.Entry.UserKey, item.Entry.MemberJson);
                insert.Parameters.Add(new NpgsqlParameter<long> { TypedValue = item.Entry.At });
                if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                    continue;
                if (item.Entry.UserKey.Length == 0 || present.Add(item.Entry.UserKey))
                    added.Add(item);
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        // In the caller's order.
        var announce = new HashSet<NodePresence>(added, ReferenceEqualityComparer.Instance);
        return presence.Where(announce.Contains).ToArray();
    }

    public void RestoreCounts(IReadOnlyList<NodeChannelCount> channels, IReadOnlyList<NodeConnectionCount> connections)
    {
        var channelRows = channels.Where(static c => c.Count > 0).ToArray();
        var connectionRows = connections.Where(static c => c.Count > 0).ToArray();
        // On the writer, in call order with the adjustments.
        _writes.Writer.TryWrite(async () =>
        {
            await using var batch = _dataSource.CreateBatch();
            batch.BatchCommands.Add(NodeCommand($"DELETE FROM {_channels} WHERE node = $1"));
            batch.BatchCommands.Add(NodeCommand($"DELETE FROM {_connections} WHERE node = $1"));
            var insertChannels = NodeCommand($"INSERT INTO {_channels} (node, app, channel, count) SELECT $1, a, c, n FROM unnest($2::text[], $3::text[], $4::bigint[]) AS u(a, c, n)");
            insertChannels.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = channelRows.Select(static c => c.AppId).ToArray() });
            insertChannels.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = channelRows.Select(static c => c.Channel).ToArray() });
            insertChannels.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = channelRows.Select(static c => c.Count).ToArray() });
            batch.BatchCommands.Add(insertChannels);
            var insertConnections = NodeCommand($"INSERT INTO {_connections} (node, app, count) SELECT $1, a, n FROM unnest($2::text[], $3::bigint[]) AS u(a, n)");
            insertConnections.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = connectionRows.Select(static c => c.AppId).ToArray() });
            insertConnections.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = connectionRows.Select(static c => c.Count).ToArray() });
            batch.BatchCommands.Add(insertConnections);
            await batch.ExecuteNonQueryAsync().ConfigureAwait(false);
        });
    }

    private NpgsqlBatchCommand NodeCommand(string sql)
    {
        var command = new NpgsqlBatchCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = NodeId });
        return command;
    }

    public async Task<IReadOnlyList<OrphanedMember>> ReapDeadNodesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Advisory locks are database-wide: the key names the schema and the table prefix, so apps (or tests) that
        // share a database in other schemas do not block each other's reaper.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtext(current_schema() || ':' || $1))", connection, transaction))
        {
            lockCommand.Parameters.Add(new NpgsqlParameter<string> { TypedValue = _options.TablePrefix + ":reaper" });
            if (!(bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                return [];
        }
        var dead = new List<string>();
        await using (var select = new NpgsqlCommand($"SELECT node FROM {_nodes} WHERE expires_at <= now()", connection, transaction))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                dead.Add(reader.GetString(0));
        }
        var orphans = await RemoveNodesAsync(connection, transaction, dead, onlyIfExpired: true, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return orphans;
    }

    public async Task<IReadOnlyList<OrphanedMember>> LeaveClusterAsync(CancellationToken cancellationToken)
    {
        await FlushAsync().ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var orphans = await RemoveNodesAsync(connection, transaction, [NodeId], onlyIfExpired: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return orphans;
    }

    private async Task<IReadOnlyList<OrphanedMember>> RemoveNodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<string> nodes, bool onlyIfExpired, CancellationToken cancellationToken)
    {
        // The node rows first. A row lock orders the removal with that node's own heartbeat: a heartbeat that came
        // first leaves nothing to delete here (the node is alive again), and one that comes after waits for this
        // transaction, then inserts the row anew and is told the node was reaped.
        var claimed = new List<string>();
        foreach (var node in nodes)
        {
            await using var claim = new NpgsqlCommand($"DELETE FROM {_nodes} WHERE node = $1" + (onlyIfExpired ? " AND expires_at <= now()" : string.Empty), connection, transaction);
            claim.Parameters.Add(new NpgsqlParameter<string> { TypedValue = node });
            if (await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0 || !onlyIfExpired)
                claimed.Add(node);
        }
        if (claimed.Count == 0)
            return [];
        // Then the lock of every channel any of those nodes is on, all in one sorted pass: joins and leaves take one
        // channel lock, and the restore takes its channels in the same order, so no two of them can deadlock (V1-NIT-3;
        // sorting per node let a reaper of two nodes and a restore take two channels in opposite orders). The member
        // decisions below then see every concurrent join and leave whole (MIN-4 of the M12 review).
        var channels = new List<(string App, string Channel)>();
        await using (var select = new NpgsqlCommand($"SELECT DISTINCT app, channel FROM {_presence} WHERE node = ANY($1)", connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = [.. claimed] });
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                channels.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var (app, channel) in channels.OrderBy(static c => c.App + "\n" + c.Channel, StringComparer.Ordinal))
            await LockAsync(connection, transaction, app, channel, cancellationToken).ConfigureAwait(false);

        var orphans = new List<OrphanedMember>();
        foreach (var node in claimed)
            orphans.AddRange(await RemoveClaimedNodeAsync(connection, transaction, node, cancellationToken).ConfigureAwait(false));
        return orphans;
    }

    /// <summary>Deletes a claimed node's rows, its channel locks held; returns its members whose user has no row left.</summary>
    private async Task<IReadOnlyList<OrphanedMember>> RemoveClaimedNodeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string node, CancellationToken cancellationToken)
    {

        // Deleted rows whose user has no row left on the channel: one member_removed per user (or anonymous socket).
        // A batch, as Npgsql does not take several statements with positional parameters in one command.
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var sql in new[]
        {
            $"""
            WITH removed AS (DELETE FROM {_presence} WHERE node = $1 RETURNING app, channel, user_key, member, seq)
            SELECT DISTINCT ON (r.app, r.channel, CASE WHEN r.user_key = '' THEN r.seq::text ELSE r.user_key END) r.app, r.channel, r.member
            FROM removed r
            WHERE r.user_key = '' OR NOT EXISTS (
                SELECT 1 FROM {_presence} p WHERE p.app = r.app AND p.channel = r.channel AND p.user_key = r.user_key AND p.node <> $1)
            ORDER BY r.app, r.channel, CASE WHEN r.user_key = '' THEN r.seq::text ELSE r.user_key END, r.seq
            """,
            $"DELETE FROM {_channels} WHERE node = $1",
            $"DELETE FROM {_connections} WHERE node = $1",
        })
        {
            var command = new NpgsqlBatchCommand(sql);
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = node });
            batch.BatchCommands.Add(command);
        }
        var orphans = new List<OrphanedMember>();
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                orphans.Add(new OrphanedMember(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return orphans;
    }

    /// <summary>The channel's advisory lock, for this transaction (in this schema and table prefix).</summary>
    private async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string app, string channel, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext(current_schema() || ':' || $1))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = _options.TablePrefix + ":" + app + "\n" + channel });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<PresenceEntry>> MembersAsync(NpgsqlConnection connection, string app, string channel, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT node, socket, user_key, member, at FROM {_presence} WHERE app = $1 AND channel = $2 ORDER BY seq", connection);
        Add(command, app, channel);
        var members = new List<PresenceEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            members.Add(new PresenceEntry(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4)));
        return members;
    }

    private static void Add(NpgsqlCommand command, params string[] values)
    {
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = value });
    }

    public async ValueTask DisposeAsync()
    {
        _writes.Writer.TryComplete();
        if (_writer is not null)
            await _writer.ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_listener is not null)
            await _listener.ConfigureAwait(false);
        _stopping.Dispose();
    }
}

/// <summary>Registers the PostgreSQL scaling for <c>AddBroadcastServer</c>.</summary>
public static class PostgresBroadcastScalingExtensions
{
    /// <summary>Fans the websocket server out through PostgreSQL LISTEN/NOTIFY on <paramref name="dataSource"/>.</summary>
    public static IServiceCollection AddPostgresBroadcastScaling(this IServiceCollection services, Func<IServiceProvider, NpgsqlDataSource> dataSource, Action<PostgresBroadcastScalingOptions>? configure = null)
    {
        var options = new PostgresBroadcastScalingOptions();
        configure?.Invoke(options);
        services.RemoveAll<IBroadcastScaling>();
        services.AddSingleton<IBroadcastScaling>(sp => new PostgresBroadcastScaling(dataSource(sp), options));
        return services;
    }
}
