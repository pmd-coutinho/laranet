#if (!noTwoFactor)
using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

/// <summary>
/// <c>config/fortify.json</c> <c>two_factor_authentication.enabled: false</c> closes every two-factor route, as Fortify does by
/// not registering them: a 404 for guests and signed-in users alike, with no rebuild.
/// </summary>
public sealed class FortifySwitchesTest
{
    private static ConfigTree TwoFactor(bool enabled) => new()
    {
        ["fortify"] = new ConfigTree { ["two_factor_authentication"] = new ConfigTree { ["enabled"] = enabled } },
    };

    private static readonly (string Method, string Path)[] Routes =
    [
        ("GET", "/two-factor-challenge"),
        ("POST", "/two-factor-challenge"),
        ("POST", "/user/two-factor-authentication"),
        ("DELETE", "/user/two-factor-authentication"),
        ("POST", "/user/confirmed-two-factor-authentication"),
        ("GET", "/user/two-factor-qr-code"),
        ("GET", "/user/two-factor-secret-key"),
        ("GET", "/user/two-factor-recovery-codes"),
        ("POST", "/user/two-factor-recovery-codes"),
    ];

    private static Task<LaraNet.Testing.TestResponse> Send(LaraNet.Testing.TestApplication app, string method, string path) => method switch
    {
        "GET" => app.GetAsync(path),
        "POST" => app.PostJsonAsync(path, new JsonObject()),
        _ => app.DeleteJsonAsync(path, new JsonObject()),
    };

    [Fact]
    public async Task Every_Two_Factor_Route_Answers_404_To_A_Guest_When_It_Is_Off_In_config_fortify()
    {
        await using var env = await StarterKitTestApp.CreateAsync(config: TwoFactor(false));
        foreach (var (method, path) in Routes)
            (await Send(env.App, method, path)).AssertStatus(404);
    }

    [Fact]
    public async Task Every_Two_Factor_Route_Answers_404_To_A_Signed_In_User_When_It_Is_Off_In_config_fortify()
    {
        await using var env = await StarterKitTestApp.CreateAsync(config: TwoFactor(false));
        var user = await env.SeedUserAsync("off@example.com", "password");
        foreach (var (method, path) in Routes)
            (await Send(env.App.ActingAs(user), method, path)).AssertStatus(404);
    }

    [Fact]
    public async Task The_Two_Factor_Routes_Exist_While_It_Is_On()
    {
        await using var env = await StarterKitTestApp.CreateAsync(config: TwoFactor(true));
        var user = await env.SeedUserAsync("on@example.com", "password");
        foreach (var (method, path) in Routes)
        {
            Assert.NotEqual(404, (await Send(env.App, method, path)).StatusCode);
            Assert.NotEqual(404, (await Send(env.App.ActingAs(user), method, path)).StatusCode);
        }
    }
}
#endif
