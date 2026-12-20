using System.Text.Json.Nodes;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Settings;

public sealed class ProfileUpdateTest
{
    [Fact]
    public async Task Profile_Page_Is_Displayed()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync(verified: true);
        (await env.App.ActingAs(user).GetAsync("/settings/profile")).AssertOk();
    }

    [Fact]
    public async Task Profile_Information_Can_Be_Updated()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("old@example.com", verified: true);

        var res = await env.App.ActingAs(user).PatchJsonAsync("/settings/profile", new JsonObject
        {
            ["name"] = "Test User",
            ["email"] = "new@example.com",
        });
        res.AssertSessionHasNoErrors();
        res.AssertRedirect("/settings/profile");

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var refreshed = await db.Users.FindAsync(user.Id);
        Assert.Equal("Test User", refreshed!.Name);
        Assert.Equal("new@example.com", refreshed.Email);
        Assert.Null(refreshed.EmailVerifiedAt);
    }

    [Fact]
    public async Task Email_Verification_Status_Is_Unchanged_When_The_Email_Address_Is_Unchanged()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("same@example.com", verified: true);

        var res = await env.App.ActingAs(user).PatchJsonAsync("/settings/profile", new JsonObject
        {
            ["name"] = "Updated Name",
            ["email"] = "same@example.com",
        });
        res.AssertSessionHasNoErrors();
        res.AssertRedirect("/settings/profile");

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull((await db.Users.FindAsync(user.Id))!.EmailVerifiedAt);
    }

    [Fact]
    public async Task User_Can_Delete_Their_Account()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("del@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).DeleteJsonAsync("/settings/profile", new JsonObject { ["password"] = "password" });
        res.AssertSessionHasNoErrors();
        res.AssertRedirect("/");
        await env.Db.AssertDatabaseMissing("users", ("email", "del@example.com"));
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Correct_Password_Must_Be_Provided_To_Delete_Account()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("keep@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).DeleteJsonAsync("/settings/profile", new JsonObject { ["password"] = "wrong-password" });
        res.AssertStatus(302);
        res.AssertSessionHasErrors("password");
        await env.Db.AssertDatabaseHas("users", ("email", "keep@example.com"));
    }
}
