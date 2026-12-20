using LaraNet.Testing.Database;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LaraNet.Tests.Testing;

public sealed class SqliteRefreshDatabaseTests
{
    [Fact]
    public async Task Create_Refresh_Assertions_And_Dispose_Work_On_Sqlite()
    {
        string dbPath;
        await using (var db = await SqliteRefreshDatabase.CreateAsync(new SqliteRefreshDatabaseOptions
        {
            Provider = SqliteFactory.Instance,
            Migrate = async (cs, ct) =>
            {
                await using var conn = new SqliteConnection(cs);
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL);";
                await cmd.ExecuteNonQueryAsync(ct);
            },
            Seed = async (cs, ct) =>
            {
                await using var conn = new SqliteConnection(cs);
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO items (name) VALUES ('seed');";
                await cmd.ExecuteNonQueryAsync(ct);
            },
        }))
        {
            dbPath = db.FilePath;
            Assert.True(File.Exists(dbPath));

            await db.RefreshAsync();
            await db.AssertDatabaseCount("items", 1);
            await db.AssertDatabaseHas("items", ("name", "seed"));

            await using (var conn = new SqliteConnection(db.ConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO items (name) VALUES ('extra');";
                await cmd.ExecuteNonQueryAsync();
            }

            await db.AssertDatabaseCount("items", 2);
            await db.RefreshAsync();
            await db.AssertDatabaseCount("items", 1);
            await db.AssertDatabaseMissing("items", ("name", "extra"));
            await db.AssertDatabaseHas("items", ("id", 1L), ("name", "seed"));
        }

        SqliteConnection.ClearAllPools();
        Assert.False(File.Exists(dbPath));
    }
}
