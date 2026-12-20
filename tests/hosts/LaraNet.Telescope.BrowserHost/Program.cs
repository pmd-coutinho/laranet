using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Telescope;
using LaraNet.Telescope.Http;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// M28 Browser Host: serves the embedded Telescope dashboard + seeded XSS/watcher entries for Playwright tests.
var port = 19528;
var envName = "local";
var dbPath = Path.Combine(Path.GetTempPath(), $"laranet-telescope-browser-{Guid.NewGuid():N}.db");
var seed = false;

for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) { port = p; i++; }
    else if (args[i] == "--env" && i + 1 < args.Length) { envName = args[i + 1]; i++; }
    else if (args[i] == "--db" && i + 1 < args.Length) { dbPath = args[i + 1]; i++; }
    else if (args[i] == "--seed") { seed = true; }
}

var cs = $"Data Source={dbPath}";
var services = new ServiceCollection();
services.AddSingleton(new ApplicationEnvironment(envName));
services.AddSingleton<ConfigRepository>();
services.AddWeb();
services.AddInertia();
services.AddTelescope(o =>
{
    o.Enabled = true; // In production, Telescope is enabled here ONLY to test that the viewTelescope gate still denies with 403!
    o.ConnectionFactory = _ => new SqliteConnection(cs);
    o.FlushInterval = TimeSpan.FromMilliseconds(50);
});

var router = new RadixRouter();
services.AddSingleton<IRouter>(router);

await using var sp = services.BuildServiceProvider();
var repo = sp.GetRequiredService<IEntriesRepository>();
await repo.EnsureSchemaAsync();

if (seed)
{
    var batchId = Guid.NewGuid();
    const string xss = "<script>window.__xssExecuted=(window.__xssExecuted||0)+1;</script><img src=x onerror=\"window.__xssExecuted=(window.__xssExecuted||0)+1\">";

    var entries = new List<IncomingEntry>
    {
        // Request with XSS in URL, headers, payload, and tag
        new IncomingEntry
        {
            BatchId = batchId,
            Type = EntryType.Request,
            Content = new JsonObject
            {
                ["method"] = "POST",
                ["uri"] = $"/search?q={xss}",
                ["response_status"] = 200,
                ["duration"] = 14.2,
                ["ip_address"] = "127.0.0.1",
                ["headers"] = new JsonObject
                {
                    ["x-user-header"] = xss,
                    ["authorization"] = TelescopeScrubber.Mask,
                },
                ["payload"] = new JsonObject
                {
                    ["comment"] = xss,
                    ["password"] = TelescopeScrubber.Mask,
                },
                ["response"] = new JsonObject { ["ok"] = true },
                ["hostname"] = Environment.MachineName,
            },
        }.WithTag($"xss-tag:{xss}"),

        // Exception with XSS in message and class
        new IncomingEntry
        {
            BatchId = batchId,
            Type = EntryType.Exception,
            FamilyHash = "browser-ex-hash-01",
            Content = new JsonObject
            {
                ["class"] = "InvalidOperationException",
                ["message"] = $"Boom {xss}",
                ["file"] = "OrdersController.cs",
                ["line"] = 42,
                ["trace"] = new JsonArray(),
                ["hostname"] = Environment.MachineName,
            },
        }.WithTag($"ex:{xss}"),

        // Log with XSS in message and context
        new IncomingEntry
        {
            BatchId = batchId,
            Type = EntryType.Log,
            Content = new JsonObject
            {
                ["level"] = "error",
                ["message"] = $"Log entry {xss}",
                ["context"] = new JsonObject { ["user_input"] = xss },
                ["channel"] = "single",
                ["hostname"] = Environment.MachineName,
            },
        }.WithTag($"log:{xss}"),

        // Query with XSS in SQL
        new IncomingEntry
        {
            BatchId = batchId,
            Type = EntryType.Query,
            Content = new JsonObject
            {
                ["connection"] = "sqlite",
                ["sql"] = $"SELECT * FROM notes WHERE body = '{xss}'",
                ["bindings"] = new JsonObject { ["@p0"] = xss },
                ["time"] = 142.5,
                ["slow"] = true,
                ["hostname"] = Environment.MachineName,
            },
        }.WithTag("slow"),

        // Mail with XSS in subject AND active <script> in HTML body (must NOT execute in sandboxed iframe!)
        new IncomingEntry
        {
            BatchId = batchId,
            Type = EntryType.Mail,
            Content = new JsonObject
            {
                ["mailable"] = "App.Mail.WelcomeMail",
                ["queued"] = false,
                ["from"] = new JsonArray((JsonNode?)JsonValue.Create("no-reply@example.com")),
                ["to"] = new JsonArray((JsonNode?)JsonValue.Create("alice@example.com")),
                ["subject"] = $"Welcome {xss}",
                ["html"] = "<!doctype html><html><body><h1>Safe Preview</h1><script>window.__mailXssExecuted=1;try{parent.window.__mailXssExecuted=1;}catch(e){}</script><img src=x onerror=\"try{parent.window.__mailXssExecuted=1;}catch(e){}\"></body></html>",
                ["raw"] = "From: no-reply@example.com\r\nTo: alice@example.com\r\nSubject: Welcome\r\n\r\nHello",
                ["hostname"] = Environment.MachineName,
            },
        }.WithTag("alice@example.com"),

        // Additional watcher types so every sidebar screen has data
        new IncomingEntry { BatchId = batchId, Type = EntryType.Command, Content = new JsonObject { ["command"] = "app:sync", ["exit_code"] = 0, ["duration"] = 12.1 } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Schedule, Content = new JsonObject { ["command"] = "nightly-report", ["expression"] = "0 0 * * *", ["duration"] = 5.0 } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Job, Content = new JsonObject { ["name"] = "SendInvoiceJob", ["status"] = "processed", ["queue"] = "default" } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Batch, Content = new JsonObject { ["name"] = "invoices", ["totalJobs"] = 3, ["pendingJobs"] = 0 } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Cache, Content = new JsonObject { ["type"] = "hit", ["key"] = "users:1", ["store"] = "redis" } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Event, Content = new JsonObject { ["name"] = "OrderPlaced", ["listeners"] = new JsonArray() } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Notification, Content = new JsonObject { ["notification"] = "InvoicePaid", ["channel"] = "mail", ["notifiable"] = "User:1" } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Gate, Content = new JsonObject { ["ability"] = "edit-post", ["result"] = "allowed" } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Model, Content = new JsonObject { ["action"] = "hydrated", ["model"] = "App.Models.User" } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Redis, Content = new JsonObject { ["command"] = "GET users:1", ["time"] = 0.8 } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.View, Content = new JsonObject { ["name"] = "emails.welcome", ["path"] = "/views/emails/welcome.blade.html" } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.ClientRequest, Content = new JsonObject { ["method"] = "GET", ["uri"] = "https://api.example.com/health", ["response_status"] = 200, ["duration"] = 25.0 } },
        new IncomingEntry { BatchId = batchId, Type = EntryType.Dump, Content = new JsonObject { ["dump"] = $"dump-val {xss}", ["file"] = "Demo.cs", ["line"] = 10 } },
    };

    await repo.StoreAsync(entries);
}

router.Get("/up", static (_, _) => ValueTask.FromResult(Response.Text("ok")));
router.MapTelescope(sp.GetRequiredService<TelescopeOptions>());

var kernel = new HttpKernel(sp, router);
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

await ServerBootstrap.RunAsync(kernel, port, sp.GetServices<IHostedService>(), options: null, cts.Token);
