extern alias Sample;

using System.Reflection;
using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Testing;
using LaraNet.Testing.Database;
using LaraNet.Testing.Inertia;
using LaraNet.Testing.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AppInertiaMiddleware = Sample::Publishing.App.App.Http.InertiaPages.AppInertiaMiddleware;

namespace LaraNet.Tests.Testing;

/// <summary>The model of <c>Views/m19/probe.blade.html</c>.</summary>
public sealed record ProbeViewModel(string Name, string? Bio);

/// <summary>
/// M19 review: a probe for every assertion that must fail, and the failure message it must give, so that no assertion
/// can become lenient without a test noticing. Each probe sets up a response on which the assertion is wrong and
/// checks that it throws <see cref="AssertionFailedException"/> with the message (Laravel's wording where Laravel has
/// one). <see cref="EveryAssertion_HasAFailingProbe"/> fails when a public assertion method has no probe. The
/// reviewer's reproductions (F1–F12, I2, S1, V2, R1) are among them. Database assertions are probed in
/// <see cref="DatabaseM19Tests"/>, which has the PostgreSQL fixture.
/// </summary>
public sealed class AssertionProbesM19Tests
{
    private const string Doc = """
        {"id":1,"name":"Ada","password":"secret","items":["a","b"],"data":[1,2],"nested":{"a":1,"b":{"c":true}},"score":1.0,"empty":{},"nil":null}
        """;

    internal static TestApplication App() => M19Apps.InMemory(
        services: s => s.AddVite(new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:5173" }),
        routes: router =>
        {
            router.Get("/probe/json", static (_, _) => ValueTask.FromResult(Response.Json(JsonNode.Parse(Doc))));
            router.Get("/probe/list", static (_, _) => ValueTask.FromResult(Response.Json(JsonNode.Parse("""[{"id":1,"name":"a"},{"id":2,"name":"b"}]"""))));
            router.Get("/probe/invalid", static (_, _) => ValueTask.FromResult(Response.Json(JsonNode.Parse(
                """{"message":"The given data was invalid.","errors":{"email":["The email field is required."],"name":["The name must be a string."]}}"""), 422)));
            router.Get("/probe/text", static (_, _) => ValueTask.FromResult(Response.Text("not json")));
            router.Get("/probe/html", static (_, _) => ValueTask.FromResult(Response.Html("<p>Tom &amp; Jerry</p><p>first</p><p>second</p>")));
            router.Get("/probe/status/{code:int}", static (_, request) => ValueTask.FromResult(Response.Text("status body", request.RouteInt("code"))));
            router.Get("/probe/redirect", static (_, _) => ValueTask.FromResult(Response.Redirect("/probe/target?x=1")));
            router.Get("/probe/loop", static (_, _) => ValueTask.FromResult(Response.Redirect("/probe/loop")));
            router.Get("/probe/bad-header", static (_, _) => ValueTask.FromResult(Response.Text("body").WithHeader("X-Name", "Café")));
            router.Get("/probe/headers", static (_, _) => ValueTask.FromResult(Response.Text("body").WithHeader("X-A", "1")));
            router.Get("/probe/cookies", static (services, _) =>
            {
                var protector = (CookieProtector)services.GetService(typeof(CookieProtector))!;
                var now = ((TimeProvider)services.GetService(typeof(TimeProvider))!).GetUtcNow();
                return ValueTask.FromResult(Response.Text("cookies")
                    .WithCookie("plain=v; path=/")
                    .WithCookie($"enc={protector.Encrypt("enc", "secret")}; path=/")
                    .WithCookie("gone=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/")
                    .WithCookie($"later=v; expires={now.AddDays(1):R}; path=/")
                    .WithCookie("fixed=v; expires=Sat, 01 Jan 2028 00:00:00 GMT; path=/"));
            });
            router.Web().Group(web =>
            {
                web.Get("/probe/session", static (_, request) =>
                {
                    request.Session().Put("k", "v");
                    return ValueTask.FromResult(Response.Text("saved"));
                });
                web.Get("/probe/view", static (_, request) => ValueTask.FromResult(Views_M19_Probe.Render(request, new ProbeViewModel("Grace <Hopper>", null))));
            });
            router.Web().Middleware<AppInertiaMiddleware>().Group(inertia =>
            {
                inertia.Get("/probe/inertia", static (_, request) => Inertia.Render(request, "Probe", new InertiaProps().Add("title", "T").Add("count", 2)));
                inertia.Get("/probe/inertia-404", static (_, request) => Inertia.Render(request, "Probe", new InertiaProps().Add("title", "T"), statusCode: 404));
                inertia.Get("/probe/inertia-throws", static async (_, request) =>
                {
                    await Inertia.Render(request, "Probe", new InertiaProps().Add("title", "T"));
                    throw new InvalidOperationException("crashed after Inertia.Render");
                });
            });
        });

    private sealed record Probe(string Name, string[] Covers, string Message, Func<TestApplication, Task> Run);

    private static Probe P(string name, string covers, string message, Func<TestApplication, Task> run) => new(name, covers.Split(' '), message, run);

    private static Task<TestResponse> Get(TestApplication app, string uri) => app.GetAsync(uri);

    private static Task<TestResponse> FailedLogin(TestApplication app) => app.PostAsync("/login", [new("email", "nobody@laranet.dev"), new("password", "wrong")]);

    private static readonly (string Method, int Status)[] StatusHelpers =
    [
        ("AssertOk", 200), ("AssertCreated", 201), ("AssertAccepted", 202), ("AssertMovedPermanently", 301), ("AssertFound", 302),
        ("AssertNotModified", 304), ("AssertTemporaryRedirect", 307), ("AssertPermanentRedirect", 308), ("AssertBadRequest", 400),
        ("AssertUnauthorized", 401), ("AssertPaymentRequired", 402), ("AssertForbidden", 403), ("AssertNotFound", 404),
        ("AssertMethodNotAllowed", 405), ("AssertNotAcceptable", 406), ("AssertRequestTimeout", 408), ("AssertConflict", 409),
        ("AssertGone", 410), ("AssertUnsupportedMediaType", 415), ("AssertUnprocessable", 422), ("AssertTooManyRequests", 429),
        ("AssertInternalServerError", 500), ("AssertServiceUnavailable", 503),
    ];

    private static IEnumerable<Probe> All()
    {
        // ---- status: every helper on a 418, which none of them expects.
        foreach (var (method, status) in StatusHelpers)
        {
            yield return P($"{method} on 418", method, $"Expected response status code [{status}] but received 418.", async app =>
                Call(await Get(app, "/probe/status/418"), method));
        }
        yield return P("AssertStatus", "AssertStatus", "Expected response status code [201] but received 200.", async app => (await Get(app, "/probe/headers")).AssertStatus(201));
        yield return P("AssertStatus shows a 5xx body", "AssertStatus", "status body", async app => (await Get(app, "/probe/status/503")).AssertStatus(200));
        yield return P("AssertStatus shows an escaped exception", "AssertStatus", "The application threw, and Kestrel answered with an empty 500:\n\nSystem.InvalidOperationException: Invalid non-ASCII or control character in header: 0x00E9", async app =>
        {
            var response = await Get(app, "/probe/bad-header");
            Assert.IsType<InvalidOperationException>(response.Exception);
            response.AssertOk();
        });
        yield return P("AssertStatus shows validation errors", "AssertStatus", "The email field is required.", async app => (await Get(app, "/probe/invalid")).AssertOk());
        yield return P("AssertSuccessful on 302", "AssertSuccessful", "Expected response status code [>=200, <300] but received 302.", async app => (await Get(app, "/probe/redirect")).AssertSuccessful());
        yield return P("AssertClientError on 200", "AssertClientError", "Expected response status code [>=400, <500] but received 200.", async app => (await Get(app, "/probe/headers")).AssertClientError());
        yield return P("AssertServerError on 404", "AssertServerError", "Expected response status code [>=500, <600] but received 404.", async app => (await Get(app, "/probe/status/404")).AssertServerError());
        yield return P("AssertNoContent with a body", "AssertNoContent", "Response content is not empty.", async app => (await Get(app, "/probe/headers")).AssertNoContent(200));
        yield return P("AssertNoContent on 200", "AssertNoContent", "Expected response status code [204] but received 200.", async app => (await Get(app, "/probe/headers")).AssertNoContent());

        // ---- redirects
        yield return P("AssertRedirect on 200", "AssertRedirect", "Response status code [200] is not a redirect status code.", async app => (await Get(app, "/probe/headers")).AssertRedirect());
        yield return P("AssertRedirect to another place", "AssertRedirect", "Failed asserting that the redirect location [/probe/target?x=1] is [/probe/target].", async app => (await Get(app, "/probe/redirect")).AssertRedirect("/probe/target"));
        yield return P("AssertLocation", "AssertLocation", "is [/elsewhere]", async app => (await Get(app, "/probe/redirect")).AssertLocation("/elsewhere"));
        yield return P("AssertRedirectContains", "AssertRedirectContains", "Redirect location [/probe/target?x=1] does not contain [y=2].", async app => (await Get(app, "/probe/redirect")).AssertRedirectContains("y=2"));
        yield return P("AssertRedirectToRoute", "AssertRedirectToRoute", "Failed asserting that the redirect location [/probe/target?x=1] is [", async app => (await Get(app, "/probe/redirect")).AssertRedirectToRoute("login"));
        yield return P("FollowingRedirects loop (R1)", "FollowingRedirects", "Stopped following redirects after 10 hops: /probe/loop → /probe/loop", async app => await app.FollowingRedirects().GetAsync("/probe/loop"));

        // ---- headers and content
        yield return P("AssertHeader missing", "AssertHeader", "Header [X-B] not present on response.", async app => (await Get(app, "/probe/headers")).AssertHeader("X-B"));
        yield return P("AssertHeader value", "AssertHeader", "Header [X-A] was found, but value [1] does not match [2].", async app => (await Get(app, "/probe/headers")).AssertHeader("X-A", "2"));
        yield return P("AssertHeaderMissing", "AssertHeaderMissing", "Unexpected header [X-A] is present on response.", async app => (await Get(app, "/probe/headers")).AssertHeaderMissing("X-A"));
        yield return P("AssertContentType", "AssertContentType", "Content-Type [text/plain; charset=utf-8] is not [application/json].", async app => (await Get(app, "/probe/headers")).AssertContentType("application/json"));
        yield return P("AssertContent", "AssertContent", "Failed asserting that the response content is [bod].", async app => (await Get(app, "/probe/headers")).AssertContent("bod"));
        yield return P("AssertSee escapes the needle", "AssertSee", "Failed asserting that the response contains [&lt;p&gt;Tom].", async app => (await Get(app, "/probe/html")).AssertSee("<p>Tom"));
        yield return P("AssertSee several", "AssertSee", "[third]", async app => (await Get(app, "/probe/html")).AssertSee(["first", "third"]));
        yield return P("AssertSeeInOrder", "AssertSeeInOrder", "Failed asserting that [first] appears in the response after position", async app => (await Get(app, "/probe/html")).AssertSeeInOrder(["second", "first"]));
        yield return P("AssertDontSee", "AssertDontSee", "Failed asserting that the response does not contain [Tom &amp; Jerry].", async app => (await Get(app, "/probe/html")).AssertDontSee("Tom & Jerry"));
        yield return P("AssertSeeText ignores tags", "AssertSeeText", "Failed asserting that the response text contains [firstsecond second].", async app => (await Get(app, "/probe/html")).AssertSeeText("firstsecond second"));
        yield return P("AssertDontSeeText", "AssertDontSeeText", "Failed asserting that the response text does not contain [firstsecond].", async app => (await Get(app, "/probe/html")).AssertDontSeeText("firstsecond"));
        yield return P("AssertSeeTextInOrder", "AssertSeeTextInOrder", "Failed asserting that [first] appears in the response after position", async app => (await Get(app, "/probe/html")).AssertSeeTextInOrder(["second", "first"]));

        // ---- cookies
        yield return P("AssertCookie missing", "AssertCookie", "Cookie [nope] not present on response.", async app => (await Get(app, "/probe/cookies")).AssertCookie("nope"));
        yield return P("AssertCookie value", "AssertCookie", "Cookie [enc] was found, but value [secret] does not match [other].", async app => (await Get(app, "/probe/cookies")).AssertCookie("enc", "other"));
        yield return P("AssertPlainCookie value", "AssertPlainCookie", "Cookie [plain] was found, but value [v] does not match [w].", async app => (await Get(app, "/probe/cookies")).AssertPlainCookie("plain", "w"));
        yield return P("AssertCookieExpired", "AssertCookieExpired", "Cookie [later] is not expired", async app => (await Get(app, "/probe/cookies")).AssertCookieExpired("later"));
        yield return P("AssertCookieNotExpired", "AssertCookieNotExpired", "Cookie [gone] is expired.", async app => (await Get(app, "/probe/cookies")).AssertCookieNotExpired("gone"));
        yield return P("AssertCookieNotExpired on the test clock (nit 20)", "AssertCookieNotExpired", "Cookie [fixed] is expired.", async app =>
        {
            var response = await app.TravelTo(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)).GetAsync("/probe/cookies");
            response.AssertCookieExpired("fixed").AssertCookieNotExpired("later");
            response.AssertCookieNotExpired("fixed");
        });
        yield return P("AssertCookieMissing", "AssertCookieMissing", "Cookie [plain] is present on response.", async app => (await Get(app, "/probe/cookies")).AssertCookieMissing("plain"));

        // ---- JSON documents
        yield return P("AssertJson subset value", "AssertJson", "Unable to find JSON", async app => (await Get(app, "/probe/json")).AssertJson(new JsonObject { ["id"] = 2 }));
        yield return P("AssertJson strict types", "AssertJson", "Unable to find JSON", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertJson(new JsonObject { ["id"] = "1" });
            response.AssertJson(new JsonObject { ["id"] = "1" }, strict: true);
        });
        yield return P("AssertExactJson string for number (F7)", "AssertExactJson", "Failed asserting that the response JSON is exactly", async app =>
            (await Get(app, "/probe/json")).AssertExactJson("""{"id":"1","name":"Ada","password":"secret","items":["a","b"],"data":[1,2],"nested":{"a":1,"b":{"c":true}},"score":1.0,"empty":{},"nil":null}"""));
        yield return P("AssertExactJson int for float", "AssertExactJson", "Failed asserting that the response JSON is exactly", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertExactJson("""{"nil":null,"empty":[],"score":1.00,"nested":{"b":{"c":true},"a":1},"data":[1,2],"items":["a","b"],"password":"secret","name":"Ada","id":1}""");
            response.AssertExactJson("""{"id":1,"name":"Ada","password":"secret","items":["a","b"],"data":[1,2],"nested":{"a":1,"b":{"c":true}},"score":1,"empty":{},"nil":null}""");
        });
        yield return P("AssertExactJson list order", "AssertExactJson", "Failed asserting that the response JSON is exactly", async app =>
            (await Get(app, "/probe/json")).AssertExactJson("""{"id":1,"name":"Ada","password":"secret","items":["b","a"],"data":[1,2],"nested":{"a":1,"b":{"c":true}},"score":1.0,"empty":{},"nil":null}"""));
        yield return P("AssertJsonPath missing", "AssertJsonPath", "Failed asserting that the response JSON has the path [nested.z].", async app => (await Get(app, "/probe/json")).AssertJsonPath("nested.z", 1));
        yield return P("AssertJsonPath type", "AssertJsonPath", "Failed asserting that [id] is \"1\": it is 1.", async app => (await Get(app, "/probe/json")).AssertJsonPath("id", "1"));
        yield return P("AssertJsonPath key order", "AssertJsonPath", "Failed asserting that [nested] is", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertJsonPath("nested", JsonNode.Parse("""{"a":1,"b":{"c":true}}"""));
            response.AssertJsonPath("nested", JsonNode.Parse("""{"b":{"c":true},"a":1}"""));
        });
        yield return P("AssertJsonPath callback", "AssertJsonPath", "Failed asserting that [id] passes the callback: it is 1.", async app => (await Get(app, "/probe/json")).AssertJsonPath("id", static n => n!.GetValue<int>() > 1));
        yield return P("AssertJsonMissingPath", "AssertJsonMissingPath", "Failed asserting that the response JSON does not have the path [nested.b.c].", async app => (await Get(app, "/probe/json")).AssertJsonMissingPath("nested.b.c"));
        yield return P("AssertJsonCount key", "AssertJsonCount", "Failed to assert that the response count of [items] matched the expected 3: it is 2.", async app => (await Get(app, "/probe/json")).AssertJsonCount(3, "items"));
        yield return P("AssertJsonCount root", "AssertJsonCount", "Failed to assert that the response count matched the expected 3: it is 2.", async app => (await Get(app, "/probe/list")).AssertJsonCount(3));
        yield return P("AssertJsonFragment type (F9)", "AssertJsonFragment", "Unable to find JSON fragment:\n\n[{\"id\":\"1\"}]", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertJsonFragment(new JsonObject { ["id"] = 1, ["c"] = true }); // pairs found apart, as in Laravel
            response.AssertJsonFragment(new JsonObject { ["id"] = "1" });
        });
        yield return P("AssertJsonFragment nested value", "AssertJsonFragment", "Unable to find JSON fragment", async app => (await Get(app, "/probe/json")).AssertJsonFragment(new JsonObject { ["b"] = new JsonObject { ["c"] = false } }));
        yield return P("AssertJsonMissing any pair (F8)", "AssertJsonMissing", "Found unexpected JSON fragment:\n\n[{\"password\":\"secret\"}]", async app =>
            (await Get(app, "/probe/json")).AssertJsonMissing(new JsonObject { ["id"] = 2, ["password"] = "secret" }));
        yield return P("AssertJsonMissingExact", "AssertJsonMissingExact", "Found unexpected JSON fragment", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertJsonMissingExact(new JsonObject { ["id"] = 2, ["password"] = "secret" });
            response.AssertJsonMissingExact(new JsonObject { ["id"] = 1, ["password"] = "secret" });
        });
        yield return P("AssertJsonStructure key", "AssertJsonStructure", "Failed asserting that the response JSON has the key [nested.b.d].", async app => (await Get(app, "/probe/json")).AssertJsonStructure("""["id", {"nested": ["a", {"b": ["d"]}]}]"""));
        yield return P("AssertJsonStructure wildcard", "AssertJsonStructure", "Failed asserting that the response JSON has the key [0.email].", async app => (await Get(app, "/probe/list")).AssertJsonStructure("""{"*": ["id", "email"]}"""));
        yield return P("AssertJsonIsArray", "AssertJsonIsArray", "Failed asserting that [nested] is a JSON array.", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertJsonIsArray("items").AssertJsonIsArray("empty"); // {} decodes to PHP's []
            response.AssertJsonIsArray("nested");
        });
        yield return P("AssertJsonIsObject on {}", "AssertJsonIsObject", "Failed asserting that [empty] is a JSON object.", async app =>
        {
            var response = await Get(app, "/probe/json");
            response.AssertJsonIsObject("nested");
            response.AssertJsonIsObject("empty");
        });
        yield return P("Json() on text", "AssertJson", "Invalid JSON was returned from the route.", async app => (await Get(app, "/probe/text")).AssertJson(new JsonObject()));

        // ---- validation errors
        yield return P("AssertJsonValidationErrors", "AssertJsonValidationErrors", "Failed to find a validation error in the response for key: 'age'.", async app => (await Get(app, "/probe/invalid")).AssertJsonValidationErrors("email", "age"));
        yield return P("AssertJsonValidationErrors message", "AssertJsonValidationErrors", "Failed to find a validation error for key and message: 'email' => 'must be valid'.", async app =>
            (await Get(app, "/probe/invalid")).AssertJsonValidationErrors([new KeyValuePair<string, string>("email", "must be valid")]));
        yield return P("AssertJsonValidationErrors response key", "AssertJsonValidationErrors", "for key: 'email'", async app => (await Get(app, "/probe/invalid")).AssertJsonValidationErrors(["email"], "data.errors"));
        yield return P("AssertJsonValidationErrorFor", "AssertJsonValidationErrorFor", "for key: 'age'", async app => (await Get(app, "/probe/invalid")).AssertJsonValidationErrorFor("age"));
        yield return P("AssertJsonMissingValidationErrors key", "AssertJsonMissingValidationErrors", "Found unexpected validation error for key: 'email'.", async app => (await Get(app, "/probe/invalid")).AssertJsonMissingValidationErrors("age", "email"));
        yield return P("AssertJsonMissingValidationErrors any", "AssertJsonMissingValidationErrors", "Response has unexpected validation errors", async app => (await Get(app, "/probe/invalid")).AssertJsonMissingValidationErrors());
        yield return P("AssertJsonMissingValidationErrors on text", "AssertJsonMissingValidationErrors", "Invalid JSON was returned from the route.", async app => (await Get(app, "/probe/text")).AssertJsonMissingValidationErrors());
        yield return P("AssertInvalid JSON", "AssertInvalid", "for key: 'age'", async app => (await Get(app, "/probe/invalid")).AssertInvalid("age"));
        yield return P("AssertInvalid JSON message", "AssertInvalid", "'name' => 'integer'", async app => (await Get(app, "/probe/invalid")).AssertInvalid([new KeyValuePair<string, string>("name", "integer")]));
        yield return P("AssertInvalid session", "AssertInvalid", "Session missing error: password", async app => (await FailedLogin(app)).AssertInvalid("email", "password"));
        yield return P("AssertInvalid session message", "AssertInvalid", "'email' => 'is required'", async app => (await FailedLogin(app)).AssertInvalid([new KeyValuePair<string, string>("email", "is required")]));
        yield return P("AssertValid JSON", "AssertValid", "Found unexpected validation error for key: 'email'.", async app => (await Get(app, "/probe/invalid")).AssertValid("email"));
        yield return P("AssertValid session", "AssertValid", "Session has unexpected error: email", async app => (await FailedLogin(app)).AssertValid("email"));

        // ---- fluent JSON (Laravel's AssertableJson rules)
        yield return P("Has", "Has", "Property [nope] does not exist.", app => Fluent(app, j => j.Has("nope").Etc()));
        yield return P("Has count", "Has", "Property [items] does not have the expected size.", app => Fluent(app, j => j.Has("items", 3).Etc()));
        yield return P("Has scope on a list (F1)", "Has Interacted", "Unexpected properties were found in scope [items].", app => Fluent(app, j => j.Has("items", i => i.Where("0", "a")).Etc()));
        yield return P("Has scope on a string (F2)", "Has", "Property [name] is not scopeable.", app => Fluent(app, j => j.Has("name", s => s.Missing("x")).Etc()));
        yield return P("Has count scope on numbers (F12)", "Has First", "Property [data.0] is not scopeable.", app => Fluent(app, j => j.Has("data", 2, _ => { }).Etc()));
        yield return P("Has scope on an object", "Has Interacted", "Unexpected properties were found in scope [nested].", app => Fluent(app, j => j.Has("nested", n => n.Where("a", 1)).Etc()));
        yield return P("HasAll", "HasAll", "Property [nope] does not exist.", app => Fluent(app, j => j.HasAll("id", "nope").Etc()));
        yield return P("HasAny", "HasAny", "None of properties [x, y] exist.", app => Fluent(app, j => j.HasAny("x", "y").Etc()));
        yield return P("Missing", "Missing", "Property [id] was found while it was expected to be missing.", app => Fluent(app, j => j.Missing("id").Etc()));
        yield return P("MissingAll", "MissingAll", "Property [name] was found while it was expected to be missing.", app => Fluent(app, j => j.MissingAll("x", "name").Etc()));
        yield return P("Count root", "Count", "Root level does not have the expected size. Expected 3, got 9.", app => Fluent(app, j => j.Count(3).Etc()));
        yield return P("Count key", "Count", "Property [data] does not have the expected size. Expected 3, got 2.", app => Fluent(app, j => j.Count("data", 3).Etc()));
        yield return P("Count key does not check the key (F3)", "Count Interacted", "Unexpected properties were found on the root level. Not checked: [data]", app =>
            Fluent(app, j => j.Count("data", 2).HasAll("id", "name", "password", "items", "nested", "score", "empty", "nil")));
        yield return P("Where type", "Where", "Property [id] does not match the expected value.", app => Fluent(app, j => j.Where("id", "1").Etc()));
        yield return P("Where int for float", "Where", "Property [score] does not match the expected value.", app => Fluent(app, j => j.Where("score", 1).Etc()));
        yield return P("Where callback", "Where", "Property [id] was marked as invalid using a closure.", app => Fluent(app, j => j.Where("id", static _ => false).Etc()));
        yield return P("WhereNot", "WhereNot", "Property [id] contains a value that should be missing: 1", app => Fluent(app, j => j.WhereNot("id", 1).Etc()));
        yield return P("WhereNull", "WhereNull", "Property [name] does not match the expected value.", app => Fluent(app, j => j.WhereNull("name").Etc()));
        yield return P("WhereAll", "WhereAll", "Property [name] does not match the expected value.", app => Fluent(app, j => j.WhereAll([new("id", 1), new("name", "Grace")]).Etc()));
        yield return P("WhereType", "WhereType", "Property [id] is not of expected type [string]: it is [integer].", app => Fluent(app, j => j.WhereType("id", "string").Etc()));
        yield return P("WhereType double", "WhereType", "Property [score] is not of expected type [integer]: it is [double].", app => Fluent(app, j => j.WhereType("score", "integer").Etc()));
        yield return P("WhereAllType", "WhereAllType", "Property [items] is not of expected type [string]: it is [array].", app => Fluent(app, j => j.WhereAllType([new("id", "integer"), new("items", "string")]).Etc()));
        yield return P("WhereContains", "WhereContains", "Property [items] does not contain [\"c\"].", app => Fluent(app, j => j.WhereContains("items", "c").Etc()));
        yield return P("WhereContains is not a substring search", "WhereContains", "Property [name] does not contain [\"Ad\"].", app => Fluent(app, j => j.WhereContains("name", "Ad").Etc()));
        yield return P("WhereContains is strict", "WhereContains", "Property [data] does not contain [\"1\"].", app => Fluent(app, j => j.WhereContains("data", "1").Etc()));
        yield return P("First on an empty object", "First", "Cannot scope directly onto the first element of the property [empty] because it is empty.", app => Fluent(app, j => j.Has("empty", e => e.First(_ => { })).Etc()));
        yield return P("First scope unchecked", "First Interacted", "Unexpected properties were found in scope [0].", async app => (await Get(app, "/probe/list")).AssertJson(j => j.First(_ => { })));
        yield return P("Each scope", "Each", "Property [nested.a] is not scopeable.", app => Fluent(app, j => j.Has("nested", n => n.Each(_ => { })).Etc()));
        yield return P("Each item unchecked", "Each Interacted", "Unexpected properties were found in scope [0].", async app => (await Get(app, "/probe/list")).AssertJson(j => j.Each(i => i.Has("id"))));
        yield return P("Root unchecked", "Interacted Etc", "Unexpected properties were found on the root level.", app => Fluent(app, j => j.Where("id", 1)));
        yield return P("Etc only covers its own scope", "Etc Interacted", "Unexpected properties were found in scope [nested.b].", app => Fluent(app, j => j.Has("nested", n => n.Where("a", 1).Has("b", _ => { })).Etc()));

        // ---- session
        yield return P("AssertSessionHas", "AssertSessionHas", "Session is missing expected key [nope].", async app => (await Get(app, "/probe/session")).AssertSessionHas("nope"));
        yield return P("AssertSessionHas value", "AssertSessionHas", "The value of [k] in the session does not match the expected value.", async app => (await Get(app, "/probe/session")).AssertSessionHas("k", "w"));
        yield return P("AssertSessionHas callback", "AssertSessionHas", "Failed asserting that the session value at [k] passes the callback: it is [v].", async app => (await Get(app, "/probe/session")).AssertSessionHas("k", static v => v == "w"));
        yield return P("AssertSessionHas without a session", "AssertSessionHas", "The test has no session", async app => (await Get(app, "/probe/headers")).AssertSessionHas("k"));
        yield return P("AssertSessionHasAll", "AssertSessionHasAll", "The value of [k] in the session does not match", async app => (await Get(app, "/probe/session")).AssertSessionHasAll([new("k", "w")]));
        yield return P("AssertSessionMissing", "AssertSessionMissing", "Session has unexpected key [k].", async app => (await Get(app, "/probe/session")).AssertSessionMissing("k"));
        yield return P("AssertSessionMissing after an API request (S1)", "AssertSessionMissing", "Session has unexpected key [k].", async app =>
        {
            await Get(app, "/probe/session");
            (await Get(app, "/probe/headers")).AssertSessionMissing("k");
        });
        yield return P("AssertSessionHasErrors", "AssertSessionHasErrors", "Session missing error: password", async app => (await FailedLogin(app)).AssertSessionHasErrors("email", "password"));
        yield return P("AssertSessionHasErrors none", "AssertSessionHasErrors", "Session has no errors.", async app => (await Get(app, "/probe/session")).AssertSessionHasErrors());
        yield return P("AssertSessionHasErrors message", "AssertSessionHasErrors", "Failed asserting that the session errors for [email] contain [These credentials do not match]: they are [These credentials do not match our records.].", async app =>
            (await FailedLogin(app)).AssertSessionHasErrors([new KeyValuePair<string, string>("email", "These credentials do not match")]));
        yield return P("AssertSessionHasNoErrors", "AssertSessionHasNoErrors", "Session has unexpected errors", async app => (await FailedLogin(app)).AssertSessionHasNoErrors());
        yield return P("AssertSessionHasNoErrors after an API request", "AssertSessionHasNoErrors", "Session has unexpected errors", async app =>
        {
            await FailedLogin(app);
            (await Get(app, "/probe/headers")).AssertSessionHasNoErrors();
        });
        yield return P("AssertSessionDoesntHaveErrors", "AssertSessionDoesntHaveErrors", "Session has unexpected error: email", async app => (await FailedLogin(app)).AssertSessionDoesntHaveErrors("name", "email"));
        yield return P("AssertSessionHasInput", "AssertSessionHasInput", "Session is missing expected old input [name].", async app => (await FailedLogin(app)).AssertSessionHasInput("name"));
        yield return P("AssertSessionHasInput value", "AssertSessionHasInput", "The old input [email] is [nobody@laranet.dev], not [x].", async app => (await FailedLogin(app)).AssertSessionHasInput("email", "x"));

        // ---- views
        yield return P("AssertViewIs", "AssertViewIs", "Failed asserting that the view [m19.probe] is [m19.other].", async app => (await Get(app, "/probe/view")).AssertViewIs("m19.other"));
        yield return P("AssertViewIs without a view", "AssertViewIs", "The response is not a view", async app => (await Get(app, "/probe/headers")).AssertViewIs("m19.probe"));
        yield return P("AssertViewHas typed", "AssertViewHas", "Failed asserting that the model of the view [m19.probe] passes the callback.", async app => (await Get(app, "/probe/view")).AssertViewHas<ProbeViewModel>(static m => m.Bio is not null));
        yield return P("AssertViewHas wrong model type", "AssertViewHas", "does not have a String model", async app => (await Get(app, "/probe/view")).AssertViewHas<string>(static _ => true));
        yield return P("AssertViewHas key", "AssertViewHas", "Failed asserting that the view [m19.probe] has [Age].", async app => (await Get(app, "/probe/view")).AssertViewHas("Age"));
        yield return P("AssertViewHas value", "AssertViewHas", "Failed asserting that the view's [Name] is [Grace]: it is [Grace <Hopper>].", async app => (await Get(app, "/probe/view")).AssertViewHas("Name", "Grace"));
        yield return P("AssertViewHas callback", "AssertViewHas", "Failed asserting that the view's [Name] passes the callback", async app => (await Get(app, "/probe/view")).AssertViewHas("Name", static v => v is null));
        yield return P("AssertViewHasAll", "AssertViewHasAll", "Failed asserting that the view's [Bio] is [x]", async app => (await Get(app, "/probe/view")).AssertViewHasAll([new("Name", "Grace <Hopper>"), new("Bio", "x")]));
        yield return P("AssertViewMissing on a null member (V2)", "AssertViewMissing", "Failed asserting that the view does not have [Bio]: it has it, with the value [null].", async app =>
        {
            var response = await Get(app, "/probe/view");
            response.AssertViewMissing("Age").AssertViewMissing("Bio.Length");
            response.AssertViewMissing("Bio");
        });

        // ---- Inertia
        yield return P("AssertInertia after a crash (I2)", "AssertInertia", "Not a valid Inertia response: the status is 500, not 2xx.", async app => (await Get(app, "/probe/inertia-throws")).AssertInertia(p => p.Component("Probe")));
        yield return P("AssertInertia on an error status", "AssertInertia", "Not a valid Inertia response: the status is 404, not 2xx.", async app => (await Get(app, "/probe/inertia-404")).AssertInertia());
        yield return P("AssertInertia with a status", "AssertInertia", "Expected response status code [419] but received 404.", async app =>
        {
            var response = await Get(app, "/probe/inertia-404");
            response.AssertInertia(404, p => p.Component("Probe").Where("title", "T").Etc());
            response.AssertInertia(419);
        });
        yield return P("AssertInertia on JSON", "AssertInertia", "Not a valid Inertia response: no X-Inertia header, and no Inertia root view was rendered (status 200).", async app => (await Get(app, "/probe/json")).AssertInertia());
        yield return P("AssertInertia on a plain view", "AssertInertia", "no Inertia root view was rendered", async app => (await Get(app, "/probe/view")).AssertInertia());
        yield return P("Component", "Component", "Unexpected Inertia page component. Expected [Other], got [Probe].", async app => (await Get(app, "/probe/inertia")).AssertInertia(p => p.Component("Other")));
        yield return P("Url", "Url", "Unexpected Inertia page url. Expected [/other], got [/probe/inertia].", async app => (await Get(app, "/probe/inertia")).AssertInertia(p => p.Url("/other")));
        yield return P("Version", "Version", "Unexpected Inertia asset version. Expected [v0]", async app => (await Get(app, "/probe/inertia")).AssertInertia(p => p.Version("v0")));
        yield return P("WhereFlash", "WhereFlash", "The Inertia page has no flashed [status].", async app => (await Get(app, "/probe/inertia")).AssertInertia(p => p.WhereFlash("status", "x")));
        yield return P("HasDeferred", "HasDeferred", "The Inertia page does not defer [title] in the group [default].", async app => (await Get(app, "/probe/inertia")).AssertInertia(p => p.HasDeferred("title")));
        yield return P("Inertia props", "Where", "Property [count] does not match the expected value.", async app => (await Get(app, "/probe/inertia")).AssertInertia(p => p.Where("count", "2")));
        yield return P("Inertia nested scope unchecked", "Has Interacted", "Unexpected properties were found in scope [auth]. Not checked: [auth.user]", async app =>
            (await Get(app, "/probe/inertia")).AssertInertia(p => p.Has("auth", _ => { })));
        yield return P("Inertia X-Inertia visit", "AssertInertia", "Unexpected Inertia page component. Expected [Other], got [Probe].", async app =>
            (await app.WithInertia().GetAsync("/probe/inertia")).AssertHeader("X-Inertia", "true").AssertInertia(p => p.Component("Other")));
    }

    /// <summary>Calls a status helper by name, rethrowing its assertion failure rather than the reflection wrapper.</summary>
    private static void Call(TestResponse response, string method)
    {
        try
        {
            typeof(TestResponse).GetMethod(method, Type.EmptyTypes)!.Invoke(response, null);
        }
        catch (TargetInvocationException e) when (e.InnerException is AssertionFailedException inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
        }
    }

    private static async Task Fluent(TestApplication app, Action<AssertableJson> assert) => (await Get(app, "/probe/json")).AssertJson(assert);

    private static readonly Dictionary<string, Probe> ByName = All().ToDictionary(static p => p.Name);

    public static TheoryData<string> ProbeNames => new(ByName.Keys);

    [Theory]
    [MemberData(nameof(ProbeNames))]
    public async Task EveryProbe_FailsWithItsMessage(string name)
    {
        var probe = ByName[name];
        await using var app = App();
        var failure = await Assert.ThrowsAsync<AssertionFailedException>(() => probe.Run(app));
        Assert.True(failure.Message.Contains(probe.Message, StringComparison.Ordinal),
            $"The probe failed, but with another message.\nExpected it to contain: {probe.Message}\nActual: {failure.Message}");
    }

    /// <summary>
    /// Every public assertion of the package has at least one failing probe here (or, for the database, in
    /// <see cref="DatabaseM19Tests"/>): a new assertion without one fails this test.
    /// </summary>
    [Fact]
    public void EveryAssertion_HasAFailingProbe()
    {
        var covered = All().SelectMany(static p => p.Covers).Concat(DatabaseM19Tests.ProbedAssertions).ToHashSet(StringComparer.Ordinal);
        var assertions = typeof(TestResponse).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static m => m.Name.StartsWith("Assert", StringComparison.Ordinal))
            .Concat(typeof(AssertableJsonBase<AssertableJson>).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(static m => !m.IsSpecialName && m.Name is not "Dump"))
            .Concat(typeof(AssertableInertia).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(static m => !m.IsSpecialName))
            .Concat(typeof(DatabaseAssertions).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(static m => m.Name.StartsWith("Assert", StringComparison.Ordinal)))
            .Select(static m => m.Name)
            .Append("FollowingRedirects")
            .ToHashSet(StringComparer.Ordinal);
        var missing = assertions.Where(a => !covered.Contains(a)).Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Assertions without a failing probe: " + string.Join(", ", missing));
        Assert.True(assertions.Count >= 100, $"Only {assertions.Count} assertions found; the reflection missed some.");
    }
}
