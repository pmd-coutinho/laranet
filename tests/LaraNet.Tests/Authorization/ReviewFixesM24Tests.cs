using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Authorization;

/// <summary>A form whose authorize() reads what prepareForValidation() set, as a Laravel form request may.</summary>
public sealed record M24PreparedForm(string Title) : IFormRequest
{
    public bool Prepared { get; private set; }

    public RuleSet? Rules() => new() { ["title"] = "required" };

    public void PrepareForValidation(ValidationArray data)
    {
        Prepared = true;
        data.Set("title", "prepared");
    }

    public PolicyResult Authorize(Request request) => Prepared ? PolicyResult.Allow() : PolicyResult.Denied("authorize() ran before prepareForValidation().");
}

/// <summary>An application's own @can answer.</summary>
public sealed class M24CustomViewAuthorizer : IViewAuthorizer
{
    public bool Can<TResource>(object user, TResource resource, string ability) => ability == "custom-only";
}

/// <summary>
/// M24 review fixes for authorization: form request <c>Authorize</c> after <c>PrepareForValidation</c> on every path;
/// <c>PolicyResult</c> equality without <c>HasStatus</c>; one path for <c>@can</c>; the gate's before hook through a
/// generated <c>[Can]</c> route.
/// </summary>
public sealed class ReviewFixesM24Tests
{
    [Fact]
    public void Authorize_runs_after_prepare_for_validation_on_the_rules_path()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var request = Request.Create("POST", "/");
        request.Services = services;
        // Laravel's validateResolved: prepareForValidation(), then passesAuthorization(), then the validator.
        var form = new M24PreparedForm("");
        Assert.Null(LocalizedValidation.Run(form, request));
        Assert.True(form.Prepared);
    }

    [Fact]
    public void Authorize_runs_on_the_hand_written_path_too()
    {
        using var services = new ServiceCollection().AddGate<M24GateUser>(g => g.Define("publish", u => u.Admin)).BuildServiceProvider();
        var request = Request.Create("POST", "/");
        request.Services = services;
        request.SetUser(new M24GateUser(1));
        Assert.Throws<AuthorizationException>(() => FormValidation.Run(new M24ReportForm(""), ValidationMessages.Default, request));
        request.SetUser(new M24GateUser(3, true));
        Assert.NotNull(FormValidation.Run(new M24ReportForm(""), ValidationMessages.Default, request));
    }

    [Fact]
    public void The_request_less_helpers_are_obsolete()
    {
        foreach (var method in typeof(FormRequest).GetMethods().Where(static m => m.Name == "Validate")
                     .Concat(typeof(QueryBinding).GetMethods().Where(static m => m.Name is "Validate" or "ValidateAndMerge" or "CollectErrors")))
            Assert.NotNull(method.GetCustomAttributes(typeof(ObsoleteAttribute), false).SingleOrDefault());
    }

    [Fact]
    public void Policy_result_equality_ignores_has_status()
    {
        Assert.Equal(new PolicyResult(false, 404, "x"), PolicyResult.Deny("x", 404));
        Assert.True(PolicyResult.Conflict("busy") == new PolicyResult(false, 409, "busy"));
        Assert.Equal(PolicyResult.DenyWithStatus(403, "x"), PolicyResult.Denied("x"));
        Assert.Equal(new PolicyResult(false, 404, "x").GetHashCode(), PolicyResult.Deny("x", 404).GetHashCode());
        // The outcome, status, message and code still count.
        Assert.NotEqual(PolicyResult.Denied("x", "a"), PolicyResult.Denied("x", "b"));
        Assert.NotEqual(PolicyResult.DenyAsNotFound("x"), PolicyResult.Denied("x"));
    }

    private static WebViewEnvironment View(IServiceProvider services, M24GateUser? user)
    {
        var request = Request.Create("GET", "/");
        request.Services = services;
        if (user is not null)
            request.SetUser(user);
        return new WebViewEnvironment(request);
    }

    [Fact]
    public void View_can_goes_through_the_gate_when_the_built_in_authorizer_is_registered()
    {
        var collection = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Before((u, a) => u.Admin ? true : null))
            .AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>();
        collection.AddViewUser<M24GateUser>();
        using var services = collection.BuildServiceProvider();
        using var scope = services.CreateScope();
        // The admin's answer comes from the gate's before hook, which the built-in authorizer alone never ran.
        Assert.True(View(scope.ServiceProvider, new M24GateUser(3, true)).Can("update", new M24GatePost(4)));
        Assert.True(View(scope.ServiceProvider, new M24GateUser(4)).Can("update", new M24GatePost(4)));
        Assert.False(View(scope.ServiceProvider, new M24GateUser(5)).Can("update", new M24GatePost(4)));
    }

    [Fact]
    public void A_custom_view_authorizer_replaces_the_gate()
    {
        var collection = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Before((u, a) => true))
            .AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>();
        collection.AddScoped<IViewAuthorizer, M24CustomViewAuthorizer>();
        using var services = collection.BuildServiceProvider();
        using var scope = services.CreateScope();
        var view = View(scope.ServiceProvider, new M24GateUser(3, true));
        Assert.False(view.Can("update", new M24GatePost(3)));
        Assert.True(view.Can("custom-only", new M24GatePost(3)));
        Assert.False(View(scope.ServiceProvider, null).Can("custom-only", new M24GatePost(3)));
    }

    [Fact]
    public async Task A_gate_before_hook_reaches_a_generated_can_route()
    {
        var collection = new ServiceCollection();
        GeneratedRouteRegistry.RegisterControllers(collection);
        collection.AddSingleton<M61Docs>();
        collection.AddGate<M61User>(g => g.Before((user, ability) => user.Id == 99 ? true : null));
        await using var services = collection.BuildServiceProvider();
        var router = new RadixRouter();
        router.Put("/m61/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update);

        async Task<(int, string)> Put(string user, int doc)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "PUT";
            context.Request.Path = "/m61/docs/" + doc;
            context.Request.Headers.Accept = "application/json";
            context.Request.Headers["X-User"] = user;
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream("{\"Title\":\"t\"}"u8.ToArray());
            context.Response.Body = new MemoryStream();
            await new HttpKernel(services, router).HandleAsync(new Request(context.Request), default, context.Response);
            return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        }

        // Doc 2 belongs to user 8: the policy denies user 7, the before hook allows user 99, and doc 3's lock (a 409
        // from the policy) never runs for user 99 either, as Gate::authorize answers before the policy in Laravel.
        Assert.Equal(403, (await Put("7", 2)).Item1);
        Assert.Equal((200, "updated 2: t"), await Put("99", 2));
        Assert.Equal((200, "updated 3: t"), await Put("99", 3));
        Assert.Equal(409, (await Put("7", 3)).Item1);
    }
}
