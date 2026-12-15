using System.Net;
using System.Text.RegularExpressions;
using LaraNet.Core.Auth;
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
// while a tampered one is refused. Hashes Laravel made (bcrypt and Argon2id) verify. Exits 0 only when all of it holds.
const int Port = 19357;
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
var users = new InMemoryUserProvider<ProofUser>(hasher,
    [new ProofUser { Id = 1, Name = "Ada", Email = "ada@example.com", Password = hasher.Make(Password) }],
    static u => new ProofUser { Id = u.Id, Name = u.Name, Email = u.Email, Password = u.Password, RememberToken = u.RememberToken },
    static (u, key) => key == "email" ? u.Email : null);

var app = Application.Configure()
    .WithServices(services =>
    {
        services.AddWeb();
        services.AddCache();
        services.AddHashing(o => o.BcryptRounds = 10);
        services.AddAppKey(AppKey.Generate());
        services.AddAuth(o => o.Provider("users", _ => users).SessionGuard("web").SanctumGuard());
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

[Authenticatable, HasApiTokens]
public sealed partial class ProofUser
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Password { get; set; }
    public string? RememberToken { get; set; }
}
