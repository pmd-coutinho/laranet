using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using LaraNet.Testing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Testing.Adoption;

/// <summary>The M9 signup controller again, with its own call counter, so these tests can run beside BrowserM9Tests.</summary>
public sealed class M19SignupController
{
    public static int Calls;

    [Post("/m19/signup")]
    public Response Store([FromBody] SignupForm form)
    {
        Interlocked.Increment(ref Calls);
        return Response.Text($"{form.Name}|{form.Age}|{form.Subscribe}|{form.Plan}");
    }
}

/// <summary>
/// M19 adoption: Blade page tests of <see cref="BrowserM9Tests"/> and <see cref="LocalizationRuntimeM14Tests"/>
/// rewritten with the testing helpers, in process, with the same assertions. Each test names the one it rewrites. Form
/// posts carry the token the page rendered, as the original's browser posts them (<see cref="RenderedTokenForms"/>).
/// The originals run on raw Kestrel and the ASP.NET Core adapter; these run once, in process, which
/// <see cref="InProcessParityM19Tests"/> shows answers byte for byte as Kestrel does.
/// </summary>
public sealed class BladeAdoptionM19Tests
{
    private const string Ada = "ada@laranet.dev";

    private static TestApplication Signup(Action<IServiceCollection>? services = null, Action<IRouter>? routes = null)
        => M19Apps.InMemory(
            services: s =>
            {
                s.AddSingleton<M19SignupController>();
                services?.Invoke(s);
            },
            routes: r =>
            {
                r.Web().Group(web => web.Post("/m19/signup", GeneratedDispatchers.M19SignupController_Store));
                routes?.Invoke(r);
            });

    /// <summary>BrowserM9Tests.LoginLogout_RegeneratesTheSessionAndToken_AndRestoresTheUserFromTheCookie</summary>
    [Fact]
    public async Task LoginLogout_RegeneratesTheSessionAndToken_AndRestoresTheUserFromTheCookie()
    {
        await using var app = M19Apps.InMemory();
        var pages = new RenderedTokenForms(app);
        var page = (await pages.GetAsync("/login")).AssertOk().AssertContentType("text/html; charset=utf-8");
        var session = Assert.Single(page.HeaderValues("Set-Cookie"), c => c.StartsWith("laranet_session=", StringComparison.Ordinal));
        Assert.Contains("httponly", session, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", session, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", session, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("httponly", Assert.Single(page.HeaderValues("Set-Cookie"), c => c.StartsWith("XSRF-TOKEN=", StringComparison.Ordinal)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", session, StringComparison.OrdinalIgnoreCase);
        var anonymousCookie = app.Cookies["laranet_session"];
        var anonymousToken = pages.Token!;

        // Wrong password: back to the form, with the error and the email but never the password.
        (await pages.PostFormAsync("/login", [new("email", Ada), new("password", "wrong")], [new("Referer", "http://localhost/login")])).AssertFound().AssertRedirect("/login");
        (await pages.GetAsync("/login")).AssertSee("These credentials do not match our records.").AssertSee($"value=\"{Ada}\"", escape: false).AssertDontSee("wrong");

        // Success: new session ID and token, then the intended page (none: the post list, or home in memory).
        (await pages.PostFormAsync("/login", [new("email", Ada), new("password", "password")])).AssertFound().AssertRedirect("/");
        Assert.NotEqual(anonymousCookie, app.Cookies["laranet_session"]);
        (await pages.GetAsync("/")).AssertSee("data-user-id=\"1\">Ada Lovelace", escape: false).AssertSee("Welcome back, Ada Lovelace.");
        Assert.NotEqual(anonymousToken, pages.Token);
        (await pages.GetAsync("/")).AssertDontSee("Welcome back"); // flash lasted one request

        // The pre-login token no longer works.
        var loggedInToken = pages.Token;
        (await app.PostAsync("/logout", [new("_token", anonymousToken)])).AssertStatus(419);

        (await pages.PostFormAsync("/logout")).AssertFound();
        (await pages.GetAsync("/")).AssertDontSee("data-user-id").AssertSee("You have been signed out.");
        await pages.GetAsync("/login");
        Assert.NotEqual(loggedInToken, pages.Token);
    }

    /// <summary>BrowserM9Tests.Csrf_RejectsEveryBypassAttempt_With419_BeforeTheActionRuns</summary>
    [Fact]
    public async Task Csrf_RejectsEveryBypassAttempt_With419_BeforeTheActionRuns()
    {
        await using var victim = Signup();
        await using var attacker = TestApplication.For(victim.Application);
        await using var stranger = TestApplication.For(victim.Application);
        // Tokens as the pages render them.
        var victimPages = new RenderedTokenForms(victim);
        var attackerPages = new RenderedTokenForms(attacker);
        await victimPages.GetAsync("/login");
        await attackerPages.GetAsync("/login");
        var victimToken = victimPages.Token!;
        var attackerToken = attackerPages.Token!;
        stranger.WithoutAutomaticCsrfToken();
        var protector = victim.Services.GetRequiredService<CookieProtector>();
        var fields = new KeyValuePair<string, string>[] { new("name", "Mallory"), new("age", "30") };
        var calls = M19SignupController.Calls;

        async Task Expect419(IEnumerable<KeyValuePair<string, string>> form, string? header = null, string? value = null, bool json = false, TestApplication? browser = null)
        {
            var headers = new List<KeyValuePair<string, string>>();
            if (header is not null)
                headers.Add(new(header, value!));
            if (json)
                headers.Add(new("Accept", "application/json"));
            var response = (await (browser ?? victim).PostAsync("/m19/signup", form, headers)).AssertStatus(419);
            if (json)
                response.AssertContent("""{"error":"CSRF token mismatch."}""");
            else
                response.AssertSee("419 | Page Expired");
        }

        await Expect419(fields);                                                       // no token at all
        await Expect419([.. fields, new("_token", "")]);                               // empty token
        await Expect419([.. fields, new("_token", victimToken + "x")]);                // altered token
        await Expect419([.. fields, new("_token", victimToken.ToUpperInvariant())]);   // case-folded token
        await Expect419([.. fields, new("_token", attackerToken)]);                    // the attacker's own valid token
        await Expect419([.. fields, new("_token", victimToken), new("_token", victimToken)]); // repeated field
        await Expect419(fields, "X-CSRF-TOKEN", attackerToken);
        await Expect419(fields, "X-XSRF-TOKEN", victimToken);                         // plain token where the encrypted cookie belongs
        await Expect419(fields, "X-XSRF-TOKEN", attacker.Cookies["XSRF-TOKEN"]);
        await Expect419(fields, "X-XSRF-TOKEN", victim.Cookies["laranet_session"]);   // another cookie's ciphertext
        await Expect419(fields, "X-XSRF-TOKEN", protector.Encrypt("laranet_session", victimToken));
        await Expect419(fields, "X-XSRF-TOKEN", new CookieProtector(new EphemeralDataProtectionProvider()).Encrypt("XSRF-TOKEN", victimToken));
        // A cross-site form arrives without the victim's cookies (SameSite=Lax), so it has no session to match.
        await Expect419([.. fields, new("_token", victimToken)], browser: stranger);
        // JSON clients get the JSON 419.
        await Expect419(fields, json: true);
        // Method spoofing does not skip the check.
        await Expect419([new("_method", "PUT"), new("email", Ada)]);
        // A _token inside a JSON body is not read: JSON clients must send a header.
        (await victim.PostJsonAsync("/m19/signup", new JsonObject { ["name"] = "Json", ["age"] = 40, ["_token"] = victimToken })).AssertStatus(419);
        Assert.Equal(calls, M19SignupController.Calls);

        // Each accepted form of the token.
        (await victimPages.PostFormAsync("/m19/signup", fields)).AssertContent("Mallory|30|False|Free");
        (await victim.PostAsync("/m19/signup", fields, [new("X-CSRF-TOKEN", victimPages.Token!)])).AssertOk();
        (await victim.PostAsync("/m19/signup", fields, [new("X-XSRF-TOKEN", victim.Cookies["XSRF-TOKEN"])])).AssertOk();
        (await victim.PostJsonAsync("/m19/signup", new JsonObject { ["name"] = "Json", ["age"] = 40 }, [new("X-XSRF-TOKEN", victim.Cookies["XSRF-TOKEN"])]))
            .AssertContent("Json|40|False|Free");
        Assert.Equal(calls + 4, M19SignupController.Calls);

        // GET is never checked.
        (await stranger.GetAsync("/login")).AssertOk();
    }

    /// <summary>BrowserM9Tests.FormBinding_UsesTheSameValidateRulesAsJson_AndTheQueryBindersTypeRules</summary>
    [Fact]
    public async Task FormBinding_UsesTheSameValidateRulesAsJson_AndTheQueryBindersTypeRules()
    {
        await using var app = Signup(routes: r => r.Post("/m19/api/signup", GeneratedDispatchers.M19SignupController_Store));
        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/login");
        // The original's API client has no cookies.
        await using var api = TestApplication.For(app.Application);
        async Task<string> ApiErrors(string json) => (await api.PostJsonAsync("/m19/api/signup", JsonNode.Parse(json))).AssertStatus(422).Content;
        async Task<TestResponse> FormErrors(params KeyValuePair<string, string>[] fields)
            => (await pages.PostFormAsync("/m19/signup", fields, [new("Accept", "application/json")])).AssertStatus(422);

        // Validate() decides, identically, for JSON and for the form.
        Assert.Equal(await ApiErrors("""{"name":"  ","age":5}"""), (await FormErrors(new("name", "  "), new("age", "5"))).Content);
        Assert.Equal(await ApiErrors("""{"name":"ThisNameIsFarTooLongToAccept","age":200}"""),
            (await FormErrors(new("name", "ThisNameIsFarTooLongToAccept"), new("age", "200"))).Content);

        // Form strings are parsed with the query binder's rules: bad values, repeated keys, missing required members.
        (await FormErrors(new("name", "Ann"), new("age", "abc"), new("subscribe", "yes"), new("plan", "gold")))
            .AssertJsonPath("errors.age.0", "The age field must be a whole number.")
            .AssertJsonPath("errors.subscribe.0", "The subscribe field must be true or false.")
            .AssertJsonPath("errors.plan.0", "The plan field must be one of: free, pro.");
        (await FormErrors(new("name", "Ann"), new("name", "Bob"), new("age", "20"))).AssertJsonPath("errors.name.0", "The name field may only be given once.");
        (await FormErrors(new KeyValuePair<string, string>("age", "20"))).AssertJsonPath("errors.name.0", "The name field is required.");

        (await pages.PostFormAsync("/m19/signup", [new("name", "Ann"), new("age", "20"), new("subscribe", "true"), new("plan", "PRO")])).AssertContent("Ann|20|True|Pro");

        // A browser (no JSON Accept) is redirected back with the errors and the old input instead.
        await pages.GetAsync("/uploads");
        var failed = (await pages.PostFormAsync("/m19/signup", [new("name", "Ann<script>"), new("age", "5"), new("password", "hunter2")], [new("Referer", "http://localhost/uploads")]))
            .AssertFound()
            .AssertRedirect("/uploads")
            .AssertSessionHasErrors(new Dictionary<string, string> { ["age"] = "The age must be between 13 and 120." });
        var old = JsonSerializer.Deserialize<Dictionary<string, string>>(failed.SessionValue("_old_input")!)!;
        Assert.Equal(new Dictionary<string, string> { ["name"] = "Ann<script>", ["age"] = "5" }, old); // no password, no _token
        Assert.DoesNotContain("hunter2", failed.SessionValue("_old_input"));

        // The API route still refuses form bodies: its contract is JSON only.
        (await api.PostAsync("/m19/api/signup", [new("name", "Ann"), new("age", "20")])).AssertUnsupportedMediaType();
    }

    /// <summary>BrowserM9Tests.SessionFixation_APlantedCookieIsWorthlessAfterTheVictimSignsIn</summary>
    [Fact]
    public async Task SessionFixation_APlantedCookieIsWorthlessAfterTheVictimSignsIn()
    {
        // The attacker gets a valid anonymous session and plants its cookie in the victim's browser.
        await using var attacker = M19Apps.InMemory();
        await attacker.GetAsync("/login");
        await using var victim = TestApplication.For(attacker.Application);
        foreach (var (name, value) in attacker.Cookies)
            victim.WithUnencryptedCookie(name, value);
        await new RenderedTokenForms(victim).LoginAsync();
        var victimHome = (await victim.GetAsync("/")).AssertSee("data-user-id=\"1\"", escape: false);
        Assert.NotEqual(attacker.Cookies["laranet_session"], victim.Cookies["laranet_session"]);

        // The attacker's copy is still anonymous: the login regenerated the session instead of upgrading it.
        var attackerHome = (await attacker.GetAsync("/")).AssertDontSee("data-user-id");
        Assert.NotEqual(attackerHome.Session!.Id, victimHome.Session!.Id);
        Assert.NotEqual(attackerHome.Session.Data["_token"], victimHome.Session.Data["_token"]);
    }

    /// <summary>BrowserM9Tests.OpenRedirects_BackAndIntendedOnlyEverGoToLocalPaths</summary>
    [Fact]
    public async Task OpenRedirects_BackAndIntendedOnlyEverGoToLocalPaths()
    {
        await using var app = M19Apps.InMemory(routes: r => r.Web().Group(web =>
        {
            web.Post("/m9/back", static (_, request) => ValueTask.FromResult(Redirect.Back(request)));
            web.Get("/m9/members", static (services, request) => ValueTask.FromResult(
                request.GetUser<AuthenticatedAuthor>() is null ? RouteAuthorization.Unauthenticated(services, request) : Response.Html("members")));
        }));
        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/uploads"); // the last page this session displayed

        async Task<string> BackWith(string referer)
        {
            var location = (await pages.PostFormAsync("/m9/back", headers: [new("Referer", referer)])).AssertFound().Location!;
            Assert.True(Redirect.IsLocalUrl(location), location);
            return location;
        }

        Assert.Equal("/login?x=1", await BackWith("http://localhost/login?x=1"));
        foreach (var hostile in new[]
        {
            "https://evil.example/phish", "http://localhost.evil.example/", "http://localhost:81/login", "https://localhost/login",
            "http://evil.example@localhost//evil.example", "//evil.example/", "/\\evil.example", "javascript:alert(1)", "data:text/html,hi", "not a url"
        })
        {
            Assert.Equal("/uploads", await BackWith(hostile)); // falls back to the session's previous page
        }

        // A protected page remembers where the visitor was going, and login returns there.
        (await pages.GetAsync("/m9/members?tab=1")).AssertFound().AssertRedirect("/login");
        (await pages.LoginAsync()).AssertRedirect("/m9/members?tab=1");

        // An XHR to a protected page gets the 401, not a redirect.
        await using var anonymous = TestApplication.For(app.Application);
        (await anonymous.GetJsonAsync("/m9/members")).AssertUnauthorized();
    }

    /// <summary>BrowserM9Tests.OversizedUploads_Get413_AndValidOnesStreamThrough</summary>
    [Fact]
    public async Task OversizedUploads_Get413_AndValidOnesStreamThrough()
    {
        await using var app = M19Apps.InMemory(services: s => s.Replace(ServiceDescriptor.Singleton(new WebOptions
        {
            MaxFileBytes = 64 * 1024,
            MaxRequestBodyBytes = 256 * 1024,
            MaxFormValues = 20
        })));
        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/uploads");

        // Within the limits: streamed to the action, hashed, nothing kept.
        var file = TestFile.Create("attachment", "upload.bin", 48);
        (await pages.PostMultipartAsync("/uploads", [file])).AssertOk()
            .AssertSee(Convert.ToHexStringLower(SHA256.HashData(file.Content)))
            .AssertSee("<dd class=\"file-size\">49152</dd>", escape: false);

        async Task Expect413(Task<TestResponse> request) => (await request).AssertStatus(413).AssertSee("413 | Payload Too Large");

        await Expect413(pages.PostMultipartAsync("/uploads", [TestFile.Create("attachment", "upload.bin", 80)]));  // one file over the per-file limit
        await Expect413(pages.PostMultipartAsync("/uploads", [TestFile.Create("attachment", "upload.bin", 300)])); // body over the request limit
        // (The original's third case, a chunked body with no Content-Length, is a property of the socket: in process every
        // body has its length. The original keeps it covered on Kestrel.)
        await Expect413(app.PostAsync("/uploads", Enumerable.Range(0, 50).Select(i => new KeyValuePair<string, string>($"f{i}", "x")))); // no token, as the original
        await Expect413(pages.PostFormAsync("/uploads", [new("note", new string('x', 300 * 1024))]));

        // The session survives: a normal request still works afterwards.
        await pages.GetAsync("/uploads");
        (await pages.PostMultipartAsync("/uploads", [TestFile.Create("attachment", "upload.bin", 1)])).AssertOk();
    }

    /// <summary>BrowserM9Tests.CookieStore_FailedFormWithALongField_RedirectsBackWithErrors_NotA500</summary>
    [Fact]
    public async Task CookieStore_FailedFormWithALongField_RedirectsBackWithErrors_NotA500()
    {
        // Review finding 3: the old input overflowed the 2,800-byte cookie session, which threw: a 500 and lost input.
        await using var app = Signup(routes: r => r.Web().Group(web => web.Get("/m9/form", static (_, request) => ValueTask.FromResult(Response.Html(
            "<form>" + Html.CsrfField(request) + "</form>" +
            $"error:{request.Error("age")}|age:{request.Old("age")}|bio:{request.Old("bio")?.Length ?? -1}")))));
        Assert.IsType<CookieSessionStore>(app.Services.GetRequiredService<ISessionStore>());

        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/m9/form");
        (await pages.PostFormAsync("/m19/signup", [new("name", "Ann"), new("age", "5"), new("bio", new string('b', 3000))])).AssertFound().AssertRedirect("/m9/form");
        (await pages.GetAsync("/m9/form")).AssertSee("error:The age must be between 13 and 120.|age:5|bio:-1");
    }

    /// <summary>BrowserM9Tests.LookalikeFormContentTypes_Get4xx_NotA500</summary>
    [Theory]
    [InlineData("application/x-www-form-urlencodedx", 415)]
    [InlineData("multipart/form-datax; boundary=x", 415)]
    [InlineData("multipart/form-data", 400)] // a form, but no boundary: unreadable
    public async Task LookalikeFormContentTypes_Get4xx_NotA500(string contentType, int expected)
    {
        // Review finding 4: a prefix match took these for forms, and the form reader's exception became a 500.
        await using var app = Signup(routes: r => r.Web().Group(web =>
        {
            web.Put("/m9/spoofable", static (_, _) => ValueTask.FromResult(Response.Text("put")));
            web.Post("/m9/spoofable", static (_, _) => ValueTask.FromResult(Response.Text("post")));
        }));
        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/login");

        // A web action that binds a form request, and a path where the kernel reads the form for _method.
        foreach (var path in new[] { "/m19/signup", "/m9/spoofable" })
        {
            var content = new ByteArrayContent("name=Ann&age=30"u8.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            var response = await app.CallAsync("POST", path, content, [new("X-CSRF-TOKEN", pages.Token!)]);
            Assert.True(response.StatusCode < 500, $"{path} with {contentType}: {response.StatusCode}");
            if (path == "/m19/signup")
                response.AssertStatus(expected);
        }
        Assert.True(FormBinding.IsFormContentType("application/x-www-form-urlencoded; charset=utf-8"));
        Assert.True(FormBinding.IsFormContentType("MULTIPART/FORM-DATA; boundary=abc"));
        Assert.False(FormBinding.IsFormContentType("application/x-www-form-urlencoded-evil"));
    }

    // ------------------------------------------------------------------ M14 pages

    /// <summary>LocalizationRuntimeM14Tests.PagesFollowAcceptLanguageAndEnglishStaysTheSame</summary>
    [Fact]
    public async Task PagesFollowAcceptLanguageAndEnglishStaysTheSame()
    {
        await using var english = M19Apps.InMemory();
        (await english.GetAsync("/login")).AssertSee(["<html lang=\"en\">", "<title>Sign in · LaraNet Publishing</title>", "<label>Password <input type=\"password\""], escape: false);

        await using var portuguese = TestApplication.For(english.Application);
        (await portuguese.WithHeader("Accept-Language", "pt-PT,pt;q=0.9,en;q=0.5").GetAsync("/login")).AssertSee(
            ["<html lang=\"pt\">", "<title>Entrar · LaraNet Publicações</title>", "<label>Palavra-passe <input type=\"password\"", "<option value=\"pt\" selected>Português</option>"],
            escape: false);
    }

    /// <summary>LocalizationRuntimeM14Tests.TheLanguageSwitchIsStoredInTheSessionAndValidationIsTranslated</summary>
    [Fact]
    public async Task TheLanguageSwitchIsStoredInTheSessionAndValidationIsTranslated()
    {
        await using var app = M19Apps.InMemory();
        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/login");
        var switched = (await pages.PostFormAsync("/locale", [new("locale", "pt")], [new("Referer", "http://localhost/login")])).AssertFound();
        (await pages.FollowAsync(switched)).AssertSee("<html lang=\"pt\">", escape: false).AssertSee("O idioma é agora português.");

        // Without Accept-Language, the session decides.
        (await pages.GetAsync("/")).AssertSee("<html lang=\"pt\">", escape: false);

        // The sign-in form's messages: Laravel's required line in Portuguese, with the attribute name translated.
        await pages.GetAsync("/login");
        (await pages.FollowAsync(await pages.PostFormAsync("/login", [new("email", ""), new("password", "")])))
            .AssertSee("O campo email é obrigatório.").AssertSee("O campo palavra-passe é obrigatório.");

        // Wrong credentials: auth.failed.
        await pages.GetAsync("/login");
        (await pages.FollowAsync(await pages.PostFormAsync("/login", [new("email", Ada), new("password", "nope")])))
            .AssertSee("Estas credenciais não correspondem aos nossos registos.");

        // A locale the app does not have is rejected with Laravel's "in" message, exactly.
        await pages.GetAsync("/login");
        (await pages.PostFormAsync("/locale", [new("locale", "xx")], [new("Accept", "application/json")]))
            .AssertUnprocessable().AssertJsonPath("errors.locale.0", "O locale selecionado é inválido.");
    }

    /// <summary>LocalizationRuntimeM14Tests.UploadPageFormatsNumbersAndDatesInTheLocale</summary>
    [Fact]
    public async Task UploadPageFormatsNumbersAndDatesInTheLocale()
    {
        await using var app = M19Apps.InMemory();
        app.TravelTo(new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.Zero));
        KeyValuePair<string, string>[] portuguese = [new("Accept-Language", "pt")];

        var pages = new RenderedTokenForms(app);
        await pages.GetAsync("/uploads", portuguese);
        (await pages.PostMultipartAsync("/uploads", [TestFile.Create("attachment", "upload.bin", 1536)], portuguese)).AssertOk().AssertSee(
            ["<dd class=\"file-size\">1572864</dd>", "<dd class=\"file-size-human\">1,5 MB (1.572.864 B)</dd>", ">terça-feira, 15 dezembro 2026, 10:30</time>"], escape: false);

        await pages.GetAsync("/uploads");
        (await pages.PostMultipartAsync("/uploads", [TestFile.Create("attachment", "upload.bin", 1536)])).AssertSee(
            ["<dd class=\"file-size-human\">1.5 MB (1,572,864 B)</dd>", ">Tuesday, 15 December 2026, 10:30</time>"], escape: false);
    }
}
