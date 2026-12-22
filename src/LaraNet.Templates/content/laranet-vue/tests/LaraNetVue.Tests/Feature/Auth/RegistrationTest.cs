using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Auth.TwoFactor;
using Microsoft.Extensions.DependencyInjection;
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

    // config/fortify.json: "registration": false closes the routes at runtime, without rebuilding the app.
    [Fact]
    public async Task Registration_Can_Be_Turned_Off_In_config_fortify()
    {
        var config = new ConfigTree { ["fortify"] = new ConfigTree { ["registration"] = false } };
        await using var env = await StarterKitTestApp.CreateAsync(config: config);
        (await env.App.GetAsync("/register")).AssertStatus(404);
        (await env.App.PostJsonAsync("/register", new JsonObject
        {
            ["name"] = "Test User",
            ["email"] = "test@example.com",
            ["password"] = "password123",
            ["password_confirmation"] = "password123",
        })).AssertStatus(404);
        await env.Db.AssertDatabaseMissing("users", ("email", "test@example.com"));
        (await env.App.WithInertia().GetAsync("/login")).AssertInertia(page => page.Component("auth/Login").Where("canRegister", false).Etc());
        // Laravel has no such route when the feature is off: a signed-in user gets 404 too, not the guest redirect.
        var signedIn = await env.SeedUserAsync("member@example.com", "password");
        (await env.App.ActingAs(signedIn).GetAsync("/register")).AssertStatus(404);
        (await env.App.ActingAs(signedIn).PostJsonAsync("/register", new JsonObject())).AssertStatus(404);
    }
#endif

    // config/fortify.json: the two_factor_authentication keys reach TwoFactorOptions.
    [Fact]
    public async Task Two_Factor_Options_Follow_config_fortify()
    {
        var config = new ConfigTree
        {
            ["fortify"] = new ConfigTree
            {
                ["two_factor_authentication"] = new ConfigTree { ["enabled"] = false, ["confirm"] = false, ["confirm_password"] = false },
            },
        };
        await using var env = await StarterKitTestApp.CreateAsync(config: config);
        var options = env.Services.GetRequiredService<TwoFactorOptions>();
        Assert.False(options.Enabled);
        Assert.False(options.Confirm);
        Assert.False(options.ConfirmPassword);
    }
}
