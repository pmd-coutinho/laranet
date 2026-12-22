using System.Text.Json.Nodes;
using LaraNet.Core.Hashing;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Settings;

public sealed class SecurityTest
{
    [Fact]
    public async Task Security_Page_Is_Displayed()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("sec@example.com", "password", verified: true);

        await env.App.ActingAs(user).PostJsonAsync("/user/confirm-password", new JsonObject { ["password"] = "password" });
        var res = await env.App.WithInertia().GetAsync("/settings/security");
        res.AssertOk();
        res.AssertInertia(page => page
            .Component("settings/Security")
#if (noTwoFactor)
            .Where("canManageTwoFactor", false)
#else
            .Where("canManageTwoFactor", true)
#endif
            .Where("twoFactorEnabled", false)
            .Etc());
    }

    [Fact]
    public async Task Password_Can_Be_Updated()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("pw@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).PutJsonAsync("/settings/password", new JsonObject
        {
            ["current_password"] = "password",
            ["password"] = "new-password-123",
            ["password_confirmation"] = "new-password-123",
        });
        res.AssertSessionHasNoErrors();
        res.AssertStatus(302);

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IHasher>();
        Assert.True(hasher.Check("new-password-123", (await db.Users.FindAsync(user.Id))!.Password));
    }

    [Fact]
    public async Task Correct_Password_Must_Be_Provided_To_Update_Password()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("pw-bad@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).PutJsonAsync("/settings/password", new JsonObject
        {
            ["current_password"] = "wrong-password",
            ["password"] = "new-password-123",
            ["password_confirmation"] = "new-password-123",
        });
        res.AssertStatus(302);
        res.AssertSessionHasErrors("current_password");
    }

#if (!noTwoFactor)
    [Fact]
    public async Task Security_Page_Requires_Password_Confirmation_When_Enabled()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync(verified: true);
        (await env.App.ActingAs(user).GetAsync("/settings/security")).AssertRedirect("/user/confirm-password");
    }

    [Fact]
    public async Task Security_Page_Does_Not_Require_Password_Confirmation_When_Disabled()
    {
        await using var env = await StarterKitTestApp.CreateAsync(tf => tf.ConfirmPassword = false);
        var user = await env.SeedUserAsync("tf-noconfirm@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).WithInertia().GetAsync("/settings/security");
        res.AssertOk();
        res.AssertInertia(page => page
            .Component("settings/Security")
            .Where("canManageTwoFactor", true)
            .Where("twoFactorEnabled", false)
            .Etc());
    }
#endif

    [Fact]
    public async Task Security_Page_Renders_Without_Two_Factor_When_Feature_Is_Disabled()
    {
        await using var env = await StarterKitTestApp.CreateAsync(tf => tf.Enabled = false);
        var user = await env.SeedUserAsync("tf-disabled@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).WithInertia().GetAsync("/settings/security");
        res.AssertOk();
        res.AssertInertia(page => page
            .Component("settings/Security")
            .Where("canManageTwoFactor", false)
            .Etc());
    }

    [Fact]
    public async Task Password_Update_Is_Rate_Limited_After_Six_Requests()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("pw-throttle@example.com", "password", verified: true);

        for (var i = 0; i < 6; i++)
        {
            var res = await env.App.ActingAs(user).PutJsonAsync("/settings/password", new JsonObject
            {
                ["current_password"] = "wrong-password",
                ["password"] = "new-password-123",
                ["password_confirmation"] = "new-password-123",
            });
            res.AssertStatus(302);
        }

        var throttled = await env.App.ActingAs(user).PutJsonAsync("/settings/password", new JsonObject
        {
            ["current_password"] = "wrong-password",
            ["password"] = "new-password-123",
            ["password_confirmation"] = "new-password-123",
        });
        throttled.AssertStatus(429);
    }
}
