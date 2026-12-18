using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Routing;
using LaraNet.Tests.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>M25: Laravel's <c>can:ability,parameter</c> by name, with a route parameter or a bound model as the argument.</summary>
public sealed class CanMiddlewareM25Tests
{
    private static async Task<(int Status, string Body)> SendAsync(IServiceProvider services, IRouter router, string path, string user)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.Headers.Accept = "application/json";
        context.Request.Headers["X-User"] = user;
        context.Response.Body = new MemoryStream();
        await new HttpKernel(services, router).HandleAsync(new Request(context.Request), default, context.Response);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task AnUnboundParameterIsPassedAsItsStringValue()
    {
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define<string>("view-doc", (u, doc) => doc == "public" || u.Admin ? true : PolicyResult.Denied("Not yours.")))
            .AddAuthorizer()
            .BuildServiceProvider();
        var router = new RadixRouter();
        router.Get("/docs/{doc}", static (_, request) => ValueTask.FromResult(Response.Text("doc " + request.RouteParam("doc"))),
            _ => new M24SignIn(), RouteMiddleware.Named("can:view-doc,doc"));

        Assert.Equal((200, "doc public"), await SendAsync(services, router, "/docs/public", "1"));
        var denied = await SendAsync(services, router, "/docs/secret", "1");
        Assert.Equal(403, denied.Status);
        Assert.Contains("Not yours.", denied.Body, StringComparison.Ordinal);
        Assert.Equal(200, (await SendAsync(services, router, "/docs/secret", "3")).Status);
    }

    [Fact]
    public async Task ABoundModelIsCheckedByItsPolicyOnceBound()
    {
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(static _ => { })
            .AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>()
            .AddAuthorizer()
            .BuildServiceProvider();
        var router = new RadixRouter();
        // What a generated dispatcher does for a bound parameter: look the model up, then AuthorizeBound.
        router.Get("/posts/{post}", static (_, request) =>
        {
            var post = new M24GatePost(int.Parse(request.RouteParam("post")!, System.Globalization.CultureInfo.InvariantCulture));
            return ValueTask.FromResult(RouteBinding.AuthorizeBound(request, "post", post) ?? Response.Text("updated"));
        }, _ => new M24SignIn(), RouteMiddleware.Named("can:update,post"));
        router.Endpoints.Single().ModelTypes = new() { ["post"] = typeof(M24GatePost) };

        Assert.Equal((200, "updated"), await SendAsync(services, router, "/posts/1", "1"));
        Assert.Equal(403, (await SendAsync(services, router, "/posts/1", "2")).Status);
        // The policy's own before hook (user 99) answers too.
        Assert.Equal(200, (await SendAsync(services, router, "/posts/1", "99")).Status);
    }

    /// <summary>
    /// Laravel's <c>Authorize::getGateArguments</c>, recorded: every parameter is an argument in order, an unbound route
    /// parameter is its string, a quoted one is the literal, and a name the route does not have is null.
    /// </summary>
    [Fact]
    public async Task EveryParameterReachesTheGateAsLaravelPassesIt()
    {
        var calls = new List<string?[]>();
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g
                .Define<string, string>("edit", (_, team, doc) => { calls.Add([team, doc]); return team == "t1" && doc == "ok"; })
                .Define<string>("view", (_, what) => { calls.Add([what]); return what == "draft"; })
                .Define<string?>("update", (_, what) => { calls.Add([what]); return true; })
                .Define<string>("show", (_, team) => { calls.Add([team]); return team == "t1"; }))
            .AddAuthorizer()
            .BuildServiceProvider();
        var router = new RadixRouter();
        static ValueTask<Response> Ok(IServiceProvider _, Request __) => ValueTask.FromResult(Response.Text("ok"));
        router.Get("/teams/{team}/docs/{doc}", Ok, _ => new M24SignIn(), RouteMiddleware.Named("can:edit,team,doc"));
        router.Get("/drafts/{id}", Ok, _ => new M24SignIn(), RouteMiddleware.Named("can:view,'draft'"));
        router.Get("/posts/{post}", Ok, _ => new M24SignIn(), RouteMiddleware.Named("can:update,psot"));
        router.Get("/teams/{team}", Ok, _ => new M24SignIn(), RouteMiddleware.Named("can:show,team"));

        foreach (var @case in M25Recording.Section("can").AsArray())
        {
            calls.Clear();
            var path = @case!["path"]!.GetValue<string>();
            var (status, body) = await SendAsync(services, router, path, "1");
            Assert.True(@case["status"]!.GetValue<int>() == status, $"{path}: Laravel {@case["status"]}, LaraNet {status} {body}");
            var expected = @case["arguments"]!.AsArray().Select(static call => call!.AsArray().Select(static a => a?.GetValue<string>()).ToArray()).ToList();
            Assert.Equal(expected, calls);
        }
    }

    [Fact]
    public async Task TwoBoundModelsOrAModelAndAStringAreBothPassed()
    {
        var calls = new List<string>();
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define<M24GatePost, string>("move", (user, post, folder) =>
            {
                calls.Add($"{post.UserId}:{folder}");
                return post.UserId == user.Id && folder != "locked";
            }))
            .AddAuthorizer()
            .BuildServiceProvider();
        var router = new RadixRouter();
        router.Get("/posts/{post}/move/{folder}", static (_, request) =>
        {
            M24GatePost? post = request.RouteParam("post") == "0" ? null : new M24GatePost(int.Parse(request.RouteParam("post")!, System.Globalization.CultureInfo.InvariantCulture));
            return ValueTask.FromResult(RouteBinding.AuthorizeBound(request, "post", post) ?? Response.Text("moved"));
        }, _ => new M24SignIn(), RouteMiddleware.Named("can:move,post,folder"));
        router.Endpoints.Single().ModelTypes = new() { ["post"] = typeof(M24GatePost) };

        Assert.Equal((200, "moved"), await SendAsync(services, router, "/posts/1/move/archive", "1"));
        Assert.Equal(403, (await SendAsync(services, router, "/posts/1/move/locked", "1")).Status);
        Assert.Equal(403, (await SendAsync(services, router, "/posts/1/move/archive", "2")).Status);
        Assert.Equal(["1:archive", "1:locked", "1:archive"], calls);
        // A bound model that resolves to null is a 404, as .Can<TUser, TResource>() answers.
        Assert.Equal(404, (await SendAsync(services, router, "/posts/0/move/archive", "1")).Status);
    }

    [Fact]
    public void MoreArgumentsThanTheGateTakesFailWhenTheRouteIsMapped()
    {
        var router = new RadixRouter();
        var error = Assert.Throws<InvalidOperationException>(() =>
            router.Get("/a/{x}/{y}/{z}", static (_, _) => ValueTask.FromResult(Response.Text("ok")), RouteMiddleware.Named("can:go,x,y,z")));
        Assert.Contains("at most two", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutMiddlewareRemovesANamedCanMiddleware()
    {
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define("never", static _ => false).Define<string>("never-for", static (_, _) => false))
            .AddAuthorizer()
            .BuildServiceProvider();
        var router = new RadixRouter();
        router.Get("/open", static (_, _) => ValueTask.FromResult(Response.Text("open")), _ => new M24SignIn(), RouteMiddleware.Named("can:never"));
        router.WithoutMiddleware<GateAbilityMiddleware>();
        router.Get("/open/{doc}", static (_, _) => ValueTask.FromResult(Response.Text("open")), _ => new M24SignIn(), RouteMiddleware.Named("can:never-for,doc"));
        router.WithoutMiddleware<GateModelMiddleware>();
        router.Get("/closed", static (_, _) => ValueTask.FromResult(Response.Text("closed")), _ => new M24SignIn(), RouteMiddleware.Named("can:never"));
        router.Middleware("can:never").WithoutMiddleware<GateAbilityMiddleware>().Group(g => g.Get("/grouped", static (_, _) => ValueTask.FromResult(Response.Text("grouped"))));

        Assert.Equal((200, "open"), await SendAsync(services, router, "/open", "1"));
        Assert.Equal((200, "open"), await SendAsync(services, router, "/open/x", "1"));
        Assert.Equal(403, (await SendAsync(services, router, "/closed", "1")).Status);
        Assert.Equal((200, "grouped"), await SendAsync(services, router, "/grouped", "1"));
    }
}
