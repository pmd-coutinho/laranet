using LaraNet.Testing;
using Xunit;

namespace LaraNet.Tests.Testing;

/// <summary>M19: the in-process client against the sample app: requests, the cookie jar, the CSRF token, login.</summary>
public sealed class TestApplicationM19Tests
{
    [Fact]
    public async Task Get_RunsTheRealPipeline_InProcess()
    {
        await using var app = M19Apps.InMemory();
        (await app.GetAsync("/health")).AssertOk().AssertContent("OK").AssertHeader("Content-Type", "text/plain; charset=utf-8");
        (await app.GetAsync("/nope")).AssertNotFound();
    }

    [Fact]
    public async Task LoginPage_RendersTheBladeView_AndStartsASession()
    {
        await using var app = M19Apps.InMemory();
        var response = await app.GetAsync("/login");
        response.AssertOk()
            .AssertViewIs("pages.auth.login")
            .AssertSee("name=\"_token\"", escape: false)
            .AssertCookie("laranet_session")
            .AssertPlainCookie("XSRF-TOKEN");
        Assert.NotNull(response.Session);
        Assert.Contains("laranet_session", app.Cookies.Keys);
    }

    [Fact]
    public async Task Login_SendsTheCsrfTokenAutomatically_AndTheSessionCarriesOver()
    {
        await using var app = M19Apps.InMemory();
        (await app.PostAsync("/login", [new("email", M19Apps.Ada.Email), new("password", "password")]))
            .AssertRedirect("/")
            .AssertSessionHas("status")
            // M17's session guard keeps the user under Laravel's own key, login_web_<sha1 of the guard class>.
            .AssertSessionHas("login_web_" + LaraNet.Core.Auth.SessionGuard.ClassHash, "1")
            .AssertSessionMissing("_auth_id");
        (await app.GetAsync("/")).AssertOk().AssertSee("Ada Lovelace");
    }

    [Fact]
    public async Task Login_WithoutTheToken_Is419()
    {
        await using var app = M19Apps.InMemory();
        (await app.WithoutAutomaticCsrfToken().PostAsync("/login", [new("email", M19Apps.Ada.Email), new("password", "password")]))
            .AssertStatus(419);
    }

    [Fact]
    public async Task FailedLogin_RedirectsBackWithErrorsAndInput()
    {
        await using var app = M19Apps.InMemory();
        await app.GetAsync("/login");
        (await app.PostAsync("/login", [new("email", M19Apps.Ada.Email), new("password", "wrong")], [new("Referer", "http://localhost/login")]))
            .AssertRedirect("/login")
            .AssertSessionHasErrors("email")
            .AssertSessionHasInput("email", M19Apps.Ada.Email);
    }

    [Fact]
    public async Task ActingAs_SignsTheUserIn()
    {
        await using var app = M19Apps.InMemory();
        (await app.ActingAs(M19Apps.Ada).GetAsync("/")).AssertOk().AssertSee("Ada Lovelace");
        (await app.PostAsync("/logout")).AssertRedirect("/");
        Assert.Null(app.ActingAsUser);
        (await app.GetAsync("/")).AssertOk().AssertDontSee("Ada Lovelace");
    }
}
