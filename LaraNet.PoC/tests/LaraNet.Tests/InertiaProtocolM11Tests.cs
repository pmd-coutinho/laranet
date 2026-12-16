using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LaraNet.Tests;

/// <summary>The M11 test app's Inertia middleware: a fixed version, one shared prop, and the test root view.</summary>
public sealed class M11InertiaMiddleware : HandleInertiaRequests
{
    public const string AssetVersion = "v1";

    public override string? Version(Request request) => AssetVersion;

    public override InertiaProps Share(Request request)
        => base.Share(request).Merge(new InertiaProps { { "appName", "LaraNet" } });

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
        => static (r, model) => Views_Inertia_Root.Render(r, model);
}

/// <summary>The middleware with a shared once prop (Laravel's <c>shareOnce()</c>), for the differential test.</summary>
public sealed class M11OnceSharingMiddleware : HandleInertiaRequests
{
    public override string? Version(Request request) => M11InertiaMiddleware.AssetVersion;

    public override InertiaProps Share(Request request)
        => base.Share(request).Merge(new InertiaProps { { "appName", "LaraNet" } });

    public override InertiaProps ShareOnce(Request request)
        => new() { { "countries", global::LaraNet.Core.Inertia.Inertia.Once(static () => new[] { "PT", "UK" }) } };

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
        => static (r, model) => Views_Inertia_Root.Render(r, model);
}

/// <summary>The middleware with every message per field (Laravel's <c>$withAllErrors</c>), for the differential test.</summary>
public sealed class M11AllErrorsMiddleware : HandleInertiaRequests
{
    public override string? Version(Request request) => M11InertiaMiddleware.AssetVersion;

    public override InertiaProps Share(Request request)
        => base.Share(request).Merge(new InertiaProps { { "appName", "LaraNet" } });

    protected override bool WithAllErrors => true;

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
        => static (r, model) => Views_Inertia_Root.Render(r, model);
}

/// <summary>A policy that denies everyone, as route middleware before the action (Laravel's <c>can</c> middleware).</summary>
public sealed class M11DenyMiddleware : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        => new(Response.Error("This action is unauthorized.", 403));
}

/// <summary>
/// The M11 test classes that share one host's state run one at a time. (<see cref="M11FormController"/>'s call counter
/// used to be static and was the reason for this collection; it now belongs to each app.)
/// </summary>
[CollectionDefinition(M11SharedState.Name)]
public sealed class M11SharedState
{
    public const string Name = "M11 shared state";
}

/// <summary>A form route for the validation, redirect and Precognition tests.</summary>
public sealed class M11FormController
{
    // Per instance (each app registers its own singleton): a static counter could see another class's requests.
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    [Put("/m11/form")]
    public Response Update([FromBody] SignupForm form, Request request)
    {
        Interlocked.Increment(ref _calls);
        return Redirect.To("/m11/basic").InertiaFlash(request, "status", $"Saved {form.Name}.");
    }

    [Post("/m11/precognitive")]
    public Response Store([FromBody] SignupForm form)
    {
        Interlocked.Increment(ref _calls);
        return Response.Text("stored");
    }

    [Put("/m11/all-errors/form")]
    public Response UpdateAll([FromBody] SignupForm form) => Redirect.To("/m11/basic");
}

public sealed record M11Item(int Id, string Name);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(M11Item))]
[JsonSerializable(typeof(List<M11Item>))]
[JsonSerializable(typeof(ScrollPage<M11Item>))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, bool>))]
internal sealed partial class M11JsonContext : JsonSerializerContext;

/// <summary>A test app with one route per Inertia feature, served over live HTTP for a test class.</summary>
public sealed class M11InertiaHost : IAsyncLifetime
{
    public static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly int _port;
    private readonly Action<InertiaOptions>? _configure;
    private readonly Action<IServiceCollection>? _services;
    private Application? _app;
    private BrowserHost? _host;

    public M11InertiaHost() : this(TestPorts.Free()) { }

    internal M11InertiaHost(int port, Action<InertiaOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        _port = port;
        _configure = configure;
        _services = services;
    }

    public int Lazy;
    public HttpClient Client { get; private set; } = null!;

    public Browser NewBrowser() => new(Client);

    /// <summary>This host's form controller, whose call counter shows whether the action ran.</summary>
    public M11FormController FormController => _app!.Services.GetRequiredService<M11FormController>();

    public async Task InitializeAsync()
    {
        _app = Build(this, _configure, _services);
        _host = await BrowserHost.StartAsync(_app, _port);
        Client = Browser.CreateClient(_host.BaseAddress);
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        if (_host is not null)
            await _host.DisposeAsync();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    internal static Application Build(M11InertiaHost? owner = null, Action<InertiaOptions>? configure = null, Action<IServiceCollection>? services = null)
        => Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddInertia(o =>
                {
                    o.JsonTypeInfoResolver = M11JsonContext.Default;
                    o.Time = new ManualTimeProvider(Now);
                    o.Ssr.Enabled = false;
                    configure?.Invoke(o);
                });
                s.AddInertiaMiddleware<M11InertiaMiddleware>();
                s.AddInertiaErrorPages(static (status, _, message) => status is 403 or 404 or 503
                    ? new InertiaErrorPage("Error", new InertiaProps { { "status", status }, { "message", message ?? "" } })
                    : null);
                s.AddSingleton<M11FormController>();
                s.AddSingleton<M11OnceSharingMiddleware>();
                s.AddSingleton<M11AllErrorsMiddleware>();
                s.AddSingleton<M11DenyMiddleware>();
                services?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router => Routes(router, owner)))
            .Build();

    private static void Routes(IRouter router, M11InertiaHost? owner)
    {
        static RouteHandler Page(string component, Func<Request, InertiaProps> props)
            => (_, request) => Inertia.Render(request, component, props(request));

        router.Web().Group(web => web.Get("/m11/login", (_, _) => new ValueTask<Response>(Response.Text("login"))).Name("login"));
        // Outside the Inertia middleware: only StartSession's EnsureGetOnRedirect converts (PUT, PATCH, DELETE).
        router.Web().Group(web =>
        {
            web.Put("/m11/plain-redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
            web.Map("QUERY", "/m11/plain-redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
        });
        router.Web().Middleware<M11OnceSharingMiddleware>().Group(web =>
            web.Get("/m11/shared-once", Page("SharedOnce", _ => new InertiaProps { { "plain", 1 } })));
        router.Web().Middleware<M11AllErrorsMiddleware>().Group(web =>
        {
            web.Get("/m11/all-errors/status", Page("Status", _ => new InertiaProps()));
            web.Put("/m11/all-errors/form", GeneratedDispatchers.M11FormController_UpdateAll);
        });
        router.Web().Middleware<M11InertiaMiddleware>().Group(web =>
        {
            web.Get("/m11/basic", Page("Basic", _ => new InertiaProps { { "title", "</script><script>alert(1)</script>" }, { "path", "a/b" } }));
            web.Get("/m11/view-data", (_, request) => Inertia.Render(request, "Basic", new InertiaProps(), 200,
                new Dictionary<string, object?> { ["title"] = "From view data" }));
            web.Get("/m11/partial", Page("Partial", request => new InertiaProps
            {
                { "a", "A" },
                { "b", () => { if (owner is not null) Interlocked.Increment(ref owner.Lazy); return "B"; } },
                { "nested", new InertiaProps { { "x", 1 }, { "y", 2 } } },
                { "always", Inertia.Always("kept") },
                { "optional", Inertia.Optional(() => "O") },
            }));
            web.Get("/m11/deferred", Page("Deferred", _ => new InertiaProps
            {
                { "plain", 1 },
                { "d1", Inertia.Defer(() => "one") },
                { "d2", Inertia.Defer(() => "two", "sidebar") },
                { "d3", Inertia.Defer(new Func<string>(static () => throw new InvalidOperationException("boom")), rescue: true) },
            }));
            web.Get("/m11/merge", Page("Merge", _ => new InertiaProps
            {
                { "m", Inertia.Merge(new List<M11Item> { new(1, "a") }).MatchOn("id") },
                { "p", Inertia.Merge(new[] { 1, 2 }).Prepend() },
                { "dm", Inertia.DeepMerge(new InertiaProps { { "k", 1 } }) },
            }));
            web.Get("/m11/once", Page("Once", _ => new InertiaProps
            {
                { "plans", Inertia.Once(() => new[] { 1, 2, 3 }) },
                { "rates", Inertia.Once(() => 42).Until(TimeSpan.FromHours(1)) },
                { "shared", Inertia.Once(() => 7).As("shared-key") },
            }));
            web.Get("/m11/scroll", Page("Scroll", request =>
            {
                var page = int.TryParse(request.Query("page"), out var n) ? n : 2;
                return new InertiaProps
                {
                    { "items", Inertia.Scroll(new ScrollPage<M11Item>([new(page, "item " + page)], page, page < 3)) },
                };
            }));
            web.Get("/m11/history", (_, request) =>
            {
                Inertia.EncryptHistory(request);
                return Inertia.Render(request, "History");
            });
            web.Post("/m11/clear-history", (_, request) =>
            {
                Inertia.ClearHistory(request);
                return new ValueTask<Response>(Redirect.To("/m11/basic"));
            });
            web.Post("/m11/preserve-fragment", (_, request) =>
                new ValueTask<Response>(Redirect.To("/m11/basic").PreserveFragment(request)));
            web.Post("/m11/flash", (_, request) =>
                new ValueTask<Response>(Redirect.To("/m11/basic").InertiaFlash(request, "status", "Flashed.")));
            web.Put("/m11/redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
            web.Patch("/m11/redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
            web.Delete("/m11/redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
            web.Post("/m11/redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
            web.Get("/m11/fragment", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic#section")));
            web.Get("/m11/empty", (_, _) => new ValueTask<Response>(Response.Empty(200)));
            web.Get("/m11/location", (_, request) => new ValueTask<Response>(Inertia.Location(request, "https://example.com/away")));
            web.Get("/m11/forbidden", (_, _) => new ValueTask<Response>(Response.Error("Not yours.", 403)));
            web.Get("/m11/teapot", (_, _) => new ValueTask<Response>(Response.Error("Short and stout.", 418)));
            web.Get("/m11/unauthenticated", (_, _) => new ValueTask<Response>(Response.Error("Unauthenticated.", 401)));
            web.Get("/m11/status", Page("Status", _ => new InertiaProps()));
            web.Put("/m11/form", GeneratedDispatchers.M11FormController_Update);
            web.Post("/m11/precognitive", GeneratedDispatchers.M11FormController_Store,
                static services => services.GetRequiredService<HandlePrecognitiveRequests>());
            web.Get("/m11/precognitive-page", Page("Status", _ => new InertiaProps()),
                static services => services.GetRequiredService<HandlePrecognitiveRequests>());
            web.Post("/m11/precognitive-denied", GeneratedDispatchers.M11FormController_Store,
                static services => services.GetRequiredService<HandlePrecognitiveRequests>(),
                static services => services.GetRequiredService<M11DenyMiddleware>());

            // An Inertia page rendered with an error status (Laravel: Inertia::render(...)->toResponse($request)->setStatusCode($code)).
            foreach (var code in new[] { 403, 404, 419, 422 })
                web.Get($"/m11/render-{code}", (_, request) => Inertia.Render(request, "Missing", new InertiaProps { { "slug", "abc" } }, code));
            web.Map("QUERY", "/m11/redirect", (_, _) => new ValueTask<Response>(Redirect.To("/m11/basic")));
            web.Get("/m11/big-integers", (_, request) =>
            {
                Inertia.PreserveBigIntegers(request);
                return Inertia.Render(request, "Big", new InertiaProps
                {
                    { "big", 9007199254740993L },
                    { "small", 42 },
                    { "list", new[] { 1L, long.MaxValue } },
                });
            });
            web.Get("/m11/dots", Page("Dots", _ => new InertiaProps
            {
                { "auth.user", new Dictionary<string, string> { ["name"] = "Ada" } },
                { "auth.role", "admin" },
                { "plain", 1 },
            }));
            web.Get("/m11/shared-once-inline", (_, request) =>
            {
                Inertia.Share(request, "flags", Inertia.Once(static () => new Dictionary<string, bool> { ["beta"] = true }));
                return Inertia.Render(request, "SharedOnce", new InertiaProps { { "plain", 1 } });
            });
        });
    }
}

/// <summary>
/// M11: the Inertia v3 protocol, one test per request header and page field, over live HTTP. The expected values are
/// what the Laravel adapter (inertiajs/inertia-laravel 3.8) sends; the differential test in
/// <see cref="InertiaDifferentialM11Tests"/> checks the same against a running Laravel app.
/// </summary>
[Collection(M11SharedState.Name)]
public sealed class InertiaProtocolM11Tests(M11InertiaHost host) : IClassFixture<M11InertiaHost>
{
    private static void Inertia(HttpRequestMessage message, string? version = M11InertiaMiddleware.AssetVersion)
    {
        message.Headers.TryAddWithoutValidation("X-Inertia", "true");
        message.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        message.Headers.Remove("Accept");
        message.Headers.TryAddWithoutValidation("Accept", "text/html, application/xhtml+xml");
        if (version is not null)
            message.Headers.TryAddWithoutValidation("X-Inertia-Version", version);
    }

    private static Action<HttpRequestMessage> InertiaWith(params (string Name, string Value)[] headers) => message =>
    {
        Inertia(message);
        foreach (var (name, value) in headers)
            message.Headers.TryAddWithoutValidation(name, value);
    };

    private async Task<JsonObject> VisitAsync(Browser browser, string path, params (string Name, string Value)[] headers)
    {
        using var response = await browser.GetAsync(path, InertiaWith(headers));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("X-Inertia")));
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        return JsonNode.Parse(browser.LastBody!)!.AsObject();
    }

    private static JsonObject PageFromHtml(string html)
    {
        const string open = "<script data-page=\"app\" type=\"application/json\">";
        var start = html.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, html);
        start += open.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return JsonNode.Parse(html[start..end])!.AsObject();
    }

    private static string[] Keys(JsonNode? node) => node!.AsObject().Select(static p => p.Key).ToArray();

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(static n => n!.GetValue<string>()).ToArray();

    private static string[] Vary(HttpResponseMessage response)
        => response.Headers.Vary.SelectMany(static v => v.Split(',', StringSplitOptions.TrimEntries)).ToArray();

    // ------------------------------------------------------------------------------------------ first visit

    [Fact]
    public async Task FirstVisit_RendersTheRootViewWithThePageInAScriptElement()
    {
        var browser = host.NewBrowser();
        using var response = await browser.GetAsync("/m11/basic");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.Contains("X-Inertia", Vary(response));
        Assert.False(response.Headers.Contains("X-Inertia"));
        var html = browser.LastBody!;
        Assert.Contains("<div id=\"app\"></div>", html);
        // JSON_HEX_TAG and escaped slashes, as Laravel's json_encode writes them: the payload cannot end the script.
        Assert.DoesNotContain("</script><script>alert", html);
        Assert.Contains("\\u003C\\/script\\u003E", html);
        Assert.Contains("a\\/b", html);
        var page = PageFromHtml(html);
        Assert.Equal(["component", "props", "url", "version", "sharedProps"], Keys(page));
        Assert.Equal("Basic", (string?)page["component"]);
        Assert.Equal("/m11/basic", (string?)page["url"]);
        Assert.Equal("v1", (string?)page["version"]);
        Assert.Equal(["errors", "appName", "title", "path"], Keys(page["props"]));
        Assert.Equal("</script><script>alert(1)</script>", (string?)page["props"]!["title"]);
        Assert.Empty(page["props"]!["errors"]!.AsObject());
    }

    [Fact]
    public async Task FirstVisit_PassesViewDataToTheRootView()
    {
        var browser = host.NewBrowser();
        using var response = await browser.GetAsync("/m11/view-data");
        Assert.Contains("<title>From view data</title>", browser.LastBody);
        Assert.DoesNotContain("From view data", JsonSerializer.Serialize(PageFromHtml(browser.LastBody!)));
    }

    // ------------------------------------------------------------------------------------------ X-Inertia

    [Fact]
    public async Task InertiaVisit_AnswersJsonWithXInertiaAndVary()
    {
        var browser = host.NewBrowser();
        using var response = await browser.GetAsync("/m11/basic", m => Inertia(m));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("X-Inertia")));
        Assert.Contains("X-Inertia", Vary(response));
        var page = JsonNode.Parse(browser.LastBody!)!.AsObject();
        Assert.Equal("Basic", (string?)page["component"]);
        Assert.Equal(["errors", "appName"], Strings(page["sharedProps"]));
    }

    [Fact]
    public async Task Url_KeepsTheTrailingSlashAndNormalizesTheQuery()
    {
        var browser = host.NewBrowser();
        Assert.Equal("/m11/basic/", (string?)(await VisitAsync(browser, "/m11/basic/"))["url"]);
        Assert.Equal("/m11/basic?a=1&b=hello%20world", (string?)(await VisitAsync(browser, "/m11/basic?b=hello+world&a=1"))["url"]);
    }

    // ------------------------------------------------------------------------------------------ X-Inertia-Version

    [Fact]
    public async Task StaleVersion_OnGet_Answers409WithTheLocation_AndKeepsTheFlash()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/basic");
        using (var flash = await browser.PostFormAsync("/m11/flash", withToken: false, configure: m =>
        {
            Inertia(m);
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!));
        }))
            Assert.Equal(HttpStatusCode.Found, flash.StatusCode);

        using (var stale = await browser.GetAsync("/m11/basic", m => Inertia(m, "old-version")))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(new Uri(host.Client.BaseAddress!, "/m11/basic").ToString(), Assert.Single(stale.Headers.GetValues("X-Inertia-Location")));
            Assert.False(stale.Headers.Contains("X-Inertia"));
        }

        // The flash survived the 409: the full reload still shows it, once.
        using var reload = await browser.GetAsync("/m11/basic");
        Assert.Equal("Flashed.", (string?)PageFromHtml(browser.LastBody!)["flash"]!["status"]);
        Assert.Null((await VisitAsync(browser, "/m11/basic"))["flash"]);
    }

    [Fact]
    public async Task StaleVersion_OnPost_IsNotAConflict()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/basic");
        using var response = await browser.PostFormAsync("/m11/redirect", withToken: false, configure: m =>
        {
            Inertia(m, "old-version");
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!));
        });
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
    }

    // ------------------------------------------------------------------------------------------ partial reloads

    [Fact]
    public async Task PartialData_SendsOnlyTheNamedPropsAndTheAlwaysProps_AndSkipsTheOthersClosures()
    {
        var browser = host.NewBrowser();
        var before = Volatile.Read(ref host.Lazy);
        var page = await VisitAsync(browser, "/m11/partial", ("X-Inertia-Partial-Component", "Partial"), ("X-Inertia-Partial-Data", "a,nested.y"));
        Assert.Equal(["errors", "a", "nested", "always"], Keys(page["props"]));
        Assert.Equal(["y"], Keys(page["props"]!["nested"]));
        Assert.Equal(before, Volatile.Read(ref host.Lazy));
    }

    [Fact]
    public async Task PartialExcept_DropsTheNamedProps()
    {
        // Laravel: a partial reload with only an except list sends every other prop, the optional ones included.
        var page = await VisitAsync(host.NewBrowser(), "/m11/partial",
            ("X-Inertia-Partial-Component", "Partial"), ("X-Inertia-Partial-Except", "a,appName"));
        Assert.Equal(["errors", "b", "nested", "always", "optional"], Keys(page["props"]));
    }

    [Fact]
    public async Task PartialForAnotherComponent_IsAFullVisit()
    {
        var page = await VisitAsync(host.NewBrowser(), "/m11/partial", ("X-Inertia-Partial-Component", "Other"), ("X-Inertia-Partial-Data", "a"));
        Assert.Equal(["errors", "appName", "a", "b", "nested", "always"], Keys(page["props"]));
    }

    [Fact]
    public async Task OptionalProps_AreOnlySentWhenAsked()
    {
        var browser = host.NewBrowser();
        Assert.DoesNotContain("optional", Keys((await VisitAsync(browser, "/m11/partial"))["props"]));
        var page = await VisitAsync(browser, "/m11/partial", ("X-Inertia-Partial-Component", "Partial"), ("X-Inertia-Partial-Data", "optional"));
        Assert.Equal("O", (string?)page["props"]!["optional"]);
    }

    // ------------------------------------------------------------------------------------------ deferred and rescued props

    [Fact]
    public async Task DeferredProps_AreListedByGroup_ThenResolvedByAPartialReload()
    {
        var browser = host.NewBrowser();
        var first = await VisitAsync(browser, "/m11/deferred");
        Assert.Equal(["errors", "appName", "plain"], Keys(first["props"]));
        var deferred = first["deferredProps"]!.AsObject();
        Assert.Equal(["default", "sidebar"], Keys(deferred));
        Assert.Equal(["d1", "d3"], Strings(deferred["default"]));
        Assert.Equal(["d2"], Strings(deferred["sidebar"]));

        var reload = await VisitAsync(browser, "/m11/deferred", ("X-Inertia-Partial-Component", "Deferred"), ("X-Inertia-Partial-Data", "d1,d3"));
        Assert.Equal("one", (string?)reload["props"]!["d1"]);
        Assert.Null(reload["deferredProps"]);
        // A rescued prop that threw is left out and named, so the client can show its fallback.
        Assert.DoesNotContain("d3", Keys(reload["props"]));
        Assert.Equal(["d3"], Strings(reload["rescuedProps"]));
    }

    // ------------------------------------------------------------------------------------------ merge props and X-Inertia-Reset

    [Fact]
    public async Task MergeProps_AreListed_AndResetDropsThem()
    {
        var browser = host.NewBrowser();
        var page = await VisitAsync(browser, "/m11/merge");
        Assert.Equal(["m"], Strings(page["mergeProps"]));
        Assert.Equal(["p"], Strings(page["prependProps"]));
        Assert.Equal(["dm"], Strings(page["deepMergeProps"]));
        Assert.Equal(["m.id"], Strings(page["matchPropsOn"]));
        Assert.Equal(["errors", "appName", "m", "p", "dm"], Keys(page["props"]));

        var reset = await VisitAsync(browser, "/m11/merge",
            ("X-Inertia-Partial-Component", "Merge"), ("X-Inertia-Partial-Data", "m,p"), ("X-Inertia-Reset", "m"));
        Assert.Null(reset["mergeProps"]);
        Assert.Equal(["p"], Strings(reset["prependProps"]));
    }

    // ------------------------------------------------------------------------------------------ once props

    [Fact]
    public async Task OnceProps_AreListedWithTheirExpiry_AndSkippedWhenTheClientHasThem()
    {
        var browser = host.NewBrowser();
        var page = await VisitAsync(browser, "/m11/once");
        var once = page["onceProps"]!.AsObject();
        Assert.Equal(["plans", "rates", "shared-key"], Keys(once));
        Assert.Equal("plans", (string?)once["plans"]!["prop"]);
        // Present and null without an expiry (Laravel: 'expiresAt' => $prop->expiresAt()), not left out.
        Assert.True(once["plans"]!.AsObject().ContainsKey("expiresAt"));
        Assert.Null(once["plans"]!["expiresAt"]);
        Assert.Equal(M11InertiaHost.Now.AddHours(1).ToUnixTimeMilliseconds(), (long)once["rates"]!["expiresAt"]!);
        Assert.Equal("shared", (string?)once["shared-key"]!["prop"]);

        var again = await VisitAsync(browser, "/m11/once", ("X-Inertia-Except-Once-Props", "plans,shared-key"));
        Assert.Equal(["errors", "appName", "rates"], Keys(again["props"]));
        Assert.Equal(["plans", "rates", "shared-key"], Keys(again["onceProps"]));
    }

    // ------------------------------------------------------------------------------------------ scroll props

    [Fact]
    public async Task ScrollProps_CarryThePageMetadata_AndMergeAtTheirWrapper()
    {
        var browser = host.NewBrowser();
        var page = await VisitAsync(browser, "/m11/scroll?page=2");
        var items = page["scrollProps"]!["items"]!.AsObject();
        Assert.Equal("page", (string?)items["pageName"]);
        Assert.Equal(1, (int)items["previousPage"]!);
        Assert.Equal(3, (int)items["nextPage"]!);
        Assert.Equal(2, (int)items["currentPage"]!);
        Assert.False((bool)items["reset"]!);
        Assert.Equal(["items.data"], Strings(page["mergeProps"]));
        Assert.Equal(["data"], Keys(page["props"]!["items"]));

        var previous = await VisitAsync(browser, "/m11/scroll?page=1",
            ("X-Inertia-Partial-Component", "Scroll"), ("X-Inertia-Partial-Data", "items"), ("X-Inertia-Infinite-Scroll-Merge-Intent", "prepend"));
        Assert.Equal(["items.data"], Strings(previous["prependProps"]));
        Assert.Null(previous["mergeProps"]);
        Assert.Null((JsonNode?)previous["scrollProps"]!["items"]!["previousPage"]);

        var reset = await VisitAsync(browser, "/m11/scroll?page=3",
            ("X-Inertia-Partial-Component", "Scroll"), ("X-Inertia-Partial-Data", "items"), ("X-Inertia-Reset", "items"));
        Assert.True((bool)reset["scrollProps"]!["items"]!["reset"]!);
        Assert.Null(reset["mergeProps"]);
    }

    // ------------------------------------------------------------------------------------------ history, fragment, flash

    [Fact]
    public async Task EncryptHistory_IsSent()
        => Assert.True((bool)(await VisitAsync(host.NewBrowser(), "/m11/history"))["encryptHistory"]!);

    [Fact]
    public async Task ClearHistoryAndPreserveFragment_SurviveTheRedirect_Once()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/basic");
        foreach (var (path, field) in new[] { ("/m11/clear-history", "clearHistory"), ("/m11/preserve-fragment", "preserveFragment") })
        {
            using (var redirect = await browser.PostFormAsync(path, withToken: false, configure: m =>
            {
                Inertia(m);
                m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!));
            }))
                Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
            Assert.True((bool)(await VisitAsync(browser, "/m11/basic"))[field]!);
            Assert.Null((await VisitAsync(browser, "/m11/basic"))[field]);
        }
    }

    // ------------------------------------------------------------------------------------------ redirects

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task RedirectAfterPutPatchOrDelete_Is303(string method)
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/basic");
        var token = WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!);
        using (var inertia = await browser.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/m11/redirect"), m =>
        {
            Inertia(m);
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        }))
            Assert.Equal(HttpStatusCode.SeeOther, inertia.StatusCode);
        using (var plain = await browser.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/m11/redirect"),
            m => m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token)))
            Assert.Equal(HttpStatusCode.Found, plain.StatusCode);
        using (var post = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/m11/redirect"), m =>
        {
            Inertia(m);
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        }))
            Assert.Equal(HttpStatusCode.Found, post.StatusCode);
    }

    [Fact]
    public async Task RedirectWithAFragment_Is409WithXInertiaRedirect_ExceptForPrefetch()
    {
        var browser = host.NewBrowser();
        using (var response = await browser.GetAsync("/m11/fragment", m => Inertia(m)))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("/m11/basic#section", Assert.Single(response.Headers.GetValues("X-Inertia-Redirect")));
        }
        using (var prefetch = await browser.GetAsync("/m11/fragment", InertiaWith(("Purpose", "prefetch"))))
            Assert.Equal(HttpStatusCode.Found, prefetch.StatusCode);
        using (var plain = await browser.GetAsync("/m11/fragment"))
            Assert.Equal(HttpStatusCode.Found, plain.StatusCode);
    }

    [Fact]
    public async Task EmptyResponse_RedirectsBack()
    {
        var browser = host.NewBrowser();
        using var response = await browser.GetAsync("/m11/empty", m =>
        {
            Inertia(m);
            m.Headers.Referrer = new Uri(host.Client.BaseAddress!, "/m11/status");
        });
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.EndsWith("/m11/status", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Location_Is409ForInertiaVisits_AndARedirectOtherwise()
    {
        var browser = host.NewBrowser();
        using (var inertia = await browser.GetAsync("/m11/location", m => Inertia(m)))
        {
            Assert.Equal(HttpStatusCode.Conflict, inertia.StatusCode);
            Assert.Equal("https://example.com/away", Assert.Single(inertia.Headers.GetValues("X-Inertia-Location")));
        }
        using (var plain = await browser.GetAsync("/m11/location"))
        {
            Assert.Equal(HttpStatusCode.Found, plain.StatusCode);
            Assert.Equal("https://example.com/away", plain.Headers.Location!.OriginalString);
        }
    }

    // ------------------------------------------------------------------------------------------ validation, errors, flash

    [Fact]
    public async Task FailedValidation_RedirectsBackWith303_AndSharesTheFirstErrorPerField()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/status");
        var token = WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!);
        var before = host.FormController.Calls;
        using (var response = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/m11/form")
        {
            Content = JsonContent(new { name = "", age = 5 })
        }, m =>
        {
            Inertia(m);
            m.Headers.Referrer = new Uri(host.Client.BaseAddress!, "/m11/status");
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        }))
        {
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
            Assert.EndsWith("/m11/status", response.Headers.Location!.OriginalString);
        }
        Assert.Equal(before, host.FormController.Calls);
        var errors = (await VisitAsync(browser, "/m11/status"))["props"]!["errors"]!.AsObject();
        Assert.Equal("The name field is required.", (string?)errors["name"]);
        Assert.Equal("The age must be between 13 and 120.", (string?)errors["age"]);
        Assert.Empty((await VisitAsync(browser, "/m11/status"))["props"]!["errors"]!.AsObject());
    }

    [Fact]
    public async Task ErrorBag_NestsTheErrorsUnderTheBag()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/status");
        var token = WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!);
        using (await browser.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/m11/form") { Content = JsonContent(new { name = "", age = 30 }) }, m =>
        {
            Inertia(m);
            m.Headers.TryAddWithoutValidation("X-Inertia-Error-Bag", "signup");
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        })) { }
        // The client sends the bag again on the GET that follows the redirect; the errors are nested under it.
        var errors = (await VisitAsync(browser, "/m11/status", ("X-Inertia-Error-Bag", "signup")))["props"]!["errors"]!.AsObject();
        Assert.Equal(["signup"], Keys(errors));
        Assert.Equal("The name field is required.", (string?)errors["signup"]!["name"]);
    }

    [Fact]
    public async Task SuccessfulForm_FlashesInertiaFlashData_ForTheNextPageOnly()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/status");
        var token = WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!);
        using (var response = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/m11/form") { Content = JsonContent(new { name = "Ada", age = 36 }) }, m =>
        {
            Inertia(m);
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        }))
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var page = await VisitAsync(browser, "/m11/basic");
        Assert.Equal("Saved Ada.", (string?)page["flash"]!["status"]);
        Assert.Equal(["component", "props", "url", "version", "sharedProps", "flash"], Keys(page));
        Assert.Null((await VisitAsync(browser, "/m11/basic"))["flash"]);
    }

    [Fact]
    public async Task Unauthenticated_RedirectsToTheLoginRoute()
    {
        var browser = host.NewBrowser();
        using var response = await browser.GetAsync("/m11/unauthenticated", m => Inertia(m));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.EndsWith("/m11/login", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task ErrorPages_AreInertiaPagesWhereTheAppAsksForThem()
    {
        var browser = host.NewBrowser();
        using (var response = await browser.GetAsync("/m11/forbidden", m => Inertia(m)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("true", Assert.Single(response.Headers.GetValues("X-Inertia")));
            var page = JsonNode.Parse(browser.LastBody!)!;
            Assert.Equal("Error", (string?)page["component"]);
            Assert.Equal(403, (int)page["props"]!["status"]!);
            Assert.Equal("LaraNet", (string?)page["props"]!["appName"]);
        }
        using (var html = await browser.GetAsync("/m11/forbidden"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, html.StatusCode);
            Assert.Equal("Error", (string?)PageFromHtml(browser.LastBody!)["component"]);
        }
        // A status the app does not render as a page keeps the HTML error page.
        using (var teapot = await browser.GetAsync("/m11/teapot", m => Inertia(m)))
        {
            Assert.Equal((HttpStatusCode)418, teapot.StatusCode);
            Assert.False(teapot.Headers.Contains("X-Inertia"));
            Assert.Equal("text/html", teapot.Content.Headers.ContentType!.MediaType);
        }
    }

    // ------------------------------------------------------------------------------------------ Precognition

    [Fact]
    public async Task Precognition_ValidatesWithoutRunningTheAction()
    {
        var browser = host.NewBrowser();
        await browser.GetAsync("/m11/status");
        var token = WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!);
        var before = host.FormController.Calls;

        Task<HttpResponseMessage> Precognitive(object body, string? only = null)
            => browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/m11/precognitive") { Content = JsonContent(body) }, m =>
            {
                m.Headers.TryAddWithoutValidation("Precognition", "true");
                m.Headers.TryAddWithoutValidation("Accept", "application/json");
                m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
                if (only is not null)
                    m.Headers.TryAddWithoutValidation("Precognition-Validate-Only", only);
            });

        using (var valid = await Precognitive(new { name = "Ada", age = 36 }))
        {
            Assert.Equal(HttpStatusCode.NoContent, valid.StatusCode);
            Assert.Equal("true", Assert.Single(valid.Headers.GetValues("Precognition")));
            Assert.Equal("true", Assert.Single(valid.Headers.GetValues("Precognition-Success")));
            Assert.Contains("Precognition", Vary(valid));
        }
        using (var invalid = await Precognitive(new { name = "", age = 5 }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
            Assert.Equal("true", Assert.Single(invalid.Headers.GetValues("Precognition")));
            var errors = JsonNode.Parse(browser.LastBody!)!["errors"]!.AsObject();
            Assert.Equal(["name", "age"], Keys(errors));
        }
        using (var only = await Precognitive(new { name = "", age = 5 }, "age"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, only.StatusCode);
            Assert.Equal(["age"], Keys(JsonNode.Parse(browser.LastBody!)!["errors"]));
        }
        using (var otherField = await Precognitive(new { name = "Ada", age = 5 }, "name"))
            Assert.Equal(HttpStatusCode.NoContent, otherField.StatusCode);
        using (var page = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/m11/precognitive-page"),
            m => m.Headers.TryAddWithoutValidation("Precognition", "true")))
            Assert.Equal(HttpStatusCode.NoContent, page.StatusCode);
        Assert.Equal(before, host.FormController.Calls);

        using (var real = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/m11/precognitive") { Content = JsonContent(new { name = "Ada", age = 36 }) },
            m => m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token)))
        {
            Assert.Equal(HttpStatusCode.OK, real.StatusCode);
            Assert.False(real.Headers.Contains("Precognition"));
            Assert.Contains("Precognition", Vary(real));
        }
    }

    // --------------------------------------------------------------------------- review: MAJ-1 and the big integers

    /// <summary>
    /// An action's own Inertia page with an error status reaches the client unchanged, on a first visit and on an
    /// Inertia visit alike, even for a status the error pages map (403, 404 here). The Laravel adapter never
    /// post-processes an Inertia response:
    /// <code>
    /// if ($request->header(Header::INERTIA)) {
    ///     return new JsonResponse($page, 200, [Header::INERTIA => 'true']);
    /// }
    /// </code>
    /// (Response::toResponse), and the application sets the status on it
    /// (<c>Inertia::render(...)->toResponse($request)->setStatusCode($status)</c>); handleExceptionsUsing applies to
    /// exceptions only. The v3 client renders any response that carries <c>X-Inertia: true</c> as a page.
    /// </summary>
    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(419)]
    [InlineData(422)]
    public async Task RenderWithAnErrorStatus_KeepsThePage_OnFirstVisitsAndInertiaVisits(int status)
    {
        var browser = host.NewBrowser();
        using (var first = await browser.GetAsync($"/m11/render-{status}"))
        {
            Assert.Equal(status, (int)first.StatusCode);
            var page = PageFromHtml(browser.LastBody!);
            Assert.Equal("Missing", (string?)page["component"]);
            Assert.Equal("abc", (string?)page["props"]!["slug"]);
        }
        using (var visit = await browser.GetAsync($"/m11/render-{status}", InertiaWith()))
        {
            Assert.Equal(status, (int)visit.StatusCode);
            Assert.Equal("true", Assert.Single(visit.Headers.GetValues("X-Inertia")));
            Assert.Equal("application/json", visit.Content.Headers.ContentType!.MediaType);
            Assert.Contains("X-Inertia", Vary(visit));
            var page = JsonNode.Parse(browser.LastBody!)!;
            Assert.Equal("Missing", (string?)page["component"]);
            Assert.Equal("abc", (string?)page["props"]!["slug"]);
            Assert.Equal("LaraNet", (string?)page["props"]!["appName"]);
        }
    }

    [Fact]
    public async Task PreserveBigIntegers_EncodesIntegersBeyondTheSafeRange_PerResponse()
    {
        var page = await VisitAsync(host.NewBrowser(), "/m11/big-integers");
        Assert.True((bool)page["preserveBigIntegers"]!);
        // 9007199254740993 has 16 digits, as many as Number.MAX_SAFE_INTEGER: it must still be encoded.
        Assert.Equal("9007199254740993", (string?)page["props"]!["big"]!["$bigint"]);
        Assert.Equal(42, (int)page["props"]!["small"]!);
        Assert.Equal(1, (int)page["props"]!["list"]![0]!);
        Assert.Equal(long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture), (string?)page["props"]!["list"]![1]!["$bigint"]);

        // Other responses do not set it (the option is off).
        Assert.False((await VisitAsync(host.NewBrowser(), "/m11/basic")).ContainsKey("preserveBigIntegers"));
    }

    [Theory]
    [InlineData("9007199254740991", false)]
    [InlineData("-9007199254740991", false)]
    [InlineData("9007199254740992", true)]
    [InlineData("-9007199254740992", true)]
    [InlineData("1000000000000000", false)]
    [InlineData("99999999999999999999", true)]
    [InlineData("1.5", false)]
    public void BigIntegers_AreThoseBeyondNumberMaxSafeInteger(string number, bool encoded)
    {
        var result = BigIntegers.Encode(JsonNode.Parse(number));
        Assert.Equal(encoded, result is JsonObject);
    }

    private static StringContent JsonContent(object body)
        => new(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
}
