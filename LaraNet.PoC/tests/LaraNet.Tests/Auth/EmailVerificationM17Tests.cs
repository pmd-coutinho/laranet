using System.Net;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Mail;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// The M17 test classes that must not run at once: <see cref="EmailVerificationM17Tests"/> sets ResetPassword's static
/// callbacks, which the others need unset. (The collection once also shared ports; every host now takes a free one.)
/// </summary>
[CollectionDefinition(Name)]
public sealed class AuthM17PortsCollection
{
    public const string Name = "AuthM17Ports";
}

/// <summary>
/// Email verification and the authentication mails: Laravel's <c>EnsureEmailIsVerifiedTest</c> and
/// <c>AuthListenersSendEmailVerificationNotificationHandleFunctionTest</c> (Laravel 12.77), the <c>VerifyEmail</c> and
/// <c>ResetPassword</c> notifications as Laravel's sources build them (Laravel has no <c>VerifyEmailTest</c>; its
/// <c>ForgotPasswordTest</c> is ported here), and the Breeze flows over live HTTP: follow the link in the mail to reset
/// a password or verify an address. The static <c>CreateUrlUsing</c> and <c>ToMailUsing</c> are reset after each test.
/// Each host takes a free port.
/// </summary>
[Collection(AuthM17PortsCollection.Name)]
public sealed class EmailVerificationM17Tests : IDisposable
{
    public void Dispose()
    {
        ResetPassword.CreateUrlUsing(null);
        ResetPassword.ToMailUsing(null);
        VerifyEmail.CreateUrlUsing(null);
        VerifyEmail.ToMailUsing(null);
    }

    // ------------------------------------------------------------------ listener and middleware (ported tests)

    private sealed class RecordingVerifiable(bool verified) : IMustVerifyEmail
    {
        public int Sent { get; private set; }
        public DateTimeOffset? EmailVerifiedAt { get; set; } = verified ? DateTimeOffset.UtcNow : null;
        public string GetEmailForVerification() => "taylor@laravel.com";

        public ValueTask SendEmailVerificationNotificationAsync(IServiceProvider services, CancellationToken ct = default)
        {
            Sent++;
            return ValueTask.CompletedTask;
        }
    }

    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    [Fact]
    public async Task Listener_WillExecuted()
    {
        var user = new RecordingVerifiable(verified: false);
        await new SendEmailVerificationNotification().HandleAsync(new Registered(user), NoServices);
        Assert.Equal(1, user.Sent);
    }

    [Fact]
    public async Task Listener_UserIsNotInstanceOfMustVerifyEmail()
        => await new SendEmailVerificationNotification().HandleAsync(new Registered(new M17User { Id = 1 }), NoServices); // no sender needed: nothing is sent

    [Fact]
    public async Task Listener_HasVerifiedEmailAsTrue()
    {
        var user = new RecordingVerifiable(verified: true);
        await new SendEmailVerificationNotification().HandleAsync(new Registered(user), NoServices);
        Assert.Equal(0, user.Sent);
    }

    // EnsureEmailIsVerifiedTest::testItCanGenerateDefinitionViaStaticMethod: redirectTo('route.name') is the
    // middleware with that route.
    [Fact]
    public void EnsureEmailIsVerified_ItCanGenerateDefinitionViaStaticMethod()
    {
        var middleware = Assert.IsType<EnsureEmailIsVerified>(EnsureEmailIsVerified.RedirectTo("route.name")(NoServices));
        Assert.Equal("route.name", middleware.RedirectToRoute);
        Assert.Null(Assert.IsType<EnsureEmailIsVerified>(Requires.Verified()(NoServices)).RedirectToRoute);
    }

    // EventServiceProvider::configureEmailVerification: AddAuth listens for Registered once, however often the events
    // and auth services are added.
    [Fact]
    public async Task AddAuth_wires_the_listener_once_and_a_registration_mails_one_verification_link()
    {
        var fixture = new AccountTestApp();
        await using var app = fixture.Build(services: s =>
        {
            s.AddEvents();
            s.AddAuth(o => o.Provider("users", _ => fixture.Users).SessionGuard("web"));
        });
        var user = fixture.Users.Create("Lin", "lin@example.com", "password");
        await app.Services.GetRequiredService<EventDispatcher>().DispatchAsync(new Registered(user), app.Services);
        var mail = Assert.Single(AccountTestApp.Mails(app));
        Assert.Equal("Verify Email Address", mail.Original.Subject);
        Assert.Equal("lin@example.com", Assert.Single(mail.Original.To).Email);
    }

    // ------------------------------------------------------------------ the notifications

    private static Task SendAsync(Application app, INotifiable user, Notification notification)
        => app.Services.GetRequiredService<INotificationDispatcher>().SendAsync(user, notification);

    // ForgotPasswordTest::testItCanSendForgotPasswordEmail: the action URL is route('password.reset', [token, email]).
    [Fact]
    public async Task ResetPassword_links_to_password_reset_with_the_token_and_email_under_APP_URL_and_has_Laravels_lines()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build();
        var user = fixture.Users.Stored(1)!;
        user.Email = "ada+tag@example.com";
        await SendAsync(app, user, new ResetPassword("abc123"));

        var mail = Assert.Single(AccountTestApp.Mails(app)).Original;
        Assert.Equal("Reset Password Notification", mail.Subject);
        Assert.Equal("http://127.0.0.1:19399/reset-password/abc123?email=ada%2Btag%40example.com", AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app))));
        Assert.Contains("You are receiving this email because we received a password reset request for your account.", mail.TextBody);
        Assert.Contains("This password reset link will expire in 60 minutes.", mail.TextBody);
        Assert.Contains("If you did not request a password reset, no further action is required.", mail.TextBody);
        Assert.Contains("Reset Password", mail.HtmlBody);
    }

    [Fact]
    public async Task ResetPassword_counts_the_default_brokers_expire_and_speaks_the_users_language()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build(auth: o => o.Passwords("users", expire: 15, configure: static b => b with { Driver = "cache" }));
        await SendAsync(app, fixture.Users.Stored(1)!, new ResetPassword("abc").Locale("pt"));
        var mail = Assert.Single(AccountTestApp.Mails(app)).Original;
        Assert.Equal("Notificação de reposição da palavra-passe", mail.Subject);
        Assert.Contains("Esta ligação de reposição da palavra-passe expira dentro de 15 minutos.", mail.TextBody);
    }

    // ForgotPasswordTest::testItCanSendForgotPasswordEmailViaCreateUrlUsing.
    [Fact]
    public async Task ResetPassword_CreateUrlUsing_changes_the_link()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build();
        ResetPassword.CreateUrlUsing(static (user, token) => "https://example.com/custom/password/reset/" + token + "?for=" + user.NotifiableKey);
        await SendAsync(app, fixture.Users.Stored(1)!, new ResetPassword("abc"));
        Assert.Equal("https://example.com/custom/password/reset/abc?for=1", AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app))));
    }

    // ForgotPasswordTest::testItCanSendForgotPasswordEmailViaToMailUsing.
    [Fact]
    public async Task ResetPassword_ToMailUsing_builds_the_whole_message()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build();
        ResetPassword.ToMailUsing(static (_, token) => new MailMessage()
            .Subject("Reset Password Notification")
            .Line("Custom")
            .Action("Reset Password", "https://example.com/custom/password/reset/" + token));
        await SendAsync(app, fixture.Users.Stored(1)!, new ResetPassword("abc"));
        var mail = Assert.Single(AccountTestApp.Mails(app));
        Assert.Equal("https://example.com/custom/password/reset/abc", AccountTestApp.LinkIn(mail));
        Assert.DoesNotContain("expire", mail.Original.TextBody);
    }

    // ForgotPasswordTest::testItCanSendForgotPasswordEmail and testItCanTriggerPasswordResetSentEvent, through the
    // broker: the notification carries the plain token, the link is the reset route, PasswordResetLinkSent follows.
    [Fact]
    public async Task The_broker_mails_ResetPassword_with_a_token_that_exists_and_dispatches_PasswordResetLinkSent()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<PasswordBrokerManager>();
        Assert.Equal(PasswordBroker.ResetLinkSent, await manager.SendResetLinkAsync(Credentials.Of(("email", "ada@example.com"))));

        var link = new Uri(AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app))));
        var token = link.AbsolutePath["/reset-password/".Length..];
        Assert.Matches("^[0-9a-f]{64}$", token);
        Assert.Equal("?email=ada%40example.com", link.Query);
        Assert.True(await manager.Broker().TokenExistsAsync(fixture.Users.Stored(1)!, token));
        Assert.Equal(1, ((M17Account)Assert.Single(fixture.EventsOf<PasswordResetLinkSent>()).User).Id);

        // A second request inside the throttle (60 s) is refused and sends nothing.
        Assert.Equal(PasswordBroker.ResetThrottled, await manager.SendResetLinkAsync(Credentials.Of(("email", "ada@example.com"))));
        Assert.Single(AccountTestApp.Mails(app));
        fixture.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(PasswordBroker.ResetLinkSent, await manager.SendResetLinkAsync(Credentials.Of(("email", "ada@example.com"))));
        Assert.False(await manager.Broker().TokenExistsAsync(fixture.Users.Stored(1)!, token)); // the new token replaced it
    }

    // ------------------------------------------------------------------ ForgotPasswordWithoutDefaultRoutesTest

    // Laravel's tests/Integration/Auth/ForgotPasswordWithoutDefaultRoutesTest.php: the app names its reset page
    // custom.password.reset, not password.reset.
    private static void CustomResetRoute(IRouter router)
        => router.Web().Group(static web => web.Get("/custom/password/reset/{token}", static (_, _) => ValueTask.FromResult(Response.Text("reset"))).Name("custom.password.reset"));

    private static async Task<string> SendLinkAsync(Application app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PasswordBrokerManager>().SendResetLinkAsync(Credentials.Of(("email", "ada@example.com")));
    }

    // testItCannotSendForgotPasswordEmail: Laravel's RouteNotFoundException "Route [password.reset] not defined.", after
    // the token is stored; no mail goes out.
    [Fact]
    public async Task Without_a_password_reset_route_the_default_mail_cannot_be_sent()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build(routes: CustomResetRoute);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendLinkAsync(app));
        Assert.StartsWith("Route [password.reset] not defined.", error.Message);
        Assert.Empty(AccountTestApp.Mails(app));
        await using var scope = app.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<PasswordBrokerManager>().Broker().Repository.RecentlyCreatedTokenAsync(fixture.Users.Stored(1)!));
    }

    // testItCanSendForgotPasswordEmailViaCreateUrlUsing: route('custom.password.reset', $token).
    [Fact]
    public async Task Without_a_password_reset_route_CreateUrlUsing_sends_the_mail()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build(routes: CustomResetRoute);
        var urls = app.Services.GetRequiredService<UrlGenerator>();
        ResetPassword.CreateUrlUsing((_, token) => fixture.AppUrl + urls.Route("custom.password.reset", ("token", token)));
        Assert.Equal(PasswordBroker.ResetLinkSent, await SendLinkAsync(app));
        Assert.Matches("^http://127.0.0.1:19399/custom/password/reset/[0-9a-f]{64}$", AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app))));
    }

    // testItCanSendForgotPasswordEmailViaToMailUsing: the whole message, with route('custom.password.reset', $token).
    [Fact]
    public async Task Without_a_password_reset_route_ToMailUsing_sends_the_mail()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build(routes: CustomResetRoute);
        var urls = app.Services.GetRequiredService<UrlGenerator>();
        ResetPassword.ToMailUsing((_, token) => new MailMessage()
            .Subject("Reset Password Notification")
            .Line("You are receiving this email because we received a password reset request for your account.")
            .Action("Reset Password", fixture.AppUrl + urls.Route("custom.password.reset", ("token", token)))
            .Line("If you did not request a password reset, no further action is required."));
        Assert.Equal(PasswordBroker.ResetLinkSent, await SendLinkAsync(app));
        var mail = Assert.Single(AccountTestApp.Mails(app));
        Assert.Equal("Reset Password Notification", mail.Original.Subject);
        Assert.Matches("^http://127.0.0.1:19399/custom/password/reset/[0-9a-f]{64}$", AccountTestApp.LinkIn(mail));
    }

    [Fact]
    public async Task VerifyEmail_links_to_a_temporary_signed_verification_route_for_the_users_key_and_sha1_email()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build();
        var user = fixture.Users.Stored(2)!;
        await SendAsync(app, user, new VerifyEmail());

        var mail = Assert.Single(AccountTestApp.Mails(app));
        Assert.Equal("Verify Email Address", mail.Original.Subject);
        Assert.Contains("Please click the button below to verify your email address.", mail.Original.TextBody);
        Assert.Contains("If you did not create an account, no further action is required.", mail.Original.TextBody);
        var link = AccountTestApp.LinkIn(mail);
        var expires = fixture.Time.GetUtcNow().AddMinutes(60).ToUnixTimeSeconds();
        var sha1 = EmailVerification.Hash("grace@example.com");
        Assert.Matches($"^http://127\\.0\\.0\\.1:19399/verify-email/2/{sha1}\\?expires={expires}&signature=[0-9a-f]{{64}}$", link);
        Assert.Matches("^[0-9a-f]{40}$", sha1);

        // The signature is the one URL::temporarySignedRoute makes: the signer rebuilds the same URL.
        var signer = app.Services.GetRequiredService<UrlSigner>();
        Assert.Equal(link, signer.TemporarySignedRoute(null, "verification.verify", DateTimeOffset.FromUnixTimeSeconds(expires), [("id", "2"), ("hash", sha1)]));
    }

    [Fact]
    public async Task VerifyEmail_follows_auth_verification_expire_and_the_callbacks()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build(auth: static o => o.VerificationExpire = 5);
        await SendAsync(app, fixture.Users.Stored(2)!, new VerifyEmail());
        Assert.Contains("expires=" + fixture.Time.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), AccountTestApp.LinkIn(AccountTestApp.Mails(app)[0]));

        VerifyEmail.CreateUrlUsing(static user => "https://example.com/verify/" + user.NotifiableKey);
        await SendAsync(app, fixture.Users.Stored(2)!, new VerifyEmail());
        Assert.Equal("https://example.com/verify/2", AccountTestApp.LinkIn(AccountTestApp.Mails(app)[1]));

        VerifyEmail.ToMailUsing(static (_, url) => new MailMessage().Subject("Custom").Action("Go", url + "?custom=1"));
        await SendAsync(app, fixture.Users.Stored(2)!, new VerifyEmail());
        Assert.Equal("Custom", AccountTestApp.Mails(app)[2].Original.Subject);
        Assert.Equal("https://example.com/verify/2?custom=1", AccountTestApp.LinkIn(AccountTestApp.Mails(app)[2]));
    }

    [Fact]
    public async Task VerifyEmail_in_Portuguese()
    {
        var fixture = new AccountTestApp(19399);
        await using var app = fixture.Build();
        await SendAsync(app, fixture.Users.Stored(2)!, new VerifyEmail().Locale("pt"));
        var mail = Assert.Single(AccountTestApp.Mails(app)).Original;
        Assert.Equal("Verificar endereço de email", mail.Subject);
    }

    // ------------------------------------------------------------------ the flows over HTTP

    private static async Task<HttpResponseMessage> PostAsync(Browser browser, string path, params KeyValuePair<string, string>[] fields)
    {
        await browser.GetAsync("/login"); // the CSRF token
        return await browser.PostFormAsync(path, fields);
    }

    private static KeyValuePair<string, string> F(string name, string value) => new(name, value);

    private static string PathOf(string url) => new Uri(url).PathAndQuery;

    [Fact]
    public async Task Forgot_password_mails_a_link_that_resets_the_password_once_and_the_new_password_signs_in()
    {
        var port = TestPorts.Free();
        var fixture = new AccountTestApp(port);
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        var before = fixture.Users.Stored(1)!.RememberToken;

        using (var unknown = await PostAsync(browser, "/forgot-password", F("email", "nobody@example.com")))
            Assert.Equal("passwords.user|We can't find a user with that email address.", browser.LastBody);
        using (var sent = await PostAsync(browser, "/forgot-password", F("email", "ada@example.com")))
            Assert.Equal("passwords.sent|We have emailed your password reset link.", browser.LastBody);
        using (var throttled = await PostAsync(browser, "/forgot-password", F("email", "ada@example.com")))
            Assert.Equal("passwords.throttled|Please wait before retrying.", browser.LastBody);

        // Follow the link in the mail.
        var link = AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app)));
        Assert.StartsWith(fixture.AppUrl + "/reset-password/", link, StringComparison.Ordinal);
        using (var page = await browser.GetAsync(PathOf(link)))
            Assert.StartsWith("reset|", browser.LastBody, StringComparison.Ordinal);
        var parts = browser.LastBody!.Split('|');
        var token = parts[1];
        Assert.Equal("ada@example.com", parts[2]);

        using (var wrong = await browser.PostFormAsync("/reset-password", [F("token", (token[0] == '0' ? "1" : "0") + token[1..]), F("email", "ada@example.com"), F("password", "new-password")]))
            Assert.Equal("passwords.token|This password reset token is invalid.", browser.LastBody);
        using (var otherUser = await browser.PostFormAsync("/reset-password", [F("token", token), F("email", "grace@example.com"), F("password", "new-password")]))
            Assert.Equal("passwords.token|This password reset token is invalid.", browser.LastBody);
        await browser.GetAsync(PathOf(link));
        using (var reset = await browser.PostFormAsync("/reset-password", [F("token", token), F("email", "ada@example.com"), F("password", "new-password")]))
            Assert.Equal("passwords.reset|Your password has been reset.", browser.LastBody);
        var stored = fixture.Users.Stored(1)!;
        Assert.True(AuthTestApp.Hasher.Check("new-password", stored.Password!));
        Assert.NotEqual(before, stored.RememberToken);
        Assert.Equal(60, stored.RememberToken!.Length);
        Assert.Equal(1, ((M17Account)Assert.Single(fixture.EventsOf<PasswordReset>()).User).Id);

        // The token was deleted: the link works once.
        await browser.GetAsync(PathOf(link));
        using (var again = await browser.PostFormAsync("/reset-password", [F("token", token), F("email", "ada@example.com"), F("password", "third-password")]))
            Assert.Equal("passwords.token|This password reset token is invalid.", browser.LastBody);

        using (var old = await PostAsync(browser, "/login", F("email", "ada@example.com"), F("password", AuthTestApp.Password)))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, old.StatusCode);
        using (var login = await PostAsync(browser, "/login", F("email", "ada@example.com"), F("password", "new-password")))
            Assert.Equal("/dashboard", login.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task An_expired_reset_token_is_refused()
    {
        var port = TestPorts.Free();
        var fixture = new AccountTestApp(port);
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await PostAsync(browser, "/forgot-password", F("email", "ada@example.com"));
        var link = AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app)));
        var token = new Uri(link).AbsolutePath["/reset-password/".Length..];
        fixture.Time.Advance(TimeSpan.FromMinutes(61));
        await browser.GetAsync(PathOf(link));
        using var expired = await browser.PostFormAsync("/reset-password", [F("token", token), F("email", "ada@example.com"), F("password", "new-password")]);
        Assert.StartsWith("passwords.token|", browser.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Registration_mails_a_verification_link_and_following_it_verifies_and_opens_the_dashboard()
    {
        var port = TestPorts.Free();
        var fixture = new AccountTestApp(port);
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var register = await PostAsync(browser, "/register", F("name", "Lin"), F("email", "lin@example.com"), F("password", "password")))
            Assert.Equal("/dashboard", register.Headers.Location!.OriginalString);
        var user = Assert.IsType<M17Account>(Assert.Single(fixture.EventsOf<Registered>()).User);
        Assert.Equal("lin@example.com", user.Email);
        var mail = Assert.Single(AccountTestApp.Mails(app));
        Assert.Equal("lin@example.com", Assert.Single(mail.Original.To).Email);

        // Not verified: the dashboard sends the user to the notice, and JSON gets Laravel's 403.
        using (var dashboard = await browser.GetAsync("/dashboard?tab=posts"))
            Assert.Equal("/verify-email", dashboard.Headers.Location!.OriginalString);
        using (var json = await browser.GetAsync("/dashboard", static m =>
               {
                   m.Headers.Remove("Accept");
                   m.Headers.Accept.ParseAdd("application/json");
               }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, json.StatusCode);
            Assert.Equal("{\"message\":\"Your email address is not verified.\"}", browser.LastBody);
        }
        using (var custom = await browser.GetAsync("/billing"))
            Assert.Equal("/billing/verify", custom.Headers.Location!.OriginalString);

        // Follow the link: verified, Verified dispatched, back to the page the user wanted.
        (await browser.GetAsync("/dashboard?tab=posts")).Dispose(); // the intended URL again (/billing replaced it)
        using (var verify = await browser.GetAsync(PathOf(AccountTestApp.LinkIn(mail))))
            Assert.Equal("/dashboard?tab=posts", verify.Headers.Location!.OriginalString);
        var stored = fixture.Users.Stored(user.Id)!;
        Assert.NotNull(stored.EmailVerifiedAt);
        Assert.Equal(0, stored.EmailVerifiedAt!.Value.Millisecond);
        Assert.Single(fixture.EventsOf<Verified>());
        using (var dashboard = await browser.GetAsync("/dashboard"))
            Assert.Equal("dashboard:Lin", browser.LastBody);

        // Following it again changes nothing and dispatches nothing.
        using (var again = await browser.GetAsync(PathOf(AccountTestApp.LinkIn(mail))))
            Assert.Equal("/dashboard?verified=1", again.Headers.Location!.OriginalString);
        Assert.Single(fixture.EventsOf<Verified>());
    }

    [Fact]
    public async Task A_verification_link_is_refused_when_tampered_expired_or_someone_elses_and_needs_a_session()
    {
        var port = TestPorts.Free();
        var fixture = new AccountTestApp(port);
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);

        var grace = new Browser(client);
        using (var login = await PostAsync(grace, "/login", F("email", "grace@example.com"), F("password", AuthTestApp.Password)))
            Assert.Equal(HttpStatusCode.Found, login.StatusCode);
        await PostAsync(grace, "/email/verification-notification");
        var link = PathOf(AccountTestApp.LinkIn(Assert.Single(AccountTestApp.Mails(app))));

        // Without a session: the auth middleware runs first.
        using (var guest = await new Browser(client).GetAsync(link))
            Assert.Equal("/login", guest.Headers.Location!.OriginalString);

        // Another user's session with Grace's (correctly signed) link: EmailVerificationRequest::authorize fails.
        var ada = new Browser(client);
        await PostAsync(ada, "/login", F("email", "ada@example.com"), F("password", AuthTestApp.Password));
        using (var other = await ada.GetAsync(link))
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);

        // A changed hash or id breaks the signature.
        using (var tampered = await grace.GetAsync(link.Replace("/verify-email/2/", "/verify-email/1/", StringComparison.Ordinal)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);
            Assert.Contains("Invalid signature.", grace.LastBody);
        }

        // The link expires after auth.verification.expire minutes.
        fixture.Time.Advance(TimeSpan.FromMinutes(61));
        using (var expired = await grace.GetAsync(link))
        {
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
            Assert.Contains("Invalid signature.", grace.LastBody);
        }
        Assert.Null(fixture.Users.Stored(2)!.EmailVerifiedAt);
        Assert.Empty(fixture.EventsOf<Verified>());
    }

    // The re-send is throttled as Breeze routes it (throttle:6,1): a seventh POST in a minute is 429.
    [Fact]
    public async Task Resending_the_verification_link_is_throttled_six_a_minute()
    {
        var port = TestPorts.Free();
        var fixture = new AccountTestApp(port);
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var grace = new Browser(client);
        await PostAsync(grace, "/login", F("email", "grace@example.com"), F("password", AuthTestApp.Password));
        await grace.GetAsync("/verify-email");
        for (var i = 0; i < 6; i++)
        {
            using var sent = await grace.PostFormAsync("/email/verification-notification");
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        }
        using (var limited = await grace.PostFormAsync("/email/verification-notification"))
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(6, AccountTestApp.Mails(app).Count);
    }

    [Fact]
    public async Task The_current_password_rule_checks_the_signed_in_users_password_on_the_guard()
    {
        var port = TestPorts.Free();
        var fixture = new AccountTestApp(port);
        await using var app = fixture.Build();
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var ada = new Browser(client);
        await PostAsync(ada, "/login", F("email", "ada@example.com"), F("password", AuthTestApp.Password));
        await ada.GetAsync("/login");
        using (var right = await ada.PostFormAsync("/current-password", [F("current_password", AuthTestApp.Password)]))
            Assert.Equal("True:True:", ada.LastBody);
        using (var wrong = await ada.PostFormAsync("/current-password", [F("current_password", "guess")]))
            Assert.Equal("False:False:The password is incorrect.", ada.LastBody);
    }
}
