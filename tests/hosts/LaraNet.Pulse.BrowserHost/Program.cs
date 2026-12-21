using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Pulse;
using LaraNet.Pulse.Cards;
using LaraNet.Pulse.Http;
using LaraNet.Pulse.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PulseService = LaraNet.Pulse.Pulse;

// M28 Phase B Browser Host: serves the embedded Pulse dashboard + seeded XSS payloads on every card for Playwright tests.
var port = 19530;
var envName = "local";
var dbPath = Path.Combine(Path.GetTempPath(), $"laranet-pulse-browser-{Guid.NewGuid():N}.db");
var seed = false;

for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) { port = p; i++; }
    else if (args[i] == "--env" && i + 1 < args.Length) { envName = args[i + 1]; i++; }
    else if (args[i] == "--db" && i + 1 < args.Length) { dbPath = args[i + 1]; i++; }
    else if (args[i] == "--seed") { seed = true; }
}

const string Xss = "<script>window.__xssExecuted=(window.__xssExecuted||0)+1;</script><img src=x onerror=\"window.__xssExecuted=(window.__xssExecuted||0)+1\">";

var cs = $"Data Source={dbPath}";
var services = new ServiceCollection();
services.AddSingleton(new ApplicationEnvironment(envName));
services.AddSingleton<ConfigRepository>();
services.AddWeb();
services.AddInertia();
services.AddPulse(o =>
{
    o.Enabled = true; // In production, enabled ONLY to verify the viewPulse gate denies all endpoints with 403!
    o.ConnectionFactory = _ => new SqliteConnection(cs);
});
services.AddSingleton<IPulseUserResolver>(new BrowserXssUserResolver(Xss));

var router = new RadixRouter();
services.AddSingleton<IRouter>(router);

await using var sp = services.BuildServiceProvider();
var storage = sp.GetRequiredService<IPulseStorage>();
await storage.EnsureSchemaAsync();

var pulse = sp.GetRequiredService<PulseService>();
pulse.AddCard(new BrowserXssCustomCard(Xss));

if (seed)
{
    var now = DateTimeOffset.UtcNow;

    // 1. Servers card (XSS in server name & storage mount directory)
    var srvJson = new JsonObject
    {
        ["name"] = $"web-01 {Xss}",
        ["cpu"] = 42,
        ["memory_used"] = 2048,
        ["memory_total"] = 8192,
        ["storage"] = new JsonArray
        {
            (JsonNode)new JsonObject
            {
                ["directory"] = $"/var/{Xss}",
                ["total"] = 100000,
                ["used"] = 42000,
            }
        }
    };
    pulse.Set("system", "web-01", srvJson.ToJsonString(), now);
    pulse.Record("cpu", "web-01", 42, now, PulseAggregate.Avg, onlyBuckets: true);
    pulse.Record("memory", "web-01", 2048, now, PulseAggregate.Avg, onlyBuckets: true);

    // 2. Application Usage card (user 42 resolved with XSS name & email)
    pulse.Record("user_request", "42", 1, now, PulseAggregate.Count);
    pulse.Record("slow_user_request", "42", 1, now, PulseAggregate.Count);
    pulse.Record("user_job", "42", 1, now, PulseAggregate.Count);

    // 3. Queues card (XSS in queue name)
    var qKey = $"redis:emails-{Xss}";
    pulse.Record("queued", qKey, 1, now, PulseAggregate.Count, onlyBuckets: true);
    pulse.Record("processing", qKey, 1, now, PulseAggregate.Count, onlyBuckets: true);
    pulse.Record("processed", qKey, 1, now, PulseAggregate.Count, onlyBuckets: true);
    pulse.Record("failed", qKey, 1, now, PulseAggregate.Count, onlyBuckets: true);

    // 4. Cache card (XSS in cache key)
    var cKey = $"session:{Xss}";
    pulse.Record("cache_hit", cKey, 1, now, PulseAggregate.Count, onlyBuckets: true);
    pulse.Record("cache_miss", cKey, 1, now, PulseAggregate.Count, onlyBuckets: true);

    // 5. Slow Queries card (XSS in SQL and file location)
    var sqKey = new JsonArray($"SELECT * FROM notes WHERE title = '{Xss}'", $"NotesRepo.cs:{Xss}:42").ToJsonString();
    pulse.Record("slow_query", sqKey, 1500, now, PulseAggregate.Max | PulseAggregate.Count);

    // 6. Exceptions card (XSS in class & location)
    var exKey = new JsonArray($"InvalidOperationException {Xss}", $"OrdersController.cs:{Xss}:99").ToJsonString();
    pulse.Record("exception", exKey, now.ToUnixTimeSeconds(), now, PulseAggregate.Max | PulseAggregate.Count);

    // 7. Slow Requests card (XSS in URI & action)
    var srKey = new JsonArray("POST", $"/checkout/{Xss}", $"CheckoutController@store {Xss}").ToJsonString();
    pulse.Record("slow_request", srKey, 2340, now, PulseAggregate.Max | PulseAggregate.Count);

    // 8. Slow Jobs card (XSS in job class name)
    pulse.Record("slow_job", $"SendInvoiceJob {Xss}", 3120, now, PulseAggregate.Max | PulseAggregate.Count);

    // 9. Slow Outgoing Requests card (XSS in outgoing URL)
    var soKey = new JsonArray("POST", $"https://api.example.com/hook/{Xss}").ToJsonString();
    pulse.Record("slow_outgoing_request", soKey, 1890, now, PulseAggregate.Max | PulseAggregate.Count);

    await pulse.FlushAsync();
}

router.Get("/up", static (_, _) => ValueTask.FromResult(Response.Text("ok")));
router.MapPulse(sp.GetRequiredService<PulseOptions>());

var kernel = new HttpKernel(sp, router);
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

await ServerBootstrap.RunAsync(kernel, port, sp.GetServices<IHostedService>(), options: null, cts.Token);

sealed class BrowserXssUserResolver(string xss) : IPulseUserResolver
{
    public Task<IReadOnlyDictionary<string, PulseUser>> ResolveAsync(
        IReadOnlyList<string> userIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, PulseUser>(StringComparer.Ordinal);
        foreach (var id in userIds)
            result[id] = new PulseUser(id, $"Alice {xss}", $"alice-{xss}@example.com", null);
        return Task.FromResult<IReadOnlyDictionary<string, PulseUser>>(result);
    }
}

sealed class BrowserXssCustomCard(string xss) : IPulseCard
{
    public string Name => "xss-custom";
    public string Title => $"Custom Card {xss}";
    public int Cols => 6;
    public Task<JsonObject> ResolveAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct = default) =>
        Task.FromResult(new JsonObject
        {
            ["summary"] = $"Custom summary {xss}",
            ["status"] = "healthy",
        });
}
