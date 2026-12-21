using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Pulse.Storage;

/// <summary>
/// ADO.NET Pulse storage supporting both PostgreSQL and SQLite with Laravel Pulse v1.12.0's exact 3-table schema
/// (<c>pulse_values</c>, <c>pulse_entries</c>, <c>pulse_aggregates</c>) and atomic bucketed upserts across
/// all 4 periods (60s, 360s, 1440s, 10080s). 100% Native AOT compatible.
/// </summary>
public sealed class DatabasePulseStorage : IPulseStorage
{
    private static readonly int[] BucketPeriods = [60, 360, 1440, 10080];

    private readonly Func<DbConnection> _connectionFactory;
    private readonly int _chunkSize;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _schemaEnsured;

    public DatabasePulseStorage(
        Func<DbConnection> connectionFactory,
        int chunkSize = 1000,
        TimeProvider? timeProvider = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _chunkSize = Math.Max(1, chunkSize);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private async Task EnsureSchemaIfNeededAsync(CancellationToken ct)
    {
        if (_schemaEnsured)
            return;
        await _schemaLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_schemaEnsured)
                return;
            await EnsureSchemaAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private static bool IsPostgres(DbConnection conn) =>
        conn.GetType().FullName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private static string ComputeKeyHash(string key)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexStringLower(bytes);
    }

    private static Guid ComputeKeyHashGuid(string key)
    {
        var hex = ComputeKeyHash(key);
        return Guid.ParseExact(hex, "N");
    }

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);

        string[] statements = pg
            ? [
                """
                CREATE TABLE IF NOT EXISTS pulse_values (
                    id BIGSERIAL PRIMARY KEY,
                    timestamp INTEGER NOT NULL,
                    type VARCHAR(255) NOT NULL,
                    "key" TEXT NOT NULL,
                    key_hash UUID GENERATED ALWAYS AS (md5("key")::uuid) STORED,
                    value TEXT NOT NULL
                )
                """,
                "CREATE INDEX IF NOT EXISTS pulse_values_timestamp_index ON pulse_values (timestamp)",
                "CREATE INDEX IF NOT EXISTS pulse_values_type_index ON pulse_values (type)",
                "CREATE UNIQUE INDEX IF NOT EXISTS pulse_values_type_key_hash_unique ON pulse_values (type, key_hash)",
                """
                CREATE TABLE IF NOT EXISTS pulse_entries (
                    id BIGSERIAL PRIMARY KEY,
                    timestamp INTEGER NOT NULL,
                    type VARCHAR(255) NOT NULL,
                    "key" TEXT NOT NULL,
                    key_hash UUID GENERATED ALWAYS AS (md5("key")::uuid) STORED,
                    value BIGINT NULL
                )
                """,
                "CREATE INDEX IF NOT EXISTS pulse_entries_timestamp_index ON pulse_entries (timestamp)",
                "CREATE INDEX IF NOT EXISTS pulse_entries_type_index ON pulse_entries (type)",
                "CREATE INDEX IF NOT EXISTS pulse_entries_key_hash_index ON pulse_entries (key_hash)",
                "CREATE INDEX IF NOT EXISTS pulse_entries_timestamp_type_key_hash_value_index ON pulse_entries (timestamp, type, key_hash, value)",
                """
                CREATE TABLE IF NOT EXISTS pulse_aggregates (
                    id BIGSERIAL PRIMARY KEY,
                    bucket INTEGER NOT NULL,
                    period INTEGER NOT NULL,
                    type VARCHAR(255) NOT NULL,
                    "key" TEXT NOT NULL,
                    key_hash UUID GENERATED ALWAYS AS (md5("key")::uuid) STORED,
                    aggregate VARCHAR(255) NOT NULL,
                    value DECIMAL(20, 2) NOT NULL,
                    count INTEGER NULL
                )
                """,
                "CREATE UNIQUE INDEX IF NOT EXISTS pulse_aggregates_bucket_period_type_aggregate_key_hash_unique ON pulse_aggregates (bucket, period, type, aggregate, key_hash)",
                "CREATE INDEX IF NOT EXISTS pulse_aggregates_period_bucket_index ON pulse_aggregates (period, bucket)",
                "CREATE INDEX IF NOT EXISTS pulse_aggregates_type_index ON pulse_aggregates (type)",
                "CREATE INDEX IF NOT EXISTS pulse_aggregates_period_type_aggregate_bucket_index ON pulse_aggregates (period, type, aggregate, bucket)",
            ]
            : [
                """
                CREATE TABLE IF NOT EXISTS pulse_values (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp INTEGER NOT NULL,
                    type TEXT NOT NULL,
                    "key" TEXT NOT NULL,
                    key_hash TEXT NOT NULL,
                    value TEXT NOT NULL
                )
                """,
                "CREATE INDEX IF NOT EXISTS pulse_values_timestamp_index ON pulse_values (timestamp)",
                "CREATE INDEX IF NOT EXISTS pulse_values_type_index ON pulse_values (type)",
                "CREATE UNIQUE INDEX IF NOT EXISTS pulse_values_type_key_hash_unique ON pulse_values (type, key_hash)",
                """
                CREATE TABLE IF NOT EXISTS pulse_entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp INTEGER NOT NULL,
                    type TEXT NOT NULL,
                    "key" TEXT NOT NULL,
                    key_hash TEXT NOT NULL,
                    value INTEGER NULL
                )
                """,
                "CREATE INDEX IF NOT EXISTS pulse_entries_timestamp_index ON pulse_entries (timestamp)",
                "CREATE INDEX IF NOT EXISTS pulse_entries_type_index ON pulse_entries (type)",
                "CREATE INDEX IF NOT EXISTS pulse_entries_key_hash_index ON pulse_entries (key_hash)",
                "CREATE INDEX IF NOT EXISTS pulse_entries_timestamp_type_key_hash_value_index ON pulse_entries (timestamp, type, key_hash, value)",
                """
                CREATE TABLE IF NOT EXISTS pulse_aggregates (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    bucket INTEGER NOT NULL,
                    period INTEGER NOT NULL,
                    type TEXT NOT NULL,
                    "key" TEXT NOT NULL,
                    key_hash TEXT NOT NULL,
                    aggregate TEXT NOT NULL,
                    value REAL NOT NULL,
                    count INTEGER NULL
                )
                """,
                "CREATE UNIQUE INDEX IF NOT EXISTS pulse_aggregates_bucket_period_type_aggregate_key_hash_unique ON pulse_aggregates (bucket, period, type, aggregate, key_hash)",
                "CREATE INDEX IF NOT EXISTS pulse_aggregates_period_bucket_index ON pulse_aggregates (period, bucket)",
                "CREATE INDEX IF NOT EXISTS pulse_aggregates_type_index ON pulse_aggregates (type)",
                "CREATE INDEX IF NOT EXISTS pulse_aggregates_period_type_aggregate_bucket_index ON pulse_aggregates (period, type, aggregate, bucket)",
            ];

        foreach (var sql in statements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        _schemaEnsured = true;
    }

    public async Task StoreAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0)
            return;

        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);

        for (var offset = 0; offset < items.Count; offset += _chunkSize)
        {
            var count = Math.Min(_chunkSize, items.Count - offset);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Pre-collapse aggregates within this chunk to minimize DB round-trips.
            var aggMap = new Dictionary<(long Bucket, int Period, string Type, string Key, string Agg), (double Value, int Count)>();

            for (var i = offset; i < offset + count; i++)
            {
                var item = items[i];
                if (item is PulseValue val)
                {
                    await UpsertValueAsync(conn, tx, pg, val, ct).ConfigureAwait(false);
                }
                else if (item is PulseEntry entry)
                {
                    if (!entry.OnlyBuckets)
                        await InsertEntryAsync(conn, tx, pg, entry, ct).ConfigureAwait(false);

                    foreach (var agg in entry.Aggregates)
                    {
                        foreach (var period in BucketPeriods)
                        {
                            var bucket = (entry.Timestamp / period) * period;
                            var k = (bucket, period, entry.Type, entry.Key, agg);
                            var v = (double)(entry.Value ?? 1);

                            if (!aggMap.TryGetValue(k, out var cur))
                            {
                                aggMap[k] = agg switch
                                {
                                    "count" => (1, 1),
                                    "avg" => (v, 1),
                                    _ => (v, 1),
                                };
                            }
                            else
                            {
                                aggMap[k] = agg switch
                                {
                                    "count" => (cur.Value + 1, cur.Count + 1),
                                    "sum" => (cur.Value + v, cur.Count + 1),
                                    "min" => (Math.Min(cur.Value, v), cur.Count + 1),
                                    "max" => (Math.Max(cur.Value, v), cur.Count + 1),
                                    "avg" => ((cur.Value * cur.Count + v) / (cur.Count + 1), cur.Count + 1),
                                    _ => cur,
                                };
                            }
                        }
                    }
                }
            }

            foreach (var (k, acc) in aggMap)
            {
                await UpsertAggregateAsync(conn, tx, pg, k.Bucket, k.Period, k.Type, k.Key, k.Agg, acc.Value, acc.Count, ct)
                    .ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task TrimAsync(TimeSpan keep, CancellationToken ct = default)
    {
        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var keepCutoff = now - (long)keep.TotalSeconds;
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);

        string[] entryAndValueSqls =
        [
            "DELETE FROM pulse_values WHERE timestamp < @cutoff",
            "DELETE FROM pulse_entries WHERE timestamp < @cutoff",
        ];

        foreach (var sql in entryAndValueSqls)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            AddParam(cmd, "@cutoff", keepCutoff);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Per-period trimming matching Laravel Pulse: each period trims buckets older than
        // max(now - period.Window, now - keep) so 60s buckets are purged after 1h, 360s after 6h, etc.
        foreach (var period in PulsePeriod.All)
        {
            var periodCutoff = Math.Max(now - (long)period.Window.TotalSeconds, keepCutoff);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM pulse_aggregates WHERE period = @period AND bucket < @cutoff";
            AddParam(cmd, "@period", period.BucketSeconds);
            AddParam(cmd, "@cutoff", periodCutoff);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task PurgeAsync(IReadOnlyList<string>? types = null, CancellationToken ct = default)
    {
        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);

        if (types is null || types.Count == 0)
        {
            foreach (var table in new[] { "pulse_values", "pulse_entries", "pulse_aggregates" })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"DELETE FROM {table}";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            return;
        }

        var placeholders = string.Join(", ", types.Select((_, idx) => $"@t{idx}"));
        foreach (var table in new[] { "pulse_values", "pulse_entries", "pulse_aggregates" })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table} WHERE type IN ({placeholders})";
            for (var i = 0; i < types.Count; i++)
                AddParam(cmd, $"@t{i}", types[i]);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyDictionary<string, PulseStoredValue>> ValuesAsync(
        string type,
        IReadOnlyList<string>? keys = null,
        CancellationToken ct = default)
    {
        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);
        var pg = IsPostgres(conn);

        var sb = new StringBuilder("SELECT timestamp, type, \"key\", value FROM pulse_values WHERE type = @type");
        await using var cmd = conn.CreateCommand();
        AddParam(cmd, "@type", type);

        if (keys is { Count: > 0 })
        {
            sb.Append(" AND key_hash IN (");
            for (var i = 0; i < keys.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append($"@k{i}");
                AddParam(cmd, $"@k{i}", pg ? (object)ComputeKeyHashGuid(keys[i]) : ComputeKeyHash(keys[i]));
            }
            sb.Append(')');
        }

        cmd.CommandText = sb.ToString();
        var result = new Dictionary<string, PulseStoredValue>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new PulseStoredValue(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3));
            result[row.Key] = row;
        }
        return result;
    }

    private static (long TailStart, long TailEnd, long OldestBucket) ComputeWindow(long now, PulsePeriod period)
    {
        var windowSeconds = (long)period.Window.TotalSeconds;
        var bucketSeconds = period.BucketSeconds;
        var windowStart = now - windowSeconds + 1;
        var currentBucket = (now / bucketSeconds) * bucketSeconds;
        var oldestBucket = currentBucket - windowSeconds + bucketSeconds;
        return (windowStart, oldestBucket - 1, oldestBucket);
    }

    private static (double Val, long Count) MergeAggregate(string agg, (double Val, long Count) cur, double val, long cnt) => agg switch
    {
        "count" or "sum" => (cur.Val + val, cur.Count + cnt),
        "min" => (Math.Min(cur.Val, val), cur.Count + cnt),
        "max" => (Math.Max(cur.Val, val), cur.Count + cnt),
        "avg" => ((cur.Val * cur.Count + val * cnt) / Math.Max(1, cur.Count + cnt), cur.Count + cnt),
        _ => cur,
    };

    public async Task<IReadOnlyDictionary<string, Dictionary<string, SortedDictionary<long, double?>>>> GraphAsync(
        IReadOnlyList<string> types,
        string aggregate,
        PulsePeriod period,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, Dictionary<string, SortedDictionary<long, double?>>>(StringComparer.Ordinal);
        if (types.Count == 0)
            return result;

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var (_, _, firstBucket) = ComputeWindow(now, period);

        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);

        var placeholders = string.Join(", ", types.Select((_, idx) => $"@t{idx}"));
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT "key", type, bucket, value
            FROM pulse_aggregates
            WHERE period = @period AND aggregate = @agg AND bucket >= @firstBucket AND type IN ({placeholders})
            ORDER BY bucket ASC
            """;
        AddParam(cmd, "@period", period.BucketSeconds);
        AddParam(cmd, "@agg", aggregate);
        AddParam(cmd, "@firstBucket", firstBucket);
        for (var i = 0; i < types.Count; i++)
            AddParam(cmd, $"@t{i}", types[i]);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            var type = reader.GetString(1);
            var bucket = reader.GetInt64(2);
            var val = Convert.ToDouble(reader.GetValue(3));

            if (!result.TryGetValue(key, out var byType))
            {
                byType = new Dictionary<string, SortedDictionary<long, double?>>(StringComparer.Ordinal);
                foreach (var requestedType in types)
                {
                    var padded = new SortedDictionary<long, double?>();
                    for (var i = 0; i < 60; i++)
                        padded[firstBucket + i * period.BucketSeconds] = null;
                    byType[requestedType] = padded;
                }
                result[key] = byType;
            }

            if (byType.TryGetValue(type, out var series))
                series[bucket] = val;
        }

        return result;
    }

    public async Task<IReadOnlyList<PulseAggregateRow>> AggregateAsync(
        string type,
        IReadOnlyList<string> aggregates,
        PulsePeriod period,
        string? orderBy = null,
        string direction = "desc",
        int limit = 101,
        CancellationToken ct = default)
    {
        if (aggregates.Count == 0)
            return [];

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var (tailStart, tailEnd, oldestBucket) = ComputeWindow(now, period);

        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);

        var map = new Dictionary<string, Dictionary<string, (double Val, long Count)>>(StringComparer.Ordinal);

        // 1. Exact tail from pulse_entries [tailStart, tailEnd] so no data outside the window bleeds in.
        if (tailStart <= tailEnd)
        {
            await using var tailCmd = conn.CreateCommand();
            tailCmd.CommandText = """
                SELECT "key", COUNT(*), MIN(value), MAX(value), SUM(value)
                FROM pulse_entries
                WHERE type = @type AND timestamp >= @tailStart AND timestamp <= @tailEnd
                GROUP BY "key"
                """;
            AddParam(tailCmd, "@type", type);
            AddParam(tailCmd, "@tailStart", tailStart);
            AddParam(tailCmd, "@tailEnd", tailEnd);

            await using var tailReader = await tailCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await tailReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = tailReader.GetString(0);
                var cnt = tailReader.GetInt64(1);
                var hasVal = !tailReader.IsDBNull(2);
                var minVal = hasVal ? Convert.ToDouble(tailReader.GetValue(2)) : 0d;
                var maxVal = hasVal ? Convert.ToDouble(tailReader.GetValue(3)) : 0d;
                var sumVal = hasVal ? Convert.ToDouble(tailReader.GetValue(4)) : 0d;

                if (!map.TryGetValue(key, out var aggs))
                {
                    aggs = new Dictionary<string, (double, long)>(StringComparer.Ordinal);
                    map[key] = aggs;
                }

                foreach (var agg in aggregates)
                {
                    var sample = agg switch
                    {
                        "count" => ((double)cnt, cnt),
                        "min" => (minVal, cnt),
                        "max" => (maxVal, cnt),
                        "sum" => (sumVal, cnt),
                        "avg" => (cnt > 0 ? sumVal / cnt : 0d, cnt),
                        _ => (0d, cnt),
                    };
                    aggs[agg] = aggs.TryGetValue(agg, out var cur)
                        ? MergeAggregate(agg, cur, sample.Item1, sample.cnt)
                        : sample;
                }
            }
        }

        // 2. Full buckets from pulse_aggregates [oldestBucket, currentBucket].
        var aggPlaceholders = string.Join(", ", aggregates.Select((_, idx) => $"@a{idx}"));
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT "key", aggregate, value, count
            FROM pulse_aggregates
            WHERE period = @period AND type = @type AND bucket >= @oldestBucket AND aggregate IN ({aggPlaceholders})
            """;
        AddParam(cmd, "@period", period.BucketSeconds);
        AddParam(cmd, "@type", type);
        AddParam(cmd, "@oldestBucket", oldestBucket);
        for (var i = 0; i < aggregates.Count; i++)
            AddParam(cmd, $"@a{i}", aggregates[i]);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            var agg = reader.GetString(1);
            var val = Convert.ToDouble(reader.GetValue(2));
            var cnt = reader.IsDBNull(3) ? 1L : reader.GetInt64(3);

            if (!map.TryGetValue(key, out var aggs))
            {
                aggs = new Dictionary<string, (double, long)>(StringComparer.Ordinal);
                map[key] = aggs;
            }
            aggs[agg] = aggs.TryGetValue(agg, out var cur)
                ? MergeAggregate(agg, cur, val, cnt)
                : (val, cnt);
        }

        var sortKey = orderBy ?? aggregates[0];
        var asc = string.Equals(direction, "asc", StringComparison.OrdinalIgnoreCase);

        var rows = map.Select(kv => new PulseAggregateRow(
            kv.Key,
            kv.Value.ToDictionary(a => a.Key, a => Math.Round(a.Value.Val, 2), StringComparer.Ordinal)));

        var ordered = asc
            ? rows.OrderBy(r => r.Aggregates.GetValueOrDefault(sortKey))
            : rows.OrderByDescending(r => r.Aggregates.GetValueOrDefault(sortKey));

        return ordered.Take(Math.Max(1, limit)).ToList();
    }

    public async Task<IReadOnlyList<PulseAggregateRow>> AggregateTypesAsync(
        IReadOnlyList<string> types,
        string aggregate,
        PulsePeriod period,
        string? orderBy = null,
        string direction = "desc",
        int limit = 101,
        CancellationToken ct = default)
    {
        if (types.Count == 0)
            return [];

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var (tailStart, tailEnd, oldestBucket) = ComputeWindow(now, period);

        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);

        var map = new Dictionary<string, Dictionary<string, (double Val, long Count)>>(StringComparer.Ordinal);
        var placeholders = string.Join(", ", types.Select((_, idx) => $"@t{idx}"));

        // 1. Exact tail from pulse_entries [tailStart, tailEnd].
        if (tailStart <= tailEnd)
        {
            await using var tailCmd = conn.CreateCommand();
            tailCmd.CommandText = $"""
                SELECT "key", type, COUNT(*), MIN(value), MAX(value), SUM(value)
                FROM pulse_entries
                WHERE type IN ({placeholders}) AND timestamp >= @tailStart AND timestamp <= @tailEnd
                GROUP BY "key", type
                """;
            AddParam(tailCmd, "@tailStart", tailStart);
            AddParam(tailCmd, "@tailEnd", tailEnd);
            for (var i = 0; i < types.Count; i++)
                AddParam(tailCmd, $"@t{i}", types[i]);

            await using var tailReader = await tailCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await tailReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = tailReader.GetString(0);
                var type = tailReader.GetString(1);
                var cnt = tailReader.GetInt64(2);
                var hasVal = !tailReader.IsDBNull(3);
                var minVal = hasVal ? Convert.ToDouble(tailReader.GetValue(3)) : 0d;
                var maxVal = hasVal ? Convert.ToDouble(tailReader.GetValue(4)) : 0d;
                var sumVal = hasVal ? Convert.ToDouble(tailReader.GetValue(5)) : 0d;

                if (!map.TryGetValue(key, out var byType))
                {
                    byType = new Dictionary<string, (double, long)>(StringComparer.Ordinal);
                    map[key] = byType;
                }

                var sample = aggregate switch
                {
                    "count" => ((double)cnt, cnt),
                    "min" => (minVal, cnt),
                    "max" => (maxVal, cnt),
                    "sum" => (sumVal, cnt),
                    "avg" => (cnt > 0 ? sumVal / cnt : 0d, cnt),
                    _ => (0d, cnt),
                };
                byType[type] = byType.TryGetValue(type, out var cur)
                    ? MergeAggregate(aggregate, cur, sample.Item1, sample.cnt)
                    : sample;
            }
        }

        // 2. Full buckets from pulse_aggregates [oldestBucket, currentBucket].
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT "key", type, value, count
            FROM pulse_aggregates
            WHERE period = @period AND aggregate = @agg AND bucket >= @oldestBucket AND type IN ({placeholders})
            """;
        AddParam(cmd, "@period", period.BucketSeconds);
        AddParam(cmd, "@agg", aggregate);
        AddParam(cmd, "@oldestBucket", oldestBucket);
        for (var i = 0; i < types.Count; i++)
            AddParam(cmd, $"@t{i}", types[i]);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            var type = reader.GetString(1);
            var val = Convert.ToDouble(reader.GetValue(2));
            var cnt = reader.IsDBNull(3) ? 1L : reader.GetInt64(3);

            if (!map.TryGetValue(key, out var byType))
            {
                byType = new Dictionary<string, (double, long)>(StringComparer.Ordinal);
                map[key] = byType;
            }
            byType[type] = byType.TryGetValue(type, out var cur)
                ? MergeAggregate(aggregate, cur, val, cnt)
                : (val, cnt);
        }

        var sortKey = orderBy ?? types[0];
        var asc = string.Equals(direction, "asc", StringComparison.OrdinalIgnoreCase);

        var rows = map.Select(kv => new PulseAggregateRow(
            kv.Key,
            kv.Value.ToDictionary(a => a.Key, a => Math.Round(a.Value.Val, 2), StringComparer.Ordinal)));

        var ordered = asc
            ? rows.OrderBy(r => r.Aggregates.GetValueOrDefault(sortKey))
            : rows.OrderByDescending(r => r.Aggregates.GetValueOrDefault(sortKey));

        return ordered.Take(Math.Max(1, limit)).ToList();
    }

    public async Task<IReadOnlyDictionary<string, double>> AggregateTotalAsync(
        IReadOnlyList<string> types,
        string aggregate,
        PulsePeriod period,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (types.Count == 0)
            return result;

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var (tailStart, tailEnd, oldestBucket) = ComputeWindow(now, period);

        await EnsureSchemaIfNeededAsync(ct).ConfigureAwait(false);
        await using var conn = _connectionFactory();
        await OpenIfNeededAsync(conn, ct).ConfigureAwait(false);

        var acc = new Dictionary<string, (double Val, long Count)>(StringComparer.Ordinal);
        var placeholders = string.Join(", ", types.Select((_, idx) => $"@t{idx}"));

        // 1. Exact tail from pulse_entries [tailStart, tailEnd].
        if (tailStart <= tailEnd)
        {
            await using var tailCmd = conn.CreateCommand();
            tailCmd.CommandText = $"""
                SELECT type, COUNT(*), MIN(value), MAX(value), SUM(value)
                FROM pulse_entries
                WHERE type IN ({placeholders}) AND timestamp >= @tailStart AND timestamp <= @tailEnd
                GROUP BY type
                """;
            AddParam(tailCmd, "@tailStart", tailStart);
            AddParam(tailCmd, "@tailEnd", tailEnd);
            for (var i = 0; i < types.Count; i++)
                AddParam(tailCmd, $"@t{i}", types[i]);

            await using var tailReader = await tailCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await tailReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var t = tailReader.GetString(0);
                var cnt = tailReader.GetInt64(1);
                var hasVal = !tailReader.IsDBNull(2);
                var minVal = hasVal ? Convert.ToDouble(tailReader.GetValue(2)) : 0d;
                var maxVal = hasVal ? Convert.ToDouble(tailReader.GetValue(3)) : 0d;
                var sumVal = hasVal ? Convert.ToDouble(tailReader.GetValue(4)) : 0d;

                var sample = aggregate switch
                {
                    "count" => ((double)cnt, cnt),
                    "min" => (minVal, cnt),
                    "max" => (maxVal, cnt),
                    "sum" => (sumVal, cnt),
                    "avg" => (cnt > 0 ? sumVal / cnt : 0d, cnt),
                    _ => (0d, cnt),
                };
                acc[t] = acc.TryGetValue(t, out var cur)
                    ? MergeAggregate(aggregate, cur, sample.Item1, sample.cnt)
                    : sample;
            }
        }

        // 2. Full buckets from pulse_aggregates [oldestBucket, currentBucket] with weighted average.
        var selectExpr = aggregate switch
        {
            "min" => "MIN(value), SUM(COALESCE(count, 1))",
            "max" => "MAX(value), SUM(COALESCE(count, 1))",
            "avg" => "SUM(value * COALESCE(count, 1)) / NULLIF(SUM(COALESCE(count, 1)), 0), SUM(COALESCE(count, 1))",
            _ => "SUM(value), SUM(COALESCE(count, 1))",
        };

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT type, {selectExpr}
            FROM pulse_aggregates
            WHERE period = @period AND aggregate = @agg AND bucket >= @oldestBucket AND type IN ({placeholders})
            GROUP BY type
            """;
        AddParam(cmd, "@period", period.BucketSeconds);
        AddParam(cmd, "@agg", aggregate);
        AddParam(cmd, "@oldestBucket", oldestBucket);
        for (var i = 0; i < types.Count; i++)
            AddParam(cmd, $"@t{i}", types[i]);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var t = reader.GetString(0);
            var v = reader.IsDBNull(1) ? 0d : Convert.ToDouble(reader.GetValue(1));
            var c = reader.IsDBNull(2) ? 1L : reader.GetInt64(2);
            acc[t] = acc.TryGetValue(t, out var cur)
                ? MergeAggregate(aggregate, cur, v, c)
                : (v, c);
        }

        foreach (var (t, entry) in acc)
            result[t] = Math.Round(entry.Val, 2);

        return result;
    }

    private static async Task UpsertValueAsync(DbConnection conn, DbTransaction tx, bool pg, PulseValue val, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (pg)
        {
            cmd.CommandText = """
                INSERT INTO pulse_values (timestamp, type, "key", value)
                VALUES (@ts, @type, @key, @val)
                ON CONFLICT (type, key_hash) DO UPDATE
                SET timestamp = EXCLUDED.timestamp, value = EXCLUDED.value
                """;
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO pulse_values (timestamp, type, "key", key_hash, value)
                VALUES (@ts, @type, @key, @hash, @val)
                ON CONFLICT (type, key_hash) DO UPDATE
                SET timestamp = excluded.timestamp, value = excluded.value
                """;
            AddParam(cmd, "@hash", ComputeKeyHash(val.Key));
        }

        AddParam(cmd, "@ts", val.Timestamp);
        AddParam(cmd, "@type", val.Type);
        AddParam(cmd, "@key", val.Key);
        AddParam(cmd, "@val", val.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task InsertEntryAsync(DbConnection conn, DbTransaction tx, bool pg, PulseEntry entry, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (pg)
        {
            cmd.CommandText = """
                INSERT INTO pulse_entries (timestamp, type, "key", value)
                VALUES (@ts, @type, @key, @val)
                """;
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO pulse_entries (timestamp, type, "key", key_hash, value)
                VALUES (@ts, @type, @key, @hash, @val)
                """;
            AddParam(cmd, "@hash", ComputeKeyHash(entry.Key));
        }

        AddParam(cmd, "@ts", entry.Timestamp);
        AddParam(cmd, "@type", entry.Type);
        AddParam(cmd, "@key", entry.Key);
        AddParam(cmd, "@val", entry.Value.HasValue ? entry.Value.Value : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertAggregateAsync(
        DbConnection conn,
        DbTransaction tx,
        bool pg,
        long bucket,
        int period,
        string type,
        string key,
        string aggregate,
        double value,
        int count,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        string updateExpr = aggregate switch
        {
            "count" or "sum" => pg
                ? "value = pulse_aggregates.value + EXCLUDED.value"
                : "value = pulse_aggregates.value + excluded.value",
            "min" => pg
                ? "value = LEAST(pulse_aggregates.value, EXCLUDED.value)"
                : "value = MIN(pulse_aggregates.value, excluded.value)",
            "max" => pg
                ? "value = GREATEST(pulse_aggregates.value, EXCLUDED.value)"
                : "value = MAX(pulse_aggregates.value, excluded.value)",
            "avg" => pg
                ? "value = ((pulse_aggregates.value * COALESCE(pulse_aggregates.count, 1)) + (EXCLUDED.value * COALESCE(EXCLUDED.count, 1))) / (COALESCE(pulse_aggregates.count, 1) + COALESCE(EXCLUDED.count, 1)), count = COALESCE(pulse_aggregates.count, 1) + COALESCE(EXCLUDED.count, 1)"
                : "value = ((pulse_aggregates.value * COALESCE(pulse_aggregates.count, 1)) + (excluded.value * COALESCE(excluded.count, 1))) / (COALESCE(pulse_aggregates.count, 1) + COALESCE(excluded.count, 1)), count = COALESCE(pulse_aggregates.count, 1) + COALESCE(excluded.count, 1)",
            _ => pg ? "value = EXCLUDED.value" : "value = excluded.value",
        };

        if (pg)
        {
            cmd.CommandText = $"""
                INSERT INTO pulse_aggregates (bucket, period, type, "key", aggregate, value, count)
                VALUES (@bucket, @period, @type, @key, @agg, @val, @cnt)
                ON CONFLICT (bucket, period, type, aggregate, key_hash) DO UPDATE
                SET {updateExpr}
                """;
        }
        else
        {
            cmd.CommandText = $"""
                INSERT INTO pulse_aggregates (bucket, period, type, "key", key_hash, aggregate, value, count)
                VALUES (@bucket, @period, @type, @key, @hash, @agg, @val, @cnt)
                ON CONFLICT (bucket, period, type, aggregate, key_hash) DO UPDATE
                SET {updateExpr}
                """;
            AddParam(cmd, "@hash", ComputeKeyHash(key));
        }

        AddParam(cmd, "@bucket", bucket);
        AddParam(cmd, "@period", period);
        AddParam(cmd, "@type", type);
        AddParam(cmd, "@key", key);
        AddParam(cmd, "@agg", aggregate);
        AddParam(cmd, "@val", Math.Round(value, 2));
        AddParam(cmd, "@cnt", aggregate == "avg" ? count : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task OpenIfNeededAsync(DbConnection conn, CancellationToken ct)
    {
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct).ConfigureAwait(false);
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
