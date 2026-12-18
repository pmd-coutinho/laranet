using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using IMiddleware = LaraNet.Core.Http.IMiddleware;

namespace LaraNet.Tests.RequestLayer;

/// <summary>M25: the default global stack, its options, and middleware names, groups and priority, end to end.</summary>
public sealed class MiddlewareM25Tests
{
    private static readonly Dictionary<string, string> Forged = new()
    {
        ["X-Forwarded-For"] = "1.2.3.4",
        ["X-Forwarded-Proto"] = "https",
        ["X-Forwarded-Host"] = "evil.test",
        ["X-Forwarded-Port"] = "8443",
    };

    private static ValueTask<Response> Describe(IServiceProvider _, Request request)
        => ValueTask.FromResult(Response.Text($"{request.Ip()}|{request.Scheme()}|{request.Host()}|{request.Port()}"));

    private static Application App(Action<MiddlewareRegistry>? middleware = null, Action<IServiceCollection>? services = null, Action<IRouter>? routes = null)
        => Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddSessionStore(_ => new InMemorySessionStore());
                services?.Invoke(s);
            })
            .WithMiddleware(m => middleware?.Invoke(m))
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/whoami", Describe);
                router.Web().Group(w => w.Get("/page", static (_, request) =>
                {
                    request.Session().Put("seen", "yes");
                    return ValueTask.FromResult(Response.Text("page"));
                }));
                routes?.Invoke(router);
            }))
            .Build();

    private static async Task<(int Status, string Body, Microsoft.AspNetCore.Http.IHeaderDictionary Headers)> Send(
        Application app, string method, string url, IEnumerable<KeyValuePair<string, string>>? headers = null, string? peer = null,
        string? body = null, string? contentType = null)
    {
        var response = await app.Kernel.HandleAsync(M25Http.Create(method, url, headers, peer, body, contentType), CancellationToken.None);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()), context.Response.Headers);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // TrustProxies and TrustHosts
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ForgedForwardedHeadersFromAnUntrustedPeerChangeNothing()
    {
        using var app = App();
        var (_, body, _) = await Send(app, "GET", "http://origin.test/whoami", Forged, peer: "203.0.113.5");
        Assert.Equal("203.0.113.5|http|origin.test|80", body);

        // Not the scheme a session cookie is marked secure by.
        var (_, _, headers) = await Send(app, "GET", "http://origin.test/page", Forged, peer: "203.0.113.5");
        var cookie = headers.SetCookie.ToString();
        Assert.Contains("laranet_session", cookie, StringComparison.Ordinal);
        Assert.DoesNotContain("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AConfiguredProxyIsTrustedForItsForwardedHeadersOnly()
    {
        using var app = App(m => m.TrustProxies(at: ["10.0.0.0/8"]));
        var (_, body, _) = await Send(app, "GET", "http://origin.test/whoami", Forged, peer: "10.1.2.3");
        Assert.Equal("1.2.3.4|https|evil.test|8443", body);
        var (_, _, headers) = await Send(app, "GET", "http://origin.test/page", Forged, peer: "10.1.2.3");
        Assert.Contains("secure", headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);

        // The same headers from outside the range change nothing.
        (_, body, _) = await Send(app, "GET", "http://origin.test/whoami", Forged, peer: "203.0.113.5");
        Assert.Equal("203.0.113.5|http|origin.test|80", body);

        // Only the headers it is trusted for.
        using var forOnly = App(m => m.TrustProxies(at: ["10.0.0.0/8"], headers: TrustedHeaders.XForwardedFor));
        (_, body, _) = await Send(forOnly, "GET", "http://origin.test/whoami", Forged, peer: "10.1.2.3");
        Assert.Equal("1.2.3.4|http|origin.test|80", body);
    }

    [Fact]
    public async Task TrustHostsAnswers404ToAPoisonedHostOrForwardedHost()
    {
        // TrustHosts is off in the local and testing environments, as in Laravel.
        using var app = App(m => m.TrustProxies(at: ["10.0.0.1"]).TrustHosts(at: ["^app\\.test$"], subdomains: false),
            services: static s => s.AddSingleton(new LaraNet.Core.Configuration.ApplicationEnvironment("production")));
        Assert.Equal(200, (await Send(app, "GET", "http://app.test/whoami")).Status);
        using var testing = App(m => m.TrustHosts(at: ["^app\\.test$"], subdomains: false),
            services: static s => s.AddSingleton(new LaraNet.Core.Configuration.ApplicationEnvironment("testing")));
        Assert.Equal(200, (await Send(testing, "GET", "http://evil.test/whoami")).Status);
        Assert.Equal(404, (await Send(app, "GET", "http://evil.test/whoami")).Status);
        Assert.Equal(404, (await Send(app, "GET", "http://app.test.evil.test/whoami")).Status);
        // A trusted proxy's forwarded host is checked too.
        Assert.Equal(404, (await Send(app, "GET", "http://app.test/whoami", [KeyValuePair.Create("X-Forwarded-Host", "evil.test")], peer: "10.0.0.1")).Status);
        // An untrusted peer's forwarded host is ignored, not checked.
        Assert.Equal(200, (await Send(app, "GET", "http://app.test/whoami", [KeyValuePair.Create("X-Forwarded-Host", "evil.test")], peer: "203.0.113.5")).Status);
        // Only a numeric port is stripped (Symfony's /:\d+$/): a trusted proxy's "app.test:abc" is not app.test.
        Assert.Equal(404, (await Send(app, "GET", "http://app.test/whoami", [KeyValuePair.Create("X-Forwarded-Host", "app.test:abc")], peer: "10.0.0.1")).Status);
        Assert.Equal(200, (await Send(app, "GET", "http://app.test/whoami", [KeyValuePair.Create("X-Forwarded-Host", "app.test:8443")], peer: "10.0.0.1")).Status);
    }

    [Fact]
    public void TrustHostsMatchesInLinearTime()
    {
        // ^(.+\.)?app\.test$ backtracks quadratically on a long host of dots; the linear engine answers at once, and
        // never by running out of time (which would also be a 404, after 50 ms of CPU per pattern).
        var hosts = new TrustHosts(null, subdomains: true, appUrl: "https://app.test");
        var hostile = string.Concat(Enumerable.Repeat("a.", 50_000)) + "app.tesx";
        Assert.All(hosts.PatternOptions, static o => Assert.True(o.HasFlag(System.Text.RegularExpressions.RegexOptions.NonBacktracking)));
        Assert.False(hosts.IsTrusted(hostile));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
            Assert.False(hosts.IsTrusted(hostile));
        // Ten checks well inside the single 50 ms budget the backtracking engine would spend on each.
        Assert.True(watch.ElapsedMilliseconds < 400, $"{watch.ElapsedMilliseconds} ms for 10 checks");
        Assert.True(hosts.IsTrusted(string.Concat(Enumerable.Repeat("a.", 1_000)) + "app.test"));
        // An application's own pattern with nested quantifiers is exponential for a backtracking engine (it would hit
        // the 50 ms limit on every request); the linear engine answers at once.
        var nested = new TrustHosts([@"(a+)+\.test"], subdomains: false, appUrl: null);
        var evil = new string('a', 40) + "!.test";
        watch.Restart();
        for (var i = 0; i < 10; i++)
            Assert.False(nested.IsTrusted(evil));
        Assert.True(watch.ElapsedMilliseconds < 400, $"{watch.ElapsedMilliseconds} ms for 10 checks of a nested pattern");
        Assert.True(nested.IsTrusted("aaa.test"));
        // A pattern the linear engine cannot run (a backreference) still works, with the time limit.
        var fallback = new TrustHosts([@"(a)\1\.test"], subdomains: false, appUrl: null);
        Assert.False(Assert.Single(fallback.PatternOptions).HasFlag(System.Text.RegularExpressions.RegexOptions.NonBacktracking));
        Assert.True(fallback.IsTrusted("aa.test"));
    }

    [Fact]
    public void TrustProxiesParsesAddressesRangesAndTheCallingPeer()
    {
        Assert.False(new TrustProxies().TrustsAnything);
        Assert.True(new TrustProxies(["*"]).TrustsCallingPeer);
        Assert.True(new TrustProxies(["REMOTE_ADDR"]).TrustsCallingPeer);
        Assert.Equal(2, new TrustProxies(["10.0.0.1, 192.168.0.0/16"]).Networks.Count);
        Assert.Throws<ArgumentException>(() => new TrustProxies(["not-an-ip"]));
        // The Forwarded header (RFC 7239) is not read by LaraNet: refused, never accepted and silently ignored.
        Assert.Throws<ArgumentException>(() => new TrustProxies(["10.0.0.1"], TrustedHeaders.LaravelDefault | TrustedHeaders.Forwarded));
        Assert.Throws<ArgumentException>(() => new TrustProxies(["10.0.0.1"], TrustedHeaders.Forwarded));
        // X-Forwarded-Prefix is read (RequestRootM25Tests), and is in Laravel's default and Traefik's set.
        Assert.Equal(TrustedHeaders.XForwardedPrefix, TrustedHeaders.LaravelDefault & TrustedHeaders.XForwardedPrefix);
        Assert.Equal(TrustedHeaders.XForwardedPrefix, TrustedHeaders.XForwardedTraefik & TrustedHeaders.XForwardedPrefix);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // CORS
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AWildcardOriginWithCredentialsIsRefused()
    {
        var options = new CorsOptions { SupportsCredentials = true };
        var error = Assert.Throws<InvalidOperationException>(() => new HandleCors(options));
        Assert.Contains("supports_credentials", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorsAnswersPreflightsWithoutTheHandlerAndIgnoresDisallowedOrigins()
    {
        var reached = 0;
        var options = new CorsOptions { SupportsCredentials = true, MaxAge = 600 };
        options.AllowedOrigins.Clear();
        options.AllowedOrigins.Add("https://app.test");
        using var app = App(services: s => s.AddSingleton(options), routes: r =>
        {
            r.Get("/api/users", (_, _) => { reached++; return ValueTask.FromResult(Response.Text("users")); });
            r.Post("/api/users", (_, _) => { reached++; return ValueTask.FromResult(Response.Text("created")); });
        });

        var preflight = await Send(app, "OPTIONS", "/api/users", [KeyValuePair.Create("Origin", "https://app.test"), KeyValuePair.Create("Access-Control-Request-Method", "POST")]);
        Assert.Equal(204, preflight.Status);
        Assert.Equal(0, reached);
        Assert.Equal("https://app.test", preflight.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal("true", preflight.Headers.AccessControlAllowCredentials.ToString());
        Assert.Equal("600", preflight.Headers.AccessControlMaxAge.ToString());

        var evil = await Send(app, "OPTIONS", "/api/users", [KeyValuePair.Create("Origin", "https://evil.test"), KeyValuePair.Create("Access-Control-Request-Method", "POST")]);
        Assert.Equal(0, reached);
        Assert.DoesNotContain(evil.Headers.Keys, static k => k.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));

        var get = await Send(app, "GET", "/api/users", [KeyValuePair.Create("Origin", "https://evil.test")]);
        Assert.Equal(1, reached);
        Assert.DoesNotContain(get.Headers.Keys, static k => k.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Origin", get.Headers.Vary.ToString(), StringComparison.Ordinal);

        // Paths outside cors.paths get nothing.
        var web = await Send(app, "GET", "/whoami", [KeyValuePair.Create("Origin", "https://app.test")]);
        Assert.DoesNotContain(web.Headers.Keys, static k => k.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheDefaultCorsConfigAllowsAnyOriginOnApiPathsWithoutCredentials()
    {
        using var app = App(m => m.SkipCorsWhen(static r => r.Path == "/api/skipped"), routes: r =>
        {
            r.Get("/api/open", static (_, _) => ValueTask.FromResult(Response.Text("open")));
            r.Get("/api/skipped", static (_, _) => ValueTask.FromResult(Response.Text("skipped")));
        });
        var open = await Send(app, "GET", "/api/open", [KeyValuePair.Create("Origin", "https://anything.test")]);
        Assert.Equal("*", open.Headers.AccessControlAllowOrigin.ToString());
        Assert.False(open.Headers.ContainsKey("Access-Control-Allow-Credentials"));
        var skipped = await Send(app, "GET", "/api/skipped", [KeyValuePair.Create("Origin", "https://anything.test")]);
        Assert.False(skipped.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // TrimStrings, ConvertEmptyStringsToNull, ValidatePostSize, ValidatePathEncoding
    // ---------------------------------------------------------------------------------------------------------------

    private static ValueTask<Response> Echo(IServiceProvider _, Request request)
        => ValueTask.FromResult(Response.Text(string.Join("|", new[] { "name", "password", "token", "empty" }.Select(k => request.Query(k) ?? "null"))));

    [Fact]
    public async Task InputIsTrimmedAndEmptiesAreNullButPasswordsAreNeverTrimmed()
    {
        using var app = App(routes: r => r.Get("/echo", Echo));
        Assert.Equal("Ada| p |t|null", (await Send(app, "GET", "/echo?name=%20Ada%20&password=%20p%20&token=%20t%20&empty=")).Body);

        using var except = App(m => m.TrimStrings(except: ["token"]), routes: r => r.Get("/echo", Echo));
        Assert.Equal("Ada| p | t |null", (await Send(except, "GET", "/echo?name=%20Ada%20&password=%20p%20&token=%20t%20&empty=")).Body);

        using var removed = App(m => m.Remove<TrimStrings>().Remove<ConvertEmptyStringsToNull>(), routes: r => r.Get("/echo", Echo));
        Assert.Equal(" Ada | p | t |", (await Send(removed, "GET", "/echo?name=%20Ada%20&password=%20p%20&token=%20t%20&empty=")).Body);

        using var skipped = App(m => m.TrimStrings(skipWhen: [static r => r.Header("X-Raw") is not null]), routes: r => r.Get("/echo", Echo));
        Assert.Equal(" Ada | p | t |null", (await Send(skipped, "GET", "/echo?name=%20Ada%20&password=%20p%20&token=%20t%20&empty=", [KeyValuePair.Create("X-Raw", "1")])).Body);
    }

    [Fact]
    public async Task ValidatePostSizeRefusesAnOversizedBodyBeforeReadingIt()
    {
        var reached = false;
        using var app = App(m => m.ValidatePostSize(16), routes: r => r.Post("/upload", (_, _) => { reached = true; return ValueTask.FromResult(Response.Text("ok")); }));
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/upload";
        context.Request.ContentLength = 17;
        var body = new UnreadableStream();
        context.Request.Body = body;
        var response = await app.Kernel.HandleAsync(new Request(context.Request), CancellationToken.None);
        Assert.Equal(413, response.StatusCode);
        Assert.False(reached);
        Assert.False(body.WasRead);

        Assert.Equal(200, (await Send(app, "POST", "/upload", body: "0123456789abcdef", contentType: "text/plain")).Status);
        Assert.Null(new ValidatePostSize().MaxBytes);
        Assert.Equal(8L * 1024 * 1024, ValidatePostSize.ParsePhpSize("8M"));
        Assert.Equal(2L * 1024 * 1024 * 1024, ValidatePostSize.ParsePhpSize("2G"));
        Assert.Equal(512L * 1024, ValidatePostSize.ParsePhpSize("512k"));
    }

    [Theory]
    [InlineData(100_000_000L)]
    [InlineData(null)]
    [InlineData(1_000L)]
    public async Task TheDefaultPostSizeUsesTheServersLimitAndNeverChangesIt(long? serverLimit)
    {
        // An application that raised Kestrel's limit for uploads (or removed it) keeps it: the default never lowers it.
        static (Request Request, SizeFeature Size) Upload(long? limit, long length)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            var size = new SizeFeature { MaxRequestBodySize = limit };
            context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(size);
            context.Request.Method = "POST";
            context.Request.Path = "/upload";
            context.Request.ContentLength = length;
            return (new Request(context.Request), size);
        }
        static ValueTask<Response> Ok(Request _) => ValueTask.FromResult(Response.Text("ok"));

        var (small, smallSize) = Upload(serverLimit, 500);
        Assert.Equal(200, (await new ValidatePostSize().HandleAsync(small, Ok)).StatusCode);
        Assert.Equal(serverLimit, smallSize.MaxRequestBodySize);

        // Over the server's own limit: Laravel's 413 before the body is read, instead of a failed read later.
        var (large, largeSize) = Upload(serverLimit, 200_000_000);
        if (serverLimit is null)
            Assert.Equal(200, (await new ValidatePostSize().HandleAsync(large, Ok)).StatusCode);
        else
            Assert.Equal(413, Assert.Throws<LaraNet.Core.Exceptions.PostTooLargeException>(() => new ValidatePostSize().HandleAsync(large, Ok)).StatusCode);
        Assert.Equal(serverLimit, largeSize.MaxRequestBodySize);

        // An explicit limit is enforced and lowers a larger server limit for the request, so chunked bodies stop there.
        var (explicitly, explicitSize) = Upload(serverLimit, 500);
        await new ValidatePostSize(800).HandleAsync(explicitly, Ok);
        Assert.Equal(serverLimit is { } limit && limit < 800 ? limit : 800, explicitSize.MaxRequestBodySize);
    }

    private sealed class SizeFeature : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }

    private sealed class UnreadableStream : MemoryStream
    {
        public bool WasRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            WasRead = true;
            throw new InvalidOperationException("ValidatePostSize must refuse before the body is read.");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            throw new InvalidOperationException("ValidatePostSize must refuse before the body is read.");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            WasRead = true;
            throw new InvalidOperationException("ValidatePostSize must refuse before the body is read.");
        }
    }

    [Fact]
    public async Task APathThatIsNotUtf8IsABadRequest()
    {
        using var app = App();
        Assert.Equal(400, (await Send(app, "GET", "/whoami%FF")).Status);
        Assert.Equal(404, (await Send(app, "GET", "/%C3%A9t%C3%A9")).Status);
        Assert.True(ValidatePathEncoding.IsValid("/caf%C3%A9"));
        Assert.False(ValidatePathEncoding.IsValid("/caf%E9"));
        Assert.False(ValidatePathEncoding.IsValid("/%C0%AF"));
        // A decoded surrogate pair (an emoji) beside a percent escape is valid UTF-8, as PHP sees it.
        Assert.True(ValidatePathEncoding.IsValid("/caf\u00E9/\U0001F600%20x"));
        Assert.True(ValidatePathEncoding.IsValid("/\U0001F600\U0001F600%C3%A9"));
        Assert.False(ValidatePathEncoding.IsValid("/\uD83D%20x"));
        Assert.False(ValidatePathEncoding.IsValid("/\uDE00%20x"));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Names, parameters, groups and priority
    // ---------------------------------------------------------------------------------------------------------------

    private sealed class Step(List<string> log, string name) : IMiddleware
    {
        public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            log.Add(name);
            return next(request);
        }
    }

    private sealed class First;
    private sealed class Second;

    [Fact]
    public async Task AliasParametersAreParsedOnceWhenTheRouteIsMapped()
    {
        var built = new List<string>();
        var log = new List<string>();
        using var app = App(m => m.Alias("step", p =>
        {
            built.Add(string.Join(",", p));
            var step = new Step(log, "step:" + string.Join(",", p));
            return _ => step;
        }), routes: r => r.Middleware("step:a,b").Group(g => g.Get("/stepped", static (_, _) => ValueTask.FromResult(Response.Text("ok")))));

        for (var i = 0; i < 3; i++)
            Assert.Equal("ok", (await Send(app, "GET", "/stepped")).Body);
        Assert.Equal(["a,b"], built);
        Assert.Equal(["step:a,b", "step:a,b", "step:a,b"], log);
    }

    [Fact]
    public async Task GroupsExpandAndPrioritySortsTheRouteMiddleware()
    {
        var log = new List<string>();
        Func<IServiceProvider, IMiddleware> Tagged(string name, Type? type)
        {
            var step = new Step(log, name);
            Func<IServiceProvider, IMiddleware> factory = _ => step;
            return type is null ? factory : MiddlewareFactory.Tag(factory, type);
        }

        using var app = App(m => m
            .Alias("first", Tagged("first", typeof(First)))
            .Alias("second", Tagged("second", typeof(Second)))
            .Alias("plain", Tagged("plain", null))
            .Group("bundle", "plain", "second")
            .Priority(typeof(First), typeof(Second)),
            routes: r => r.Middleware("bundle", "first").Group(g => g.Get("/sorted", static (_, _) => ValueTask.FromResult(Response.Text("ok")))));

        Assert.Equal("ok", (await Send(app, "GET", "/sorted")).Body);
        // bundle = plain, second; then first. SortedMiddleware moves first before second; plain keeps its place.
        Assert.Equal(["plain", "first", "second"], log);
    }

    [Fact]
    public void UnknownNamesFailWhenTheRouteIsMapped()
    {
        var error = Assert.Throws<InvalidOperationException>(() => App(routes: r => r.Middleware("nope").Group(g => g.Get("/x", static (_, _) => ValueTask.FromResult(Response.Text("ok"))))));
        Assert.Contains("nope", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultCatalogHasLaravelsAliasesAndGroups()
    {
        var catalog = new MiddlewareCatalog();
        foreach (var alias in new[] { "auth", "auth.basic", "auth.session", "cache.headers", "can", "guest", "password.confirm", "precognitive", "signed", "throttle", "verified" })
            Assert.True(catalog.HasAlias(alias), alias);
        Assert.True(catalog.HasGroup("web"));
        Assert.True(catalog.HasGroup("api"));
        Assert.Equal("throttle", MiddlewareCatalog.Parse("throttle:60,1").Name);
        Assert.Equal(new[] { "60", "1" }, MiddlewareCatalog.Parse("throttle:60,1").Parameters);
        Assert.Equal(new[] { "update", "post" }, MiddlewareCatalog.Parse("can:update,post").Parameters);
        Assert.Equal(new[] { string.Empty }, MiddlewareCatalog.Parse("auth:").Parameters);
        Assert.Empty(MiddlewareCatalog.Parse("auth").Parameters);
        Assert.Single(catalog.Resolve("throttle:60,1"));
        Assert.Single(catalog.Resolve("cache.headers:public;max_age=60;etag"));
        Assert.Throws<ArgumentException>(() => catalog.Resolve("cache.headers:"));
        Assert.Throws<ArgumentException>(() => catalog.Resolve("cache.headers:bogus"));
        Assert.Single(catalog.Resolve("cache.headers"));
    }

    [Fact]
    public async Task CacheHeadersByNameSetETagsAndAnswerNotModified()
    {
        using var app = App(routes: r => r.Middleware("cache.headers:public;max_age=60;etag").Group(g =>
            g.Get("/cached", static (_, _) => ValueTask.FromResult(Response.Text("hello")))));
        var first = await Send(app, "GET", "/cached");
        Assert.Equal("max-age=60, public", first.Headers.CacheControl.ToString());
        var etag = first.Headers.ETag.ToString();
        Assert.Equal("\"b5e9c1ad071b3e7fc779cfaa5e523818\"", etag);
        var again = await Send(app, "GET", "/cached", [KeyValuePair.Create("If-None-Match", etag)]);
        Assert.Equal(304, again.Status);
        Assert.Equal(string.Empty, again.Body);
    }

    [Fact]
    public void RemovingOrReplacingADefaultChangesTheGlobalStack()
    {
        using var app = App(m => m.Remove<HandleCors>().Replace<ValidatePostSize>(static _ => new ValidatePostSize(1)));
        var globals = app.DescribeRoutes().First(static r => r.Template == "/whoami").Middleware
            .Where(static m => m.Stage == RouteMiddlewareStage.Global).Select(static m => m.Type?.Name).ToArray();
        Assert.DoesNotContain("HandleCors", globals);
        Assert.Contains("TrustProxies", globals);

        using var only = App(m => m.UseOnly());
        var none = only.DescribeRoutes().First(static r => r.Template == "/whoami").Middleware
            .Where(static m => m.Stage == RouteMiddlewareStage.Global).Select(static m => m.Type?.Name).ToArray();
        Assert.DoesNotContain("TrimStrings", none);
    }
}
