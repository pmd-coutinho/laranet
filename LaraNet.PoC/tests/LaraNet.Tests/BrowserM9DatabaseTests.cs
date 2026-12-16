extern alias Sample;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using LaraNet.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PoC.Data;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M9 on the PostgreSQL host: the draft pages (forms, CSRF, redirects, [CurrentUser] and [Can] with a session user)
/// and the PostgreSQL session store, where logout and regeneration revoke old IDs on the server.
/// </summary>
public sealed class BrowserM9DatabaseTests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private Application BuildApp(Action<LaraNet.Core.Routing.IRouter>? routes = null)
        => BrowserM9Tests.BuildSampleApp(connectionString: _schema.ConnectionString, routes: routes);

    private async Task<long> SessionRowsAsync()
    {
        await using var connection = new NpgsqlConnection(_schema.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM laranet_sessions", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(string Title, string Body, string Status)> PostAsync(string slug)
    {
        await using var connection = new NpgsqlConnection(_schema.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT title, body, status FROM posts WHERE slug = @slug", connection);
        command.Parameters.AddWithValue("slug", slug);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), slug);
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    [Fact]
    public async Task DraftPages_CreateEditPublish_WithValidationRedirectsPoliciesAndNamedRoutes()
    {
        await using var app = BuildApp();
        Assert.IsType<PostgresSessionStore>(app.Services.GetRequiredService<ISessionStore>());
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var ada = new Browser(client);

        // Anonymous: the create page sends the browser to sign in, then back to where it was going.
        using (var guarded = await ada.GetAsync("/posts/create"))
            Assert.Equal("/login", guarded.Headers.Location!.OriginalString);
        using (var login = await BrowserM9Tests.LoginAsync(ada))
            Assert.Equal("/posts/create", login.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts/create");

        // Invalid fields: back to the form with the same messages the JSON API returns, and the old input.
        using (var invalid = await ada.PostFormAsync("/posts", [new("slug", "Not A Slug"), new("title", "Kept title"), new("body", "Kept <body>")], configure: RefererTo(host, "/posts/create")))
            Assert.Equal("/posts/create", invalid.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts/create");
        using (var api = await client.PostAsync("/api/v1/posts", new StringContent("""{"slug":"Not A Slug","title":"Kept title","body":"Kept <body>"}""", Encoding.UTF8, "application/json")))
        {
            var apiSlugError = System.Text.Json.JsonDocument.Parse(await api.Content.ReadAsStringAsync()).RootElement.GetProperty("errors").GetProperty("slug")[0].GetString()!;
            Assert.Contains(Html.Encode(apiSlugError), ada.LastBody);
        }
        Assert.Contains("value=\"Kept title\"", ada.LastBody);
        Assert.Contains("Kept &lt;body&gt;</textarea>", ada.LastBody);

        // A duplicate slug (the unique constraint) goes back too.
        using (var duplicate = await ada.PostFormAsync("/posts", [new("slug", "draft-welcome"), new("title", "Dup"), new("body", "")], configure: RefererTo(host, "/posts/create")))
            Assert.Equal("/posts/create", duplicate.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts/create");
        Assert.Contains("That slug is already taken.", ada.LastBody);

        // Created: redirect to the named edit route with a flash.
        using (var created = await ada.PostFormAsync("/posts", [new("slug", "m9-browser-draft"), new("title", "From the browser"), new("body", "First")]))
            Assert.Equal("/posts/m9-browser-draft/edit", created.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts/m9-browser-draft/edit");
        Assert.Contains("Draft created.", ada.LastBody);
        Assert.Contains("name=\"_method\" value=\"PUT\"", ada.LastBody);
        Assert.Equal(("From the browser", "First", PostStatus.Draft), await PostAsync("m9-browser-draft"));

        // Update through _method=PUT: invalid first (nothing written), then valid.
        using (var invalid = await ada.PostFormAsync("/posts/m9-browser-draft", [new("_method", "PUT"), new("title", " "), new("body", "Second")], configure: RefererTo(host, "/posts/m9-browser-draft/edit")))
            Assert.Equal("/posts/m9-browser-draft/edit", invalid.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts/m9-browser-draft/edit");
        Assert.Contains("data-field=\"title\"", ada.LastBody);
        Assert.Contains("Second</textarea>", ada.LastBody); // old input wins over the stored body
        Assert.Equal(("From the browser", "First", PostStatus.Draft), await PostAsync("m9-browser-draft"));
        using (var saved = await ada.PostFormAsync("/posts/m9-browser-draft", [new("_method", "PUT"), new("title", "Edited"), new("body", "Second")]))
            Assert.Equal("/posts/m9-browser-draft/edit", saved.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts/m9-browser-draft/edit");
        Assert.Contains("Draft saved.", ada.LastBody);
        Assert.Equal(("Edited", "Second", PostStatus.Draft), await PostAsync("m9-browser-draft"));

        // Another author: the same DraftEditPolicy as the API, as HTML pages. Nothing is written.
        var grace = new Browser(client);
        await BrowserM9Tests.LoginAsync(grace, "grace@laranet.dev");
        await grace.GetAsync("/posts");
        using (var edit = await grace.GetAsync("/posts/m9-browser-draft/edit"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
            Assert.Contains("Only the post author can edit this draft.", grace.LastBody);
        }
        await grace.GetAsync("/posts/create");
        using (var put = await grace.PostFormAsync("/posts/m9-browser-draft", [new("_method", "PUT"), new("title", "Hijacked"), new("body", "x")]))
            Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        await grace.GetAsync("/posts/create");
        using (var publish = await grace.PostFormAsync("/posts/m9-browser-draft/publish"))
            Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
        Assert.Equal(("Edited", "Second", PostStatus.Draft), await PostAsync("m9-browser-draft"));
        using (var missing = await grace.GetAsync("/posts/no-such-post/edit"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains("404 | Not Found", grace.LastBody);
        }

        // Publish: flash on the named index route; the published post can no longer be edited (409 page).
        await ada.GetAsync("/posts/m9-browser-draft/edit");
        using (var published = await ada.PostFormAsync("/posts/m9-browser-draft/publish"))
            Assert.Equal("/posts", published.Headers.Location!.OriginalString);
        await ada.GetAsync("/posts");
        Assert.Contains("Published &quot;Edited&quot;.", ada.LastBody);
        Assert.Contains("<li>Edited by Ada Lovelace</li>", ada.LastBody);
        Assert.Equal(PostStatus.Published, (await PostAsync("m9-browser-draft")).Status);
        using (var conflict = await ada.GetAsync("/posts/m9-browser-draft/edit"))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Contains("Published posts cannot be edited.", ada.LastBody);
        }

        // The JSON API is untouched by all of this: Bearer auth, JSON errors, no cookies.
        using var apiPut = new HttpRequestMessage(HttpMethod.Put, "/api/v1/posts/draft-welcome")
        {
            Content = new StringContent("""{"title":"Via API","body":"b"}""", Encoding.UTF8, "application/json")
        };
        apiPut.Headers.Authorization = new AuthenticationHeaderValue("Bearer", app.Services.GetRequiredService<AuthorTokenAuthenticator>().CreateToken(1));
        using (var apiResponse = await client.SendAsync(apiPut))
        {
            Assert.Equal(HttpStatusCode.OK, apiResponse.StatusCode);
            Assert.False(apiResponse.Headers.Contains("Set-Cookie"));
        }
        using (var anonymousApi = await client.PutAsync("/api/v1/posts/draft-welcome", new StringContent("""{"title":"x","body":"b"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousApi.StatusCode);
            Assert.Equal("""{"error":"Authentication required."}""", await anonymousApi.Content.ReadAsStringAsync());
        }
        // A session cookie does not authenticate the API.
        var cookieOnly = new HttpRequestMessage(HttpMethod.Put, "/api/v1/posts/draft-welcome")
        {
            Content = new StringContent("""{"title":"x","body":"b"}""", Encoding.UTF8, "application/json")
        };
        using (var withCookie = await ada.SendAsync(cookieOnly))
            Assert.Equal(HttpStatusCode.Unauthorized, withCookie.StatusCode);
    }

    private static Action<HttpRequestMessage> RefererTo(BrowserHost host, string path)
        => m => m.Headers.Referrer = new Uri(host.BaseAddress, path);

    [Fact]
    public async Task PostgresSessions_LogoutAndLoginRevokeOldIdsOnTheServer()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var protector = app.Services.GetRequiredService<CookieProtector>();

        // Session fixation: the planted pre-login ID is deleted at login; the attacker's cookie now gets a fresh session.
        var attacker = new Browser(client);
        await attacker.GetAsync("/login");
        Assert.True(protector.TryDecrypt("laranet_session", attacker.Cookie("laranet_session"), out var plantedId));
        var victim = new Browser(client);
        foreach (var (name, value) in attacker.Cookies)
            victim.Cookies[name] = value;
        await BrowserM9Tests.LoginAsync(victim);
        Assert.True(protector.TryDecrypt("laranet_session", victim.Cookie("laranet_session"), out var victimId));
        Assert.NotEqual(plantedId, victimId);
        await attacker.GetAsync("/");
        Assert.DoesNotContain("data-user-id", attacker.LastBody);
        Assert.True(protector.TryDecrypt("laranet_session", attacker.Cookie("laranet_session"), out var attackerNewId));
        Assert.NotEqual(plantedId, attackerNewId);

        // Logout revokes: a copy of the signed-in cookie is useless afterwards (unlike the cookie store).
        await victim.GetAsync("/");
        Assert.Contains("data-user-id=\"1\"", victim.LastBody);
        var stolen = victim.Cookie("laranet_session")!;
        var rowsBefore = await SessionRowsAsync();
        await victim.PostFormAsync("/logout");
        var thief = new Browser(client);
        thief.Cookies["laranet_session"] = stolen;
        await thief.GetAsync("/");
        Assert.DoesNotContain("data-user-id", thief.LastBody);
        Assert.True(await SessionRowsAsync() <= rowsBefore + 1); // the logged-in row was deleted; the thief got one new row

        // An ID the server never issued, even correctly encrypted, is never adopted.
        var forgedId = Session.NewId();
        var forger = new Browser(client);
        forger.Cookies["laranet_session"] = protector.Encrypt("laranet_session", forgedId);
        await forger.GetAsync("/");
        Assert.True(protector.TryDecrypt("laranet_session", forger.Cookie("laranet_session"), out var issued));
        Assert.NotEqual(forgedId, issued);
        // Nor is a malformed one sent to the database.
        forger.Cookies["laranet_session"] = protector.Encrypt("laranet_session", "' OR 1=1 --");
        using (var injected = await forger.GetAsync("/"))
            Assert.Equal(HttpStatusCode.OK, injected.StatusCode);
    }

    [Fact]
    public async Task LogoutRace_AnInFlightRequestNeverRecreatesTheSession_PostgresStore()
    {
        var gate = new BrowserM9Tests.SlowGate();
        await using var app = BuildApp(gate.Map);
        Assert.IsType<PostgresSessionStore>(app.Services.GetRequiredService<ISessionStore>());
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        await BrowserM9Tests.RunLogoutRaceAsync(host, gate);
    }

    [Fact]
    public async Task PostgresSessions_IsolatedAcrossInterleavedUsersOnSharedKeepAliveConnections()
    {
        await using var app = BuildApp(routes: r => r.Web().Group(web => web.Get("/m9/visit", static async (_, request) =>
        {
            var session = request.Session();
            var visits = int.Parse(session.Get("visits") ?? "0", System.Globalization.CultureInfo.InvariantCulture) + 1;
            session.Put("visits", visits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Task.Yield();
            var user = request.GetUser<AuthenticatedAuthor>();
            return Response.Html($"{user?.Id ?? 0}|{visits}|{session.Id}");
        })));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        await BrowserM9Tests.RunIsolationAsync(host, maxConnections: 2, requestsPerUser: 20);
    }

    [Fact]
    public async Task PostgresSessionStore_ExpiresAndPrunesOnItsOwnClock()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await using var dataSource = NpgsqlDataSource.Create(_schema.ConnectionString);
        var store = new PostgresSessionStore(dataSource, time: clock, pruneOneIn: 0);
        await store.EnsureTableAsync(); // idempotent next to the migration
        var state = new SessionState(Session.NewId(), new() { ["_token"] = "t", ["k"] = "v" }, [], ["k"], 1, 2);
        Assert.Equal(state.Id, await store.SaveAsync(state, clock.GetUtcNow().AddMinutes(10), exists: false, default));
        Assert.Equal(state.Id, await store.SaveAsync(state, clock.GetUtcNow().AddMinutes(10), exists: true, default));
        // Review finding 1: an update never re-creates a row that was deleted (logout) or never existed.
        var gone = new SessionState(Session.NewId(), new() { ["_token"] = "t" }, [], [], 1, 2);
        Assert.Null(await store.SaveAsync(gone, clock.GetUtcNow().AddMinutes(10), exists: true, default));
        Assert.Null(await store.LoadAsync(gone.Id, default));
        var loaded = await store.LoadAsync(state.Id, default);
        Assert.Equal("v", loaded!.Data["k"]);
        Assert.Equal(["k"], loaded.FlashOld);

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(await store.LoadAsync(state.Id, default));
        Assert.Equal(1, await store.PruneAsync());
        Assert.Null(await store.LoadAsync(Session.NewId(), default));
        Assert.Throws<ArgumentException>(() => new PostgresSessionStore(dataSource, table: "sessions; DROP TABLE posts"));
    }
}
