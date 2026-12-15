using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Web;
using LaraNet.Inertia.AotProof;
using Microsoft.Extensions.DependencyInjection;

// M11: an Inertia app under Native AOT. A typed page with a deferred, a merge and a once prop is served through
// LaraNet's kernel and Kestrel: the first visit (the Blade root view with the page JSON in its script element), an
// X-Inertia visit (JSON), a partial reload of the deferred prop, and a revisit that skips the once prop. M14: the
// shared [ShareTranslations] prop (InertiaTranslations, a once prop keyed by locale and version) in en and pt, and the
// translations endpoint's JSON. Exits 0 only when every answer has the expected status, headers and page fields.
var port = FreePort();
var app = Application.Configure()
    .WithServices(services =>
    {
        services.AddWeb();
        services.AddTranslator(options =>
        {
            options.IncludeFrameworkLines = false;
            options.AddLines(new Dictionary<string, string> { ["messages.hello"] = "Hello, :name!", ["messages.apples"] = "one apple|:count apples", ["messages.only_en"] = "English only" }, "en");
            options.AddLines(new Dictionary<string, string> { ["messages.hello"] = "Olá, :name!", ["messages.apples"] = "uma maçã|:count maçãs" }, "pt");
        });
        services.AddInertia(o =>
        {
            o.JsonTypeInfoResolver = ProofJsonContext.Default;
            o.Ssr.Enabled = false;
        });
        services.AddInertiaMiddleware<ProofInertia>();
    })
    .WithRoutes(routes => routes.Map(router => router.Web().Middleware<SetLocale>().Middleware<ProofInertia>().Group(web =>
    {
        web.Get("/dashboard", static (_, request) => Inertia.Render(request, new DashboardPage
        {
            Title = "Tom & <Jerry>",
            Activity = Inertia.Defer<IReadOnlyList<string>>(static () => ["signed in", "published"]),
            Feed = Inertia.Merge(new List<int> { 1, 2, 3 }),
            Plans = Inertia.Once(static () => new[] { "free", "pro" }),
        }));
        web.Get("/translations/{locale}", static (_, request) => ValueTask.FromResult(
            InertiaTranslations.Respond(request, request.RouteValues.GetString("locale") ?? "", ProofSharedProps.TranslationGroups)));
    })))
    .Build();

using var stop = new CancellationTokenSource();
var server = app.RunAsync(port, stop.Token);
using var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
using var client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

// 1. First visit: the root view, with the page in <script data-page="app" type="application/json">.
string html = "";
for (var attempt = 0; attempt < 100; attempt++)
{
    try
    {
        using var first = await client.GetAsync("/dashboard");
        Require((int)first.StatusCode == 200 && first.Content.Headers.ContentType?.MediaType == "text/html", $"first visit: HTTP {(int)first.StatusCode} {first.Content.Headers.ContentType}");
        Require(first.Headers.Vary.Contains("X-Inertia"), "first visit: Vary: X-Inertia");
        html = await first.Content.ReadAsStringAsync();
        break;
    }
    catch (HttpRequestException)
    {
        await Task.Delay(20);
    }
}
const string open = "<script data-page=\"app\" type=\"application/json\">";
var start = html.IndexOf(open, StringComparison.Ordinal);
Require(start >= 0 && html.Contains("<div id=\"app\"></div>", StringComparison.Ordinal), "first visit: the page script and the mount element\n" + html);
var script = html[(start + open.Length)..html.IndexOf("</script>", start, StringComparison.Ordinal)];
Require(!script.Contains('<') && script.Contains("\\/dashboard", StringComparison.Ordinal), "first visit: '<' and '/' escaped in the script element\n" + script);
var page = JsonNode.Parse(script)!;
CheckPage(page, "first visit");

// 2. An Inertia visit: the same page as JSON, with X-Inertia: true.
var visit = await InertiaGetAsync();
CheckPage(visit, "Inertia visit");

// 3. A partial reload of the deferred prop: only it (and errors) is resolved and sent.
var partial = await InertiaGetAsync(("X-Inertia-Partial-Component", "Dashboard"), ("X-Inertia-Partial-Data", "activity"));
Require(Keys(partial["props"]) == "errors,activity", "partial reload: props " + Keys(partial["props"]));
Require(partial["props"]!["activity"]!.ToJsonString() == """["signed in","published"]""", "partial reload: activity");

// 4. A revisit from a client that holds the once prop: the server leaves it out of props, still lists it.
var enKey = TranslationsKey(page);
var revisit = await InertiaGetAsync(("X-Inertia-Except-Once-Props", "plans," + enKey));
Require(revisit["props"]!["plans"] is null && !revisit["props"]!.AsObject().ContainsKey("plans"), "revisit: plans skipped");
Require(revisit["onceProps"]!["plans"]!["prop"]!.GetValue<string>() == "plans", "revisit: onceProps.plans");
Require(!revisit["props"]!.AsObject().ContainsKey("translations") && revisit["onceProps"]![enKey] is not null, "revisit: translations skipped");

// 5. M14: the same page in Portuguese (Accept-Language, through SetLocale): the Portuguese lines under their own key,
// with the English line for the key pt lacks; the client's English key does not skip them.
var pt = await InertiaGetAsync(("X-Inertia-Except-Once-Props", "plans," + enKey), ("Accept-Language", "pt"));
var ptKey = TranslationsKey(pt);
Require(ptKey != enKey && ptKey.StartsWith("laranet.translations.pt.", StringComparison.Ordinal), "pt: once key " + ptKey);
var ptLines = pt["props"]!["translations"]!;
Require(ptLines["locale"]!.GetValue<string>() == "pt" && ptLines["fallbackLocale"]!.GetValue<string>() == "en", "pt: locales " + ptLines.ToJsonString());
Require(ptLines["lines"]!["messages.hello"]!.GetValue<string>() == "Olá, :name!" && ptLines["fallback"]!["messages.only_en"]!.GetValue<string>() == "English only", "pt: lines " + ptLines.ToJsonString());
Require(ptKey == "laranet.translations.pt." + ptLines["version"]!.GetValue<string>(), "pt: the key names the version");

// 6. The translations endpoint (loadLanguageAsync): the same JSON through the props' options; 404 for a locale without lines.
using (var lines = await client.GetAsync("/translations/pt"))
{
    Require((int)lines.StatusCode == 200 && lines.Content.Headers.ContentType?.MediaType == "application/json", $"translations endpoint: HTTP {(int)lines.StatusCode}");
    var json = JsonNode.Parse(await lines.Content.ReadAsStringAsync())!;
    Require(json.ToJsonString() == ptLines.ToJsonString(), "translations endpoint: the shared prop's JSON\n" + json.ToJsonString());
}
using (var missing = await client.GetAsync("/translations/xx"))
    Require((int)missing.StatusCode == 404, $"translations endpoint: xx gives HTTP {(int)missing.StatusCode}");

stop.Cancel();
await server;
Console.WriteLine("OK: Inertia first visit (root view), X-Inertia JSON visit, deferred partial reload and once-prop skip, " +
    "with a typed page's deferred, merge and once props, and the shared InertiaTranslations prop in en and pt with the translations endpoint, under " +
    (File.Exists(Path.Combine(AppContext.BaseDirectory, "LaraNet.Core.dll")) ? "JIT (managed assemblies)" : "Native AOT (single native binary)"));
return 0;

async Task<JsonNode> InertiaGetAsync(params (string Name, string Value)[] headers)
{
    using var message = new HttpRequestMessage(HttpMethod.Get, "/dashboard");
    message.Headers.Add("X-Inertia", "true");
    message.Headers.Add("X-Inertia-Version", "aot-proof");
    message.Headers.Add("X-Requested-With", "XMLHttpRequest");
    foreach (var (name, value) in headers)
        message.Headers.Add(name, value);
    using var response = await client.SendAsync(message);
    Require((int)response.StatusCode == 200, $"Inertia visit: HTTP {(int)response.StatusCode}");
    Require(response.Headers.TryGetValues("X-Inertia", out var marker) && marker.Single() == "true", "Inertia visit: X-Inertia: true");
    Require(response.Content.Headers.ContentType?.MediaType == "application/json", "Inertia visit: JSON");
    return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
}

static void CheckPage(JsonNode page, string what)
{
    Require(page["component"]!.GetValue<string>() == "Dashboard", what + ": component");
    Require(page["url"]!.GetValue<string>() == "/dashboard" && page["version"]!.GetValue<string>() == "aot-proof", what + ": url and version");
    // The deferred prop is not sent on a full visit; the merge and once props are.
    Require(Keys(page["props"]) == "errors,translations,title,feed,plans", what + ": props " + Keys(page["props"]));
    var translations = page["props"]!["translations"]!;
    Require(translations["locale"]!.GetValue<string>() == "en" && translations["lines"]!["messages.apples"]!.GetValue<string>() == "one apple|:count apples"
        && translations["fallback"]!.AsObject().Count == 0 && translations["version"]!.GetValue<string>().Length == 16, what + ": translations " + translations.ToJsonString());
    Require(TranslationsKey(page) == "laranet.translations.en." + translations["version"]!.GetValue<string>(), what + ": translations once key");
    Require(page["props"]!["title"]!.GetValue<string>() == "Tom & <Jerry>", what + ": title");
    Require(page["props"]!["feed"]!.ToJsonString() == "[1,2,3]" && page["props"]!["plans"]!.ToJsonString() == """["free","pro"]""", what + ": feed and plans");
    Require(page["deferredProps"]!.ToJsonString() == """{"default":["activity"]}""", what + ": deferredProps " + page["deferredProps"]?.ToJsonString());
    Require(page["mergeProps"]!.ToJsonString() == """["feed"]""", what + ": mergeProps " + page["mergeProps"]?.ToJsonString());
    var once = page["onceProps"]!["plans"]!.AsObject();
    Require(page["onceProps"]!.AsObject().Count == 2, what + ": onceProps " + page["onceProps"]?.ToJsonString());
    Require(once["prop"]!.GetValue<string>() == "plans" && once.ContainsKey("expiresAt") && once["expiresAt"] is null, what + ": onceProps " + page["onceProps"]?.ToJsonString());
}

static string TranslationsKey(JsonNode page)
    => page["onceProps"]!.AsObject().Single(static p => p.Value!["prop"]!.GetValue<string>() == "translations").Key;

static string Keys(JsonNode? node) => string.Join(",", node!.AsObject().Select(static p => p.Key));

static void Require(bool condition, string what)
{
    if (condition)
        return;
    Console.Error.WriteLine("FAILED: " + what);
    Environment.Exit(1);
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

namespace LaraNet.Inertia.AotProof
{
    [InertiaPage("Dashboard")]
    public sealed partial class DashboardPage
    {
        public required string Title { get; init; }
        public required DeferProp<IReadOnlyList<string>> Activity { get; init; }
        public required InertiaProp<List<int>> Feed { get; init; }
        public required InertiaProp<string[]> Plans { get; init; }
    }

    [InertiaSharedProps]
    public sealed partial class ProofSharedProps
    {
        [ShareTranslations("messages")]
        public required InertiaProp<InertiaTranslations> Translations { get; init; }
    }

    public sealed class ProofInertia : HandleInertiaRequests
    {
        public override InertiaProps Share(Request request)
            => base.Share(request).Merge(new ProofSharedProps { Translations = InertiaTranslations.Share(request, ProofSharedProps.TranslationGroups) });

        public override string? Version(Request request) => "aot-proof";

        public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
            => static (r, model) => Views_App.Render(r, model);
    }

    [JsonSerializable(typeof(IReadOnlyList<string>))]
    [JsonSerializable(typeof(List<int>))]
    [JsonSerializable(typeof(string[]))]
    public sealed partial class ProofJsonContext : JsonSerializerContext;
}
