using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace PoC.Data;

public sealed record SeedPostDefinition(string Slug, string Title, string Body, string Status);

public static class PostDatabaseInitializer
{
    public const int BenchmarkSeedCount = 100;

    public static readonly IReadOnlyList<SeedPostDefinition> CanonicalSeedPosts = BuildSeedPosts();

    private static IReadOnlyList<SeedPostDefinition> BuildSeedPosts()
    {
        var list = new List<SeedPostDefinition>(2 + BenchmarkSeedCount)
        {
            new("hello-laranet", "Hello LaraNet", "Zero-reflection route model binding on .NET 10.", PostStatus.Published),
            new("phase-2", "Phase 2 Optimizations", "Inline Request.Items, copy-on-write Response headers, and STJ source-gen.", PostStatus.Published)
        };

        for (var i = 1; i <= BenchmarkSeedCount; i++)
        {
            list.Add(new SeedPostDefinition(
                $"post-{i:D3}",
                $"Seeded Post {i:D3}",
                $"Repeatable seeded post body #{i:D3} for LaraNet M1 async PostgreSQL I/O verification.",
                PostStatus.Published));
        }

        return list;
    }

    public static async Task EnsureMigratedAsync(string connectionString, CancellationToken ct = default)
    {
        var options = new DbContextOptionsBuilder<PublishingDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        await using var db = new PublishingDbContext(options);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
    }

    public static async Task MigrateAndSeedAsync(string connectionString, CancellationToken ct = default)
    {
        await EnsureMigratedAsync(connectionString, ct).ConfigureAwait(false);
        await SeedIdempotentAsync(connectionString, ct).ConfigureAwait(false);
    }

    public static async Task ResetAndSeedAsync(string connectionString, CancellationToken ct = default)
    {
        await EnsureMigratedAsync(connectionString, ct).ConfigureAwait(false);

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using (var truncate = new NpgsqlCommand("TRUNCATE TABLE posts RESTART IDENTITY;", conn))
        {
            await truncate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await SeedIdempotentAsync(conn, ct).ConfigureAwait(false);
    }

    // Called while the test transaction holds ACCESS EXCLUSIVE on posts. Only count
    // readers blocked by this backend, so unrelated database activity cannot satisfy the probe.
    public static async Task WaitForPostReaderAsync(NpgsqlTransaction transaction, bool blocked)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_locks
                WHERE relation = 'posts'::regclass AND mode = 'AccessShareLock'
                  AND NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))
            )
            """, transaction.Connection, transaction);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            while (!Equals(await cmd.ExecuteScalarAsync(timeout.Token), blocked))
                await Task.Delay(20, timeout.Token);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(blocked
                ? "The lookup never reached the locked posts table."
                : "The cancelled lookup was still waiting for the posts lock.", ex);
        }
    }

    public static async Task SeedIdempotentAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await SeedIdempotentAsync(conn, ct).ConfigureAwait(false);
    }

    private static async Task SeedIdempotentAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO posts (slug, title, body, status, created_at_utc)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (slug) DO NOTHING;
            """,
            conn,
            tx);

        var slugParam = new NpgsqlParameter<string>();
        var titleParam = new NpgsqlParameter<string>();
        var bodyParam = new NpgsqlParameter<string>();
        var statusParam = new NpgsqlParameter<string>();
        var createdParam = new NpgsqlParameter<DateTimeOffset>();
        cmd.Parameters.Add(slugParam);
        cmd.Parameters.Add(titleParam);
        cmd.Parameters.Add(bodyParam);
        cmd.Parameters.Add(statusParam);
        cmd.Parameters.Add(createdParam);

        await cmd.PrepareAsync(ct).ConfigureAwait(false);

        var baseTimestamp = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < CanonicalSeedPosts.Count; i++)
        {
            var seed = CanonicalSeedPosts[i];
            slugParam.TypedValue = seed.Slug;
            titleParam.TypedValue = seed.Title;
            bodyParam.TypedValue = seed.Body;
            statusParam.TypedValue = seed.Status;
            createdParam.TypedValue = baseTimestamp.AddSeconds(i);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
