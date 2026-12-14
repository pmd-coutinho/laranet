using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

public sealed class BrowserM9UnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FlashData_LivesForExactlyTheNextRequest()
    {
        var first = new Session(null, T0);
        first.Flash("status", "Saved.");
        first.Now("only-now", "x");
        Assert.Equal("x", first.Get("only-now"));

        var second = new Session(first.ToState(T0), T0);
        Assert.Equal("Saved.", second.Get("status"));
        Assert.Null(second.Get("only-now"));

        var third = new Session(second.ToState(T0), T0);
        Assert.Null(third.Get("status"));
    }

    [Fact]
    public void Reflash_KeepsFlashDataForOneMoreRequest()
    {
        var first = new Session(null, T0);
        first.Flash("status", "Saved.");
        var second = new Session(first.ToState(T0), T0);
        second.Reflash();
        var third = new Session(second.ToState(T0), T0);
        Assert.Equal("Saved.", third.Get("status"));
        Assert.Null(new Session(third.ToState(T0), T0).Get("status"));
    }

    [Fact]
    public void Regenerate_ChangesIdAndToken_KeepsValues_AndRetiresOnlyTheStoredId()
    {
        var fresh = new Session(null, T0);
        fresh.Regenerate();
        Assert.Null(fresh.RetiredIds); // never stored, nothing to delete

        var loaded = new Session(new Session(null, T0).ToState(T0), T0);
        var (id, token) = (loaded.Id, loaded.Token);
        loaded.Put("cart", "3");
        loaded.Regenerate();
        loaded.Regenerate();
        Assert.NotEqual(id, loaded.Id);
        Assert.NotEqual(token, loaded.Token);
        Assert.Equal("3", loaded.Get("cart"));
        Assert.Equal([id], loaded.RetiredIds);
        Assert.True(Session.IsWellFormedId(loaded.Id));

        loaded.Invalidate();
        Assert.Null(loaded.Get("cart"));
        Assert.NotNull(loaded.Token);
    }

    [Fact]
    public void SessionIds_AreRandomAndWellFormed_OthersAreRejected()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => Session.NewId()).ToHashSet();
        Assert.Equal(1000, ids.Count);
        Assert.All(ids, id => Assert.True(Session.IsWellFormedId(id)));
        foreach (var bad in new[] { null, "", "short", new string('a', 42), new string('a', 44), new string('a', 42) + "=", new string('a', 42) + "/", "../" + new string('a', 40) })
            Assert.False(Session.IsWellFormedId(bad));
    }

    [Fact]
    public void CookieProtector_RejectsTamperingForeignKeysAndCrossCookieReplay()
    {
        var keys = new EphemeralDataProtectionProvider();
        var protector = new CookieProtector(keys);
        var value = protector.Encrypt("laranet_session", "secret-session-id");
        Assert.True(protector.TryDecrypt("laranet_session", value, out var plain));
        Assert.Equal("secret-session-id", plain);

        // Every single-character change is rejected.
        for (var i = 0; i < value.Length; i += 7)
        {
            var tampered = value[..i] + (value[i] == 'A' ? 'B' : 'A') + value[(i + 1)..];
            Assert.False(protector.TryDecrypt("laranet_session", tampered, out _));
        }
        Assert.False(protector.TryDecrypt("laranet_session", value[..^4], out _));
        Assert.False(protector.TryDecrypt("laranet_session", "not base64 !!", out _));
        Assert.False(protector.TryDecrypt("laranet_session", null, out _));

        // A value encrypted for one cookie is useless as another (purpose binding).
        Assert.False(protector.TryDecrypt("XSRF-TOKEN", value, out _));
        // Another application's keys cannot read it.
        Assert.False(new CookieProtector(new EphemeralDataProtectionProvider()).TryDecrypt("laranet_session", value, out _));
    }

    [Fact]
    public void SignedCookies_AreReadableButTamperEvident()
    {
        var protector = new CookieProtector(new EphemeralDataProtectionProvider());
        var signed = protector.Sign("theme", "dark");
        Assert.StartsWith("ZGFyaw.", signed); // base64url("dark"): readable by the browser
        Assert.True(protector.TryUnsign("theme", signed, out var value));
        Assert.Equal("dark", value);

        var forged = "bGlnaHQ" + signed[signed.IndexOf('.')..]; // "light" with dark's signature
        Assert.False(protector.TryUnsign("theme", forged, out _));
        Assert.False(protector.TryUnsign("theme", signed[..^2], out _));
        Assert.False(protector.TryUnsign("other", signed, out _));
        Assert.False(protector.TryUnsign("theme", "ZGFyaw", out _));
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/posts?page=2", true)]
    [InlineData("/posts/a%2Fb/edit", true)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("/a\\b", false)]
    [InlineData("\\\\evil.example", false)]
    [InlineData("http://evil.example/", false)]
    [InlineData("https:evil.example", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("evil.example", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("/\t/evil.example", false)]
    [InlineData("/ /evil.example", false)]
    [InlineData("/\r\nLocation: http://evil.example", false)]
    public void IsLocalUrl_AcceptsOnlyPathsOnThisSite(string? url, bool expected)
        => Assert.Equal(expected, Redirect.IsLocalUrl(url));

    [Theory]
    [InlineData("/posts?page=2", "/posts?page=2")]
    [InlineData("/p/é", "/p/%C3%A9")]
    [InlineData("/p/%C3%A9", "/p/%C3%A9")]
    [InlineData("/p/😀 x", "/p/%F0%9F%98%80%20x")]
    [InlineData("/a\r\nSet-Cookie: x=1", "/a%0D%0ASet-Cookie:%20x=1")]
    public void RedirectLocations_AreAlwaysValidHeaderValues(string location, string expected)
        => Assert.Equal(expected, Response.Redirect(location).GetHeader("Location"));

    [Fact]
    public void RedirectTo_RefusesExternalTargets_AwayRequiresHttp()
    {
        Assert.Equal("/posts", Redirect.To("/posts").GetHeader("Location"));
        Assert.Throws<ArgumentException>(() => Redirect.To("//evil.example"));
        Assert.Throws<ArgumentException>(() => Redirect.To("https://evil.example"));
        Assert.Equal("https://partner.example/", Redirect.Away("https://partner.example").GetHeader("Location"));
        Assert.Throws<ArgumentException>(() => Redirect.Away("javascript:alert(1)"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Response.Redirect("/", 200));
    }

    [Fact]
    public void UrlGenerator_FillsTemplatesEncodesValuesAndAppendsTheRest()
    {
        var router = new RadixRouter();
        router.Get("/posts/{post}/edit", Ok).Name("posts.edit");
        router.Web().Group(web => web.Get("/users/{id:int}", Ok).Name("users.show").Get("/", Ok).Name("home"));
        var urls = new UrlGenerator(router);

        Assert.Equal("/posts/my-draft/edit", urls.Route("posts.edit", ("post", "my-draft")));
        Assert.Equal("/posts/a%20b%2F..%2Fc/edit", urls.Route("posts.edit", ("post", "a b/../c")));
        // P2-9: a value that is a whole dot segment would be removed by the browser (also as %2E), changing the path.
        Assert.Throws<ArgumentException>(() => urls.Route("posts.edit", ("post", "..")));
        Assert.Throws<ArgumentException>(() => urls.Route("posts.edit", ("post", ".")));
        Assert.Equal("/posts/...%20/edit", urls.Route("posts.edit", ("post", "... ")));
        Assert.Equal("/users/42?q=..", urls.Route("users.show", ("id", "42"), ("q", "..")));
        Assert.Equal("/users/42?tab=posts&q=a%26b", urls.Route("users.show", ("id", "42"), ("tab", "posts"), ("q", "a&b")));
        Assert.Equal("/", urls.Route("home"));
        Assert.True(urls.Has("home"));
        Assert.False(urls.Has("nope"));
        Assert.Throws<InvalidOperationException>(() => urls.Route("nope"));
        Assert.Throws<InvalidOperationException>(() => urls.Route("posts.edit"));
        Assert.Throws<InvalidOperationException>(() => router.Name("posts.edit")); // already named
    }

    [Fact]
    public void DuplicateRouteNames_FailTheBuild()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/a", Ok).Name("same");
                router.Get("/b", Ok).Name("same");
            }))
            .Build());
        Assert.Contains("Two routes are named 'same'", error.Message);
    }

    [Fact]
    public void WebGroup_MarksItsRoutes_AndOnlyThem()
    {
        var router = new RadixRouter();
        router.Get("/api/thing", Ok);
        router.Api().Group(api => api.Get("/api/other", Ok));
        router.Web().Group(web => web.Get("/page", Ok));
        Assert.False(router.Endpoints[0].IsWeb);
        Assert.False(router.Endpoints[1].IsWeb);
        Assert.True(router.Endpoints[2].IsWeb);
        Assert.Equal(4, router.Endpoints[2].RouteMiddlewares.Length);
        Assert.Empty(router.Endpoints[0].RouteMiddlewares);
    }

    [Fact]
    public async Task FormBinding_IsGeneratedOnlyIntoTheWebTwin_ApiRoutesKeepThePreM9Dispatcher()
    {
        // Review finding 3 (nit 7): the JSON dispatcher of every form-bindable action used to gain an IsWebForm branch.
        var router = new RadixRouter();
        router.Post("/api/signup", GeneratedDispatchers.SignupController_Store);
        router.Web().Group(web => web.Post("/signup", GeneratedDispatchers.SignupController_Store));
        Assert.Equal(nameof(GeneratedDispatchers.SignupController_Store), router.Endpoints[0].Handler.Method.Name);
        Assert.Equal(nameof(GeneratedDispatchers.SignupController_Store__WebForm), router.Endpoints[1].Handler.Method.Name);

        // The JSON-only dispatcher never binds a form, even on a request that carries web state: it reads JSON and
        // fails (a live request gets 415 for the content type; a Request.Create one, 400 for the body).
        var services = new ServiceCollection().AddSingleton<SignupController>().BuildServiceProvider();
        Request FormRequest()
        {
            var request = Request.Create("POST", "/signup", "name=Ann&age=30", new() { ["Content-Type"] = "application/x-www-form-urlencoded" });
            request.Services = services;
            request.WebState = new WebRequestState(new WebOptions());
            return request;
        }
        var response = await GeneratedDispatchers.SignupController_Store(services, FormRequest());
        Assert.Contains(response.StatusCode, new[] { 400, 415 });
        var web = await GeneratedDispatchers.SignupController_Store__WebForm(services, FormRequest());
        Assert.Equal("Ann|30|False|Free", web.TextBody);
    }

    [Fact]
    public void SignedCookies_UseTheirOwnPurpose_NotAnotherCookiesEncryptionPurpose()
    {
        // Review nit 8: Sign("prefs") used the purpose of Encrypt("prefs.signed").
        var provider = new EphemeralDataProtectionProvider();
        var protector = new CookieProtector(provider);
        var value = "dark"u8.ToArray();
        var forgedSignature = provider.CreateProtector("LaraNet.Cookies.v1").CreateProtector("prefs.signed")
            .Protect(System.Security.Cryptography.SHA256.HashData(value));
        var forged = System.Buffers.Text.Base64Url.EncodeToString(value) + "." + System.Buffers.Text.Base64Url.EncodeToString(forgedSignature);
        Assert.False(protector.TryUnsign("prefs", forged, out _));
        Assert.True(protector.TryUnsign("prefs", protector.Sign("prefs", "dark"), out var read));
        Assert.Equal("dark", read);
    }

    [Theory]
    [InlineData("192.168.50.213", false, false)]
    [InlineData("10.0.0.7", false, false)]
    [InlineData("::ffff:192.168.1.2", false, false)]
    [InlineData("127.0.0.1", false, true)]
    [InlineData("::1", false, true)]
    [InlineData("::ffff:127.0.0.1", false, true)]
    [InlineData("192.168.50.213", true, true)]
    public async Task ViteDevProxy_ServesOnlyLoopbackPeers_EvenWithHostLocalhost(string peer, bool allowRemote, bool proxied)
    {
        // Review verification N1: a machine on the network sent Host: localhost and was proxied to the dev server.
        var options = new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:1", ProxyAllowRemoteClients = allowRemote };
        using var http = new HttpClient();
        var proxy = new ViteDevProxy(new Vite(options), http, options);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/@fs/etc/hostname";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(peer);

        var response = await proxy.TryHandleAsync(new Request(context.Request));

        // Proxied means it tried the (unreachable) dev server: 502. Refused means it never handled the request.
        Assert.Equal(proxied, response is not null);
        if (proxied)
            Assert.Equal(502, response!.StatusCode);
    }

    [Fact]
    public void WebRoutesWithoutAddWeb_FailStartupWithTheMissingMiddleware()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithRoutes(r => r.Map(router => router.Web().Group(web => web.Get("/page", Ok))))
            .Build());
        Assert.Contains(nameof(RenderWebErrors), error.Message);
    }

    [Fact]
    public async Task CookieSessionStore_RejectsForgedPayloadsAndOversizedSessions()
    {
        var store = new CookieSessionStore();
        Assert.Null(await store.LoadAsync("{not json", default));
        Assert.Null(await store.LoadAsync("""{"Id":"../../etc","Data":{},"FlashNew":[],"FlashOld":[],"CreatedAt":0,"LastActivity":0}""", default));
        Assert.Null(await store.LoadAsync("""{"Id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""", default));

        var session = new Session(null, T0);
        session.Put("big", new string('x', CookieSessionStore.MaxPayloadBytes));
        // Values the application stored itself are never dropped: too large is a programming error.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.SaveAsync(session.ToState(T0), T0, exists: false, default));
    }

    [Fact]
    public async Task CookieSessionStore_TrimsOldInputThatDoesNotFit_KeepingErrorsAndShortFields()
    {
        // Review finding 3: a failed form with a long field used to throw here, which became a 500 and lost the input.
        var store = new CookieSessionStore();
        var session = new Session(null, T0);
        session.Put("theme", "dark");
        session.FlashErrors(new() { ["title"] = ["The title is required."] });
        session.FlashInput(new() { ["slug"] = "my-post", ["body"] = new string('b', 3000), ["note"] = new string('n', 1500) });

        var json = (await store.SaveAsync(session.ToState(T0), T0, exists: false, default))!;

        Assert.True(json.Length <= CookieSessionStore.MaxPayloadBytes);
        var restored = new Session(SessionSerializer.Deserialize(json), T0);
        Assert.Equal("dark", restored.Get("theme"));
        Assert.Equal(["The title is required."], restored.Errors["title"]);
        Assert.Equal("my-post", restored.Old("slug"));
        Assert.Null(restored.Old("body")); // the largest field went first
        Assert.Equal(new string('n', 1500), restored.Old("note"));
    }

    [Fact]
    public async Task InMemorySessionStore_NeverRecreatesASessionDestroyedAfterItWasLoaded()
    {
        // Review finding 1: the save of a request in flight used to re-insert a session that logout had deleted.
        var store = new InMemorySessionStore();
        var state = new Session(null, T0).ToState(T0);
        Assert.Equal(state.Id, await store.SaveAsync(state, T0.AddHours(1), exists: false, default));
        Assert.Equal(state.Id, await store.SaveAsync(state, T0.AddHours(1), exists: true, default));

        await store.DestroyAsync(state.Id, default);
        Assert.Null(await store.SaveAsync(state, T0.AddHours(1), exists: true, default));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void ExpectsJson_FollowsLaravel()
    {
        static bool Expects(params (string, string)[] headers)
            => WebRequests.ExpectsJson(Request.Create("GET", "/", headers: headers.ToDictionary(h => h.Item1, h => h.Item2)));

        Assert.False(Expects());
        Assert.False(Expects(("Accept", "text/html,application/xhtml+xml,*/*;q=0.8")));
        Assert.True(Expects(("Accept", "application/json")));
        Assert.True(Expects(("Accept", "application/vnd.api+json, text/html")));
        Assert.True(Expects(("X-Requested-With", "XMLHttpRequest")));
        Assert.True(Expects(("X-Requested-With", "XMLHttpRequest"), ("Accept", "*/*")));
        // Inertia: an XHR that accepts HTML gets redirects, not JSON.
        Assert.False(Expects(("X-Requested-With", "XMLHttpRequest"), ("X-Inertia", "true"), ("Accept", "text/html, application/xhtml+xml")));
    }

    [Fact]
    public void Html_EncodesAndBuildsMethodFields()
    {
        Assert.Equal("&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;", Html.Encode("<script>alert(\"x\")</script>"));
        Assert.Equal("", Html.Encode(null));
        Assert.Equal("<input type=\"hidden\" name=\"_method\" value=\"PUT\">", Html.MethodField("put"));
        Assert.Throws<ArgumentException>(() => Html.MethodField("GET"));
    }

    [Fact]
    public void Vite_EmitsManifestTagsInProductionAndProxiedTagsInDevelopment()
    {
        var root = Directory.CreateTempSubdirectory("laranet-vite-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "build", ".vite"));
            File.WriteAllText(Path.Combine(root, "build", ".vite", "manifest.json"), """
                {
                  "resources/js/app.ts": { "file": "assets/app-4ed993c7.js", "src": "resources/js/app.ts", "isEntry": true,
                                           "css": ["assets/app-5bf3fa62.css"], "imports": ["_vendor-9a1b2c3d.js"] },
                  "_vendor-9a1b2c3d.js": { "file": "assets/vendor-9a1b2c3d.js", "css": ["assets/vendor-11aa22bb.css"] }
                }
                """);
            var vite = new Vite(new ViteOptions { PublicPath = root });
            Assert.Null(vite.DevServerUrl);
            Assert.Equal(
                "<link rel=\"stylesheet\" href=\"/build/assets/app-5bf3fa62.css\">" +
                "<link rel=\"stylesheet\" href=\"/build/assets/vendor-11aa22bb.css\">" +
                "<link rel=\"modulepreload\" href=\"/build/assets/vendor-9a1b2c3d.js\">" +
                "<script type=\"module\" src=\"/build/assets/app-4ed993c7.js\"></script>",
                vite.Tags("resources/js/app.ts"));
            Assert.Throws<InvalidOperationException>(() => vite.Tags("resources/js/missing.ts"));

            File.WriteAllText(Path.Combine(root, "hot"), "http://localhost:5173\n");
            Assert.Equal("http://localhost:5173", vite.DevServerUrl);
            Assert.Equal("<script type=\"module\" src=\"/@vite/client\"></script><script type=\"module\" src=\"/resources/js/app.ts\"></script>",
                vite.Tags("resources/js/app.ts"));
            // P2-8: the stylesheet extensions are matched without case, as Laravel's isCssPath does.
            Assert.Equal("<script type=\"module\" src=\"/@vite/client\"></script><link rel=\"stylesheet\" href=\"/resources/css/App.CSS\"><link rel=\"stylesheet\" href=\"/resources/css/x.Scss?inline\">",
                vite.Tags("resources/css/App.CSS", "resources/css/x.Scss?inline"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("/../secret.txt")]
    [InlineData("/..%2Fsecret.txt")]
    [InlineData("/.env")]
    [InlineData("/build/.vite/manifest.json")]
    [InlineData("/css/app.css.gz")]
    [InlineData("/css\\app.css")]
    [InlineData("//etc/passwd")]
    [InlineData("/css/missing.css")]
    [InlineData("/noextension")]
    public async Task StaticFiles_NeverServeOutsideTheRootHiddenFilesOrRawVariants(string path)
    {
        var parent = Directory.CreateTempSubdirectory("laranet-static-").FullName;
        try
        {
            var root = Path.Combine(parent, "public");
            Directory.CreateDirectory(Path.Combine(root, "css"));
            Directory.CreateDirectory(Path.Combine(root, "build", ".vite"));
            File.WriteAllText(Path.Combine(parent, "secret.txt"), "secret");
            File.WriteAllText(Path.Combine(root, ".env"), "KEY=secret");
            File.WriteAllText(Path.Combine(root, "noextension"), "x");
            File.WriteAllText(Path.Combine(root, "build", ".vite", "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(root, "css", "app.css"), "body{}");
            File.WriteAllText(Path.Combine(root, "css", "app.css.gz"), "gz");

            var handler = new StaticFileHandler(new StaticFileOptions { Root = root });
            Assert.Null(await handler.TryHandleAsync(Request.Create("GET", path)));
            Assert.NotNull(await handler.TryHandleAsync(Request.Create("GET", "/css/app.css")));
            Assert.Null(await handler.TryHandleAsync(Request.Create("POST", "/css/app.css")));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static ValueTask<Response> Ok(IServiceProvider services, Request request) => ValueTask.FromResult(Response.Text("OK"));
}
