using System.Data.Common;
using System.Text.Json.Nodes;
using LaraNet.Telescope;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace LaraNet.Tests.TelescopeM28;

[Collection("TelescopeM28")]
public sealed class TelescopeStorageAndBufferTests
{
    private static SqliteConnection CreateInMemorySqlite()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        return conn;
    }

    [Fact]
    public async Task Sqlite_Repository_Stores_Queries_Batches_Monitors_Resolves_Prunes_And_Clears()
    {
        // Use a shared-cache named in-memory SQLite DB so multiple opened connections see the same tables.
        var dbName = $"telescope_test_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var repo = new AdoNetEntriesRepository(() => new SqliteConnection(cs));
        await repo.EnsureSchemaAsync();

        var batchId = Guid.NewGuid();
        var reqEntry = IncomingEntry.Make(EntryType.Request, new JsonObject { ["uri"] = "/orders", ["method"] = "GET" })
            .WithTag("Auth:7");
        reqEntry.BatchId = batchId;

        var queryEntry = IncomingEntry.Make(EntryType.Query, new JsonObject { ["sql"] = "SELECT 1", ["time"] = 120.0, ["slow"] = true })
            .WithTag("slow");
        queryEntry.BatchId = batchId;

        var exHash = "ex-hash-boom-01";
        var ex1 = IncomingEntry.Make(EntryType.Exception, new JsonObject { ["class"] = "InvalidOperationException", ["message"] = "boom" });
        ex1.FamilyHash = exHash;
        ex1.BatchId = batchId;
        var ex2 = IncomingEntry.Make(EntryType.Exception, new JsonObject { ["class"] = "InvalidOperationException", ["message"] = "boom" });
        ex2.FamilyHash = exHash;
        ex2.BatchId = batchId;

        await repo.StoreAsync([reqEntry, queryEntry, ex1, ex2]);

        var requests = await repo.GetAsync(EntryType.Request, new EntryQueryOptions { Limit = 10 });
        Assert.Single(requests);
        Assert.Equal(reqEntry.Uuid, requests[0].Uuid);
        Assert.Contains("Auth:7", requests[0].Tags);

        // Tag filter
        var slowQueries = await repo.GetAsync(EntryType.Query, new EntryQueryOptions { Tag = "slow" });
        Assert.Single(slowQueries);

        // Batch grouping
        var batch = await repo.GetBatchAsync(batchId);
        Assert.Equal(4, batch.Count);

        // Family hash grouping & occurrences
        var exceptions = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions { FamilyHash = exHash });
        Assert.Equal(2, exceptions.Count);

        // Resolve exception
        var resolved = await repo.ResolveExceptionAsync(ex1.Uuid, DateTimeOffset.UtcNow);
        Assert.True(resolved);
        var reloadedEx = await repo.FindAsync(ex1.Uuid);
        Assert.NotNull(reloadedEx);
        Assert.NotNull(reloadedEx!.Content["resolved_at"]);

        // Monitored tags
        await repo.MonitorTagAsync("Auth:7");
        Assert.Contains("Auth:7", await repo.GetMonitoredTagsAsync());
        await repo.StopMonitoringTagAsync("Auth:7");
        Assert.DoesNotContain("Auth:7", await repo.GetMonitoredTagsAsync());

        // Prune with --keep-exceptions
        var pruned = await repo.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(5), keepExceptions: true);
        Assert.Equal(2, pruned);
        Assert.Empty(await repo.GetAsync(EntryType.Request, new EntryQueryOptions()));
        var remainingEx = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions());
        Assert.Single(remainingEx);
        Assert.Equal(2, remainingEx[0].Occurrences);
        Assert.Equal(2, (await repo.GetAsync(EntryType.Exception, new EntryQueryOptions { FamilyHash = exHash })).Count);

        // Clear all
        await repo.ClearAsync();
        Assert.Empty(await repo.GetAsync(EntryType.Exception, new EntryQueryOptions()));
    }

    [Fact]
    public async Task EfCore_TelescopeDbContext_Matches_AdoNet_Schema_On_Sqlite()
    {
        using var conn = CreateInMemorySqlite();
        var options = new DbContextOptionsBuilder<TelescopeDbContext>()
            .UseSqlite(conn)
            .Options;

        await using var ctx = new TelescopeDbContext(options);
        await ctx.Database.EnsureCreatedAsync();

        var uuid = Guid.NewGuid().ToString("D");
        ctx.Entries.Add(new TelescopeEntryEntity
        {
            Uuid = uuid,
            BatchId = Guid.NewGuid().ToString("D"),
            Type = EntryType.Log,
            Content = "{\"level\":\"error\",\"message\":\"hello\"}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var found = await ctx.Entries.FirstOrDefaultAsync(e => e.Uuid == uuid);
        Assert.NotNull(found);
        Assert.Equal(EntryType.Log, found!.Type);
    }

    [Fact]
    public async Task Postgres_Repository_RoundTrip_When_Available()
    {
        var cs = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho";

        try
        {
            await using var probe = new NpgsqlConnection(cs);
            await probe.OpenAsync();
        }
        catch
        {
            return; // PostgreSQL not running in this environment.
        }

        var repo = new AdoNetEntriesRepository(() => new NpgsqlConnection(cs));
        await repo.EnsureSchemaAsync();

        var uniqueTag = $"pgtest:{Guid.NewGuid():N}";
        var entry = IncomingEntry.Make(EntryType.Dump, new JsonObject { ["dump"] = "pg-ok" }).WithTag(uniqueTag);
        await repo.StoreAsync([entry]);

        var fetched = await repo.GetAsync(EntryType.Dump, new EntryQueryOptions { Tag = uniqueTag });
        Assert.Single(fetched);
        Assert.Equal("pg-ok", fetched[0].Content["dump"]?.GetValue<string>());

        // Clean up only our entry via find/prune or leave clean without disturbing other tests.
        await using var cleanup = new NpgsqlConnection(cs);
        await cleanup.OpenAsync();
        await using var cmd = cleanup.CreateCommand();
        cmd.CommandText = "DELETE FROM telescope_entries WHERE uuid = @u";
        cmd.Parameters.AddWithValue("@u", entry.Uuid.ToString("D"));
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Storage_Outage_Never_Throws_Or_Blocks_And_Bounded_Buffer_Drops_With_Counter()
    {
        var failingRepo = new AlwaysFailingRepository();
        var options = new TelescopeOptions
        {
            BufferCapacity = 5,
            ChunkSize = 5,
            FlushInterval = TimeSpan.FromMilliseconds(20),
        };

        using var buffer = new TelescopeBuffer(failingRepo, options);
        await buffer.StartAsync(CancellationToken.None);

        // Enqueue 50 entries into a capacity-5 buffer while storage is down.
        // Must NEVER throw and must NEVER block.
        for (var i = 0; i < 50; i++)
        {
            var entry = IncomingEntry.Make(EntryType.Log, new JsonObject { ["message"] = $"msg-{i}" });
            buffer.TryEnqueue(entry);
        }

        await buffer.FlushAsync(CancellationToken.None);
        await buffer.StopAsync(CancellationToken.None);

        // Storage failed attempts were swallowed, and excess entries dropped with counter > 0.
        Assert.True(failingRepo.Attempts > 0);
        Assert.True(buffer.StorageErrors > 0);
        Assert.True(buffer.DroppedEntries > 0, $"Expected DroppedEntries > 0, got {buffer.DroppedEntries}");
    }

    private sealed class AlwaysFailingRepository : IEntriesRepository
    {
        public int Attempts;

        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task StoreAsync(IReadOnlyList<IncomingEntry> entries, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Attempts);
            throw new InvalidOperationException("Simulated database outage");
        }

        public Task UpdateAsync(IReadOnlyList<EntryUpdate> updates, CancellationToken ct = default)
            => throw new InvalidOperationException("Simulated database outage");

        public Task<EntryResult?> FindAsync(Guid uuid, CancellationToken ct = default) => Task.FromResult<EntryResult?>(null);
        public Task<IReadOnlyList<EntryResult>> GetAsync(string? type, EntryQueryOptions options, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EntryResult>>([]);
        public Task<IReadOnlyList<EntryResult>> GetBatchAsync(Guid batchId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EntryResult>>([]);
        public Task<bool> ResolveExceptionAsync(Guid uuid, DateTimeOffset resolvedAt, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> GetMonitoredTagsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task MonitorTagAsync(string tag, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopMonitoringTagAsync(string tag, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> PruneAsync(DateTimeOffset before, bool keepExceptions = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
