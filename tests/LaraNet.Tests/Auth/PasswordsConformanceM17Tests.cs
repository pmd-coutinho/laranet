using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// Phase 2 against Laravel 12, without PHP at test time: <c>conformance/m17-laravel/passwords.php</c> ran Laravel's
/// password reset and email verification code (Laravel 12.77, PHP 8.4) into <c>recorded/passwords.json</c>; LaraNet
/// must give the same status lines and constants, the same token HMAC, accept the token row Laravel's
/// <c>DatabaseTokenRepository</c> wrote, and send the same <c>ResetPassword</c> and <c>VerifyEmail</c> mails (subject,
/// link, lines, HTML and text) in English and Portuguese.
/// </summary>
[Collection(AuthM17PortsCollection.Name)] // ResetPassword's static callbacks must stay unset while it runs
public sealed class PasswordsConformanceM17Tests
{
    private const string AppKeyValue = "base64:4m4rGq0e3C1kM8hxv2a1+v6hL0k9sYdQ3c7lB5n8p2w=";

    private static readonly Lazy<JsonNode> Recorded = new(static () =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(ConformanceDirectory(), "recorded", "passwords.json")))!);

    private static string ConformanceDirectory([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", "conformance", "m17-laravel"));

    private static JsonNode R => Recorded.Value;

    [Fact]
    public void Recorded_with_Laravel_12_and_the_status_constants_are_Laravels()
    {
        Assert.StartsWith("12.", (string)R["laravel"]!, StringComparison.Ordinal);
        Assert.Equal(PasswordBroker.ResetLinkSent, (string)R["constants"]!["RESET_LINK_SENT"]!);
        Assert.Equal(PasswordBroker.PasswordReset, (string)R["constants"]!["PASSWORD_RESET"]!);
        Assert.Equal(PasswordBroker.InvalidUser, (string)R["constants"]!["INVALID_USER"]!);
        Assert.Equal(PasswordBroker.InvalidToken, (string)R["constants"]!["INVALID_TOKEN"]!);
        Assert.Equal(PasswordBroker.ResetThrottled, (string)R["constants"]!["RESET_THROTTLED"]!);
    }

    [Fact]
    public void The_status_lines_are_Laravels_and_the_publishing_app_has_them_in_Portuguese()
    {
        var english = new TranslatorOptions().Build();
        var app = new TranslatorOptions().AddPath(AccountTestApp.LangDirectory).Build();
        foreach (var (key, line) in R["statuses"]!.AsObject())
        {
            Assert.Equal((string)line!, english.Get(key, [], "en"));
            var portuguese = app.Get(key, [], "pt");
            Assert.NotEqual(key, portuguese);
            Assert.NotEqual((string)line!, portuguese);
        }
    }

    [Fact]
    public void The_token_is_hash_hmac_sha256_over_forty_random_characters_with_the_decoded_app_key()
    {
        var hmac = R["hmac"]!;
        Assert.Equal((string)hmac["token"]!, PasswordResetTokens.TokenFor(PasswordResetTokens.HashKey(AppKeyValue), (string)hmac["random"]!));
        Assert.Matches("^[0-9a-f]{64}$", (string)R["repository"]!["token"]!);
    }

    // The row Laravel's DatabaseTokenRepository stored (bcrypt $2y$ of the token, created_at as Y-m-d H:i:s) is
    // accepted by LaraNet's repository on the same table, and the throttle sees it as recent.
    [Fact]
    public async Task A_token_row_Laravel_stored_is_accepted_by_LaraNet()
    {
        var repository = R["repository"]!;
        var row = repository["row"]!;
        Assert.Equal("2026-12-16 10:00:00", (string)row["created_at"]!);
        Assert.StartsWith("$2y$", (string)row["token"]!, StringComparison.Ordinal);

        await using var schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        await using var db = new NpgsqlDataSourceBuilder(schema.ConnectionString).Build();
        var time = new ManualTimeProvider(DateTimeOffset.FromUnixTimeSeconds((long)R["now"]!).AddMinutes(30));
        var tokens = new DatabaseTokenRepository(db, new HashManager(new HashingOptions()), "password_reset_tokens", PasswordResetTokens.HashKey(AppKeyValue), 3600, 60, time);
        await tokens.EnsureTableAsync();
        await using (var insert = db.CreateCommand("INSERT INTO password_reset_tokens (email, token, created_at) VALUES ($1, $2, $3::timestamp)"))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = (string)row["email"]! });
            insert.Parameters.Add(new NpgsqlParameter { Value = (string)row["token"]! });
            insert.Parameters.Add(new NpgsqlParameter { Value = (string)row["created_at"]! });
            await insert.ExecuteNonQueryAsync();
        }
        var user = new M17Account { Id = 7, Email = (string)repository["email"]! };
        Assert.True((bool)repository["exists"]!);
        Assert.True(await tokens.ExistsAsync(user, (string)repository["token"]!));
        Assert.False(await tokens.ExistsAsync(user, Tampered((string)repository["token"]!)));
        Assert.False(await tokens.RecentlyCreatedTokenAsync(user)); // 30 minutes later
        time.Advance(TimeSpan.FromMinutes(31));
        Assert.False(await tokens.ExistsAsync(user, (string)repository["token"]!)); // past the hour
    }

    public static TheoryData<string> MailCases() => new() { "reset.en", "reset.pt", "verify.en", "verify.pt", "reset.encoded", "verify.encoded" };

    [Theory]
    [MemberData(nameof(MailCases))]
    public async Task The_mail_matches_Laravels(string id)
    {
        var expected = R["mails"]![id]!;
        var appUrl = (string)R["appUrl"]!;
        var time = new ManualTimeProvider(DateTimeOffset.FromUnixTimeSeconds((long)R["now"]!));
        await using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<TimeProvider>(time);
                s.AddWeb();
                s.AddCache();
                s.AddHashing(o => o.BcryptRounds = 4);
                s.AddAppKey(AppKeyValue);
                s.AddTranslator(o => o.AddPath(AccountTestApp.LangDirectory));
                s.AddAuth(o => o.Provider("users", _ => new M17AccountProvider(AuthTestApp.Hasher)).SessionGuard("web").Passwords("users", configure: static b => b with { Driver = "cache" }));
                s.AddSignedUrls(appUrl);
                s.AddMail(o =>
                {
                    o.AppName = (string)R["appName"]!;
                    o.AppUrl = appUrl;
                    o.Default = "array";
                    o.AddArray("array");
                    o.From = new Address("hello@example.com", "LaraNet");
                });
                s.AddNotifications();
            })
            .WithRoutes(r => r.Map(static router => router.Web().Group(static web =>
            {
                web.Get("/reset-password/{token}", static (_, _) => ValueTask.FromResult(Response.Text("reset"))).Name("password.reset");
                web.Get("/verify-email/{id}/{hash}", static (_, _) => ValueTask.FromResult(Response.Text("verify"))).Name("verification.verify");
            })))
            .Build();

        var encoded = id.EndsWith(".encoded", StringComparison.Ordinal);
        var user = encoded ? new M17Account { Id = 42, Email = "José O'Neil <jo@exämple.com>" } : new M17Account { Id = 7, Email = "ada+reset@example.com" };
        var locale = id.EndsWith(".pt", StringComparison.Ordinal) ? "pt" : "en";
        Notification notification = id.StartsWith("reset", StringComparison.Ordinal)
            ? new ResetPassword(encoded ? "t/k n" : "5f0e1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7")
            : new VerifyEmail();
        await app.Services.GetRequiredService<INotificationDispatcher>().SendAsync(user, notification.Locale(locale));

        var sent = Assert.Single(((ArrayTransport)app.Services.GetRequiredService<IMailManager>().Mailer().Transport).Messages);
        var mail = sent.Original;
        Assert.Equal((string)expected["subject"]!, mail.Subject);
        Assert.Equal((string)expected["actionUrl"]!, AccountTestApp.LinkIn(sent));
        Assert.Equal((string)expected["text"]!, mail.TextBody);
        Assert.Equal((string)expected["html"]!, mail.HtmlBody);
    }

    // Changes the first character, so the result never equals the token it came from.
    private static string Tampered(string token) => (token[0] == '0' ? "1" : "0") + token[1..];
}
