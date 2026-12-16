using System.Text.Json.Nodes;
using LaraNet.Core.Web;
using LaraNet.Data;
using LaraNet.Testing;
using LaraNet.Testing.Database;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Testing.Adoption;

/// <summary>
/// M19 adoption: the PostgreSQL draft pages and session store of <see cref="BrowserM9DatabaseTests"/> rewritten with
/// the testing helpers: <see cref="RefreshDatabase"/> instead of a hand-made schema, database assertions instead of
/// hand-written SQL, and one <see cref="TestApplication"/> per browser. Form posts carry the token the page rendered,
/// as the original's browser posts them (<see cref="RenderedTokenForms"/>).
/// </summary>
public sealed class DraftPagesAdoptionM19Tests(PublishingDatabase fixture) : IClassFixture<PublishingDatabase>, IAsyncLifetime
{
    private RefreshDatabase Db => fixture.Database;

    public Task InitializeAsync() => Db.RefreshAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private TestApplication App() => TestApplication.Create(M19Apps.Sample(connectionString: Db.ConnectionString), M19Apps.Options);

    private Task PostIs(string slug, string title, string body, string status)
        => Db.AssertDatabaseHas("posts", ("slug", slug), ("title", title), ("body", body), ("status", status));

    /// <summary>BrowserM9DatabaseTests.DraftPages_CreateEditPublish_WithValidationRedirectsPoliciesAndNamedRoutes</summary>
    [Fact]
    public async Task DraftPages_CreateEditPublish_WithValidationRedirectsPoliciesAndNamedRoutes()
    {
        await using var ada = App();
        Assert.IsType<PostgresSessionStore>(ada.Services.GetRequiredService<ISessionStore>());

        // Every form post carries the _token the last page rendered, as the original's browser posts it.
        var adaPages = new RenderedTokenForms(ada);

        // Anonymous: the create page sends the browser to sign in, then back to where it was going.
        (await adaPages.GetAsync("/posts/create")).AssertRedirect("/login");
        (await adaPages.LoginAsync()).AssertRedirect("/posts/create");
        await adaPages.GetAsync("/posts/create");

        // Invalid fields: back to the form with the same messages the JSON API returns, and the old input.
        ada.From("/posts/create");
        (await adaPages.PostFormAsync("/posts", [new("slug", "Not A Slug"), new("title", "Kept title"), new("body", "Kept <body>")])).AssertRedirect("/posts/create");
        ada.WithoutHeader("Referer");
        var form = await adaPages.GetAsync("/posts/create");
        // The original's API call has no cookies.
        await using var anonymous = TestApplication.For(ada.Application);
        var apiSlugError = (await anonymous.PostJsonAsync("/api/v1/posts", new JsonObject { ["slug"] = "Not A Slug", ["title"] = "Kept title", ["body"] = "Kept <body>" }))
            .Json("errors.slug.0")!.GetValue<string>();
        form.AssertSee(apiSlugError).AssertSee("value=\"Kept title\"", escape: false).AssertSee("Kept &lt;body&gt;</textarea>", escape: false);

        // A duplicate slug (the unique constraint) goes back too.
        ada.From("/posts/create");
        (await adaPages.PostFormAsync("/posts", [new("slug", "draft-welcome"), new("title", "Dup"), new("body", "")])).AssertRedirect("/posts/create");
        ada.WithoutHeader("Referer");
        (await adaPages.GetAsync("/posts/create")).AssertSee("That slug is already taken.");

        // Created: redirect to the named edit route with a flash.
        (await adaPages.PostFormAsync("/posts", [new("slug", "m9-browser-draft"), new("title", "From the browser"), new("body", "First")])).AssertRedirect("/posts/m9-browser-draft/edit");
        (await adaPages.GetAsync("/posts/m9-browser-draft/edit")).AssertSee("Draft created.").AssertSee("name=\"_method\" value=\"PUT\"", escape: false);
        await PostIs("m9-browser-draft", "From the browser", "First", PostStatus.Draft);

        // Update through _method=PUT: invalid first (nothing written), then valid.
        ada.From("/posts/m9-browser-draft/edit");
        (await adaPages.PostFormAsync("/posts/m9-browser-draft", [new("_method", "PUT"), new("title", " "), new("body", "Second")])).AssertRedirect("/posts/m9-browser-draft/edit");
        ada.WithoutHeader("Referer");
        (await adaPages.GetAsync("/posts/m9-browser-draft/edit")).AssertSee("data-field=\"title\"", escape: false).AssertSee("Second</textarea>", escape: false); // old input wins
        await PostIs("m9-browser-draft", "From the browser", "First", PostStatus.Draft);
        (await adaPages.PostFormAsync("/posts/m9-browser-draft", [new("_method", "PUT"), new("title", "Edited"), new("body", "Second")])).AssertRedirect("/posts/m9-browser-draft/edit");
        (await adaPages.GetAsync("/posts/m9-browser-draft/edit")).AssertSee("Draft saved.");
        await PostIs("m9-browser-draft", "Edited", "Second", PostStatus.Draft);

        // Another author: the same DraftEditPolicy as the API, as HTML pages. Nothing is written.
        await using var grace = TestApplication.For(ada.Application);
        var gracePages = new RenderedTokenForms(grace);
        await gracePages.LoginAsync("grace@laranet.dev");
        await gracePages.GetAsync("/posts");
        (await gracePages.GetAsync("/posts/m9-browser-draft/edit")).AssertForbidden().AssertSee("Only the post author can edit this draft.");
        await gracePages.GetAsync("/posts/create");
        (await gracePages.PostFormAsync("/posts/m9-browser-draft", [new("_method", "PUT"), new("title", "Hijacked"), new("body", "x")])).AssertForbidden();
        await gracePages.GetAsync("/posts/create");
        (await gracePages.PostFormAsync("/posts/m9-browser-draft/publish")).AssertForbidden();
        await PostIs("m9-browser-draft", "Edited", "Second", PostStatus.Draft);
        (await gracePages.GetAsync("/posts/no-such-post/edit")).AssertNotFound().AssertSee("404 | Not Found");

        // Publish: flash on the named index route; the published post can no longer be edited (409 page).
        await adaPages.GetAsync("/posts/m9-browser-draft/edit");
        (await adaPages.PostFormAsync("/posts/m9-browser-draft/publish")).AssertRedirect("/posts");
        (await adaPages.GetAsync("/posts")).AssertSee("Published \"Edited\".").AssertSee("<li>Edited by Ada Lovelace</li>", escape: false);
        await PostIs("m9-browser-draft", "Edited", "Second", PostStatus.Published);
        (await adaPages.GetAsync("/posts/m9-browser-draft/edit")).AssertStatus(409).AssertSee("Published posts cannot be edited.");

        // The JSON API is untouched by all of this: Bearer auth, JSON errors, no cookies.
        await using var api = TestApplication.For(ada.Application);
        var token = ada.Services.GetRequiredService<AuthorTokenAuthenticator>().CreateToken(1);
        (await api.WithToken(token).PutJsonAsync("/api/v1/posts/draft-welcome", new JsonObject { ["title"] = "Via API", ["body"] = "b" }))
            .AssertOk().AssertHeaderMissing("Set-Cookie");
        (await api.WithoutToken().PutJsonAsync("/api/v1/posts/draft-welcome", new JsonObject { ["title"] = "x", ["body"] = "b" }))
            .AssertUnauthorized().AssertContent("""{"error":"Authentication required."}""");
        // A session cookie does not authenticate the API.
        (await ada.PutJsonAsync("/api/v1/posts/draft-welcome", new JsonObject { ["title"] = "x", ["body"] = "b" })).AssertUnauthorized();
    }

    /// <summary>BrowserM9DatabaseTests.PostgresSessions_LogoutAndLoginRevokeOldIdsOnTheServer</summary>
    [Fact]
    public async Task PostgresSessions_LogoutAndLoginRevokeOldIdsOnTheServer()
    {
        await using var attacker = App();
        var protector = attacker.Services.GetRequiredService<CookieProtector>();
        string Id(TestApplication browser) => protector.TryDecrypt("laranet_session", browser.Cookies["laranet_session"], out var id) ? id : throw new InvalidOperationException();

        // Session fixation: the planted pre-login ID is deleted at login; the attacker's cookie now gets a fresh session.
        await attacker.GetAsync("/login");
        var plantedId = Id(attacker);
        await using var victim = TestApplication.For(attacker.Application);
        foreach (var (name, value) in attacker.Cookies)
            victim.WithUnencryptedCookie(name, value);
        var victimPages = new RenderedTokenForms(victim);
        await victimPages.LoginAsync();
        Assert.NotEqual(plantedId, Id(victim));
        (await attacker.GetAsync("/")).AssertDontSee("data-user-id");
        Assert.NotEqual(plantedId, Id(attacker));

        // Logout revokes: a copy of the signed-in cookie is useless afterwards (unlike the cookie store).
        (await victimPages.GetAsync("/")).AssertSee("data-user-id=\"1\"", escape: false);
        var stolen = victim.Cookies["laranet_session"];
        var rowsBefore = await Db.Assertions.CountAsync("laranet_sessions");
        await victimPages.PostFormAsync("/logout");
        await using var thief = TestApplication.For(attacker.Application);
        (await thief.WithUnencryptedCookie("laranet_session", stolen).GetAsync("/")).AssertDontSee("data-user-id");
        Assert.True(await Db.Assertions.CountAsync("laranet_sessions") <= rowsBefore + 1); // the logged-in row was deleted; the thief got one new row

        // An ID the server never issued, even correctly encrypted, is never adopted.
        var forgedId = Session.NewId();
        await using var forger = TestApplication.For(attacker.Application);
        await forger.WithCookie("laranet_session", forgedId).GetAsync("/");
        Assert.NotEqual(forgedId, Id(forger));
        // Nor is a malformed one sent to the database.
        (await forger.WithCookie("laranet_session", "' OR 1=1 --").GetAsync("/")).AssertOk();
    }
}
