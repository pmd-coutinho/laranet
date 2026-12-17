using System.Diagnostics;
using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static LaraNet.Tests.RouteDiagnosticsM6Tests;

namespace LaraNet.Tests.Routing;

public record ReviewUser(string Id);
public record ReviewPost(string Slug, string Owner);

public sealed class ReviewBinders : IRouteModelBinder<ReviewUser, string>, IKeyedRouteModelBinder<ReviewPost, string>,
    IScopedRouteModelBinder<ReviewUser, ReviewPost, string>, IResourcePolicy<ReviewUser, ReviewPost>, IRouteModelBinder<ReviewPost, string>
{
    public ValueTask<ReviewUser?> BindAsync(string key, CancellationToken ct = default) => ValueTask.FromResult<ReviewUser?>(new(key));
    ValueTask<ReviewPost?> IRouteModelBinder<ReviewPost, string>.BindAsync(string key, CancellationToken ct)
        => ValueTask.FromResult<ReviewPost?>(new(key, key.Split('-')[0]));
    public ValueTask<ReviewPost?> BindAsync(string key, string field, CancellationToken ct = default)
        => ValueTask.FromResult<ReviewPost?>(new(key, key.Split('-')[0]));
    public ValueTask<ReviewPost?> BindAsync(ReviewUser parent, string key, string? field, CancellationToken ct = default)
        => ValueTask.FromResult<ReviewPost?>(key.Split('-')[0] == parent.Id ? new(key, parent.Id) : null);
    public PolicyResult Authorize(ReviewUser user, ReviewPost resource, string ability)
        => user.Id == resource.Owner ? PolicyResult.Allow() : PolicyResult.Deny();
}

[ExplicitRoutes]
public class ReviewPostController
{
    [Get("/p10/users/{user}/posts/{post:slug}")]
    public Response Show(ReviewUser user, ReviewPost post) => Response.Text(user.Id + ":" + post.Slug);
}

[ExplicitRoutes]
[Resource("p15users.posts", Only=["show"], Scoped=true)]
public class ReviewScopedController
{
    public Response Show(ReviewUser p15user, ReviewPost post) => Response.Text(p15user.Id + ":" + post.Slug);
}

[ExplicitRoutes]
[Middleware<M21Marker>]
public class ReviewMiddlewareController
{
    [Get("/p17")]
    public Response Index() => Response.Text("p17");
}

public class RoutingRegressionM21Tests
{
    [Fact]
    public void P20_ResourcesWithMemberActionsOnOneControllerIsUsable()
    {
        var (diagnostics, source) = RunGenerator("""
            [ApiResources("posts", "images", Only=["show"])]
            public class Multi { public Response Show(string post) => Response.Text(post); }
            """);
        Assert.Empty(diagnostics);
        Assert.Contains("/posts/{post}", source);
        Assert.Contains("/images/{post}", source);
    }

    [Fact]
    public async Task P16_WithoutMiddlewareRemovesGroupMiddleware()
    {
        var router = new RadixRouter();
        router.Prefix("/g").Middleware<M21Marker>().Group(g => g.Get("/x", (_, _) => Text("x")).WithoutRouteMiddleware<M21Marker>());
        router.Get("/y", (_, _) => Text("y"), LaraNet.Core.Http.MiddlewareFactory.For<M21Marker>()).WithoutMiddleware<M21Marker>();
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        Assert.Null((await kernel.HandleAsync(Request.Create("GET", "/g/x"), default)).GetHeader("X-Action"));
        Assert.Null((await kernel.HandleAsync(Request.Create("GET", "/y"), default)).GetHeader("X-Action"));
        router.Middleware<M21Marker>().WithoutMiddleware<M21Marker>().Group(g =>
            g.Get("/group", GeneratedDispatchers.ReviewMiddlewareController_Index));
        Assert.Null((await kernel.HandleAsync(Request.Create("GET", "/group"), default)).GetHeader("X-Action"));
    }

    [Fact]
    public async Task P17_WithoutMiddlewareRemovesControllerMiddlewareLikeLaravel()
    {
        var router = new RadixRouter();
        router.Get("/p17", GeneratedDispatchers.ReviewMiddlewareController_Index).WithoutMiddleware<M21Marker>();
        await using var services = ReviewServices();
        var response = await new HttpKernel(services, router).HandleAsync(Request.Create("GET", "/p17"), default);
        Assert.Equal("p17", response.TextBody);
        Assert.Null(response.GetHeader("X-Action"));
    }

    [Fact]
    public async Task P18_MatchAndAny()
    {
        var router = new RadixRouter();
        router.Match(["GET", "POST"], "/m", (_, r) => Text(r.Method));
        router.Any("/a", (_, r) => Text(r.Method));
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        Assert.Equal("POST", (await kernel.HandleAsync(Request.Create("POST", "/m"), default)).TextBody);
        var del = await kernel.HandleAsync(Request.Create("DELETE", "/m"), default);
        Assert.Equal(405, del.StatusCode);
        Assert.Equal("GET, HEAD, POST", del.GetHeader("Allow"));
        Assert.Equal("PATCH", (await kernel.HandleAsync(Request.Create("PATCH", "/a"), default)).TextBody);
    }

    [Fact]
    public async Task P19_FluentScopeBindingsAndWithoutScopedBindings()
    {
        var router = new RadixRouter();
        router.Get("/p15users/{p15user}/posts/{post}", GeneratedDispatchers.ReviewScopedController_Show).ScopeBindings();
        router.Get("/p10/users/{user}/posts/{post:slug}", GeneratedDispatchers.ReviewPostController_Show).WithoutScopedBindings();
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        Assert.Equal(404, (await kernel.HandleAsync(Request.Create("GET", "/p15users/alice/posts/bob-1"), default)).StatusCode);
        Assert.Equal("alice:bob-1", (await kernel.HandleAsync(Request.Create("GET", "/p10/users/alice/posts/bob-1"), default)).TextBody);
    }

    [Fact]
    public async Task P15_ScopedResourceStaysScopedWhenMappedExplicitly()
    {
        var router = new RadixRouter();
        router.Get("/p15users/{p15user}/posts/{post}", GeneratedDispatchers.ReviewScopedController_Show);
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        Assert.Equal(404, (await kernel.HandleAsync(Request.Create("GET", "/p15users/alice/posts/bob-1"), default)).StatusCode);
    }

    private static ValueTask<Response> Text(string s) => ValueTask.FromResult(Response.Text(s));


    [Fact]
    public async Task P01_FallbackDoesNotShadowStaticFiles()
    {
        var root = Directory.CreateTempSubdirectory("m21-probe-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "site.css"), "body{}");
            var services = new ServiceCollection();
            services.AddStaticFiles(root);
            await using var provider = services.BuildServiceProvider();
            var router = new RadixRouter();
            router.Get("/home", (_, _) => Text("home"));
            router.Fallback((_, _) => Text("fallback"));
            var kernel = new HttpKernel(provider, router);
            var response = await kernel.HandleAsync(Request.Create("GET", "/site.css"), default);
            // Laravel never sees /site.css: the web server serves public/. Here the fallback swallows it.
            Assert.Equal(200, response.StatusCode);
            Assert.StartsWith("text/css", response.ContentType);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task P02_NonGetRouteDoesNotShadowStaticFile()
    {
        var root = Directory.CreateTempSubdirectory("m21-probe-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "site.css"), "body{}");
            var services = new ServiceCollection();
            services.AddStaticFiles(root);
            await using var provider = services.BuildServiceProvider();
            var router = new RadixRouter();
            router.Post("/{page}", (_, _) => Text("posted"));
            var kernel = new HttpKernel(provider, router);
            var response = await kernel.HandleAsync(Request.Create("GET", "/site.css"), default);
            Assert.Equal(200, response.StatusCode); // fed4170 served the file; M21 answers 405
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task P03_DuplicateRouteLastRegistrationWins()
    {
        var router = new RadixRouter();
        router.Get("/dup", (_, _) => Text("first"));
        router.Get("/dup", (_, _) => Text("second"));
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var response = await new HttpKernel(provider, router).HandleAsync(Request.Create("GET", "/dup"), default);
        Assert.Equal("second", response.TextBody); // fed4170 and Laravel: last wins
    }

    [Fact]
    public async Task R1_ReRegistrationReplacesTheRouteWhateverItsConstraints()
    {
        var router = new RadixRouter();
        router.Get("/u/{id}", (_, _) => Text("any"));
        router.Get("/u/{id}", (_, _) => Text("number")).WhereNumber("id");
        router.Get("/v/{id}", (_, _) => Text("number")).WhereNumber("id");
        router.Get("/v/{id:int}", (_, _) => Text("typed"));
        router.Get("/w/{id?}", (_, _) => Text("optional"));
        router.Get("/w/{id?}", (_, _) => Text("optional-number")).WhereNumber("id");
        router.Get("/w", (_, _) => Text("bare"));
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var kernel = new HttpKernel(provider, router);
        async Task<(int, string?)> Get(string path)
        {
            var response = await kernel.HandleAsync(Request.Create("GET", path), default);
            return (response.StatusCode, response.TextBody);
        }

        // Laravel keys routes by method and URI, so the constrained registration replaces the unconstrained one.
        Assert.Equal((200, "number"), await Get("/u/5"));
        Assert.Equal(404, (await Get("/u/abc")).Item1);
        Assert.Equal((200, "typed"), await Get("/v/5"));
        Assert.Equal((200, "optional-number"), await Get("/w/5"));
        Assert.Equal(404, (await Get("/w/abc")).Item1);
        Assert.Equal((200, "bare"), await Get("/w"));
        Assert.Equal(["/u/{id}", "/v/{id:int}", "/w/{id?}", "/w"], router.Endpoints.Select(e => e.Template));
    }

    [Fact]
    public async Task R2_CatastrophicLookaroundCostsAboutOneShortTimeoutPerRequest()
    {
        const string evil = "(?=(a+)+b).*";
        var router = new RadixRouter();
        router.Get("/evil/{x}", (_, _) => Text("x")).Where("x", evil);
        router.Post("/evil/{x}", (_, _) => Text("x")).Where("x", evil);
        router.Put("/evil/{x}", (_, _) => Text("x")).Where("x", evil);
        Assert.True(RouteParameterConstraint.FromRegex(evil).UsesBacktracking);
        Assert.False(RouteParameterConstraint.FromRegex("[a-z]+(-[a-z]+)*").UsesBacktracking);
        Assert.Equal(TimeSpan.FromMilliseconds(1), RouteParameterConstraint.BacktrackingTimeout);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var kernel = new HttpKernel(provider, router);

        // Before the fix each route paid its own 10 ms timeout: about 30 ms per warm request here, under 1 ms after.
        // Each run uses a new input so no earlier timeout is remembered; the fastest run discounts scheduler noise.
        var fastest = long.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var segment = new string('a', 3000 + run);
            var sw = Stopwatch.StartNew();
            var response = await kernel.HandleAsync(Request.Create("DELETE", "/evil/" + segment + "/" + segment), default);
            sw.Stop();
            Assert.Equal(404, response.StatusCode); // a timeout is a miss, as PCRE's backtrack limit is in PHP
            fastest = Math.Min(fastest, sw.ElapsedMilliseconds);
        }
        Assert.True(fastest < 15, $"the fastest of three requests took {fastest} ms");
    }


    [Fact]
    public void P05_LN320_NoFalsePositiveForInheritedActions()
    {
        var (diagnostics, source) = RunGenerator("""
            public abstract class BaseCrud { public Response Index(Request request) => Response.Empty(); }
            [ApiResource("photos", Only=["index"])]
            public class Photos : BaseCrud { }
            """);
        Assert.DoesNotContain(diagnostics, d => d.Id == "LN320");
        Assert.Contains("GeneratedDispatchers.Photos_Index", source);
    }

    [Fact]
    public void P06_LN320_ReportedOncePerActionForPartialController()
    {
        var (diagnostics, _) = RunGenerator("""
            [ApiResource("photos", Only=["index"])]
            public partial class Photos { }
            [System.Obsolete]
            public partial class Photos { }
            """);
        Assert.Single(diagnostics, d => d.Id == "LN320");
    }

    [Fact]
    public void P07_TypoInConstraintIsStillReported()
    {
        // fed4170 reported "Unsupported constraint ':itn'"; M21 turns any unknown suffix into a binding field.
        var (diagnostics, _) = RunGenerator("""
            public class C { [Get("/c/{id:itn}")] public Response Show(int id) => Response.Empty(); }
            """);
        Assert.NotEmpty(diagnostics);
    }

    [Fact]
    public void P07b_ResourceMissingThatIsNotAnIdentifierIsReported()
    {
        var (diagnostics, _) = RunGenerator("""
            [ApiResource("photos", Only=["show"], Missing="Other.Missing")]
            public class Photos { public Response Show(string photo) => Response.Empty(); }
            """);
        Assert.Contains(diagnostics, d => d.Id == "LN322");
    }

    [Fact]
    public void P07c_RouteClashBetweenResourceAndAttributeRouteIsReported()
    {
        var (diagnostics, _) = RunGenerator("""
            [ApiResource("photos", Only=["show"])]
            public class Photos { public Response Show(string photo) => Response.Empty(); }
            public class Other { [Get("/photos/{id}")] public Response Find(string id) => Response.Empty(); }
            """);
        Assert.Contains(diagnostics, d => d.Id == "LN321");
    }


    [Theory]
    [InlineData("+1")]
    [InlineData("01")]
    [InlineData("1 ")]
    public void P08_EnumBindingRejectsNonCanonicalNumbers(string raw)
        => Assert.False(RouteBinding.TryBindEnum<M21Category>(raw, out _));

    [Fact]
    public async Task P09_WhereDotStarMatchesSeveralSegmentsLikeLaravel()
    {
        var router = new RadixRouter();
        router.Get("/docs/{path}", (_, r) => Text(r.RouteParam("path")!)).Where("path", ".*");
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var response = await new HttpKernel(provider, router).HandleAsync(Request.Create("GET", "/docs/a/b"), default);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("a/b", response.TextBody);
    }

    [Fact]
    public void P09b_LookaroundRegexIsBounded()
    {
        var router = new RadixRouter();
        router.Get("/evil/{x}", (_, _) => Text("x")).Where("x", "(?=(a+)+b)a+");
        var input = "/evil/" + new string('a', 4000) + "!";
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) Assert.False(router.Match("GET", input).IsMatch);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"5 matches took {sw.ElapsedMilliseconds} ms");
    }


    private static ServiceProvider ReviewServices()
    {
        var services = new ServiceCollection();
        GeneratedRouteRegistry.RegisterControllers(services);
        services.AddScoped<IRouteModelBinder<ReviewUser, string>, ReviewBinders>();
        services.AddScoped<IRouteModelBinder<ReviewPost, string>, ReviewBinders>();
        services.AddKeyedRouteModelBinder<ReviewPost, string, ReviewBinders>();
        services.AddScopedRouteModelBinder<ReviewUser, ReviewPost, string, ReviewBinders>();
        services.AddPolicy<ReviewUser, ReviewPost, ReviewBinders>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task P10_ScopedChildOfAnotherParentIs404()
    {
        var router = new RadixRouter();
        router.Get("/p10/users/{user}/posts/{post:slug}", GeneratedDispatchers.ReviewPostController_Show);
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        Assert.Equal("alice:alice-1", (await kernel.HandleAsync(Request.Create("GET", "/p10/users/alice/posts/alice-1"), default)).TextBody);
        Assert.Equal(404, (await kernel.HandleAsync(Request.Create("GET", "/p10/users/alice/posts/bob-1"), default)).StatusCode);
    }

    [Fact]
    public async Task P10b_CanOnScopedChildAnswers404Not403LikeLaravel()
    {
        var router = new RadixRouter();
        router.Get("/p10/users/{user}/posts/{post:slug}", GeneratedDispatchers.ReviewPostController_Show).Can<ReviewUser, ReviewPost>("view", "post");
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        var request = Request.Create("GET", "/p10/users/alice/posts/bob-1");
        request.SetUser(new ReviewUser("alice"));
        // Laravel: SubstituteBindings (scoped) runs before the can middleware, so the foreign child is 404.
        Assert.Equal(404, (await kernel.HandleAsync(request, default)).StatusCode);
    }


    [Fact]
    public async Task P11_EventStreamKeepsUnicodeLineSeparatorInsideData()
    {
        static async IAsyncEnumerable<StreamedEvent> One() { await Task.Yield(); yield return new("a\u2028b"); }
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Response.Body = new MemoryStream();
        await Response.EventStream(One(), endStreamWith: null).WriteToAsync(ctx.Response, default);
        Assert.Equal("event: update\ndata: a\u2028b\n\n", Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray()));
    }

    [Fact]
    public async Task P12_EventStreamCannotOverrideFrameworkHeaders()
    {
        static async IAsyncEnumerable<StreamedEvent> None() { await Task.Yield(); yield break; }
        var response = Response.EventStream(None(), new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=600" });
        Assert.Equal("no-cache, private", response.GetHeader("Cache-Control"));
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        var overridden = Response.EventStream(None(), new Dictionary<string, string>
            { ["content-type"] = "text/html", ["x-accel-buffering"] = "yes" });
        await overridden.WriteToAsync(ctx.Response,default);
        Assert.Equal("text/event-stream",ctx.Response.ContentType);
        Assert.Equal("no",ctx.Response.Headers["X-Accel-Buffering"].ToString());
    }

    [Fact]
    public async Task P13_HeadOnDownloadSendsNoBody()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "0123456789");
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "HEAD";
            ctx.Response.Body = new MemoryStream();
            await Response.Download(file, "x.txt").WriteToAsync(ctx.Response, default);
            Assert.Equal(0, ((MemoryStream)ctx.Response.Body).Length);
            Assert.Equal(10, ctx.Response.ContentLength);
            Assert.Contains("attachment", ctx.Response.Headers.ContentDisposition.ToString());
        }
        finally { File.Delete(file); }
    }


    private static long Alloc(RadixRouter r, string method, string path)
    {
        for (var i = 0; i < 1000; i++) r.Match(method, path);
        // The fewest bytes of three runs: a one-off runtime allocation (tiering) can land inside one measurement.
        var fewest = long.MaxValue;
        for (var run = 0; run < 3 && fewest > 0; run++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10000; i++) if (!r.Match(method, path).IsMatch && path != "/nope") throw new Exception(path);
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return fewest;
    }

    [Fact]
    public void P14_MatchAllocations()
    {
        var r = new RadixRouter();
        RouteHandler h = (_, _) => ValueTask.FromResult(Response.Empty());
        r.Get("/plain", h);
        r.Get("/users/{id}", h);
        r.Get("/typed/{id:int}", h);
        r.Get("/num/{id}", h).WhereNumber("id");
        r.Get("/rx/{slug}", h).Where("slug", "[a-z-]+");
        r.Get("/opt/{a?}", h);
        r.Post("/onlypost", h);
        var report = string.Join(", ", new[]
        {
            ("GET", "/plain"), ("GET", "/users/42"), ("GET", "/typed/42"), ("GET", "/num/42"), ("GET", "/rx/ab-c"),
            ("GET", "/opt"), ("GET", "/opt/x"), ("HEAD", "/plain"), ("GET", "/nope")
        }.Select(x => $"{x.Item1} {x.Item2}={Alloc(r, x.Item1, x.Item2) / 10000.0}B"));
        Assert.All(report.Split(", "), value => Assert.EndsWith("=0B", value));
    }
    [Fact]
    public void WrongSuffixIsRejectedAtRegistrationAndGeneration()
    {
        var router = new RadixRouter();
        Assert.Throws<FormatException>(() => router.Get("/typo/{id:itn}", (_, _) => Text("wrong")));
        var (diagnostics, _) = RunGenerator("""
            public class Bad { [Get("/typo/{id:itn}")] public Response Show(string id) => Response.Text(id); }
            """);
        Assert.Contains(diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task FallbackIsListedValidatedAndCapturesThePath()
    {
        var router = new RadixRouter();
        router.Fallback((_, q) => Text(q.RouteParam("fallbackPlaceholder")!), MiddlewareChain.Factory<M21Marker>());
        var endpoint = Assert.Single(router.Endpoints);
        Assert.True(endpoint.IsFallback);
        var listing = RouteListing.Describe(router.Endpoints, []);
        Assert.Equal("/{fallbackPlaceholder}", Assert.Single(listing).Template);
        Assert.Contains("(fallback)", RouteListing.Format(listing));
        using var missing = new ServiceCollection().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => RouteBindingValidator.ValidateMiddleware(router.Endpoints, [], missing));
        Assert.Throws<InvalidOperationException>(() => router.Fallback(GeneratedDispatchers.ReviewPostController_Show));
        await using var services = ReviewServices();
        var result = await new HttpKernel(services, router).HandleAsync(Request.Create("GET", "/one/two"), default);
        Assert.Equal("one/two", result.TextBody);
        Assert.Equal("show", result.GetHeader("X-Action"));
    }

    [Fact]
    public async Task WrongMethodNegotiatesHtmlOrJson()
    {
        var router = new RadixRouter();
        router.Web().Group(g => g.Post("/publish", (_, _) => Text("published")));
        await using var services = new ServiceCollection().AddWeb().BuildServiceProvider();
        var kernel = new HttpKernel(services, router);
        var html = await kernel.HandleAsync(Request.Create("GET", "/publish", headers: new() { ["Accept"] = "text/html" }), default);
        Assert.Equal(405, html.StatusCode);
        Assert.Equal("POST", html.GetHeader("Allow"));
        Assert.Contains("405 | Method Not Allowed", html.TextBody);
        var api = await kernel.HandleAsync(Request.Create("GET", "/publish", headers: new() { ["Accept"] = "application/json" }), default);
        Assert.Equal(405, api.StatusCode);
        Assert.Equal("POST", api.GetHeader("Allow"));
        Assert.StartsWith("application/json", api.ContentType);
    }

    [Fact]
    public async Task GroupAliasesPatternsRedirectAndCurrentRoute()
    {
        var router = new RadixRouter();
        router.Patterns(("slug", "[a-z ]+"), ("code", "[0-9]+"));
        router.As("site.").Group(g => g.Get("/entry/{code}", (_, q) => Text(q.CurrentRoute!.Name!)).Name("entry"));
        router.NameGroup("docs.").Group(g => g.Redirect("/old/{slug}", "/new/{slug}").Name("legacy"));
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services, router);
        Assert.False(router.Match("GET","/entry/no").IsMatch);
        Assert.False(router.Match("GET","/old/123").IsMatch);
        Assert.Equal("site.entry", (await kernel.HandleAsync(Request.Create("GET","/entry/12"),default)).TextBody);
        Assert.Equal("/old/a%20b", new UrlGenerator(router).Route("docs.legacy", ("slug", "a b")));
        Assert.Equal("/new/a%20b", (await kernel.HandleAsync(Request.Create("GET","/old/a b"),default)).GetHeader("Location"));
    }

    [Fact]
    public async Task ScopeAndPolicyGroupsCheckTheResolvedChild()
    {
        var router = new RadixRouter();
        router.ScopeBindingsGroup().Can<ReviewUser,ReviewPost>("view","post").Group(g =>
            g.Get("/a/{user}/{post}",GeneratedDispatchers.ReviewPostController_Show));
        router.CanGroup<ReviewUser,ReviewPost>("view","post").Group(g =>
            g.Get("/b/{user}/{post:slug}",GeneratedDispatchers.ReviewPostController_Show));
        await using var services = ReviewServices();
        var kernel = new HttpKernel(services,router);
        foreach (var prefix in new[]{"a","b"})
        {
            async Task<int> Status(string viewer, string slug)
            {
                var request = Request.Create("GET",$"/{prefix}/alice/{slug}");
                request.SetUser(new ReviewUser(viewer));
                return (await kernel.HandleAsync(request,default)).StatusCode;
            }
            Assert.Equal(404,await Status("alice","bob-1"));
            Assert.Equal(403,await Status("bob","alice-1"));
            Assert.Equal(200,await Status("alice","alice-1"));
        }
    }

    [Fact]
    public void ScopedMemberRequiresParentBeforeChild()
    {
        var (diagnostics, _) = RunGenerator("""
            public record Parent(int Id);
            [Resource("parents.issues", Only=["show"], Scoped=true)]
            public class Scoped { public Response Show(Issue issue, Parent parent) => Response.Empty(); }
            """);
        Assert.Contains(diagnostics, d => d.Id == "LN001");
    }

    [Fact]
    public void StartupRequiresScopedAndKeyedServices()
    {
        var router = new RadixRouter();
        router.Get("/users/{p15user}/posts/{post}", GeneratedDispatchers.ReviewScopedController_Show);
        router.Get("/posts/{post:slug}", GeneratedDispatchers.M21Controller_Post);
        using var services = new ServiceCollection().BuildServiceProvider();
        var ex = Assert.Throws<InvalidOperationException>(() => RouteBindingValidator.ValidateServices(router.Endpoints, services));
        Assert.Contains("IScopedRouteModelBinder", ex.Message);
        Assert.Contains("IKeyedRouteModelBinder", ex.Message);
        Assert.Contains("IRouteModelBinder", ex.Message);
    }

    [Fact]
    public async Task InlineDownloadInfersMimeAndUsesSharedValidator()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt");
        try
        {
            await File.WriteAllTextAsync(file, "abc");
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ctx.Response.Body = new MemoryStream();
            await Response.Download(file, disposition: "inline").WriteToAsync(ctx.Response,default);
            Assert.StartsWith("inline",ctx.Response.Headers.ContentDisposition.ToString());
            Assert.Equal("text/plain",ctx.Response.ContentType);
            Assert.EndsWith("-0\"",ctx.Response.Headers.ETag.ToString());
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task EventStreamPrefixesOnlyHttpLineBreaks()
    {
        static async IAsyncEnumerable<StreamedEvent> Events()
        {
            await Task.Yield();
            yield return new("a\rb\r\nc\nd\fe\u0085f\u2029g");
        }
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        await Response.EventStream(Events(), endStreamWith: null).WriteToAsync(ctx.Response,default);
        Assert.Equal("event: update\ndata: a\ndata: b\ndata: c\ndata: d\fe\u0085f\u2029g\n\n",
            Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray()));
    }

    [Fact]
    public void OldStorageAssemblyForwardsPublicTypes()
    {
        var types = typeof(LaraNet.Storage.IStorageDisk).Assembly.GetForwardedTypes();
        Assert.Contains(typeof(LaraNet.Storage.StorageException),types);
        Assert.Contains(typeof(LaraNet.Storage.ContentDispositionFormatter),types);
    }
}
