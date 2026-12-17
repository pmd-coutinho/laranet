using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Cache;

/// <summary>
/// Laravel's <c>database</c> store on a <see cref="DbDataSource"/>, with plain SQL in PostgreSQL's dialect (one
/// statement per operation, no EF Core, so a cache write never flushes a request's tracked entities). The tables are
/// Laravel's: <c>cache (key, value, expiration)</c> and <c>cache_locks (key, owner, expiration)</c>, expirations in
/// Unix seconds; see <see cref="CreateTablesSqlFormat"/>. Keys get the store's prefix. No tags, as in Laravel.
/// Unlike Laravel, expired rows that nobody reads again are pruned: by a lottery on writes (<see cref="PruneLottery"/>,
/// one batch) and by <see cref="PruneExpiredAsync"/>, which a scheduled job can call.
/// </summary>
public sealed class DatabaseStore : ICacheStoreWithAdd, ILockProvider, ICounterStore
{
    /// <summary>The DDL for both tables. <c>{0}</c> is the cache table, <c>{1}</c> the lock table.</summary>
    public const string CreateTablesSqlFormat = """
        CREATE TABLE IF NOT EXISTS {0} (
            key text PRIMARY KEY,
            value text NOT NULL,
            expiration bigint NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_{0}_expiration ON {0} (expiration);
        CREATE TABLE IF NOT EXISTS {1} (
            key text PRIMARY KEY,
            owner text NOT NULL,
            expiration bigint NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_{1}_expiration ON {1} (expiration);
        """;

    /// <summary>Laravel's <c>forever</c> on the database store: ten years.</summary>
    public const int ForeverSeconds = 315360000;

    private readonly DbDataSource _dataSource;
    private readonly TimeProvider _time;
    private readonly string _select;
    private readonly string _selectOne;
    private readonly string _putOne;
    private readonly string _deleteExpired;
    private readonly string _add;
    private readonly string _increment;
    private readonly string _incrementOrCreate;
    private readonly string _forget;
    private readonly string _flush;
    private readonly string _prune;
    private readonly ILogger? _logger;

    /// <param name="dataSource">The application's data source, for example its <c>NpgsqlDataSource</c>.</param>
    /// <param name="table">The cache table (Laravel's <c>table</c>, default <c>cache</c>).</param>
    /// <param name="prefix">Prepended to every key and lock name.</param>
    /// <param name="lockTable">The lock table (Laravel's <c>lock_table</c>, default <c>cache_locks</c>).</param>
    /// <param name="lockLottery">Prune expired locks on this many acquisitions in that many (Laravel's <c>lock_lottery</c>, 2 in 100).</param>
    /// <param name="defaultLockTimeoutSeconds">How long a lock without a duration is held (Laravel's <c>lock_timeout</c>, a day).</param>
    /// <param name="time">The clock for expirations.</param>
    /// <param name="lockDataSource">The lock connection (Laravel's <c>lock_connection</c>), or <paramref name="dataSource"/>.</param>
    /// <param name="pruneLottery">Prune one batch of expired rows on this many writes in that many (1 in 1,000; 0 turns it off).</param>
    /// <param name="logger">Where a failed lottery prune is logged; the write it followed still succeeds.</param>
    public DatabaseStore(
        DbDataSource dataSource,
        string table = "cache",
        string prefix = "",
        string lockTable = "cache_locks",
        (int Chances, int OutOf)? lockLottery = null,
        int defaultLockTimeoutSeconds = 86400,
        TimeProvider? time = null,
        DbDataSource? lockDataSource = null,
        (int Chances, int OutOf)? pruneLottery = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ValidateTable(table, nameof(table));
        ValidateTable(lockTable, nameof(lockTable));
        _dataSource = dataSource;
        LockDataSource = lockDataSource ?? dataSource;
        _time = time ?? TimeProvider.System;
        Table = table;
        LockTable = lockTable;
        Prefix = prefix ?? string.Empty;
        LockLottery = lockLottery ?? (2, 100);
        DefaultLockTimeoutSeconds = defaultLockTimeoutSeconds;
        PruneLottery = pruneLottery ?? (1, 1000);
        _logger = logger;
        if (PruneLottery.OutOf <= 0)
            throw new ArgumentOutOfRangeException(nameof(pruneLottery), "The lottery needs at least one ticket.");

        // Key lists are bound as one parameter per key (key IN (@k0, @k1, ...)), not as an array, so the store works on any
        // ADO.NET provider and on Npgsql's slim, AOT-friendly data source, which has no array support unless enabled.
        _select = $"SELECT key, value, expiration FROM {table} WHERE key IN ";
        _deleteExpired = $"DELETE FROM {table} WHERE expiration <= @now AND key IN ";
        // One statement: insert, or replace a row that has expired (Laravel reads, then inserts or ignores).
        _add = $"""
            INSERT INTO {table} (key, value, expiration) VALUES (@key, @value, @expiration)
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, expiration = EXCLUDED.expiration
            WHERE {table}.expiration <= @now
            """;
        // One statement, row-locked: Laravel's SELECT ... FOR UPDATE then UPDATE. A JSON integer or a string holding one.
        _increment = $"""
            UPDATE {table} SET value = (CAST(btrim(value, '"') AS bigint) + @amount)::text
            WHERE key = @key AND expiration > @now AND value ~ '^"?-?[0-9]{"{1,18}"}"?$'
            RETURNING value
            """;
        _forget = $"DELETE FROM {table} WHERE key IN ";
        // One statement for the rate limiter: create the counter with its expiry, or add to the live one and keep its
        // expiry. An expired row starts again; a live non-integer value counts as 0, like PHP's (int); a count that was 0
        // gets the new expiry (Laravel's repair put).
        _incrementOrCreate = $"""
            INSERT INTO {table} AS entry (key, value, expiration) VALUES (@key, CAST(@amount AS text), @expiration)
            ON CONFLICT (key) DO UPDATE SET
                value = CASE
                    WHEN entry.expiration <= @now THEN EXCLUDED.value
                    WHEN entry.value ~ '^"?-?[0-9]{"{1,18}"}"?$' THEN (CAST(btrim(entry.value, '"') AS bigint) + @amount)::text
                    ELSE EXCLUDED.value END,
                expiration = CASE
                    WHEN entry.expiration <= @now THEN EXCLUDED.expiration
                    WHEN (CASE WHEN entry.value ~ '^"?-?[0-9]{"{1,18}"}"?$' THEN CAST(btrim(entry.value, '"') AS bigint) ELSE 0 END) = 0 THEN EXCLUDED.expiration
                    ELSE entry.expiration END
            RETURNING value
            """;
        _flush = $"DELETE FROM {table}";
        _prune = $"DELETE FROM {table} WHERE key IN (SELECT key FROM {table} WHERE expiration <= @now LIMIT @limit)";
        // The one-key statements are the many-key ones for one key, built once: a get or put builds no SQL text.
        _selectOne = _select + "(@k0)";
        _putOne = $"INSERT INTO {table} (key, value, expiration) VALUES (@k0, @v0, @expiration){UpsertTail}";
    }

    private const string UpsertTail = " ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, expiration = EXCLUDED.expiration";

    public string Table { get; }

    public string LockTable { get; }

    public string Prefix { get; }

    public (int Chances, int OutOf) LockLottery { get; }

    public int DefaultLockTimeoutSeconds { get; }

    /// <summary>A write prunes one batch of expired rows on this many writes in that many.</summary>
    public (int Chances, int OutOf) PruneLottery { get; }

    /// <summary>The most rows one prune statement deletes.</summary>
    public const int PruneBatchSize = 1000;

    /// <summary>
    /// Deletes expired rows in batches of <see cref="PruneBatchSize"/> until none is left, or after one batch when
    /// <paramref name="oneBatch"/> is set. Returns the rows deleted. Laravel's database store has no prune.
    /// </summary>
    public async ValueTask<int> PruneExpiredAsync(bool oneBatch = false, CancellationToken ct = default)
    {
        var total = 0;
        while (true)
        {
            await using var command = _dataSource.CreateCommand(_prune);
            Add(command, "now", CurrentTime);
            Add(command, "limit", PruneBatchSize);
            var deleted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            total += deleted;
            if (oneBatch || deleted < PruneBatchSize)
                return total;
        }
    }

    /// <summary>
    /// The lottery prune after a write. The write has already succeeded, so the prune ignores the caller's token and
    /// never throws: a failure is logged, and the write (or a rate-limiter hit) is not reported as failed or, through
    /// <see cref="FailoverStore"/>, repeated on the next store.
    /// </summary>
    private async ValueTask MaybePruneAsync()
    {
        if (PruneLottery.Chances <= 0 || Random.Shared.Next(PruneLottery.OutOf) >= PruneLottery.Chances)
            return;
        try
        {
            await PruneExpiredAsync(oneBatch: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger?.LogWarning(e, "Pruning expired rows from cache table {Table} failed", Table);
        }
    }

    internal DbDataSource LockDataSource { get; }

    internal TimeProvider Time => _time;

    /// <summary>Creates both tables when they do not exist. Prefer a migration in production.</summary>
    public async Task EnsureTablesAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(string.Format(CultureInfo.InvariantCulture, CreateTablesSqlFormat, Table, LockTable));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var prefixed = Prefix + key;
        var now = CurrentTime;
        byte[]? value = null;
        var expired = false;
        await using (var command = _dataSource.CreateCommand(_selectOne))
        {
            Add(command, "k0", prefixed);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetInt64(2) > now)
                    value = Encoding.UTF8.GetBytes(reader.GetString(1));
                else
                    expired = true;
            }
        }

        if (expired)
            await ForgetExpiredAsync([prefixed], now, ct).ConfigureAwait(false);
        return value;
    }

    public async ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var values = new byte[]?[keys.Count];
        if (keys.Count == 0)
            return values;
        var prefixed = keys.Select(k => Prefix + k).ToArray();
        var now = CurrentTime;
        List<string>? expired = null;
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await using (var command = KeysCommand(_select, prefixed))
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                if (reader.GetInt64(2) > now)
                    found[key] = Encoding.UTF8.GetBytes(reader.GetString(1));
                else
                    (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
            await ForgetExpiredAsync(expired, now, ct).ConfigureAwait(false);
        for (var i = 0; i < values.Length; i++)
            values[i] = found.TryGetValue(prefixed[i], out var value) ? value : null;
        return values;
    }

    public async ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        var expiration = CurrentTime + seconds;
        bool written;
        await using (var command = _dataSource.CreateCommand(_putOne))
        {
            Add(command, "k0", Prefix + key);
            Add(command, "v0", Encoding.UTF8.GetString(value));
            Add(command, "expiration", expiration);
            written = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        await MaybePruneAsync().ConfigureAwait(false);
        return written;
    }

    /// <summary>One upsert for every key (Laravel's <c>upsert</c>).</summary>
    public async ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
    {
        if (values.Count == 0)
            return false;
        var expiration = CurrentTime + seconds;
        // Later duplicates win, as a PHP array keyed by cache key would.
        var rows = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
            rows[Prefix + key] = value;

        var sql = new StringBuilder($"INSERT INTO {Table} (key, value, expiration) VALUES ");
        await using var command = _dataSource.CreateCommand();
        var i = 0;
        foreach (var (key, value) in rows)
        {
            if (i > 0)
                sql.Append(", ");
            sql.Append(CultureInfo.InvariantCulture, $"(@k{i}, @v{i}, @expiration)");
            Add(command, "k" + i.ToString(CultureInfo.InvariantCulture), key);
            Add(command, "v" + i.ToString(CultureInfo.InvariantCulture), Encoding.UTF8.GetString(value));
            i++;
        }
        sql.Append(UpsertTail);
        command.CommandText = sql.ToString();
        Add(command, "expiration", expiration);
        var written = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        await MaybePruneAsync().ConfigureAwait(false);
        return written;
    }

    public async ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        var now = CurrentTime;
        await using var command = _dataSource.CreateCommand(_add);
        Add(command, "key", Prefix + key);
        Add(command, "value", Encoding.UTF8.GetString(value));
        Add(command, "expiration", now + seconds);
        Add(command, "now", now);
        var added = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        await MaybePruneAsync().ConfigureAwait(false);
        return added;
    }

    /// <summary>
    /// The new value, or null (Laravel's <c>false</c>) when the key is missing, expired or not an integer. Laravel's
    /// database store does not create a missing key, unlike the array, file and redis stores.
    /// </summary>
    public async ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(_increment);
        Add(command, "key", Prefix + key);
        Add(command, "amount", value);
        Add(command, "now", CurrentTime);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string result
            ? long.Parse(result, CultureInfo.InvariantCulture)
            : null;
    }

    public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => IncrementAsync(key, -value, ct);

    /// <summary>Adds to a live counter keeping its expiry, or creates it expiring in <paramref name="seconds"/>: one upsert.</summary>
    public async ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
    {
        var now = CurrentTime;
        await using var command = _dataSource.CreateCommand(_incrementOrCreate);
        Add(command, "key", Prefix + key);
        Add(command, "amount", amount);
        Add(command, "expiration", now + Math.Max(1, seconds));
        Add(command, "now", now);
        var result = (string)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        await MaybePruneAsync().ConfigureAwait(false);
        return long.Parse(result, CultureInfo.InvariantCulture);
    }

    /// <summary>The store's <see cref="IncrementAsync"/>: one <c>UPDATE</c> that skips a missing or expired row.</summary>
    public ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default) => IncrementAsync(key, amount, ct);

    public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => PutAsync(key, value, ForeverSeconds, ct);

    /// <summary>Deletes the key and its flexible timestamp. Always true, as in Laravel.</summary>
    public async ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default)
    {
        await using var command = KeysCommand(_forget, [Prefix + key, Prefix + CacheRepository.FlexibleCreatedPrefix + key]);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        await using var command = _dataSource.CreateCommand(_flush);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null) => new DatabaseLock(this, Prefix + name, seconds, owner);

    public AtomicLock RestoreLock(string name, string owner) => Lock(name, 0, owner);

    private async ValueTask ForgetExpiredAsync(List<string> prefixedKeys, long now, CancellationToken ct)
    {
        var keys = new List<string>(prefixedKeys.Count * 2);
        foreach (var key in prefixedKeys)
        {
            keys.Add(key);
            var unprefixed = key.StartsWith(Prefix, StringComparison.Ordinal) ? key[Prefix.Length..] : key;
            keys.Add(Prefix + CacheRepository.FlexibleCreatedPrefix + unprefixed);
        }
        await using var command = KeysCommand(_deleteExpired, keys);
        Add(command, "now", now);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private long CurrentTime => _time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary><paramref name="sql"/> followed by <c>(@k0, @k1, ...)</c>, one parameter per key.</summary>
    private DbCommand KeysCommand(string sql, IReadOnlyList<string> keys)
    {
        var text = new StringBuilder(sql, sql.Length + keys.Count * 6).Append('(');
        for (var i = 0; i < keys.Count; i++)
            text.Append(i == 0 ? "@k" : ", @k").Append(i.ToString(CultureInfo.InvariantCulture));
        var command = _dataSource.CreateCommand(text.Append(')').ToString());
        for (var i = 0; i < keys.Count; i++)
            Add(command, "k" + i.ToString(CultureInfo.InvariantCulture), keys[i]);
        return command;
    }

    internal static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void ValidateTable(string table, string parameter)
    {
        if (string.IsNullOrEmpty(table) || !table.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("The table name may contain only ASCII letters, digits and underscores.", parameter);
    }
}

/// <summary>
/// Laravel's <c>DatabaseLock</c>: a row in the lock table. Acquiring inserts the row, or takes it over when it has
/// expired or already belongs to this owner (so, as in Laravel, an owner can acquire its own database lock again).
/// A lock without a duration is held for the store's default timeout.
/// </summary>
public sealed class DatabaseLock : AtomicLock
{
    private readonly DatabaseStore _store;
    private readonly string _acquire;
    private readonly string _refresh;
    private readonly string _release;
    private readonly string _forceRelease;
    private readonly string _prune;
    private readonly string _owner;

    public DatabaseLock(DatabaseStore store, string name, int seconds, string? owner = null)
        : base(name, seconds, owner, store.Time)
    {
        _store = store;
        var table = store.LockTable;
        _acquire = $"""
            INSERT INTO {table} (key, owner, expiration) VALUES (@key, @owner, @expiration)
            ON CONFLICT (key) DO UPDATE SET owner = EXCLUDED.owner, expiration = EXCLUDED.expiration
            WHERE {table}.owner = EXCLUDED.owner OR {table}.expiration <= @now
            """;
        _refresh = $"UPDATE {table} SET expiration = @expiration WHERE key = @key AND owner = @owner AND expiration > @now";
        _release = $"DELETE FROM {table} WHERE key = @key AND owner = @owner";
        _forceRelease = $"DELETE FROM {table} WHERE key = @key";
        _prune = $"DELETE FROM {table} WHERE expiration <= @now";
        _owner = $"SELECT owner FROM {table} WHERE key = @key";
    }

    public override async ValueTask<bool> AcquireAsync(CancellationToken ct = default)
    {
        var now = Time.GetUtcNow().ToUnixTimeSeconds();
        bool acquired;
        await using (var command = _store.LockDataSource.CreateCommand(_acquire))
        {
            DatabaseStore.Add(command, "key", Name);
            DatabaseStore.Add(command, "owner", Owner);
            DatabaseStore.Add(command, "expiration", ExpiresAt(Seconds, now));
            DatabaseStore.Add(command, "now", now);
            acquired = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }

        var (chances, outOf) = _store.LockLottery;
        if (outOf > 0 && Random.Shared.Next(1, outOf + 1) <= chances)
        {
            await using var prune = _store.LockDataSource.CreateCommand(_prune);
            DatabaseStore.Add(prune, "now", now);
            await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return acquired;
    }

    public override async ValueTask<bool> RefreshAsync(int? seconds = null, CancellationToken ct = default)
    {
        var now = Time.GetUtcNow().ToUnixTimeSeconds();
        await using var command = _store.LockDataSource.CreateCommand(_refresh);
        DatabaseStore.Add(command, "key", Name);
        DatabaseStore.Add(command, "owner", Owner);
        DatabaseStore.Add(command, "expiration", ExpiresAt(seconds ?? Seconds, now));
        DatabaseStore.Add(command, "now", now);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    /// <summary>Deletes the row when this owner holds it. One statement (Laravel reads the owner, then deletes).</summary>
    public override async ValueTask<bool> ReleaseAsync(CancellationToken ct = default)
    {
        await using var command = _store.LockDataSource.CreateCommand(_release);
        DatabaseStore.Add(command, "key", Name);
        DatabaseStore.Add(command, "owner", Owner);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public override async ValueTask ForceReleaseAsync(CancellationToken ct = default)
    {
        await using var command = _store.LockDataSource.CreateCommand(_forceRelease);
        DatabaseStore.Add(command, "key", Name);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    protected override async ValueTask<string?> GetCurrentOwnerAsync(CancellationToken ct)
    {
        await using var command = _store.LockDataSource.CreateCommand(_owner);
        DatabaseStore.Add(command, "key", Name);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private long ExpiresAt(int seconds, long now) => now + (seconds > 0 ? seconds : _store.DefaultLockTimeoutSeconds);
}
