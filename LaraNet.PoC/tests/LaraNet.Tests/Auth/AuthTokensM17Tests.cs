using System.Net;
using System.Text.RegularExpressions;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Configuration;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// M17 API authentication over live HTTP, after Sanctum's <c>GuardTest</c>, <c>HasApiTokensTest</c>,
/// <c>CheckAbilitiesTest</c> and <c>FrontendRequestsAreStatefulTest</c>, Laravel's <c>TokenGuardTest</c> and
/// <c>UrlSigningTest</c>: token format and storage, abilities (no bypass), expiry, the SPA's session cookie, the
/// token guard, and signed URL tampering and expiry. Each host takes a free port.
/// </summary>
public sealed class AuthTokensM17Tests
{
    private static Action<HttpRequestMessage> Bearer(string token) => m => m.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

    private static Action<HttpRequestMessage> Json(Action<HttpRequestMessage>? then = null) => m =>
    {
        m.Headers.Remove("Accept");
        m.Headers.TryAddWithoutValidation("Accept", "application/json");
        then?.Invoke(m);
    };

    [Fact]
    public async Task PersonalAccessTokens_AreShownOnce_StoredAsSha256_AndAuthenticateWithTheirAbilities()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var tokens = app.Services.GetRequiredService<PersonalAccessTokens>();

        var created = await tokens.CreateTokenAsync("users", "1", "cli", ["posts:read"]);
        // id|40 letters and digits + crc32b of them (Sanctum 3+), stored as the SHA-256 of the part after the bar.
        Assert.Matches(new Regex("^[0-9]+\\|[A-Za-z0-9]{40}[0-9a-f]{8}$"), created.PlainTextToken);
        var secret = created.PlainTextToken[(created.PlainTextToken.IndexOf('|') + 1)..];
        Assert.Equal(Crc32.HashHex(secret[..40]), secret[40..]);
        var stored = (await tokens.Store.FindAsync(created.AccessToken.Id))!;
        Assert.Equal(TokenGuard.Sha256(secret), stored.Token);
        Assert.DoesNotContain(secret, stored.Token);
        Assert.Null(stored.LastUsedAt);

        var api = new Browser(client);
        await api.GetAsync("/api/user", Json(Bearer(created.PlainTextToken)));
        Assert.Equal("user:Ada:cli:True", api.LastBody);
        Assert.NotNull((await tokens.Store.FindAsync(created.AccessToken.Id))!.LastUsedAt);
        Assert.Equal(created.AccessToken.Id, Assert.Single(fixture.EventsOf<TokenAuthenticated>()).Token.Id);

        // A token without the ID prefix is found by its hash, as Sanctum does.
        await api.GetAsync("/api/user", Json(Bearer(secret)));
        Assert.Equal("user:Ada:cli:True", api.LastBody);

        // abilities:posts:read,posts:list needs both; ability:posts:read,posts:write needs one.
        using (var missing = await api.GetAsync("/api/posts", Json(Bearer(created.PlainTextToken))))
        {
            Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
            Assert.Contains("Invalid ability provided.", api.LastBody);
        }
        using (var any = await api.GetAsync("/api/any", Json(Bearer(created.PlainTextToken))))
            Assert.Equal("any", api.LastBody);
        var full = await tokens.CreateTokenAsync("users", "1", "full", ["posts:read", "posts:list"]);
        await api.GetAsync("/api/posts", Json(Bearer(full.PlainTextToken)));
        Assert.Equal("posts", api.LastBody);
        var star = await tokens.CreateTokenAsync("users", "2", "admin");
        await api.GetAsync("/api/posts", Json(Bearer(star.PlainTextToken)));
        Assert.Equal("posts", api.LastBody);
        Assert.Equal(["*"], star.AccessToken.Abilities);
    }

    [Fact]
    public async Task TokenAbilityBypass_ForgedExpiredDeletedAndForeignTokens_AreRejected()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.Sanctum.Expiration = 60);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var tokens = app.Services.GetRequiredService<PersonalAccessTokens>();
        var api = new Browser(client);

        var reader = await tokens.CreateTokenAsync("users", "1", "reader", ["posts:read"]);
        var other = await tokens.CreateTokenAsync("users", "2", "other", ["*"]);
        var id = reader.PlainTextToken[..reader.PlainTextToken.IndexOf('|')];
        var otherSecret = other.PlainTextToken[(other.PlainTextToken.IndexOf('|') + 1)..];

        foreach (var (label, token) in new[]
        {
            ("another token's secret under this ID", id + "|" + otherSecret),
            ("a wrong secret", id + "|" + new string('a', 48)),
            ("an empty secret", id + "|"),
            ("a non-numeric ID", "x|" + otherSecret),
            ("no token", ""),
        })
        {
            using var response = await api.GetAsync("/api/user", Json(Bearer(token)));
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, label);
        }
        // Abilities are the token's: the user's other token (with *) does not lend them.
        using (var bypass = await api.GetAsync("/api/posts", Json(Bearer(reader.PlainTextToken))))
            Assert.Equal(HttpStatusCode.Forbidden, bypass.StatusCode);
        // abilities without a token-authenticated user is 401, not a pass.
        using (var anonymous = await api.GetAsync("/api/posts", Json()))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // A token of another tokenable type (another provider's users) is not this provider's user.
        var admin = await tokens.CreateTokenAsync("admins", "1", "admin");
        using (var foreign = await api.GetAsync("/api/user", Json(Bearer(admin.PlainTextToken))))
            Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);

        // expires_at, and sanctum.expiration (minutes since creation).
        var shortLived = await tokens.CreateTokenAsync("users", "1", "short", expiresAt: fixture.Time.GetUtcNow().AddMinutes(5));
        await api.GetAsync("/api/user", Json(Bearer(shortLived.PlainTextToken)));
        Assert.Equal("user:Ada:short:True", api.LastBody);
        fixture.Time.Advance(TimeSpan.FromMinutes(5));
        using (var expired = await api.GetAsync("/api/user", Json(Bearer(shortLived.PlainTextToken))))
            Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        await api.GetAsync("/api/user", Json(Bearer(reader.PlainTextToken)));
        Assert.Equal("user:Ada:reader:True", api.LastBody);
        fixture.Time.Advance(TimeSpan.FromMinutes(56));
        using (var tooOld = await api.GetAsync("/api/user", Json(Bearer(reader.PlainTextToken))))
            Assert.Equal(HttpStatusCode.Unauthorized, tooOld.StatusCode);
        Assert.Equal(1, await tokens.Store.PruneExpiredAsync(fixture.Time.GetUtcNow())); // sanctum:prune-expired: only "short" has expires_at

        // A deleted (revoked) token stops working at once.
        var revoked = await tokens.CreateTokenAsync("users", "1", "revoked");
        await api.GetAsync("/api/user", Json(Bearer(revoked.PlainTextToken)));
        Assert.Equal("user:Ada:revoked:True", api.LastBody);
        Assert.True(await tokens.Store.DeleteAsync(revoked.AccessToken.Id));
        using (var gone = await api.GetAsync("/api/user", Json(Bearer(revoked.PlainTextToken))))
            Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
    }

    [Fact]
    public async Task SpaCookieAuthentication_WorksOnlyFromAStatefulDomain_AndChecksCsrf()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var spa = new Browser(client);
        await spa.GetAsync("/login");
        await spa.PostFormAsync("/login", [new("email", "grace@example.com"), new("password", AuthTestApp.Password)]);
        await spa.GetAsync("/login");
        var csrf = spa.Token!;

        static Action<HttpRequestMessage> From(string referer, Action<HttpRequestMessage>? then = null) => Json(m =>
        {
            m.Headers.TryAddWithoutValidation("Referer", referer);
            then?.Invoke(m);
        });

        // From the SPA's domain the session cookie authenticates, with a transient token that can do anything.
        await spa.GetAsync("/api/user", From("https://spa.example.test/settings"));
        Assert.Equal("user:Grace:transient:True", spa.LastBody);
        using (var abilities = await spa.GetAsync("/api/posts", From("https://spa.example.test/")))
            Assert.Equal("posts", spa.LastBody);
        // localhost is stateful by default (Sanctum's list).
        await spa.GetAsync("/api/user", m => { Json()(m); m.Headers.TryAddWithoutValidation("Origin", "http://localhost:3000"); });
        Assert.Equal("user:Grace:transient:True", spa.LastBody);

        // Anywhere else the API is stateless: the cookie is ignored.
        foreach (var referer in new[] { "https://evil.example/", "https://spa.example.test.evil.example/", "https://evil.example/?spa.example.test" })
        {
            using var other = await spa.GetAsync("/api/user", From(referer));
            Assert.True(other.StatusCode == HttpStatusCode.Unauthorized, referer);
        }
        using (var none = await spa.GetAsync("/api/user", Json()))
            Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);

        // State-changing requests from the SPA need the CSRF token.
        using (var forged = await spa.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/spa-write"), From("https://spa.example.test/")))
            Assert.Equal((HttpStatusCode)419, forged.StatusCode);
        using (var write = await spa.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/spa-write"), From("https://spa.example.test/", m => m.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf))))
            Assert.Equal("wrote:Grace", spa.LastBody);
    }

    [Fact]
    public async Task TokenGuard_ReadsQueryThenBearer_AndAuthWithSeveralGuardsTakesTheFirstUser()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var api = new Browser(client);

        await api.GetAsync("/api/token-guard", Json(Bearer("ada-api-token")));
        Assert.Equal("api:Ada", api.LastBody);
        await api.GetAsync("/api/token-guard?api_token=ada-api-token", Json());
        Assert.Equal("api:Ada", api.LastBody);
        // The column holds the SHA-256 (hash: true): the stored hash itself is not a token.
        using (var hashAsToken = await api.GetAsync("/api/token-guard", Json(Bearer(TokenGuard.Sha256("ada-api-token")))))
            Assert.Equal(HttpStatusCode.Unauthorized, hashAsToken.StatusCode);
        using (var wrong = await api.GetAsync("/api/token-guard", Json(Bearer("nope"))))
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        var sanctum = await app.Services.GetRequiredService<PersonalAccessTokens>().CreateTokenAsync("users", "2", "grace");
        await api.GetAsync("/api/either", Json(Bearer(sanctum.PlainTextToken)));
        Assert.Equal("either:Grace", api.LastBody);
        await api.GetAsync("/api/either", Json(Bearer("ada-api-token")));
        Assert.Equal("either:Ada", api.LastBody);
    }

    [Fact]
    public async Task SignedUrls_RejectTampering_AndExpire()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        var signer = new UrlSigner(app.Services.GetRequiredService<UrlGenerator>(), app.Services.GetRequiredService<AppKey>(), fixture.Time)
        {
            Root = host.BaseAddress.ToString(),
        };

        var url = signer.SignedRoute(null, "unsubscribe", ("user", "7"));
        Assert.StartsWith($"http://127.0.0.1:{host.Port}/unsubscribe/7?signature=", url);
        await browser.GetAsync(url);
        Assert.Equal("unsubscribed:7", browser.LastBody);

        var signature = url[(url.IndexOf("signature=", StringComparison.Ordinal) + 10)..];
        foreach (var (label, tampered) in new[]
        {
            ("another user", url.Replace("/unsubscribe/7", "/unsubscribe/8")),
            ("a changed signature", url[..^1] + (url[^1] == '0' ? '1' : '0')),
            ("an upper-case signature", url.Replace(signature, signature.ToUpperInvariant())),
            ("an added parameter", url.Replace("?signature", "?admin=1&signature")),
            ("no signature", url[..url.IndexOf('?')]),
            ("an empty signature", url[..(url.IndexOf("signature=", StringComparison.Ordinal) + 10)]),
            ("a duplicated signature (stricter than Laravel, which reads the last)", url + "&signature=" + signature),
        })
        {
            using var response = await browser.GetAsync(tampered);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{label}: {(int)response.StatusCode}");
        }

        // A signature made with another key fails; one made with a previous key (APP_PREVIOUS_KEYS) still passes.
        var foreign = new UrlSigner(app.Services.GetRequiredService<UrlGenerator>(), new AppKey(AppKey.Generate())) { Root = host.BaseAddress.ToString() };
        using (var other = await browser.GetAsync(foreign.SignedRoute(null, "unsubscribe", ("user", "7"))))
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);

        // temporarySignedRoute: valid until expires, then 403; changing expires breaks the signature.
        var temporary = signer.TemporarySignedRoute(null, "unsubscribe", TimeSpan.FromMinutes(30), ("user", "7"));
        Assert.Contains("?expires=", temporary);
        await browser.GetAsync(temporary);
        Assert.Equal("unsubscribed:7", browser.LastBody);
        var expires = fixture.Time.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds();
        using (var extended = await browser.GetAsync(temporary.Replace($"expires={expires}", $"expires={expires + 86400}")))
            Assert.Equal(HttpStatusCode.Forbidden, extended.StatusCode);
        fixture.Time.Advance(TimeSpan.FromMinutes(30));
        await browser.GetAsync(temporary);
        Assert.Equal("unsubscribed:7", browser.LastBody); // now == expires is still valid (Laravel: now > expires fails)
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        using (var expired = await browser.GetAsync(temporary))
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);

        // signed:relative ignores the host; ignored query names may be added after signing.
        var relative = signer.SignedRoute(null, "relative", [("user", "3")], absolute: false);
        Assert.StartsWith("/relative/3?signature=", relative);
        await browser.GetAsync(relative, m => m.Headers.Host = "other.example");
        Assert.Equal("relative:3", browser.LastBody);
        var tracked = signer.SignedRoute(null, "tracked", [("ref", "mail")]);
        await browser.GetAsync(tracked + "&utm_source=newsletter");
        Assert.Equal("tracked", browser.LastBody);
        using (var notIgnored = await browser.GetAsync(tracked + "&ref2=x"))
            Assert.Equal(HttpStatusCode.Forbidden, notIgnored.StatusCode);

        Assert.Throws<ArgumentException>(() => signer.SignedRoute(null, "unsubscribe", ("user", "1"), ("signature", "x")));
        Assert.Throws<ArgumentException>(() => signer.SignedRoute(null, "unsubscribe", ("user", "1"), ("expires", "1")));
    }
}
