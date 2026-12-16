using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Testing;
using Xunit;

namespace LaraNet.Tests.Testing.Adoption;

/// <summary>
/// M19 adoption: Inertia protocol tests of <see cref="InertiaProtocolM11Tests"/> rewritten with the testing helpers,
/// in process, with the same assertions and the same requests. Each test names the one it rewrites;
/// docs/evidence/m19-review/adoption-mapping.md maps each original assertion to its rewrite.
/// </summary>
[Collection(M11SharedState.Name)]
public sealed class InertiaAdoptionM19Tests : IAsyncLifetime
{
    private readonly M11InertiaHost _owner = new();
    private Application _application = null!;
    private TestApplication _app = null!;

    public Task InitializeAsync()
    {
        _application = M11InertiaHost.Build(_owner);
        _app = TestApplication.For(_application);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        await _application.DisposeAsync();
    }

    private TestApplication Visiting => _app.WithInertia(M11InertiaMiddleware.AssetVersion);

    private static string[] Keys(JsonNode? node) => node!.AsObject().Select(static p => p.Key).ToArray();

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(static n => n!.GetValue<string>()).ToArray();

    /// <summary>The original's VisitAsync checks on every Inertia visit: 200, <c>X-Inertia: true</c>, a JSON body.</summary>
    private static TestResponse Visited(TestResponse response)
    {
        response.AssertOk().AssertHeader("X-Inertia", "true");
        Assert.Single(response.HeaderValues("X-Inertia"));
        Assert.Equal("application/json", response.Header("Content-Type")!.Split(';')[0]);
        return response;
    }

    private async Task<TestResponse> VisitAsync(string path, params KeyValuePair<string, string>[] headers)
        => Visited(await Visiting.GetAsync(path, headers));

    /// <summary>The original's PageFromHtml: the page in the root view's script element.</summary>
    private static JsonObject PageFromHtml(string html)
    {
        const string open = "<script data-page=\"app\" type=\"application/json\">";
        var start = html.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, html);
        start += open.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return JsonNode.Parse(html[start..end])!.AsObject();
    }

    /// <summary>
    /// The original's form posts: a first GET starts the session, then the client sends the XSRF-TOKEN cookie back as
    /// <c>X-XSRF-TOKEN</c>, as Axios does, instead of the test client's automatic <c>X-CSRF-TOKEN</c>.
    /// </summary>
    private async Task<KeyValuePair<string, string>> XsrfAfterVisitingAsync(string path)
    {
        await _app.WithoutInertia().GetAsync(path);
        _app.WithoutAutomaticCsrfToken();
        return new("X-XSRF-TOKEN", WebUtility.UrlDecode(_app.Cookies["XSRF-TOKEN"]));
    }

    /// <summary>InertiaProtocolM11Tests.FirstVisit_RendersTheRootViewWithThePageInAScriptElement</summary>
    [Fact]
    public async Task FirstVisit_RendersTheRootViewWithThePageInAScriptElement()
    {
        var response = await _app.GetAsync("/m11/basic");
        response.AssertOk().AssertHeader("Content-Type", "text/html; charset=utf-8").AssertHeader("Vary", "X-Inertia").AssertHeaderMissing("X-Inertia")
            .AssertSee("<div id=\"app\"></div>", escape: false)
            .AssertDontSee("</script><script>alert", escape: false)
            .AssertSee(["\\u003C\\/script\\u003E", "a\\/b"], escape: false)
            .AssertInertia(page => page.Component("Basic").Url("/m11/basic").Version("v1")
                .Where("title", "</script><script>alert(1)</script>").Has("errors", 0).HasAll("appName", "path"));
        // The page the client reads: the one in the HTML, which must be the page asserted above.
        var page = PageFromHtml(response.Content);
        Assert.True(JsonNode.DeepEquals(page, response.InertiaPage()), page.ToJsonString());
        Assert.Equal(["component", "props", "url", "version", "sharedProps"], Keys(page));
        Assert.Equal(["errors", "appName", "title", "path"], Keys(page["props"]));
    }

    /// <summary>InertiaProtocolM11Tests.FirstVisit_PassesViewDataToTheRootView</summary>
    [Fact]
    public async Task FirstVisit_PassesViewDataToTheRootView()
    {
        var response = (await _app.GetAsync("/m11/view-data")).AssertSee("<title>From view data</title>", escape: false);
        Assert.DoesNotContain("From view data", PageFromHtml(response.Content).ToJsonString());
    }

    /// <summary>InertiaProtocolM11Tests.InertiaVisit_AnswersJsonWithXInertiaAndVary</summary>
    [Fact]
    public async Task InertiaVisit_AnswersJsonWithXInertiaAndVary()
    {
        (await Visiting.GetAsync("/m11/basic")).AssertOk().AssertHeader("X-Inertia", "true").AssertHeader("Vary", "X-Inertia")
            .AssertInertia(page => page.Component("Basic").Etc())
            .AssertJsonPath("sharedProps", JsonNode.Parse("""["errors", "appName"]"""));
    }

    /// <summary>InertiaProtocolM11Tests.Url_KeepsTheTrailingSlashAndNormalizesTheQuery</summary>
    [Fact]
    public async Task Url_KeepsTheTrailingSlashAndNormalizesTheQuery()
    {
        (await VisitAsync("/m11/basic/")).AssertInertia(page => page.Url("/m11/basic/").Etc());
        (await VisitAsync("/m11/basic?b=hello+world&a=1")).AssertInertia(page => page.Url("/m11/basic?a=1&b=hello%20world").Etc());
    }

    /// <summary>InertiaProtocolM11Tests.StaleVersion_OnGet_Answers409WithTheLocation_AndKeepsTheFlash</summary>
    [Fact]
    public async Task StaleVersion_OnGet_Answers409WithTheLocation_AndKeepsTheFlash()
    {
        var xsrf = await XsrfAfterVisitingAsync("/m11/basic");
        (await Visiting.PostAsync("/m11/flash", headers: [xsrf])).AssertFound();
        var stale = (await _app.WithInertia("old-version").GetAsync("/m11/basic"))
            .AssertStatus(409).AssertHeader("X-Inertia-Location", "http://localhost/m11/basic").AssertHeaderMissing("X-Inertia");
        Assert.Single(stale.HeaderValues("X-Inertia-Location"));
        // The flash survived the 409: the full reload still shows it, once.
        var reload = await _app.WithoutInertia().GetAsync("/m11/basic");
        Assert.Equal("Flashed.", (string?)PageFromHtml(reload.Content)["flash"]!["status"]);
        Assert.Null((await VisitAsync("/m11/basic")).InertiaPage()["flash"]);
    }

    /// <summary>InertiaProtocolM11Tests.StaleVersion_OnPost_IsNotAConflict</summary>
    [Fact]
    public async Task StaleVersion_OnPost_IsNotAConflict()
    {
        var xsrf = await XsrfAfterVisitingAsync("/m11/basic");
        (await _app.WithInertia("old-version").PostAsync("/m11/redirect", headers: [xsrf])).AssertFound();
    }

    /// <summary>InertiaProtocolM11Tests.PartialData_SendsOnlyTheNamedPropsAndTheAlwaysProps_AndSkipsTheOthersClosures</summary>
    [Fact]
    public async Task PartialData_SendsOnlyTheNamedPropsAndTheAlwaysProps_AndSkipsTheOthersClosures()
    {
        var first = await _app.GetAsync("/m11/partial");
        var before = Volatile.Read(ref _owner.Lazy);
        var reload = Visited(await first.ReloadOnlyAsync("a", "nested.y"));
        Assert.Equal(["errors", "a", "nested", "always"], Keys(reload.InertiaProps()));
        Assert.Equal(["y"], Keys(reload.InertiaProps("nested")));
        Assert.Equal(before, Volatile.Read(ref _owner.Lazy));
    }

    /// <summary>InertiaProtocolM11Tests.PartialExcept_DropsTheNamedProps</summary>
    [Fact]
    public async Task PartialExcept_DropsTheNamedProps()
    {
        // Laravel: a partial reload with only an except list sends every other prop, the optional ones included.
        var reload = Visited(await (await _app.GetAsync("/m11/partial")).ReloadExceptAsync("a", "appName"));
        Assert.Equal(["errors", "b", "nested", "always", "optional"], Keys(reload.InertiaProps()));
    }

    /// <summary>InertiaProtocolM11Tests.PartialForAnotherComponent_IsAFullVisit</summary>
    [Fact]
    public async Task PartialForAnotherComponent_IsAFullVisit()
    {
        var page = await VisitAsync("/m11/partial", new("X-Inertia-Partial-Component", "Other"), new("X-Inertia-Partial-Data", "a"));
        Assert.Equal(["errors", "appName", "a", "b", "nested", "always"], Keys(page.InertiaProps()));
    }

    /// <summary>InertiaProtocolM11Tests.OptionalProps_AreOnlySentWhenAsked</summary>
    [Fact]
    public async Task OptionalProps_AreOnlySentWhenAsked()
    {
        var first = (await VisitAsync("/m11/partial")).AssertInertia(page => page.Missing("optional").Etc());
        Visited(await first.ReloadOnlyAsync("optional")).AssertInertia(page => page.Where("optional", "O").Etc());
    }

    /// <summary>InertiaProtocolM11Tests.DeferredProps_AreListedByGroup_ThenResolvedByAPartialReload</summary>
    [Fact]
    public async Task DeferredProps_AreListedByGroup_ThenResolvedByAPartialReload()
    {
        var first = (await VisitAsync("/m11/deferred"))
            .AssertInertia(page => page.HasDeferred("d1").HasDeferred("d3").HasDeferred("d2", "sidebar").Has("errors").Has("appName").Has("plain"));
        // Exactly these props on the first visit: a deferred prop sent eagerly would be a fourth key.
        Assert.Equal(["errors", "appName", "plain"], Keys(first.InertiaProps()));
        var deferred = first.InertiaPage()["deferredProps"];
        Assert.Equal(["default", "sidebar"], Keys(deferred));
        Assert.Equal(["d1", "d3"], Strings(deferred!["default"]));
        Assert.Equal(["d2"], Strings(deferred["sidebar"]));

        var reload = Visited(await first.LoadDeferredPropsAsync("default"));
        Assert.Equal("d1,d3", reload.Request.Header("X-Inertia-Partial-Data"));
        reload.AssertInertia(page => page.Where("d1", "one").Missing("d3").Etc())
            .AssertJsonMissingPath("deferredProps")
            // A rescued prop that threw is left out and named, so the client can show its fallback.
            .AssertJsonPath("rescuedProps", JsonNode.Parse("""["d3"]"""));
    }

    /// <summary>InertiaProtocolM11Tests.FailedValidation_RedirectsBackWith303_AndSharesTheFirstErrorPerField</summary>
    [Fact]
    public async Task FailedValidation_RedirectsBackWith303_AndSharesTheFirstErrorPerField()
    {
        var xsrf = await XsrfAfterVisitingAsync("/m11/status");
        var before = _application.Services.GetRequiredService<M11FormController>().Calls;
        var response = (await Visiting.From("/m11/status").PutJsonAsync("/m11/form", new JsonObject { ["name"] = "", ["age"] = 5 }, [.. InertiaAccept, xsrf]))
            .AssertStatus(303);
        Assert.EndsWith("/m11/status", response.Header("Location"));
        _app.WithoutHeader("Referer");
        Assert.Equal(before, _application.Services.GetRequiredService<M11FormController>().Calls);
        (await VisitAsync("/m11/status")).AssertInertia(page => page
            .Where("errors.name", "The name field is required.")
            .Where("errors.age", "The age must be between 13 and 120.")
            .Etc());
        (await VisitAsync("/m11/status")).AssertInertia(page => page.Has("errors", 0).Etc());
    }

    /// <summary>InertiaProtocolM11Tests.ErrorBag_NestsTheErrorsUnderTheBag</summary>
    [Fact]
    public async Task ErrorBag_NestsTheErrorsUnderTheBag()
    {
        var xsrf = await XsrfAfterVisitingAsync("/m11/status");
        var bag = new KeyValuePair<string, string>("X-Inertia-Error-Bag", "signup");
        await Visiting.PutJsonAsync("/m11/form", new JsonObject { ["name"] = "", ["age"] = 30 }, [.. InertiaAccept, bag, xsrf]);
        // The client sends the bag again on the GET that follows the redirect; the errors are nested under it. The
        // errors scope holds only "signup" (Laravel's interaction check, as the original's Keys(errors)).
        (await VisitAsync("/m11/status", bag)).AssertInertia(page => page
            .Has("errors", errors => errors.Has("signup", signup => signup.Where("name", "The name field is required.")))
            .Etc());
    }

    /// <summary>InertiaProtocolM11Tests.SuccessfulForm_FlashesInertiaFlashData_ForTheNextPageOnly</summary>
    [Fact]
    public async Task SuccessfulForm_FlashesInertiaFlashData_ForTheNextPageOnly()
    {
        var xsrf = await XsrfAfterVisitingAsync("/m11/status");
        (await Visiting.PutJsonAsync("/m11/form", new JsonObject { ["name"] = "Ada", ["age"] = 36 }, [.. InertiaAccept, xsrf])).AssertStatus(303);
        var page = (await VisitAsync("/m11/basic")).AssertInertia(p => p.WhereFlash("status", "Saved Ada.").Etc());
        Assert.Equal(["component", "props", "url", "version", "sharedProps", "flash"], Keys(page.InertiaPage()));
        Assert.Null((await VisitAsync("/m11/basic")).InertiaPage()["flash"]);
    }

    /// <summary>The Inertia client's Accept header: its JSON form posts are not API requests.</summary>
    private static readonly KeyValuePair<string, string>[] InertiaAccept = [new("Accept", "text/html, application/xhtml+xml")];
}
