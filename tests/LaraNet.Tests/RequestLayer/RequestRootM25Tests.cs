using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Pagination;
using LaraNet.Core.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 round 3: one request root (scheme, host, port and base path, Laravel's <c>Request::root()</c>) for routes,
/// redirects, signed URLs, pagination and asset tags, and <c>X-Forwarded-Prefix</c> from a trusted proxy.
/// </summary>
public sealed class RequestRootM25Tests
{
    private const string Key = "base64:BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc=";

    private static Application App() => Application.Configure()
        .WithServices(static s =>
        {
            s.AddAppKey(Key);
            s.AddWeb();
            s.AddSignedUrls();
        })
        .WithMiddleware(static m => m.TrustProxies(at: ["10.0.0.1"]))
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Get("/posts/{id}", static (_, request) => ValueTask.FromResult(Response.Text("post " + request.RouteParam("id") + " at " + request.Path)))
                .Name("posts.show");
            router.Get("/signed/{id}", static (sp, request) => ValueTask.FromResult(Response.Text(
                sp.GetRequiredService<UrlSigner>().HasValidSignature(request) ? "valid" : "invalid"))).Name("signed.show");
        }))
        .Build();

    /// <summary>A request as Kestrel gives it, then through <c>TrustProxies</c> (which trusts 10.0.0.1).</summary>
    private static async Task<Request> Req(string url, string? peer = "10.0.0.1", string? prefix = null, string? pathBase = null,
        params (string Name, string Value)[] more)
    {
        var headers = new Dictionary<string, string>();
        if (prefix is not null)
            headers["X-Forwarded-Prefix"] = prefix;
        foreach (var (name, value) in more)
            headers[name] = value;
        var request = M25Http.Create("GET", url, headers, peer);
        if (pathBase is not null)
            request.Raw!.PathBase = pathBase;
        await M25Http.Run(new TrustProxies(["10.0.0.1"]), request, static _ => Response.Text("ok"));
        return request;
    }

    // ---- the prefix as a path ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/app", "/app")]
    [InlineData("/app/", "/app")]
    [InlineData("/a/b", "/a/b")]
    [InlineData(" /app ", "/app")]
    [InlineData("/my-app_1.0~x", "/my-app_1.0~x")]
    [InlineData("/a%20b", "/a%20b")]
    [InlineData("/caf%C3%A9", "/caf%C3%A9")]
    [InlineData("/...", "/...")]
    [InlineData("/", null)]
    [InlineData("", null)]
    [InlineData("app", "/app")]
    [InlineData("/app//", null)]
    [InlineData("/a'b", null)]
    [InlineData("/a(b)", null)]
    [InlineData("/x'onmouseover=alert(1)", null)]
    [InlineData("/a,b", null)]
    [InlineData("/a!$&*+;=:@", "/a!$&*+;=:@")]
    [InlineData("http://evil.test/app", null)]
    [InlineData("//evil.test", null)]
    [InlineData("//", null)]
    [InlineData("/a//b", null)]
    [InlineData("/a/../b", null)]
    [InlineData("/a/./b", null)]
    [InlineData("/..", null)]
    [InlineData("/.", null)]
    [InlineData("/%2e%2e/b", null)]
    [InlineData("/%2E%2E/b", null)]
    [InlineData("/.%2e/b", null)]
    [InlineData("/%2e/b", null)]
    [InlineData("/a%2fb", null)]
    [InlineData("/a%2Fb", null)]
    [InlineData("/a%5cb", null)]
    [InlineData("/a%00b", null)]
    [InlineData("/a%0d%0ab", null)]
    [InlineData("/a%zz", null)]
    [InlineData("/a%2", null)]
    [InlineData("/a?x=1", null)]
    [InlineData("/a#frag", null)]
    [InlineData(@"/a\b", null)]
    [InlineData(@"\\evil", null)]
    [InlineData("/a b", null)]
    [InlineData("/a\tb", null)]
    [InlineData("/a\u0001b", null)]
    [InlineData("/a\u007Fb", null)]
    [InlineData("/é", null)]
    [InlineData("/<script>", null)]
    [InlineData("/a\"b", null)]
    public void APrefixIsAPathOrNothing(string value, string? expected)
        => Assert.Equal(expected, RequestRootExtensions.ParsePrefix(value));

    [Fact]
    public void AnOverlongPrefixIsNothing()
        => Assert.Null(RequestRootExtensions.ParsePrefix("/" + new string('a', 3000)));

    // ---- who may set it ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ATrustedProxyPrefixBecomesTheBaseUrlAndTheRoot()
    {
        var request = await Req("http://origin.test/posts/1", prefix: "/app");
        Assert.Equal("/app", request.BaseUrl());
        Assert.Equal("http://origin.test/app", request.Root());
        Assert.Equal("/app", request.TrustedPrefix());
    }

    [Fact]
    public async Task OnlyTheFirstValueIsRead()
    {
        Assert.Equal("/first", (await Req("http://origin.test/", prefix: "/first, /second")).BaseUrl());
        Assert.Equal("", (await Req("http://origin.test/", prefix: "/../x, /second")).BaseUrl());
    }

    // Laravel 12's normalizeForwardedPrefix checks every value and drops the whole header when one fails.
    [Theory]
    [InlineData("/a,//evil.test", "")]
    [InlineData("/a, /b?c", "")]
    [InlineData("/a, /app//", "")]
    [InlineData("/a, /b'c", "")]
    [InlineData("/a, /b(c)", "")]
    [InlineData("/a, /../b", "/a")] // valid for Laravel's pattern; only the first value is read
    [InlineData("/a, /b", "/a")]
    [InlineData("/a,b", "/a")]
    [InlineData("/a,,/b", "/a")]
    [InlineData(",/b", "")]
    [InlineData("/../b, /a", "")]
    public async Task OneInvalidValueDropsTheWholeHeader(string header, string expected)
        => Assert.Equal(expected, (await Req("http://origin.test/", prefix: header)).BaseUrl());

    [Fact]
    public async Task AnUntrustedPeerCannotSetThePrefix()
    {
        var request = await Req("http://origin.test/posts/1", peer: "203.0.113.5", prefix: "/app");
        Assert.Equal("", request.BaseUrl());
        Assert.Equal("http://origin.test", request.Root());
        Assert.Null(request.TrustedPrefix());
        Assert.Equal("", (await Req("http://origin.test/", peer: null, prefix: "/app")).BaseUrl());
    }

    [Fact]
    public async Task TheFlagIsRequiredEvenFromATrustedProxy()
    {
        var request = M25Http.Create("GET", "http://origin.test/", new Dictionary<string, string> { ["X-Forwarded-Prefix"] = "/app" }, "10.0.0.1");
        await M25Http.Run(new TrustProxies(["10.0.0.1"], TrustedHeaders.XForwardedFor | TrustedHeaders.XForwardedProto | TrustedHeaders.XForwardedHost), request,
            static _ => Response.Text("ok"));
        Assert.Equal("", request.BaseUrl());
    }

    [Theory]
    [InlineData("//evil.test")]
    [InlineData("/a/../b")]
    [InlineData("/%2e%2e")]
    [InlineData("/a?x")]
    [InlineData(@"/a\b")]
    [InlineData("http://evil.test/app")]
    public async Task AnInvalidPrefixIsIgnoredAsIfNoHeaderCame(string value)
    {
        var request = await Req("http://origin.test/posts/1", prefix: value);
        Assert.Equal("", request.BaseUrl());
        Assert.Equal("http://origin.test", request.Root());
    }

    [Fact]
    public async Task TheLaravelDefaultHeadersAndTraefikIncludeThePrefix()
    {
        Assert.Equal(TrustedHeaders.XForwardedPrefix, TrustedHeaders.LaravelDefault & TrustedHeaders.XForwardedPrefix);
        Assert.Equal(TrustedHeaders.XForwardedPrefix, TrustedHeaders.XForwardedTraefik & TrustedHeaders.XForwardedPrefix);
        Assert.Equal(TrustedHeaders.None, TrustedHeaders.XForwardedAwsElb & TrustedHeaders.XForwardedPrefix);
        Assert.Throws<ArgumentException>(() => new TrustProxies(["10.0.0.1"], TrustedHeaders.Forwarded));
        _ = new TrustProxies(["10.0.0.1"], TrustedHeaders.XForwardedPrefix);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ThePrefixComesBeforeThePathBaseAndPortsAndSchemesFollowTheProxy()
    {
        var request = await Req("http://origin.test/posts/1", prefix: "/app", pathBase: "/base",
            more: [("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", "app.test")]);
        Assert.Equal("/app/base", request.BaseUrl());
        Assert.Equal("https://app.test/app/base", request.Root());
        Assert.Equal("/base", (await Req("http://origin.test/", pathBase: "/base")).BaseUrl());
    }

    // ---- never routing -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ThePrefixNeverChangesWhichRouteMatches()
    {
        await using var app = App();
        async Task<(int, string)> Get(string path, string? prefix)
        {
            var headers = new Dictionary<string, string>();
            if (prefix is not null)
                headers["X-Forwarded-Prefix"] = prefix;
            var response = await app.Kernel.HandleAsync(M25Http.Create("GET", "http://origin.test" + path, headers, "10.0.0.1"), CancellationToken.None);
            var context = new DefaultHttpContext();
            context.Response.Body = new MemoryStream();
            await response.WriteToAsync(context.Response, CancellationToken.None);
            return (response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        }

        Assert.Equal((200, "post 1 at /posts/1"), await Get("/posts/1", "/app"));
        // The path the proxy forwarded is the route's; the prefix is not stripped from it, so /app/posts/1 is no route.
        Assert.Equal(404, (await Get("/app/posts/1", "/app")).Item1);
        Assert.Equal(404, (await Get("/app/posts/1", null)).Item1);
    }

    // ---- generated URLs -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RouteUrlsGoBehindThePrefixAndThePathBase()
    {
        await using var app = App();
        var urls = app.Services.GetRequiredService<UrlGenerator>();
        var plain = await Req("http://origin.test/posts/1");
        var prefixed = await Req("http://origin.test/posts/1", prefix: "/app");
        var both = await Req("http://origin.test/posts/1", prefix: "/app", pathBase: "/base");
        Assert.Equal("/posts/1", urls.Route(plain, "posts.show", ("id", "1")));
        Assert.Equal("/app/posts/1", urls.Route(prefixed, "posts.show", ("id", "1")));
        Assert.Equal("/app/base/posts/1", urls.Route(both, "posts.show", ("id", "1")));
        Assert.Equal("http://origin.test/app/posts/1", urls.AbsoluteRoute(prefixed, "posts.show", ("id", "1")));
        Assert.Equal("/app/x/y", UrlGenerator.Url(prefixed, "x/y"));
        Assert.Equal("/posts/1", urls.Route("posts.show", ("id", "1")));
    }

    private static string? Location(Response response) => M25Http.HeadersOf(response).GetValueOrDefault("location");

    [Fact]
    public async Task RedirectsGoBehindThePrefix()
    {
        await using var app = App();
        var prefixed = await Req("http://origin.test/posts/1", prefix: "/app");
        prefixed.Services = app.Services;
        Assert.Equal("/app/posts/1", Location(Redirect.Route(prefixed, "posts.show", ("id", "1"))));
        Assert.Equal("/app/home", Location(Redirect.To(prefixed, "/home")));
        Assert.Throws<ArgumentException>(() => Redirect.To(prefixed, "//evil.test"));
        var plain = await Req("http://origin.test/posts/1");
        plain.Services = app.Services;
        Assert.Equal("/posts/1", Location(Redirect.Route(plain, "posts.show", ("id", "1"))));
    }

    [Fact]
    public async Task ThePaginatorsPathAndViteTagsGoBehindThePrefix()
    {
        var prefixed = await Req("http://origin.test/posts?page=2", prefix: "/app");
        Assert.Equal("http://origin.test/app/posts", Paginator.ResolveCurrentPath(prefixed));
        var directory = Directory.CreateTempSubdirectory("laranet-m25-root-").FullName;
        try
        {
            var vite = new Vite(new ViteOptions { PublicPath = directory, DevServerUrl = "http://127.0.0.1:5173" });
            var tags = vite.TagsBehind(prefixed.BaseUrl(), ["resources/js/app.ts", "resources/css/app.css"]);
            Assert.Contains("src=\"/app/@vite/client\"", tags, StringComparison.Ordinal);
            Assert.Contains("src=\"/app/resources/js/app.ts\"", tags, StringComparison.Ordinal);
            Assert.Contains("href=\"/app/resources/css/app.css\"", tags, StringComparison.Ordinal);
            Assert.Contains("src=\"/@vite/client\"", vite.Tags("resources/js/app.ts"), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TheIntendedUrlAndTheBackFallbackKeepThePrefix()
    {
        var prefixed = await Req("http://origin.test/posts/1?x=1", prefix: "/app");
        Assert.Equal("/app/posts/1?x=1", WebRequests.BrowserPathAndQuery(prefixed));
        Assert.Equal("/posts/1?x=1", WebRequests.PathAndQuery(prefixed));
        Assert.Equal("/posts/1?x=1", WebRequests.PathInfoAndQuery(prefixed));
        Assert.Equal("/posts/1?x=1", WebRequests.BrowserPathAndQuery(await Req("http://origin.test/posts/1?x=1")));
    }

    // ---- signed URLs ----------------------------------------------------------------------------------------------------

    private static string SignedUrl(UrlSigner signer, Request request) => signer.SignedRoute(request, "signed.show", ("id", "1"));

    // The browser asks for root + route. A proxy strips the prefix and UsePathBase moves the path base out of the
    // path, so the application sees the route alone, with the base in PathBase.
    private static async Task<bool> Follows(UrlSigner signer, string signed, string? prefix, string? pathBase = null, string peer = "10.0.0.1")
    {
        var uri = new Uri(signed);
        var route = uri.AbsolutePath;
        var asked = (prefix ?? "") + (pathBase ?? "");
        route = route.StartsWith(asked, StringComparison.Ordinal) ? route[asked.Length..] : route;
        var request = await Req("http://origin.test" + route + uri.Query, peer, prefix, pathBase);
        return signer.HasValidSignature(request);
    }

    [Fact]
    public async Task ASignedUrlBehindAPrefixVerifiesOnlyBehindThatPrefix()
    {
        await using var app = App();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var signed = SignedUrl(signer, await Req("http://origin.test/x", prefix: "/app"));
        Assert.StartsWith("http://origin.test/app/signed/1?signature=", signed, StringComparison.Ordinal);

        var request = await Req("http://origin.test/signed/1" + new Uri(signed).Query, prefix: "/app");
        Assert.True(signer.HasValidSignature(request));
        // The same query without the prefix (no header, an untrusted peer, another prefix, an invalid one) never verifies.
        Assert.False(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query)));
        Assert.False(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query, peer: "203.0.113.5", prefix: "/app")));
        Assert.False(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query, prefix: "/other")));
        Assert.False(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query, prefix: "/app/x")));
        Assert.False(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query, prefix: "/a/../app")));
        Assert.False(signer.HasValidSignature(await Req("http://origin.test/app/signed/1" + new Uri(signed).Query, prefix: "/app")));
    }

    [Fact]
    public async Task ASignedUrlWithoutAPrefixNeverVerifiesBehindOne()
    {
        await using var app = App();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var signed = SignedUrl(signer, await Req("http://origin.test/x"));
        Assert.StartsWith("http://origin.test/signed/1?signature=", signed, StringComparison.Ordinal);
        Assert.True(await Follows(signer, signed, prefix: null));
        Assert.False(await Follows(signer, signed, prefix: "/app"));
        Assert.False(await Follows(signer, signed, prefix: "/"));
    }

    [Fact]
    public async Task ASignedUrlBehindUsePathBaseVerifies()
    {
        await using var app = App();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var signed = SignedUrl(signer, await Req("http://origin.test/x", pathBase: "/app"));
        Assert.StartsWith("http://origin.test/app/signed/1?signature=", signed, StringComparison.Ordinal);
        Assert.True(await Follows(signer, signed, prefix: null, pathBase: "/app"));
        Assert.False(await Follows(signer, signed, prefix: null, pathBase: "/other"));
        // The same URL reached without a path base (the app itself serves /app/signed/1): the same text, so valid.
        Assert.True(await Follows(signer, signed, prefix: null));
    }

    [Fact]
    public async Task ThePrefixAndThePathBaseAddUpOnBothSides()
    {
        await using var app = App();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var signed = SignedUrl(signer, await Req("http://origin.test/x", prefix: "/app", pathBase: "/base"));
        Assert.StartsWith("http://origin.test/app/base/signed/1?signature=", signed, StringComparison.Ordinal);
        Assert.True(await Follows(signer, signed, prefix: "/app", pathBase: "/base"));
        // /app/base is the same root whichever way it is split, but only the real split reaches the app this way.
        Assert.False(await Follows(signer, signed, prefix: null, pathBase: "/base"));
    }

    [Fact]
    public async Task AForcedRootIsUsedAsItIsAndNeverGetsABasePathAdded()
    {
        await using var app = Application.Configure()
            .WithServices(static s =>
            {
                s.AddAppKey(Key);
                s.AddWeb();
                s.AddSignedUrls("https://example.com/app");
            })
            .WithMiddleware(static m => m.TrustProxies(at: ["10.0.0.1"]))
            .WithRoutes(static r => r.Map(static router =>
                router.Get("/signed/{id}", static (_, _) => ValueTask.FromResult(Response.Text("ok"))).Name("signed.show")))
            .Build();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var signed = SignedUrl(signer, await Req("http://origin.test/x", prefix: "/ignored"));
        Assert.StartsWith("https://example.com/app/signed/1?signature=", signed, StringComparison.Ordinal);
        Assert.True(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query, prefix: "/ignored")));
        Assert.True(signer.HasValidSignature(await Req("http://origin.test/signed/1" + new Uri(signed).Query, pathBase: "/x")));
    }

    [Fact]
    public async Task ARelativeSignatureCoversThePathInfoOnly()
    {
        await using var app = App();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var relative = signer.SignedRoute(await Req("http://origin.test/x", prefix: "/app"), "signed.show", [("id", "1")], absolute: false);
        var query = new Uri("http://x" + relative).Query;
        // Laravel: '/'.$request->path() is without the base URL, so a prefix or path base does not matter.
        Assert.True(signer.HasValidRelativeSignature(await Req("http://origin.test/signed/1" + query, prefix: "/app")));
        Assert.True(signer.HasValidRelativeSignature(await Req("http://origin.test/signed/1" + query)));
        Assert.True(signer.HasValidRelativeSignature(await Req("http://origin.test/signed/1" + query, pathBase: "/base")));
    }
}
