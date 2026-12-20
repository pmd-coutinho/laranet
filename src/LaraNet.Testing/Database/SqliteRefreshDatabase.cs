using System.Data.Common;

namespace LaraNet.Testing.Database;

/// <summary>Options for <see cref="SqliteRefreshDatabase.CreateAsync"/>.</summary>
public sealed class SqliteRefreshDatabaseOptions
{
    /// <summary>The ADO.NET provider factory (<c>SqliteFactory.Instance</c>).</summary>
    public required DbProviderFactory Provider { get; init; }

    /// <summary>Creates the tables in the fresh SQLite database file, given its connection string.</summary>
    public required Func<string, CancellationToken, Task> Migrate { get; init; }

    /// <summary>Optional seeder run after migration and after each refresh.</summary>
    public Func<string, CancellationToken, Task>? Seed { get; init; }

    /// <summary>Tables left untouched during refresh. <c>__EFMigrationsHistory</c> and <c>sqlite_*</c> are always kept.</summary>
    public IReadOnlyCollection<string> KeepTables { get; init; } = [];
}

/// <summary>
/// SQLite counterpart to <see cref="RefreshDatabase"/>: creates an isolated temporary SQLite database file per test
/// class/instance, runs migrations once, empties user tables on <see cref="RefreshAsync"/> (resetting autoincrement
/// sequences in <c>sqlite_sequence</c>), and deletes the database file (and WAL/SHM sidecars) on dispose.
/// Works seamlessly with parallel tests and multiple pooled connections with zero external services.
/// </summary>
public sealed class SqliteRefreshDatabase : IAsyncDisposable
{
    private readonly SqliteRefreshDatabaseOptions _options;
    private readonly string _filePath;
    private bool _dirty;

    private SqliteRefreshDatabase(SqliteRefreshDatabaseOptions options, string filePath, string connectionString)
    {
        _options = options;
        _filePath = filePath;
        ConnectionString = connectionString;
        Assertions = new DatabaseAssertions(options.Provider, connectionString);
    }

    /// <summary>Path to the isolated temporary SQLite database file.</summary>
    public string FilePath => _filePath;

    /// <summary>The SQLite connection string pointing at the isolated file.</summary>
    public string ConnectionString { get; }

    /// <summary>Database assertions bound to this SQLite database.</summary>
    public DatabaseAssertions Assertions { get; }

    /// <summary>Creates a fresh temporary SQLite database, migrates it, and optionally seeds it.</summary>
    public static async Task<SqliteRefreshDatabase> CreateAsync(SqliteRefreshDatabaseOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var filePath = Path.Combine(Path.GetTempPath(), $"laranet_test_{Guid.NewGuid():N}.sqlite");
        var connectionString = $"Data Source={filePath}";
        var db = new SqliteRefreshDatabase(options, filePath, connectionString);
        try
        {
            await options.Migrate(connectionString, ct).ConfigureAwait(false);
            if (options.Seed is { } seed)
                await seed(connectionString, ct).ConfigureAwait(false);
            return db;
        }
        catch
        {
            await db.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Starts a test from the migrated, seeded state: the first call after <see cref="CreateAsync"/> is a no-op;
    /// subsequent calls delete all rows from non-kept tables, reset <c>sqlite_sequence</c>, and re-run the seeder.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!_dirty)
        {
            _dirty = true;
            return;
        }
        await TruncateAsync(ct).ConfigureAwait(false);
        if (_options.Seed is { } seed)
            await seed(ConnectionString, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes all rows from every non-kept table and resets SQLite autoincrement counters.</summary>
    public async Task TruncateAsync(CancellationToken ct = default)
    {
        await using var connection = _options.Provider.CreateConnection()
            ?? throw new InvalidOperationException("The provider cannot create connections.");
        connection.ConnectionString = ConnectionString;
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var tables = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                tables.Add(reader.GetString(0));
        }

        var keep = new HashSet<string>(_options.KeepTables, StringComparer.Ordinal) { "__EFMigrationsHistory" };
        var toClear = tables.Where(t => !keep.Contains(t)).ToList();
        if (toClear.Count == 0)
            return;

        await using (var pragmaOff = connection.CreateCommand())
        {
            pragmaOff.CommandText = "PRAGMA foreign_keys = OFF;";
            await pragmaOff.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        try
        {
            foreach (var table in toClear)
            {
                await using var delete = connection.CreateCommand();
                delete.CommandText = $"DELETE FROM {RefreshDatabase.Quote(table)};";
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Reset autoincrement sequence rows for cleared tables if sqlite_sequence exists.
            await using var hasSeq = connection.CreateCommand();
            hasSeq.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_sequence' LIMIT 1";
            if (await hasSeq.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
            {
                foreach (var table in toClear)
                {
                    await using var reset = connection.CreateCommand();
                    reset.CommandText = "DELETE FROM sqlite_sequence WHERE name = @name";
                    var p = reset.CreateParameter();
                    p.ParameterName = "name";
                    p.Value = table;
                    reset.Parameters.Add(p);
                    await reset.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await using var pragmaOn = connection.CreateCommand();
            pragmaOn.CommandText = "PRAGMA foreign_keys = ON;";
            await pragmaOn.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public Task AssertDatabaseHas(string table, params (string Column, object? Value)[] values) => Assertions.AssertDatabaseHas(table, values);
    public Task AssertDatabaseMissing(string table, params (string Column, object? Value)[] values) => Assertions.AssertDatabaseMissing(table, values);
    public Task AssertDatabaseCount(string table, long count) => Assertions.AssertDatabaseCount(table, count);
    public Task AssertDatabaseEmpty(string table) => Assertions.AssertDatabaseEmpty(table);

    public ValueTask DisposeAsync()
    {
        TryDelete(_filePath);
        TryDelete(_filePath + "-wal");
        TryDelete(_filePath + "-shm");
        TryDelete(_filePath + "-journal");
        return ValueTask.CompletedTask;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
