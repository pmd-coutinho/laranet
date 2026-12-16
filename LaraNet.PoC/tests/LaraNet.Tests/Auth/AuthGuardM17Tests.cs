using System.Diagnostics;
using System.Net;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Configuration;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// M17 guards over live HTTP, as Laravel's <c>AuthenticationTest</c>, <c>SessionGuardTest</c>,
/// <c>RememberMeTest</c> and Breeze's login tests exercise them, plus the security cases: session fixation,
/// remember-cookie theft after logout, a password change, login throttling and the timebox. Each host takes a free port;
/// the class runs in one collection with <see cref="EmailVerificationM17Tests"/>.
/// </summary>
[Collection(AuthM17PortsCollection.Name)]
public sealed class AuthGuardM17Tests
{
    private const string RecallerName = "remember_web_" + SessionGuard.ClassHash;

    private static async Task<HttpResponseMessage> LoginAsync(Browser browser, string email = "ada@example.com", string password = AuthTestApp.Password, bool remember = false)
    {
        await browser.GetAsync("/login");
        var fields = new List<KeyValuePair<string, string>> { new("email", email), new("password", password) };
        if (remember)
            fields.Add(new("remember", "1"));
        return await browser.PostFormAsync("/login", fields);
    }

    private static async Task<HttpResponseMessage> PostAsync(Browser browser, string path, params KeyValuePair<string, string>[] fields)
    {
        await browser.GetAsync("/login"); // refresh the CSRF token
        return await browser.PostFormAsync(path, fields);
    }

    [Fact]
    public async Task Login_RegeneratesTheSession_StoresLaravelsKeys_AndAPlantedSessionIdStaysAGuest()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var victim = new Browser(client);

        // The attacker plants a session cookie (fixation): it is the one the victim has before signing in.
        await victim.GetAsync("/login");
        var planted = victim.Cookie("laranet_session")!;
        using (var login = await LoginAsync(victim))
        {
            Assert.Equal(HttpStatusCode.Found, login.StatusCode);
            Assert.Equal("/dashboard", login.Headers.Location!.OriginalString);
        }
        Assert.NotEqual(planted, victim.Cookie("laranet_session"));
        using (var dashboard = await victim.GetAsync("/dashboard"))
            Assert.Equal("dashboard:Ada:False", victim.LastBody);

        var attacker = new Browser(client);
        attacker.Cookies["laranet_session"] = planted;
        using (var denied = await attacker.GetAsync("/dashboard"))
        {
            Assert.Equal(HttpStatusCode.Found, denied.StatusCode);
            Assert.Equal("/login", denied.Headers.Location!.OriginalString);
        }

        // The session holds login_web_<sha1> (the user ID) and password_hash_web, as Laravel's does.
        var state = await BrowserM9Tests.ReadSessionAsync(app, victim);
        Assert.Equal("1", state.Data["login_web_" + SessionGuard.ClassHash]);
        Assert.Equal(SessionGuard.HashPasswordForCookie(fixture.Users.Stored("1")!.Password, AuthTestApp.AppKeyValue), state.Data["password_hash_web"]);

        // Events: Attempting (without the password), Validated, Login, Authenticated.
        var attempting = Assert.Single(fixture.EventsOf<Attempting>());
        Assert.Equal("web", attempting.Guard);
        Assert.Equal("ada@example.com", attempting.Credentials["email"]);
        Assert.False(attempting.Credentials.ContainsKey("password"));
        Assert.Single(fixture.EventsOf<Validated>());
        var loginEvent = Assert.Single(fixture.EventsOf<Login>());
        Assert.False(loginEvent.Remember);
        Assert.Equal(1, ((M17User)loginEvent.User).Id);
        Assert.Contains(fixture.EventsOf<Authenticated>(), e => ((M17User)e.User).Id == 1);
    }

    [Fact]
    public async Task FailedLogins_FireFailed_TakeTheTimebox_AndUnknownUsersLookTheSame()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/login");

        foreach (var (email, password) in new[] { ("ada@example.com", "wrong"), ("nobody@example.com", AuthTestApp.Password) })
        {
            await browser.GetAsync("/login");
            var watch = Stopwatch.StartNew();
            using var response = await browser.PostFormAsync("/login", [new("email", email), new("password", password)]);
            watch.Stop();
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            // Laravel's Timebox: a failed attempt takes at least 200 ms whether or not the user exists.
            Assert.True(watch.ElapsedMilliseconds >= 190, $"{email}: {watch.ElapsedMilliseconds} ms");
        }

        var failed = fixture.EventsOf<Failed>().ToList();
        Assert.Equal(2, failed.Count);
        Assert.Equal(1, ((M17User)failed[0].User!).Id); // the user was found, the password was wrong
        Assert.Null(failed[1].User);
        Assert.All(failed, f => Assert.False(f.Credentials.ContainsKey("password")));
        Assert.Empty(fixture.EventsOf<Login>());
        using (var dashboard = await browser.GetAsync("/dashboard"))
            Assert.Equal(HttpStatusCode.Found, dashboard.StatusCode);
    }

    [Fact]
    public async Task AuthAndGuestMiddleware_RedirectAsLaravel_AndTheWebGroupRestoresTheCurrentUser()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var guarded = await browser.GetAsync("/dashboard?tab=2"))
        {
            Assert.Equal(HttpStatusCode.Found, guarded.StatusCode);
            Assert.Equal("/login", guarded.Headers.Location!.OriginalString);
        }
        using (var json = await browser.GetAsync("/dashboard", m => { m.Headers.Remove("Accept"); m.Headers.TryAddWithoutValidation("Accept", "application/json"); }))
            Assert.Equal(HttpStatusCode.Unauthorized, json.StatusCode);
        using (var guest = await browser.GetAsync("/guest"))
            Assert.Equal("guest", browser.LastBody);
        await browser.GetAsync("/current");
        Assert.Equal("current:nobody", browser.LastBody);

        // The intended URL survives the sign-in.
        using (var login = await LoginAsync(browser))
            Assert.Equal("/dashboard?tab=2", login.Headers.Location!.OriginalString);
        await browser.GetAsync("/current");
        Assert.Equal("current:Ada", browser.LastBody);
        using (var guest = await browser.GetAsync("/guest"))
        {
            Assert.Equal(HttpStatusCode.Found, guest.StatusCode);
            Assert.Equal("/dashboard", guest.Headers.Location!.OriginalString); // the route named dashboard
        }

        using (var logout = await PostAsync(browser, "/logout"))
            Assert.Equal("/", logout.Headers.Location!.OriginalString);
        Assert.Single(fixture.EventsOf<Logout>());
        await browser.GetAsync("/current");
        Assert.Equal("current:nobody", browser.LastBody);
    }

    [Fact]
    public async Task RememberMe_RestoresTheUser_AndLogoutRotatesTheToken_SoAStolenCookieIsWorthless()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var login = await LoginAsync(browser, remember: true))
            Assert.Equal(HttpStatusCode.Found, login.StatusCode);
        var token = fixture.Users.Stored("1")!.RememberToken;
        Assert.NotNull(token);
        Assert.Equal(60, token!.Length);
        var cookie = browser.Cookie(RecallerName);
        Assert.NotNull(cookie);
        Assert.True(fixture.EventsOf<Login>().Single().Remember);

        // A new browser session with only the remember cookie: signed in "via remember", with a new session.
        var later = new Browser(client);
        later.Cookies[RecallerName] = cookie!;
        await later.GetAsync("/dashboard");
        Assert.Equal("dashboard:Ada:True", later.LastBody);
        Assert.NotNull(later.Cookie("laranet_session"));
        await later.GetAsync("/current");
        Assert.Equal("current:Ada", later.LastBody); // now from the session
        Assert.Equal(2, fixture.EventsOf<Login>().Count()); // Laravel fires Login(remember: true) for a recalled user

        // Logout cycles the remember token (Laravel's cycleRememberToken) and forgets the cookie.
        await PostAsync(browser, "/logout");
        Assert.Null(browser.Cookie(RecallerName));
        Assert.NotEqual(token, fixture.Users.Stored("1")!.RememberToken);

        // The cookie copied before the logout no longer signs anyone in.
        var thief = new Browser(client);
        thief.Cookies[RecallerName] = cookie!;
        using (var stolen = await thief.GetAsync("/dashboard"))
        {
            Assert.Equal(HttpStatusCode.Found, stolen.StatusCode);
            Assert.Equal("/login", stolen.Headers.Location!.OriginalString);
        }
        // A forged cookie (not encrypted by this app) is ignored too.
        var forger = new Browser(client);
        forger.Cookies[RecallerName] = "1|" + token + "|x";
        using (var forged = await forger.GetAsync("/dashboard"))
            Assert.Equal(HttpStatusCode.Found, forged.StatusCode);
    }

    [Fact]
    public async Task RememberCookie_StopsWorking_WhenThePasswordChanges()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await LoginAsync(browser, remember: true);
        var cookie = browser.Cookie(RecallerName)!;

        var stillValid = new Browser(client);
        stillValid.Cookies[RecallerName] = cookie;
        await stillValid.GetAsync("/dashboard");
        Assert.Equal("dashboard:Ada:True", stillValid.LastBody);

        // The cookie carries an HMAC of the password hash (Laravel 11+): a new password invalidates it.
        fixture.Users.Stored("1")!.Password = AuthTestApp.Hasher.Make("a-new-password");
        var afterChange = new Browser(client);
        afterChange.Cookies[RecallerName] = cookie;
        using (var denied = await afterChange.GetAsync("/dashboard"))
            Assert.Equal(HttpStatusCode.Found, denied.StatusCode);

        // auth.session signs the old session out as well.
        using (var protectedPage = await browser.GetAsync("/protected"))
        {
            Assert.Equal(HttpStatusCode.Found, protectedPage.StatusCode);
            Assert.Equal("/login", protectedPage.Headers.Location!.OriginalString);
        }
        await browser.GetAsync("/current");
        Assert.Equal("current:nobody", browser.LastBody);
    }

    [Fact]
    public async Task LoginThrottling_LocksOutAfterFiveFailures_PerEmailAndIp_ThenDecays()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        for (var i = 0; i < 5; i++)
        {
            using var failed = await LoginAsync(browser, password: "wrong");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        }
        // The sixth try is refused before the password is checked, even with the right password.
        using (var locked = await LoginAsync(browser))
        {
            Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
            Assert.Matches("^throttled:Too many login attempts\\. Please try again in (59|60) seconds\\.$", browser.LastBody);
        }
        Assert.Single(fixture.EventsOf<Lockout>());
        Assert.Equal("/login", Assert.Single(fixture.LockoutPaths));
        Assert.Equal(5, fixture.EventsOf<Failed>().Count());

        // The key is the lowercased email and the IP: another account is not locked out.
        using (var other = await LoginAsync(browser, email: "grace@example.com"))
            Assert.Equal(HttpStatusCode.Found, other.StatusCode);
        using (var upper = await LoginAsync(new Browser(client), email: "ADA@example.com"))
            Assert.Equal(HttpStatusCode.OK, upper.StatusCode); // throttled, not a sign-in

        fixture.Time.Advance(TimeSpan.FromSeconds(61));
        using (var decayed = await LoginAsync(new Browser(client)))
            Assert.Equal(HttpStatusCode.Found, decayed.StatusCode);
        Assert.Equal("ada@example.com|127.0.0.1", LoginRateLimiter.ThrottleKey(LaraNet.Core.Http.Request.Create("GET", "/"), "Ada@Example.com"));
    }

    [Fact]
    public async Task PasswordConfirm_RedirectsUntilConfirmed_Answers423ToJson_AndExpiresAfterTheTimeout()
    {
        var fixture = new AuthTestApp();
        // auth.password_timeout is 10800 s by default, longer than the 2-hour session; a shorter one shows the expiry.
        await using var app = fixture.Build(auth: o => { o.TimeboxDuration = TimeSpan.Zero; o.PasswordTimeout = TimeSpan.FromSeconds(600); });
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await LoginAsync(browser);

        using (var settings = await browser.GetAsync("/settings"))
        {
            Assert.Equal(HttpStatusCode.Found, settings.StatusCode);
            Assert.Equal("/confirm-password", settings.Headers.Location!.OriginalString);
        }
        using (var json = await browser.GetAsync("/settings", m => { m.Headers.Remove("Accept"); m.Headers.TryAddWithoutValidation("Accept", "application/json"); }))
        {
            Assert.Equal((HttpStatusCode)423, json.StatusCode);
            Assert.Equal("{\"message\":\"Password confirmation required.\"}", browser.LastBody);
        }
        using (var wrong = await PostAsync(browser, "/confirm-password", new KeyValuePair<string, string>("password", "nope")))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        using (var right = await PostAsync(browser, "/confirm-password", new KeyValuePair<string, string>("password", AuthTestApp.Password)))
            Assert.Equal("/settings", right.Headers.Location!.OriginalString);
        await browser.GetAsync("/settings");
        Assert.Equal("settings", browser.LastBody);

        fixture.Time.Advance(TimeSpan.FromSeconds(600));
        await browser.GetAsync("/settings");
        Assert.Equal("settings", browser.LastBody);
        fixture.Time.Advance(TimeSpan.FromSeconds(2));
        using (var expired = await browser.GetAsync("/settings"))
            Assert.Equal(HttpStatusCode.Found, expired.StatusCode);
    }

    [Fact]
    public async Task LogoutOtherDevices_SignsOutEveryOtherSession_UnderAuthSession_AndKeepsThisOne()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var laptop = new Browser(client);
        var phone = new Browser(client);
        await LoginAsync(laptop);
        await LoginAsync(phone, remember: true);
        var phoneRemember = phone.Cookie(RecallerName)!;
        await phone.GetAsync("/protected");
        Assert.Equal("protected", phone.LastBody);
        var before = fixture.Users.Stored("1")!.Password;

        using (var others = await PostAsync(laptop, "/logout-other-devices", new KeyValuePair<string, string>("password", AuthTestApp.Password)))
            Assert.Equal("others-out", laptop.LastBody);
        // Laravel rehashes the password (same password, new hash), so every other session's stored MAC is stale.
        Assert.NotEqual(before, fixture.Users.Stored("1")!.Password);
        Assert.True(AuthTestApp.Hasher.Check(AuthTestApp.Password, fixture.Users.Stored("1")!.Password!));
        Assert.Single(fixture.EventsOf<OtherDeviceLogout>());

        await laptop.GetAsync("/protected");
        Assert.Equal("protected", laptop.LastBody);
        using (var signedOut = await phone.GetAsync("/protected"))
            Assert.Equal("/login", signedOut.Headers.Location!.OriginalString);
        var replay = new Browser(client);
        replay.Cookies[RecallerName] = phoneRemember;
        using (var recalled = await replay.GetAsync("/dashboard"))
            Assert.Equal(HttpStatusCode.Found, recalled.StatusCode);
    }

    [Fact]
    public async Task GuardApi_AttemptOnceLoginUsingIdLogoutAndGuardSelection()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero, routes: router => router.Web().Group(web =>
        {
            web.Get("/m17/once", static async (_, request) =>
            {
                var auth = request.Auth();
                var once = await auth.StatefulGuard().OnceAsync(Credentials.Of(("email", "grace@example.com"), ("password", AuthTestApp.Password)));
                return LaraNet.Core.Http.Response.Text($"{once}:{await auth.IdAsync()}:{await auth.CheckAsync()}:{auth.DefaultGuardName}");
            });
            web.Get("/m17/using-id", static async (_, request) =>
            {
                var user = await request.Auth().LoginUsingIdAsync("2");
                var missing = await request.Auth().LoginUsingIdAsync("999");
                return LaraNet.Core.Http.Response.Text($"{(user as M17User)?.Name}:{missing is null}");
            });
            web.Get("/m17/validate", static async (_, request) =>
                LaraNet.Core.Http.Response.Text((await request.Auth().ValidateAsync(Credentials.Of(("email", "ada@example.com"), ("password", AuthTestApp.Password)))) + ":" + await request.Auth().CheckAsync()));
            // M13's ThrottleRequests keys a signed-in user by request.UserId(): the guard's session key must feed it.
            web.Get("/m17/user-id", static (_, request) => ValueTask.FromResult(LaraNet.Core.Http.Response.Text("id:" + (request.UserId() ?? "none"))));
            web.Get("/m17/password-only", static async (_, request) =>
                LaraNet.Core.Http.Response.Text((await request.Auth().AttemptAsync(Credentials.Of(("password", AuthTestApp.Password)))).ToString()));
        }));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);

        var browser = new Browser(client);
        await browser.GetAsync("/m17/once");
        Assert.Equal("True:2:True:web", browser.LastBody);
        await browser.GetAsync("/current"); // once() never touches the session
        Assert.Equal("current:nobody", browser.LastBody);

        await browser.GetAsync("/m17/validate");
        Assert.Equal("True:False", browser.LastBody);
        // Laravel: credentials with only password keys find nobody.
        await browser.GetAsync("/m17/password-only");
        Assert.Equal("False", browser.LastBody);

        await browser.GetAsync("/m17/user-id");
        Assert.Equal("id:none", browser.LastBody);

        await browser.GetAsync("/m17/using-id");
        Assert.Equal("Grace:True", browser.LastBody);
        await browser.GetAsync("/current");
        Assert.Equal("current:Grace", browser.LastBody);
        await browser.GetAsync("/m17/user-id");
        Assert.Equal("id:2", browser.LastBody);
    }

    [Fact]
    public void Recaller_ParsesLaravelsFormat_AndRejectsMalformedValues()
    {
        var recaller = new Recaller("1|token|hash");
        Assert.True(recaller.IsValid);
        Assert.Equal(("1", "token", "hash"), (recaller.Id, recaller.Token, recaller.Hash));
        foreach (var bad in new[] { "", "1", "1|token", "|token|hash", "1||hash", " |token|hash" })
            Assert.False(new Recaller(bad).IsValid, bad);
    }

    [Fact]
    public void FixedTimeCompare_IsExact_AndUsesTheConstantTimePrimitive()
    {
        Assert.True(FixedTime.AreEqual("abc", "abc"));
        Assert.False(FixedTime.AreEqual("abc", "abd"));
        Assert.False(FixedTime.AreEqual("abc", "abcd"));
        Assert.False(FixedTime.AreEqual(null, "abc"));
        Assert.False(FixedTime.AreEqual("abc", null));
        Assert.False(FixedTime.AreEqual("", null));
        // Every secret comparison in M17 goes through CryptographicOperations.FixedTimeEquals (FixedTime, the bcrypt
        // and Argon2 verifiers, signed URLs). This guards against an ordinary == creeping into those files.
        var root = Path.Combine(HashingM17Tests.ConformanceRoot(), "..", "..", "src", "LaraNet.Core");
        foreach (var file in new[] { "Auth/SessionGuard.cs", "Auth/Sanctum.cs", "Auth/UserProviders.cs", "Web/SignedUrls.cs", "Hashing/Bcrypt.cs", "Hashing/Hashers.cs" })
        {
            var source = File.ReadAllText(Path.Combine(root, file));
            Assert.True(source.Contains("FixedTimeEquals", StringComparison.Ordinal) || source.Contains("FixedTime.AreEqual", StringComparison.Ordinal), file);
        }
    }

    [Fact]
    public void AddAuth_RejectsAnInvalidConfiguration_AtStartup()
    {
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() => services.AddAuth(o => o.DefaultGuard = "admin"));
        Assert.Contains("admin", error.Message);
        var missingProvider = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAuth(o => o.SessionGuard("web", provider: "admins")));
        Assert.Contains("admins", missingProvider.Message);
    }

    [Fact]
    public void AppKey_ReadsLaravelsFormat_AndAnEphemeralKeyIsMarked()
    {
        var generated = AppKey.Generate();
        Assert.StartsWith("base64:", generated);
        Assert.Equal(32, Convert.FromBase64String(generated["base64:".Length..]).Length);
        var key = new AppKey(AuthTestApp.AppKeyValue, ["base64:old"]);
        Assert.Equal([AuthTestApp.AppKeyValue, "base64:old"], key.All);
        Assert.False(key.IsEphemeral);
    }
}
