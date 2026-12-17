extern alias Sample;

using System.Text.Json.Nodes;
using IssueTracker.Domain;
using LaraNet.Core.Hosting;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Testing;
using LaraNet.Testing.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;

namespace LaraNet.Tests.Testing.Adoption;

/// <summary>
/// M19 adoption: JSON API tests rewritten with the testing helpers, in process, with the same assertions. Each test
/// names the one it rewrites.
/// </summary>
public sealed class ApiAdoptionM19Tests
{
    /// <summary>SourceGeneratorAndIntegrationTests.SourceGeneratedControllersWorkEndToEndOverRawKestrel</summary>
    /// <remarks>
    /// Not rewritten: the original's <c>/context</c> check, which asserts Kestrel's pooled <c>HttpContext</c> reuse, a
    /// property of the socket host (InProcessParityM19Tests covers the transport).
    /// </remarks>
    [Fact]
    public async Task SourceGeneratedControllersWorkEndToEnd()
    {
        await using var app = TestApplication.Create(Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddScoped<ITestRepo, InMemoryTestRepo>();
                s.AddRouteModelBinder<TestPost, string, InMemoryTestPostBinder>();
                s.AddRouteModelBinder<TestPost, int, InMemoryTestPostBinder>();
                UnusedRouteServices.Register(s);
            })
            .WithRoutes(r => r.Map(GeneratedRouteRegistry.MapRoutes)));

        (await app.GetAsync("/health")).AssertOk().AssertContent("OK");
        (await app.GetAsync("/async")).AssertContent("async");
        (await app.GetJsonAsync("/items/77")).AssertOk().AssertExactJson("""{"id":77,"title":"Item-77"}""");
        var created = (await app.PostJsonAsync("/items", new JsonObject { ["title"] = "LaraNet" }))
            .AssertCreated().AssertHeader("X-Auth", "ok").AssertExactJson("""{"id":99,"title":"LaraNet"}""");
        Assert.Single(created.HeaderValues("X-Auth"));
        (await app.PostJsonAsync("/items", new JsonObject { ["title"] = "Nope" }, [new("X-Api-Key", "deny")])).AssertUnauthorized();
        (await app.GetAsync("/does-not-exist")).AssertNotFound();
    }

    private const string Typed = "/second/search";
    private const string ByHand = "/second/search-by-hand";

    private static TestApplication SecondConsumer() => TestApplication.Create(Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
            s.AddSingleton<SecondConsumerCalls>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Get(Typed, GeneratedDispatchers.SecondConsumerSearchController_Search);
            router.Get(ByHand, GeneratedDispatchers.SecondConsumerSearchController_SearchByHand);
        })));

    /// <summary>Both versions answer the same bytes. Returns the [FromQuery] version's answer.</summary>
    private static async Task<TestResponse> Both(TestApplication app, string query)
    {
        var suffix = query.Length == 0 ? "" : "?" + query;
        var typed = await app.GetAsync(Typed + suffix);
        var byHand = await app.GetAsync(ByHand + suffix);
        Assert.True(typed.StatusCode == byHand.StatusCode && typed.Content == byHand.Content,
            $"?{query}: [FromQuery] {typed.StatusCode} {typed.Content} but by hand {byHand.StatusCode} {byHand.Content}");
        return typed;
    }

    /// <summary>QueryBindingSecondConsumerTests.ValidQueriesSearchTheSeededIssues</summary>
    [Theory]
    [MemberData(nameof(QueryBindingSecondConsumerTests.Valid), MemberType = typeof(QueryBindingSecondConsumerTests))]
    public async Task ValidQueriesSearchTheSeededIssues(string query, string expected)
    {
        await using var app = SecondConsumer();
        (await Both(app, query)).AssertOk().AssertContent(expected);
    }

    /// <summary>QueryBindingSecondConsumerTests.CombinedErrorsFollowTheBinderOrderNotDeclarationOrder</summary>
    [Fact]
    public async Task CombinedErrorsFollowTheBinderOrderNotDeclarationOrder()
    {
        // Validate()'s keys come first, then binding errors. A hand parser has to merge the same way to match bytes,
        // which is why SPEC.md leaves key order out of this contract.
        await using var app = SecondConsumer();
        (await Both(app, "owner=abc&sort=x&page=0&per_page=")).AssertContent(
            """{"errors":{"q":["The q field is required."],"sort":["The sort must be one of: newest, oldest, priority."],"page":["The page must be an integer between 1 and 1000."],"owner":["The owner must be a positive integer."],"per_page":["The per_page must be an integer between 1 and 100."]}}""");
    }

    /// <summary>AccessPolicyM4Tests.InMemoryHostDoesNotExposeDraftEditEndpoint</summary>
    [Fact]
    public async Task InMemoryHostDoesNotExposeDraftEditEndpoint()
    {
        await using var app = TestApplication.Create(Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(null)))
            .WithRoutes(routes => routes.Load<ApiRoutes>()));
        (await app.WithToken(AuthorTokens.ForAuthor(1)).PutJsonAsync("/api/v1/posts/draft-welcome", new JsonObject { ["title"] = "New", ["body"] = "Body" }))
            .AssertStatus(405);
    }

    /// <summary>MiddlewareAndKernelTests.KernelCatchesUnhandledExceptionsAndReturns500</summary>
    [Fact]
    public async Task KernelCatchesUnhandledExceptionsAndReturns500()
    {
        await using var app = TestApplication.Create(Application.Configure()
            .WithRoutes(routes => routes.Map(r => r.Get("/boom", static (_, _) => throw new InvalidOperationException("kaboom")))));
        (await app.GetAsync("/boom")).AssertInternalServerError();
    }

    /// <summary>PersistentPostsM1Tests.CreateDraftReturns201ReadsBackInFreshScopeAndHandlesSimultaneousDuplicateSlug</summary>
    [Fact]
    public async Task CreateDraftReturns201ReadsBackInFreshScopeAndHandlesSimultaneousDuplicateSlug()
    {
        await using var database = await RefreshDatabase.CreateAsync(PublishingDatabase.Options());
        await using var app = TestApplication.Create(Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddPublishingData(database.ConnectionString, maxPoolSize: 16);
                s.AddRouteModelBinder<Post, string, TestDbPostBinder>();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/m1/posts/{post}", GeneratedDispatchers.TestM1PostController_Show);
                router.Post("/m1/posts", GeneratedDispatchers.TestM1PostController_Store);
            })));

        // 1. Create a draft -> 201 Created
        var created = (await app.PostJsonAsync("/m1/posts", new JsonObject { ["slug"] = "my-first-draft", ["title"] = "My First Draft", ["body"] = "Persisted in PostgreSQL." }))
            .AssertCreated()
            .AssertJson(json => json.Where("id", id => (int)id! > 0).Where("slug", "my-first-draft").Where("title", "My First Draft")
                .Where("body", "Persisted in PostgreSQL.").Where("status", PostStatus.Draft).Etc());

        // 2. Read back in a fresh HTTP request & fresh EF DbContext scope
        (await app.GetJsonAsync("/m1/posts/my-first-draft")).AssertOk().AssertExactJson(created.Content);
        await database.AssertDatabaseHas("posts", ("id", (int)created.Json("id")!), ("slug", "my-first-draft"), ("status", PostStatus.Draft));

        // 3. Two simultaneous creates for the same slug -> exactly one 201, one 409, and one DB row
        await using var second = TestApplication.For(app.Application);
        var race = new JsonObject { ["slug"] = "simultaneous-race-slug", ["title"] = "Race Draft", ["body"] = "Concurrent create test" };
        var outcomes = await Task.WhenAll(app.PostJsonAsync("/m1/posts", race.DeepClone()), second.PostJsonAsync("/m1/posts", race.DeepClone()));
        Assert.Single(outcomes, static o => o.StatusCode == 201);
        Assert.Single(outcomes, static o => o.StatusCode == 409).AssertSee("Post slug already exists.");
        await database.AssertDatabaseCount("posts", PostDatabaseInitializer.CanonicalSeedPosts.Count + 2);
        Assert.Equal(1, await database.Assertions.CountAsync("posts", ("slug", "simultaneous-race-slug")));
    }
}
