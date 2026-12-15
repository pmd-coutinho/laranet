using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Testing;
using LaraNet.Testing.Auth;
using LaraNet.Tests.Auth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

/// <summary>
/// M19 phase 2a: <c>ActingAs(user, guard)</c> on M17's guards and <c>Sanctum.ActingAs(user, abilities)</c>, against the
/// M17 test application (a <c>web</c> session guard, an <c>api</c> token guard and Sanctum).
/// </summary>
public sealed class ActingAsM19Tests
{
    private static (TestApplication App, AuthTestApp Auth) Create()
    {
        var auth = new AuthTestApp();
        return (TestApplication.For(auth.Build()), auth);
    }

    private static M17User Ada(AuthTestApp auth) => auth.Users.Stored("1")!.Copy();

    [Fact]
    public async Task ActingAs_sets_the_user_on_the_default_session_guard_without_writing_the_session()
    {
        var (app, auth) = Create();
        await using var _ = app;
        Assert.IsType<GuardActingAsDriver>(app.ActingAsDriver);
        var ada = Ada(auth);

        (await app.ActingAs(ada).GetAsync("/dashboard")).AssertOk().AssertSeeText("dashboard:Ada:False")
            .AssertSessionMissing("login_web_" + SessionGuard.ClassHash);
        (await app.GetAsync("/current")).AssertSeeText("current:Ada");
        // Laravel's setUser raises Authenticated; nothing logs in.
        Assert.Contains(auth.Events, e => e is Authenticated { Guard: "web" } a && ReferenceEquals(a.User, ada));
        Assert.DoesNotContain(auth.Events, e => e is Login);

        // The application signs the user out: acting stops, as Laravel's guard forgets its user.
        (await app.PostAsync("/logout")).AssertRedirect("/");
        Assert.Null(app.ActingAsUser);
        (await app.GetAsync("/dashboard")).AssertRedirect("/login");
        (await app.GetAsync("/current")).AssertSeeText("current:nobody");
    }

    [Fact]
    public async Task ActingAs_on_a_named_guard_makes_it_the_default_guard()
    {
        var (app, auth) = Create();
        await using var _ = app;
        var ada = Ada(auth);

        (await app.ActingAs(ada, "api").GetAsync("/api/token-guard")).AssertOk().AssertSeeText("api:Ada");
        // Auth::shouldUse('api'): requests without a guard of their own see the api guard's user.
        (await app.GetAsync("/dashboard")).AssertOk().AssertSeeText("dashboard:Ada");
        // Sanctum checks the web session first, then the bearer token: the api guard's user is not Sanctum's.
        (await app.GetAsync("/api/user")).AssertUnauthorized();
        Assert.Same(ada, app.ActingAsUser!.User);
    }

    [Fact]
    public async Task ActingAs_an_undefined_guard_throws_as_Auth_guard_does()
    {
        var (app, auth) = Create();
        await using var _ = app;
        var error = Assert.Throws<InvalidOperationException>(() => app.ActingAs(Ada(auth), "admin"));
        Assert.Equal("Auth guard [admin] is not defined.", error.Message);
        Assert.Null(app.ActingAsUser);
    }

    [Fact]
    public async Task Sanctum_ActingAs_gives_a_token_with_the_listed_abilities()
    {
        var (app, auth) = Create();
        await using var _ = app;
        var ada = Sanctum.ActingAs(app, Ada(auth), ["posts:read"]);

        Assert.IsType<ActingAsToken>(((IHasApiTokens)ada).CurrentAccessToken);
        (await app.GetAsync("/api/user")).AssertOk().AssertSeeText("user:Ada:none:True");
        (await app.GetAsync("/api/posts")).AssertForbidden();   // abilities: posts:read and posts:list
        (await app.GetAsync("/api/any")).AssertOk().AssertSeeText("any"); // ability: posts:read or posts:write
        (await app.GetAsync("/api/either")).AssertOk().AssertSeeText("either:Ada");
    }

    [Fact]
    public async Task Sanctum_ActingAs_with_star_can_do_anything_and_with_none_can_do_nothing()
    {
        var (app, auth) = Create();
        await using var _ = app;
        Sanctum.ActingAs(app, Ada(auth), ["*"]);
        (await app.GetAsync("/api/posts")).AssertOk().AssertSeeText("posts");

        Sanctum.ActingAs(app, Ada(auth));
        (await app.GetAsync("/api/user")).AssertOk().AssertSeeText("user:Ada:none:False");
        (await app.GetAsync("/api/any")).AssertForbidden();
    }

    [Fact]
    public async Task Sanctum_ActingAs_needs_its_guard()
    {
        var (app, auth) = Create();
        await using var _ = app;
        var error = Assert.Throws<InvalidOperationException>(() => Sanctum.ActingAs(app, Ada(auth), ["*"], guard: "admin-sanctum"));
        Assert.Equal("Auth guard [admin-sanctum] is not defined.", error.Message);
    }

    [Fact]
    public async Task An_application_without_AddAuth_keeps_the_M9_session_login()
    {
        await using var app = TestApplication.Create(Application.Configure()
            .WithServices(static s => s.AddWeb())
            .WithRoutes(static r => r.Map(static router => router.Web().Group(static web =>
                web.Get("/me", static (_, request) => ValueTask.FromResult(Response.Text("me:" + (request.GetUser<string>() ?? "nobody"))))))));
        Assert.IsType<SessionActingAsDriver>(app.ActingAsDriver);
        (await app.ActingAs("ada", id: "1").GetAsync("/me")).AssertSeeText("me:ada").AssertSessionHas("_auth_id", "1");
        Assert.Throws<InvalidOperationException>(() => Sanctum.ActingAs(app, "ada"));
        app.ActingAs("ada", "api", id: "1");
        await Assert.ThrowsAsync<NotSupportedException>(() => app.GetAsync("/me"));
    }
}
