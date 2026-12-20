using System.Text.Json.Nodes;
using LaraNet.Core.Auth.TwoFactor;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Auth;

public sealed class TwoFactorChallengeTest
{
    [Fact]
    public async Task Two_Factor_Challenge_Redirects_To_Login_When_Not_Authenticated()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/two-factor-challenge")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Two_Factor_Challenge_Can_Be_Rendered()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("challenge@example.com", "password");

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

        var loginRes = await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "password" });
        loginRes.AssertRedirect("/two-factor-challenge");

        var res = await env.App.WithInertia().GetAsync("/two-factor-challenge");
        res.AssertOk();
        res.AssertInertia(page => page.Component("auth/TwoFactorChallenge").Etc());
    }
}
