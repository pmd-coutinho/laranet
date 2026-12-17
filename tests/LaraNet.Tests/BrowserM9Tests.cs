extern alias Sample;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using SampleWebRoutes = Sample::Publishing.App.Routes.WebRoutes;

namespace LaraNet.Tests;

/// <summary>A form request bound from JSON on the API route and from an HTML form on the web route.</summary>
public sealed record SignupForm(string Name, int Age, bool Subscribe = false, SignupPlan Plan = SignupPlan.Free) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Name))
            (errors ??= new())["name"] = ["The name field is required."];
        else if (Name.Length > 20)
            (errors ??= new())["name"] = ["The name may not be longer than 20 characters."];
        if (Age is < 13 or > 120)
            (errors ??= new())["age"] = ["The age must be between 13 and 120."];
        return errors;
    }
}

public enum SignupPlan { Free, Pro }

public sealed class SignupController
{
    // Per instance (each app registers its own singleton): a static counter raced with BrowserM9UnitTests, which
    // calls the same action in parallel.
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    [Post("/m9/signup")]
    public Response Store([FromBody] SignupForm form)
    {
        Interlocked.Increment(ref _calls);
        return Response.Text($"{form.Name}|{form.Age}|{form.Subscribe}|{form.Plan}");
    }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(SignupForm))]
internal sealed partial class M9JsonContext : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>
/// M9 browser behaviour on the in-memory publishing app (encrypted-cookie sessions), over live HTTP. The flows that
/// depend on the transport run on raw Kestrel and on the ASP.NET Core adapter.
/// </summary>
public sealed class BrowserM9Tests
{
    private const string Ada = "ada@laranet.dev";

    internal static Application BuildSampleApp(
        Action<IServiceCollection>? services = null,
        Action<IRouter>? routes = null,
        string? connectionString = null,
        string? sessionStore = null)
        => Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(connectionString, sessionStore: sessionStore)))
            .WithServices(s => services?.Invoke(s))
            .WithRoutes(r => r.Map(router =>
            {
                if (connectionString is null)
                {
                    ApiRoutes.Define(router);
                    SampleWebRoutes.Define(router);
                }
                else
                {
                    ApiRoutes.Define(router, useDataHelpers: false);
                    SampleWebRoutes.Define(router, withDatabase: true);
                }
                routes?.Invoke(router);
            }))
            .Build();

    internal static async Task<HttpResponseMessage> LoginAsync(Browser browser, string email = Ada, string password = "password")
    {
        await browser.GetAsync("/login");
        return await browser.PostFormAsync("/login", [new("email", email), new("password", password)]);
    }

    [Theory]
    [InlineData(BrowserHostKind.RawKestrel)]
    [InlineData(BrowserHostKind.AspNetCore)]
    public async Task LoginLogout_RegeneratesTheSessionAndToken_AndRestoresTheUserFromTheCookie(BrowserHostKind kind)
    {
        var port = TestPorts.Free();
        await using var app = BuildSampleApp();
        await using var host = await BrowserHost.StartAsync(app, port, kind);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var page = await browser.GetAsync("/login"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal("text/html; charset=utf-8", page.Content.Headers.ContentType!.ToString());
            var cookies = page.Headers.GetValues("Set-Cookie").ToList();
            var session = Assert.Single(cookies, c => c.StartsWith("laranet_session=", StringComparison.Ordinal));
            Assert.Contains("httponly", session, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", session, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", session, StringComparison.OrdinalIgnoreCase);
            var xsrf = Assert.Single(cookies, c => c.StartsWith("XSRF-TOKEN=", StringComparison.Ordinal));
            Assert.DoesNotContain("httponly", xsrf, StringComparison.OrdinalIgnoreCase); // axios must read it
            Assert.DoesNotContain("secure", session, StringComparison.OrdinalIgnoreCase); // plain HTTP: SameAsRequest
        }
        var anonymousCookie = browser.Cookie("laranet_session");
        var anonymousToken = browser.Token;

        // Wrong password: back to the form, with the error and the email but never the password.
        using (var failed = await browser.PostFormAsync("/login", [new("email", Ada), new("password", "wrong")], configure: m => m.Headers.Referrer = new Uri(host.BaseAddress, "/login")))
        {
            Assert.Equal(HttpStatusCode.Found, failed.StatusCode);
            Assert.Equal("/login", failed.Headers.Location!.OriginalString);
        }
        await browser.GetAsync("/login");
        Assert.Contains("These credentials do not match our records.", browser.LastBody);
        Assert.Contains($"value=\"{Ada}\"", browser.LastBody);
        Assert.DoesNotContain("wrong", browser.LastBody);

        // Success: new session ID and token, then the intended page (none: the post list, or home in memory).
        using (var ok = await browser.PostFormAsync("/login", [new("email", Ada), new("password", "password")]))
        {
            Assert.Equal(HttpStatusCode.Found, ok.StatusCode);
            Assert.Equal("/", ok.Headers.Location!.OriginalString);
        }
        Assert.NotEqual(anonymousCookie, browser.Cookie("laranet_session"));
        using (var home = await browser.GetAsync("/"))
        {
            Assert.Contains("data-user-id=\"1\">Ada Lovelace", browser.LastBody);
            Assert.Contains("Welcome back, Ada Lovelace.", browser.LastBody);
        }
        Assert.NotEqual(anonymousToken, browser.Token);
        await browser.GetAsync("/");
        Assert.DoesNotContain("Welcome back", browser.LastBody); // flash lasted one request

        // The pre-login token no longer works.
        var loggedInToken = browser.Token;
        using (var stale = await browser.PostFormAsync("/logout", [new("_token", anonymousToken!)], withToken: false))
            Assert.Equal((HttpStatusCode)419, stale.StatusCode);

        using (var logout = await browser.PostFormAsync("/logout"))
            Assert.Equal(HttpStatusCode.Found, logout.StatusCode);
        await browser.GetAsync("/");
        Assert.DoesNotContain("data-user-id", browser.LastBody);
        Assert.Contains("You have been signed out.", browser.LastBody);
        await browser.GetAsync("/login");
        Assert.NotEqual(loggedInToken, browser.Token);
    }

    [Theory]
    [InlineData(BrowserHostKind.RawKestrel)]
    [InlineData(BrowserHostKind.AspNetCore)]
    public async Task Csrf_RejectsEveryBypassAttempt_With419_BeforeTheActionRuns(BrowserHostKind kind)
    {
        var port = TestPorts.Free();
        await using var app = BuildSampleApp(
            services: s => s.AddSingleton<SignupController>(),
            routes: r => r.Web().Group(web => web.Post("/m9/signup", GeneratedDispatchers.SignupController_Store)));
        await using var host = await BrowserHost.StartAsync(app, port, kind);
        using var client = Browser.CreateClient(host.BaseAddress);
        var victim = new Browser(client);
        var attacker = new Browser(client);
        await victim.GetAsync("/login");
        await attacker.GetAsync("/login");
        var protector = app.Services.GetRequiredService<CookieProtector>();
        var fields = new KeyValuePair<string, string>[] { new("name", "Mallory"), new("age", "30") };
        var controller = app.Services.GetRequiredService<SignupController>();
        var calls = controller.Calls;

        async Task Expect419(Browser browser, IEnumerable<KeyValuePair<string, string>> form, Action<HttpRequestMessage>? configure = null, bool json = false)
        {
            using var response = await browser.PostFormAsync("/m9/signup", form, withToken: false, configure: configure);
            Assert.Equal((HttpStatusCode)419, response.StatusCode);
            if (json)
                Assert.Equal("""{"error":"CSRF token mismatch."}""", browser.LastBody);
            else
                Assert.Contains("419 | Page Expired", browser.LastBody);
        }

        await Expect419(victim, fields);                                                        // no token at all
        await Expect419(victim, [.. fields, new("_token", "")]);                                // empty token
        await Expect419(victim, [.. fields, new("_token", victim.Token! + "x")]);               // altered token
        await Expect419(victim, [.. fields, new("_token", victim.Token!.ToUpperInvariant())]);  // case-folded token
        await Expect419(victim, [.. fields, new("_token", attacker.Token!)]);                   // the attacker's own valid token
        await Expect419(victim, [.. fields, new("_token", victim.Token!), new("_token", victim.Token!)]); // repeated field
        await Expect419(victim, fields, m => m.Headers.Add("X-CSRF-TOKEN", attacker.Token!));
        await Expect419(victim, fields, m => m.Headers.Add("X-XSRF-TOKEN", victim.Token!));     // plain token where the encrypted cookie belongs
        await Expect419(victim, fields, m => m.Headers.Add("X-XSRF-TOKEN", attacker.Cookie("XSRF-TOKEN")!));
        await Expect419(victim, fields, m => m.Headers.Add("X-XSRF-TOKEN", victim.Cookie("laranet_session")!)); // another cookie's ciphertext
        await Expect419(victim, fields, m => m.Headers.Add("X-XSRF-TOKEN", protector.Encrypt("laranet_session", victim.Token!)));
        await Expect419(victim, fields, m => m.Headers.Add("X-XSRF-TOKEN", new CookieProtector(new EphemeralDataProtectionProvider()).Encrypt("XSRF-TOKEN", victim.Token!)));
        // A cross-site form arrives without the victim's cookies (SameSite=Lax), so it has no session to match.
        await Expect419(new Browser(client), [.. fields, new("_token", victim.Token!)]);
        // JSON clients get the JSON 419.
        await Expect419(victim, fields, m => { m.Headers.Accept.Clear(); m.Headers.Accept.ParseAdd("application/json"); }, json: true);
        // Method spoofing does not skip the check.
        await Expect419(victim, [new("_method", "PUT"), new("email", Ada)]);
        // A _token inside a JSON body is not read: JSON clients must send a header.
        using (var tokenInJson = await victim.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/m9/signup")
               {
                   Content = new StringContent($$"""{"name":"Json","age":40,"_token":"{{victim.Token}}"}""", Encoding.UTF8, "application/json")
               }))
            Assert.Equal((HttpStatusCode)419, tokenInJson.StatusCode);
        Assert.Equal(calls, controller.Calls);

        // Each accepted form of the token.
        using (var field = await victim.PostFormAsync("/m9/signup", fields))
            Assert.Equal("Mallory|30|False|Free", await field.Content.ReadAsStringAsync());
        using (var header = await victim.PostFormAsync("/m9/signup", fields, withToken: false, configure: m => m.Headers.Add("X-CSRF-TOKEN", victim.Token!)))
            Assert.Equal(HttpStatusCode.OK, header.StatusCode);
        using (var axios = await victim.PostFormAsync("/m9/signup", fields, withToken: false, configure: m => m.Headers.Add("X-XSRF-TOKEN", victim.Cookie("XSRF-TOKEN")!)))
            Assert.Equal(HttpStatusCode.OK, axios.StatusCode);
        using (var jsonBody = await victim.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/m9/signup")
               {
                   Content = new StringContent("""{"name":"Json","age":40}""", Encoding.UTF8, "application/json")
               }, m => m.Headers.Add("X-XSRF-TOKEN", victim.Cookie("XSRF-TOKEN")!)))
            Assert.Equal("Json|40|False|Free", await jsonBody.Content.ReadAsStringAsync());
        Assert.Equal(calls + 4, controller.Calls);

        // GET is never checked.
        using (var get = await new Browser(client).GetAsync("/login"))
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
    }

    [Fact]
    public async Task FormBinding_UsesTheSameValidateRulesAsJson_AndTheQueryBindersTypeRules()
    {
        await using var app = BuildSampleApp(services: s => s.AddSingleton<SignupController>(), routes: r =>
        {
            r.Web().Group(web => web.Post("/m9/signup", GeneratedDispatchers.SignupController_Store));
            r.Post("/m9/api/signup", GeneratedDispatchers.SignupController_Store);
        });
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/login");
        void Json(HttpRequestMessage m)
        {
            m.Headers.Accept.Clear();
            m.Headers.Accept.ParseAdd("application/json");
        }

        async Task<string> ApiErrors(string json)
        {
            using var response = await client.PostAsync("/m9/api/signup", new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.Equal((HttpStatusCode)422, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        async Task<string> FormErrors(params (string Key, string Value)[] fields)
        {
            using var response = await browser.PostFormAsync("/m9/signup", fields.Select(static f => new KeyValuePair<string, string>(f.Key, f.Value)), configure: Json);
            Assert.Equal((HttpStatusCode)422, response.StatusCode);
            return browser.LastBody!;
        }

        // Validate() decides, identically, for JSON and for the form.
        Assert.Equal(await ApiErrors("""{"name":"  ","age":5}"""), await FormErrors(("name", "  "), ("age", "5")));
        Assert.Equal(await ApiErrors("""{"name":"ThisNameIsFarTooLongToAccept","age":200}"""),
            await FormErrors(("name", "ThisNameIsFarTooLongToAccept"), ("age", "200")));

        // Form strings are parsed with the query binder's rules: bad values, repeated keys, missing required members.
        var typed = JsonDocument.Parse(await FormErrors(("name", "Ann"), ("age", "abc"), ("subscribe", "yes"), ("plan", "gold")))
            .RootElement.GetProperty("errors");
        Assert.Equal("The age field must be a whole number.", typed.GetProperty("age")[0].GetString());
        Assert.Equal("The subscribe field must be true or false.", typed.GetProperty("subscribe")[0].GetString());
        Assert.Equal("The plan field must be one of: free, pro.", typed.GetProperty("plan")[0].GetString());
        var repeated = JsonDocument.Parse(await FormErrors(("name", "Ann"), ("name", "Bob"), ("age", "20"))).RootElement.GetProperty("errors");
        Assert.Equal("The name field may only be given once.", repeated.GetProperty("name")[0].GetString());
        var missing = JsonDocument.Parse(await FormErrors(("age", "20"))).RootElement.GetProperty("errors");
        Assert.Equal("The name field is required.", missing.GetProperty("name")[0].GetString());

        using (var ok = await browser.PostFormAsync("/m9/signup", [new("name", "Ann"), new("age", "20"), new("subscribe", "true"), new("plan", "PRO")]))
            Assert.Equal("Ann|20|True|Pro", await ok.Content.ReadAsStringAsync());

        // A browser (no JSON Accept) is redirected back with the errors and the old input instead.
        using (var page = await browser.GetAsync("/uploads")) { }
        using (var failed = await browser.PostFormAsync("/m9/signup", [new("name", "Ann<script>"), new("age", "5"), new("password", "hunter2")],
                   configure: m => m.Headers.Referrer = new Uri(host.BaseAddress, "/uploads")))
        {
            Assert.Equal(HttpStatusCode.Found, failed.StatusCode);
            Assert.Equal("/uploads", failed.Headers.Location!.OriginalString);
        }
        var session = await ReadSessionAsync(app, browser);
        Assert.Contains("The age must be between 13 and 120.", session.Data["errors"]);
        var old = JsonSerializer.Deserialize<Dictionary<string, string>>(session.Data["_old_input"])!;
        Assert.Equal(new Dictionary<string, string> { ["name"] = "Ann<script>", ["age"] = "5" }, old); // no password, no _token
        Assert.DoesNotContain("hunter2", session.Data["_old_input"]);

        // The API route still refuses form bodies: its contract is JSON only.
        using var apiForm = await client.PostAsync("/m9/api/signup", new FormUrlEncodedContent([new("name", "Ann"), new("age", "20")]));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, apiForm.StatusCode);
    }

    /// <summary>Decrypts the browser's session cookie (cookie store) to inspect what the server stored.</summary>
    internal static async Task<SessionState> ReadSessionAsync(Application app, Browser browser)
    {
        var protector = app.Services.GetRequiredService<CookieProtector>();
        Assert.True(protector.TryDecrypt("laranet_session", browser.Cookie("laranet_session"), out var reference));
        var state = await app.Services.GetRequiredService<ISessionStore>().LoadAsync(reference, default);
        return state!;
    }

    [Fact]
    public async Task CookieTampering_StartsANewAnonymousSession_AndNeverRevealsOrAcceptsForgedState()
    {
        await using var app = BuildSampleApp();
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await LoginAsync(browser);
        await browser.GetAsync("/");
        Assert.Contains("data-user-id=\"1\"", browser.LastBody);
        var good = browser.Cookie("laranet_session")!;

        async Task<string> HomeWith(string sessionCookie)
        {
            var probe = new Browser(client);
            probe.Cookies["laranet_session"] = sessionCookie;
            using var response = await probe.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.NotEqual(sessionCookie, probe.Cookie("laranet_session")); // a fresh session was issued
            return probe.LastBody!;
        }

        foreach (var position in new[] { 10, good.Length / 2, good.Length - 3 })
        {
            var flipped = good[..position] + (good[position] == 'A' ? 'B' : 'A') + good[(position + 1)..];
            Assert.DoesNotContain("data-user-id", await HomeWith(flipped));
        }
        Assert.DoesNotContain("data-user-id", await HomeWith(good[..^10]));
        Assert.DoesNotContain("data-user-id", await HomeWith(browser.Cookie("XSRF-TOKEN")!));

        // A forged payload: well-formed session JSON claiming author 2, unencrypted, base64, or encrypted with other keys.
        var forged = SessionSerializer.Serialize(new SessionState(Session.NewId(),
            new() { ["_token"] = "t", ["_auth_id"] = "2" }, [], [], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Assert.DoesNotContain("data-user-id", await HomeWith(Uri.EscapeDataString(forged)));
        Assert.DoesNotContain("data-user-id", await HomeWith(Convert.ToBase64String(Encoding.UTF8.GetBytes(forged))));
        Assert.DoesNotContain("data-user-id", await HomeWith(new CookieProtector(new EphemeralDataProtectionProvider()).Encrypt("laranet_session", forged)));

        // The untouched cookie still works.
        Assert.Contains("data-user-id=\"1\"", await HomeWith(good));
    }

    /// <summary>A gated page for the logout race: each request waits on the gate after its session was loaded.</summary>
    internal sealed class SlowGate
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim Entered { get; } = new(0);

        public void Map(IRouter router) => router.Web().Group(web =>
        {
            web.Get("/m9/slow", async (_, request) =>
            {
                Entered.Release();
                await Release.Task.ConfigureAwait(false);
                return Response.Html($"slow:{request.GetUser<AuthenticatedAuthor>()?.Id ?? 0}");
            });
            web.Get("/m9/me", static (_, request) =>
                ValueTask.FromResult(Response.Html($"me:{request.GetUser<AuthenticatedAuthor>()?.Id ?? 0}")));
        });
    }

    /// <summary>
    /// Review finding 1. A copy of the signed-in cookie (the thief) and the user's own second tab each have a request
    /// between session load and save when the user signs out. Neither may bring the session back.
    /// </summary>
    internal static async Task RunLogoutRaceAsync(BrowserHost host, SlowGate gate)
    {
        using var client = Browser.CreateClient(host.BaseAddress);
        var victim = new Browser(client);
        await LoginAsync(victim);
        await victim.GetAsync("/"); // the signed-in page carries the logout form's token
        var thief = new Browser(client);
        foreach (var (name, value) in victim.Cookies)
            thief.Cookies[name] = value;
        await thief.GetAsync("/m9/me");
        Assert.Equal("me:1", thief.LastBody);

        var thiefSlow = thief.GetAsync("/m9/slow");
        var victimTab = new Browser(client); // the user's second tab: same cookies, its own response handling
        foreach (var (name, value) in victim.Cookies)
            victimTab.Cookies[name] = value;
        var tabSlow = victimTab.GetAsync("/m9/slow");
        Assert.True(await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10)));

        using (var logout = await victim.PostFormAsync("/logout"))
            Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        await thief.GetAsync("/m9/me");
        Assert.Equal("me:0", thief.LastBody);

        gate.Release.SetResult();
        using var thiefDone = await thiefSlow;
        using var tabDone = await tabSlow;
        Assert.Equal("slow:1", thief.LastBody); // these requests began signed in, before the logout
        // The in-flight responses send no session or XSRF cookie, so they cannot overwrite what the logout set.
        Assert.False(thiefDone.Headers.Contains("Set-Cookie"));
        Assert.False(tabDone.Headers.Contains("Set-Cookie"));

        // And the stored session stays deleted: the copied cookie is anonymous, now and later.
        await thief.GetAsync("/m9/me");
        Assert.Equal("me:0", thief.LastBody);
        await victim.GetAsync("/m9/me");
        Assert.Equal("me:0", victim.LastBody);
    }

    [Fact]
    public async Task LogoutRace_AnInFlightRequestNeverRecreatesTheSession_InMemoryStore()
    {
        var gate = new SlowGate();
        await using var app = BuildSampleApp(services: s => s.AddSessionStore(_ => new InMemorySessionStore()), routes: gate.Map);
        Assert.IsType<InMemorySessionStore>(app.Services.GetRequiredService<ISessionStore>());
        await using var host = await BrowserHost.StartAsync(app);
        await RunLogoutRaceAsync(host, gate);
    }

    [Fact]
    public async Task NonAsciiAndEscapedPaths_AreStoredEncoded_AndRedirectBackSafely()
    {
        // Review finding 2: the decoded path was stored, so a link to /p/%C3%A9 made the sign-in redirect a 500,
        // forever with the cookie store. %3F turned into a query string.
        await using var app = BuildSampleApp(services: s => s.AddSingleton<SignupController>(), routes: r => r.Web().Group(web =>
        {
            web.Get("/m9/p/{x}", static (_, request) => ValueTask.FromResult(request.GetUser<AuthenticatedAuthor>() is null
                ? Response.Error("Authentication required.", 401)
                : Response.Html($"page:{Html.Encode(request.RouteValues.GetString("x"))}")));
            web.Post("/m9/signup", GeneratedDispatchers.SignupController_Store);
            // An old cookie can still hold a decoded URL: it must redirect, not fail.
            web.Get("/m9/plant", static (_, request) =>
            {
                request.Session().Put("url.intended", "/m9/p/é?q=ü");
                return ValueTask.FromResult(Redirect.Intended(request));
            });
        }));
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var guarded = await browser.GetAsync("/m9/p/%C3%A9%3Fx?q=%23"))
            Assert.Equal("/login", guarded.Headers.Location!.OriginalString);
        using (var login = await LoginAsync(browser))
        {
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/m9/p/%C3%A9%3Fx?q=%23", login.Headers.Location!.OriginalString);
        }
        using (var page = await browser.GetAsync("/m9/p/%C3%A9%3Fx?q=%23"))
            Assert.Equal("page:é?x", WebUtility.HtmlDecode(browser.LastBody));

        // Redirect.Back without a Referer goes to the stored previous page, still encoded.
        await browser.GetAsync("/login");
        await browser.GetAsync("/m9/p/%C3%A9");
        using (var back = await browser.PostFormAsync("/m9/signup", [new("name", ""), new("age", "5")]))
        {
            Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
            Assert.Equal("/m9/p/%C3%A9", back.Headers.Location!.OriginalString);
        }

        using (var planted = await browser.GetAsync("/m9/plant"))
        {
            Assert.Equal(HttpStatusCode.Redirect, planted.StatusCode);
            Assert.Equal("/m9/p/%C3%A9?q=%C3%BC", planted.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public async Task CookieStore_FailedFormWithALongField_RedirectsBackWithErrors_NotA500()
    {
        // Review finding 3: the old input overflowed the 2,800-byte cookie session, which threw: a 500 and lost input.
        await using var app = BuildSampleApp(services: s => s.AddSingleton<SignupController>(), routes: r => r.Web().Group(web =>
        {
            web.Get("/m9/form", static (_, request) => ValueTask.FromResult(Response.Html(
                "<form>" + Html.CsrfField(request) + "</form>" +
                $"error:{request.Error("age")}|age:{request.Old("age")}|bio:{request.Old("bio")?.Length ?? -1}")));
            web.Post("/m9/signup", GeneratedDispatchers.SignupController_Store);
        }));
        Assert.IsType<CookieSessionStore>(app.Services.GetRequiredService<ISessionStore>());
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/m9/form");
        using (var failed = await browser.PostFormAsync("/m9/signup", [new("name", "Ann"), new("age", "5"), new("bio", new string('b', 3000))]))
        {
            Assert.Equal(HttpStatusCode.Redirect, failed.StatusCode);
            Assert.Equal("/m9/form", failed.Headers.Location!.OriginalString);
        }
        await browser.GetAsync("/m9/form");
        Assert.Contains(Html.Encode("error:The age must be between 13 and 120.|age:5|bio:-1"), browser.LastBody);
    }

    [Theory]
    [InlineData("application/x-www-form-urlencodedx", 415)]
    [InlineData("multipart/form-datax; boundary=x", 415)]
    [InlineData("multipart/form-data", 400)] // a form, but no boundary: unreadable
    public async Task LookalikeFormContentTypes_Get4xx_NotA500(string contentType, int expected)
    {
        // Review finding 4: a prefix match took these for forms, and the form reader's exception became a 500.
        await using var app = BuildSampleApp(services: s => s.AddSingleton<SignupController>(), routes: r => r.Web().Group(web =>
        {
            web.Post("/m9/signup", GeneratedDispatchers.SignupController_Store);
            web.Put("/m9/spoofable", static (_, _) => ValueTask.FromResult(Response.Text("put")));
            web.Post("/m9/spoofable", static (_, _) => ValueTask.FromResult(Response.Text("post")));
        }));
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/login");

        // A web action that binds a form request, and a path where the kernel reads the form for _method.
        foreach (var path in new[] { "/m9/signup", "/m9/spoofable" })
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes("name=Ann&age=30"));
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            using var response = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = content },
                m => m.Headers.Add("X-CSRF-TOKEN", browser.Token!));
            var status = (int)response.StatusCode;
            Assert.True(status < 500, $"{path} with {contentType}: {status}");
            if (path == "/m9/signup")
                Assert.Equal(expected, status);
        }
        Assert.True(FormBinding.IsFormContentType("application/x-www-form-urlencoded; charset=utf-8"));
        Assert.True(FormBinding.IsFormContentType("MULTIPART/FORM-DATA; boundary=abc"));
        Assert.False(FormBinding.IsFormContentType("application/x-www-form-urlencoded-evil"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrustedProxy_ForwardedHttpsCounts_OnlyWhenTheProxyIsConfigured(bool trusted)
    {
        var port = TestPorts.Free();
        // Review finding 6: behind a TLS-terminating proxy the browser's https Referer never matched the http request.
        await using var app = BuildSampleApp(
            services: s =>
            {
                var options = new WebOptions();
                if (trusted)
                    options.TrustedProxies.Add(System.Net.IPNetwork.Parse("127.0.0.0/8"));
                s.Replace(ServiceDescriptor.Singleton(options));
            },
            routes: r => r.Web().Group(web => web.Post("/m9/back", static (_, request) => ValueTask.FromResult(Redirect.Back(request)))));
        await using var host = await BrowserHost.StartAsync(app, port);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        void Forwarded(HttpRequestMessage m)
        {
            m.Headers.Add("X-Forwarded-Proto", "http, https"); // the nearest proxy's value is the rightmost
            m.Headers.Add("X-Forwarded-Host", "app.example");
        }

        using (var page = await browser.GetAsync("/login", Forwarded))
        {
            var session = page.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("laranet_session=", StringComparison.Ordinal));
            Assert.Equal(trusted, session.Contains("secure", StringComparison.OrdinalIgnoreCase));
        }
        using var back = await browser.PostFormAsync("/m9/back", configure: m =>
        {
            Forwarded(m);
            m.Headers.Referrer = new Uri("https://app.example/posts/7/edit?tab=2");
        });
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        // Untrusted: the forwarded headers are ignored, so the https Referer for another host is not this site.
        Assert.Equal(trusted ? "/posts/7/edit?tab=2" : "/login", back.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task SessionFixation_APlantedCookieIsWorthlessAfterTheVictimSignsIn()
    {
        await using var app = BuildSampleApp();
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);

        // The attacker gets a valid anonymous session and plants its cookie in the victim's browser.
        var attacker = new Browser(client);
        await attacker.GetAsync("/login");
        var victim = new Browser(client);
        foreach (var (name, value) in attacker.Cookies)
            victim.Cookies[name] = value;
        await LoginAsync(victim);
        await victim.GetAsync("/");
        Assert.Contains("data-user-id=\"1\"", victim.LastBody);
        Assert.NotEqual(attacker.Cookie("laranet_session"), victim.Cookie("laranet_session"));

        // The attacker's copy is still anonymous: the login regenerated the session instead of upgrading it.
        await attacker.GetAsync("/");
        Assert.DoesNotContain("data-user-id", attacker.LastBody);
        var attackerSession = await ReadSessionAsync(app, attacker);
        var victimSession = await ReadSessionAsync(app, victim);
        Assert.NotEqual(attackerSession.Id, victimSession.Id);
        Assert.NotEqual(attackerSession.Data["_token"], victimSession.Data["_token"]);
    }

    [Fact]
    public async Task OpenRedirects_BackAndIntendedOnlyEverGoToLocalPaths()
    {
        await using var app = BuildSampleApp(routes: r => r.Web().Group(web =>
        {
            web.Post("/m9/back", static (_, request) => ValueTask.FromResult(Redirect.Back(request)));
            web.Get("/m9/members", static (services, request) => ValueTask.FromResult(
                request.GetUser<AuthenticatedAuthor>() is null ? RouteAuthorization.Unauthenticated(services, request) : Response.Html("members")));
        }));
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/uploads"); // the last page this session displayed

        async Task<string> BackWith(string? referer)
        {
            using var response = await browser.PostFormAsync("/m9/back", configure: m =>
            {
                if (referer is not null)
                    m.Headers.TryAddWithoutValidation("Referer", referer);
            });
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            var location = response.Headers.Location!.OriginalString;
            Assert.True(Redirect.IsLocalUrl(location), location);
            return location;
        }

        Assert.Equal("/login?x=1", await BackWith($"http://127.0.0.1:{host.Port}/login?x=1"));
        foreach (var hostile in new[]
        {
            "https://evil.example/phish",
            $"http://127.0.0.1:{host.Port}.evil.example/",
            $"http://127.0.0.1:{host.Port + 1}/login",
            $"https://127.0.0.1:{host.Port}/login",
            $"http://evil.example@127.0.0.1:{host.Port}//evil.example",
            "//evil.example/",
            "/\\evil.example",
            "javascript:alert(1)",
            "data:text/html,hi",
            "not a url"
        })
        {
            Assert.Equal("/uploads", await BackWith(hostile)); // falls back to the session's previous page
        }

        // A protected page remembers where the visitor was going, and login returns there.
        using (var guarded = await browser.GetAsync("/m9/members?tab=1"))
        {
            Assert.Equal(HttpStatusCode.Found, guarded.StatusCode);
            Assert.Equal("/login", guarded.Headers.Location!.OriginalString);
        }
        using (var login = await LoginAsync(browser))
            Assert.Equal("/m9/members?tab=1", login.Headers.Location!.OriginalString);

        // An XHR to a protected page gets the 401, not a redirect.
        var anonymous = new Browser(client);
        using (var xhr = await anonymous.GetAsync("/m9/members", m =>
               {
                   m.Headers.Accept.Clear();
                   m.Headers.Accept.ParseAdd("application/json");
               }))
            Assert.Equal(HttpStatusCode.Unauthorized, xhr.StatusCode);
    }

    [Theory]
    [InlineData(BrowserHostKind.RawKestrel)]
    [InlineData(BrowserHostKind.AspNetCore)]
    public async Task OversizedUploads_Get413_AndValidOnesStreamThrough(BrowserHostKind kind)
    {
        var port = TestPorts.Free();
        await using var app = BuildSampleApp(services: s => s.Replace(ServiceDescriptor.Singleton(new WebOptions
        {
            MaxFileBytes = 64 * 1024,
            MaxRequestBodyBytes = 256 * 1024,
            MaxFormValues = 20
        })));
        await using var host = await BrowserHost.StartAsync(app, port, kind);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/uploads");

        // Within the limits: streamed to the action, hashed, nothing kept.
        using (var content = Uploads.File(48 * 1024, browser.Token))
        {
            var bytes = await ((ByteArrayContent)content.Last()).ReadAsByteArrayAsync();
            using var ok = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/uploads") { Content = content });
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(bytes)), browser.LastBody);
            Assert.Contains("<dd class=\"file-size\">49152</dd>", browser.LastBody);
        }

        // The server refuses these without reading the whole body and may close the connection while the client is
        // still sending, so they go through RawHttp, which returns what the server answered instead of the client's
        // failed write (HttpClient made this test flaky on two CPUs).
        async Task Expect413(HttpContent content, bool chunked = false)
        {
            var response = await RawHttp.PostAsync(host.BaseAddress, "/uploads", browser, content, chunked);
            Assert.Equal((int)HttpStatusCode.RequestEntityTooLarge, response.Status);
            Assert.Contains("413 | Payload Too Large", response.Body);
            Assert.DoesNotContain("file-size", response.Body);                   // no upload page: the file was not accepted
        }

        await Expect413(Uploads.File(80 * 1024, browser.Token));                 // one file over the per-file limit
        await Expect413(Uploads.File(300 * 1024, browser.Token));                // body over the request limit
        await Expect413(Uploads.File(300 * 1024, browser.Token), chunked: true); // no Content-Length: enforced while streaming
        await Expect413(new FormUrlEncodedContent(Enumerable.Range(0, 50).Select(i => new KeyValuePair<string, string>($"f{i}", "x"))));
        await Expect413(new FormUrlEncodedContent([new("_token", browser.Token!), new("note", new string('x', 300 * 1024))]));

        // The session survives: a normal request still works afterwards.
        await browser.GetAsync("/uploads");
        using (var again = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/uploads") { Content = Uploads.File(1024, browser.Token) }))
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task HtmlErrorPages_ForBrowsers_JsonForApiAndJsonClients()
    {
        await using var app = BuildSampleApp(routes: r => r.Web().Group(web =>
            web.Get("/m9/boom", static (_, _) => throw new InvalidOperationException("secret detail"))
               .Get("/m9/forbidden", static (_, _) => ValueTask.FromResult(Response.Error("No <b>entry</b>.", 403)))));
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var boom = await browser.GetAsync("/m9/boom"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
            Assert.Contains("500 | Server Error", browser.LastBody);
            Assert.DoesNotContain("secret detail", browser.LastBody);
            Assert.True(boom.Headers.Contains("X-Correlation-Id"));
        }
        using (var forbidden = await browser.GetAsync("/m9/forbidden"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Contains("No &lt;b&gt;entry&lt;/b&gt;.", browser.LastBody);
            Assert.True(forbidden.Headers.Contains("Set-Cookie")); // the session cookie survives the error page
        }
        using (var missing = await browser.GetAsync("/no/such/page"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains("404 | Not Found", browser.LastBody);
        }

        // API routes and API clients keep their exact pre-M9 responses: no HTML, no cookies.
        using (var apiMissing = await client.GetAsync("/no/such/page"))
        {
            Assert.Equal("404 Not Found", await apiMissing.Content.ReadAsStringAsync());
            Assert.False(apiMissing.Headers.Contains("Set-Cookie"));
        }
        using (var health = await browser.GetAsync("/health"))
        {
            Assert.Equal("OK", browser.LastBody);
            Assert.False(health.Headers.Contains("Set-Cookie"));
        }
        using (var user = await browser.GetAsync("/api/v1/users/42"))
        {
            Assert.Equal("application/json; charset=utf-8", user.Content.Headers.ContentType!.ToString());
            Assert.False(user.Headers.Contains("Set-Cookie"));
        }
        using (var apiPost = await client.PostAsync("/api/v1/posts", new StringContent("""{"slug":"x","title":""}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal((HttpStatusCode)422, apiPost.StatusCode);
            Assert.StartsWith("""{"errors":""", await apiPost.Content.ReadAsStringAsync());
            Assert.False(apiPost.Headers.Contains("Set-Cookie"));
        }
        using (var jsonClient = await browser.GetAsync("/m9/forbidden", m => { m.Headers.Accept.Clear(); m.Headers.Accept.ParseAdd("application/json"); }))
            Assert.Equal("No <b>entry</b>.", JsonDocument.Parse(browser.LastBody!).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task MethodSpoofing_OnlyReachesWebRoutes()
    {
        var seen = new List<string>();
        await using var app = BuildSampleApp(routes: r =>
        {
            r.Web().Group(web => web.Put("/m9/thing", (_, request) =>
            {
                lock (seen) seen.Add($"web {request.Method} {request.RealMethod}");
                return ValueTask.FromResult(Response.Text("put"));
            }));
            r.Put("/m9/api/thing", (_, request) =>
            {
                lock (seen) seen.Add("api PUT");
                return ValueTask.FromResult(Response.Text("api put"));
            });
        });
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/login");

        using (var spoofed = await browser.PostFormAsync("/m9/thing", [new("_method", "put")]))
            Assert.Equal("put", await spoofed.Content.ReadAsStringAsync());
        Assert.Equal(["web PUT POST"], seen);

        using (var api = await browser.PostFormAsync("/m9/api/thing", [new("_method", "PUT")]))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, api.StatusCode); // never routed to the API's PUT
        foreach (var method in new[] { "GET", "POST", "OPTIONS", "TRACE", "put,put" })
        {
            using var other = await browser.PostFormAsync("/m9/thing", [new("_method", method)]);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, other.StatusCode);
        }
        using (var viaGet = await browser.GetAsync("/m9/thing?_method=PUT"))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, viaGet.StatusCode);
        Assert.Single(seen);
    }

    [Fact]
    public async Task SessionTimeouts_IdleAndAbsolute_AreEnforcedOnTheServer()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await using var app = BuildSampleApp(services: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            s.Replace(ServiceDescriptor.Singleton(new WebOptions { IdleTimeout = TimeSpan.FromMinutes(30), AbsoluteTimeout = TimeSpan.FromHours(2) }));
        });
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await LoginAsync(browser);

        async Task<bool> SignedIn()
        {
            await browser.GetAsync("/");
            return browser.LastBody!.Contains("data-user-id=\"1\"", StringComparison.Ordinal);
        }

        Assert.True(await SignedIn());
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.True(await SignedIn());                  // activity resets the idle clock
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.False(await SignedIn());                 // idle too long

        await LoginAsync(browser);
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(25));
            Assert.True(await SignedIn());              // 100 minutes, never idle
        }
        clock.Advance(TimeSpan.FromMinutes(25));
        Assert.False(await SignedIn());                 // 125 minutes: past the absolute limit despite activity

        // Replaying a cookie captured before the timeout does not revive it.
        await LoginAsync(browser);
        var captured = browser.Cookie("laranet_session")!;
        clock.Advance(TimeSpan.FromMinutes(31));
        browser.Cookies["laranet_session"] = captured;
        Assert.False(await SignedIn());
    }

    [Fact]
    public async Task StaticFiles_ServeETagsCacheHeadersAndPrecompressedVariants()
    {
        var root = Directory.CreateTempSubdirectory("laranet-public-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "build", "assets"));
            File.WriteAllText(Path.Combine(root, "site.css"), "body { color: red; }");
            File.WriteAllBytes(Path.Combine(root, "build", "assets", "app-1a2b3c.js"), Encoding.UTF8.GetBytes("console.log('plain')"));
            File.WriteAllBytes(Path.Combine(root, "build", "assets", "app-1a2b3c.js.br"), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(root, "build", "assets", "app-1a2b3c.js.gz"), [5, 6, 7]);

            await using var app = BuildSampleApp(services: s => s.AddStaticFiles(root));
            await using var host = await BrowserHost.StartAsync(app);
            using var client = Browser.CreateClient(host.BaseAddress);

            using var css = await client.GetAsync("/site.css");
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
            Assert.Equal("body { color: red; }", await css.Content.ReadAsStringAsync());
            Assert.True(css.Headers.CacheControl is { Public: true, MustRevalidate: true } cc && cc.MaxAge == TimeSpan.Zero);
            Assert.NotNull(css.Content.Headers.LastModified);
            Assert.False(css.Headers.Contains("Set-Cookie"));
            var etag = css.Headers.ETag!;

            using var revalidate = new HttpRequestMessage(HttpMethod.Get, "/site.css");
            revalidate.Headers.IfNoneMatch.Add(etag);
            using var notModified = await client.SendAsync(revalidate);
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
            Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());

            async Task<(HttpResponseMessage Response, byte[] Body)> Js(string? acceptEncoding)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "/build/assets/app-1a2b3c.js");
                if (acceptEncoding is not null)
                    request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);
                var response = await client.SendAsync(request);
                return (response, await response.Content.ReadAsByteArrayAsync());
            }

            var (br, brBody) = await Js("gzip, deflate, br");
            Assert.Equal(["br"], br.Content.Headers.ContentEncoding);
            Assert.Equal([1, 2, 3, 4], brBody);
            Assert.True(br.Headers.CacheControl is { Public: true } immutable && immutable.MaxAge == TimeSpan.FromDays(365) &&
                        immutable.Extensions.Any(static e => e.Name == "immutable"));
            Assert.Contains("Accept-Encoding", br.Headers.Vary);
            var (gz, gzBody) = await Js("gzip;q=1, br;q=0");
            Assert.Equal(["gzip"], gz.Content.Headers.ContentEncoding);
            Assert.Equal([5, 6, 7], gzBody);
            var (plain, plainBody) = await Js(null);
            Assert.Empty(plain.Content.Headers.ContentEncoding);
            Assert.Equal("console.log('plain')", Encoding.UTF8.GetString(plainBody));
            Assert.NotEqual(br.Headers.ETag!.Tag, plain.Headers.ETag!.Tag); // each representation has its own ETag

            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/site.css"));
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(20, head.Content.Headers.ContentLength);

            // A route always wins over a file of the same path; an unknown file is the plain 404.
            using var traversal = await client.GetAsync("/build/../../etc/passwd");
            Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ViteDevProxy_ForwardsViteRequestsToTheDevServer()
    {
        // A stand-in for `vite dev`: another LaraNet app.
        var secretReads = 0;
        await using var vite = Application.Configure()
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/@vite/client", static (_, _) => ValueTask.FromResult(Response.Utf8("export const hmr = true;"u8.ToArray(), "text/javascript")));
                router.Get("/resources/js/app.ts", static (_, request) => ValueTask.FromResult(Response.Utf8(
                    Encoding.UTF8.GetBytes("console.log('dev " + request.Query("t") + "')"), "text/javascript")));
                router.Get("/@fs/etc/passwd", (_, request) =>
                {
                    Interlocked.Increment(ref secretReads);
                    return ValueTask.FromResult(Response.Text("root:x:0:0"));
                });
                router.Get("/resources/{file}", static (_, request) => ValueTask.FromResult(Response.Text(
                    "raw:" + request.Raw!.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget)));
            }))
            .Build();
        await using var viteHost = await BrowserHost.StartAsync(vite);
        var publicDir = Directory.CreateTempSubdirectory("laranet-vite-").FullName;
        try
        {
            await using var app = BuildSampleApp(services: s => s.AddVite(new ViteOptions { PublicPath = publicDir, DevServerUrl = viteHost.BaseAddress.ToString() }));
            await using var host = await BrowserHost.StartAsync(app);
            using var client = Browser.CreateClient(host.BaseAddress);

            Assert.Equal("export const hmr = true;", await client.GetStringAsync("/@vite/client"));
            Assert.Equal("console.log('dev 7')", await client.GetStringAsync("/resources/js/app.ts?t=7"));
            using var notVite = await client.GetAsync("/etc/passwd");
            Assert.Equal(HttpStatusCode.NotFound, notVite.StatusCode);
            Assert.Contains("/@vite/client", app.Services.GetRequiredService<Vite>().Tags("resources/js/app.ts"));

            // Review finding 5: the decoded path was forwarded, so %3F became a query (Vite's ?raw bypass shape).
            using (var smuggled = await client.GetAsync("/@fs/etc/passwd%3Fraw%3F%3F"))
                Assert.Equal(HttpStatusCode.BadRequest, smuggled.StatusCode);
            using (var fragment = await client.GetAsync("/@fs/etc/passwd%23x"))
                Assert.Equal(HttpStatusCode.BadRequest, fragment.StatusCode);
            Assert.Equal(0, secretReads);
            // Other escapes reach Vite still encoded.
            Assert.Equal("raw:/resources/a%20b.ts", await client.GetStringAsync("/resources/a%20b.ts"));
            // Only requests addressed to a loopback host are proxied (Vite's allowedHosts cannot see the browser's Host).
            using var rebound = new HttpRequestMessage(HttpMethod.Get, "/@fs/etc/passwd");
            rebound.Headers.Host = "attacker.example";
            using (var response = await client.SendAsync(rebound))
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(0, secretReads);
            using (var local = await client.GetAsync("/@fs/etc/passwd"))
                Assert.Equal(HttpStatusCode.OK, local.StatusCode);
            Assert.Equal(1, secretReads);
        }
        finally
        {
            Directory.Delete(publicDir, recursive: true);
        }
    }

    [Fact]
    public async Task SessionIsolation_InterleavedUsersOverSharedKeepAliveConnections()
    {
        await using var app = BuildSampleApp(routes: r => r.Web().Group(web => web.Get("/m9/visit", static async (_, request) =>
        {
            var session = request.Session();
            var visits = int.Parse(session.Get("visits") ?? "0", System.Globalization.CultureInfo.InvariantCulture) + 1;
            session.Put("visits", visits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Task.Yield(); // suspend mid-request so other users' requests interleave on the same threads
            var user = request.GetUser<AuthenticatedAuthor>();
            if (visits % 7 == 0)
                request.SetItem("extra-1", 1); // spill items into overflow storage
            return Response.Html($"{user?.Id ?? 0}|{visits}|{session.Id}");
        })));
        await using var host = await BrowserHost.StartAsync(app);
        await RunIsolationAsync(host, maxConnections: 2, requestsPerUser: 25);
    }

    /// <summary>
    /// Four signed-in authors and two anonymous visitors share one client with two keep-alive connections. Each user
    /// sends its requests in order with its own cookies; users run concurrently, so requests from different users
    /// alternate on the same connections, pooled Request objects and reused HTTP contexts. Every response must
    /// belong to its sender: right user, own session ID, own visit count, own cookies.
    /// </summary>
    internal static async Task RunIsolationAsync(BrowserHost host, int maxConnections, int requestsPerUser)
    {
        using var client = Browser.CreateClient(host.BaseAddress, maxConnections);
        var users = new List<(Browser Browser, int UserId)>();
        foreach (var (email, id) in new[] { ("ada@laranet.dev", 1), ("grace@laranet.dev", 2), ("edsger@laranet.dev", 3), ("barbara@laranet.dev", 4) })
        {
            var browser = new Browser(client);
            using (var login = await LoginAsync(browser, email))
                Assert.Equal(HttpStatusCode.Found, login.StatusCode);
            users.Add((browser, id));
        }
        users.Add((new Browser(client), 0));
        users.Add((new Browser(client), 0));

        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.WhenAll(users.Select(async u =>
        {
            string? sessionId = null;
            for (var visit = 1; visit <= requestsPerUser; visit++)
            {
                using var response = await u.Browser.GetAsync("/m9/visit");
                var parts = u.Browser.LastBody!.Split('|');
                if (parts.Length != 3 || parts[0] != u.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture) || parts[1] != visit.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    failures.Add($"user {u.UserId} visit {visit}: {u.Browser.LastBody}");
                sessionId ??= parts.Length == 3 ? parts[2] : null;
                if (parts.Length == 3 && parts[2] != sessionId)
                    failures.Add($"user {u.UserId} visit {visit}: session changed to {parts[2]}");
            }
        }));
        Assert.Empty(failures);

        // Every session ID is distinct.
        var ids = new HashSet<string>();
        foreach (var (browser, _) in users)
        {
            await browser.GetAsync("/m9/visit");
            Assert.True(ids.Add(browser.LastBody!.Split('|')[2]));
        }
    }
}
