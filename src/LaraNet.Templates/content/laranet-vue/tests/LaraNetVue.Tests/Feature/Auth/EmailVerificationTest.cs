using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Web;
using LaraNet.Testing.Fakes;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class EmailVerificationTest
{
    private static string Sha1Hex(string input)
        => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(input)));

    [Fact]
    public async Task Email_Verification_Screen_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync(verified: false);
        var res = await env.App.ActingAs(user).WithInertia().GetAsync("/email/verify");
        res.AssertOk();
        res.AssertInertia(page => page.Component("auth/VerifyEmail").Etc());
    }

    [Fact]
    public async Task Email_Can_Be_Verified()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var events = LaraNet.Testing.Fakes.Event.Fake(env.App);
        var user = await env.SeedUserAsync("verify-ok@example.com", verified: false);

        var signer = env.Services.GetRequiredService<UrlSigner>();
        var url = signer.TemporarySignedRoute(null, "verification.verify", DateTimeOffset.UtcNow.AddMinutes(60),
            [("id", user.Id.ToString()), ("hash", Sha1Hex(user.Email))]);

        var res = await env.App.ActingAs(user).GetAsync(url);
        res.AssertRedirect("/dashboard?verified=1");
        events.AssertDispatched<Verified>();

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull((await db.Users.FindAsync(user.Id))!.EmailVerifiedAt);
    }

    [Fact]
    public async Task Email_Is_Not_Verified_With_Invalid_Hash()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("verify-bad@example.com", verified: false);

        var signer = env.Services.GetRequiredService<UrlSigner>();
        var url = signer.TemporarySignedRoute(null, "verification.verify", DateTimeOffset.UtcNow.AddMinutes(60),
            [("id", user.Id.ToString()), ("hash", "invalid-hash")]);

        (await env.App.ActingAs(user).GetAsync(url)).AssertStatus(403);

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Null((await db.Users.FindAsync(user.Id))!.EmailVerifiedAt);
    }

    [Fact]
    public async Task Email_Is_Not_Verified_With_Invalid_User_Id()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("verify-uid@example.com", verified: false);

        var signer = env.Services.GetRequiredService<UrlSigner>();
        var url = signer.TemporarySignedRoute(null, "verification.verify", DateTimeOffset.UtcNow.AddMinutes(60),
            [("id", (user.Id + 999).ToString()), ("hash", Sha1Hex(user.Email))]);

        (await env.App.ActingAs(user).GetAsync(url)).AssertStatus(403);

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Null((await db.Users.FindAsync(user.Id))!.EmailVerifiedAt);
    }

    [Fact]
    public async Task Verified_User_Is_Redirected_To_Dashboard_From_Verification_Prompt()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync(verified: true);
        (await env.App.ActingAs(user).GetAsync("/email/verify")).AssertRedirect("/dashboard");
    }

    [Fact]
    public async Task Already_Verified_User_Visiting_Verification_Link_Is_Redirected_Without_Re_Verifying()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var events = LaraNet.Testing.Fakes.Event.Fake(env.App);
        var user = await env.SeedUserAsync("already@example.com", verified: true);
        DateTimeOffset? original;
        using (var before = env.Services.CreateScope())
            original = (await before.ServiceProvider.GetRequiredService<AppDbContext>().Users.FindAsync(user.Id))!.EmailVerifiedAt;

        var signer = env.Services.GetRequiredService<UrlSigner>();
        var url = signer.TemporarySignedRoute(null, "verification.verify", DateTimeOffset.UtcNow.AddMinutes(60),
            [("id", user.Id.ToString()), ("hash", Sha1Hex(user.Email))]);

        var res = await env.App.ActingAs(user).GetAsync(url);
        res.AssertRedirect("/dashboard?verified=1");
        events.AssertNotDispatched<Verified>();

        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(original, (await db.Users.FindAsync(user.Id))!.EmailVerifiedAt);
    }

    [Fact]
    public async Task Verification_Verify_Route_Is_Rate_Limited_After_Six_Requests()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("verify-throttle@example.com", verified: true);

        var signer = env.Services.GetRequiredService<UrlSigner>();
        var url = signer.TemporarySignedRoute(null, "verification.verify", DateTimeOffset.UtcNow.AddMinutes(60),
            [("id", user.Id.ToString()), ("hash", Sha1Hex(user.Email))]);

        for (var i = 0; i < 6; i++)
            (await env.App.ActingAs(user).GetAsync(url)).AssertRedirect("/dashboard?verified=1");

        (await env.App.ActingAs(user).GetAsync(url)).AssertStatus(429);
    }
}
