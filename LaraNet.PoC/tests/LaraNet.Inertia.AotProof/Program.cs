using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Web;
using LaraNet.Inertia.AotProof;
using Microsoft.Extensions.DependencyInjection;

// M11: an Inertia app under Native AOT. A typed page with a deferred, a merge and a once prop is served through
// LaraNet's kernel and Kestrel: the first visit (the Blade root view with the page JSON in its script element), an
// X-Inertia visit (JSON), a partial reload of the deferred prop, and a revisit that skips the once prop. Exits 0 only
// when every answer has the expected status, headers and page fields.
var port = FreePort();
var app = Application.Configure()
    .WithServices(services =>
    {
        services.AddWeb();
        services.AddInertia(o =>
        {
            o.JsonTypeInfoResolver = ProofJsonContext.Default;
            o.Ssr.Enabled = false;
        });
        services.AddInertiaMiddleware<ProofInertia>();
    })
    .WithRoutes(routes => routes.Map(router => router.Web().Middleware<ProofInertia>().Group(web =>
        web.Get("/dashboard", static (_, request) => Inertia.Render(request, new DashboardPage
        {
            Title = "Tom & <Jerry>",
            Activity = Inertia.Defer<IReadOnlyList<string>>(static () => ["signed in", "published"]),
            Feed = Inertia.Merge(new List<int> { 1, 2, 3 }),
            Plans = Inertia.Once(static () => new[] { "free", "pro" }),
        })))))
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
var revisit = await InertiaGetAsync(("X-Inertia-Except-Once-Props", "plans"));
Require(revisit["props"]!["plans"] is null && !revisit["props"]!.AsObject().ContainsKey("plans"), "revisit: plans skipped");
Require(revisit["onceProps"]!["plans"]!["prop"]!.GetValue<string>() == "plans", "revisit: onceProps.plans");

stop.Cancel();
await server;
Console.WriteLine("OK: Inertia first visit (root view), X-Inertia JSON visit, deferred partial reload and once-prop skip, " +
    "with a typed page's deferred, merge and once props, under " +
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
    Require(Keys(page["props"]) == "errors,title,feed,plans", what + ": props " + Keys(page["props"]));
    Require(page["props"]!["title"]!.GetValue<string>() == "Tom & <Jerry>", what + ": title");
    Require(page["props"]!["feed"]!.ToJsonString() == "[1,2,3]" && page["props"]!["plans"]!.ToJsonString() == """["free","pro"]""", what + ": feed and plans");
    Require(page["deferredProps"]!.ToJsonString() == """{"default":["activity"]}""", what + ": deferredProps " + page["deferredProps"]?.ToJsonString());
    Require(page["mergeProps"]!.ToJsonString() == """["feed"]""", what + ": mergeProps " + page["mergeProps"]?.ToJsonString());
    var once = page["onceProps"]!["plans"]!.AsObject();
    Require(once["prop"]!.GetValue<string>() == "plans" && once.ContainsKey("expiresAt") && once["expiresAt"] is null, what + ": onceProps " + page["onceProps"]?.ToJsonString());
}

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

    public sealed class ProofInertia : HandleInertiaRequests
    {
        public override string? Version(Request request) => "aot-proof";

        public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
            => static (r, model) => Views_App.Render(r, model);
    }

    [JsonSerializable(typeof(IReadOnlyList<string>))]
    [JsonSerializable(typeof(List<int>))]
    [JsonSerializable(typeof(string[]))]
    public sealed partial class ProofJsonContext : JsonSerializerContext;
}
