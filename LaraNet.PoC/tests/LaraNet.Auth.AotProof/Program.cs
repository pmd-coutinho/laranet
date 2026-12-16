using System.Net;
using System.Text.RegularExpressions;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

// M17 under Native AOT: a browser signs in through the session guard (CSRF, bcrypt check, session regeneration and a
// remember cookie), a generated [Authenticatable] user is restored from the session and from the remember cookie, a
// Sanctum personal access token authenticates an API request (abilities enforced), and a signed URL is accepted
// while a tampered one is refused. Hashes Laravel made (bcrypt and Argon2id) verify. Phase 2: Registered sends the
// verification link (the listener AddAuth wires), the verified middleware holds the dashboard until the signed link is
// followed, and the password broker (cache tokens) sends, throttles and redeems a reset token. Exits 0 only when all
// of it holds.
// A port the OS picks (bound to port 0, read, released), so a proof run never collides with a test run.
var Port = FreePort();
ProofUser.Root = $"http://127.0.0.1:{Port}";
const string Password = "correct horse battery staple";
var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

// Laravel 12 / PHP 8.4: Hash::make('password') with bcrypt (cost 12) and argon2id (m=65536, t=4, p=1).
Check(PasswordHashing.Verify("password", "$2y$12$ueqMTtTbmQ3EjF7Yr/ddmeTPLE2MYOZuFV6cwgBcARAWqsQ7fSIp2"), "Laravel bcrypt hash verifies");
Check(PasswordHashing.Verify("password", "$argon2id$v=19$m=65536,t=4,p=1$YjRyT0VIMFRQbUZKVFpTZQ$V0nr7DpoTyDAny333RoGaCHwUGcZKOKJ7eRm4AgBNTY"), "Laravel argon2id hash verifies");
Check(!PasswordHashing.Verify("Password", "$2y$12$ueqMTtTbmQ3EjF7Yr/ddmeTPLE2MYOZuFV6cwgBcARAWqsQ7fSIp2"), "wrong password is rejected");

var hasher = new HashManager(new HashingOptions { BcryptRounds = 10 });
var users = new ProofUsers(hasher, new ProofUser { Id = 1, Name = "Ada", Email = "ada@example.com", Password = hasher.Make(Password) });

var app = Application.Configure()
    .WithServices(services =>
    {
        services.AddWeb();
        services.AddCache();
        services.AddHashing(o => o.BcryptRounds = 10);
        services.AddAppKey(AppKey.Generate());
        services.AddAuth(o => o.Provider("users", _ => users).SessionGuard("web").SanctumGuard()
            .Passwords("users", configure: static b => b with { Driver = "cache" }));
        services.AddSanctum();
        services.AddSignedUrls();
    })
    .WithRoutes(routes => routes.Map(router =>
    {
        router.Web().Group(web =>
        {
            web.Get("/login", static (_, request) => ValueTask.FromResult(Response.Html(
                "<input name=\"_token\" value=\"" + request.Session().Token + "\">"))).Name("login");
            web.Post("/login", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var ok = await request.Auth().AttemptAsync(
                    Credentials.Of(("email", form["email"].ToString()), ("password", form["password"].ToString())), remember: true);
                return ok ? Redirect.Intended(request, "/me") : Response.Text("failed", 422);
            });
            web.Get("/me", static (_, request) => ValueTask.FromResult(Response.Text(
                "me:" + request.GetUser<ProofUser>()!.Name + ":" + request.Auth().ViaRemember)), Requires.Auth()).Name("me");
            web.Get("/dashboard", static (_, _) => ValueTask.FromResult(Response.Text("dashboard")), Requires.Auth(), Requires.Verified()).Name("dashboard");
            web.Get("/verify-email", static (_, _) => ValueTask.FromResult(Response.Text("notice")), Requires.Auth()).Name("verification.notice");
            web.Get("/verify-email/{id}/{hash}", static async (_, request) =>
            {
                if (await EmailVerification.AuthorizeAsync(request, request.RouteValues.GetString("id"), request.RouteValues.GetString("hash")) is { } denied)
                    return denied;
                await EmailVerification.FulfillAsync(request);
                return Response.Text("verified");
            }, Requires.Auth(), Requires.Signed()).Name("verification.verify");
            web.Post("/forgot-password", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                return Response.Text(await request.Passwords().SendResetLinkAsync(Credentials.Of(("email", form["email"].ToString()))));
            });
            web.Get("/reset-password/{token}", static (_, _) => ValueTask.FromResult(Response.Text("reset"))).Name("password.reset");
            web.Post("/reset-password", static async (services, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var provider = request.Auth().Guard().Provider!;
                return Response.Text(await request.Passwords().ResetAsync(
                    Credentials.Of(("email", form["email"].ToString()), ("password", form["password"].ToString()), ("token", form["token"].ToString())),
                    async (user, password) =>
                    {
                        provider.SetAuthPassword(user, services.GetRequiredService<IHasher>().Make(password));
                        await provider.SaveAsync(user);
                    }));
            });
            web.Get("/unsubscribe/{user}", static (_, request) => ValueTask.FromResult(Response.Text("unsubscribed:" + request.RouteValues.GetString("user"))),
                Requires.Signed()).Name("unsubscribe");
        });
        router.Get("/api/user", static (_, request) => ValueTask.FromResult(Response.Text(
            "api:" + request.GetUser<ProofUser>()!.Name + ":" + request.GetUser<ProofUser>()!.TokenCan("posts:read"))), Requires.Auth("sanctum"));
        router.Get("/api/admin", static (_, _) => ValueTask.FromResult(Response.Text("admin")), Requires.Auth("sanctum"), Requires.Abilities("admin"));
    }))
    .Build();

using var stop = new CancellationTokenSource();
var server = app.RunAsync(Port, stop.Token);
using var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
using var client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{Port}") };
var cookies = new Dictionary<string, string>(StringComparer.Ordinal);

async Task<(HttpStatusCode Status, string Body, string? Location)> SendAsync(HttpMethod method, string path, Dictionary<string, string>? form = null, string? bearer = null, Dictionary<string, string>? jar = null)
{
    jar ??= cookies;
    using var message = new HttpRequestMessage(method, path);
    message.Headers.TryAddWithoutValidation("Accept", bearer is null ? "text/html" : "application/json");
    if (jar.Count > 0)
        message.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(static c => c.Key + "=" + c.Value)));
    if (bearer is not null)
        message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
    if (form is not null)
        message.Content = new FormUrlEncodedContent(form);
    using var response = await client.SendAsync(message);
    if (response.Headers.TryGetValues("Set-Cookie", out var values))
    {
        foreach (var header in values)
        {
            var pair = header.Split(';', 2)[0];
            var eq = pair.IndexOf('=');
            if (pair[(eq + 1)..].Length == 0 || header.Contains("max-age=0", StringComparison.OrdinalIgnoreCase))
                jar.Remove(pair[..eq]);
            else
                jar[pair[..eq]] = pair[(eq + 1)..];
        }
    }
    return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.Location?.OriginalString);
}

string loginPage = "";
for (var attempt = 0; attempt < 100; attempt++)
{
    try
    {
        loginPage = (await SendAsync(HttpMethod.Get, "/login")).Body;
        break;
    }
    catch (HttpRequestException)
    {
        await Task.Delay(20);
    }
}
try
{
    // 1. The session guard: a guest is sent to login, a wrong password fails, the right one signs in.
    var guest = await SendAsync(HttpMethod.Get, "/me");
    Check(guest.Status == HttpStatusCode.Found && guest.Location == "/login", $"guest redirected to login: {guest.Status} {guest.Location}");
    var token = Regex.Match(loginPage, "value=\"([^\"]+)\"").Groups[1].Value;
    var before = cookies.GetValueOrDefault("laranet_session");
    var wrong = await SendAsync(HttpMethod.Post, "/login", new() { ["_token"] = token, ["email"] = "ada@example.com", ["password"] = "nope" });
    Check(wrong.Status == HttpStatusCode.UnprocessableEntity, $"wrong password: {wrong.Status}");
    token = Regex.Match((await SendAsync(HttpMethod.Get, "/login")).Body, "value=\"([^\"]+)\"").Groups[1].Value;
    var login = await SendAsync(HttpMethod.Post, "/login", new() { ["_token"] = token, ["email"] = "ada@example.com", ["password"] = Password });
    Check(login.Status == HttpStatusCode.Found && login.Location == "/me", $"login redirects to the intended page: {login.Status} {login.Location}");
    Check(cookies.GetValueOrDefault("laranet_session") != before, "the session ID changes at login");
    var me = await SendAsync(HttpMethod.Get, "/me");
    Check(me.Body == "me:Ada:False", $"session user: {me.Body}");

    // 2. Remember-me: only the remember cookie, in a new browser.
    var recaller = cookies.FirstOrDefault(static c => c.Key.StartsWith("remember_web_", StringComparison.Ordinal));
    Check(recaller.Key is not null && users.Stored("1")!.RememberToken is { Length: 60 }, "remember cookie and token");
    var fresh = new Dictionary<string, string>(StringComparer.Ordinal) { [recaller.Key ?? "x"] = recaller.Value ?? "" };
    var remembered = await SendAsync(HttpMethod.Get, "/me", jar: fresh);
    Check(remembered.Body == "me:Ada:True", $"remembered user: {remembered.Body}");

    // 3. Sanctum: a personal access token with abilities.
    var tokens = app.Services.GetRequiredService<PersonalAccessTokens>();
    var created = await tokens.CreateTokenAsync("users", "1", "proof", ["posts:read"]);
    var api = await SendAsync(HttpMethod.Get, "/api/user", bearer: created.PlainTextToken, jar: []);
    Check(api.Body == "api:Ada:True", $"token user: {api.Status} {api.Body}");
    var admin = await SendAsync(HttpMethod.Get, "/api/admin", bearer: created.PlainTextToken, jar: []);
    Check(admin.Status == HttpStatusCode.Forbidden, $"missing ability: {admin.Status}");
    var forged = await SendAsync(HttpMethod.Get, "/api/user", bearer: created.PlainTextToken[..^1] + "x", jar: []);
    Check(forged.Status == HttpStatusCode.Unauthorized, $"forged token: {forged.Status}");

    // 4. Signed URLs.
    var signer = new UrlSigner(app.Services.GetRequiredService<UrlGenerator>(), app.Services.GetRequiredService<AppKey>()) { Root = $"http://127.0.0.1:{Port}" };
    var signed = signer.SignedRoute(null, "unsubscribe", ("user", "1"));
    var valid = await SendAsync(HttpMethod.Get, signed[$"http://127.0.0.1:{Port}".Length..], jar: []);
    Check(valid.Body == "unsubscribed:1", $"signed URL: {valid.Status} {valid.Body}");
    var tampered = await SendAsync(HttpMethod.Get, signed[$"http://127.0.0.1:{Port}".Length..].Replace("/unsubscribe/1", "/unsubscribe/2"), jar: []);
    Check(tampered.Status == HttpStatusCode.Forbidden, $"tampered signed URL: {tampered.Status}");

    // 5. Email verification: Registered mails the link (AddAuth's listener), the verified middleware holds the
    // dashboard (a redirect, or 403 for JSON) until the signed link is followed.
    var held = await SendAsync(HttpMethod.Get, "/dashboard");
    Check(held.Status == HttpStatusCode.Found && held.Location == "/verify-email", $"unverified dashboard: {held.Status} {held.Location}");
    await app.Services.GetRequiredService<EventDispatcher>().DispatchAsync(new Registered(users.Stored("1")!), app.Services);
    Check(ProofUser.Outbox.Count == 1 && ProofUser.Outbox[0].StartsWith("verify:", StringComparison.Ordinal), $"verification link sent: {string.Join(",", ProofUser.Outbox)}");
    var link = ProofUser.Outbox[0]["verify:".Length..];
    var other = await SendAsync(HttpMethod.Get, link.Replace("/verify-email/1/", "/verify-email/2/", StringComparison.Ordinal));
    Check(other.Status == HttpStatusCode.Forbidden, $"tampered verification link: {other.Status}");
    var verified = await SendAsync(HttpMethod.Get, link);
    Check(verified.Body == "verified" && users.Stored("1")!.EmailVerifiedAt is not null, $"verification link: {verified.Status} {verified.Body}");
    var dashboard = await SendAsync(HttpMethod.Get, "/dashboard");
    Check(dashboard.Body == "dashboard", $"verified dashboard: {dashboard.Status} {dashboard.Body}");

    // 6. Password reset through the broker: sent, throttled, unknown user, wrong token, reset, sign in with the new one.
    async Task<string> PostFormAsync(string path, Dictionary<string, string> form)
    {
        form["_token"] = Regex.Match((await SendAsync(HttpMethod.Get, "/login")).Body, "value=\"([^\"]+)\"").Groups[1].Value;
        return (await SendAsync(HttpMethod.Post, path, form)).Body;
    }
    Check(await PostFormAsync("/forgot-password", new() { ["email"] = "ada@example.com" }) == PasswordBroker.ResetLinkSent, "reset link sent");
    Check(await PostFormAsync("/forgot-password", new() { ["email"] = "ada@example.com" }) == PasswordBroker.ResetThrottled, "reset link throttled");
    Check(await PostFormAsync("/forgot-password", new() { ["email"] = "nobody@example.com" }) == PasswordBroker.InvalidUser, "unknown user");
    var resetToken = ProofUser.Outbox.LastOrDefault(static m => m.StartsWith("reset:", StringComparison.Ordinal))?["reset:".Length..] ?? "";
    Check(Regex.IsMatch(resetToken, "^[0-9a-f]{64}$"), $"reset token: {resetToken}");
    Check(await PostFormAsync("/reset-password", new() { ["email"] = "ada@example.com", ["password"] = "new password", ["token"] = (resetToken[0] == '0' ? "1" : "0") + resetToken[1..] }) == PasswordBroker.InvalidToken, "wrong token refused");
    Check(await PostFormAsync("/reset-password", new() { ["email"] = "ada@example.com", ["password"] = "new password", ["token"] = resetToken }) == PasswordBroker.PasswordReset, "password reset");
    Check(await PostFormAsync("/reset-password", new() { ["email"] = "ada@example.com", ["password"] = "again", ["token"] = resetToken }) == PasswordBroker.InvalidToken, "token used once");
    var relogin = await SendAsync(HttpMethod.Post, "/login", new()
    {
        ["_token"] = Regex.Match((await SendAsync(HttpMethod.Get, "/login")).Body, "value=\"([^\"]+)\"").Groups[1].Value,
        ["email"] = "ada@example.com",
        ["password"] = "new password",
    });
    Check(relogin.Status == HttpStatusCode.Found, $"sign in with the new password: {relogin.Status}");
}
finally
{
    stop.Cancel();
    try { await server; } catch (OperationCanceledException) { }
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("FAILED:\n  " + string.Join("\n  ", failures));
    return 1;
}
Console.WriteLine("OK");
return 0;

static int FreePort()
{
    using var listener = new System.Net.Sockets.TcpListener(IPAddress.Any, 0); // the app listens on every interface
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

[Authenticatable, HasApiTokens]
public sealed partial class ProofUser : ICanResetPassword, IMustVerifyEmail
{
    /// <summary>What the user was sent: <c>verify:{url}</c> and <c>reset:{token}</c> (the proof has no mail).</summary>
    public static readonly List<string> Outbox = [];

    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Password { get; set; }
    public string? RememberToken { get; set; }
    public DateTimeOffset? EmailVerifiedAt { get; set; }

    public string GetEmailForPasswordReset() => Email;
    public string GetEmailForVerification() => Email;

    public ValueTask SendPasswordResetNotificationAsync(string token, IServiceProvider services, CancellationToken ct = default)
    {
        Outbox.Add("reset:" + token);
        return ValueTask.CompletedTask;
    }

    /// <summary>The proof app's own URL, set once its port is known.</summary>
    public static string Root { get; set; } = "";

    public ValueTask SendEmailVerificationNotificationAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var url = services.GetRequiredService<UrlSigner>().WithRoot(Root)
            .TemporarySignedRoute(null, "verification.verify", DateTimeOffset.UtcNow.AddMinutes(60), [("id", Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("hash", EmailVerification.Hash(Email))]);
        Outbox.Add("verify:" + url[Root.Length..]);
        return ValueTask.CompletedTask;
    }

    public ProofUser Copy() => new() { Id = Id, Name = Name, Email = Email, Password = Password, RememberToken = RememberToken, EmailVerifiedAt = EmailVerifiedAt };
}

/// <summary>A provider that saves every column (the phase 2 flows save the verification time and the new password).</summary>
public sealed class ProofUsers(IHasher hasher, params ProofUser[] seed) : UserProvider<ProofUser>(hasher)
{
    private readonly Dictionary<string, ProofUser> _users = seed.ToDictionary(static u => u.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public ProofUser? Stored(string id) => _users.GetValueOrDefault(id);

    public override ValueTask<ProofUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
        => ValueTask.FromResult(_users.GetValueOrDefault(identifier)?.Copy());

    public override ValueTask<ProofUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
    {
        var email = LookupCredentials(credentials).FirstOrDefault(static p => p.Key == "email").Value;
        return ValueTask.FromResult(_users.Values.FirstOrDefault(u => u.Email == email)?.Copy());
    }

    protected override ValueTask SaveAsync(ProofUser user, CancellationToken ct)
    {
        _users[user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = user.Copy();
        return ValueTask.CompletedTask;
    }
}
