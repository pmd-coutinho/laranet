using System.Net;
using System.Net.Http.Json;
using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

public sealed record TestItemDto(int Id, string Title);
public sealed record CreateItemPayload(string Title);

public interface ITestRepo
{
    TestItemDto Get(int id);
    TestItemDto Create(string title);
}

public sealed class InMemoryTestRepo : ITestRepo
{
    public TestItemDto Get(int id) => new(id, $"Item-{id}");
    public TestItemDto Create(string title) => new(99, title);
}

public sealed class TestAuthMiddleware : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (request.Header("X-Api-Key") == "deny")
            return Response.Unauthorized("Denied");
        var res = await next(request);
        return res.WithHeader("X-Auth", "ok");
    }
}

public sealed class SampleGeneratedController
{
    [Get("/health")]
    public Response Health() => Response.Text("OK");

    [Get("/async")]
    public async Task<Response> Async(Request request)
    {
        request.SetItem("previous", "must be cleared");
        await Task.Yield();
        return Response.Text("async");
    }

    [Get("/context")]
    public ValueTask<Response> Context(Request request)
    {
        var context = request.Raw!.HttpContext;
        var reusable = context.Features is IHostContextContainer<DefaultHttpContext> container
            && ReferenceEquals(context, container.HostContext);
        var clean = request.GetItem<string>("previous") is null && request.RouteValues.Count == 0;
        return ValueTask.FromResult(Response.Text(reusable && clean ? "ready" : "failed"));
    }

    [Get("/items/{id:int}")]
    public Response GetItem(int id, ITestRepo repo) => Response.Json(repo.Get(id));

    [Post("/items")]
    [Middleware<TestAuthMiddleware>]
    public Response CreateItem([FromBody] CreateItemPayload payload, ITestRepo repo)
        => Response.Json(repo.Create(payload.Title), statusCode: 201);
}

public sealed class SourceGeneratorAndIntegrationTests
{
    [Fact]
    public async Task SourceGeneratedControllersWorkEndToEndOverRawKestrel()
    {
        var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddScoped<ITestRepo, InMemoryTestRepo>();
                s.AddRouteModelBinder<TestPost, string, InMemoryTestPostBinder>();
                s.AddRouteModelBinder<TestPost, int, InMemoryTestPostBinder>();
                UnusedRouteServices.Register(s);
            })
            .WithRoutes(r => r.Map(GeneratedRouteRegistry.MapRoutes))
            .Build();

        var port = TestPorts.Free();
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);

        // Give Kestrel a brief moment to bind
        await Task.Delay(200);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. Plaintext GET /health
            var healthRes = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
            Assert.Equal("OK", await healthRes.Content.ReadAsStringAsync());

            Assert.Equal("async", await client.GetStringAsync("/async"));
            Assert.Equal("ready", await client.GetStringAsync("/context"));

            // 2. Parameterized GET /items/{id:int}
            var itemRes = await client.GetAsync("/items/77");
            Assert.Equal(HttpStatusCode.OK, itemRes.StatusCode);
            var item = await itemRes.Content.ReadFromJsonAsync<TestItemDto>();
            Assert.NotNull(item);
            Assert.Equal(77, item!.Id);
            Assert.Equal("Item-77", item.Title);

            // 3. POST /items with [FromBody] + [Middleware<TestAuthMiddleware>] + 201 Created
            using var postContent = new StringContent("{\"title\":\"LaraNet\"}", Encoding.UTF8, "application/json");
            var postRes = await client.PostAsync("/items", postContent);
            Assert.Equal(HttpStatusCode.Created, postRes.StatusCode);
            Assert.True(postRes.Headers.TryGetValues("X-Auth", out var authVals));
            Assert.Equal("ok", authVals.Single());
            var created = await postRes.Content.ReadFromJsonAsync<TestItemDto>();
            Assert.Equal(99, created!.Id);
            Assert.Equal("LaraNet", created.Title);

            // 4. Middleware short-circuit 401
            using var denyReq = new HttpRequestMessage(HttpMethod.Post, "/items")
            {
                Content = new StringContent("{\"title\":\"Nope\"}", Encoding.UTF8, "application/json")
            };
            denyReq.Headers.Add("X-Api-Key", "deny");
            var denyRes = await client.SendAsync(denyReq);
            Assert.Equal(HttpStatusCode.Unauthorized, denyRes.StatusCode);

            // 5. Unknown route -> 404
            var notFoundRes = await client.GetAsync("/does-not-exist");
            Assert.Equal(HttpStatusCode.NotFound, notFoundRes.StatusCode);
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }
}
