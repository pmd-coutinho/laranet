using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Post))]
[JsonSerializable(typeof(CreatePostRequest))]
[JsonSerializable(typeof(ErrorResponse))]
internal sealed partial class TestM1JsonContext : JsonSerializerContext;

public sealed class TestDbPostBinder(IPostStore posts) : IRouteModelBinder<Post, string>
{
    public ValueTask<Post?> BindAsync(string slug, CancellationToken ct = default)
        => posts.FindBySlugAsync(slug, ct);
}

/// <summary>
/// Tests that map every generated route of this assembly must register what every route resolves,
/// because Build() checks it. These are the services of routes the tests do not call.
/// </summary>
internal static class UnusedRouteServices
{
    public static void Register(IServiceCollection services)
    {
        services.AddScoped<IPostStore>(static _ => throw new NotSupportedException("Not used by this test."));
        services.AddRouteModelBinder<Post, string, TestDbPostBinder>();
        services.AddSingleton<M61Docs>();
        services.AddSingleton<IssueTracker.Domain.IIssueStore>(static _ => throw new NotSupportedException("Not used by this test."));
    }
}

public sealed class TestM1PostController
{
    private static readonly ErrorResponse DuplicateSlugError = new("Post slug already exists.");

    [Get("/m1/posts/{post}")]
    public Response Show(Post post)
        => Response.Json(post, TestM1JsonContext.Default.Post);

    [Post("/m1/posts")]
    public async Task<Response> Store([FromBody] CreatePostRequest payload, IPostStore posts, CancellationToken ct)
    {
        var result = await posts.CreateDraftAsync(payload, ct).ConfigureAwait(false);
        return result.IsConflict
            ? Response.Json(DuplicateSlugError, TestM1JsonContext.Default.ErrorResponse, statusCode: 409)
            : Response.Json(result.Post!, TestM1JsonContext.Default.Post, statusCode: 201);
    }
}

internal sealed class ScopeDisposalProbe
{
    private int _created;
    private int _disposed;

    public int Created => Volatile.Read(ref _created);
    public int Disposed => Volatile.Read(ref _disposed);

    public void OnCreated() => Interlocked.Increment(ref _created);
    public void OnDisposed() => Interlocked.Increment(ref _disposed);
}

internal sealed class ScopedDisposalTracker : IAsyncDisposable
{
    private readonly ScopeDisposalProbe _probe;

    public ScopedDisposalTracker(ScopeDisposalProbe probe)
    {
        _probe = probe;
        _probe.OnCreated();
    }

    public ValueTask DisposeAsync()
    {
        _probe.OnDisposed();
        return ValueTask.CompletedTask;
    }
}

internal sealed class ScopeTrackingMiddleware : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        _ = request.Services.GetRequiredService<ScopedDisposalTracker>();
        return next(request);
    }
}

[CollectionDefinition("PostgresM1", DisableParallelization = true)]
public sealed class PostgresM1Collection;

[Collection("PostgresM1")]
public sealed class PersistentPostsM1Tests : IAsyncLifetime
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

    [Fact]
    public async Task MigrationHasNoPendingModelChangesAndRepeatableSeedIsIdempotent()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var options = new DbContextOptionsBuilder<PublishingDbContext>()
            .UseNpgsql(TestConnectionString)
            .Options;

        await using (var db = new PublishingDbContext(options))
        {
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(PostDatabaseInitializer.CanonicalSeedPosts.Count, await db.Posts.CountAsync());
        }

        // Running migrate + seed a second time must be idempotent
        await PostDatabaseInitializer.MigrateAndSeedAsync(TestConnectionString);

        await using (var db = new PublishingDbContext(options))
        {
            Assert.Equal(PostDatabaseInitializer.CanonicalSeedPosts.Count, await db.Posts.CountAsync());
            var hello = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "hello-laranet");
            Assert.Equal("Hello LaraNet", hello.Title);
            Assert.Equal(PostStatus.Published, hello.Status);
        }

        // Verify unique index ix_posts_slug exists in PostgreSQL
        await using var conn = new NpgsqlConnection(TestConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'posts' AND indexname = 'ix_posts_slug';",
            conn);
        var indexDef = (string?)await cmd.ExecuteScalarAsync();
        Assert.NotNull(indexDef);
        Assert.Contains("UNIQUE INDEX", indexDef, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LookupIssuesExactlyOneSqlQueryForHitAndMiss()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        var counter = new QueryCountInterceptor();

        await using var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddPublishingData(
                    TestConnectionString,
                    maxPoolSize: 8,
                    configureDbContext: opt => opt.AddInterceptors(counter));
                s.AddRouteModelBinder<Post, string, TestDbPostBinder>();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/m1/posts/{post}", GeneratedDispatchers.TestM1PostController_Show);
            }))
            .Build();

        // Warm up EF query compilation once before counting? Even without warmup, EF executes 1 SQL query!
        counter.Reset();
        var hitReq = Request.Create("GET", "/m1/posts/hello-laranet");
        var hitRes = await app.Kernel.HandleAsync(hitReq, CancellationToken.None);
        Assert.Equal(200, hitRes.StatusCode);
        var post = Assert.IsType<Post>(hitRes.JsonPayload);
        Assert.Equal("hello-laranet", post.Slug);
        Assert.Equal(1, counter.ExecutedCount);

        counter.Reset();
        var missReq = Request.Create("GET", "/m1/posts/does-not-exist-slug");
        var missRes = await app.Kernel.HandleAsync(missReq, CancellationToken.None);
        Assert.Equal(404, missRes.StatusCode);
        Assert.Equal(1, counter.ExecutedCount);
    }

    [Fact]
    public async Task CreateDraftReturns201ReadsBackInFreshScopeAndHandlesSimultaneousDuplicateSlug()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        await using var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddPublishingData(TestConnectionString, maxPoolSize: 16);
                s.AddRouteModelBinder<Post, string, TestDbPostBinder>();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/m1/posts/{post}", GeneratedDispatchers.TestM1PostController_Show);
                router.Post("/m1/posts", GeneratedDispatchers.TestM1PostController_Store);
            }))
            .Build();

        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);
        await WaitForServerAsync(port);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. Create a draft -> 201 Created
            var createBody = """{"slug":"my-first-draft","title":"My First Draft","body":"Persisted in PostgreSQL."}""";
            using var createResp = await client.PostAsync("/m1/posts", new StringContent(createBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<Post>();
            Assert.NotNull(created);
            Assert.True(created!.Id > 0);
            Assert.Equal("my-first-draft", created.Slug);
            Assert.Equal("My First Draft", created.Title);
            Assert.Equal("Persisted in PostgreSQL.", created.Body);
            Assert.Equal(PostStatus.Draft, created.Status);

            // 2. Read back in a fresh HTTP request & fresh EF DbContext scope
            using var getResp = await client.GetAsync("/m1/posts/my-first-draft");
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            var fetched = await getResp.Content.ReadFromJsonAsync<Post>();
            Assert.Equal(created, fetched);

            await using (var verifyScope = app.Services.CreateAsyncScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<PublishingDbContext>();
                var entity = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == "my-first-draft");
                Assert.Equal(created.Id, entity.Id);
                Assert.Equal(PostStatus.Draft, entity.Status);
            }

            // 3. Two simultaneous creates for the same slug -> exactly one 201, one 409, and one DB row
            const string raceSlug = "simultaneous-race-slug";
            var raceJson = $$"""{"slug":"{{raceSlug}}","title":"Race Draft","body":"Concurrent create test"}""";
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<(HttpStatusCode Status, string Body)> SendRaceAsync()
            {
                await startGate.Task;
                using var content = new StringContent(raceJson, Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync("/m1/posts", content);
                return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
            }

            var t1 = SendRaceAsync();
            var t2 = SendRaceAsync();
            startGate.SetResult();
            var outcomes = await Task.WhenAll(t1, t2);

            Assert.Single(outcomes, o => o.Status == HttpStatusCode.Created);
            var conflict = Assert.Single(outcomes, o => o.Status == HttpStatusCode.Conflict);
            Assert.Contains("Post slug already exists.", conflict.Body);

            await using (var verifyScope = app.Services.CreateAsyncScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<PublishingDbContext>();
                var rowCount = await db.Posts.AsNoTracking().CountAsync(p => p.Slug == raceSlug);
                Assert.Equal(1, rowCount);
            }
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    [Fact]
    public async Task CancellingInFlightLookupReleasesScopeAndReturnsConnectionToPool()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        var probe = new ScopeDisposalProbe();

        // Use MaxPoolSize = 1 so any leaked or poisoned connection immediately deadlocks subsequent requests!
        await using var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddSingleton(probe);
                s.AddScoped<ScopedDisposalTracker>();
                s.AddPublishingData(TestConnectionString, maxPoolSize: 1, timeoutSeconds: 5);
                s.AddRouteModelBinder<Post, string, TestDbPostBinder>();
            })
            .WithMiddleware(mw => mw.UseSingleton<ScopeTrackingMiddleware>())
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/m1/posts/{post}", GeneratedDispatchers.TestM1PostController_Show);
            }))
            .Build();

        var port = TestPorts.Free();
        using var serverCts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, serverCts.Token);
        await WaitForServerAsync(port);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Warm up once so the single pooled connection is established
            using (var warmup = await client.GetAsync("/m1/posts/hello-laranet"))
            {
                Assert.Equal(HttpStatusCode.OK, warmup.StatusCode);
            }

            // Hold an ACCESS EXCLUSIVE lock on posts in a separate connection to stall the server's SELECT in real async I/O
            await using (var lockConn = new NpgsqlConnection(TestConnectionString))
            {
                await lockConn.OpenAsync();
                await using var tx = await lockConn.BeginTransactionAsync();
                await using (var lockCmd = new NpgsqlCommand("LOCK TABLE posts IN ACCESS EXCLUSIVE MODE;", lockConn, tx))
                {
                    await lockCmd.ExecuteNonQueryAsync();
                }

                var countBefore = probe.Created;
                using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var lookup = client.GetAsync("/m1/posts/hello-laranet", cancelCts.Token);
                await PostDatabaseInitializer.WaitForPostReaderAsync(tx, blocked: true);
                Assert.Equal(countBefore + 1, probe.Created);

                cancelCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);

                // Releasing the lock first would let a lookup that ignored cancellation finish.
                await PostDatabaseInitializer.WaitForPostReaderAsync(tx, blocked: false);
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (probe.Disposed < probe.Created && DateTime.UtcNow < deadline)
                    await Task.Delay(25);
                Assert.Equal(probe.Created, probe.Disposed);
                await tx.RollbackAsync();
            }

            // Subsequent requests must cleanly acquire the single connection from the pool
            for (var i = 0; i < 5; i++)
            {
                using var followUpCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var resp = await client.GetAsync("/m1/posts/hello-laranet", followUpCts.Token);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var post = await resp.Content.ReadFromJsonAsync<Post>(cancellationToken: followUpCts.Token);
                Assert.Equal("hello-laranet", post!.Slug);
            }
        }
        finally
        {
            serverCts.Cancel();
            await serverTask;
        }
    }

    private static async Task WaitForServerAsync(int port)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                using var _ = await client.GetAsync("/m1/posts/hello-laranet");
                return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException($"Server on port {port} did not become ready.");
    }
}
