using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using LaraNet.Data;
using PoC.Data;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M10 browser contract: the publishing app's Blade-style views over Kestrel and PostgreSQL, driven the way a browser
/// drives them. Every page is parsed with AngleSharp; the test follows links by their text and submits forms by
/// reading their action, method, hidden fields (_token, _method) and current values out of the DOM, so a view that
/// loses a CSRF field, a method field, an old value or a link breaks this test. Covers sign-in, the post list, create
/// with validation errors and old input, edit (owner only, 403 otherwise), publish with a flash message, the 419, 403
/// and 404 pages, and sign-out.
/// </summary>
public sealed class BrowserContractM10Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    [Fact]
    public async Task PublishingFlow_ThroughTheRenderedPages()
    {
        await using var app = BrowserM9Tests.BuildSampleApp(connectionString: _schema.ConnectionString);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var ada = new PageBrowser(client);

        // Home, as a guest: the layout offers sign-in, no user, no sign-out form.
        var home = await ada.OpenAsync("/");
        Assert.Equal(HttpStatusCode.OK, ada.Status);
        Assert.Equal("LaraNet Publishing · LaraNet Publishing", home.Title);
        Assert.Null(home.QuerySelector("span.user"));
        Assert.Null(home.QuerySelector("form[action='/logout']"));

        // Sign in with a wrong password: back to the form, the error under the field, the email kept, the password not.
        var login = await ada.ClickAsync("Sign in");
        Assert.Equal("/login", ada.Path);
        Assert.Equal("Sign in", login.QuerySelector("main h1")!.TextContent);
        var failed = await ada.SubmitAsync(login.QuerySelector<IHtmlFormElement>("main form")!, ("email", "ada@laranet.dev"), ("password", "wrong"));
        Assert.Equal("/login", ada.Path);
        Assert.Equal("These credentials do not match our records.", failed.QuerySelector("p.error[data-field=email]")!.TextContent);
        Assert.Equal("ada@laranet.dev", Input(failed, "email").Value);
        Assert.Equal(string.Empty, Input(failed, "password").Value);
        Assert.DoesNotContain("wrong", ada.Body);

        // Signed in: the welcome flash, the author in the layout, a sign-out form with its own CSRF field.
        var posts = await ada.SubmitAsync(failed.QuerySelector<IHtmlFormElement>("main form")!, ("password", SessionPassword));
        Assert.Equal("/posts", ada.Path);
        Assert.Equal("Welcome back, Ada Lovelace.", Flash(posts));
        var user = posts.QuerySelector("nav span.user")!;
        Assert.Equal(("1", "Ada Lovelace"), (user.GetAttribute("data-user-id"), user.TextContent));
        Assert.NotNull(posts.QuerySelector("nav form[action='/logout'] input[name=_token]"));
        Assert.Equal(20, posts.QuerySelectorAll("ul.published li").Length);
        Assert.Equal("Seeded Post 100 by Ada Lovelace", posts.QuerySelector("ul.published li")!.TextContent);
        var draftLinks = posts.QuerySelectorAll<IHtmlAnchorElement>("ul.drafts a").Select(static a => a.GetAttribute("href")).ToArray();
        Assert.NotEmpty(draftLinks);
        Assert.All(draftLinks, href => Assert.Matches("^/posts/[a-z0-9-]+/edit$", href));

        // The flash lasts one request.
        posts = await ada.OpenAsync("/posts");
        Assert.Null(Flash(posts));

        // ?size= picks how many published posts the list shows: 1 to 100, else 20 (the M10 page benchmark uses 10 and 100).
        Assert.Equal(10, (await ada.OpenAsync("/posts?size=10")).QuerySelectorAll("ul.published li").Length);
        Assert.Equal(100, (await ada.OpenAsync("/posts?size=100")).QuerySelectorAll("ul.published li").Length);
        Assert.Equal(20, (await ada.OpenAsync("/posts?size=101")).QuerySelectorAll("ul.published li").Length);
        Assert.Equal(20, (await ada.OpenAsync("/posts?size=-1")).QuerySelectorAll("ul.published li").Length);

        // Create with invalid fields: redirected back to the form, one message per field, the old input in the fields.
        var create = await ada.ClickAsync("New draft");
        Assert.Equal("/posts/create", ada.Path);
        var invalid = await ada.SubmitAsync(create.QuerySelector<IHtmlFormElement>("main form")!,
            ("slug", "Not A Slug"), ("title", "Kept <title>"), ("body", "Kept <body>"));
        Assert.Equal("/posts/create", ada.Path);
        Assert.NotNull(invalid.QuerySelector("p.error[data-field=slug]"));
        Assert.Equal("Not A Slug", Input(invalid, "slug").Value);
        Assert.Equal("Kept <title>", Input(invalid, "title").Value);
        Assert.Equal("Kept <body>", invalid.QuerySelector<IHtmlTextAreaElement>("textarea[name=body]")!.Value);
        Assert.Null(invalid.QuerySelector("p.error[data-field=title]"));

        // Valid: the edit page of the new draft, with the flash, a PUT form and a publish form.
        var edit = await ada.SubmitAsync(invalid.QuerySelector<IHtmlFormElement>("main form")!, ("slug", "m10-contract"), ("title", "Contract <draft>"), ("body", "First"));
        Assert.Equal("/posts/m10-contract/edit", ada.Path);
        Assert.Equal("Draft created.", Flash(edit));
        var update = edit.QuerySelector<IHtmlFormElement>("form[action='/posts/m10-contract']")!;
        Assert.Equal("PUT", update.QuerySelector<IHtmlInputElement>("input[name=_method]")!.Value);
        Assert.Equal("Contract <draft>", Input(edit, "title").Value);

        // Save with an empty title: nothing saved, the error, and the submitted body instead of the stored one.
        var rejected = await ada.SubmitAsync(update, ("title", " "), ("body", "Second"));
        Assert.Equal("/posts/m10-contract/edit", ada.Path);
        Assert.NotNull(rejected.QuerySelector("p.error[data-field=title]"));
        Assert.Equal("Second", rejected.QuerySelector<IHtmlTextAreaElement>("textarea[name=body]")!.Value);
        var saved = await ada.SubmitAsync(rejected.QuerySelector<IHtmlFormElement>("form[action='/posts/m10-contract']")!, ("title", "Edited"));
        Assert.Equal("Draft saved.", Flash(saved));
        Assert.Equal("Edited", Input(saved, "title").Value);
        Assert.Equal("Second", saved.QuerySelector<IHtmlTextAreaElement>("textarea[name=body]")!.Value);

        // Another author: the edit page and the forms are 403 pages; a missing post is the 404 page.
        var grace = new PageBrowser(client);
        var graceLogin = await grace.OpenAsync("/login");
        await grace.SubmitAsync(graceLogin.QuerySelector<IHtmlFormElement>("main form")!, ("email", "grace@laranet.dev"), ("password", SessionPassword));
        var forbidden = await grace.OpenAsync("/posts/m10-contract/edit");
        Assert.Equal(HttpStatusCode.Forbidden, grace.Status);
        Assert.Equal("403 | Forbidden", forbidden.QuerySelector("h1")!.TextContent);
        Assert.Equal("Only the post author can edit this draft.", forbidden.QuerySelector("main p")!.TextContent);
        Assert.Null(forbidden.QuerySelector("form"));
        var missing = await grace.OpenAsync("/posts/no-such-post/edit");
        Assert.Equal(HttpStatusCode.NotFound, grace.Status);
        Assert.Equal("404 | Not Found", missing.QuerySelector("h1")!.TextContent);
        var unknown = await grace.OpenAsync("/no/such/page");
        Assert.Equal(HttpStatusCode.NotFound, grace.Status);
        Assert.Equal("404 | Not Found", unknown.QuerySelector("h1")!.TextContent);
        // Grace replays Ada's publish form with her own session and token: still 403.
        await grace.OpenAsync("/posts");
        await grace.SubmitAsync(saved.QuerySelector<IHtmlFormElement>("form[action='/posts/m10-contract/publish']")!, tokenFromThisBrowser: true);
        Assert.Equal(HttpStatusCode.Forbidden, grace.Status);

        // A form whose token no longer matches (Ada's page, submitted with Grace's cookies) is 419.
        var expired = await grace.SubmitAsync(saved.QuerySelector<IHtmlFormElement>("form[action='/posts/m10-contract/publish']")!);
        Assert.Equal((HttpStatusCode)419, grace.Status);
        Assert.Equal("419 | Page Expired", expired.QuerySelector("h1")!.TextContent);

        // Publish: the flash on the post list, the post among the published, no longer among the drafts.
        var published = await ada.SubmitAsync(saved.QuerySelector<IHtmlFormElement>("form[action='/posts/m10-contract/publish']")!);
        Assert.Equal("/posts", ada.Path);
        Assert.Equal("Published \"Edited\".", Flash(published));
        Assert.Contains("Edited by Ada Lovelace", published.QuerySelectorAll("ul.published li").Select(static li => li.TextContent));
        Assert.DoesNotContain("/posts/m10-contract/edit", published.QuerySelectorAll<IHtmlAnchorElement>("ul.drafts a").Select(static a => a.GetAttribute("href")));
        var conflict = await ada.OpenAsync("/posts/m10-contract/edit");
        Assert.Equal(HttpStatusCode.Conflict, ada.Status);
        Assert.Equal("Published posts cannot be edited.", conflict.QuerySelector("main p")!.TextContent);

        // Sign out from the layout's form: the flash, the guest layout, and the draft pages send the browser to sign in.
        var signedOut = await ada.SubmitAsync((await ada.OpenAsync("/posts")).QuerySelector<IHtmlFormElement>("nav form[action='/logout']")!);
        Assert.Equal("/", ada.Path);
        Assert.Equal("You have been signed out.", Flash(signedOut));
        Assert.Null(signedOut.QuerySelector("span.user"));
        Assert.NotNull(signedOut.QuerySelectorAll<IHtmlAnchorElement>("nav a").FirstOrDefault(static a => a.TextContent == "Sign in"));
        await ada.OpenAsync("/posts/create");
        Assert.Equal("/login", ada.Path);
    }

    private const string SessionPassword = "password";

    private static IHtmlInputElement Input(IDocument page, string name) => page.QuerySelector<IHtmlInputElement>($"main input[name={name}]")!;

    private static string? Flash(IDocument page) => page.QuerySelector("main p.flash[role=status]")?.TextContent;

    /// <summary>
    /// A browser over <see cref="Browser"/>'s cookie handling: parses each page, follows redirects with GET, sends
    /// the current page as the Referer, and submits forms from their DOM.
    /// </summary>
    private sealed class PageBrowser(HttpClient client)
    {
        private static readonly HtmlParser Parser = new();
        private readonly Browser _browser = new(client);

        public string Path { get; private set; } = "/";
        public HttpStatusCode Status { get; private set; }
        public string Body => _browser.LastBody ?? string.Empty;
        public IDocument Page { get; private set; } = Parser.ParseDocument(string.Empty);

        public Task<IDocument> OpenAsync(string path) => SendAsync(new HttpRequestMessage(HttpMethod.Get, path));

        /// <summary>Follows the first link in the page whose text is <paramref name="text"/>.</summary>
        public Task<IDocument> ClickAsync(string text)
        {
            var link = Page.QuerySelectorAll<IHtmlAnchorElement>("a").FirstOrDefault(a => a.TextContent.Trim() == text)
                ?? throw new Xunit.Sdk.XunitException($"No link '{text}' on {Path}");
            return OpenAsync(link.GetAttribute("href")!);
        }

        /// <summary>
        /// Submits <paramref name="form"/> with its own fields (inputs and textareas, hidden ones included), changed by
        /// <paramref name="values"/>. The form may come from another browser's page; then its _token is that page's,
        /// unless <paramref name="tokenFromThisBrowser"/> takes the token of this browser's current page.
        /// </summary>
        public Task<IDocument> SubmitAsync(IHtmlFormElement form, params (string Name, string Value)[] values)
            => SubmitAsync(form, tokenFromThisBrowser: false, values);

        public Task<IDocument> SubmitAsync(IHtmlFormElement form, bool tokenFromThisBrowser, params (string Name, string Value)[] values)
        {
            var fields = new List<KeyValuePair<string, string>>();
            foreach (var element in form.QuerySelectorAll("input[name], textarea[name]"))
            {
                var name = element.GetAttribute("name")!;
                var value = element switch
                {
                    IHtmlInputElement input => input.Value,
                    IHtmlTextAreaElement area => area.Value,
                    _ => string.Empty,
                };
                if (name == "_token" && tokenFromThisBrowser)
                    value = Page.QuerySelector<IHtmlInputElement>("input[name=_token]")!.Value;
                fields.Add(new(name, value));
            }
            foreach (var (name, value) in values)
            {
                var index = fields.FindIndex(f => f.Key == name);
                Assert.True(index >= 0, $"The form posting to {form.GetAttribute("action")} has no field '{name}'");
                fields[index] = new(name, value);
            }
            Assert.Equal("post", form.GetAttribute("method"));
            return SendAsync(new HttpRequestMessage(HttpMethod.Post, form.GetAttribute("action")) { Content = new FormUrlEncodedContent(fields) });
        }

        private async Task<IDocument> SendAsync(HttpRequestMessage message)
        {
            message.Headers.Referrer = new Uri(client.BaseAddress!, Path);
            var response = await _browser.SendAsync(message);
            for (var i = 0; i < 5 && (int)response.StatusCode is >= 300 and < 400; i++)
            {
                var location = response.Headers.Location!.OriginalString;
                response.Dispose();
                response = await _browser.SendAsync(new HttpRequestMessage(HttpMethod.Get, location));
            }
            Path = response.RequestMessage!.RequestUri!.AbsolutePath;
            Status = response.StatusCode;
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            response.Dispose();
            Page = Parser.ParseDocument(Body);
            return Page;
        }
    }
}
