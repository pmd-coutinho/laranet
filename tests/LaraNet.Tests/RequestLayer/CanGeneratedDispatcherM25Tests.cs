using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>M25 review: an action with a route model, for <c>can:</c> through a source-generated dispatcher.</summary>
public sealed class M25CanDocsController
{
    public static int Calls;

    [Get("/m25/docs/{doc:int}")]
    public Response Show(M61Doc doc)
    {
        Interlocked.Increment(ref Calls);
        return Response.Text($"doc {doc.Id}");
    }

    [Get("/m25/docs/{doc:int}/maybe")]
    public Response Maybe(M61Doc? doc) => Response.Text(doc is null ? "none" : $"doc {doc.Id}");
}

/// <summary>
/// <c>can:update,doc</c> on a generated dispatcher: the dispatcher binds the model and the policy decides with it,
/// before the action. A missing model is the dispatcher's 404; a nullable parameter bound to nothing is a 404 too.
/// </summary>
public sealed class CanGeneratedDispatcherM25Tests
{
    // Authentication first, as Laravel's auth middleware is (its priority puts it before can:).
    private static readonly Func<IServiceProvider, IMiddleware> Authenticate = static sp => sp.GetRequiredService<M61Authenticate>();

    private static Application BuildApp() => Application.Configure()
        .WithServices(static s =>
        {
            s.AddScoped<M25CanDocsController>();
            s.AddScoped<M61Authenticate>();
            s.AddSingleton<M61Docs>();
            s.AddRouteModelBinder<M61Doc, int, M61DocBinder>();
            s.AddGate<M61User>();
            s.AddPolicy<M61User, M61Doc, M61DocPolicy>();
            s.AddAuthorizer();
        })
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Get("/m25/docs/{doc:int}", GeneratedDispatchers.M25CanDocsController_Show, Authenticate, RouteMiddleware.Named("can:update,doc"));
            router.Get("/m25/docs/{doc:int}/maybe", GeneratedDispatchers.M25CanDocsController_Maybe, Authenticate, RouteMiddleware.Named("can:update,doc"));
        }))
        .Build();

    private static async Task<(int Status, string Body)> Get(Application app, string path, string user)
    {
        var response = await app.Kernel.HandleAsync(Request.Create("GET", path, headers: new() { ["X-User"] = user, ["Accept"] = "application/json" }), CancellationToken.None);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task TheBoundModelsPolicyDecidesBeforeTheAction()
    {
        await using var app = BuildApp();
        var before = Volatile.Read(ref M25CanDocsController.Calls);

        Assert.Equal((200, "doc 1"), await Get(app, "/m25/docs/1", "7"));
        var denied = await Get(app, "/m25/docs/1", "8");
        Assert.Equal(403, denied.Status);
        Assert.Contains(M61DocPolicy.NotOwner, denied.Body, StringComparison.Ordinal);
        // The policy's own status (409 for a locked document) comes through.
        Assert.Equal(409, (await Get(app, "/m25/docs/3", "7")).Status);
        // No such document: the dispatcher's 404, and the gate is never asked.
        Assert.Equal(404, (await Get(app, "/m25/docs/99", "7")).Status);
        Assert.Equal(before + 1, Volatile.Read(ref M25CanDocsController.Calls));

        // A nullable model parameter bound to nothing: can: has no model to authorize, so 404 as Laravel's binding.
        Assert.Equal(404, (await Get(app, "/m25/docs/99/maybe", "7")).Status);
        Assert.Equal((200, "doc 1"), await Get(app, "/m25/docs/1/maybe", "7"));
    }
}
