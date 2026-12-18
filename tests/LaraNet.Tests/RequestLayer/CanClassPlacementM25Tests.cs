using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Routing;
using LaraNet.Tests.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 round 4 (F4): a class-name <c>can:</c> is bound wherever middleware can be registered, never answering 500 for a
/// registered class, and an unknown class still fails clearly.
/// </summary>
public sealed class CanClassPlacementM25Tests
{
    private const string Post = @"LaraNet\Tests\Authorization\M24GatePost";

    private static void Services(IServiceCollection s) => s
        .AddGate<M24GateUser>(static g => g.Define<string>("ping", static (_, _) => true))
        .AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>()
        .AddAuthorizer();

    private static async Task<string> Get(Application app, string user)
    {
        var request = M25Http.Create("GET", "http://app.test/posts/new",
            new Dictionary<string, string> { ["X-User"] = user, ["Accept"] = "application/json" });
        var response = await app.Kernel.HandleAsync(request, default);
        return response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Application Build(Action<MiddlewareRegistry> middleware) => Application.Configure()
        .WithServices(Services)
        .WithMiddleware(middleware)
        .WithRoutes(static r => r.Map(static router =>
            router.Get("/posts/new", static (_, _) => ValueTask.FromResult(Response.Text("form")))))
        .Build();

    [Fact]
    public async Task AClassNameInTheGlobalStackIsBound()
    {
        await using var app = Build(static m => m.Append(static _ => new M24SignIn()).Append(Requires.Can("create", Post)));
        Assert.Equal(("200", "403"), (await Get(app, "3"), await Get(app, "1")));
    }

    [Fact]
    public async Task AClassNameInANamedGroupOnARouteIsBound()
    {
        await using var app = Application.Configure()
            .WithServices(Services)
            .WithMiddleware(static m => m.Group("posts.admin", Requires.Can("create", Post)))
            .WithRoutes(static r => r.Map(static router =>
                router.Get("/posts/new", static (_, _) => ValueTask.FromResult(Response.Text("form")), _ => new M24SignIn(), RouteMiddleware.Named("posts.admin"))))
            .Build();
        Assert.Equal(("200", "403"), (await Get(app, "3"), await Get(app, "1")));
    }

    [Fact]
    public void AnUnknownClassInTheGlobalStackFailsAtStartup()
    {
        var error = Record.Exception(() => Build(static m => m.Append(static _ => new M24SignIn()).Append(Requires.Can("create", @"App\Models\Nope"))));
        Assert.Contains(@"App\Models\Nope", error?.ToString());
    }

    [Fact]
    public async Task AClassNameNothingBoundAtStartupBindsOnFirstUseAndAnUnknownOneThrowsTheClearMessage()
    {
        await using var app = Build(static _ => { });
        var known = Requires.Can("create", Post)(app.Services);
        var unknown = Requires.Can("create", @"App\Models\Nope")(app.Services);
        var request = M25Http.Create("GET", "http://app.test/posts/new", new Dictionary<string, string> { ["X-User"] = "3" }, services: app.Services);
        var signIn = new M24SignIn();
        var ok = await signIn.HandleAsync(request, r => known.HandleAsync(r, _ => ValueTask.FromResult(Response.Text("ok"))));
        Assert.Equal(200, ok.StatusCode);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await signIn.HandleAsync(request, r => unknown.HandleAsync(r, _ => ValueTask.FromResult(Response.Text("ok")))));
        Assert.Contains("no policy is registered", error.Message);
    }
}
