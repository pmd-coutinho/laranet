using System.Text.Json.Nodes;
using LaraNet.Core.Auth.TwoFactor;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class AuthenticationTest
{
    [Fact]
    public async Task Login_Screen_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/login")).AssertOk();
    }

    [Fact]
    public async Task Users_Can_Authenticate_Using_The_Login_Screen()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("alice@example.com", "password");

        var res = await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "password" });
        res.AssertRedirect("/dashboard");
        (await env.App.GetAsync("/dashboard")).AssertOk();
    }

#if (noTwoFactor)
    // Created with --noTwoFactor: a user who has a two-factor secret from elsewhere still logs in with the password alone.
    [Fact]
    public async Task Login_Never_Asks_For_A_Two_Factor_Code()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("tf@example.com", "password");

        using (var scope = env.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tf = scope.ServiceProvider.GetRequiredService<TwoFactorAuthenticationProvider>();
            var entity = await db.Users.FindAsync(user.Id);
            entity!.TwoFactorSecret = tf.EncryptSecret(tf.GenerateSecretKey());
            entity.TwoFactorRecoveryCodes = tf.EncryptRecoveryCodes(tf.GenerateRecoveryCodes());
            entity.TwoFactorConfirmedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var res = await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "password" });
        res.AssertRedirect("/dashboard");
        (await env.App.GetAsync("/dashboard")).AssertOk();
    }
#else
    [Fact]
    public async Task Users_With_Two_Factor_Enabled_Are_Redirected_To_Two_Factor_Challenge()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("tf@example.com", "password");

        using (var scope = env.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tf = scope.ServiceProvider.GetRequiredService<TwoFactorAuthenticationProvider>();
            var entity = await db.Users.FindAsync(user.Id);
            entity!.TwoFactorSecret = tf.EncryptSecret(tf.GenerateSecretKey());
            entity.TwoFactorRecoveryCodes = tf.EncryptRecoveryCodes(tf.GenerateRecoveryCodes());
            entity.TwoFactorConfirmedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var res = await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "password" });
        res.AssertRedirect("/two-factor-challenge");
        res.AssertSessionHas("login.id", user.Id.ToString());
        // User must remain a guest until the two-factor challenge is completed
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }
#endif

    [Fact]
    public async Task Users_Can_Not_Authenticate_With_Invalid_Password()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("bob@example.com", "password");

        var res = await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "wrong-password" });
        res.AssertStatus(302);
        res.AssertSessionHasErrors("email");
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Users_Can_Logout()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("carol@example.com", "password");

        var res = await env.App.ActingAs(user).PostJsonAsync("/logout", new JsonObject());
        res.AssertRedirect("/");
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Users_Are_Rate_Limited()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        await env.SeedUserAsync("rate@example.com", "password");

        for (var i = 0; i < 5; i++)
            await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = "rate@example.com", ["password"] = "wrong" });

        // Even with the correct password, the 6th attempt must be rejected by the rate limiter with auth.throttle
        var res = await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = "rate@example.com", ["password"] = "password" });
        res.AssertStatus(302);
        res.AssertSessionHasErrors("email");
        var loginPage = await env.App.GetAsync("/login");
        Assert.Contains("Too many login attempts", loginPage.Content, StringComparison.OrdinalIgnoreCase);
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }
}
