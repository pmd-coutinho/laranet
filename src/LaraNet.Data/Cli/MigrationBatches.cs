using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace LaraNet.Data.Cli;

/// <summary>
/// Laravel's migration repository on top of EF Core's (M23). EF's history table (<c>__EFMigrationsHistory</c>) says
/// which migrations ran; Laravel's batch numbers live in <see cref="TableName"/>, one row per migration. A migration
/// EF applied without LaraNet (<c>dotnet ef database update</c>, <c>Database.Migrate()</c>) has no row: it belongs to
/// the batch of the migration before it, or batch 1.
/// </summary>
public sealed class MigrationBatches(DbContext db)
{
    /// <summary>The table of batch numbers: <c>migration_id</c> (the EF migration id) and <c>batch</c>.</summary>
    public const string TableName = "laranet_migration_batches";

    private ISqlGenerationHelper Sql => db.GetService<ISqlGenerationHelper>();

    /// <summary>Whether the migration repository exists (Laravel's <c>repositoryExists()</c>): EF's history table.</summary>
    // EF Core's IHistoryRepository.ExistsAsync is not used: Npgsql's answers true when a history table exists in
    // another schema of the database. The table is probed through the connection's own search path instead.
    public async Task<bool> ExistsAsync(CancellationToken ct = default)
    {
        var relational = db.GetService<IDbContextOptions>().Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault();
        var table = Sql.DelimitIdentifier(relational?.MigrationsHistoryTableName ?? HistoryRepository.DefaultTableName, relational?.MigrationsHistoryTableSchema);
        return await ProbeAsync($"SELECT 1 FROM {table} WHERE 1 = 0", ct).ConfigureAwait(false);
    }

    /// <summary>Creates EF's history table and the batch table when they do not exist (<c>migrate:install</c>).</summary>
    public async Task CreateAsync(CancellationToken ct = default)
    {
        if (!await ExistsAsync(ct).ConfigureAwait(false))
            await db.Database.ExecuteSqlRawAsync(db.GetService<IHistoryRepository>().GetCreateIfNotExistsScript(), ct).ConfigureAwait(false);
        if (await BatchTableExistsAsync(ct).ConfigureAwait(false))
            return;
        var create = new CreateTableOperation
        {
            Name = TableName,
            Columns =
            {
                new AddColumnOperation { Name = "migration_id", Table = TableName, ClrType = typeof(string), MaxLength = 150, IsNullable = false },
                new AddColumnOperation { Name = "batch", Table = TableName, ClrType = typeof(int), IsNullable = false },
            },
            PrimaryKey = new AddPrimaryKeyOperation { Name = "PK_" + TableName, Table = TableName, Columns = ["migration_id"] },
        };
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate([create]))
            await db.Database.ExecuteSqlRawAsync(command.CommandText, ct).ConfigureAwait(false);
    }

    /// <summary>The migrations that ran, in the order EF applied them, with their batches (<c>getRan()</c>, <c>getMigrationBatches()</c>).</summary>
    public async Task<IReadOnlyList<(string Migration, int Batch)>> RanAsync(CancellationToken ct = default)
    {
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToList();
        var batches = await BatchesAsync(ct).ConfigureAwait(false);
        var ran = new List<(string, int)>(applied.Count);
        var previous = 1;
        foreach (var migration in applied)
        {
            previous = batches.TryGetValue(migration, out var batch) ? batch : previous;
            ran.Add((migration, previous));
        }
        return ran;
    }

    /// <summary>The next batch number (<c>getNextBatchNumber()</c>).</summary>
    public async Task<int> NextBatchAsync(CancellationToken ct = default)
    {
        var ran = await RanAsync(ct).ConfigureAwait(false);
        return ran.Count == 0 ? 1 : ran.Max(static r => r.Batch) + 1;
    }

    /// <summary>Records that <paramref name="migration"/> ran in <paramref name="batch"/> (<c>log()</c>).</summary>
    public async Task LogAsync(string migration, int batch, CancellationToken ct = default)
    {
        await EnsureBatchTableAsync(ct).ConfigureAwait(false);
        await DeleteAsync(migration, ct).ConfigureAwait(false);
        // Identifiers are delimited constants; the values are parameters.
        var insert = $"INSERT INTO {Table} ({Sql.DelimitIdentifier("migration_id")}, {Sql.DelimitIdentifier("batch")}) VALUES ({{0}}, {{1}})";
        await db.Database.ExecuteSqlRawAsync(insert, [migration, batch], ct).ConfigureAwait(false);
    }

    /// <summary>Forgets the batch of <paramref name="migration"/> (<c>delete()</c>).</summary>
    public async Task DeleteAsync(string migration, CancellationToken ct = default)
    {
        if (!await BatchTableExistsAsync(ct).ConfigureAwait(false))
            return;
        var delete = $"DELETE FROM {Table} WHERE {Sql.DelimitIdentifier("migration_id")} = {{0}}";
        await db.Database.ExecuteSqlRawAsync(delete, [migration], ct).ConfigureAwait(false);
    }

    /// <summary>Forgets every batch.</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        var clear = $"DELETE FROM {Table}";
        if (await BatchTableExistsAsync(ct).ConfigureAwait(false))
            await db.Database.ExecuteSqlRawAsync(clear, ct).ConfigureAwait(false);
    }

    private string Table => Sql.DelimitIdentifier(TableName);

    private async Task EnsureBatchTableAsync(CancellationToken ct)
    {
        if (!await BatchTableExistsAsync(ct).ConfigureAwait(false))
            await CreateAsync(ct).ConfigureAwait(false);
    }

    private Task<bool> BatchTableExistsAsync(CancellationToken ct)
        => ProbeAsync($"SELECT {Sql.DelimitIdentifier("batch")} FROM {Table} WHERE 1 = 0", ct);

    // Whether a query on a table runs. The migration commands run outside a transaction, so a failed probe aborts nothing.
    private async Task<bool> ProbeAsync(string sql, CancellationToken ct)
    {
        try
        {
            await QueryAsync(sql, static _ => { }, ct).ConfigureAwait(false);
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    private async Task<Dictionary<string, int>> BatchesAsync(CancellationToken ct)
    {
        var batches = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!await BatchTableExistsAsync(ct).ConfigureAwait(false))
            return batches;
        await QueryAsync(
            $"SELECT {Sql.DelimitIdentifier("migration_id")}, {Sql.DelimitIdentifier("batch")} FROM {Table}",
            reader => batches[reader.GetString(0)] = Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture),
            ct).ConfigureAwait(false);
        return batches;
    }

    private async Task QueryAsync(string sql, Action<DbDataReader> row, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened)
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                row(reader);
        }
        finally
        {
            if (opened)
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    // The statements of an EF migration script, for --pretend (Laravel lists each query of a migration).
    internal static IEnumerable<string> Statements(string script)
    {
        foreach (var block in script.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var statement = string.Join(' ', block.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).TrimEnd(';');
            if (statement.Length > 0)
                yield return statement;
        }
    }
}

/// <summary>Laravel's <c>db:wipe</c>: drops every table of the connection's schema, on PostgreSQL and SQLite.</summary>
internal static class DatabaseWiper
{
    public static bool Supports(DbContext db)
        => db.Database.ProviderName is { } provider
           && (provider.Contains("Npgsql", StringComparison.Ordinal) || provider.Contains("Sqlite", StringComparison.Ordinal));

    public static async Task DropAllTablesAsync(DbContext db, CancellationToken ct)
    {
        var provider = db.Database.ProviderName ?? string.Empty;
        var sql = db.GetService<ISqlGenerationHelper>();
        if (provider.Contains("Npgsql", StringComparison.Ordinal))
        {
            // Laravel's PostgresBuilder::dropAllTables: the tables of the schemas on the search path, in one statement.
            var tables = await db.Database
                .SqlQueryRaw<string>("SELECT quote_ident(schemaname) || '.' || quote_ident(tablename) AS \"Value\" FROM pg_tables WHERE schemaname = ANY (current_schemas(false)) AND tablename <> 'spatial_ref_sys'")
                .ToListAsync(ct).ConfigureAwait(false);
            // The names come from pg_tables, quoted by quote_ident.
            var drop = $"DROP TABLE {string.Join(", ", tables)} CASCADE";
            if (tables.Count > 0)
                await db.Database.ExecuteSqlRawAsync(drop, ct).ConfigureAwait(false);
            return;
        }
        // SQLite: every table but SQLite's own, with foreign keys off while they go.
        var names = await db.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'")
            .ToListAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF", ct).ConfigureAwait(false);
            foreach (var name in names)
            {
                var drop = $"DROP TABLE IF EXISTS {sql.DelimitIdentifier(name)}";
                await db.Database.ExecuteSqlRawAsync(drop, ct).ConfigureAwait(false);
            }
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON", ct).ConfigureAwait(false);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
