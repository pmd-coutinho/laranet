using System.Text.Json.Nodes;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class RegistrationTest
{
#if (noRegister)
    // Created with --noRegister: public registration does not exist, and no page offers it.
    [Fact]
    public async Task Registration_Routes_Do_Not_Exist()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/register")).AssertStatus(404);
        var res = await env.App.PostJsonAsync("/register", new JsonObject
        {
            ["name"] = "Test User",
            ["email"] = "test@example.com",
            ["password"] = "password123",
            ["password_confirmation"] = "password123",
        });
        res.AssertStatus(404);
        await env.Db.AssertDatabaseMissing("users", ("email", "test@example.com"));
    }

    [Fact]
    public async Task Welcome_And_Login_Pages_Do_Not_Offer_Registration()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.WithInertia().GetAsync("/")).AssertInertia(page => page.Component("Welcome").Where("canRegister", false).Etc());
        (await env.App.WithInertia().GetAsync("/login")).AssertInertia(page => page.Component("auth/Login").Where("canRegister", false).Etc());
    }
#else
    [Fact]
    public async Task Registration_Screen_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/register")).AssertOk();
    }

    [Fact]
    public async Task New_Users_Can_Register()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var res = await env.App.PostJsonAsync("/register", new JsonObject
        {
            ["name"] = "Test User",
            ["email"] = "test@example.com",
            ["password"] = "password123",
            ["password_confirmation"] = "password123",
        });
        res.AssertRedirect("/dashboard");
        await env.Db.AssertDatabaseHas("users", ("email", "test@example.com"));
        // Registered user must be authenticated in the session
        (await env.App.GetAsync("/settings/profile")).AssertOk();
    }
#endif
}
