using System.Data.Common;
using System.Text;

namespace LaraNet.Testing.Database;

/// <summary>Options for <see cref="RefreshDatabase.CreateAsync"/>.</summary>
public sealed class RefreshDatabaseOptions
{
    /// <summary>The connection string of the database to create the schema in. Its search path is replaced.</summary>
    public required string ConnectionString { get; init; }

    /// <summary>The ADO.NET provider, <c>NpgsqlFactory.Instance</c> for PostgreSQL.</summary>
    public required DbProviderFactory Provider { get; init; }

    /// <summary>Creates the tables in the fresh schema, given its connection string: the application's migrations (Laravel's <c>migrate</c>).</summary>
    public required Func<string, CancellationToken, Task> Migrate { get; init; }

    /// <summary>
    /// Fills the tables after the migration and after each refresh (Laravel's <c>$seed = true</c>), given the schema's
    /// connection string. Null to start every test with empty tables.
    /// </summary>
    public Func<string, CancellationToken, Task>? Seed { get; init; }

    /// <summary>Tables a refresh leaves alone. The EF Core migrations history is always kept.</summary>
    public IReadOnlyCollection<string> KeepTables { get; init; } = [];

    /// <summary>The prefix of the schema's name, followed by a random suffix.</summary>
    public string SchemaPrefix { get; init; } = "laranet_test_";

    /// <summary>
    /// Drops schemas with <see cref="SchemaPrefix"/> that no live <see cref="RefreshDatabase"/> holds, left behind by a
    /// test run that was killed before it could drop its own. Default true.
    /// </summary>
    public bool DropOrphanedSchemas { get; init; } = true;

    /// <summary>
    /// How long a schema whose lock is free must have gone without a heartbeat before the sweep drops it. Each
    /// <see cref="RefreshDatabase.RefreshAsync"/> renews the heartbeat, so a live schema that lost its lock (its lock
    /// connection dropped) is still safe while its tests run. Default one hour.
    /// </summary>
    public TimeSpan OrphanAfter { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Laravel's <c>RefreshDatabase</c> for PostgreSQL, built for tests that run in parallel: each instance creates its
/// own schema, runs the migrations in it once, and drops it on dispose. Create one per test class (an xunit class
/// fixture, an NUnit <c>[OneTimeSetUp]</c>), point the application at <see cref="ConnectionString"/>, and call
/// <see cref="RefreshAsync"/> before each test: it empties every table (Laravel's <c>DatabaseTruncation</c>) and seeds
/// again, so each test starts from the same data.
/// </summary>
/// <remarks>
/// <para>Each instance holds a PostgreSQL session advisory lock named after its schema for as long as it lives, on a
/// connection of its own. A run that is killed (a crash, <c>kill -9</c>, a hang timeout) releases the lock when
/// PostgreSQL closes its connection, and the next <see cref="CreateAsync"/> with the same prefix drops every schema
/// it created whose lock it can take and whose heartbeat is older than <see cref="RefreshDatabaseOptions.OrphanAfter"/>:
/// the orphans, never a schema a running test holds. A comment on the schema marks it as created here and carries the
/// heartbeat, so schemas that other code creates with the same prefix, without a lock, are left alone. If the lock
/// connection drops (a PostgreSQL restart, a network cut, an <c>idle_session_timeout</c>), the heartbeat still protects
/// the schema, and the next <see cref="RefreshAsync"/> reconnects and takes the lock again.</para>
/// <para>Laravel wraps each test in a transaction because a PHP test shares one PDO connection with the application. A
/// LaraNet application opens its own pooled connections and its own transactions (for example
/// <c>BeginTransactionAsync</c> in a publish action), which a test transaction would not contain, so the schema is
/// emptied instead. That costs one <c>TRUNCATE</c> per test and works whatever the application does with connections.
/// A rollback also undoes sequence increments, so a refresh restarts every sequence of the schema too, identity columns
/// and standalone sequences alike.</para>
/// </remarks>
public sealed class RefreshDatabase : IAsyncDisposable
{
    private readonly RefreshDatabaseOptions _options;
    private readonly string _adminConnectionString;
    private DbConnection _lock;
    private bool _dirty;

    private RefreshDatabase(RefreshDatabaseOptions options, string schema, string connectionString, string adminConnectionString, DbConnection @lock)
    {
        _lock = @lock;
        _options = options;
        Schema = schema;
        ConnectionString = connectionString;
        _adminConnectionString = adminConnectionString;
        Assertions = new DatabaseAssertions(options.Provider, connectionString);
    }

    /// <summary>The schema's name.</summary>
    public string Schema { get; }

    /// <summary>The connection string to give the application: the database, with only this schema on its search path.</summary>
    public string ConnectionString { get; }

    /// <summary>The database assertions on this schema.</summary>
    public DatabaseAssertions Assertions { get; }

    /// <summary>Creates the schema, migrates it, and seeds it when a seed is set.</summary>
    public static async Task<RefreshDatabase> CreateAsync(RefreshDatabaseOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var schema = options.SchemaPrefix + Guid.NewGuid().ToString("N");
        var builder = options.Provider.CreateConnectionStringBuilder() ?? new DbConnectionStringBuilder();
        builder.ConnectionString = options.ConnectionString;
        builder["Search Path"] = schema;
        var connectionString = builder.ConnectionString;
        // The admin connection creates, empties and drops the schema without keeping a pool per schema.
        builder["Pooling"] = false;
        var admin = builder.ConnectionString;

        // The lock first, then the schema: a sweeper that sees the schema can never take its lock.
        var @lock = options.Provider.CreateConnection()!;
        @lock.ConnectionString = admin;
        try
        {
            await @lock.OpenAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await @lock.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var database = new RefreshDatabase(options, schema, connectionString, admin, @lock);
        try
        {
            await database.LockAsync(schema, wait: true, ct).ConfigureAwait(false);
            if (options.DropOrphanedSchemas)
                await database.DropOrphansAsync(ct).ConfigureAwait(false);
            await database.ExecuteAsync($"CREATE SCHEMA {Quote(schema)}", ct).ConfigureAwait(false);
            // The mark lets the sweep tell this class's schemas from other code's schemas with the same prefix.
            await database.TouchAsync(ct).ConfigureAwait(false);
            await options.Migrate(connectionString, ct).ConfigureAwait(false);
            if (options.Seed is { } seed)
                await seed(connectionString, ct).ConfigureAwait(false);
        }
        catch
        {
            await database.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return database;
    }

    /// <summary>
    /// The start of the comment on every schema a <see cref="RefreshDatabase"/> creates; only such schemas are swept. The
    /// comment goes on with <c>;touched=</c> and the database's Unix time of the last heartbeat.
    /// </summary>
    internal const string OwnerMark = "laranet.testing.RefreshDatabase";

    /// <summary>For tests: the connection that holds the schema's advisory lock.</summary>
    internal DbConnection LockConnection => _lock;

    /// <summary>Renews the heartbeat in the schema's comment, with the database's clock.</summary>
    private async Task TouchAsync(CancellationToken ct)
    {
        await using var command = _lock.CreateCommand();
        command.CommandText = "DO $$ BEGIN EXECUTE format('COMMENT ON SCHEMA %I IS %L', " + Literal(Schema) + ", " +
            Literal(OwnerMark + ";touched=") + " || floor(extract(epoch FROM now()))::bigint); END $$";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Renews the heartbeat, first reconnecting and taking the lock again when the lock connection was lost (review N4).
    /// Throws when the schema is gone, which only a sweep after <see cref="RefreshDatabaseOptions.OrphanAfter"/> without a
    /// heartbeat, or another hand, can do.
    /// </summary>
    private async Task KeepAliveAsync(CancellationToken ct)
    {
        try
        {
            if (_lock.State == System.Data.ConnectionState.Open)
            {
                await TouchAsync(ct).ConfigureAwait(false);
                return;
            }
        }
        catch (DbException) when (_lock.State != System.Data.ConnectionState.Open)
        {
            // The session is gone, and with it the lock: reconnect below.
        }
        await _lock.DisposeAsync().ConfigureAwait(false);
        var connection = _options.Provider.CreateConnection()!;
        connection.ConnectionString = _adminConnectionString;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        _lock = connection;
        await LockAsync(Schema, wait: true, ct).ConfigureAwait(false);
        await using (var exists = _lock.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM pg_namespace WHERE nspname = @schema";
            AddParameter(exists, "schema", Schema);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 0)
                throw new InvalidOperationException(
                    $"The test schema [{Schema}] no longer exists: its lock connection was lost, and the schema was dropped while it was down.");
        }
        await TouchAsync(ct).ConfigureAwait(false);
    }

    private static string Literal(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    private async Task<bool> LockAsync(string schema, bool wait, CancellationToken ct)
    {
        await using var command = _lock.CreateCommand();
        command.CommandText = wait
            ? "SELECT pg_advisory_lock(hashtextextended(@key, 0)) IS NOT NULL"
            : "SELECT pg_try_advisory_lock(hashtextextended(@key, 0))";
        AddParameter(command, "key", "laranet.testing.schema:" + schema);
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private async Task UnlockAsync(string schema, CancellationToken ct)
    {
        await using var command = _lock.CreateCommand();
        command.CommandText = "SELECT pg_advisory_unlock(hashtextextended(@key, 0))";
        AddParameter(command, "key", "laranet.testing.schema:" + schema);
        await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops every schema with this prefix that a <see cref="RefreshDatabase"/> created (it carries <see cref="OwnerMark"/>),
    /// whose heartbeat is older than <see cref="RefreshDatabaseOptions.OrphanAfter"/> (or missing), and whose lock no
    /// session holds: the leftovers of killed runs. Schemas that other code creates with the same prefix are never touched.
    /// </summary>
    internal async Task<IReadOnlyList<string>> DropOrphansAsync(CancellationToken ct)
    {
        var candidates = new List<string>();
        await using (var list = _lock.CreateCommand())
        {
            list.CommandText =
                "SELECT nspname FROM (SELECT nspname, obj_description(oid, 'pg_namespace') AS note FROM pg_namespace " +
                "WHERE left(nspname, length(@prefix)) = @prefix AND nspname <> @self) s " +
                "WHERE note = @mark OR (left(note, length(@touched)) = @touched " +
                "AND substr(note, length(@touched) + 1) ~ '^[0-9]+$' " +
                "AND substr(note, length(@touched) + 1)::bigint < floor(extract(epoch FROM now()))::bigint - @age) " +
                "ORDER BY nspname";
            AddParameter(list, "prefix", _options.SchemaPrefix);
            AddParameter(list, "mark", OwnerMark);
            AddParameter(list, "touched", OwnerMark + ";touched=");
            AddParameter(list, "age", (long)_options.OrphanAfter.TotalSeconds);
            AddParameter(list, "self", Schema);
            await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                candidates.Add(reader.GetString(0));
        }
        var dropped = new List<string>();
        foreach (var schema in candidates)
        {
            if (!await LockAsync(schema, wait: false, ct).ConfigureAwait(false))
                continue;
            try
            {
                await using var drop = _lock.CreateCommand();
                drop.CommandText = $"DROP SCHEMA IF EXISTS {Quote(schema)} CASCADE";
                await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                dropped.Add(schema);
            }
            finally
            {
                await UnlockAsync(schema, ct).ConfigureAwait(false);
            }
        }
        return dropped;
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>
    /// Starts a test from the migrated, seeded state: the first call after <see cref="CreateAsync"/> does nothing; each
    /// later one empties every table (restarting identity sequences) and seeds again. Every call also renews the
    /// schema's heartbeat, and takes its lock again if the lock connection was lost.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await KeepAliveAsync(ct).ConfigureAwait(false);
        if (!_dirty)
        {
            _dirty = true;
            return;
        }
        await TruncateAsync(ct).ConfigureAwait(false);
        if (_options.Seed is { } seed)
            await seed(ConnectionString, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Empties every table of the schema except the migrations history and <see cref="RefreshDatabaseOptions.KeepTables"/>,
    /// and restarts every sequence the kept tables do not own: identity and serial columns, and standalone sequences
    /// (which <c>TRUNCATE ... RESTART IDENTITY</c> alone leaves running).
    /// </summary>
    public async Task TruncateAsync(CancellationToken ct = default)
    {
        await using var connection = _options.Provider.CreateConnection()!;
        connection.ConnectionString = _adminConnectionString;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var tables = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT tablename FROM pg_tables WHERE schemaname = @schema ORDER BY tablename";
            var parameter = list.CreateParameter();
            parameter.ParameterName = "schema";
            parameter.Value = Schema;
            list.Parameters.Add(parameter);
            await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                tables.Add(reader.GetString(0));
        }
        var keep = new HashSet<string>(_options.KeepTables, StringComparer.Ordinal) { "__EFMigrationsHistory" };
        var truncate = tables.Where(t => !keep.Contains(t)).Select(t => $"{Quote(Schema)}.{Quote(t)}").ToList();
        if (truncate.Count > 0)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"TRUNCATE TABLE {string.Join(", ", truncate)} RESTART IDENTITY CASCADE";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Sequences, with the table that owns each (an identity or serial column, or OWNED BY), if any.
        var restart = new List<string>();
        await using (var sequences = connection.CreateCommand())
        {
            sequences.CommandText = """
                SELECT c.relname,
                       (SELECT t.relname FROM pg_depend d JOIN pg_class t ON t.oid = d.refobjid
                        WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid
                          AND d.refclassid = 'pg_class'::regclass AND d.deptype IN ('a', 'i') LIMIT 1)
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relkind = 'S' AND n.nspname = @schema
                ORDER BY c.relname
                """;
            AddParameter(sequences, "schema", Schema);
            await using var reader = await sequences.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var owner = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (owner is null || !keep.Contains(owner))
                    restart.Add($"ALTER SEQUENCE {Quote(Schema)}.{Quote(reader.GetString(0))} RESTART");
            }
        }
        if (restart.Count > 0)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = string.Join(";\n", restart);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- assertions (Laravel's InteractsWithDatabase)

    /// <inheritdoc cref="DatabaseAssertions.AssertDatabaseHas"/>
    public Task AssertDatabaseHas(string table, params (string Column, object? Value)[] values) => Assertions.AssertDatabaseHas(table, values);

    /// <inheritdoc cref="DatabaseAssertions.AssertDatabaseMissing"/>
    public Task AssertDatabaseMissing(string table, params (string Column, object? Value)[] values) => Assertions.AssertDatabaseMissing(table, values);

    /// <inheritdoc cref="DatabaseAssertions.AssertDatabaseCount"/>
    public Task AssertDatabaseCount(string table, long count) => Assertions.AssertDatabaseCount(table, count);

    /// <inheritdoc cref="DatabaseAssertions.AssertDatabaseEmpty"/>
    public Task AssertDatabaseEmpty(string table) => Assertions.AssertDatabaseEmpty(table);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await ExecuteAsync($"DROP SCHEMA IF EXISTS {Quote(Schema)} CASCADE", CancellationToken.None).ConfigureAwait(false);
        }
        catch (DbException)
        {
            // The database is gone or unreachable: the next CreateAsync drops the schema once the lock is released.
        }
        finally
        {
            // Closing the session releases the schema's advisory lock.
            await _lock.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = _options.Provider.CreateConnection()!;
        connection.ConnectionString = _adminConnectionString;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static string Quote(string identifier)
    {
        var builder = new StringBuilder(identifier.Length + 2).Append('"');
        foreach (var c in identifier)
            builder.Append(c == '"' ? "\"\"" : c.ToString());
        return builder.Append('"').ToString();
    }
}
