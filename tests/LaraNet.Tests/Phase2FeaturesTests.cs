using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

public sealed record TestPost(int Id, string Slug, string Title);
public sealed record CreateNotePayload(string Body);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TestPost))]
[JsonSerializable(typeof(CreateNotePayload))]
internal sealed partial class TestPhase2JsonContext : JsonSerializerContext;

public sealed class InMemoryTestPostBinder :
    IRouteModelBinder<TestPost, string>,
    IRouteModelBinder<TestPost, int>
{
    private static readonly TestPost[] Posts =
    [
        new(1, "hello-world", "Hello World"),
        new(2, "route-binding", "Compile-Time Route Model Binding")
    ];

    public ValueTask<TestPost?> BindAsync(string key, CancellationToken ct = default)
        => ValueTask.FromResult(Posts.FirstOrDefault(p => string.Equals(p.Slug, key, StringComparison.OrdinalIgnoreCase)));

    public ValueTask<TestPost?> BindAsync(int key, CancellationToken ct = default)
        => ValueTask.FromResult(Posts.FirstOrDefault(p => p.Id == key));
}

public sealed class Phase2Controller
{
    [Get("/p2/posts/{post}")]
    public Response ShowBySlug(TestPost post)
        => Response.Json(post, TestPhase2JsonContext.Default.TestPost);

    [Get("/p2/posts-by-id/{post:int}")]
    public Response ShowById(TestPost post)
        => Response.Json(post, TestPhase2JsonContext.Default.TestPost);

    [Get("/p2/optional-posts/{post}")]
    public Response ShowOptional(TestPost? post)
        => post is null ? Response.Text("none") : Response.Json(post, TestPhase2JsonContext.Default.TestPost);

    [Post("/p2/notes")]
    public Response CreateNote([FromBody] CreateNotePayload payload)
        => Response.Text($"note:{payload.Body}", statusCode: 201);
}

public sealed class Phase2FeaturesTests
{
    [Fact]
    public async Task GeneratedMissingModelResponseCanBeSharedWithoutLeakingHeaders()
    {
        await using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddRouteModelBinder<TestPost, string, InMemoryTestPostBinder>();
                s.AddTransient<Phase2Controller>();
            })
            .WithRoutes(routes => routes.Map(r => r.Get("/posts/{post}", GeneratedDispatchers.Phase2Controller_ShowBySlug)))
            .Build();

        var first = await app.Kernel.HandleAsync(Request.Create("GET", "/posts/missing"), default);
        var tagged = first.WithHeader("X-Request", "one");
        var second = await app.Kernel.HandleAsync(Request.Create("GET", "/posts/another"), default);

        Assert.Same(first, second);
        Assert.Equal(404, second.StatusCode);
        Assert.Equal("Not Found", second.TextBody);
        Assert.Equal("one", tagged.GetHeader("X-Request"));
        Assert.Null(second.GetHeader("X-Request"));
    }

    [Fact]
    public void RequestInlineItemsSupportTwoSlotsOverwriteAndOverflow()
    {
        var req = Request.Create("GET", "/items");

        Assert.Null(req.GetItem<string>("missing"));

        req.SetItem("k0", "v0");
        req.SetItem("k1", 42);
        Assert.Equal("v0", req.GetItem<string>("k0"));
        Assert.Equal(42, req.GetItem<int>("k1"));
        Assert.Equal(0, req.GetItem<int>("k0")); // type mismatch returns default

        // In-place overwrite of inline slots
        req.SetItem("k0", "v0-updated");
        req.SetItem("k1", 99);
        Assert.Equal("v0-updated", req.GetItem<string>("k0"));
        Assert.Equal(99, req.GetItem<int>("k1"));

        // Overflow into dictionary for 3+ items
        req.SetItem("k2", "v2");
        req.SetItem("k3", "v3");
        Assert.Equal("v2", req.GetItem<string>("k2"));
        Assert.Equal("v3", req.GetItem<string>("k3"));
        Assert.Equal("v0-updated", req.GetItem<string>("k0"));
        Assert.Equal(99, req.GetItem<int>("k1"));
    }

    [Fact]
    public void ResponseWithHeaderMutatesInPlaceWhenUnfrozenAndClonesWhenFrozen()
    {
        // Fresh response mutates in-place (zero clone allocations)
        var fresh = Response.Text("hello");
        Assert.False(fresh.IsFrozen);

        var r1 = fresh.WithHeader("X-One", "1");
        var r2 = r1.WithHeader("X-Two", "2");
        var r3 = r2.WithHeader("X-Three", "3");
        var r4 = r3.WithHeader("X-Four", "4");

        Assert.Same(fresh, r1);
        Assert.Same(fresh, r2);
        Assert.Same(fresh, r3);
        Assert.Same(fresh, r4);
        Assert.Equal("1", fresh.GetHeader("x-one"));
        Assert.Equal("2", fresh.GetHeader("X-Two"));
        Assert.Equal("3", fresh.GetHeader("X-Three"));
        Assert.Equal("4", fresh.GetHeader("X-Four"));

        // Overwrite existing header case-insensitively
        fresh.WithHeader("x-two", "2-updated");
        Assert.Equal("2-updated", fresh.GetHeader("X-Two"));

        // Frozen response clones on write without mutating the original singleton
        var frozen = Response.Text("cached").Freeze();
        Assert.True(frozen.IsFrozen);

        var derived = frozen.WithHeader("X-Request-Id", "abc").WithStatus(202);
        Assert.NotSame(frozen, derived);
        Assert.False(derived.IsFrozen);
        Assert.Null(frozen.GetHeader("X-Request-Id"));
        Assert.Equal(200, frozen.StatusCode);
        Assert.Equal("abc", derived.GetHeader("X-Request-Id"));
        Assert.Equal(202, derived.StatusCode);
    }

    [Fact]
    public async Task CompileTimeRouteModelBindingAndJsonContextWorkEndToEnd()
    {
        var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddRouteModelBinder<TestPost, string, InMemoryTestPostBinder>();
                s.AddRouteModelBinder<TestPost, int, InMemoryTestPostBinder>();
                s.AddScoped<ITestRepo, InMemoryTestRepo>();
                UnusedRouteServices.Register(s);
            })
            .WithRoutes(r => r.Map(GeneratedRouteRegistry.MapRoutes))
            .Build();

        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);
        await Task.Delay(200);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. Slug-based route model binding hit -> 200 OK
            var slugHit = await client.GetAsync("/p2/posts/hello-world");
            Assert.Equal(HttpStatusCode.OK, slugHit.StatusCode);
            var post1 = await slugHit.Content.ReadFromJsonAsync<TestPost>();
            Assert.NotNull(post1);
            Assert.Equal(1, post1!.Id);
            Assert.Equal("Hello World", post1.Title);

            // 2. Slug-based route model binding miss -> automatic 404 Not Found
            var slugMiss = await client.GetAsync("/p2/posts/does-not-exist");
            Assert.Equal(HttpStatusCode.NotFound, slugMiss.StatusCode);

            // 3. Int-keyed route model binding hit -> 200 OK
            var idHit = await client.GetAsync("/p2/posts-by-id/2");
            Assert.Equal(HttpStatusCode.OK, idHit.StatusCode);
            var post2 = await idHit.Content.ReadFromJsonAsync<TestPost>();
            Assert.NotNull(post2);
            Assert.Equal("route-binding", post2!.Slug);

            // 4. Int-keyed route model binding miss -> automatic 404 Not Found
            var idMiss = await client.GetAsync("/p2/posts-by-id/999");
            Assert.Equal(HttpStatusCode.NotFound, idMiss.StatusCode);

            // 5. Nullable route model binding miss -> passes null to controller (200 "none")
            var optionalMiss = await client.GetAsync("/p2/optional-posts/missing");
            Assert.Equal(HttpStatusCode.OK, optionalMiss.StatusCode);
            Assert.Equal("none", await optionalMiss.Content.ReadAsStringAsync());

            // 6. [FromBody] using auto-discovered TestPhase2JsonContext.Default.CreateNotePayload
            using var noteContent = new StringContent("{\"body\":\"zero-reflection\"}", Encoding.UTF8, "application/json");
            var noteRes = await client.PostAsync("/p2/notes", noteContent);
            Assert.Equal(HttpStatusCode.Created, noteRes.StatusCode);
            Assert.Equal("note:zero-reflection", await noteRes.Content.ReadAsStringAsync());
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }
}
