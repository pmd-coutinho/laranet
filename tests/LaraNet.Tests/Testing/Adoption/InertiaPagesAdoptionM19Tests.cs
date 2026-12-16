using System.Net;
using System.Text.Json.Nodes;
using LaraNet.Core.Web;
using LaraNet.Testing;
using Xunit;

namespace LaraNet.Tests.Testing.Adoption;

/// <summary>
/// M19 adoption: the sample's Vue pages of <see cref="InertiaPagesM11Tests"/> rewritten with the testing helpers, in
/// process, with the original's assertions and requests. The original drives them over Kestrel with a hand-written
/// Inertia client (InertiaClient, 55 lines).
/// </summary>
public sealed class InertiaPagesAdoptionM19Tests
{
    private static TestApplication App() => M19Apps.InMemory(services: s => s.AddVite(new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:5173" }));

    /// <summary>The original InertiaClient's request headers: the XSRF-TOKEN cookie as <c>X-XSRF-TOKEN</c>, the current page as the Referer.</summary>
    private static KeyValuePair<string, string>[] ClientHeaders(TestApplication app, string current) =>
    [
        .. InertiaAccept,
        new("X-XSRF-TOKEN", WebUtility.UrlDecode(app.Cookies["XSRF-TOKEN"])),
        new("Referer", "http://localhost" + current),
    ];

    /// <summary>The original InertiaClient.VisitAsync: 200 and the JSON page.</summary>
    private static TestResponse Visited(TestResponse response)
    {
        response.AssertOk().AssertHeader("X-Inertia", "true");
        return response;
    }

    /// <summary>The original InertiaClient.SubmitAsync: JSON like useForm, then the redirect followed as the client does.</summary>
    private static async Task<(int Status, TestResponse Page)> SubmitAsync(TestApplication app, string path, JsonObject json, string current)
    {
        var response = await app.PostJsonAsync(path, json, ClientHeaders(app, current));
        return response.StatusCode is 302 or 303
            ? (response.StatusCode, Visited(await app.GetAsync(response.Location!, ClientHeaders(app, current))))
            : (response.StatusCode, response);
    }

    /// <summary>InertiaPagesM11Tests.HomeLoginUploadLogout_WithoutADatabase</summary>
    [Fact]
    public async Task HomeLoginUploadLogout_WithoutADatabase()
    {
        await using var app = App();
        var home = (await app.GetAsync("/inertia")).AssertOk().AssertInertia(page => page.Component("Home").Url("/inertia")
            .Where("framework", "LaraNet").Where("hasPosts", false).WhereNull("auth.user").Etc());
        Assert.True(JsonNode.DeepEquals(PageFromHtml(home.Content), home.InertiaPage()));
        Assert.Equal(["errors", "auth", "locale", "translations"], home.InertiaPage()["sharedProps"]!.AsArray().Select(static n => (string)n!));
        app.WithInertia(home.InertiaPage()["version"]?.ToString()).WithoutAutomaticCsrfToken();

        Visited(await app.GetAsync("/inertia/login", ClientHeaders(app, "/inertia"))).AssertInertia(page => page.Component("Auth/Login").Etc());

        // Invalid: the form's own rules; then wrong credentials. Both redirect back with the first message per field.
        var (status, page) = await SubmitAsync(app, "/inertia/login", new JsonObject { ["email"] = "", ["password"] = "" }, "/inertia/login");
        Assert.Equal(302, status);
        page.AssertInertia(p => p.Component("Auth/Login")
            .Where("errors.email", "The email field is required.").Where("errors.password", "The password field is required.").Etc());
        (_, page) = await SubmitAsync(app, "/inertia/login", new JsonObject { ["email"] = "ada@laranet.dev", ["password"] = "wrong" }, "/inertia/login");
        page.AssertInertia(p => p.Where("errors.email", "These credentials do not match our records.").Etc());

        (status, page) = await SubmitAsync(app, "/inertia/login", new JsonObject { ["email"] = "ada@laranet.dev", ["password"] = "password" }, "/inertia/login");
        Assert.Equal(302, status);
        page.AssertInertia(p => p.Component("Home")
            .Where("auth.user.name", "Ada Lovelace").Has("errors", 0)
            .WhereFlash("status", "Welcome back, Ada Lovelace.").Etc());

        // A multipart upload answers the Show page directly (no redirect).
        (await app.PostMultipartAsync("/inertia/uploads", [new("note", "a note")], [TestFile.FromText("attachment", "hello.txt", "hello")], ClientHeaders(app, "/inertia")))
            .AssertOk().AssertInertia(p => p.Component("Uploads/Show")
                .Where("file.name", "hello.txt").Where("file.sha256", "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824").Etc());

        (status, page) = await SubmitAsync(app, "/inertia/logout", new JsonObject(), "/inertia");
        Assert.Equal(302, status);
        page.AssertInertia(p => p.WhereFlash("status", "You have been signed out.").WhereNull("auth.user").Etc());
        // Sign-out clears the encrypted history (the client drops its key), so Back cannot show a draft.
        Assert.True((bool)page.InertiaPage()["clearHistory"]!);
    }

    private static JsonObject PageFromHtml(string html)
    {
        const string open = "<script data-page=\"app\" type=\"application/json\">";
        var start = html.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, html);
        start += open.Length;
        return JsonNode.Parse(html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)])!.AsObject();
    }

    /// <summary>InertiaPagesM11Tests.ACsrfFailure_IsTheVueErrorPage_AndTheBladePagesAreUnchanged</summary>
    [Fact]
    public async Task ACsrfFailure_IsTheVueErrorPage_AndTheBladePagesAreUnchanged()
    {
        await using var app = App();
        (await app.GetAsync("/inertia/login")).AssertOk();
        app.WithoutAutomaticCsrfToken();

        (await app.WithHeader("X-Inertia", "true").PostJsonAsync("/inertia/login", new JsonObject { ["email"] = "a@b.c", ["password"] = "x" }, InertiaAccept))
            .AssertInertia(419, page => page.Component("Error").Where("status", 419).Etc());

        // The Blade pages do not run the Inertia middleware: same markup and error pages as before M11.
        app.WithoutInertia();
        (await app.GetAsync("/login")).AssertOk().AssertDontSee("data-page").AssertHeaderMissing("Vary");
        (await app.PostAsync("/login", [new("email", "a@b.c")])).AssertStatus(419).AssertContentType("text/html; charset=utf-8").AssertDontSee("data-page");
    }

    private static readonly KeyValuePair<string, string>[] InertiaAccept = [new("Accept", "text/html, application/xhtml+xml")];
}
