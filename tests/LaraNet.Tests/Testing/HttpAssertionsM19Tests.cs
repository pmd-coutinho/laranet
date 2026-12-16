extern alias Sample;

using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Testing;
using LaraNet.Testing.Json;
using Xunit;
using AuthMiddleware = Sample::Publishing.App.App.Http.Middleware.AuthMiddleware;
using RequestTimingMiddleware = Sample::Publishing.App.App.Http.Middleware.RequestTimingMiddleware;
using UploadedFilePage = Sample::Publishing.App.App.Http.Views.UploadedFilePage;

namespace LaraNet.Tests.Testing;

/// <summary>
/// M19: the fluent assertions on <see cref="TestResponse"/>, each passing on the right response and failing, with one
/// <see cref="AssertionFailedException"/>, on the wrong one. The routes are the sample's, plus a few under /m19.
/// </summary>
public sealed class HttpAssertionsM19Tests
{
    private static readonly JsonNode Catalog = JsonNode.Parse("""
        {
          "data": [
            { "id": 1, "title": "A & B", "tags": ["x", "y"], "author": { "name": "Ada" }, "score": 1.5 },
            { "id": 2, "title": "C", "tags": [], "author": null, "score": 2 }
          ],
          "meta": { "total": 2, "page": 1 }
        }
        """)!;

    private static TestApplication App() => M19Apps.InMemory(services: s => s.AddVite(new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:5173" }), routes: router =>
    {
        router.Get("/m19/catalog", static (_, _) => ValueTask.FromResult(Response.Json(Catalog)));
        router.Get("/m19/list", static (_, _) => ValueTask.FromResult(Response.Json(JsonNode.Parse("[1, 2, 3]"))));
        router.Get("/m19/time", static (services, _) => ValueTask.FromResult(Response.Text(((TimeProvider)services.GetService(typeof(TimeProvider))!).GetUtcNow().ToString("O"))));
        router.Get("/m19/hop/{n:int}", static (_, request) =>
        {
            var n = request.RouteInt("n");
            return ValueTask.FromResult(n == 0 ? Response.Text("landed") : Response.Redirect($"/m19/hop/{n - 1}"));
        });
        router.Post("/m19/temporary", static (_, _) => ValueTask.FromResult(Response.Redirect("/m19/echo", 307)));
        router.Post("/m19/echo", static async (_, request) => Response.Text(await new StreamReader(request.Raw!.Body).ReadToEndAsync()));
        router.Get("/m19/headers", static (_, request) => ValueTask.FromResult(Response.Text(request.Header("X-Custom") ?? "none")
            .WithHeader("X-Echo-Authorization", request.Header("Authorization") ?? "none")
            .WithHeader("Cache-Control", "no-store")));
    });

    private static void Fails(Action assertion, string? messagePart = null)
    {
        var failure = Assert.Throws<AssertionFailedException>(assertion);
        if (messagePart is not null)
            Assert.Contains(messagePart, failure.Message);
    }

    // ------------------------------------------------------------------ status and headers

    [Fact]
    public async Task StatusAssertions_PassAndFail()
    {
        await using var app = App();
        var ok = await app.GetAsync("/health");
        ok.AssertOk().AssertSuccessful().AssertStatus(200);
        Fails(() => ok.AssertNotFound(), "Expected response status code [404] but received 200");
        Fails(() => ok.AssertServerError());

        var missing = await app.GetJsonAsync("/api/v1/posts/no-such");
        missing.AssertNotFound().AssertClientError();
        Fails(() => missing.AssertOk(), "404");
    }

    [Fact]
    public async Task HeaderAssertions_AndRequestHeaders()
    {
        await using var app = App();
        var response = await app.WithHeader("X-Custom", "hi").WithToken("abc").GetAsync("/m19/headers");
        response.AssertOk().AssertContent("hi")
            .AssertHeader("X-Echo-Authorization", "Bearer abc")
            .AssertHeader("Cache-Control")
            .AssertHeaderMissing("X-Not-There")
            .AssertContentType("text/plain; charset=utf-8");
        Fails(() => response.AssertHeader("Cache-Control", "public"), "Cache-Control");
        Fails(() => response.AssertHeaderMissing("Cache-Control"));

        (await app.WithoutToken().WithoutHeader("X-Custom").WithBasicAuth("ada", "secret").GetAsync("/m19/headers"))
            .AssertContent("none").AssertHeader("X-Echo-Authorization", "Basic YWRhOnNlY3JldA==");
    }

    // ------------------------------------------------------------------ JSON

    [Fact]
    public async Task JsonAssertions_PassAndFail()
    {
        await using var app = App();
        var response = await app.GetJsonAsync("/m19/catalog");
        response.AssertOk()
            .AssertJson("""{ "meta": { "total": 2 } }""")
            .AssertJson("""{ "data": [ { "id": 1 } ] }""")
            .AssertJsonPath("meta.total", 2)
            .AssertJsonPath("data.0.author.name", "Ada")
            .AssertJsonPath("data.1.author", (JsonNode?)null)
            .AssertJsonPath("data.0.score", node => (double)node! > 1)
            .AssertJsonCount(2, "data")
            .AssertJsonCount(0, "data.1.tags")
            .AssertJsonFragment(new JsonObject { ["name"] = "Ada" })
            .AssertJsonMissing(new JsonObject { ["name"] = "Grace" })
            .AssertJsonMissingPath("meta.next")
            .AssertJsonStructure("""["meta", { "data": { "*": ["id", "title", "tags", "author"] } }]""")
            .AssertJsonIsObject()
            .AssertJsonIsArray("data");

        // Key order does not matter for assertExactJson; values and the set of keys do.
        response.AssertExactJson(Catalog.ToJsonString());
        Fails(() => response.AssertExactJson("""{ "meta": { "total": 2, "page": 1 } }"""));
        Fails(() => response.AssertJson("""{ "meta": { "total": 3 } }"""), "meta");
        Fails(() => response.AssertJsonPath("meta.total", 3), "meta.total");
        Fails(() => response.AssertJsonPath("meta.total", "2")); // strict: a string is not the number
        Fails(() => response.AssertJsonCount(3, "data"));
        Fails(() => response.AssertJsonFragment(new JsonObject { ["name"] = "Grace" }));
        Fails(() => response.AssertJsonMissing(new JsonObject { ["total"] = 2 }));
        Fails(() => response.AssertJsonMissingPath("meta.page"));
        Fails(() => response.AssertJsonStructure("""{ "data": { "*": ["id", "slug"] } }"""), "slug");
        Fails(() => response.AssertJsonIsArray());

        // Laravel's loose assertJson: 2 and "2" are equal, as PHP's == says.
        response.AssertJson("""{ "meta": { "total": "2" } }""");
        Fails(() => response.AssertJson("""{ "meta": { "total": "2" } }""", strict: true));

        var list = await app.GetJsonAsync("/m19/list");
        list.AssertJsonCount(3).AssertJsonIsArray().AssertExactJson("[1, 2, 3]");
    }

    [Fact]
    public async Task FluentJson_LikeLaravelsAssertableJson()
    {
        await using var app = App();
        var response = await app.GetJsonAsync("/m19/catalog");
        response.AssertJson(json => json
            .Has("meta", meta => meta.Where("total", 2).Where("page", 1))
            .Has("data", 2, first => first
                .Where("id", 1)
                .Where("title", "A & B")
                .WhereType("score", "double")
                .WhereContains("tags", "y")
                .Has("tags", 2)
                .Has("author.name")
                .Missing("slug")
                .Etc()));

        response.AssertJson(json => json
            .Has("data", data => data.Each(item => item.WhereAllType(new Dictionary<string, string> { ["id"] = "integer", ["author"] = "array|null" }).Etc()))
            .Etc());

        // Every property must be checked unless Etc() says otherwise (Laravel's interacted check).
        Fails(() => response.AssertJson(json => json.Has("meta")), "data");
        Fails(() => response.AssertJson(json => json.Where("meta.total", 3).Etc()), "meta.total");
        Fails(() => response.AssertJson(json => json.Has("data", 3).Etc()), "data");
        Fails(() => response.AssertJson(json => json.Missing("meta").Etc()), "meta");
        Fails(() => response.AssertJson(json => json.WhereType("meta", "string").Etc()));

        // The same API outside a response, on any JSON.
        AssertableJson.From("""{ "a": [1, 2] }""").Has("a", 2).Interacted();
    }

    [Fact]
    public async Task ValidationErrors_FromTheJsonApi()
    {
        await using var app = App();
        var response = await app.PostJsonAsync("/api/v1/posts", new JsonObject { ["slug"] = "", ["title"] = "T", ["body"] = "B" });
        response.AssertUnprocessable()
            .AssertJsonValidationErrors("slug")
            .AssertJsonValidationErrorFor("slug")
            .AssertJsonMissingValidationErrors("title", "body")
            .AssertInvalid("slug")
            .AssertValid("title");
        Fails(() => response.AssertJsonValidationErrors("title"), "title");
        Fails(() => response.AssertValid("slug"));
        Fails(() => response.AssertJsonValidationErrors(new Dictionary<string, string> { ["slug"] = "must be a unicorn" }), "unicorn");
        var message = response.Json("errors.slug.0")!.GetValue<string>();
        response.AssertJsonValidationErrors(new Dictionary<string, string> { ["slug"] = message });
    }

    // ------------------------------------------------------------------ HTML and views

    [Fact]
    public async Task SeeAssertions_EscapeLikeBlade()
    {
        await using var app = App();
        var response = await app.GetAsync("/login");
        response.AssertSee("Sign in")
            .AssertSee(["Email", "Password"])
            .AssertSeeInOrder(["Email", "Password", "</form>"], escape: false)
            .AssertDontSee("Welcome back")
            .AssertSeeText("Sign in")
            .AssertDontSeeText("<form")
            .AssertSeeTextInOrder(["Email", "Password"])
            .AssertSee("<input type=\"email\"", escape: false);
        // Escaped by default: "<form" is looked for as "&lt;form", which the page does not contain.
        Fails(() => response.AssertSee("<form"));
        Fails(() => response.AssertSeeInOrder(["Password", "Email"]), "Password");
        Fails(() => response.AssertDontSee("Sign in"));
    }

    [Fact]
    public async Task ViewAssertions_OnTheBladeViewAndItsModel()
    {
        await using var app = App();
        var response = await app.PostMultipartAsync("/uploads", [new("note", "Q4 <report>")], [TestFile.FromText("attachment", "a.txt", "hello")]);
        response.AssertOk()
            .AssertViewIs("pages.uploads.show")
            .AssertViewHas<UploadedFilePage>(page => page.Name == "a.txt" && page.Size == 5)
            .AssertViewHas("Name", "a.txt")
            .AssertViewHas("Note", "Q4 <report>")
            .AssertViewHas("Size")
            .AssertViewMissing("Password")
            .AssertSee("Q4 <report>"); // escaped as the view escaped it
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", response.ViewModel<UploadedFilePage>().Sha256);
        Fails(() => response.AssertViewIs("pages.home"), "pages.uploads.show");
        Fails(() => response.AssertViewHas("Name", "b.txt"));
        Fails(() => response.AssertViewMissing("Name"));

        // An empty upload: the action redirects back with an error for the field.
        (await app.PostMultipartAsync("/uploads", [new("note", "n")], [], [new("Referer", "http://localhost/uploads")]))
            .AssertRedirect("/uploads")
            .AssertSessionHasErrors("attachment")
            .AssertSessionHasInput("note", "n");
    }

    // ------------------------------------------------------------------ Inertia

    [Fact]
    public async Task AssertInertia_OnTheFirstVisitAndOnAnInertiaVisit()
    {
        await using var app = App();
        (await app.GetAsync("/inertia")).AssertOk().AssertInertia(page => page
            .Component("Home")
            .Url("/inertia")
            .Has("framework")
            .Where("framework", "LaraNet")
            .Where("hasPosts", false)
            .Has("errors")
            .Etc());

        var visit = await app.WithHeaders([new("X-Inertia", "true"), new("X-Requested-With", "XMLHttpRequest")]).GetAsync("/inertia");
        visit.AssertOk().AssertHeader("X-Inertia", "true").AssertInertia(page => page.Component("Home").Where("framework", "LaraNet").Etc());
        Assert.Equal("LaraNet", (string?)visit.InertiaProps("framework"));
        Fails(() => visit.AssertInertia(page => page.Component("Posts/Index")), "Home");
        Fails(() => visit.AssertInertia(page => page.Where("framework", "Laravel").Etc()), "framework");
    }

    // ------------------------------------------------------------------ middleware, redirects, time

    [Fact]
    public async Task WithoutMiddleware_SkipsTheNamedMiddleware_OrAll()
    {
        await using var app = App();
        var body = new JsonObject { ["name"] = "Linus", ["email"] = "linus@laranet.dev" };
        (await app.PostJsonAsync("/api/v1/users", body)).AssertCreated().AssertHeader("X-Auth-Checked", "true").AssertHeader("X-Response-Time-Us");

        (await app.WithoutMiddleware<AuthMiddleware>().PostJsonAsync("/api/v1/users", body))
            .AssertCreated().AssertHeaderMissing("X-Auth-Checked").AssertHeader("X-Response-Time-Us");

        (await app.WithoutMiddleware(typeof(RequestTimingMiddleware)).PostJsonAsync("/api/v1/users", body))
            .AssertCreated().AssertHeaderMissing("X-Auth-Checked").AssertHeaderMissing("X-Response-Time-Us");

        (await app.WithMiddleware().PostJsonAsync("/api/v1/users", body)).AssertHeader("X-Auth-Checked", "true");

        // The CSRF check: skipped, a POST with no token at all signs in.
        (await app.WithoutAutomaticCsrfToken().PostAsync("/login", [new("email", M19Apps.Ada.Email), new("password", "password")])).AssertStatus(419);
        (await app.WithoutMiddleware<VerifyCsrfToken>().PostAsync("/login", [new("email", M19Apps.Ada.Email), new("password", "password")]))
            .AssertRedirect("/").AssertSessionHas("login_web_" + LaraNet.Core.Auth.SessionGuard.ClassHash, "1");

        // Everything skipped: not even the session runs, and the page renders without a token.
        Assert.Throws<ArgumentException>(() => app.WithoutMiddleware(typeof(string)));
        (await app.WithoutMiddleware().GetAsync("/health")).AssertOk();
    }

    [Fact]
    public async Task FollowingRedirects_FollowsUpToTenHops_AndRepeatsTheBodyOn307()
    {
        await using var app = App();
        (await app.GetAsync("/m19/hop/3")).AssertRedirect("/m19/hop/2");
        (await app.FollowingRedirects().GetAsync("/m19/hop/3")).AssertOk().AssertContent("landed");
        // One-shot, as Laravel resets followRedirects after the request.
        (await app.GetAsync("/m19/hop/1")).AssertFound();
        (await app.FollowingRedirects().PostJsonAsync("/m19/temporary", new JsonObject { ["a"] = 1 })).AssertOk().AssertContent("""{"a":1}""");
    }

    [Fact]
    public async Task TimeTravel_ChangesTheApplicationsClock()
    {
        await using var app = App();
        var moment = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        (await app.TravelTo(moment).GetAsync("/m19/time")).AssertContent("2030-01-02T03:04:05.0000000+00:00");
        app.Travel(5).Days();
        (await app.GetAsync("/m19/time")).AssertContent("2030-01-07T03:04:05.0000000+00:00");
        app.Travel(TimeSpan.FromHours(-3));
        (await app.GetAsync("/m19/time")).AssertContent("2030-01-07T00:04:05.0000000+00:00");
        await app.TravelTo(moment.AddYears(1), async () =>
            (await app.GetAsync("/m19/time")).AssertContent("2031-01-02T03:04:05.0000000+00:00"));
        (await app.GetAsync("/m19/time")).AssertContent("2030-01-07T00:04:05.0000000+00:00");

        app.TravelBack();
        var now = DateTimeOffset.Parse((await app.GetAsync("/m19/time")).Content, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(Math.Abs((now - DateTimeOffset.UtcNow).TotalSeconds) < 60);

        var frozen = app.FreezeSecond();
        Assert.Equal(0, frozen.Millisecond);
        (await app.GetAsync("/m19/time")).AssertContent(frozen.ToString("O"));
    }

    [Fact]
    public async Task SessionExpiry_FollowsTheTestClock()
    {
        await using var app = App();
        (await app.PostAsync("/login", [new("email", M19Apps.Ada.Email), new("password", "password")])).AssertRedirect("/");
        (await app.GetAsync("/")).AssertSee("Ada Lovelace");
        // The session cookie lives two hours: travel past it and the browser no longer sends it.
        app.Travel(3).Hours();
        (await app.GetAsync("/")).AssertOk().AssertDontSee("Ada Lovelace");
    }

    [Fact]
    public async Task ActingAs_OutlivesTheSession_AsLaravelsGuardUserDoes()
    {
        await using var app = App();
        (await app.ActingAs(M19Apps.Ada).GetAsync("/")).AssertSee("Ada Lovelace");
        app.Travel(3).Hours();
        // Laravel's actingAs sets the guard's user, which no session expiry clears; only a logout does.
        (await app.GetAsync("/")).AssertSee("Ada Lovelace");
        (await app.GetAsync("/")).AssertSee("Ada Lovelace");
        Assert.NotNull(app.ActingAsUser);
        (await app.PostAsync("/logout")).AssertRedirect("/");
        Assert.Null(app.ActingAsUser);
        (await app.GetAsync("/")).AssertDontSee("Ada Lovelace");
    }

    [Fact]
    public async Task WithSession_AndCookies()
    {
        await using var app = App();
        (await app.WithSession([new("locale", "pt")]).GetAsync("/login")).AssertOk().AssertSee("Entrar").AssertSessionHas("locale", "pt");
        var response = await app.WithCookie("theme", "dark").GetAsync("/login");
        response.AssertCookie("laranet_session").AssertCookieNotExpired("laranet_session").AssertCookieMissing("theme");
        Fails(() => response.AssertCookie("theme"));
        Assert.Equal(response.Session!.Data["_token"], response.GetCookie("XSRF-TOKEN"));

        (await app.PostAsync("/logout")).AssertRedirect("/").AssertSessionHas("status");
    }
}
