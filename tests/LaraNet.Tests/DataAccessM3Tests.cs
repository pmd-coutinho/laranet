extern alias Sample;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using Sample::Publishing.App.App.Data;

namespace LaraNet.Tests;

public sealed class LaraNetDataUnitTests
{
    [Fact]
    public async Task LaraNetData_UnitEdgeCasesWorkAsExpected()
    {
        // PageRequest clamping & 64-bit Offset overflow protection
        Assert.Equal(new PageRequest(1, 20), PageRequest.Create(0, 0));
        Assert.Equal(new PageRequest(1, 20), PageRequest.Create(-10, -5));
        Assert.Equal(new PageRequest(3, 100), PageRequest.Create(3, 500));
        Assert.Equal(new PageRequest(2, 15), PageRequest.FromQuery("2", "15"));
        Assert.Equal(new PageRequest(1, 20), PageRequest.FromQuery("not-a-num", null));
        Assert.Equal(new PageRequest(1, 50), PageRequest.FromQuery("1", "200", defaultPageSize: 10, maxPageSize: 50));
        Assert.Equal(30L, new PageRequest(3, 15).Offset);
        Assert.Equal(99_999_999_800L, new PageRequest(999_999_999, 100).Offset);
        Assert.Equal(0L, new PageRequest(0, 0).Offset);

        // WhereIf, Apply(Func), PostBySlugScope, and PublishedBySlug
        var sample = new[]
        {
            new PostEntity { Id = 1, Slug = "a", Status = PostStatus.Published },
            new PostEntity { Id = 2, Slug = "b", Status = PostStatus.Draft }
        }.AsQueryable();

        Assert.Equal(2, sample.WhereIf(false, p => p.Status == PostStatus.Published).Count());
        Assert.Single(sample.WhereIf(true, p => p.Status == PostStatus.Published));
        Assert.Equal("a", sample.Apply(PostScopes.Published).Apply(PostScopes.WithSlug("a")).Single().Slug);
        Assert.Equal("a", sample.PublishedBySlug("a").Single().Slug);
        Assert.Empty(sample.PublishedBySlug("b"));
        Assert.Single(sample.Apply(q => q.Where(p => p.Id == 2)));

        // FirstOrNotFoundAsync null guards
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            HttpQueryExtensions.FirstOrNotFoundAsync<PublishedPost>(null!, PublishingJsonContext.Default.PublishedPost));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            Array.Empty<PublishedPost>().AsQueryable().FirstOrNotFoundAsync(null!));

        // EfTransactionRunner null guard
        Assert.Throws<ArgumentNullException>(() => new EfTransactionRunner<PublishingDbContext>(null!));
    }

    [Fact]
    public async Task InMemoryHostDoesNotExposeDatabaseOnlyEndpoints()
    {
        await using var app = Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(null)))
            .WithRoutes(routes => routes.Load<ApiRoutes>())
            .Build();

        foreach (var (method, path) in new[]
        {
            ("GET", "/api/v1/posts"),
            ("GET", "/api/v1/published-posts/hello-laranet"),
            ("POST", "/api/v1/posts/draft-welcome/publish")
        })
        {
            var response = await app.Kernel.HandleAsync(Request.Create(method, path), default);
            Assert.Equal(path == "/api/v1/posts" ? 405 : 404, response.StatusCode);
            if (response.StatusCode == 405) Assert.Equal("POST", response.GetHeader("Allow"));
        }

        var lookup = await app.Kernel.HandleAsync(Request.Create("GET", "/api/v1/posts/hello-laranet"), default);
        Assert.Equal(200, lookup.StatusCode);
    }
}

[Collection("PostgresM1")]
public sealed class DataAccessM3Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private string TestConnectionString => _schema.ConnectionString;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private Application BuildApp(
        bool useDataHelpers,
        SqlCaptureInterceptor? sqlCapture = null,
        IPublishFailureInjector? faultInjector = null,
        int maxPoolSize = 16)
    {
        return Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(
                TestConnectionString,
                maxPoolSize,
                sqlCapture is null ? null : opt => opt.AddInterceptors(sqlCapture))))
            .WithServices(s =>
            {
                s.AddSingleton<ILogger<HttpKernel>>(NullKernelLogger.Instance);
                if (faultInjector is not null)
                    s.Replace(ServiceDescriptor.Singleton(faultInjector));
            })
            .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, useDataHelpers)))
            .Build();
    }

    [Fact]
    public async Task HelperDataModeAddsZeroExtraRouteMiddleware()
    {
        await using var directApp = BuildApp(useDataHelpers: false);
        await using var helperApp = BuildApp(useDataHelpers: true);

        Assert.Equal(directApp.Router.Endpoints.Count, helperApp.Router.Endpoints.Count);

        foreach (var (method, template, expectedMwCount) in new[]
        {
            ("GET", "/health", 0),
            ("GET", "/api/v1/users/{id:int}", 0),
            ("POST", "/api/v1/users", 3),
            ("GET", "/api/v1/posts/{post}", 0),
            ("POST", "/api/v1/posts", 0),
            ("GET", "/api/v1/published-posts/{slug}", 0),
            ("GET", "/api/v1/posts", 0),
            ("POST", "/api/v1/posts/{slug}/publish", 0)
        })
        {
            var directEp = directApp.Router.Endpoints.Single(e => e.Method == method && e.Template == template);
            var helperEp = helperApp.Router.Endpoints.Single(e => e.Method == method && e.Template == template);
            Assert.Equal(expectedMwCount, directEp.RouteMiddlewares.Length);
            Assert.Equal(expectedMwCount, helperEp.RouteMiddlewares.Length);
        }
    }

    [Fact]
    public async Task MigrationHasNoPendingChangesCreatesSchemaAndBulkDraftSeedWorks()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var options = new DbContextOptionsBuilder<PublishingDbContext>()
            .UseNpgsql(TestConnectionString)
            .Options;

        await using (var db = new PublishingDbContext(options))
        {
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(PostDatabaseInitializer.CanonicalSeedAuthors.Count, await db.Authors.CountAsync());
            Assert.Equal(PostDatabaseInitializer.CanonicalSeedPosts.Count, await db.Posts.CountAsync());
            Assert.Equal(0, await db.PostEvents.CountAsync());
        }

        // Repeatable seed must be idempotent
        await PostDatabaseInitializer.MigrateAndSeedAsync(TestConnectionString);

        await using (var db = new PublishingDbContext(options))
        {
            Assert.Equal(PostDatabaseInitializer.CanonicalSeedAuthors.Count, await db.Authors.CountAsync());
            Assert.Equal(PostDatabaseInitializer.CanonicalSeedPosts.Count, await db.Posts.CountAsync());
        }

        // Verify expected indexes exist in PostgreSQL
        await using (var conn = new NpgsqlConnection(TestConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                """
                SELECT indexname, indexdef
                FROM pg_indexes
                WHERE schemaname = current_schema()
                  AND tablename IN ('authors', 'posts', 'post_events');
                """, conn);
            var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                indexes[reader.GetString(0)] = reader.GetString(1);

            Assert.Contains("ix_authors_email", indexes.Keys);
            Assert.Contains("UNIQUE INDEX", indexes["ix_authors_email"], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ix_posts_author_id", indexes.Keys);
            Assert.Contains("ix_posts_status_created_at_id", indexes.Keys);
            Assert.Contains("ix_post_events_post_id_event_type", indexes.Keys);
            Assert.Contains("UNIQUE INDEX", indexes["ix_post_events_post_id_event_type"], StringComparison.OrdinalIgnoreCase);
        }

        // Verify binary COPY draft bulk seed + ANALYZE works cleanly
        await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(TestConnectionString, 50, "smoke-draft");
        await using (var db = new PublishingDbContext(options))
        {
            var bulkCount = await db.Posts.CountAsync(p => p.Slug.StartsWith("smoke-draft-"));
            Assert.Equal(50, bulkCount);
        }
    }

    [Fact]
    public async Task MigrationUpgradeFromInitialCreateBackfillsAuthorAndPublishedAtUtc()
    {
        var options = new DbContextOptionsBuilder<PublishingDbContext>()
            .UseNpgsql(TestConnectionString)
            .Options;

        var legacyCreatedAt = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);

        await using (var db = new PublishingDbContext(options))
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261213000000_InitialCreate");
        }

        // Insert pre-upgrade rows matching the M1 schema
        await using (var conn = new NpgsqlConnection(TestConnectionString))
        {
            await conn.OpenAsync();
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO posts (slug, title, body, status, created_at_utc)
                VALUES
                    ('legacy-published', 'Legacy Published', 'Old published body', 'published', $1),
                    ('legacy-draft', 'Legacy Draft', 'Old draft body', 'draft', $1);
                """, conn);
            insert.Parameters.AddWithValue(legacyCreatedAt);
            await insert.ExecuteNonQueryAsync();
        }

        // Upgrade to Migration 2 (AddAuthorsAndPostEvents)
        await using (var db = new PublishingDbContext(options))
        {
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());

            var published = await db.Posts.AsNoTracking().Include(p => p.Author).SingleAsync(p => p.Slug == "legacy-published");
            Assert.Equal(PostDatabaseInitializer.DefaultAuthorId, published.AuthorId);
            Assert.Equal("Ada Lovelace", published.Author.Name);
            Assert.Equal(legacyCreatedAt, published.PublishedAtUtc);

            var draft = await db.Posts.AsNoTracking().Include(p => p.Author).SingleAsync(p => p.Slug == "legacy-draft");
            Assert.Equal(PostDatabaseInitializer.DefaultAuthorId, draft.AuthorId);
            Assert.Equal("Ada Lovelace", draft.Author.Name);
            Assert.Null(draft.PublishedAtUtc);
        }
    }

    [Fact]
    public async Task Task1_PublishedLookupMatchesSqlQueryCountAndResponsesAcrossModes()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var directSql = new SqlCaptureInterceptor();
        var helperSql = new SqlCaptureInterceptor();

        await using var directApp = BuildApp(useDataHelpers: false, directSql);
        await using var helperApp = BuildApp(useDataHelpers: true, helperSql);

        // 1. Published hit -> 200 OK, 1 query, identical JSON & normalized SQL
        directSql.Reset();
        helperSql.Reset();
        var directHit = await HandleHttpAsync(directApp, "GET", "/api/v1/published-posts/hello-laranet");
        var helperHit = await HandleHttpAsync(helperApp, "GET", "/api/v1/published-posts/hello-laranet");

        Assert.Equal(200, directHit.StatusCode);
        Assert.Equal(200, helperHit.StatusCode);
        Assert.Equal(directHit.ContentType, helperHit.ContentType);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(directHit.Body), JsonNode.Parse(helperHit.Body)));

        var hitPost = JsonSerializer.Deserialize<PublishedPost>(helperHit.Body, PublishingJsonContext.Default.PublishedPost);
        Assert.NotNull(hitPost);
        Assert.Equal("hello-laranet", hitPost!.Slug);
        Assert.Equal("Ada Lovelace", hitPost.AuthorName);
        Assert.Equal(PostStatus.Published, hitPost.Status);
        Assert.NotNull(hitPost.PublishedAtUtc);

        Assert.Equal(1, directSql.ExecutedCount);
        Assert.Equal(1, helperSql.ExecutedCount);
        Assert.Equal(directSql.NormalizedCommands, helperSql.NormalizedCommands);

        // 2. Seeded draft & unknown slug -> 404 Not Found, 1 query, identical 404 response & normalized SQL
        foreach (var missSlug in new[] { "draft-welcome", "unknown-slug-404" })
        {
            directSql.Reset();
            helperSql.Reset();
            var directMiss = await HandleHttpAsync(directApp, "GET", $"/api/v1/published-posts/{missSlug}");
            var helperMiss = await HandleHttpAsync(helperApp, "GET", $"/api/v1/published-posts/{missSlug}");

            Assert.Equal(404, directMiss.StatusCode);
            Assert.Equal(404, helperMiss.StatusCode);
            Assert.Equal("Not Found", directMiss.Body);
            Assert.Equal("Not Found", helperMiss.Body);
            Assert.Equal(directMiss.ContentType, helperMiss.ContentType);

            Assert.Equal(1, directSql.ExecutedCount);
            Assert.Equal(1, helperSql.ExecutedCount);
            Assert.Equal(directSql.NormalizedCommands, helperSql.NormalizedCommands);
        }

        // 3. Direct FirstOrNotFoundAsync returns frozen 404 on miss and 200 JSON on hit
        await using (var scope = helperApp.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var directMissResp = await db.Posts
                .AsNoTracking()
                .PublishedBySlug("draft-welcome")
                .Select(PostScopes.ToPublishedPost)
                .FirstOrNotFoundAsync(PublishingJsonContext.Default.PublishedPost);

            Assert.Equal(404, directMissResp.StatusCode);
            Assert.Equal("Not Found", directMissResp.TextBody);
            Assert.True(directMissResp.IsFrozen);

            var directHitResp = await db.Posts
                .AsNoTracking()
                .PublishedBySlug("hello-laranet")
                .Select(PostScopes.ToPublishedPost)
                .FirstOrNotFoundAsync(PublishingJsonContext.Default.PublishedPost);

            Assert.Equal(200, directHitResp.StatusCode);
            Assert.IsType<PublishedPost>(directHitResp.JsonPayload);
        }
    }

    [Fact]
    public async Task Task2_PaginationHasStableOrderingConstantQueryCountAndEquivalentSql()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        var expectedPublishedCount = PostDatabaseInitializer.CanonicalSeedPosts.Count(static p => p.Status == PostStatus.Published);

        var directSql = new SqlCaptureInterceptor();
        var helperSql = new SqlCaptureInterceptor();

        await using var directApp = BuildApp(useDataHelpers: false, directSql);
        await using var helperApp = BuildApp(useDataHelpers: true, helperSql);

        // Constant query count (= 2) across page sizes 5, 20, and 50 (proves no N+1)
        foreach (var size in new[] { 5, 20, 50 })
        {
            directSql.Reset();
            helperSql.Reset();

            var directRes = await HandleHttpAsync(directApp, "GET", "/api/v1/posts", new Dictionary<string, string>
            {
                ["page"] = "1",
                ["pageSize"] = size.ToString()
            });
            var helperRes = await HandleHttpAsync(helperApp, "GET", "/api/v1/posts", new Dictionary<string, string>
            {
                ["page"] = "1",
                ["pageSize"] = size.ToString()
            });

            Assert.Equal(200, directRes.StatusCode);
            Assert.Equal(200, helperRes.StatusCode);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(directRes.Body), JsonNode.Parse(helperRes.Body)));

            Assert.Equal(2, directSql.ExecutedCount);
            Assert.Equal(2, helperSql.ExecutedCount);
            Assert.Equal(directSql.NormalizedCommands, helperSql.NormalizedCommands);

            var page = JsonSerializer.Deserialize<PostPage>(helperRes.Body, PublishingJsonContext.Default.PostPage);
            Assert.NotNull(page);
            Assert.Equal(size, page!.Items.Count);
            Assert.Equal(expectedPublishedCount, page.TotalCount);
            Assert.All(page.Items, item =>
            {
                Assert.Equal(PostStatus.Published, item.Status);
                Assert.False(string.IsNullOrWhiteSpace(item.AuthorName));
            });
        }

        // A whole page boundary falls inside one timestamp. Compute the expected
        // IDs independently of the controller's query and compare both modes.
        int[] expectedIds;
        await using (var scope = directApp.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var published = db.Posts.Where(p => p.Status == PostStatus.Published);
            await published.ExecuteUpdateAsync(setters =>
                setters.SetProperty(p => p.CreatedAtUtc, DateTimeOffset.UnixEpoch));
            expectedIds = (await published.Select(p => p.Id).ToArrayAsync()).OrderDescending().ToArray();
        }

        for (var p = 1; p <= 3; p++)
        {
            var query = new Dictionary<string, string> { ["page"] = p.ToString(), ["pageSize"] = "20" };
            var direct = await HandleHttpAsync(directApp, "GET", "/api/v1/posts", query);
            var helper = await HandleHttpAsync(helperApp, "GET", "/api/v1/posts", query);
            Assert.Equal(200, direct.StatusCode);
            Assert.Equal(200, helper.StatusCode);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(direct.Body), JsonNode.Parse(helper.Body)));
            var page = JsonSerializer.Deserialize<PostPage>(helper.Body, PublishingJsonContext.Default.PostPage)!;
            Assert.Equal(p, page.Page);
            Assert.Equal(p > 1, page.HasPrevious);
            Assert.True(page.HasNext);
            Assert.Equal(expectedIds.Skip((p - 1) * 20).Take(20), page.Items.Select(item => item.Id));
        }

        // Query parameter clamping matches between direct and helper
        foreach (var (rawPage, rawSize, expectedPage, expectedSize) in new[]
        {
            ("0", "-5", 1, 20),
            ("abc", "999", 1, 100),
            ("-3", "0", 1, 20)
        })
        {
            var query = new Dictionary<string, string> { ["page"] = rawPage, ["pageSize"] = rawSize };
            var directRes = await HandleHttpAsync(directApp, "GET", "/api/v1/posts", query);
            var helperRes = await HandleHttpAsync(helperApp, "GET", "/api/v1/posts", query);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(directRes.Body), JsonNode.Parse(helperRes.Body)));

            var page = JsonSerializer.Deserialize<PostPage>(helperRes.Body, PublishingJsonContext.Default.PostPage)!;
            Assert.Equal(expectedPage, page.Page);
            Assert.Equal(expectedSize, page.PageSize);
        }
    }

    [Fact]
    public async Task Task2_PaginationHandlesOverflowOutOfRangeAndEmptyTableConsistently()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var directSql = new SqlCaptureInterceptor();
        var helperSql = new SqlCaptureInterceptor();
        await using var directApp = BuildApp(useDataHelpers: false, directSql);
        await using var helperApp = BuildApp(useDataHelpers: true, helperSql);

        // 1. Huge page number that would overflow 32-bit int offset + out-of-range page skips 2nd query
        foreach (var (pageParam, sizeParam) in new[] { ("999999999", "100"), ("99", "20") })
        {
            directSql.Reset();
            helperSql.Reset();
            var query = new Dictionary<string, string> { ["page"] = pageParam, ["pageSize"] = sizeParam };
            var directRes = await HandleHttpAsync(directApp, "GET", "/api/v1/posts", query);
            var helperRes = await HandleHttpAsync(helperApp, "GET", "/api/v1/posts", query);

            Assert.Equal(200, directRes.StatusCode);
            Assert.Equal(200, helperRes.StatusCode);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(directRes.Body), JsonNode.Parse(helperRes.Body)));
            Assert.Equal(1, directSql.ExecutedCount);
            Assert.Equal(1, helperSql.ExecutedCount);

            var page = JsonSerializer.Deserialize<PostPage>(helperRes.Body, PublishingJsonContext.Default.PostPage)!;
            Assert.Empty(page.Items);
            Assert.True(page.TotalCount > 0);
            Assert.True(page.HasPrevious);
            Assert.False(page.HasNext);
        }

        // 2. Direct ToPageAsync enforces maxPageSize upper bound even if PageRequest was constructed directly
        await using (var scope = helperApp.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var clamped = await db.Posts
                .AsNoTracking()
                .Apply(PostScopes.Published)
                .OrderByDescending(p => p.CreatedAtUtc)
                .ThenByDescending(p => p.Id)
                .ToPageAsync(PostScopes.ToSummary, new PageRequest(1, 500));

            Assert.Equal(100, clamped.PageSize);
            Assert.Equal(100, clamped.Items.Count);
        }

        // 3. Empty table (totalCount == 0): 1 query, HasPrevious == false even when page > 1
        await using (var conn = new NpgsqlConnection(TestConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("TRUNCATE TABLE post_events, posts RESTART IDENTITY CASCADE;", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        directSql.Reset();
        helperSql.Reset();
        var emptyQuery = new Dictionary<string, string> { ["page"] = "2", ["pageSize"] = "20" };
        var directEmpty = await HandleHttpAsync(directApp, "GET", "/api/v1/posts", emptyQuery);
        var helperEmpty = await HandleHttpAsync(helperApp, "GET", "/api/v1/posts", emptyQuery);

        Assert.Equal(200, directEmpty.StatusCode);
        Assert.Equal(200, helperEmpty.StatusCode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(directEmpty.Body), JsonNode.Parse(helperEmpty.Body)));
        Assert.Equal(1, directSql.ExecutedCount);
        Assert.Equal(1, helperSql.ExecutedCount);

        var emptyPage = JsonSerializer.Deserialize<PostPage>(helperEmpty.Body, PublishingJsonContext.Default.PostPage)!;
        Assert.Empty(emptyPage.Items);
        Assert.Equal(0, emptyPage.TotalCount);
        Assert.Equal(0, emptyPage.TotalPages);
        Assert.False(emptyPage.HasPrevious);
        Assert.False(emptyPage.HasNext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task3_PublishPersistsAtomicallyRollsBackOnInjectedFailuresAndHandlesConflicts(bool useDataHelpers)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var faultInjector = new ConfigurableFailureInjector();
        var sqlCapture = new SqlCaptureInterceptor();
        await using var app = BuildApp(useDataHelpers, sqlCapture, faultInjector);

        // 1. Injected failure AFTER posts UPDATE -> rolls back post to draft, 0 events
        faultInjector.FailAfterPostUpdated = true;
        var failAfterUpdate = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(500, failAfterUpdate.StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var post = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-welcome");
            Assert.Equal(PostStatus.Draft, post.Status);
            Assert.Null(post.PublishedAtUtc);
            Assert.Equal(0, await db.PostEvents.CountAsync(e => e.PostId == post.Id));
        }

        // 2. Injected failure AFTER post_events INSERT -> rolls back both post and event
        faultInjector.FailAfterPostUpdated = false;
        faultInjector.FailAfterEventInserted = true;
        var failAfterEvent = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(500, failAfterEvent.StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var post = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-welcome");
            Assert.Equal(PostStatus.Draft, post.Status);
            Assert.Null(post.PublishedAtUtc);
            Assert.Equal(0, await db.PostEvents.CountAsync(e => e.PostId == post.Id));
        }

        // 3. Happy path publish -> 200 OK, persists post + event in fresh scope
        faultInjector.FailAfterEventInserted = false;
        sqlCapture.Reset();
        var okRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, okRes.StatusCode);
        var payload = JsonSerializer.Deserialize<PublishPostResponse>(okRes.Body, PublishingJsonContext.Default.PublishPostResponse);
        Assert.NotNull(payload);
        Assert.Equal("draft-welcome", payload!.Post.Slug);
        Assert.Equal(PostStatus.Published, payload.Post.Status);
        Assert.Equal(PostEventTypes.Published, payload.Event.EventType);
        Assert.Equal(payload.Post.Id, payload.Event.PostId);
        Assert.True(payload.Event.Id > 0);
        Assert.Equal(3, sqlCapture.ExecutedCount);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var post = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-welcome");
            Assert.Equal(PostStatus.Published, post.Status);
            Assert.NotNull(post.PublishedAtUtc);
            var evt = await db.PostEvents.AsNoTracking().SingleAsync(e => e.PostId == post.Id);
            Assert.Equal(PostEventTypes.Published, evt.EventType);
            Assert.Equal(payload.Event.Id, evt.Id);
        }

        // 4. Re-publishing already-published post -> 409 Conflict with 0 new events
        var conflictRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(409, conflictRes.StatusCode);
        var conflictErr = JsonSerializer.Deserialize<ErrorResponse>(conflictRes.Body, PublishingJsonContext.Default.ErrorResponse);
        Assert.Equal("Post is already published.", conflictErr!.Error);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            Assert.Equal(1, await db.PostEvents.CountAsync(e => e.PostId == payload.Post.Id));
        }

        // 5. Missing post -> 404 Not Found
        var missingRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/does-not-exist/publish");
        Assert.Equal(404, missingRes.StatusCode);
        Assert.Equal("Not Found", missingRes.Body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransactionRunnerLeavesPendingCallerChangesAlone(bool autoDetect)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        await using var app = BuildApp(useDataHelpers: true);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        var runner = scope.ServiceProvider.GetRequiredService<ITransactionRunner<PublishingDbContext>>();
        var post = await db.Posts.SingleAsync(p => p.Slug == "draft-welcome");
        db.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        post.Title = "Unrelated change";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync<int>((_, _) => Task.FromResult(TransactionOutcome<int>.Rollback(0))));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync<int>((ctx, ct) => ctx.SaveChangesAsync(ct)));

        Assert.Equal(EntityState.Modified, db.Entry(post).State);
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal("Draft Welcome", await db.Posts.AsNoTracking()
            .Where(p => p.Id == post.Id).Select(p => p.Title).SingleAsync());
    }

    [Fact]
    public async Task Task3_EfTransactionRunnerHandlesDirectOverloadNestedGuardChangeTrackerAndBrokenConnection()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var options = new DbContextOptionsBuilder<PublishingDbContext>()
            .UseNpgsql(TestConnectionString)
            .Options;

        await using var db = new PublishingDbContext(options);
        var runner = new EfTransactionRunner<PublishingDbContext>(db);

        // 1. Direct ExecuteAsync<TResult> commits cleanly
        var createdId = await runner.ExecuteAsync(async (ctx, ct) =>
        {
            var entity = new PostEntity
            {
                Slug = "tx-direct-commit",
                Title = "Direct Commit",
                Body = "Committed via direct overload",
                Status = PostStatus.Draft,
                AuthorId = PostDatabaseInitializer.DefaultAuthorId,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            ctx.Posts.Add(entity);
            await ctx.SaveChangesAsync(ct);
            return entity.Id;
        });
        Assert.True(createdId > 0);
        Assert.True(await db.Posts.AsNoTracking().AnyAsync(p => p.Slug == "tx-direct-commit"));

        // 2. Direct ExecuteAsync<TResult> rolls back and clears ChangeTracker on exception
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync((Func<PublishingDbContext, CancellationToken, Task<int>>)(async (ctx, ct) =>
            {
                ctx.Posts.Add(new PostEntity
                {
                    Slug = "tx-direct-rollback",
                    Title = "Direct Rollback",
                    Body = "Should not persist",
                    Status = PostStatus.Draft,
                    AuthorId = PostDatabaseInitializer.DefaultAuthorId,
                    CreatedAtUtc = DateTimeOffset.UtcNow
                });
                await ctx.SaveChangesAsync(ct);
                throw new InvalidOperationException("boom");
            })));
        Assert.False(db.ChangeTracker.Entries().Any());
        Assert.False(await db.Posts.AsNoTracking().AnyAsync(p => p.Slug == "tx-direct-rollback"));

        // 3. Explicit TransactionOutcome.Rollback clears ChangeTracker
        var outcomeValue = await runner.ExecuteAsync(async (ctx, ct) =>
        {
            ctx.Posts.Add(new PostEntity
            {
                Slug = "tx-outcome-rollback",
                Title = "Outcome Rollback",
                Body = "Rolled back explicitly",
                Status = PostStatus.Draft,
                AuthorId = PostDatabaseInitializer.DefaultAuthorId,
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await ctx.SaveChangesAsync(ct);
            return TransactionOutcome<string>.Rollback("rolled-back");
        });
        Assert.Equal("rolled-back", outcomeValue);
        Assert.False(db.ChangeTracker.Entries().Any());
        Assert.False(await db.Posts.AsNoTracking().AnyAsync(p => p.Slug == "tx-outcome-rollback"));

        // 4. Nested transaction is rejected immediately with InvalidOperationException
        await runner.ExecuteAsync(async (_, ct) =>
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runner.ExecuteAsync((_, _) => Task.FromResult(42), ct));
            Assert.Contains("already active", ex.Message);
            return 0;
        });

        // 5. Rollback failure when underlying connection is closed must NOT mask original exception
        var original = await Assert.ThrowsAsync<ApplicationException>(() =>
            runner.ExecuteAsync((Func<PublishingDbContext, CancellationToken, Task<int>>)(async (ctx, ct) =>
            {
                ctx.Posts.Add(new PostEntity
                {
                    Slug = "tx-broken-conn",
                    Title = "Broken Conn",
                    Body = "Closed connection before throw",
                    Status = PostStatus.Draft,
                    AuthorId = PostDatabaseInitializer.DefaultAuthorId,
                    CreatedAtUtc = DateTimeOffset.UtcNow
                });
                await ctx.Database.GetDbConnection().CloseAsync();
                throw new ApplicationException("original-failure");
            })));
        Assert.Equal("original-failure", original.Message);
        Assert.False(db.ChangeTracker.Entries().Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task3_ConcurrentPublishProducesOneSuccessOneConflictAndOneEvent(bool useDataHelpers)
    {
        var port = TestPorts.Free();
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        await using var app = BuildApp(useDataHelpers);
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);

        try
        {
            await WaitForHealthAsync(port, serverTask);

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<(HttpStatusCode Status, string Body)> RacePublishAsync()
            {
                await gate.Task;
                using var resp = await client.PostAsync("/api/v1/posts/draft-roadmap/publish", content: null);
                return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
            }

            var t1 = RacePublishAsync();
            var t2 = RacePublishAsync();
            gate.SetResult();
            var outcomes = await Task.WhenAll(t1, t2);

            Assert.Single(outcomes, static o => o.Status == HttpStatusCode.OK);
            var conflict = Assert.Single(outcomes, static o => o.Status == HttpStatusCode.Conflict);
            Assert.Contains("Post is already published.", conflict.Body);

            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var post = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-roadmap");
            Assert.Equal(PostStatus.Published, post.Status);
            Assert.NotNull(post.PublishedAtUtc);
            Assert.Equal(1, await db.PostEvents.CountAsync(e => e.PostId == post.Id && e.EventType == PostEventTypes.Published));
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task3_MidTransactionCancellationRollsBackAndReleasesPoolConnection(bool useDataHelpers)
    {
        var port = TestPorts.Free();
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        // MaxPoolSize = 1 ensures any leaked or poisoned connection immediately fails follow-up requests
        await using var app = BuildApp(useDataHelpers, maxPoolSize: 1);
        using var serverCts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, serverCts.Token);

        try
        {
            await WaitForHealthAsync(port, serverTask);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Warm up the single pooled connection
            using (var warmup = await client.GetAsync("/api/v1/published-posts/hello-laranet"))
                Assert.Equal(HttpStatusCode.OK, warmup.StatusCode);

            // Lock post_events so Publish executes UPDATE posts inside its transaction, then stalls on INSERT INTO post_events
            await using (var lockConn = new NpgsqlConnection(TestConnectionString))
            {
                await lockConn.OpenAsync();
                await using var tx = await lockConn.BeginTransactionAsync();
                await using (var lockCmd = new NpgsqlCommand("LOCK TABLE post_events IN ACCESS EXCLUSIVE MODE;", lockConn, tx))
                    await lockCmd.ExecuteNonQueryAsync();

                using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var publishTask = client.PostAsync("/api/v1/posts/draft-welcome/publish", content: null, cancelCts.Token);
                await WaitForRelationWaiterAsync(tx, "post_events", blocked: true);

                cancelCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishTask);

                await WaitForRelationWaiterAsync(tx, "post_events", blocked: false);
                await tx.RollbackAsync();
            }

            // Verify transaction rolled back completely (post is still draft, 0 events)
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
                var post = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-welcome");
                Assert.Equal(PostStatus.Draft, post.Status);
                Assert.Null(post.PublishedAtUtc);
                Assert.Equal(0, await db.PostEvents.CountAsync(e => e.PostId == post.Id));
            }

            // Follow-up requests must cleanly acquire the single pooled connection
            for (var i = 0; i < 5; i++)
            {
                using var followCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var resp = await client.GetAsync("/api/v1/published-posts/hello-laranet", followCts.Token);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }
        }
        finally
        {
            serverCts.Cancel();
            await serverTask;
        }
    }

    [Fact]
    public async Task Task3_PublishNormalizedSqlMatchesBetweenDirectAndHelper()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var directSql = new SqlCaptureInterceptor();
        var helperSql = new SqlCaptureInterceptor();
        await using var directApp = BuildApp(useDataHelpers: false, directSql);
        await using var helperApp = BuildApp(useDataHelpers: true, helperSql);

        directSql.Reset();
        var directRes = await HandleHttpAsync(directApp, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, directRes.StatusCode);

        helperSql.Reset();
        var helperRes = await HandleHttpAsync(helperApp, "POST", "/api/v1/posts/draft-roadmap/publish");
        Assert.Equal(200, helperRes.StatusCode);

        Assert.Equal(3, directSql.ExecutedCount);
        Assert.Equal(3, helperSql.ExecutedCount);
        Assert.Equal(directSql.NormalizedCommands, helperSql.NormalizedCommands);
    }

    private static async Task<(int StatusCode, string ContentType, string Body)> HandleHttpAsync(
        Application app,
        string method,
        string path,
        Dictionary<string, string>? query = null)
    {
        var req = Request.Create(method, path, query: query);
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var bodyStream = new MemoryStream();
        httpContext.Response.Body = bodyStream;

        await app.Kernel.HandleAsync(req, CancellationToken.None, httpContext.Response);
        bodyStream.Position = 0;
        using var reader = new StreamReader(bodyStream);
        var body = await reader.ReadToEndAsync();
        return (httpContext.Response.StatusCode, httpContext.Response.ContentType ?? string.Empty, body);
    }

    private static async Task WaitForHealthAsync(int port, Task serverTask)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (serverTask.IsFaulted)
                await serverTask;

            try
            {
                using var resp = await client.GetAsync("/health");
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(50);
        }
        throw new TimeoutException($"Server on port {port} did not become ready.");
    }

    private static async Task WaitForRelationWaiterAsync(NpgsqlTransaction transaction, string relation, bool blocked)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_locks
                WHERE relation = $1::regclass
                  AND NOT granted
                  AND pg_backend_pid() = ANY(pg_blocking_pids(pid))
            )
            """, transaction.Connection, transaction);
        cmd.Parameters.AddWithValue(relation);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (!Equals(await cmd.ExecuteScalarAsync(timeout.Token), blocked))
                await Task.Delay(20, timeout.Token);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(blocked
                ? $"The publish request never reached the locked {relation} table."
                : $"The cancelled publish request was still waiting on {relation}.", ex);
        }
    }

    private sealed class ConfigurableFailureInjector : IPublishFailureInjector
    {
        public bool FailAfterPostUpdated { get; set; }
        public bool FailAfterEventInserted { get; set; }

        public void AfterPostUpdated(int postId, string slug)
        {
            if (FailAfterPostUpdated)
                throw new InvalidOperationException($"Injected failure after updating post {slug} ({postId}).");
        }

        public void AfterEventInserted(int postId, string slug)
        {
            if (FailAfterEventInserted)
                throw new InvalidOperationException($"Injected failure after inserting event for post {slug} ({postId}).");
        }
    }

    private sealed class NullKernelLogger : ILogger<HttpKernel>
    {
        public static readonly NullKernelLogger Instance = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
