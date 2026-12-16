extern alias Sample;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using PoC.Data;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M11: the publishing app's Vue pages under /inertia, over HTTP as the Inertia client drives them: the first visit
/// renders the root view, later visits are JSON, forms post JSON with the XSRF cookie, and redirects follow.
/// </summary>
public sealed class InertiaPagesM11Tests : IAsyncLifetime
{
    private PostTestSchema? _schema;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_schema is not null)
            await _schema.DisposeAsync();
    }

    /// <summary>The sample app with Vite pointed at a dev server, so the root view needs no built manifest.</summary>
    internal static Application BuildApp(string? connectionString = null)
        => BrowserM9Tests.BuildSampleApp(
            connectionString: connectionString,
            services: s => s.AddVite(new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:5173" }));

    /// <summary>An Inertia client: X-Inertia visits with the page's version, and the XSRF cookie as a header.</summary>
    internal sealed class InertiaClient(Browser browser, HttpClient client)
    {
        public string Version { get; private set; } = "";

        /// <summary>The page the browser shows, sent as the Referer like the browser's XHR does.</summary>
        public string? Current { get; private set; }
        public Browser Browser => browser;

        public async Task<JsonObject> FirstVisitAsync(string path)
        {
            using var response = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = browser.LastBody!;
            const string open = "<script data-page=\"app\" type=\"application/json\">";
            var start = html.IndexOf(open, StringComparison.Ordinal) + open.Length;
            var page = JsonNode.Parse(html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)])!.AsObject();
            Version = (string?)page["version"] ?? "";
            Current = path;
            return page;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null, params (string, string)[] headers)
            => await browser.SendAsync(new HttpRequestMessage(method, path) { Content = content }, m =>
            {
                m.Headers.TryAddWithoutValidation("X-Inertia", "true");
                m.Headers.TryAddWithoutValidation("X-Inertia-Version", Version);
                m.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                if (Current is not null)
                    m.Headers.Referrer = new Uri(client.BaseAddress!, Current);
                if (browser.Cookie("XSRF-TOKEN") is { } token)
                    m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", WebUtility.UrlDecode(token));
                foreach (var (name, value) in headers)
                    m.Headers.TryAddWithoutValidation(name, value);
            });

        public async Task<JsonObject> VisitAsync(string path, params (string, string)[] headers)
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, headers);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {browser.LastBody}");
            var page = JsonNode.Parse(browser.LastBody!)!.AsObject();
            if (!headers.Any(static h => h.Item1 == "X-Inertia-Partial-Component"))
                Current = (string?)page["url"];
            return page;
        }

        /// <summary>Submits JSON like useForm, then follows the redirect as the client does (GET, same headers).</summary>
        public async Task<(HttpStatusCode Status, JsonObject? Page)> SubmitAsync(HttpMethod method, string path, string json)
        {
            using var response = await SendAsync(method, path, new StringContent(json, Encoding.UTF8, "application/json"));
            if ((int)response.StatusCode is 302 or 303)
                return (response.StatusCode, await VisitAsync(response.Headers.Location!.OriginalString));
            return (response.StatusCode, response.Content.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(browser.LastBody!)!.AsObject() : null);
        }
    }

    [Fact]
    public async Task HomeLoginUploadLogout_WithoutADatabase()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var inertia = new InertiaClient(new Browser(client), client);

        var home = await inertia.FirstVisitAsync("/inertia");
        Assert.Equal("Home", (string?)home["component"]);
        Assert.Equal("/inertia", (string?)home["url"]);
        Assert.Equal("LaraNet", (string?)home["props"]!["framework"]);
        Assert.False((bool)home["props"]!["hasPosts"]!);
        Assert.Null((JsonNode?)home["props"]!["auth"]!["user"]);
        Assert.Equal(["errors", "auth", "locale", "translations"], home["sharedProps"]!.AsArray().Select(static n => (string)n!));

        Assert.Equal("Auth/Login", (string?)(await inertia.VisitAsync("/inertia/login"))["component"]);

        // Invalid: the form's own rules; then wrong credentials. Both redirect back with the first message per field.
        var (status, page) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/login", """{"email":"","password":""}""");
        Assert.Equal(HttpStatusCode.Found, status);
        Assert.Equal("Auth/Login", (string?)page!["component"]);
        Assert.Equal("The email field is required.", (string?)page["props"]!["errors"]!["email"]);
        Assert.Equal("The password field is required.", (string?)page["props"]!["errors"]!["password"]);
        (_, page) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/login", """{"email":"ada@laranet.dev","password":"wrong"}""");
        Assert.Equal("These credentials do not match our records.", (string?)page!["props"]!["errors"]!["email"]);

        (status, page) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/login", """{"email":"ada@laranet.dev","password":"password"}""");
        Assert.Equal(HttpStatusCode.Found, status);
        Assert.Equal("Home", (string?)page!["component"]);
        Assert.Equal("Ada Lovelace", (string?)page["props"]!["auth"]!["user"]!["name"]);
        Assert.StartsWith("Welcome back, Ada", (string?)page["flash"]!["status"]);
        Assert.Empty(page["props"]!["errors"]!.AsObject());

        // A multipart upload answers the Show page directly (no redirect).
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent("hello"u8.ToArray()), "attachment", "hello.txt");
            form.Add(new StringContent("a note"), "note");
            using var upload = await inertia.SendAsync(HttpMethod.Post, "/inertia/uploads", form);
            Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
            var shown = JsonNode.Parse(inertia.Browser.LastBody!)!;
            Assert.Equal("Uploads/Show", (string?)shown["component"]);
            Assert.Equal("hello.txt", (string?)shown["props"]!["file"]!["name"]);
            Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", (string?)shown["props"]!["file"]!["sha256"]);
        }

        (status, page) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/logout", "{}");
        Assert.Equal(HttpStatusCode.Found, status);
        Assert.Equal("You have been signed out.", (string?)page!["flash"]!["status"]);
        Assert.Null((JsonNode?)page["props"]!["auth"]!["user"]);
        // Sign-out clears the encrypted history (the client drops its key), so Back cannot show a draft.
        Assert.True((bool)page["clearHistory"]!);
    }

    [Fact]
    public async Task ACsrfFailure_IsTheVueErrorPage_AndTheBladePagesAreUnchanged()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        var inertia = new InertiaClient(browser, client);
        await inertia.FirstVisitAsync("/inertia/login");

        using (var expired = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/inertia/login")
        {
            Content = new StringContent("""{"email":"a@b.c","password":"x"}""", Encoding.UTF8, "application/json")
        }, m => m.Headers.TryAddWithoutValidation("X-Inertia", "true")))
        {
            Assert.Equal((HttpStatusCode)419, expired.StatusCode);
            var page = JsonNode.Parse(browser.LastBody!)!;
            Assert.Equal("Error", (string?)page["component"]);
            Assert.Equal(419, (int)page["props"]!["status"]!);
        }

        // The Blade pages do not run the Inertia middleware: same markup and error pages as before M11.
        using (var blade = await browser.GetAsync("/login"))
        {
            Assert.Equal(HttpStatusCode.OK, blade.StatusCode);
            Assert.DoesNotContain("data-page", browser.LastBody);
            Assert.DoesNotContain("X-Inertia", blade.Headers.Vary);
        }
        using (var bladeExpired = await browser.PostFormAsync("/login", [new("email", "a@b.c")], withToken: false))
        {
            Assert.Equal((HttpStatusCode)419, bladeExpired.StatusCode);
            Assert.Equal("text/html", bladeExpired.Content.Headers.ContentType!.MediaType);
            Assert.DoesNotContain("data-page", browser.LastBody);
        }
    }

    [Fact]
    public async Task PostsPages_ScrollDeferOncePollPrecognitionAndEncryptedHistory()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
        await using var app = BuildApp(_schema.ConnectionString);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var inertia = new InertiaClient(new Browser(client), client);

        // A guest is sent to the Vue sign-in page, then back to where it was going.
        await inertia.FirstVisitAsync("/inertia");
        using (var guarded = await inertia.SendAsync(HttpMethod.Get, "/inertia/posts/create"))
        {
            Assert.Equal(HttpStatusCode.Found, guarded.StatusCode);
            Assert.Equal("/inertia/login", guarded.Headers.Location!.OriginalString);
        }
        var (_, afterLogin) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/login", """{"email":"ada@laranet.dev","password":"password"}""");
        Assert.Equal("Posts/Create", (string?)afterLogin!["component"]);

        // The index: a scroll page, a deferred group, a once prop and the polled stats.
        var index = await inertia.VisitAsync("/inertia/posts");
        Assert.Equal("Posts/Index", (string?)index["component"]);
        Assert.Equal(["errors", "auth", "locale", "translations", "published", "authors", "stats"], index["props"]!.AsObject().Select(static p => p.Key));
        Assert.Equal(["drafts"], index["deferredProps"]!["default"]!.AsArray().Select(static n => (string)n!));
        Assert.Equal(["published.data"], index["mergeProps"]!.AsArray().Select(static n => (string)n!));
        var scroll = index["scrollProps"]!["published"]!;
        Assert.Equal(1, (int)scroll["currentPage"]!);
        Assert.Equal("authors", (string?)index["onceProps"]!["authors"]!["prop"]);
        var firstPage = index["props"]!["published"]!["data"]!.AsArray();
        Assert.True(firstPage.Count <= 10);

        if (scroll["nextPage"] is { } next)
        {
            var more = await inertia.VisitAsync($"/inertia/posts?page={(int)next}",
                ("X-Inertia-Partial-Component", "Posts/Index"), ("X-Inertia-Partial-Data", "published"),
                ("X-Inertia-Infinite-Scroll-Merge-Intent", "append"), ("X-Inertia-Except-Once-Props", "authors"));
            Assert.Equal(["errors", "published"], more["props"]!.AsObject().Select(static p => p.Key));
            Assert.Equal((int)next, (int)more["scrollProps"]!["published"]!["currentPage"]!);
        }

        var deferred = await inertia.VisitAsync("/inertia/posts", ("X-Inertia-Partial-Component", "Posts/Index"), ("X-Inertia-Partial-Data", "drafts"));
        Assert.NotNull(deferred["props"]!["drafts"]!.AsArray());
        var polled = await inertia.VisitAsync("/inertia/posts", ("X-Inertia-Partial-Component", "Posts/Index"), ("X-Inertia-Partial-Data", "stats"));
        Assert.Equal(["errors", "stats"], polled["props"]!.AsObject().Select(static p => p.Key));

        // Precognition on the create form: validation without the action, as useForm's validate() sends it.
        using (var precognitive = await inertia.SendAsync(HttpMethod.Post, "/inertia/posts",
            new StringContent("""{"slug":"Not A Slug","title":"","body":"x"}""", Encoding.UTF8, "application/json"),
            ("Precognition", "true"), ("Precognition-Validate-Only", "slug"), ("Accept", "application/json")))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, precognitive.StatusCode);
            Assert.Equal("true", Assert.Single(precognitive.Headers.GetValues("Precognition")));
            Assert.Equal(["slug"], JsonNode.Parse(inertia.Browser.LastBody!)!["errors"]!.AsObject().Select(static p => p.Key));
        }
        using (var valid = await inertia.SendAsync(HttpMethod.Post, "/inertia/posts",
            new StringContent("""{"slug":"inertia-draft","title":"T","body":"B"}""", Encoding.UTF8, "application/json"),
            ("Precognition", "true"), ("Accept", "application/json")))
            Assert.Equal(HttpStatusCode.NoContent, valid.StatusCode);

        // Create, edit (encrypted history), update (303 after PUT), publish.
        var (created, edit) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/posts", """{"slug":"inertia-draft","title":"From Vue","body":"Body"}""");
        Assert.Equal(HttpStatusCode.Found, created);
        Assert.Equal("Posts/Edit", (string?)edit!["component"]);
        Assert.Equal("/inertia/posts/inertia-draft/edit", (string?)edit["url"]);
        Assert.True((bool)edit["encryptHistory"]!);
        Assert.Equal("Draft created.", (string?)edit["flash"]!["status"]);
        Assert.True((bool)edit["props"]!["canPublish"]!);

        var (updated, saved) = await inertia.SubmitAsync(HttpMethod.Put, "/inertia/posts/inertia-draft", """{"title":"","body":"Body"}""");
        Assert.Equal(HttpStatusCode.SeeOther, updated);
        Assert.Equal("A title is required.", (string?)saved!["props"]!["errors"]!["title"]);
        (updated, saved) = await inertia.SubmitAsync(HttpMethod.Put, "/inertia/posts/inertia-draft", """{"title":"Renamed","body":"Body"}""");
        Assert.Equal(HttpStatusCode.SeeOther, updated);
        Assert.Equal("Renamed", (string?)saved!["props"]!["post"]!["title"]);
        Assert.Equal("Draft saved.", (string?)saved["flash"]!["status"]);

        var (published, list) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/posts/inertia-draft/publish", "{}");
        Assert.Equal(HttpStatusCode.Found, published);
        Assert.Equal("Posts/Index", (string?)list!["component"]);
        Assert.Equal("Published \"Renamed\".", (string?)list["flash"]!["status"]);

        // Another author's draft is forbidden: the Vue error page with the policy's 403.
        var grace = new InertiaClient(new Browser(client), client);
        await grace.FirstVisitAsync("/inertia/login");
        await grace.SubmitAsync(HttpMethod.Post, "/inertia/login", """{"email":"grace@laranet.dev","password":"password"}""");
        using (var forbidden = await grace.SendAsync(HttpMethod.Get, "/inertia/posts/inertia-draft/edit"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("Error", (string?)JsonNode.Parse(grace.Browser.LastBody!)!["component"]);
        }
    }
}
