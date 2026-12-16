extern alias Sample;

using System.Text.Json.Nodes;
using LaraNet.Testing;
using LaraNet.Testing.Database;
using LaraNet.Testing.Fakes;
using LaraNet.Tests.Testing;
using Publishing.Data;
using Xunit;
using AuthorAccount = Sample::Publishing.App.App.Models.AuthorAccount;
using SendAccountMail = Sample::Publishing.App.App.Jobs.SendAccountMail;

namespace LaraNet.Tests.Auth;

/// <summary>
/// M17 phase 2 review fixes in the publishing app, on its PostgreSQL schema (M19's <see cref="RefreshDatabase"/>):
/// the reset mail leaves after the response (m2), and an account prints no secrets (n3).
/// </summary>
public sealed class AccountsPoCM17Tests(PublishingDatabase fixture) : IClassFixture<PublishingDatabase>, IAsyncLifetime
{
    private RefreshDatabase Db => fixture.Database;

    public Task InitializeAsync() => Db.RefreshAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private TestApplication App() => TestApplication.Create(M19Apps.Sample(connectionString: Db.ConnectionString), M19Apps.Options);

    // Review m2: a sent link must not take longer to answer than an unknown address, so the mail (SMTP, slow and
    // variable) is sent after the response, from the Blade and the Vue forgot-password pages alike.
    [Fact]
    public async Task The_reset_mail_is_sent_after_the_response_from_both_forgot_password_pages()
    {
        await using var app = App();
        using var bus = Bus.Fake(app, typeof(SendAccountMail));

        (await app.PostAsync("/forgot-password", [new("email", "ada@laranet.dev")]))
            .AssertRedirect()
            .AssertSessionHas("status", "We have emailed your password reset link.");
        bus.AssertDispatchedAfterResponse<SendAccountMail>();

        (await app.WithInertia().PostJsonAsync("/inertia/forgot-password", new JsonObject { ["email"] = "grace@laranet.dev" }))
            .AssertRedirect();
        Assert.Equal(2, bus.DispatchedAfterResponse<SendAccountMail>().Count);

        (await app.PostAsync("/forgot-password", [new("email", "nobody@laranet.dev")])).AssertRedirect().AssertSessionHasErrors("email");
        Assert.Equal(2, bus.DispatchedAfterResponse<SendAccountMail>().Count);
    }

    // Review n3: the record's synthesized ToString() printed every public property, the hash and the token included.
    [Fact]
    public void An_account_prints_and_serializes_without_its_password_hash_or_remember_token()
    {
        var account = new AuthorAccount(7, "Ada", "ada@laranet.dev")
        {
            PasswordHash = "$2y$12$secret-hash",
            RememberToken = "secret-remember-token",
            EmailVerifiedAt = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero),
        };
        var printed = account.ToString();
        Assert.Equal("AuthorAccount { Id = 7, Name = Ada, Email = ada@laranet.dev, EmailVerifiedAt = 2026-12-16T10:00:00.0000000+00:00 }", printed);
        var json = System.Text.Json.JsonSerializer.Serialize(account, new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("secret", $"{account}");
    }
}
