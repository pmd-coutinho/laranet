using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using IMiddleware = LaraNet.Core.Http.IMiddleware;

namespace LaraNet.Tests.Authorization;

/// <summary>Signs in "X-User: id" (id 3 is an admin) for the gate HTTP tests.</summary>
public sealed class M24SignIn : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (int.TryParse(request.Header("X-User"), out var id))
            request.SetUser(new M24GateUser(id, id == 3));
        return next(request);
    }
}

public sealed record M24ReportForm(string Title) : IFormRequest
{
    public PolicyResult Authorize(Request request) => request.Gate().Inspect("publish");

    public Dictionary<string, string[]>? Validate() => string.IsNullOrEmpty(Title) ? new() { ["title"] = ["The title field is required."] } : null;
}

/// <summary>
/// M24: gates in HTTP: the <c>can</c> middleware for abilities without a model, the gate's hooks in the shared policy
/// path that <c>[Can]</c>, <c>IAuthorizer</c> and broadcasting use, form request <c>Authorize</c>, an
/// <c>AuthorizationException</c> from an action, and <c>@can</c> in a view.
/// </summary>
public sealed class GateHttpM24Tests
{
    private static ServiceProvider Services(Action<Gate<M24GateUser>> define, bool policy = false)
    {
        var services = new ServiceCollection().AddGate(define);
        if (policy)
            services.AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>();
        services.AddAuthorizer();
        return services.BuildServiceProvider();
    }

    private static async Task<(int Status, string Body)> SendAsync(IServiceProvider services, IRouter router, string method, string path, string? user, string? body = null)
    {
        var kernel = new HttpKernel(services, router);
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.Accept = "application/json";
        if (user is not null)
            context.Request.Headers["X-User"] = user;
        if (body is not null)
        {
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        }
        context.Response.Body = new MemoryStream();
        await kernel.HandleAsync(new Request(context.Request), default, context.Response);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Can_middleware_checks_an_ability_without_a_model()
    {
        await using var services = Services(g => g
            .Define("view-reports", u => u.Admin ? true : PolicyResult.Denied("Admins only."))
            .DefineAllowingGuests("view-status", u => true));
        var router = new RadixRouter();
        router.Get("/reports", (_, _) => ValueTask.FromResult(Response.Text("reports")), _ => new M24SignIn()).Can("view-reports");
        router.Get("/status", (_, _) => ValueTask.FromResult(Response.Text("ok")), _ => new M24SignIn()).Can("view-status");

        Assert.Equal((200, "reports"), await SendAsync(services, router, "GET", "/reports", "3"));
        var denied = await SendAsync(services, router, "GET", "/reports", "1");
        Assert.Equal(403, denied.Status);
        Assert.Contains("Admins only.", denied.Body, StringComparison.Ordinal);
        // A guest is denied an ability that does not allow guests, and reaches one that does.
        Assert.Equal(403, (await SendAsync(services, router, "GET", "/reports", null)).Status);
        Assert.Equal((200, "ok"), await SendAsync(services, router, "GET", "/status", null));
    }

    [Fact]
    public async Task Can_middleware_uses_the_denial_status()
    {
        await using var services = Services(g => g.Define("secret", u => PolicyResult.DenyAsNotFound()));
        var router = new RadixRouter();
        router.Get("/secret", (_, _) => ValueTask.FromResult(Response.Text("x")), _ => new M24SignIn()).Can("secret");
        Assert.Equal(404, (await SendAsync(services, router, "GET", "/secret", "1")).Status);
    }

    [Fact]
    public void Gate_hooks_apply_to_policies_on_the_shared_path()
    {
        // [Can], IAuthorizer and broadcasting channels all call RouteAuthorization.Authorize: with a gate, its before
        // and after hooks wrap the policy, as Gate::authorize wraps a policy in Laravel.
        using var services = Services(g => g.Before((u, a) => u.Admin ? true : null), policy: true);
        var post = new M24GatePost(1);
        var authorizer = services.GetRequiredService<IAuthorizer>();
        Assert.True(authorizer.Authorize(new M24GateUser(1), post, "update").IsAllowed);
        Assert.False(authorizer.Authorize(new M24GateUser(2), post, "update").IsAllowed);
        Assert.True(authorizer.Authorize(new M24GateUser(3, true), post, "update").IsAllowed);
        // The policy's own before (user 99) still answers.
        Assert.True(authorizer.Authorize(new M24GateUser(99), post, "update").IsAllowed);
        var policy = services.GetRequiredService<IResourcePolicy<M24GateUser, M24GatePost>>();
        Assert.True(RouteAuthorization.Authorize(services, policy, new M24GateUser(3, true), post, "delete").IsAllowed);
        Assert.Equal(404, RouteAuthorization.Authorize(services, policy, new M24GateUser(2), post, "delete").Status);
    }

    [Fact]
    public void Without_a_gate_policies_answer_alone()
    {
        using var services = new ServiceCollection().AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>().AddAuthorizer().BuildServiceProvider();
        var authorizer = services.GetRequiredService<IAuthorizer>();
        Assert.False(authorizer.Authorize(new M24GateUser(3, true), new M24GatePost(1), "update").IsAllowed);
        Assert.True(authorizer.Authorize(new M24GateUser(1), new M24GatePost(1), "update").IsAllowed);
    }

    [Fact]
    public async Task Form_request_authorize_runs_before_validation()
    {
        await using var services = Services(g => g.Define("publish", u => u.Admin));
        var router = new RadixRouter();
        router.Post("/reports", async (_, request) =>
        {
            var form = await request.JsonAsync<M24ReportForm>(M24FormJson.Default.M24ReportForm);
            return LocalizedValidation.Validate(form!, request) ?? Response.Text("saved " + form!.Title);
        }, _ => new M24SignIn());

        Assert.Equal((200, "saved x"), await SendAsync(services, router, "POST", "/reports", "3", "{\"Title\":\"x\"}"));
        Assert.Equal(422, (await SendAsync(services, router, "POST", "/reports", "3", "{\"Title\":\"\"}")).Status);
        // Laravel's failedAuthorization: 403 "This action is unauthorized." before the rules run (an invalid body too).
        var denied = await SendAsync(services, router, "POST", "/reports", "1", "{\"Title\":\"\"}");
        Assert.Equal(403, denied.Status);
        Assert.Equal("{\n    \"message\": \"This action is unauthorized.\"\n}", denied.Body);
    }

    [Fact]
    public async Task Authorization_exceptions_render_as_laravel_does()
    {
        await using var services = Services(g => g
            .Define("hidden", u => PolicyResult.DenyAsNotFound())
            .Define("teapot", u => PolicyResult.DenyWithStatus(418))
            .Define("plain", u => false));
        var router = new RadixRouter();
        foreach (var ability in new[] { "hidden", "teapot", "plain" })
            router.Get("/" + ability, (_, request) =>
            {
                request.Gate().Authorize(ability);
                return ValueTask.FromResult(Response.Text("allowed"));
            }, _ => new M24SignIn());
        Assert.Equal((404, "{\n    \"message\": \"Not Found\"\n}"), await SendAsync(services, router, "GET", "/hidden", "1"));
        Assert.Equal((418, "{\n    \"message\": \"I'm a teapot\"\n}"), await SendAsync(services, router, "GET", "/teapot", "1"));
        Assert.Equal((403, "{\n    \"message\": \"This action is unauthorized.\"\n}"), await SendAsync(services, router, "GET", "/plain", "1"));
    }

    [Fact]
    public void View_can_asks_the_gate()
    {
        using var services = Services(g => g
            .Define("admin-menu", u => u.Admin)
            .DefineAllowingGuests("banner", u => u is null)
            .Before((u, a) => a == "everything" ? true : null), policy: true);
        var request = Request.Create("GET", "/");
        request.Services = services;
        var environment = new WebViewEnvironment(request);
        Assert.False(environment.Can("admin-menu"));
        Assert.True(environment.Can("banner"));
        request.SetUser(new M24GateUser(3, true));
        Assert.True(environment.Can("admin-menu"));
        Assert.False(environment.Can("banner"));
        Assert.True(environment.Can("everything"));
        // @can('update', $post): the policy, wrapped by the gate's hooks.
        Assert.True(environment.Can("update", new M24GatePost(3)));
        Assert.False(environment.Can("update", new M24GatePost(4)));
    }

    [Fact]
    public void View_can_without_a_gate_says_how_to_register_one()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var request = Request.Create("GET", "/");
        request.Services = services;
        var error = Assert.Throws<InvalidOperationException>(() => new WebViewEnvironment(request).Can("x"));
        Assert.Contains("AddGate", error.Message, StringComparison.Ordinal);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(M24ReportForm))]
internal sealed partial class M24FormJson : System.Text.Json.Serialization.JsonSerializerContext;
