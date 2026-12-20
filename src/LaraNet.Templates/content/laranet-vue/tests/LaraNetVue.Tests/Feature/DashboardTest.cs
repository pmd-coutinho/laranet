using Xunit;

namespace LaraNetVue.Tests.Feature;

public sealed class DashboardTest
{
    [Fact]
    public async Task Guests_Are_Redirected_To_The_Login_Page()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Authenticated_Users_Can_Visit_The_Dashboard()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync(verified: true);
        (await env.App.ActingAs(user).GetAsync("/dashboard")).AssertOk();
    }
}
