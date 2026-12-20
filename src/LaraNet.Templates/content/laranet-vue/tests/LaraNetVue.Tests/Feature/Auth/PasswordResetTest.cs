using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Hashing;
using LaraNet.Notifications;
using LaraNet.Testing.Fakes;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class PasswordResetTest
{
    [Fact]
    public async Task Reset_Password_Link_Screen_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/forgot-password")).AssertOk();
    }

    [Fact]
    public async Task Reset_Password_Link_Can_Be_Requested()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var notifications = LaraNet.Testing.Fakes.Notification.Fake(env.App);
        var user = await env.SeedUserAsync("reset@example.com");

        var res = await env.App.PostJsonAsync("/forgot-password", new JsonObject { ["email"] = user.Email });
        res.AssertStatus(302);
        await env.Db.AssertDatabaseHas("password_reset_tokens", ("email", user.Email));
        notifications.AssertSentTo<ResetPassword>(user);
    }

    [Fact]
    public async Task Reset_Password_Screen_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/reset-password/some-token?email=test@example.com")).AssertOk();
    }

    [Fact]
    public async Task Password_Can_Be_Reset_With_Valid_Token()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("reset-ok@example.com", "old-password");

        string token;
        using (var scope = env.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<PasswordBrokerManager>();
            token = await manager.Broker().CreateTokenAsync(user);
        }

        var res = await env.App.PostJsonAsync("/reset-password", new JsonObject
        {
            ["token"] = token,
            ["email"] = user.Email,
            ["password"] = "new-password-123",
            ["password_confirmation"] = "new-password-123",
        });
        res.AssertSessionHasNoErrors();
        res.AssertRedirect("/login");

        using var verifyScope = env.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = verifyScope.ServiceProvider.GetRequiredService<IHasher>();
        Assert.True(hasher.Check("new-password-123", (await db.Users.FindAsync(user.Id))!.Password));
    }

    [Fact]
    public async Task Password_Cannot_Be_Reset_With_Invalid_Token()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("reset-bad@example.com", "old-password");

        var res = await env.App.PostJsonAsync("/reset-password", new JsonObject
        {
            ["token"] = "wrong-token",
            ["email"] = user.Email,
            ["password"] = "new-password-123",
            ["password_confirmation"] = "new-password-123",
        });
        res.AssertStatus(302);
        res.AssertSessionHasErrors("email");

        using var verifyScope = env.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = verifyScope.ServiceProvider.GetRequiredService<IHasher>();
        Assert.True(hasher.Check("old-password", (await db.Users.FindAsync(user.Id))!.Password));
    }
}
