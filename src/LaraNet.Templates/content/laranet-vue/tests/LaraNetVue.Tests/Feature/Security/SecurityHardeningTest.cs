using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Encryption;
using LaraNet.Core.Hosting;
using LaraNet.Testing.Time;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNetVue.Tests.Feature.Security;

public sealed class SecurityHardeningTest
{
#if (noTwoFactor)
    // Created with --noTwoFactor: none of the two-factor endpoints exist.
    [Fact]
    public async Task Two_Factor_Routes_Do_Not_Exist()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        (await env.App.GetAsync("/two-factor-challenge")).AssertStatus(404);
        (await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["code"] = "000000" })).AssertStatus(404);

        var user = await env.SeedUserAsync("tf-absent@example.com", "password", verified: true);
        await env.App.ActingAs(user).PostJsonAsync("/user/confirm-password", new JsonObject { ["password"] = "password" });
        (await env.App.PostJsonAsync("/user/two-factor-authentication", new JsonObject())).AssertStatus(404);
        (await env.App.GetAsync("/user/two-factor-qr-code")).AssertStatus(404);
        (await env.App.GetAsync("/user/two-factor-secret-key")).AssertStatus(404);
        (await env.App.GetAsync("/user/two-factor-recovery-codes")).AssertStatus(404);
        (await env.App.PostJsonAsync("/user/confirmed-two-factor-authentication", new JsonObject { ["code"] = "000000" })).AssertStatus(404);
    }
#else
    [Fact]
    public async Task Full_TwoFactor_Lifecycle_Encrypts_At_Rest_And_Enforces_Single_Use_Codes()
    {
        var clock = new TestClock();
        clock.TravelTo(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var env = await StarterKitTestApp.CreateAsync(time: clock);
        var user = await env.SeedUserAsync("2fa@example.com", "secret-pass", verified: true);

        // Confirm password first
        var confirmPass = await env.App.ActingAs(user)
            .PostJsonAsync("/user/confirm-password", new JsonObject { ["password"] = "secret-pass" });
        confirmPass.AssertRedirect("/dashboard");

        // Enable 2FA
        var enable = await env.App.PostJsonAsync("/user/two-factor-authentication", new JsonObject());
        enable.AssertStatus(302);

        // Secret and recovery codes must be encrypted at rest
        string rawSecret;
        string rawCodes;
        using (var scope = env.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var reloaded = await db.Users.FindAsync(user.Id);
            Assert.NotNull(reloaded);
            rawSecret = reloaded!.TwoFactorSecret!;
            rawCodes = reloaded.TwoFactorRecoveryCodes!;
            Assert.NotNull(rawSecret);
            Assert.NotNull(rawCodes);
            Assert.Null(reloaded.TwoFactorConfirmedAt);
        }

        // Fetch QR SVG & plaintext secret key
        var qrRes = await env.App.GetAsync("/user/two-factor-qr-code");
        qrRes.AssertOk();
        using (var qrJson = JsonDocument.Parse(qrRes.Content))
        {
            var svg = qrJson.RootElement.GetProperty("svg").GetString()!;
            Assert.StartsWith("<svg ", svg, StringComparison.Ordinal);
        }

        var keyRes = await env.App.GetAsync("/user/two-factor-secret-key");
        keyRes.AssertOk();
        Assert.DoesNotContain(rawSecret, keyRes.Content);

        using var json = JsonDocument.Parse(keyRes.Content);
        var plainSecret = json.RootElement.GetProperty("secretKey").GetString()!;
        Assert.NotEqual(plainSecret, rawSecret);

        // Confirm with invalid code fails
        var badConfirm = await env.App.PostJsonAsync("/user/confirmed-two-factor-authentication", new JsonObject { ["code"] = "000000" });
        badConfirm.AssertStatus(302);

        // Confirm with valid TOTP succeeds
        var confirmCode = Totp.ComputeCode(plainSecret, clock.GetUtcNow());
        var okConfirm = await env.App.PostJsonAsync("/user/confirmed-two-factor-authentication", new JsonObject { ["code"] = confirmCode });
        okConfirm.AssertStatus(302);

        // Fetch recovery codes
        var codesRes = await env.App.GetAsync("/user/two-factor-recovery-codes");
        codesRes.AssertOk();
        var codes = JsonSerializer.Deserialize<string[]>(codesRes.Content)!;
        Assert.Equal(8, codes.Length);
        Assert.DoesNotContain(codes[0], rawCodes);

        // Sensitive fields never appear in Inertia props
        var profileRes = await env.App.GetAsync("/settings/profile");
        profileRes.AssertOk();
        Assert.DoesNotContain("two_factor_secret", profileRes.Content);
        Assert.DoesNotContain("two_factor_recovery_codes", profileRes.Content);
        Assert.DoesNotContain(rawSecret, profileRes.Content);

        // Log out and log back in to enter the 2FA challenge
        (await env.App.PostJsonAsync("/logout", new JsonObject())).AssertRedirect("/");
        (await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "secret-pass" }))
            .AssertRedirect("/two-factor-challenge");

        // Replaying the TOTP code already used for confirmation must be rejected
        var replay = await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["code"] = confirmCode });
        replay.AssertRedirect("/two-factor-challenge");
        replay.AssertSessionHasErrors("code");
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");

        // Advance one TOTP step (30s): a fresh TOTP code completes login
        clock.Travel(TimeSpan.FromSeconds(30));
        var nextCode = Totp.ComputeCode(plainSecret, clock.GetUtcNow());
        (await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["code"] = nextCode }))
            .AssertRedirect("/dashboard");
        (await env.App.GetAsync("/dashboard")).AssertOk();

        // Recovery code works once, then is consumed and rejected on reuse
        (await env.App.PostJsonAsync("/logout", new JsonObject())).AssertRedirect("/");
        (await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "secret-pass" }))
            .AssertRedirect("/two-factor-challenge");
        (await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["recovery_code"] = codes[0] }))
            .AssertRedirect("/dashboard");
        (await env.App.GetAsync("/dashboard")).AssertOk();

        (await env.App.PostJsonAsync("/logout", new JsonObject())).AssertRedirect("/");
        (await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "secret-pass" }))
            .AssertRedirect("/two-factor-challenge");
        var reusedRecovery = await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["recovery_code"] = codes[0] });
        reusedRecovery.AssertRedirect("/two-factor-challenge");
        reusedRecovery.AssertSessionHasErrors("recovery_code");
        (await env.App.GetAsync("/dashboard")).AssertRedirect("/login");
    }

    [Fact]
    public async Task Two_Factor_Challenge_Is_Rate_Limited_After_Five_Failed_Attempts()
    {
        await using var env = await StarterKitTestApp.CreateAsync();
        var user = await env.SeedUserAsync("tf-throttle@example.com", "password");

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

        await env.App.PostJsonAsync("/login", new JsonObject { ["email"] = user.Email, ["password"] = "password" });

        for (var i = 0; i < 5; i++)
        {
            var fail = await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["code"] = "000000" });
            fail.AssertStatus(302);
        }

        var throttled = await env.App.PostJsonAsync("/two-factor-challenge", new JsonObject { ["code"] = "000000" });
        throttled.AssertStatus(429);
    }
#endif

    [Fact]
    public async Task Production_Boot_Fails_Clearly_When_AppKey_Is_Missing()
    {
        var previousEnv = Environment.GetEnvironmentVariable("APP_ENV");
        var previousKey = Environment.GetEnvironmentVariable("APP_KEY");
        try
        {
            Environment.SetEnvironmentVariable("APP_ENV", "production");
            Environment.SetEnvironmentVariable("APP_KEY", "");

            var ex = Assert.Throws<InvalidOperationException>(() =>
            {
                Application.Configure()
                    .WithServices(s =>
                    {
                        s.AddEncryption();
                    })
                    .Build();
            });
            Assert.Contains("encryption key", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APP_ENV", previousEnv);
            Environment.SetEnvironmentVariable("APP_KEY", previousKey);
        }
    }
}
