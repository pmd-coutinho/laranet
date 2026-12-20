using System.Text.Json.Nodes;
using LaraNet.Testing.Time;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class PasswordConfirmationTest
{
    [Fact]
    public async Task Confirm_Password_Screen_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync(verified: true);
        var res = await env.App.ActingAs(user).WithInertia().GetAsync("/user/confirm-password");
        res.AssertOk();
        res.AssertInertia(page => page.Component("auth/ConfirmPassword").Etc());
    }

    [Fact]
    public async Task Password_Confirmation_Requires_Authentication()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/user/confirm-password")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Confirmed_Password_Status_Returns_Json_False_When_Missing()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("cps-missing@example.com", "password", verified: true);

        var res = await env.App.ActingAs(user).GetAsync("/user/confirmed-password-status");
        res.AssertOk();
        Assert.Contains("application/json", res.Header("Content-Type"), StringComparison.OrdinalIgnoreCase);
        res.AssertJson(json => json.Where("confirmed", false));
    }

    [Fact]
    public async Task Confirmed_Password_Status_Returns_Json_True_When_Fresh()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("cps-fresh@example.com", "password", verified: true);

        await env.App.ActingAs(user).PostJsonAsync("/user/confirm-password", new JsonObject { ["password"] = "password" });
        var res = await env.App.GetAsync("/user/confirmed-password-status");
        res.AssertOk();
        Assert.Contains("application/json", res.Header("Content-Type"), StringComparison.OrdinalIgnoreCase);
        res.AssertJson(json => json.Where("confirmed", true));
    }

    [Fact]
    public async Task Confirmed_Password_Status_Returns_Json_False_When_Expired()
    {
        var clock = new TestClock();
        clock.TravelTo(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var env = await StarterKitTestApp.CreateAsync(time: clock);
        var user = await env.SeedUserAsync("cps-expired@example.com", "password", verified: true);

        await env.App.ActingAs(user).PostJsonAsync("/user/confirm-password", new JsonObject { ["password"] = "password" });
        var fresh = await env.App.GetAsync("/user/confirmed-password-status");
        fresh.AssertOk();
        fresh.AssertJson(json => json.Where("confirmed", true));

        // Advance past the default 3-hour (10,800 s) confirmation timeout
        clock.Travel(TimeSpan.FromSeconds(10801));

        var expired = await env.App.GetAsync("/user/confirmed-password-status");
        expired.AssertOk();
        Assert.Contains("application/json", expired.Header("Content-Type"), StringComparison.OrdinalIgnoreCase);
        expired.AssertJson(json => json.Where("confirmed", false));
    }
}
