using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Publishing.Data;

public sealed record SeedAuthorDefinition(int Id, string Name, string Email);

public sealed record SeedPostDefinition(
    string Slug,
    string Title,
    string Body,
    string Status,
    int AuthorId = PostDatabaseInitializer.DefaultAuthorId);

public static class PostDatabaseInitializer
{
    public const int DefaultAuthorId = 1;
    public const int BenchmarkSeedCount = 100;

    /// <summary>
    /// The seeded authors' password, <c>password</c>, as Laravel 12's <c>Hash::make('password')</c> made it (PHP 8.4,
    /// cost 12, from a conformance/m17-laravel run), like Laravel's user factory.
    /// </summary>
    public const string DemoPasswordHash = "$2y$12$ueqMTtTbmQ3EjF7Yr/ddmeTPLE2MYOZuFV6cwgBcARAWqsQ7fSIp2";

    public static readonly IReadOnlyList<SeedAuthorDefinition> CanonicalSeedAuthors =
    [
        new(1, "Ada Lovelace", "ada@laranet.dev"),
        new(2, "Grace Hopper", "grace@laranet.dev"),
        new(3, "Edsger Dijkstra", "edsger@laranet.dev"),
        new(4, "Barbara Liskov", "barbara@laranet.dev"),
        new(5, "Donald Knuth", "donald@laranet.dev")
    ];

    public static readonly IReadOnlyList<SeedPostDefinition> CanonicalSeedPosts = BuildSeedPosts();

    private static IReadOnlyList<SeedPostDefinition> BuildSeedPosts()
    {
        var list = new List<SeedPostDefinition>(4 + BenchmarkSeedCount)
        {
            new("hello-laranet", "Hello LaraNet", "Zero-reflection route model binding on .NET 10.", PostStatus.Published, AuthorId: 1),
            new("phase-2", "Phase 2 Optimizations", "Inline Request.Items, copy-on-write Response headers, and STJ source-gen.", PostStatus.Published, AuthorId: 2)
        };

        for (var i = 1; i <= BenchmarkSeedCount; i++)
        {
            list.Add(new SeedPostDefinition(
                $"post-{i:D3}",
                $"Seeded Post {i:D3}",
                $"Repeatable seeded post body #{i:D3} for LaraNet M1 async PostgreSQL I/O verification.",
                PostStatus.Published,
                AuthorId: (i % CanonicalSeedAuthors.Count) + 1));
        }

        list.Add(new SeedPostDefinition(
            "draft-welcome",
            "Draft Welcome",
            "Unpublished draft welcome post for M3 data access verification.",
            PostStatus.Draft,
            AuthorId: 1));
        list.Add(new SeedPostDefinition(
            "draft-roadmap",
            "Draft Roadmap",
            "Unpublished draft roadmap post for M3 data access verification.",
            PostStatus.Draft,
            AuthorId: 2));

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

        await using (var truncate = new NpgsqlCommand("TRUNCATE TABLE post_notifications, post_events, posts, authors, password_reset_tokens, cache, cache_locks, jobs, failed_jobs, job_batches RESTART IDENTITY CASCADE;", conn))
        {
            await truncate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await SeedIdempotentAsync(conn, ct).ConfigureAwait(false);
    }

    public static async Task SeedBenchmarkDraftsAsync(
        string connectionString,
        int count,
        string prefix = "bench-draft",
        CancellationToken ct = default)
    {
        if (count <= 0)
            return;

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY posts (slug, title, body, status, author_id, created_at_utc, published_at_utc) FROM STDIN (FORMAT BINARY)",
            ct).ConfigureAwait(false))
        {
            var baseTimestamp = new DateTimeOffset(2026, 12, 13, 1, 0, 0, TimeSpan.Zero);
            var authorCount = CanonicalSeedAuthors.Count;

            for (var i = 1; i <= count; i++)
            {
                await writer.StartRowAsync(ct).ConfigureAwait(false);
                await writer.WriteAsync($"{prefix}-{i:D6}", NpgsqlDbType.Varchar, ct).ConfigureAwait(false);
                await writer.WriteAsync($"Benchmark Draft {i:D6}", NpgsqlDbType.Varchar, ct).ConfigureAwait(false);
                await writer.WriteAsync($"Bulk-seeded draft body #{i:D6} for M3 transactional publish load testing.", NpgsqlDbType.Text, ct).ConfigureAwait(false);
                await writer.WriteAsync(PostStatus.Draft, NpgsqlDbType.Varchar, ct).ConfigureAwait(false);
                await writer.WriteAsync((i % authorCount) + 1, NpgsqlDbType.Integer, ct).ConfigureAwait(false);
                await writer.WriteAsync(baseTimestamp.AddMilliseconds(i), NpgsqlDbType.TimestampTz, ct).ConfigureAwait(false);
                await writer.WriteNullAsync(ct).ConfigureAwait(false);
            }

            await writer.CompleteAsync(ct).ConfigureAwait(false);
        }

        await using var analyzeCmd = new NpgsqlCommand("ANALYZE posts;", conn);
        await analyzeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

        await using (var authorCmd = new NpgsqlCommand(
            """
            INSERT INTO authors (id, name, email, password, email_verified_at)
            VALUES ($1, $2, $3, $4, now())
            ON CONFLICT (id) DO NOTHING;
            """,
            conn,
            tx))
        {
            var idParam = new NpgsqlParameter<int>();
            var nameParam = new NpgsqlParameter<string>();
            var emailParam = new NpgsqlParameter<string>();
            var passwordParam = new NpgsqlParameter<string> { TypedValue = DemoPasswordHash };
            authorCmd.Parameters.Add(idParam);
            authorCmd.Parameters.Add(nameParam);
            authorCmd.Parameters.Add(emailParam);
            authorCmd.Parameters.Add(passwordParam);

            await authorCmd.PrepareAsync(ct).ConfigureAwait(false);

            foreach (var author in CanonicalSeedAuthors)
            {
                idParam.TypedValue = author.Id;
                nameParam.TypedValue = author.Name;
                emailParam.TypedValue = author.Email;
                await authorCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await using (var seqCmd = new NpgsqlCommand(
            "SELECT setval(pg_get_serial_sequence('authors', 'id'), (SELECT COALESCE(MAX(id), 1) FROM authors));",
            conn,
            tx))
        {
            await seqCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var postCmd = new NpgsqlCommand(
            """
            INSERT INTO posts (slug, title, body, status, author_id, created_at_utc, published_at_utc)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (slug) DO NOTHING;
            """,
            conn,
            tx))
        {
            var slugParam = new NpgsqlParameter<string>();
            var titleParam = new NpgsqlParameter<string>();
            var bodyParam = new NpgsqlParameter<string>();
            var statusParam = new NpgsqlParameter<string>();
            var authorIdParam = new NpgsqlParameter<int>();
            var createdParam = new NpgsqlParameter<DateTimeOffset>();
            var publishedParam = new NpgsqlParameter<DateTimeOffset?>();
            postCmd.Parameters.Add(slugParam);
            postCmd.Parameters.Add(titleParam);
            postCmd.Parameters.Add(bodyParam);
            postCmd.Parameters.Add(statusParam);
            postCmd.Parameters.Add(authorIdParam);
            postCmd.Parameters.Add(createdParam);
            postCmd.Parameters.Add(publishedParam);

            await postCmd.PrepareAsync(ct).ConfigureAwait(false);

            var baseTimestamp = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < CanonicalSeedPosts.Count; i++)
            {
                var seed = CanonicalSeedPosts[i];
                var createdAt = baseTimestamp.AddSeconds(i);
                slugParam.TypedValue = seed.Slug;
                titleParam.TypedValue = seed.Title;
                bodyParam.TypedValue = seed.Body;
                statusParam.TypedValue = seed.Status;
                authorIdParam.TypedValue = seed.AuthorId;
                createdParam.TypedValue = createdAt;
                publishedParam.TypedValue = seed.Status == PostStatus.Published ? createdAt : null;
                await postCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
