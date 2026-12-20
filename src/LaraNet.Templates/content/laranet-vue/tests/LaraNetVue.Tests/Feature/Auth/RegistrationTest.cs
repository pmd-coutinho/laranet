using System.Text.Json.Nodes;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class RegistrationTest
{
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
}
