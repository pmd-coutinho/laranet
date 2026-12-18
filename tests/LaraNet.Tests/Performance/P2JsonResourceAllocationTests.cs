using System.Text;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using Microsoft.AspNetCore.Http;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

[Collection(P1AllocationCollection.Name)]
public sealed partial class P2JsonResourceAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 100;
    private const int Rounds = 3;

    private sealed record PostModel(int Id, string Title, string Slug, bool Published, string Author, string Secret, string UpdatedAt, int Revisions);
    private sealed record WrappedPosts<T>(T Data);
    private sealed record PostDto(int Id, string Title, string Slug, bool Published, string Author);

    private sealed class PostItemResource(PostModel post) : JsonResource<PostModel>(post)
    {
        protected override ResourceObject ToArray(Request request) =>
            new ResourceObject()
                .Add("id", Model.Id)
                .Add("title", Model.Title)
                .Add("slug", Model.Slug)
                .Add("published", Model.Published)
                .Add("author", Model.Author);
    }

    private sealed class ConditionalPostItemResource(PostModel post) : JsonResource<PostModel>(post)
    {
        protected override ResourceObject ToArray(Request request)
        {
            var isAdmin = request.Header("X-Role") == "admin";
            return new ResourceObject()
                .Add("id", Model.Id)
                .Add("title", Model.Title)
                .Add("slug", Model.Slug)
                .Add("published", Model.Published)
                .Add("author", Model.Author)
                .When("secret", isAdmin, () => Model.Secret)
                .MergeWhen(isAdmin, () => new ResourceObject()
                    .Add("updatedAt", Model.UpdatedAt)
                    .Add("revisions", Model.Revisions));
        }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(WrappedPosts<PostDto[]>))]
    private sealed partial class P2ResourceBenchJsonContext : JsonSerializerContext;

    private static long MeasurePerOp(int iterations, Action action)
    {
        // M25: whatever another test read from Context must not change what a request allocates here.
        using var isolated = LaraNet.Core.Logging.Context.IsolateForTests();
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            for (var i = 0; i < Warmup; i++)
                action();
            var best = long.MaxValue;
            for (var round = 0; round < Rounds; round++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                    action();
                best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / iterations);
            }
            return best;
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }

    [ReleaseOnlyFact]
    public async Task M21_ResourceCollection100_Allocation_Is_Close_To_Plain_Dto()
    {
        var posts = Enumerable.Range(1, 100)
            .Select(i => new PostModel(i, $"Post title {i}", $"post-title-{i}", i % 2 == 0, $"Author {i % 10}", $"secret-{i}", "2026-12-17T12:00:00Z", i))
            .ToArray();
        var guestReq = Request.Create("GET", "/posts");
        var adminReq = Request.Create("GET", "/posts", headers: new Dictionary<string, string> { ["X-Role"] = "admin" });

        // Verify byte-for-byte JSON identity between DTO and ResourceCollection before measuring.
        var dtoCtx = new DefaultHttpContext();
        dtoCtx.Request.Method = "GET";
        dtoCtx.Response.Body = new MemoryStream();
        var dtoItems = Array.ConvertAll(posts, p => new PostDto(p.Id, p.Title, p.Slug, p.Published, p.Author));
        await Response.Json(new WrappedPosts<PostDto[]>(dtoItems), P2ResourceBenchJsonContext.Default.WrappedPostsPostDtoArray)
            .WriteToAsync(dtoCtx.Response, CancellationToken.None);

        var resCtx = new DefaultHttpContext();
        resCtx.Request.Method = "GET";
        resCtx.Response.Body = new MemoryStream();
        await new ResourceCollection(posts.Select(p => new PostItemResource(p))).ToResponse(guestReq)
            .WriteToAsync(resCtx.Response, CancellationToken.None);

        Assert.Equal(
            Encoding.UTF8.GetString(((MemoryStream)dtoCtx.Response.Body).ToArray()),
            Encoding.UTF8.GetString(((MemoryStream)resCtx.Response.Body).ToArray()));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "GET";
        httpCtx.Response.Body = Stream.Null;

        var dtoBytes = MeasurePerOp(200, () =>
        {
            httpCtx.Response.Headers.Clear();
            var items = new PostDto[posts.Length];
            for (var i = 0; i < posts.Length; i++)
            {
                var p = posts[i];
                items[i] = new PostDto(p.Id, p.Title, p.Slug, p.Published, p.Author);
            }
            Response.Json(new WrappedPosts<PostDto[]>(items), P2ResourceBenchJsonContext.Default.WrappedPostsPostDtoArray)
                .WriteToAsync(httpCtx.Response, CancellationToken.None).GetAwaiter().GetResult();
        });

        var resBytes = MeasurePerOp(200, () =>
        {
            httpCtx.Response.Headers.Clear();
            new ResourceCollection(posts.Select(p => new PostItemResource(p)))
                .ToResponse(guestReq)
                .WriteToAsync(httpCtx.Response, CancellationToken.None).GetAwaiter().GetResult();
        });

        var condBytes = MeasurePerOp(200, () =>
        {
            httpCtx.Response.Headers.Clear();
            new ResourceCollection(posts.Select(p => new ConditionalPostItemResource(p)))
                .ToResponse(adminReq)
                .WriteToAsync(httpCtx.Response, CancellationToken.None).GetAwaiter().GetResult();
        });

        var delta = resBytes - dtoBytes;
        output.WriteLine($"M21 collection-100: DTO={dtoBytes} B, ResourceCollection={resBytes} B, delta={delta:+#;-#;0} B, conditional-100={condBytes} B");

        // Measured 2026-12-17 (Release, Linux x64): the JsonNode-tree path allocated 121,736 B (conditional 262,536 B);
        // the initial direct Utf8JsonWriter path (01babac) allocated 34,016 B (conditional 72,416 B); inline ResourceObject
        // entries, compact JsonResource options and reference-typed ResourceCollection storage bring this to 20,512 B
        // (+14,264 B over the 6,248 B DTO; conditional 60,512 B). Each item still owns its ResourceObject without pooling.
        Assert.True(resBytes <= 24_576, $"100-item ResourceCollection allocated {resBytes} B (expected <= 24,576 B; 01babac took 34,016 B, JsonNode tree took 121,736 B).");
        Assert.True(delta <= 18_432, $"100-item ResourceCollection delta over DTO was {delta} B (expected <= 18,432 B; 01babac added 27,768 B, JsonNode tree added 115,488 B).");
        Assert.True(condBytes <= 65_536, $"100-item conditional ResourceCollection allocated {condBytes} B (expected <= 65,536 B; 01babac took 72,416 B, JsonNode tree took 262,536 B).");
    }
}
