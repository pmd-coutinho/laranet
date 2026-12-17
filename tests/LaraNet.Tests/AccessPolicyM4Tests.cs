extern alias Sample;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using AuthorAuthenticationMiddleware = Sample::Publishing.App.App.Http.Middleware.AuthorAuthenticationMiddleware;
using CorrelationIdMiddleware = Sample::Publishing.App.App.Http.Middleware.CorrelationIdMiddleware;
using DraftEditPolicy = Sample::Publishing.App.App.Policies.DraftEditPolicy;

namespace LaraNet.Tests;

public sealed class AccessPolicyM4UnitTests
{
    [Fact]
    public void AuthorTokenAuthenticator_ValidatesAndRejectsExpectedInputs()
    {
        var auth = new AuthorTokenAuthenticator();

        foreach (var seed in PostDatabaseInitializer.CanonicalSeedAuthors)
        {
            var token = auth.CreateToken(seed.Id);
            var res = auth.Authenticate($"Bearer {token}");
            Assert.True(res.IsAuthenticated);
            Assert.Equal(AuthorAuthFailure.None, res.Failure);
            Assert.NotNull(res.Author);
            Assert.Equal(seed.Id, res.Author!.Id);
            Assert.Equal(seed.Name, res.Author.Name);
            Assert.Equal(seed.Email, res.Author.Email);
            Assert.Equal(seed.Id.ToString(CultureInfo.InvariantCulture), res.Author.IdText);

            // Case-insensitive Bearer scheme
            var lower = auth.Authenticate($"bearer {token}");
            Assert.True(lower.IsAuthenticated);
            Assert.Same(res.Author, lower.Author);
        }

        // Missing
        Assert.Equal(AuthorAuthFailure.Missing, auth.Authenticate(null).Failure);
        Assert.Equal(AuthorAuthFailure.Missing, auth.Authenticate("").Failure);
        Assert.Equal(AuthorAuthFailure.Missing, auth.Authenticate("   ").Failure);

        // Invalid formats / signatures / unknown author
        var validToken1 = auth.CreateToken(1);
        var tampered = validToken1[..^1] + (validToken1[^1] == '0' ? '1' : '0');
        var leadingZeroSig = validToken1[(validToken1.LastIndexOf('.') + 1)..];
        var otherKeyAuth = new AuthorTokenAuthenticator("different-signing-key");
        var wrongKeyToken = otherKeyAuth.CreateToken(1);
        var unknownAuthorToken = auth.CreateToken(999);

        foreach (var bad in new[]
        {
            "Basic abcdef",
            "Bearer",
            "Bearer ",
            "Bearer not-a-token",
            "Bearer v2.1." + new string('a', 64),
            "Bearer v1.abc." + new string('a', 64),
            $"Bearer v1.01.{leadingZeroSig}",
            "Bearer v1.1.short",
            "Bearer v1.1." + new string('z', 64),
            $"Bearer {tampered}",
            $"Bearer {wrongKeyToken}",
            $"Bearer {unknownAuthorToken}"
        })
        {
            var res = auth.Authenticate(bad);
            Assert.False(res.IsAuthenticated);
            Assert.Equal(AuthorAuthFailure.Invalid, res.Failure);
            Assert.Null(res.Author);
        }
    }

    [Fact]
    public void DraftEditPolicy_AndAuthorizer_EnforceOwnershipAndDraftState()
    {
        var services = new ServiceCollection();
        services.AddAuthorizer();
        services.AddPolicy<AuthenticatedAuthor, EditablePost, DraftEditPolicy>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IAuthorizer>();

        var ada = new AuthenticatedAuthor(1, "Ada Lovelace", "ada@laranet.dev");
        var grace = new AuthenticatedAuthor(2, "Grace Hopper", "grace@laranet.dev");
        var adaDraft = new EditablePost(10, "draft-welcome", "Title", "Body", PostStatus.Draft, AuthorId: 1);
        var adaPublished = new EditablePost(11, "hello-laranet", "Title", "Body", PostStatus.Published, AuthorId: 1);

        var ownerDraft = authorizer.Authorize(ada, adaDraft, PostAbilities.EditDraft);
        Assert.True(ownerDraft.IsAllowed);
        Assert.Equal(200, ownerDraft.StatusCode);

        var otherDraft = authorizer.Authorize(grace, adaDraft, PostAbilities.EditDraft);
        Assert.False(otherDraft.IsAllowed);
        Assert.Equal(403, otherDraft.StatusCode);
        Assert.Equal(DraftEditPolicy.NotOwnerReason, otherDraft.Reason);

        var ownerPublished = authorizer.Authorize(ada, adaPublished, PostAbilities.EditDraft);
        Assert.False(ownerPublished.IsAllowed);
        Assert.Equal(409, ownerPublished.StatusCode);
        Assert.Equal(DraftEditPolicy.AlreadyPublishedReason, ownerPublished.Reason);

        var otherPublished = authorizer.Authorize(grace, adaPublished, PostAbilities.EditDraft);
        Assert.False(otherPublished.IsAllowed);
        Assert.Equal(403, otherPublished.StatusCode);
        Assert.Equal(DraftEditPolicy.NotOwnerReason, otherPublished.Reason);

        var unknownAbility = authorizer.Authorize(ada, adaDraft, "post.delete");
        Assert.False(unknownAbility.IsAllowed);
        Assert.Equal(403, unknownAbility.StatusCode);
    }

    [Fact]
    public void UpdatePostRequest_ValidatesTitleAndBodyRules()
    {
        Assert.Null(new UpdatePostRequest("Valid Title", "Valid Body").Validate());
        Assert.Null(new UpdatePostRequest("Valid Title", "").Validate());
        Assert.Null(new UpdatePostRequest(string.Concat(Enumerable.Repeat("🚀", 200)), "Body").Validate());

        var blank = new UpdatePostRequest("   ", "Body").Validate();
        Assert.NotNull(blank);
        Assert.Contains("title", blank!.Keys);
        Assert.DoesNotContain("body", blank.Keys);

        var tooLong = new UpdatePostRequest(new string('a', 201), "Body").Validate();
        Assert.NotNull(tooLong);
        Assert.Contains("title", tooLong!.Keys);

        var nullChars = new UpdatePostRequest("Bad\0Title", "Bad\0Body").Validate();
        Assert.NotNull(nullChars);
        Assert.Contains("title", nullChars!.Keys);
        Assert.Contains("body", nullChars.Keys);

        var nullBody = new UpdatePostRequest("Title", null!).Validate();
        Assert.NotNull(nullBody);
        Assert.Contains("body", nullBody!.Keys);
    }

    [Fact]
    public void FrozenResponse_NeverMutatesAcrossRequests_IncludingOverflowHeaders()
    {
        var frozen = Response.Json(new ErrorResponse("Authentication required."), PublishingJsonContext.Default.ErrorResponse, 401)
            .WithHeader("WWW-Authenticate", "Bearer")
            .Freeze();

        var r1 = frozen
            .WithHeader("X-Correlation-Id", "corr-1")
            .WithHeader("X-H2", "v1-2")
            .WithHeader("X-H3", "v1-3")
            .WithHeader("X-H4", "v1-4");

        var r2 = frozen
            .WithHeader("X-Correlation-Id", "corr-2")
            .WithHeader("X-H2", "v2-2")
            .WithHeader("X-H3", "v2-3")
            .WithHeader("X-H4", "v2-4");

        Assert.Null(frozen.GetHeader("X-Correlation-Id"));
        Assert.Null(frozen.GetHeader("X-H4"));
        Assert.Equal("Bearer", frozen.GetHeader("WWW-Authenticate"));

        Assert.Equal("corr-1", r1.GetHeader("X-Correlation-Id"));
        Assert.Equal("v1-4", r1.GetHeader("X-H4"));
        Assert.Equal("Bearer", r1.GetHeader("WWW-Authenticate"));

        Assert.Equal("corr-2", r2.GetHeader("X-Correlation-Id"));
        Assert.Equal("v2-4", r2.GetHeader("X-H4"));
        Assert.Equal("Bearer", r2.GetHeader("WWW-Authenticate"));
    }

    [Fact]
    public async Task InMemoryHostDoesNotExposeDraftEditEndpoint()
    {
        await using var app = Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(null)))
            .WithRoutes(routes => routes.Load<ApiRoutes>())
            .Build();

        var req = Request.Create(
            "PUT",
            "/api/v1/posts/draft-welcome",
            """{"title":"New","body":"Body"}""",
            new Dictionary<string, string>
            {
                ["Authorization"] = $"Bearer {AuthorTokens.ForAuthor(1)}",
                ["Content-Type"] = "application/json"
            });

        var resp = await app.Kernel.HandleAsync(req, CancellationToken.None);
        Assert.Equal(405, resp.StatusCode);
        Assert.Equal("GET, HEAD", resp.GetHeader("Allow"));
    }

    [Fact]
    public async Task CorrelationIdMiddleware_SanitizesInvalidAndControlCharHeaders()
    {
        var mw = new CorrelationIdMiddleware();
        foreach (var badHeader in new[]
        {
            "",
            "   ",
            "has space",
            "bad\r\ninjected",
            "bad\x01ctrl",
            new string('a', 129)
        })
        {
            var req = Request.Create(
                "GET",
                "/test",
                headers: new Dictionary<string, string> { ["X-Correlation-Id"] = badHeader });

            var resp = await mw.HandleAsync(req, static _ => ValueTask.FromResult(Response.Text("ok")));
            Assert.Equal("req-default", resp.GetHeader("X-Correlation-Id"));
            Assert.Equal("req-default", req.GetItem<string>("CorrelationId"));
        }

        var validReq = Request.Create(
            "GET",
            "/test",
            headers: new Dictionary<string, string> { ["X-Correlation-Id"] = "valid-corr_123" });
        var validResp = await mw.HandleAsync(validReq, static _ => ValueTask.FromResult(Response.Text("ok")));
        Assert.Equal("valid-corr_123", validResp.GetHeader("X-Correlation-Id"));
        Assert.Equal("valid-corr_123", validReq.GetItem<string>("CorrelationId"));
    }
}

[Collection("PostgresM1")]
public sealed class AccessPolicyM4Tests : IAsyncLifetime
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
        SqlCaptureInterceptor? sqlCapture = null,
        Action<IServiceCollection>? configureServices = null,
        Action<LaraNet.Core.Routing.IRouter>? configureExtraRoutes = null,
        int maxPoolSize = 16)
    {
        return Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(
                TestConnectionString,
                maxPoolSize,
                sqlCapture is null ? null : opt => opt.AddInterceptors(sqlCapture))))
            .WithServices(s =>
            {
                s.AddSingleton(new AuthorTokenAuthenticator());
                s.AddSingleton<ILogger<HttpKernel>>(NullKernelLogger.Instance);
                configureServices?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router =>
            {
                ApiRoutes.Define(router, useDataHelpers: false);
                configureExtraRoutes?.Invoke(router);
            }))
            .Build();
    }

    [Fact]
    public async Task PermissionContract_EnforcesAllCasesWithExactSqlCountsAndZeroWritesOnDenial()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var sql = new SqlCaptureInterceptor();
        await using var app = BuildApp(sqlCapture: sql);

        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);
        try
        {
            await WaitForHealthAsync(port, serverTask);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var tokenAda = AuthorTokens.ForAuthor(1);
            var tokenGrace = AuthorTokens.ForAuthor(2);
            var tampered = tokenAda[..^1] + (tokenAda[^1] == '0' ? '1' : '0');

            // 1. Anonymous -> 401, 0 SQL
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Anon","body":"Body"}""", null, "c-anon"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
                Assert.Equal("c-anon", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.False(resp.Headers.Contains("X-Author-Id"));
                Assert.Contains(resp.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
                AssertJsonEquals("""{"error":"Authentication required."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // 2. Invalid token -> 401, 0 SQL
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Bad","body":"Body"}""", tampered, "c-bad-tok"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
                Assert.Equal("c-bad-tok", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.False(resp.Headers.Contains("X-Author-Id"));
                AssertJsonEquals("""{"error":"Invalid authentication token."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // 3. Malformed JSON -> 400, 0 SQL
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Broken","body":""", tokenAda, "c-400"))
            {
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                Assert.Equal("c-400", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"error":"Invalid JSON request payload."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // 4. Unsupported media type -> 415, 0 SQL
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Plain","body":"Body"}""", tokenAda, "c-415", "text/plain"))
            {
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, resp.StatusCode);
                Assert.Equal("c-415", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"error":"Expected a JSON content type."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // 5. Invalid fields -> 422, 0 SQL
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"  ","body":"Body"}""", tokenAda, "c-422"))
            {
                Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
                Assert.Equal("c-422", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"errors":{"title":["A title is required."]}}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // 5b. Additional HTTP edge cases (empty body, JSON null, trailing JSON, wrong field type, bad auth headers, invalid X-Correlation-Id) — all 0 SQL
            foreach (var badBody in new[]
            {
                "",
                "null",
                "{} {}",
                """{"title":123,"body":"x"}"""
            })
            {
                sql.Reset();
                using var resp = await SendPutAsync(client, "draft-welcome", badBody, tokenAda, "c-edge-400");
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                Assert.Equal("c-edge-400", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"error":"Invalid JSON request payload."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            foreach (var rawAuthHeader in new[] { "Bearer ", "Basic dXNlcjpwYXNz" })
            {
                sql.Reset();
                using var rawReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/posts/draft-welcome")
                {
                    Content = new StringContent("""{"title":"T","body":"B"}""", Encoding.UTF8, "application/json")
                };
                rawReq.Headers.TryAddWithoutValidation("Authorization", rawAuthHeader);
                rawReq.Headers.Add("X-Correlation-Id", "c-edge-401");
                using var resp = await client.SendAsync(rawReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
                Assert.Equal("c-edge-401", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.False(resp.Headers.Contains("X-Author-Id"));
                AssertJsonEquals("""{"error":"Invalid authentication token."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // Invalid X-Correlation-Id over live Kestrel (spaces / >128 chars) must be sanitized to "req-default" without 500
            foreach (var invalidCorr in new[] { "has spaces", new string('x', 129) })
            {
                sql.Reset();
                using var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Anon","body":"B"}""", null, invalidCorr);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
                Assert.Equal("req-default", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal(0, sql.ExecutedCount);
            }

            // 6. Missing post -> 404, 1 SQL read, 0 writes
            sql.Reset();
            using (var resp = await SendPutAsync(client, "does-not-exist-m4", """{"title":"Missing","body":"Body"}""", tokenAda, "c-404"))
            {
                Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
                Assert.Equal("c-404", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                Assert.Equal("Not Found", await resp.Content.ReadAsStringAsync());
                Assert.Equal(1, sql.ExecutedCount);
                AssertZeroWriteSql(sql);
            }

            // 7. Other author editing draft-welcome (owner=1, caller=2) -> 403, 1 SQL read, 0 writes
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Hijacked","body":"Nope"}""", tokenGrace, "c-403-draft"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("c-403-draft", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("2", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"error":"Only the post author can edit this draft."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(1, sql.ExecutedCount);
                AssertZeroWriteSql(sql);
            }

            // 8. Owner editing published post hello-laranet (owner=1, caller=1) -> 409, 1 SQL read, 0 writes
            sql.Reset();
            using (var resp = await SendPutAsync(client, "hello-laranet", """{"title":"Mutate Published","body":"Nope"}""", tokenAda, "c-409-pub"))
            {
                Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
                Assert.Equal("c-409-pub", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"error":"Published posts cannot be edited."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(1, sql.ExecutedCount);
                AssertZeroWriteSql(sql);
            }

            // 9. Non-owner editing published post hello-laranet (owner=1, caller=2) -> 403, 1 SQL read, 0 writes
            sql.Reset();
            using (var resp = await SendPutAsync(client, "hello-laranet", """{"title":"Other Published","body":"Nope"}""", tokenGrace, "c-403-pub"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("c-403-pub", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("2", resp.Headers.GetValues("X-Author-Id").Single());
                AssertJsonEquals("""{"error":"Only the post author can edit this draft."}""", await resp.Content.ReadAsStringAsync());
                Assert.Equal(1, sql.ExecutedCount);
                AssertZeroWriteSql(sql);
            }

            // 10. Owner editing draft-welcome (owner=1, caller=1) -> 200, 2 SQL (SELECT + conditional UPDATE)
            sql.Reset();
            using (var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Revised Draft","body":"Updated content by Ada"}""", tokenAda, "c-200"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("c-200", resp.Headers.GetValues("X-Correlation-Id").Single());
                Assert.Equal("1", resp.Headers.GetValues("X-Author-Id").Single());
                var post = await resp.Content.ReadFromJsonAsync<Post>();
                Assert.NotNull(post);
                Assert.Equal("draft-welcome", post!.Slug);
                Assert.Equal("Revised Draft", post.Title);
                Assert.Equal("Updated content by Ada", post.Body);
                Assert.Equal(PostStatus.Draft, post.Status);
                Assert.Equal(2, sql.ExecutedCount);
            }

            // Fresh-scope DB readback verifies persistence and untouched rows
            var dbOptions = new DbContextOptionsBuilder<PublishingDbContext>().UseNpgsql(TestConnectionString).Options;
            await using var freshDb = new PublishingDbContext(dbOptions);
            var persistedDraft = await freshDb.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-welcome");
            Assert.Equal("Revised Draft", persistedDraft.Title);
            Assert.Equal("Updated content by Ada", persistedDraft.Body);
            Assert.Equal(PostStatus.Draft, persistedDraft.Status);
            Assert.Equal(1, persistedDraft.AuthorId);

            var persistedPub = await freshDb.Posts.AsNoTracking().SingleAsync(p => p.Slug == "hello-laranet");
            Assert.Equal("Hello LaraNet", persistedPub.Title);
            Assert.Equal(PostStatus.Published, persistedPub.Status);
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    [Fact]
    public async Task ConcurrentPublishAndEditRace_PreservesStateConsistency()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        await using var app = BuildApp();

        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);
        try
        {
            await WaitForHealthAsync(port, serverTask);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var tokenAda = AuthorTokens.ForAuthor(1);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var publishTask = Task.Run(async () =>
            {
                await gate.Task;
                using var resp = await client.PostAsync("/api/v1/posts/draft-welcome/publish", null);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                return await resp.Content.ReadFromJsonAsync(PublishingJsonContext.Default.PublishPostResponse);
            });

            var editTask = Task.Run(async () =>
            {
                await gate.Task;
                using var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Race Edit","body":"Race Body"}""", tokenAda, "race-edit");
                return resp.StatusCode;
            });

            gate.SetResult();
            var published = await publishTask;
            var editStatus = await editTask;

            Assert.NotNull(published);
            Assert.True(editStatus is HttpStatusCode.OK or HttpStatusCode.Conflict,
                $"Expected edit to either commit before publish (200) or be rejected as conflict (409), got {editStatus}.");

            // Regardless of ordering, post is now published and any subsequent edit MUST return 409
            using var afterEdit = await SendPutAsync(client, "draft-welcome", """{"title":"After Publish","body":"Must Fail"}""", tokenAda, "after-pub");
            Assert.Equal(HttpStatusCode.Conflict, afterEdit.StatusCode);

            var dbOptions = new DbContextOptionsBuilder<PublishingDbContext>().UseNpgsql(TestConnectionString).Options;
            await using var freshDb = new PublishingDbContext(dbOptions);
            var finalPost = await freshDb.Posts.AsNoTracking().SingleAsync(p => p.Slug == "draft-welcome");
            Assert.Equal(PostStatus.Published, finalPost.Status);
            Assert.Equal(editStatus == HttpStatusCode.OK ? "Race Edit" : "Draft Welcome", finalPost.Title);
            Assert.Equal(finalPost.Title, published.Post.Title);
            Assert.Equal(finalPost.Body, published.Post.Body);
            var notification = await freshDb.PostNotifications.AsNoTracking().SingleAsync();
            Assert.Equal(finalPost.Title, notification.PostTitle);
            Assert.Equal(published.Notification!.EventId, notification.EventId);
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    [Fact]
    public async Task InterleavedMultiUserIsolation_OverReusedKeepAliveConnections_ZeroStateLeakage()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(TestConnectionString, 30, "iso-draft");

        var scopeMetrics = new ScopeLifecycleMetrics();
        var cancelEnteredCount = 0;
        var cancelObservedCount = 0;
        var deterministicCancelSignals = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        await using var app = BuildApp(
            configureServices: s =>
            {
                s.AddSingleton(scopeMetrics);
                s.AddScoped<RequestScopeTracker>();
            },
            configureExtraRoutes: router =>
            {
                router.Prefix("_test")
                    .Middleware<CorrelationIdMiddleware>()
                    .Middleware<AuthorAuthenticationMiddleware>()
                    .Group(iso =>
                    {
                        iso.Get("iso-async", async (services, request) =>
                        {
                            var author = request.GetUser<AuthenticatedAuthor>()!;
                            var corr = request.GetItem<string>("CorrelationId")!;
                            var tracker = services.GetRequiredService<RequestScopeTracker>();
                            var tag = request.Header("X-Test-Tag") ?? "none";

                            // Populate 3 extra items to exercise Request._overflowItems (slots 0 & 1 are CorrelationId + User)
                            request.SetItem("Overflow1", $"{corr}-ov1");
                            request.SetItem("Overflow2", $"{author.IdText}-ov2");
                            request.SetItem("Overflow3", tag);

                            await Task.Delay(Random.Shared.Next(1, 6), request.Aborted).ConfigureAwait(false);

                            // Re-read everything after async suspension to verify zero cross-request corruption
                            var afterAuthor = request.GetUser<AuthenticatedAuthor>()!;
                            var afterCorr = request.GetItem<string>("CorrelationId")!;
                            var ov1 = request.GetItem<string>("Overflow1")!;
                            var ov2 = request.GetItem<string>("Overflow2")!;
                            var ov3 = request.GetItem<string>("Overflow3")!;
                            var afterTracker = request.Services.GetRequiredService<RequestScopeTracker>();

                            if (!ReferenceEquals(tracker, afterTracker))
                                throw new InvalidOperationException("Scoped service instance changed across await.");

                            var payload = $"{{\"authorId\":{afterAuthor.Id},\"corr\":\"{afterCorr}\",\"ov1\":\"{ov1}\",\"ov2\":\"{ov2}\",\"ov3\":\"{ov3}\",\"scopeId\":\"{afterTracker.InstanceId:N}\"}}";
                            return Response.Text(payload, 200).WithHeader("X-Test-Echo", tag);
                        });

                        iso.Get("iso-throw", async (services, request) =>
                        {
                            _ = services.GetRequiredService<RequestScopeTracker>();
                            request.SetItem("Overflow1", "poison-1");
                            request.SetItem("Overflow2", "poison-2");
                            request.SetItem("Overflow3", "poison-3");
                            await Task.Yield();
                            throw new InvalidOperationException("Intentional M4 isolation failure");
                        });

                        iso.Get("iso-cancel", async (services, request) =>
                        {
                            _ = services.GetRequiredService<RequestScopeTracker>();
                            request.SetItem("Overflow1", "cancel-poison-1");
                            request.SetItem("Overflow2", "cancel-poison-2");
                            Interlocked.Increment(ref cancelEnteredCount);
                            var corr = request.GetItem<string>("CorrelationId");
                            if (corr is not null && deterministicCancelSignals.TryGetValue(corr, out var entered))
                                entered.TrySetResult();
                            try
                            {
                                await Task.Delay(5_000, request.Aborted).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (request.Aborted.IsCancellationRequested)
                            {
                                Interlocked.Increment(ref cancelObservedCount);
                                throw;
                            }
                            return Response.Text("should-have-cancelled", 200);
                        });
                    });
            });

        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);
        try
        {
            await WaitForHealthAsync(port, serverTask);

            // Force aggressive HTTP/1.1 keep-alive connection reuse across all concurrent users
            using var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 2,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            using var client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var tokens = new[]
            {
                "",
                AuthorTokens.ForAuthor(1),
                AuthorTokens.ForAuthor(2),
                AuthorTokens.ForAuthor(3),
                AuthorTokens.ForAuthor(4),
                AuthorTokens.ForAuthor(5)
            };

            var seenScopeIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            var tasks = new List<Task>(120);

            for (var i = 1; i <= 120; i++)
            {
                var reqIndex = i;
                tasks.Add(Task.Run(async () =>
                {
                    var mode = reqIndex % 6;
                    var corr = $"iso-req-{reqIndex:D3}-m{mode}";

                    switch (mode)
                    {
                        case 0:
                        {
                            // Owner DB draft edit (200)
                            var draftIdx = (reqIndex % 30) + 1;
                            var ownerId = (draftIdx % 5) + 1;
                            var title = $"Iso Draft {reqIndex}";
                            using var resp = await SendPutAsync(client, $"iso-draft-{draftIdx:D6}", $"{{\"title\":\"{title}\",\"body\":\"Body {reqIndex}\"}}", tokens[ownerId], corr);
                            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                            Assert.Equal(corr, resp.Headers.GetValues("X-Correlation-Id").Single());
                            Assert.Equal(ownerId.ToString(CultureInfo.InvariantCulture), resp.Headers.GetValues("X-Author-Id").Single());
                            var post = await resp.Content.ReadFromJsonAsync<Post>();
                            Assert.NotNull(post);
                            Assert.Equal($"iso-draft-{draftIdx:D6}", post!.Slug);
                            Assert.Equal(title, post.Title);
                            break;
                        }
                        case 1:
                        {
                            // Other author denied (403)
                            var draftIdx = (reqIndex % 30) + 1;
                            var ownerId = (draftIdx % 5) + 1;
                            var otherId = (ownerId % 5) + 1;
                            using var resp = await SendPutAsync(client, $"iso-draft-{draftIdx:D6}", """{"title":"No","body":"No"}""", tokens[otherId], corr);
                            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                            Assert.Equal(corr, resp.Headers.GetValues("X-Correlation-Id").Single());
                            Assert.Equal(otherId.ToString(CultureInfo.InvariantCulture), resp.Headers.GetValues("X-Author-Id").Single());
                            break;
                        }
                        case 2:
                        {
                            // Anonymous denied (401)
                            using var resp = await SendPutAsync(client, "draft-welcome", """{"title":"Anon","body":"No"}""", null, corr);
                            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
                            Assert.Equal(corr, resp.Headers.GetValues("X-Correlation-Id").Single());
                            Assert.False(resp.Headers.Contains("X-Author-Id"));
                            break;
                        }
                        case 3:
                        {
                            // Async suspension + overflow items + unique scoped service instance
                            var authorId = (reqIndex % 5) + 1;
                            var tag = $"tag-{reqIndex}";
                            using var req = new HttpRequestMessage(HttpMethod.Get, "/_test/iso-async");
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens[authorId]);
                            req.Headers.Add("X-Correlation-Id", corr);
                            req.Headers.Add("X-Test-Tag", tag);
                            using var resp = await client.SendAsync(req);
                            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                            Assert.Equal(corr, resp.Headers.GetValues("X-Correlation-Id").Single());
                            Assert.Equal(authorId.ToString(CultureInfo.InvariantCulture), resp.Headers.GetValues("X-Author-Id").Single());
                            Assert.Equal(tag, resp.Headers.GetValues("X-Test-Echo").Single());

                            var doc = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!.AsObject();
                            Assert.Equal(authorId, doc["authorId"]!.GetValue<int>());
                            Assert.Equal(corr, doc["corr"]!.GetValue<string>());
                            Assert.Equal($"{corr}-ov1", doc["ov1"]!.GetValue<string>());
                            Assert.Equal($"{authorId}-ov2", doc["ov2"]!.GetValue<string>());
                            Assert.Equal(tag, doc["ov3"]!.GetValue<string>());
                            var scopeId = doc["scopeId"]!.GetValue<string>();
                            Assert.True(seenScopeIds.TryAdd(scopeId, 0), $"Scoped service ID '{scopeId}' was reused across requests!");
                            break;
                        }
                        case 4:
                        {
                            // Intentional unhandled exception (500) with unique correlation ID + poison overflow items
                            var authorId = (reqIndex % 5) + 1;
                            using var req = new HttpRequestMessage(HttpMethod.Get, "/_test/iso-throw");
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens[authorId]);
                            req.Headers.Add("X-Correlation-Id", corr);
                            using var resp = await client.SendAsync(req);
                            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
                            Assert.Equal(corr, resp.Headers.GetValues("X-Correlation-Id").Single());
                            Assert.False(resp.Headers.Contains("X-Author-Id"));
                            break;
                        }
                        default:
                        {
                            // Mid-flight client cancellation with poison overflow items
                            var authorId = (reqIndex % 5) + 1;
                            using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(15));
                            using var req = new HttpRequestMessage(HttpMethod.Get, "/_test/iso-cancel");
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens[authorId]);
                            req.Headers.Add("X-Correlation-Id", corr);
                            try
                            {
                                using var resp = await client.SendAsync(req, cancelCts.Token);
                                // Cancellation should have aborted the client call
                                Assert.NotEqual(HttpStatusCode.OK, resp.StatusCode);
                            }
                            catch (OperationCanceledException)
                            {
                                // Expected mid-flight cancellation
                            }
                            break;
                        }
                    }
                }));
            }

            await Task.WhenAll(tasks);

            // Deterministic mid-flight cancellations: wait until Kestrel enters the handler before aborting
            for (var c = 1; c <= 4; c++)
            {
                var corr = $"det-cancel-{c}";
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                deterministicCancelSignals[corr] = entered;
                using var cancelCts = new CancellationTokenSource();
                using var req = new HttpRequestMessage(HttpMethod.Get, "/_test/iso-cancel");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens[(c % 5) + 1]);
                req.Headers.Add("X-Correlation-Id", corr);

                var inFlight = client.SendAsync(req, cancelCts.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                cancelCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    using var _ = await inFlight;
                });
            }

            // Allow in-flight cancelled requests on Kestrel to finish unwinding and disposing their scopes
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while ((scopeMetrics.DisposedCount < scopeMetrics.CreatedCount || Volatile.Read(ref cancelObservedCount) < 4) &&
                   DateTime.UtcNow < deadline)
                await Task.Delay(20);

            Assert.True(Volatile.Read(ref cancelEnteredCount) >= 4, $"Expected >= 4 server-entered cancellations, got {cancelEnteredCount}.");
            Assert.True(Volatile.Read(ref cancelObservedCount) >= 4, $"Expected >= 4 server-observed cancellations, got {cancelObservedCount}.");
            Assert.True(scopeMetrics.CreatedCount >= 44);
            Assert.Equal(scopeMetrics.CreatedCount, scopeMetrics.DisposedCount);

            // Post-storm sanity check: pooled Request and reused connections remain clean
            using var finalResp = await SendPutAsync(client, "draft-roadmap", """{"title":"Post Storm","body":"Clean state"}""", tokens[2], "post-storm-corr");
            Assert.Equal(HttpStatusCode.OK, finalResp.StatusCode);
            Assert.Equal("post-storm-corr", finalResp.Headers.GetValues("X-Correlation-Id").Single());
            Assert.Equal("2", finalResp.Headers.GetValues("X-Author-Id").Single());
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    private static Task<HttpResponseMessage> SendPutAsync(
        HttpClient client,
        string slug,
        string body,
        string? bearerToken,
        string correlationId,
        string mediaType = "application/json")
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/posts/{slug}")
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };
        if (bearerToken is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Add("X-Correlation-Id", correlationId);
        return client.SendAsync(req);
    }

    private static void AssertJsonEquals(string expectedJson, string actualJson)
    {
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(expectedJson), JsonNode.Parse(actualJson)),
            $"Expected JSON {expectedJson}, got {actualJson}");
    }

    private static void AssertZeroWriteSql(SqlCaptureInterceptor sql)
    {
        foreach (var cmd in sql.NormalizedCommands)
        {
            Assert.DoesNotContain("UPDATE ", cmd, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("INSERT ", cmd, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DELETE ", cmd, StringComparison.OrdinalIgnoreCase);
        }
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

    private sealed class ScopeLifecycleMetrics
    {
        private int _created;
        private int _disposed;
        public int CreatedCount => Volatile.Read(ref _created);
        public int DisposedCount => Volatile.Read(ref _disposed);
        public void OnCreated() => Interlocked.Increment(ref _created);
        public void OnDisposed() => Interlocked.Increment(ref _disposed);
    }

    private sealed class RequestScopeTracker : IAsyncDisposable
    {
        private readonly ScopeLifecycleMetrics _metrics;
        public Guid InstanceId { get; } = Guid.NewGuid();

        public RequestScopeTracker(ScopeLifecycleMetrics metrics)
        {
            _metrics = metrics;
            _metrics.OnCreated();
        }

        public ValueTask DisposeAsync()
        {
            _metrics.OnDisposed();
            return ValueTask.CompletedTask;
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
