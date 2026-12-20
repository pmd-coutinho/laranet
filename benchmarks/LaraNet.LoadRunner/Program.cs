using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Publishing.Data;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

if (args is ["--mixed", ..])
{
    await MixedRun.RunAsync(args, CancelBlockedLookupAsync);
    return;
}

if (args is ["--capacity", ..])
{
    await CapacityRun.RunAsync(args);
    return;
}

var options = RunnerOptions.Parse(args);
var issues = options.Suite == "issues";
var minimal = issues
    ? new EngineSpec("Minimal API Issue Tracker", "Minimal API", options.MinimalDll, 18081)
    : new EngineSpec("Minimal API Baseline", "Minimal API", options.MinimalDll, 18081, "minimal");
var direct = new EngineSpec("LaraNet (Direct EF)", "LaraNet (Direct EF)", options.LaraNetDll,
    options.Suite == "comparison" ? 18082 : 18081, "direct");
var helper = new EngineSpec("LaraNet (Data Package)", "**LaraNet (Data Pkg)**", options.LaraNetDll, 18080, "helper");
var laraNet = issues
    ? new EngineSpec("LaraNet Issue Tracker", "**LaraNet**", options.LaraNetDll, 18080)
    : new EngineSpec("LaraNet PoC", "**LaraNet PoC**", options.LaraNetDll, 18080);
// M9: two builds of the same Publishing.App (--baseline-build), or one build with each session store (--suite web).
// The data suite runs both builds through the Data Package (helper), the M3 recommendation.
var abMode = options.Suite == "data" ? "helper" : null;
// Benchmark backlog (M14): the pages of two builds, both with the cookie session store, as in M10.
string[]? abArgs = options.Suite == "pages" ? ["--session-store", "cookie"] : null;
var baseBuild = new EngineSpec("LaraNet PoC (base build)", "Base build", options.MinimalDll, 18081, abMode, abArgs);
var currentBuild = new EngineSpec("LaraNet PoC (current build)", "**Current build**", options.LaraNetDll, 18080, abMode, abArgs);
// Benchmark backlog (M13): the post list with the null cache store (every request queries) and the array store.
var uncachedList = new EngineSpec("LaraNet PoC (null cache store)", "Uncached", options.LaraNetDll, 18081, null, ["--session-store", "cookie"],
    new() { ["LARANET_CACHE_STORE"] = "null" });
var cachedList = new EngineSpec("LaraNet PoC (array cache store)", "**Cached**", options.LaraNetDll, 18080, null, ["--session-store", "cookie"],
    new() { ["LARANET_CACHE_STORE"] = "array" });
// Benchmark backlog (M11): Inertia pages have no reference, so the same build runs twice (A/A); the ratio is the noise.
var inertiaA = new EngineSpec("LaraNet PoC (Inertia, run A)", "Run A", options.LaraNetDll, 18081, null, ["--session-store", "cookie"]);
var inertiaB = new EngineSpec("LaraNet PoC (Inertia, run B)", "**Run B**", options.LaraNetDll, 18080, null, ["--session-store", "cookie"]);
var cookieStore = new EngineSpec("LaraNet PoC (cookie sessions)", "Cookie store", options.LaraNetDll, 18081, null, ["--session-store", "cookie"]);
var databaseStore = new EngineSpec("LaraNet PoC (PostgreSQL sessions)", "**PostgreSQL store**", options.LaraNetDll, 18080, null, ["--session-store", "database"]);
// M10: Publishing.App's Blade views (cookie session store) against the Razor Pages baseline (--suite pages).
var razorPages = new EngineSpec("Razor Pages Baseline", "Razor Pages", options.MinimalDll, 18081);
var bladePages = new EngineSpec("LaraNet PoC (Blade views, cookie sessions)", "**LaraNet Blade**", options.LaraNetDll, 18080, null, ["--session-store", "cookie"]);

// Reporting always puts the reference first. Host order must not affect the denominator.
EngineSpec[] reportOrder = options.Suite switch
{
    _ when options.BaselineBuild => [baseBuild, currentBuild],
    "web" => [cookieStore, databaseStore],
    "pages" => [razorPages, bladePages],
    "cache" => [uncachedList, cachedList],
    "inertia" => [inertiaA, inertiaB],
    "comparison" => [minimal, direct, helper],
    "data" => [direct, helper],
    _ => [minimal, laraNet]
};
var engines = options.Suite == "comparison"
    ? reportOrder.Skip(options.Rotation).Concat(reportOrder.Take(options.Rotation)).ToArray()
    : [reportOrder[1], reportOrder[0]];
if (options.ReverseOrder)
    Array.Reverse(engines);

Console.WriteLine("=== LaraNet PoC Sustained Load Benchmark ===");
Console.WriteLine(
    $"Suite: {options.Suite} | Order: {string.Join(" -> ", engines.Select(e => e.Label))}" +
    (options.ConnectionString is not null ? $" | DB Pool: {options.DbMaxPoolSize}" : ""));
if (!options.ValidateOnly)
    Console.WriteLine($"Concurrency: {options.Concurrency} | Warmup: {options.WarmupSeconds}s | Duration: {options.DurationSeconds}s per scenario");
Console.WriteLine();

if (options.MaxNotifyBacklog is int backlogLimit)
    Console.WriteLine($"Maximum outstanding receiver effects at HTTP cutoff: {backlogLimit:N0}");

var scenarios = BuildScenarios(options);
var results = new Dictionary<EngineSpec, List<RunResult>>();
foreach (var engine in engines)
    results[engine] = await RunSuiteForServerAsync(engine, scenarios, options);

if (options.Suite is "pages" or "cache")
    PageWorkloads.CompareHtml(reportOrder[0].Label, reportOrder[1].Label, strict: !options.BaselineBuild);

if (options.ValidateOnly)
{
    Console.WriteLine(engines.Length == 3
        ? "All validation checks passed on all three hosts."
        : "All validation checks passed on both hosts.");
    return;
}

var ratioHeader = options.Suite switch
{
    _ when options.BaselineBuild => "Current/Base",
    "web" => "Postgres/Cookie",
    "pages" => "Blade/Razor",
    "cache" => "Cached/Uncached",
    "inertia" => "B/A",
    "comparison" => "Host/Minimal",
    "data" => "DataPkg/Direct",
    _ => "Lara/Ref"
};
Console.WriteLine();
Console.WriteLine("=== SIDE-BY-SIDE COMPARISON ===");
Console.WriteLine();
Console.WriteLine($"| Scenario | Engine | Req/sec | {ratioHeader} | P50 (ms) | P95 (ms) | P99 (ms) | P99 Ratio | Alloc/Req (B) | Alloc Delta | GC (G0/G1/G2) | Errors |");
Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|---:|");

for (var i = 0; i < scenarios.Length; i++)
{
    var reference = reportOrder[0];
    var m = results[reference][i];
    Console.WriteLine($"| {scenarios[i].Name} | {reference.ShortLabel} | {m.RequestsPerSec:N0} | baseline | {m.P50Ms:F2} | {m.P95Ms:F2} | {m.P99Ms:F2} | baseline | {m.BytesPerRequest:N0} | baseline | {m.Gen0}/{m.Gen1}/{m.Gen2} | {m.Errors} |");
    foreach (var candidate in reportOrder.Skip(1))
    {
        var l = results[candidate][i];
        var throughputRatio = l.RequestsPerSec / m.RequestsPerSec * 100.0;
        var p99Ratio = m.P99Ms > 0 ? l.P99Ms / m.P99Ms : 1.0;
        var allocDelta = l.BytesPerRequest - m.BytesPerRequest;
        var allocDeltaPct = m.BytesPerRequest > 0 ? allocDelta / m.BytesPerRequest * 100.0 : 0.0;
        Console.WriteLine($"| {scenarios[i].Name} | {candidate.ShortLabel} | **{l.RequestsPerSec:N0}** | **{throughputRatio:F1}%** | {l.P50Ms:F2} | {l.P95Ms:F2} | {l.P99Ms:F2} | {p99Ratio:F3}x | {l.BytesPerRequest:N0} | {allocDelta:+0;-0;0} B ({allocDeltaPct:+0.0;-0.0;0.0}%) | {l.Gen0}/{l.Gen1}/{l.Gen2} | {l.Errors} |");
    }
}

if (scenarios.Any(static s => s.IsDatabase))
{
    Console.WriteLine();
    Console.WriteLine("=== DATABASE TIMING & POOL BREAKDOWN ===");
    Console.WriteLine();
    Console.WriteLine("| Scenario | Engine | Cmds/Req | Mean Req (ms) | Command/Req (ms) | Queue/Req (ms) | Other/Req (ms) | Pool Waits | Timeouts |");
    Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");

    for (var i = 0; i < scenarios.Length; i++)
    {
        if (!scenarios[i].IsDatabase) continue;
        foreach (var engine in reportOrder)
        {
            var r = results[engine][i];
            var otherMs = r.MeanLatencyMs - r.MeanCommandMs - r.MeanPoolWaitMs;
            Console.WriteLine($"| {scenarios[i].Name} | {engine.ShortLabel} | {r.CommandsPerRequest:F2} | {r.MeanLatencyMs:F3} | {r.MeanCommandMs:F3} | {r.MeanPoolWaitMs:F3} | {otherMs:F3} | {r.PoolWaits:N0} | {r.ConnectionTimeouts} |");
        }
    }
}

if (options.Suite == "comparison")
{
    // Preserve unrounded results without serializing paths or connection details.
    Console.WriteLine("COMPARISON_JSON " + JsonSerializer.Serialize(new
    {
        concurrency = options.Concurrency,
        dbMaxPoolSize = options.DbMaxPoolSize,
        warmupSeconds = options.WarmupSeconds,
        durationSeconds = options.DurationSeconds,
        rotation = options.Rotation,
        reverseOrder = options.ReverseOrder,
        onlyPublish = options.OnlyPublish,
        traced = options.TraceDir is not null,
        order = engines.Select(e => e.DataMode),
        minimal = results[minimal],
        direct = results[direct],
        helper = results[helper]
    }));
}

static Scenario[] BuildScenarios(RunnerOptions options)
{
    var list = new List<Scenario>();

    if (options.Suite is "inmemory" or "all")
    {
        list.Add(new Scenario(
            "Scenario 1 (GET /health)",
            ScenarioKind.Health,
            HttpMethod.Get,
            "/health",
            null,
            200,
            CommandsPerRequest: null));
        list.Add(new Scenario(
            "Scenario 2 (GET /api/v1/users/42)",
            ScenarioKind.UserRead,
            HttpMethod.Get,
            "/api/v1/users/42",
            null,
            200,
            CommandsPerRequest: null));
        list.Add(new Scenario(
            "Scenario 3 (POST /api/v1/users + 3 MW)",
            ScenarioKind.UserCreate,
            HttpMethod.Post,
            "/api/v1/users",
            "{\"name\":\"Alice\",\"email\":\"alice@laranet.dev\",\"role\":\"admin\"}",
            201,
            CommandsPerRequest: null));
    }

    if (options.Suite == "issues")
    {
        // M6: the same feature built from packages (LaraNet) and with Minimal API. Each host process
        // starts with 200 seeded issues; the validation pass then updates issue 1 and creates one issue,
        // identically on both hosts. Owner updates rewrite existing issues and creates grow the in-memory
        // store, so mutating scenarios run last and create runs after everything else. Both effects are
        // the same on both hosts, which run the scenarios in the same order.
        list.Add(new Scenario("M6 1 (list issues 200)", ScenarioKind.IssueList, HttpMethod.Get, "/issues?limit=20", null, 200, CommandsPerRequest: null));
        list.Add(new Scenario("M6 2 (show issue 200)", ScenarioKind.IssueShow, HttpMethod.Get, "/issues/1", null, 200, CommandsPerRequest: null));
        list.Add(new Scenario("M6 3 (invalid create 422)", ScenarioKind.IssueCreateInvalid, HttpMethod.Post, "/issues",
            """{"title":"  ","description":"Rejected by validation.","priority":"urgent"}""", 422, CommandsPerRequest: null));
        list.Add(new Scenario("M6 4 (non-owner update 403)", ScenarioKind.IssueUpdateDenied, HttpMethod.Put, "/issues/1", null, 403, CommandsPerRequest: null));
        list.Add(new Scenario("M6 5 (owner update 200)", ScenarioKind.IssueUpdateOwner, HttpMethod.Put, "/issues/1", null, 200, CommandsPerRequest: null));
        list.Add(new Scenario("M6 6 (create issue 201)", ScenarioKind.IssueCreate, HttpMethod.Post, "/issues", null, 201, CommandsPerRequest: null));
        return list.ToArray();
    }

    if (options.Suite != "inmemory" && string.IsNullOrWhiteSpace(options.ConnectionString))
        throw new ArgumentException("--connection-string is required when running database scenarios.");

    if (options.Suite is "db" or "all")
    {
        list.Add(new Scenario(
            "DB 1 (GET /api/v1/posts/{slug} hit)",
            ScenarioKind.DbPostLookupHit,
            HttpMethod.Get,
            "/api/v1/posts/hello-laranet",
            null,
            200,
            CommandsPerRequest: 1));
        list.Add(new Scenario(
            "DB 2 (GET /api/v1/posts/{slug} miss 404)",
            ScenarioKind.DbPostLookupMiss,
            HttpMethod.Get,
            "/api/v1/posts/does-not-exist",
            null,
            404,
            CommandsPerRequest: 1));
    }

    if (options.Suite is "db" or "validation" or "all")
    {
        list.Add(new Scenario(
            "DB 3 (POST /api/v1/posts draft create)",
            ScenarioKind.DbPostCreateDraft,
            HttpMethod.Post,
            "/api/v1/posts",
            null,
            201,
            CommandsPerRequest: 1));
    }

    if (options.Suite is "validation" or "all")
    {
        list.Add(new Scenario(
            "M2 invalid fields (422)",
            ScenarioKind.InvalidDraft,
            HttpMethod.Post,
            "/api/v1/posts",
            """{"slug":"Invalid slug","title":"  ","body":"Draft body"}""",
            422,
            CommandsPerRequest: 0));
        var malformed = new Scenario(
            "M2 malformed JSON (400)",
            ScenarioKind.MalformedDraft,
            HttpMethod.Post,
            "/api/v1/posts",
            """{"slug":"draft","title":""",
            400,
            CommandsPerRequest: 0);
        list.Add(malformed);
        // Keep the original truncated object as a control. A syntax error inside
        // a closed object exercises the JSON parser even with truncation checks.
        list.Add(malformed with
        {
            Name = "M2 invalid JSON syntax (400)",
            Body = """{"slug":"draft","title":,"body":"Draft body"}"""
        });
    }

    if (options.Suite is "data" or "comparison")
    {
        list.Add(new Scenario(
            "M3 1a (published lookup hit 200)",
            ScenarioKind.DataPublishedLookupHit,
            HttpMethod.Get,
            "/api/v1/published-posts/post-001",
            null,
            200,
            CommandsPerRequest: 1));
        list.Add(new Scenario(
            "M3 1b (published lookup miss 404)",
            ScenarioKind.DataPublishedLookupMiss,
            HttpMethod.Get,
            "/api/v1/published-posts/draft-welcome",
            null,
            404,
            CommandsPerRequest: 1));
        list.Add(new Scenario(
            "M3 2 (posts page w/ author, size=20)",
            ScenarioKind.DataPostsPage,
            HttpMethod.Get,
            "/api/v1/posts?page=1&pageSize=20",
            null,
            200,
            CommandsPerRequest: 2));
        list.Add(new Scenario(
            "M3 3 (publish + event tx 200)",
            ScenarioKind.DataPublishPost,
            HttpMethod.Post,
            "/api/v1/posts/bench-draft-000001/publish",
            null,
            200,
            // SELECT + BEGIN + UPDATE + INSERT + COMMIT, plus the job INSERT that M16 added: the notification row's
            // created observer queues DeliverPublicationNotification inside the publish transaction.
            CommandsPerRequest: 6));
    }

    if (options.Suite == "policy")
    {
        list.Add(new Scenario(
            "M4 1 (owner draft edit 200)",
            ScenarioKind.PolicyOwnerEdit,
            HttpMethod.Put,
            "/api/v1/posts/policy-draft-000001",
            null,
            200,
            CommandsPerRequest: 2));
        list.Add(new Scenario(
            "M4 2 (other author denied 403)",
            ScenarioKind.PolicyOtherAuthorDenied,
            HttpMethod.Put,
            "/api/v1/posts/policy-draft-000001",
            null,
            403,
            CommandsPerRequest: 1));
        list.Add(new Scenario(
            "M4 3 (anonymous denied 401)",
            ScenarioKind.PolicyAnonymousDenied,
            HttpMethod.Put,
            "/api/v1/posts/draft-welcome",
            """{"title":"Anonymous Edit","body":"Must be rejected before DB"}""",
            401,
            CommandsPerRequest: 0));
        list.Add(new Scenario(
            "M4 4 (missing post 404)",
            ScenarioKind.PolicyMissingPost,
            HttpMethod.Put,
            "/api/v1/posts/missing-policy",
            """{"title":"Missing Edit","body":"Slug does not exist"}""",
            404,
            CommandsPerRequest: 1));
    }

    if (options.Suite == "notify")
    {
        list.Add(new Scenario(
            "M5 1 (publish + outbox + worker 200)",
            ScenarioKind.NotifyPublishPost,
            HttpMethod.Post,
            "/api/v1/posts/notify-draft-000001/publish",
            null,
            200,
            CommandsPerRequest: 5,
            EnforceExactCommandCount: false));
        list.Add(new Scenario(
            "M5 2 (inspect delivered notifications 200)",
            ScenarioKind.NotifyInspectDelivered,
            HttpMethod.Get,
            "/api/v1/notifications?status=delivered&limit=20",
            null,
            200,
            CommandsPerRequest: 1,
            EnforceExactCommandCount: false));
    }

    if (options.Suite == "pages")
    {
        // Two builds (M14): the M13 cache serves the published list, so a list is 1 command (the drafts), not 2.
        list.AddRange(options.BaselineBuild
            ? PageWorkloads.Scenarios().Select(static s => s with { CommandsPerRequest = Math.Min(s.CommandsPerRequest ?? 0, 1), EnforceExactCommandCount = false })
            : PageWorkloads.Scenarios());
    }

    if (options.Suite == "cache")
        list.AddRange(PageWorkloads.CacheScenarios());

    if (options.Suite == "inertia")
        list.AddRange(InertiaWorkloads.Scenarios());

    if (options.Suite is "web" or "pages")
    {
        // One browser cycle per "request": GET the edit form, PUT it through POST + _method with the session's CSRF
        // token and cookies, follow the 302 and render the flash. Three HTTP requests; at least four SQL commands
        // (edit binding, update binding + UPDATE, edit binding) plus whatever the session store issues.
        // M10 (pages) runs it with cookie state on both hosts, so the four commands are exact.
        list.Add(new Scenario(
            options.Suite == "pages" ? "M10 8 (form cycle: GET + PUT + redirect GET)" : "M9 web edit cycle (GET form + PUT + redirect GET)",
            ScenarioKind.WebEditCycle,
            HttpMethod.Get,
            "/posts/web-draft-000001/edit",
            null,
            200,
            CommandsPerRequest: 4,
            EnforceExactCommandCount: options.Suite == "pages" && !options.BaselineBuild));
    }

    if (options.OnlyPublish)
        list.RemoveAll(static s => s.Kind != ScenarioKind.DataPublishPost);

    return list.ToArray();
}

static async Task<List<RunResult>> RunSuiteForServerAsync(
    EngineSpec engine,
    Scenario[] scenarios,
    RunnerOptions options)
{
    var publishDraftSeedCount = Math.Max(120_000, Math.Max(options.WarmupSeconds, options.DurationSeconds) * 25_000);
    var hasDb = options.ConnectionString is not null && scenarios.Any(static s => s.IsDatabase);
    await using var schema = hasDb ? await PostTestSchema.CreateAsync(options.ConnectionString!) : null;
    if (schema is not null)
    {
        options = options with { ConnectionString = schema.ConnectionString };
        await PostDatabaseInitializer.MigrateAndSeedAsync(schema.ConnectionString);
    }

    Console.WriteLine($"--- Starting {engine.Label} on port {engine.Port} ---");
    var psi = new ProcessStartInfo
    {
        FileName = "dotnet",
        UseShellExecute = false
    };
    // Benchmark backlog: LARANET_BENCH_SERVER_CPUS pins the host to its own CPUs (taskset -c), away from the runner.
    if (Environment.GetEnvironmentVariable("LARANET_BENCH_SERVER_CPUS") is { Length: > 0 } serverCpus)
    {
        psi.FileName = "taskset";
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(serverCpus);
        psi.ArgumentList.Add("dotnet");
    }
    psi.ArgumentList.Add(engine.DllPath);
    psi.ArgumentList.Add("--port");
    psi.ArgumentList.Add(engine.Port.ToString());
    psi.Environment.Remove("LARANET_CONNECTION_STRING");
    psi.Environment.Remove("LARANET_DATA_MODE");
    psi.Environment["LARANET_AUTH_SIGNING_KEY"] = PolicyTokens.SigningKey;
    psi.Environment.Remove("LARANET_ENABLE_WORKER");
    psi.Environment.Remove("LARANET_MIXED_BENCHMARK");
    psi.Environment.Remove("LARANET_WORKER_POLL_MS");
    if (options.Suite == "issues")
        psi.Environment["ISSUES_BENCH_DIAGNOSTICS"] = "1";
    psi.Environment.Remove("LARANET_DB_COMMAND_TRACE");
    psi.Environment.Remove("LARANET_DB_COMMAND_TRACE_FILE");
    string? commandTracePath = null;
    if (options.TraceDir is not null)
    {
        Directory.CreateDirectory(options.TraceDir);
        commandTracePath = Path.Combine(options.TraceDir, $"{engine.DataMode}-commands.bin");
        // Preallocated in the host at startup: 8,000,000 commands, 128 MB, outside any measured window.
        psi.Environment["LARANET_DB_COMMAND_TRACE"] = "8000000";
        psi.Environment["LARANET_DB_COMMAND_TRACE_FILE"] = commandTracePath;
    }
    if (hasDb)
    {
        psi.Environment["LARANET_CONNECTION_STRING"] = options.ConnectionString;
        psi.ArgumentList.Add("--db-max-pool-size");
        psi.ArgumentList.Add(options.DbMaxPoolSize.ToString());
        if (options.Suite == "notify")
        {
            psi.ArgumentList.Add("--enable-worker");
            psi.ArgumentList.Add("--worker-poll-ms");
            psi.ArgumentList.Add("25");
        }
    }
    if (engine.DataMode is "direct" or "helper")
    {
        psi.ArgumentList.Add("--data-mode");
        psi.ArgumentList.Add(engine.DataMode);
    }
    foreach (var extra in engine.ExtraArgs ?? [])
        psi.ArgumentList.Add(extra);
    psi.Environment.Remove("LARANET_CACHE_STORE");
    // Benchmark backlog: LARANET_BENCH_CACHE_STORE gives every host that cache store (an engine's own Env still wins).
    // Two-build page runs need "null": the runner reseeds between scenarios behind the app's back, so an in-process
    // cache of the post list (M13) would serve the previous scenario's posts.
    if (Environment.GetEnvironmentVariable("LARANET_BENCH_CACHE_STORE") is { Length: > 0 } benchCacheStore)
        psi.Environment["LARANET_CACHE_STORE"] = benchCacheStore;
    foreach (var (name, value) in engine.Env ?? [])
        psi.Environment[name] = value;

    using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {engine.DllPath}");

    var baseUrl = $"http://127.0.0.1:{engine.Port}";
    using var handler = new SocketsHttpHandler
    {
        MaxConnectionsPerServer = Math.Max(options.Concurrency * 2, 64),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };
    using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };
    // M9 browser cycles manage cookies and redirects themselves, per worker.
    using var browserHandler = new SocketsHttpHandler
    {
        MaxConnectionsPerServer = Math.Max(options.Concurrency * 2, 64),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        UseCookies = false,
        AllowAutoRedirect = false
    };
    using var browser = new HttpClient(browserHandler) { BaseAddress = new Uri(baseUrl) };

    var results = new List<RunResult>();
    try
    {
        for (var attempt = 0; ; attempt++)
        {
            if (proc.HasExited || attempt == 50)
                throw new InvalidOperationException($"{engine.Label} failed to become ready on {baseUrl}");
            try
            {
                using var response = await client.GetAsync("/health");
                if (response.IsSuccessStatusCode) break;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
        }

        // A healthy server on this port might be a different process. Check before any POST.
        if (options.Suite == "issues")
        {
            var gc = await client.GetFromJsonAsync<GcSnapshot>("/_diagnostics/gc");
            if (gc?.ProcessId != proc.Id || !gc.IsServerGC)
                throw new InvalidOperationException($"{engine.Label}: unexpected server process or GC mode (process {gc?.ProcessId}, server GC {gc?.IsServerGC}).");
            foreach (var scenario in scenarios)
                await ValidateIssueScenarioAsync(client, scenario);
        }
        else
        using (var diagnostics = await client.GetAsync("/_diagnostics/db"))
        {
            diagnostics.EnsureSuccessStatusCode();
            var snapshot = await diagnostics.Content.ReadFromJsonAsync<DbDiagnosticsSnapshot>();
            if (snapshot is null || snapshot.ProcessId != proc.Id || snapshot.Enabled != hasDb ||
                (hasDb && snapshot.MaxPoolSize != options.DbMaxPoolSize))
                throw new InvalidOperationException($"{engine.Label}: unexpected server process or database pool.");
            if (engine.DataMode is not null &&
                (!diagnostics.Headers.TryGetValues("X-Data-Mode", out var modes) || modes.Single() != engine.DataMode))
                throw new InvalidOperationException($"{engine.Label}: expected data mode {engine.DataMode}.");
        }

        // Validate in-memory control endpoints if present
        foreach (var scenario in scenarios.Where(static s => !s.IsDatabase && s.Kind < ScenarioKind.IssueList))
            await ValidateInMemoryScenarioAsync(client, scenario);

        // Validate DB endpoints, concurrent conflict, fresh-scope readback, and in-flight cancellation recovery
        if (hasDb)
        {
            if (options.Suite is "data" or "comparison")
            {
                await ValidateDataAccessBehaviorAsync(client, engine.Label, options.ConnectionString!);
            }
            else if (options.Suite == "web")
            {
                await WebBrowser.ValidateAsync(browser, engine.Label, options.ConnectionString!);
            }
            else if (options.Suite == "pages")
            {
                await WebBrowser.ValidateAsync(browser, engine.Label, options.ConnectionString!);
                await PageWorkloads.ValidateAsync(browser, engine.Label, options.ConnectionString!, options.HtmlDir);
            }
            else if (options.Suite == "cache")
            {
                await WebBrowser.ValidateAsync(browser, engine.Label, options.ConnectionString!);
                await PageWorkloads.ValidateAsync(browser, engine.Label, options.ConnectionString!, null, PageWorkloads.CacheScenarios());
            }
            else if (options.Suite == "inertia")
            {
                await InertiaWorkloads.ValidateAsync(browser, engine.Label, options.ConnectionString!);
            }
            else if (options.Suite == "policy")
            {
                await ValidatePolicyBehaviorAsync(client, baseUrl, engine.Label, options.ConnectionString!, PolicyTokens.ByAuthorId);
            }
            else if (options.Suite == "notify")
            {
                await ValidateNotifyBehaviorAsync(client, engine.Label, options.ConnectionString!);
            }
            else
            {
                await ValidateDatabaseBehaviorAsync(client, engine.Label, options.ConnectionString!);
                foreach (var scenario in scenarios.Where(static s => s.CommandsPerRequest == 0))
                    await ValidateRejectedDraftAsync(client, scenario);
                if (scenarios.FirstOrDefault(static s => s.Kind == ScenarioKind.MalformedDraft) is { } malformed)
                {
                    await ValidateRejectedDraftAsync(client, malformed with { Name = "Empty body", Body = "" });
                    await ValidateRejectedDraftAsync(client, malformed with { Name = "JSON null", Body = "null" });
                    await ValidateRejectedDraftAsync(client, malformed with { Name = "Wrong field type", Body = """{"slug":12}""" });
                    await ValidateRejectedDraftAsync(client, malformed with { Name = "Trailing JSON", Body = """{} {}""" });
                    await ValidateRejectedDraftAsync(client, malformed with
                    {
                        Name = "Unsupported media type",
                        Body = """{"slug":"plain-text","title":"Draft","body":""}""",
                        ExpectedStatus = 415
                    }, "text/plain");

                    var invalid = scenarios.Single(static s => s.Kind == ScenarioKind.InvalidDraft);
                    await ValidateRejectedDraftAsync(client, invalid, "application/json; charset=utf-8");
                    await ValidateRejectedDraftAsync(client, invalid, "application/vnd.laranet+json");
                }
            }

            if (!options.ValidateOnly)
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
        }

        Console.WriteLine($"  {engine.Label} passed all response checks.");
        if (options.ValidateOnly) return results;

        var runTag = Guid.NewGuid().ToString("N")[..8];
        foreach (var scenario in scenarios)
        {
            if (scenario.Kind == ScenarioKind.DbPostCreateDraft)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
            }
            else if (scenario.Kind == ScenarioKind.DataPublishPost)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, publishDraftSeedCount);
            }
            else if (scenario.Kind == ScenarioKind.NotifyPublishPost)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, publishDraftSeedCount, "notify-draft");
            }
            else if (scenario.Kind == ScenarioKind.NotifyInspectDelivered)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await SeedInspectNotificationsAsync(options.ConnectionString!, deliveredCount: 500, failedCount: 20);
            }
            else if (scenario.Kind is ScenarioKind.PolicyOwnerEdit or ScenarioKind.PolicyOtherAuthorDenied)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, 500, "policy-draft");
            }

            // M9: one draft and one signed-in browser session per worker, kept from warmup through measurement.
            WebBrowser[]? browsers = null;
            if (scenario.Kind == ScenarioKind.WebEditCycle)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, options.Concurrency, "web-draft");
                browsers = await WebBrowser.SignInAllAsync(browser, options.Concurrency);
            }

            // M10: one signed-in cookie set, replayed by every worker (reseeded first).
            var page = PageWorkloads.IsPage(scenario.Kind)
                ? await PageWorkloads.PrepareAsync(browser, scenario, options.ConnectionString!)
                : InertiaWorkloads.IsInertia(scenario.Kind)
                ? await InertiaWorkloads.PrepareAsync(browser, scenario, options.ConnectionString!)
                : null;

            Console.Write($"  Running {scenario.Name} (warmup {options.WarmupSeconds}s + load {options.DurationSeconds}s)...");
            // Warmup
            var warmupSeq = new SharedSequence();
            var (_, warmupErrors, _) = browsers is not null
                ? await WebBrowser.ExecuteLoadAsync(browser, browsers, TimeSpan.FromSeconds(options.WarmupSeconds), recordLatencies: false)
                : page is not null
                ? await PageWorkloads.ExecuteLoadAsync(browser, page, options.Concurrency, TimeSpan.FromSeconds(options.WarmupSeconds), recordLatencies: false)
                : await ExecuteLoadAsync(client, scenario, options.Concurrency, TimeSpan.FromSeconds(options.WarmupSeconds), recordLatencies: false, runTag: $"{runTag}w", sharedSeq: warmupSeq, authorTokens: PolicyTokens.ByAuthorId);
            if (scenario.Kind is ScenarioKind.DataPublishPost or ScenarioKind.NotifyPublishPost && warmupSeq.Current > publishDraftSeedCount)
                throw new InvalidOperationException($"{engine.Label} {scenario.Name} warmup exhausted {publishDraftSeedCount:N0} seeded drafts ({warmupSeq.Current:N0} issued).");
            if (warmupErrors != 0)
                throw new InvalidOperationException($"{engine.Label} {scenario.Name}: {warmupErrors} warmup errors.");

            // Reset table right before measurement for DB writes so both hosts start from identical seeded state
            if (scenario.Kind == ScenarioKind.DbPostCreateDraft)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
            }
            else if (scenario.Kind == ScenarioKind.DataPublishPost)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, publishDraftSeedCount);
            }
            else if (scenario.Kind == ScenarioKind.NotifyPublishPost)
            {
                await WaitForNotificationsDrainedAsync(options.ConnectionString!, expectedDelivered: null, timeout: TimeSpan.FromSeconds(30));
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, publishDraftSeedCount, "notify-draft");
            }
            else if (scenario.Kind == ScenarioKind.PolicyOwnerEdit)
            {
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
                await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(options.ConnectionString!, 500, "policy-draft");
            }

            var notifyBefore = scenario.Kind == ScenarioKind.NotifyPublishPost
                ? await client.GetFromJsonAsync<NotificationDiagnosticsSnapshot>("/_diagnostics/notifications")
                    ?? throw new InvalidOperationException("Failed to read notification diagnostics before")
                : null;

            var gcBefore = await client.GetFromJsonAsync<GcSnapshot>("/_diagnostics/gc")
                ?? throw new InvalidOperationException("Failed to read GC snapshot before");
            var dbBefore = scenario.IsDatabase
                ? await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
                    ?? throw new InvalidOperationException("Failed to read DB snapshot before")
                : null;

            var tracing = commandTracePath is not null && scenario.IsDatabase;
            CommitProbe? probe = null;
            ConcurrentBag<(long[] Starts, double[] LatenciesUs)>? timeline = null;
            if (tracing)
            {
                // Discard warmup and seeding commands, then sample commit latency on a separate connection.
                await TailCorrelation.FlushCommandTraceAsync(client, engine.Label);
                probe = await CommitProbe.StartAsync(options.ConnectionString!);
                timeline = new();
            }

            var measureSeq = new SharedSequence();
            var loadStart = Stopwatch.GetTimestamp();
            var (count, errors, latenciesUs) = browsers is not null
                ? await WebBrowser.ExecuteLoadAsync(browser, browsers, TimeSpan.FromSeconds(options.DurationSeconds), recordLatencies: true)
                : page is not null
                ? await PageWorkloads.ExecuteLoadAsync(browser, page, options.Concurrency, TimeSpan.FromSeconds(options.DurationSeconds), recordLatencies: true)
                : await ExecuteLoadAsync(client, scenario, options.Concurrency, TimeSpan.FromSeconds(options.DurationSeconds), recordLatencies: true, runTag: $"{runTag}m", sharedSeq: measureSeq, authorTokens: PolicyTokens.ByAuthorId, timeline: timeline);
            var loadTime = Stopwatch.GetElapsedTime(loadStart);
            var probeSamples = probe is null ? null : await probe.StopAsync();
            if (scenario.Kind is ScenarioKind.DataPublishPost or ScenarioKind.NotifyPublishPost && measureSeq.Current > publishDraftSeedCount)
                throw new InvalidOperationException($"{engine.Label} {scenario.Name} measurement exhausted {publishDraftSeedCount:N0} seeded drafts ({measureSeq.Current:N0} issued).");

            var gcAfter = await client.GetFromJsonAsync<GcSnapshot>("/_diagnostics/gc")
                ?? throw new InvalidOperationException("Failed to read GC snapshot after");
            var dbAfter = scenario.IsDatabase
                ? await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
                    ?? throw new InvalidOperationException("Failed to read DB snapshot after")
                : null;
            var notifyImmediatelyAfter = scenario.Kind == ScenarioKind.NotifyPublishPost
                ? await client.GetFromJsonAsync<NotificationDiagnosticsSnapshot>("/_diagnostics/notifications")
                    ?? throw new InvalidOperationException("Failed to read notification diagnostics immediately after")
                : null;

            if (count == 0 || errors != 0)
                throw new InvalidOperationException($"{engine.Label} {scenario.Name}: {count} responses, {errors} errors. Comparison invalid.");

            TailCorrelation? tail = null;
            if (tracing)
            {
                var dropped = await TailCorrelation.FlushCommandTraceAsync(client, engine.Label);
                tail = TailCorrelation.Analyze(timeline!, commandTracePath!, dropped, probeSamples!, options.TraceDir!, engine.DataMode!);
            }

            var elapsedSec = loadTime.TotalSeconds;
            var rps = count / elapsedSec;
            var allocBytes = Math.Max(0, gcAfter.TotalAllocatedBytes - gcBefore.TotalAllocatedBytes);
            var bytesPerReq = (double)allocBytes / count;
            var allocRateMb = allocBytes / (1024.0 * 1024.0) / elapsedSec;

            var meanLatencyMs = latenciesUs.Length > 0 ? latenciesUs.Average() / 1000.0 : 0.0;
            Array.Sort(latenciesUs);
            var p50 = Percentile(latenciesUs, 0.50) / 1000.0;
            var p95 = Percentile(latenciesUs, 0.95) / 1000.0;
            var p99 = Percentile(latenciesUs, 0.99) / 1000.0;

            var dbCmds = dbBefore is not null && dbAfter is not null ? dbAfter.CommandsExecuted - dbBefore.CommandsExecuted : 0;
            var dbCmdMs = dbBefore is not null && dbAfter is not null ? Math.Max(0.0, dbAfter.TotalCommandDurationMs - dbBefore.TotalCommandDurationMs) : 0.0;
            var dbPoolWaits = dbBefore is not null && dbAfter is not null ? Math.Max(0, dbAfter.PoolWaits - dbBefore.PoolWaits) : 0;
            var dbPoolWaitMs = dbBefore is not null && dbAfter is not null ? Math.Max(0.0, dbAfter.TotalPoolWaitDurationMs - dbBefore.TotalPoolWaitDurationMs) : 0.0;
            var dbTimeouts = dbBefore is not null && dbAfter is not null ? Math.Max(0, dbAfter.ConnectionTimeouts - dbBefore.ConnectionTimeouts) : 0;

            // Benchmark backlog: since M16 the publishing app runs a queue worker in process that polls the jobs table
            // once a second (Sleep = 1), outside any request. An exact count allows that many extra commands.
            var backgroundAllowance = (long)Math.Ceiling(loadTime.TotalSeconds) + 2;
            var invalidCommands = scenario.EnforceExactCommandCount
                ? dbCmds < count * scenario.CommandsPerRequest || dbCmds > count * scenario.CommandsPerRequest + backgroundAllowance
                : dbCmds < count * scenario.CommandsPerRequest;

            if (dbAfter is not null &&
                (invalidCommands || dbTimeouts != 0 || dbAfter.PendingRequests != 0))
                throw new InvalidOperationException(
                    $"{engine.Label} {scenario.Name}: {count} responses, {dbCmds} commands " +
                    $"(expected {(scenario.EnforceExactCommandCount ? "" : ">=")}{scenario.CommandsPerRequest} per request), {dbTimeouts} timeouts, " +
                    $"{dbAfter.PendingRequests} still queued. Comparison invalid.");

            var result = new RunResult(
                scenario.Name,
                rps,
                meanLatencyMs,
                p50,
                p95,
                p99,
                bytesPerReq,
                allocRateMb,
                gcAfter.Gen0 - gcBefore.Gen0,
                gcAfter.Gen1 - gcBefore.Gen1,
                gcAfter.Gen2 - gcBefore.Gen2,
                gcAfter.ThreadCount,
                errors,
                CommandsPerRequest: count > 0 ? (double)dbCmds / count : 0.0,
                MeanCommandMs: count > 0 ? dbCmdMs / count : 0.0,
                MeanPoolWaitMs: count > 0 ? dbPoolWaitMs / count : 0.0,
                PoolWaits: dbPoolWaits,
                ConnectionTimeouts: dbTimeouts,
                Requests: count,
                GcPauseMs: gcAfter.PauseTicks is long end && gcBefore.PauseTicks is long start
                    ? TimeSpan.FromTicks(end - start).TotalMilliseconds
                    : null,
                Tail: tail);

            results.Add(result);
            var dbNote = scenario.IsDatabase
                ? $" | cmd={result.MeanCommandMs:F2}ms ({result.CommandsPerRequest:F2} cmd/req) | wait={result.MeanPoolWaitMs:F2}ms"
                : string.Empty;
            var pauses = result.GcPauseMs is double pauseMs
                ? $" | GC pause={pauseMs:F2}ms"
                : string.Empty;
            Console.WriteLine($" {rps:N0} req/s | P99={p99:F2}ms | {bytesPerReq:N0} B/req | GC={result.Gen0}/{result.Gen1}/{result.Gen2}{pauses} | err={errors}{dbNote}");
            if (tail is not null)
                Console.WriteLine("  " + tail.Describe());
            if (browsers is not null)
                Console.WriteLine("  " + WebBrowser.Describe(browsers));
            if (scenario.Kind == ScenarioKind.DataPublishPost)
                await VerifyPublishedEventsAsync(options.ConnectionString!, count);
            else if (scenario.Kind == ScenarioKind.NotifyPublishPost)
                await VerifyNotifiedPublishesAsync(client, options.ConnectionString!, engine.Label, count, loadStart, loadTime, notifyBefore!, notifyImmediatelyAfter!, options.MaxNotifyBacklog);
        }
    }
    finally
    {
        try
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
        }
        catch { }
    }

    return results;
}

static async Task VerifyPublishedEventsAsync(string connectionString, long expected)
{
    // Outside the timing window, after a reset that left no events. The unique
    // (post_id, event_type) index makes each matching publish a distinct post.
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        """
        SELECT count(*), count(*) FILTER (
            WHERE p.slug LIKE 'bench-draft-%' AND p.status = 'published'
              AND e.event_type = 'post.published' AND e.occurred_at_utc = p.published_at_utc)
        FROM post_events e JOIN posts p ON p.id = e.post_id
        """, connection);
    await using var rows = await command.ExecuteReaderAsync();
    await rows.ReadAsync();
    if (rows.GetInt64(0) != expected || rows.GetInt64(1) != expected)
        throw new InvalidOperationException($"Expected {expected} publishes with one matching event each.");
    Console.WriteLine($"  Verified {expected:N0} committed publishes with matching events.");
}

static async Task SeedInspectNotificationsAsync(string connectionString, int deliveredCount, int failedCount)
{
    var total = deliveredCount + failedCount;
    await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(connectionString, total, "inspect-post");

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        """
        WITH seeded AS (
            SELECT id, slug, title, row_number() OVER (ORDER BY id) AS rn
            FROM posts
            WHERE slug LIKE 'inspect-post-%'
        )
        INSERT INTO post_notifications (
            event_id, post_id, notification_type, post_slug, post_title,
            status, attempt_count, max_attempts, next_attempt_at_utc,
            locked_until_utc, last_error, created_at_utc, delivered_at_utc
        )
        SELECT
            gen_random_uuid(),
            s.id,
            'post.published',
            s.slug,
            s.title,
            CASE WHEN s.rn <= $1 THEN 'delivered' ELSE 'failed' END,
            CASE WHEN s.rn <= $1 THEN 1 ELSE 5 END,
            5,
            now(),
            NULL,
            CASE WHEN s.rn <= $1 THEN NULL ELSE 'Simulated exhausted delivery error' END,
            now(),
            CASE WHEN s.rn <= $1 THEN now() ELSE NULL END
        FROM seeded s;
        """, connection);
    cmd.Parameters.AddWithValue(deliveredCount);
    await cmd.ExecuteNonQueryAsync();

    await using var analyzeCmd = new NpgsqlCommand("ANALYZE post_notifications;", connection);
    await analyzeCmd.ExecuteNonQueryAsync();
}

static async Task WaitForNotificationsDrainedAsync(
    string connectionString,
    long? expectedDelivered,
    TimeSpan timeout)
{
    var sw = Stopwatch.StartNew();
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        """
        SELECT
            count(*) FILTER (WHERE status IN ('pending', 'processing')) AS remaining,
            count(*) FILTER (WHERE status = 'delivered') AS delivered,
            count(*) FILTER (WHERE status = 'failed') AS failed
        FROM post_notifications;
        """, connection);

    while (true)
    {
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        var remaining = reader.GetInt64(0);
        var delivered = reader.GetInt64(1);
        var failed = reader.GetInt64(2);
        await reader.CloseAsync();

        if (failed > 0)
            throw new InvalidOperationException($"Notification drain encountered {failed} failed notifications.");

        if (remaining == 0 && (!expectedDelivered.HasValue || delivered == expectedDelivered.Value))
            return;

        if (sw.Elapsed > timeout)
            throw new TimeoutException(
                $"Timed out waiting for notifications to drain after {sw.Elapsed.TotalSeconds:F1}s " +
                $"(remaining={remaining}, delivered={delivered}, expected={expectedDelivered?.ToString() ?? "any"}).");

        await Task.Delay(25);
    }
}

static async Task VerifyNotifiedPublishesAsync(
    HttpClient client,
    string connectionString,
    string label,
    long expected,
    long loadStart,
    TimeSpan loadTime,
    NotificationDiagnosticsSnapshot before,
    NotificationDiagnosticsSnapshot immediatelyAfter,
    int? maxBacklog)
{
    var inWindowUnique = immediatelyAfter.UniqueEffects - before.UniqueEffects;
    var backlog = expected - inWindowUnique;
    await WaitForNotificationsDrainedAsync(connectionString, expected, TimeSpan.FromSeconds(60));
    var totalTime = Stopwatch.GetElapsedTime(loadStart);

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        """
        SELECT
            count(*) AS total_notifications,
            count(*) FILTER (
                WHERE p.slug LIKE 'notify-draft-%' AND p.status = 'published'
                  AND n.post_slug = p.slug AND n.post_title = p.title
                  AND n.notification_type = 'post.published' AND n.created_at_utc = p.published_at_utc
                  AND e.occurred_at_utc = p.published_at_utc
                  AND n.status = 'delivered' AND n.delivered_at_utc IS NOT NULL
                  AND n.attempt_count = 1 AND n.last_error IS NULL) AS valid_delivered
        FROM post_notifications n
        JOIN posts p ON p.id = n.post_id
        LEFT JOIN post_events e ON e.post_id = p.id AND e.event_type = n.notification_type;
        """, connection);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    var total = reader.GetInt64(0);
    var valid = reader.GetInt64(1);
    if (total != expected || valid != expected)
        throw new InvalidOperationException(
            $"{label}: expected {expected} delivered notifications, found total={total}, valid={valid}.");

    var after = await client.GetFromJsonAsync<NotificationDiagnosticsSnapshot>("/_diagnostics/notifications")
        ?? throw new InvalidOperationException($"{label}: failed to read notification diagnostics after.");
    var uniqueDelta = after.UniqueEffects - before.UniqueEffects;
    var dupDelta = after.DuplicateDeliveries - before.DuplicateDeliveries;
    if (!after.WorkerEnabled || uniqueDelta != expected || dupDelta != 0)
        throw new InvalidOperationException(
            $"{label}: receiver mismatch after drain (workerEnabled={after.WorkerEnabled}, uniqueDelta={uniqueDelta}, expected={expected}, dupDelta={dupDelta}).");

    Console.WriteLine($"  Verified {expected:N0} publishes drained to delivered with 0 duplicates (in-window={inWindowUnique:N0}, drain={(totalTime - loadTime).TotalMilliseconds:F0}ms).");
    Console.WriteLine($"  Receiver effects at HTTP cutoff: {inWindowUnique / (double)expected:P2} | " +
        $"remaining={backlog:N0} | load through verified drain={totalTime.TotalSeconds:F3}s | " +
        $"{expected / totalTime.TotalSeconds:N0} delivered/s including drain.");

    if (maxBacklog is int limit && backlog > limit)
        throw new InvalidOperationException(
            $"{label}: {backlog:N0} events still awaited the receiver at HTTP cutoff (limit {limit:N0}).");
}

static async Task ValidateNotifyBehaviorAsync(HttpClient client, string label, string connectionString)
{
    var diag0 = await client.GetFromJsonAsync<NotificationDiagnosticsSnapshot>("/_diagnostics/notifications");
    if (diag0 is not { WorkerEnabled: true })
        throw new InvalidOperationException($"{label}: expected background notification worker to be enabled.");

    // 1. Publish draft-welcome -> 200 with pending notification + stable EventId
    Guid welcomeEventId;
    using (var pubResp = await client.PostAsync("/api/v1/posts/draft-welcome/publish", content: null))
    {
        if (pubResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 publishing draft-welcome, got {(int)pubResp.StatusCode}.");
        var payload = await pubResp.Content.ReadFromJsonAsync<PublishPostResponse>(PublishingJsonContext.Default.PublishPostResponse);
        if (payload?.Notification is null || payload.Notification.EventId == Guid.Empty ||
            payload.Notification.Status != NotificationStatus.Pending)
            throw new InvalidOperationException($"{label}: publish response missing pending notification: {payload}");
        welcomeEventId = payload.Notification.EventId;
    }

    // 2. Wait for background worker to deliver welcomeEventId
    NotificationRecord? delivered = null;
    for (var i = 0; i < 200; i++)
    {
        using var showResp = await client.GetAsync($"/api/v1/notifications/{welcomeEventId}");
        if (showResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 fetching notification {welcomeEventId}, got {(int)showResp.StatusCode}.");
        delivered = await showResp.Content.ReadFromJsonAsync<NotificationRecord>(PublishingJsonContext.Default.NotificationRecord);
        if (delivered?.Status == NotificationStatus.Delivered)
            break;
        await Task.Delay(25);
    }

    if (delivered is not { Status: NotificationStatus.Delivered, AttemptCount: 1, DeliveredAtUtc: not null } ||
        delivered.PostSlug != "draft-welcome")
        throw new InvalidOperationException($"{label}: notification {welcomeEventId} did not reach delivered state: {delivered}");

    // 3. Inspection list by status
    var deliveredList = await client.GetFromJsonAsync<NotificationListResponse>(
        "/api/v1/notifications?status=delivered&limit=20",
        PublishingJsonContext.Default.NotificationListResponse);
    if (deliveredList is null || !deliveredList.Items.Any(i => i.EventId == welcomeEventId))
        throw new InvalidOperationException($"{label}: delivered notification {welcomeEventId} missing from GET /api/v1/notifications?status=delivered.");

    // 4. Invalid status filter -> 400; invalid/unknown eventId -> 404
    using (var badStatus = await client.GetAsync("/api/v1/notifications?status=bogus"))
    {
        if (badStatus.StatusCode != HttpStatusCode.BadRequest)
            throw new InvalidOperationException($"{label}: expected 400 for invalid status filter, got {(int)badStatus.StatusCode}.");
    }
    using (var badGuid = await client.GetAsync("/api/v1/notifications/not-a-guid"))
    {
        if (badGuid.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"{label}: expected 404 for malformed eventId, got {(int)badGuid.StatusCode}.");
    }
    using (var missingGuid = await client.GetAsync($"/api/v1/notifications/{Guid.NewGuid()}"))
    {
        if (missingGuid.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"{label}: expected 404 for unknown eventId, got {(int)missingGuid.StatusCode}.");
    }

    // 5. Concurrent publish race on draft-roadmap -> one 200, one 409, one delivered notification, zero duplicates
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<HttpStatusCode> RacePublishAsync()
    {
        await gate.Task;
        using var r = await client.PostAsync("/api/v1/posts/draft-roadmap/publish", content: null);
        return r.StatusCode;
    }

    var r1 = RacePublishAsync();
    var r2 = RacePublishAsync();
    gate.SetResult();
    var raceOutcomes = await Task.WhenAll(r1, r2);
    if (raceOutcomes.Count(static s => s == HttpStatusCode.OK) != 1 ||
        raceOutcomes.Count(static s => s == HttpStatusCode.Conflict) != 1)
        throw new InvalidOperationException($"{label}: expected one 200 and one 409 on concurrent publish race, got {raceOutcomes[0]} and {raceOutcomes[1]}.");

    await WaitForNotificationsDrainedAsync(connectionString, expectedDelivered: 2, timeout: TimeSpan.FromSeconds(10));

    var diag1 = await client.GetFromJsonAsync<NotificationDiagnosticsSnapshot>("/_diagnostics/notifications");
    if (diag1 is not { WorkerEnabled: true, UniqueEffects: 2, DuplicateDeliveries: 0 })
        throw new InvalidOperationException($"{label}: expected 2 unique delivered effects with 0 duplicates, got {diag1}.");
}

static HttpRequestMessage CreateRequest(
    Scenario scenario,
    byte[]? staticBody,
    int workerId,
    long seq,
    string runTag,
    SharedSequence? sharedSeq = null,
    string[]? authorTokens = null)
{
    switch (scenario.Kind)
    {
        case ScenarioKind.DbPostLookupHit:
        {
            var idx = (int)((seq + workerId * 13L) % PostDatabaseInitializer.BenchmarkSeedCount) + 1;
            return new HttpRequestMessage(HttpMethod.Get, $"/api/v1/posts/post-{idx:D3}");
        }
        case ScenarioKind.DbPostLookupMiss:
            return new HttpRequestMessage(HttpMethod.Get, $"/api/v1/posts/missing-{workerId}-{seq}");
        case ScenarioKind.DbPostCreateDraft:
        {
            var slug = $"draft-{runTag}-w{workerId}-{seq}";
            var json = $"{{\"slug\":\"{slug}\",\"title\":\"Draft {seq}\",\"body\":\"Persistent draft body for M1 benchmark\"}}";
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/posts")
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json))
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return req;
        }
        case ScenarioKind.DataPublishedLookupHit:
        {
            var idx = (int)((seq + workerId * 13L) % PostDatabaseInitializer.BenchmarkSeedCount) + 1;
            return new HttpRequestMessage(HttpMethod.Get, $"/api/v1/published-posts/post-{idx:D3}");
        }
        case ScenarioKind.DataPublishedLookupMiss:
        {
            var path = (seq & 1) == 0
                ? "/api/v1/published-posts/draft-welcome"
                : $"/api/v1/published-posts/missing-{workerId}-{seq}";
            return new HttpRequestMessage(HttpMethod.Get, path);
        }
        case ScenarioKind.DataPostsPage:
        {
            var page = (int)((seq + workerId) % 5) + 1;
            return new HttpRequestMessage(HttpMethod.Get, $"/api/v1/posts?page={page}&pageSize=20");
        }
        case ScenarioKind.DataPublishPost:
        {
            var next = sharedSeq!.Next();
            return new HttpRequestMessage(HttpMethod.Post, $"/api/v1/posts/bench-draft-{next:D6}/publish");
        }
        case ScenarioKind.NotifyPublishPost:
        {
            var next = sharedSeq!.Next();
            return new HttpRequestMessage(HttpMethod.Post, $"/api/v1/posts/notify-draft-{next:D6}/publish");
        }
        case ScenarioKind.NotifyInspectDelivered:
            return new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications?status=delivered&limit=20");
        case ScenarioKind.IssueShow:
            return new HttpRequestMessage(HttpMethod.Get, $"/issues/{(seq + workerId * 13L) % 200 + 1}");
        case ScenarioKind.IssueCreate:
            return IssueRequest(HttpMethod.Post, "/issues", "alice-token", Encoding.UTF8.GetBytes(
                $"{{\"title\":\"Load issue w{workerId} #{seq}\",\"description\":\"Created by the M6 load runner.\",\"priority\":\"normal\"}}"));
        case ScenarioKind.IssueCreateInvalid:
            return IssueRequest(HttpMethod.Post, "/issues", "alice-token", staticBody!);
        case ScenarioKind.IssueUpdateOwner or ScenarioKind.IssueUpdateDenied:
        {
            // Odd ids belong to Alice. Bob is denied before any change.
            var id = (seq + workerId * 17L) % 100 * 2 + 1;
            var token = scenario.Kind == ScenarioKind.IssueUpdateOwner ? "alice-token" : "bob-token";
            return IssueRequest(HttpMethod.Put, $"/issues/{id}", token, Encoding.UTF8.GetBytes(
                $"{{\"title\":\"Updated issue {id} #{seq}\",\"description\":\"Edited by the M6 load runner.\",\"priority\":\"high\",\"status\":\"open\"}}"));
        }
        case ScenarioKind.PolicyOwnerEdit:
        {
            var idx = (int)((seq + workerId * 17L) % 500) + 1;
            var authorId = (idx % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            var json = $"{{\"title\":\"Updated Draft {idx:D6} #{seq}\",\"body\":\"Owner {authorId} edit #{seq}\"}}";
            var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/posts/policy-draft-{idx:D6}")
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json))
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authorTokens![authorId]);
            req.Headers.Add("X-Correlation-Id", $"m4-edit-w{workerId}-s{seq}-a{authorId}");
            return req;
        }
        case ScenarioKind.PolicyOtherAuthorDenied:
        {
            var idx = (int)((seq + workerId * 17L) % 500) + 1;
            var ownerId = (idx % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            var otherAuthorId = (ownerId % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            var json = $"{{\"title\":\"Unauthorized Edit {seq}\",\"body\":\"Author {otherAuthorId} denied\"}}";
            var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/posts/policy-draft-{idx:D6}")
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json))
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authorTokens![otherAuthorId]);
            req.Headers.Add("X-Correlation-Id", $"m4-deny-w{workerId}-s{seq}-a{otherAuthorId}");
            return req;
        }
        case ScenarioKind.PolicyAnonymousDenied:
        {
            var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/posts/draft-welcome")
            {
                Content = new ByteArrayContent(staticBody!)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Add("X-Correlation-Id", $"m4-anon-w{workerId}-s{seq}");
            return req;
        }
        case ScenarioKind.PolicyMissingPost:
        {
            var authorId = (int)((seq + workerId) % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/posts/missing-policy-{workerId}-{seq}")
            {
                Content = new ByteArrayContent(staticBody!)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authorTokens![authorId]);
            req.Headers.Add("X-Correlation-Id", $"m4-miss-w{workerId}-s{seq}-a{authorId}");
            return req;
        }
        default:
        {
            var req = new HttpRequestMessage(scenario.Method, scenario.Path);
            if (staticBody is not null)
            {
                req.Content = new ByteArrayContent(staticBody);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                if (scenario.Kind == ScenarioKind.UserCreate)
                {
                    req.Headers.Add("X-Correlation-Id", "bench-corr-1");
                    req.Headers.Add("X-Api-Key", "bench-key-1");
                }
            }
            return req;
        }
    }
}

static HttpRequestMessage IssueRequest(HttpMethod method, string path, string token, byte[] body)
{
    var req = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(body) };
    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    return req;
}

// One request per scenario before load. samples/contract_check.py covers the full contract.
static async Task ValidateIssueScenarioAsync(HttpClient client, Scenario scenario)
{
    var bodyBytes = scenario.Body is null ? null : Encoding.UTF8.GetBytes(scenario.Body);
    using var req = CreateRequest(scenario, bodyBytes, 0, 0, "val");
    using var resp = await client.SendAsync(req);
    var text = await resp.Content.ReadAsStringAsync();
    if ((int)resp.StatusCode != scenario.ExpectedStatus)
        throw new InvalidOperationException($"{scenario.Name} returned HTTP {(int)resp.StatusCode}: {text}");

    var json = JsonNode.Parse(text)!.AsObject();
    var valid = scenario.Kind switch
    {
        ScenarioKind.IssueList => json["items"]!.AsArray() is { Count: 20 } items && (int)items[0]!["id"]! == 200,
        ScenarioKind.IssueShow => (int)json["id"]! == 1 && (string)json["title"]! == "Seed issue 1",
        ScenarioKind.IssueCreateInvalid => json["errors"]?["title"] is not null && json["errors"]?["priority"] is not null && json.Count == 1,
        ScenarioKind.IssueUpdateDenied => (string?)json["error"] == "Only the issue owner can update it.",
        ScenarioKind.IssueUpdateOwner => (int)json["id"]! == 1 && ((string)json["title"]!).StartsWith("Updated issue 1 #", StringComparison.Ordinal),
        ScenarioKind.IssueCreate => (int)json["id"]! > 200 && (int)json["ownerId"]! == 1 &&
            resp.Headers.Location?.OriginalString == $"/issues/{(int)json["id"]!}",
        _ => false
    };
    if (!valid)
        throw new InvalidOperationException($"{scenario.Name} returned an unexpected body: {text}");
}

static async Task ValidateInMemoryScenarioAsync(HttpClient client, Scenario scenario)
{
    var bodyBytes = scenario.Body is null ? null : Encoding.UTF8.GetBytes(scenario.Body);
    using var req = CreateRequest(scenario, bodyBytes, 0, 0, "val");
    using var resp = await client.SendAsync(req);
    if ((int)resp.StatusCode != scenario.ExpectedStatus)
        throw new InvalidOperationException($"{scenario.Name} returned HTTP {(int)resp.StatusCode}.");

    if (scenario.Path == "/health")
    {
        if (await resp.Content.ReadAsStringAsync() != "OK")
            throw new InvalidOperationException("Unexpected health response.");
        return;
    }

    var user = await resp.Content.ReadFromJsonAsync<UserPayload>();
    if (scenario.Method == HttpMethod.Get)
    {
        if (user != new UserPayload(42, "User 42", "user42@laranet.dev", "member"))
            throw new InvalidOperationException("Unexpected user read response.");
        return;
    }

    if (user is not { Id: > 0, Name: "Alice", Email: "alice@laranet.dev", Role: "admin" })
        throw new InvalidOperationException("Unexpected user creation response.");
    if (resp.Headers.GetValues("X-Correlation-Id").Single() != "bench-corr-1" ||
        resp.Headers.GetValues("X-Auth-Checked").Single() != "true" ||
        !long.TryParse(resp.Headers.GetValues("X-Response-Time-Us").Single(), out var elapsed) || elapsed < 0)
        throw new InvalidOperationException("Unexpected middleware headers.");
}

static async Task ValidateRejectedDraftAsync(HttpClient client, Scenario scenario, string mediaType = "application/json")
{
    const string diagnostics = "/_diagnostics/db";
    var before = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>(diagnostics);
    using var req = CreateRequest(scenario, Encoding.UTF8.GetBytes(scenario.Body!), 0, 0, "val");
    req.Content!.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
    using var resp = await client.SendAsync(req);
    var after = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>(diagnostics);
    if (before is not { Enabled: true } || after is not { Enabled: true } ||
        after.CommandsExecuted != before.CommandsExecuted)
        throw new InvalidOperationException($"{scenario.Name} failed the zero-command check.");

    var expected = scenario.ExpectedStatus switch
    {
        422 => """
            {"errors":{"title":["A title is required."],"slug":["Use lowercase letters, digits and single hyphens."]}}
            """,
        400 => """{"error":"Invalid JSON request payload."}""",
        415 => """{"error":"Expected a JSON content type."}""",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };
    if ((int)resp.StatusCode != scenario.ExpectedStatus ||
        resp.Content.Headers.ContentType?.MediaType != "application/json" ||
        !JsonNode.DeepEquals(JsonNode.Parse(expected), await resp.Content.ReadFromJsonAsync<JsonNode>()))
        throw new InvalidOperationException($"{scenario.Name} returned an unexpected status or JSON error.");
}

static async Task ValidateDataAccessBehaviorAsync(HttpClient client, string label, string connectionString)
{
    var expectedPublishedCount = PostDatabaseInitializer.CanonicalSeedPosts.Count(static p => p.Status == PostStatus.Published);

    // 0. Sanity-check existing M0/M1 routes have no regression in helper mode
    using (var healthResp = await client.GetAsync("/health"))
    {
        if (healthResp.StatusCode != HttpStatusCode.OK || await healthResp.Content.ReadAsStringAsync() != "OK")
            throw new InvalidOperationException($"{label}: /health sanity check failed.");
    }
    using (var m1Resp = await client.GetAsync("/api/v1/posts/hello-laranet"))
    {
        if (m1Resp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: M1 /api/v1/posts/hello-laranet returned {(int)m1Resp.StatusCode}.");
        var m1Post = await m1Resp.Content.ReadFromJsonAsync<Post>();
        if (m1Post is not { Id: > 0, Slug: "hello-laranet", Status: PostStatus.Published })
            throw new InvalidOperationException($"{label}: unexpected M1 post payload: {m1Post}");
    }

    // 1. Task 1: Published lookup hit (200), draft miss (404), unknown miss (404) — each exactly 1 DB command
    var hitBefore = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
        ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
    using (var hitResp = await client.GetAsync("/api/v1/published-posts/hello-laranet"))
    {
        if (hitResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 for published lookup, got {(int)hitResp.StatusCode}.");
        var post = await hitResp.Content.ReadFromJsonAsync<PublishedPost>();
        if (post is not { Id: > 0, Slug: "hello-laranet", Status: PostStatus.Published, AuthorName: "Ada Lovelace", PublishedAtUtc: not null })
            throw new InvalidOperationException($"{label}: unexpected published post payload: {post}");
    }
    var hitAfter = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
        ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
    if (hitAfter.CommandsExecuted - hitBefore.CommandsExecuted != 1)
        throw new InvalidOperationException($"{label}: expected 1 DB command for published hit, got {hitAfter.CommandsExecuted - hitBefore.CommandsExecuted}.");

    foreach (var missSlug in new[] { "draft-welcome", "does-not-exist" })
    {
        var missBefore = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
            ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
        using var missResp = await client.GetAsync($"/api/v1/published-posts/{missSlug}");
        var missAfter = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
            ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
        if (missResp.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"{label}: expected 404 for '{missSlug}', got {(int)missResp.StatusCode}.");
        var body = await missResp.Content.ReadAsStringAsync();
        if (body != "Not Found")
            throw new InvalidOperationException($"{label}: unexpected 404 body '{body}' for '{missSlug}'.");
        if (missAfter.CommandsExecuted - missBefore.CommandsExecuted != 1)
            throw new InvalidOperationException($"{label}: expected 1 DB command for miss '{missSlug}', got {missAfter.CommandsExecuted - missBefore.CommandsExecuted}.");
    }

    // 2. Task 2: Paginate posts with author names across page sizes 5, 20, 50 (constant 2 commands, stable ordering)
    foreach (var size in new[] { 5, 20, 50 })
    {
        var dbBefore = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
            ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
        using var pageResp = await client.GetAsync($"/api/v1/posts?page=1&pageSize={size}");
        var dbAfter = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
            ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");

        if (pageResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 for pageSize={size}, got {(int)pageResp.StatusCode}.");
        if (dbAfter.CommandsExecuted - dbBefore.CommandsExecuted != 2)
            throw new InvalidOperationException($"{label}: expected 2 DB commands for pageSize={size}, got {dbAfter.CommandsExecuted - dbBefore.CommandsExecuted}.");

        var page = await pageResp.Content.ReadFromJsonAsync<PostPage>();
        if (page is null || page.TotalCount != expectedPublishedCount || page.Items.Count != size ||
            page.Page != 1 || page.PageSize != size || page.HasPrevious || !page.HasNext)
            throw new InvalidOperationException($"{label}: unexpected pagination metadata for pageSize={size}: {page}");

        if (page.Items.Any(static p => p.Status != PostStatus.Published || string.IsNullOrWhiteSpace(p.AuthorName)))
            throw new InvalidOperationException($"{label}: page items contained unpublished post or missing author.");
    }

    // Verify stable ordering across consecutive pages (page 1 & page 2, size 20)
    var page1 = await client.GetFromJsonAsync<PostPage>("/api/v1/posts?page=1&pageSize=20")
        ?? throw new InvalidOperationException($"{label}: failed to read page 1.");
    var page2 = await client.GetFromJsonAsync<PostPage>("/api/v1/posts?page=2&pageSize=20")
        ?? throw new InvalidOperationException($"{label}: failed to read page 2.");
    var ids1 = page1.Items.Select(static i => i.Id).ToHashSet();
    if (page2.Items.Any(i => ids1.Contains(i.Id)))
        throw new InvalidOperationException($"{label}: duplicate posts across page 1 and page 2.");
    var last1 = page1.Items[^1];
    var first2 = page2.Items[0];
    if (first2.CreatedAtUtc > last1.CreatedAtUtc || (first2.CreatedAtUtc == last1.CreatedAtUtc && first2.Id >= last1.Id))
        throw new InvalidOperationException($"{label}: unstable ordering across page boundary.");

    // 3. Task 3: Publish draft (200) + fresh readback + already-published (409) + missing (404) + concurrent race
    using (var pubResp = await client.PostAsync("/api/v1/posts/draft-welcome/publish", content: null))
    {
        if (pubResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 publishing draft-welcome, got {(int)pubResp.StatusCode}.");
        var published = await pubResp.Content.ReadFromJsonAsync<PublishPostResponse>();
        if (published is null ||
            published.Post.Slug != "draft-welcome" ||
            published.Post.Status != PostStatus.Published ||
            published.Event.PostId != published.Post.Id ||
            published.Event.EventType != PostEventTypes.Published ||
            published.Event.Id <= 0)
            throw new InvalidOperationException($"{label}: unexpected publish payload: {published}");
    }

    using (var readbackResp = await client.GetAsync("/api/v1/published-posts/draft-welcome"))
    {
        if (readbackResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 reading back published draft-welcome, got {(int)readbackResp.StatusCode}.");
        var readback = await readbackResp.Content.ReadFromJsonAsync<PublishedPost>();
        if (readback is not { Slug: "draft-welcome", Status: PostStatus.Published, AuthorName: "Ada Lovelace", PublishedAtUtc: not null })
            throw new InvalidOperationException($"{label}: unexpected published readback: {readback}");
    }

    using (var againResp = await client.PostAsync("/api/v1/posts/draft-welcome/publish", content: null))
    {
        if (againResp.StatusCode != HttpStatusCode.Conflict)
            throw new InvalidOperationException($"{label}: expected 409 re-publishing draft-welcome, got {(int)againResp.StatusCode}.");
        var conflictBody = await againResp.Content.ReadAsStringAsync();
        if (!JsonNode.DeepEquals(JsonNode.Parse(conflictBody), JsonNode.Parse("""{"error":"Post is already published."}""")))
            throw new InvalidOperationException($"{label}: unexpected 409 body '{conflictBody}'.");
    }

    using (var missingResp = await client.PostAsync("/api/v1/posts/no-such-draft/publish", content: null))
    {
        if (missingResp.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"{label}: expected 404 publishing missing post, got {(int)missingResp.StatusCode}.");
        var missingBody = await missingResp.Content.ReadAsStringAsync();
        if (missingBody != "Not Found")
            throw new InvalidOperationException($"{label}: unexpected 404 publish body '{missingBody}'.");
    }

    // Concurrent publish race on draft-roadmap -> one 200, one 409, one post_events row
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<HttpStatusCode> RacePublishAsync()
    {
        await gate.Task;
        using var resp = await client.PostAsync("/api/v1/posts/draft-roadmap/publish", content: null);
        return resp.StatusCode;
    }

    var p1 = RacePublishAsync();
    var p2 = RacePublishAsync();
    gate.SetResult();
    var raceOutcomes = await Task.WhenAll(p1, p2);
    if (raceOutcomes.Count(static s => s == HttpStatusCode.OK) != 1 ||
        raceOutcomes.Count(static s => s == HttpStatusCode.Conflict) != 1)
    {
        throw new InvalidOperationException($"{label}: expected one 200 and one 409 on concurrent publish race, got {raceOutcomes[0]} and {raceOutcomes[1]}.");
    }

    await using (var conn = new NpgsqlConnection(connectionString))
    {
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM post_events e
            JOIN posts p ON p.id = e.post_id
            WHERE p.slug = 'draft-roadmap' AND e.event_type = 'post.published';
            """, conn);
        var eventCount = (long)(await cmd.ExecuteScalarAsync() ?? 0L);
        if (eventCount != 1)
            throw new InvalidOperationException($"{label}: expected 1 post_events row for 'draft-roadmap', found {eventCount}.");
    }

    var dbDiag = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db");
    if (dbDiag is not { Enabled: true, CommandsExecuted: > 0 })
        throw new InvalidOperationException($"{label}: DB diagnostics not reporting executed commands: {dbDiag}");
}

static async Task ValidatePolicyBehaviorAsync(
    HttpClient client,
    string baseUrl,
    string label,
    string connectionString,
    string[] authorTokens)
{
    async Task<(HttpResponseMessage Response, long CommandDelta)> SendAndMeasureAsync(HttpRequestMessage request)
    {
        var before = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
            ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
        var resp = await client.SendAsync(request);
        var after = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
            ?? throw new InvalidOperationException($"{label}: failed to read DB diagnostics.");
        return (resp, after.CommandsExecuted - before.CommandsExecuted);
    }

    // M16's in-process queue worker polls once per second; a single retry avoids colliding with that background poll
    // while still failing deterministically if the endpoint itself executes unexpected SQL.
    async Task<(HttpResponseMessage Response, long CommandDelta)> SendExpectingCmdsAsync(Func<HttpRequestMessage> build, long expectedCmds)
    {
        using var req1 = build();
        var (r1, c1) = await SendAndMeasureAsync(req1);
        if (c1 == expectedCmds) return (r1, c1);
        r1.Dispose();
        using var req2 = build();
        return await SendAndMeasureAsync(req2);
    }

    static HttpRequestMessage BuildPut(string slug, string body, string? bearerToken, string correlationId, string mediaType = "application/json")
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/posts/{slug}")
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };
        if (bearerToken is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Add("X-Correlation-Id", correlationId);
        return req;
    }

    // 1. Anonymous -> 401, 0 SQL
    {
        var (resp, cmds) = await SendExpectingCmdsAsync(() => BuildPut("draft-welcome", """{"title":"Anon","body":"Nope"}""", null, "val-anon"), 0);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.Unauthorized || cmds != 0 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-anon" ||
                resp.Headers.Contains("X-Author-Id") ||
                !resp.Headers.WwwAuthenticate.Any(static h => h.Scheme == "Bearer") ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Authentication required."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: anonymous edit check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 2. Invalid token -> 401, 0 SQL
    {
        var (resp, cmds) = await SendExpectingCmdsAsync(() => BuildPut("draft-welcome", """{"title":"Tampered","body":"Nope"}""", "v1.1.0000000000000000000000000000000000000000000000000000000000000000", "val-bad-token"), 0);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.Unauthorized || cmds != 0 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-bad-token" ||
                resp.Headers.Contains("X-Author-Id") ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Invalid authentication token."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: invalid token check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 3. Malformed JSON -> 400, 0 SQL
    {
        var (resp, cmds) = await SendExpectingCmdsAsync(() => BuildPut("draft-welcome", """{"title":"Broken","body":""", authorTokens[1], "val-malformed"), 0);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.BadRequest || cmds != 0 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-malformed" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "1" ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Invalid JSON request payload."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: malformed JSON check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 4. Unsupported media type -> 415, 0 SQL
    {
        var (resp, cmds) = await SendExpectingCmdsAsync(() => BuildPut("draft-welcome", """{"title":"Plain","body":"Text"}""", authorTokens[1], "val-415", "text/plain"), 0);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.UnsupportedMediaType || cmds != 0 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-415" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "1" ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Expected a JSON content type."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: unsupported media type check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 5. Invalid fields -> 422, 0 SQL
    {
        var (resp, cmds) = await SendExpectingCmdsAsync(() => BuildPut("draft-welcome", """{"title":"   ","body":"Valid"}""", authorTokens[1], "val-422"), 0);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.UnprocessableEntity || cmds != 0 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-422" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "1" ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"errors":{"title":["A title is required."]}}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: invalid fields check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 6. Missing post -> 404, 1 SQL
    {
        var (resp, cmds) = await SendExpectingCmdsAsync(() => BuildPut("no-such-draft-m4", """{"title":"Missing","body":"Body"}""", authorTokens[1], "val-404"), 1);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.NotFound || cmds != 1 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-404" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "1" ||
                await resp.Content.ReadAsStringAsync() != "Not Found")
                throw new InvalidOperationException($"{label}: missing post check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 7. Other author editing draft-welcome (owner=1, caller=2) -> 403, 1 SQL, 0 writes
    using (var req = BuildPut("draft-welcome", """{"title":"Hijacked","body":"Nope"}""", authorTokens[2], "val-403-draft"))
    {
        var (resp, cmds) = await SendAndMeasureAsync(req);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.Forbidden || cmds != 1 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-403-draft" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "2" ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Only the post author can edit this draft."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: other author check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 8. Owner editing published post hello-laranet (owner=1, caller=1) -> 409, 1 SQL, 0 writes
    using (var req = BuildPut("hello-laranet", """{"title":"Mutated Published","body":"Nope"}""", authorTokens[1], "val-409-pub"))
    {
        var (resp, cmds) = await SendAndMeasureAsync(req);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.Conflict || cmds != 1 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-409-pub" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "1" ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Published posts cannot be edited."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: owner published edit check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // 9. Non-owner editing published post hello-laranet (owner=1, caller=2) -> 403, 1 SQL, 0 writes
    using (var req = BuildPut("hello-laranet", """{"title":"NonOwner Published","body":"Nope"}""", authorTokens[2], "val-403-pub"))
    {
        var (resp, cmds) = await SendAndMeasureAsync(req);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.Forbidden || cmds != 1 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-403-pub" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "2" ||
                !JsonNode.DeepEquals(JsonNode.Parse("""{"error":"Only the post author can edit this draft."}"""), await resp.Content.ReadFromJsonAsync<JsonNode>()))
                throw new InvalidOperationException($"{label}: non-owner published edit check failed (status={(int)resp.StatusCode}, cmds={cmds}).");
        }
    }

    // Verify denied writes did not mutate draft-welcome or hello-laranet
    var unchangedDraft = await client.GetFromJsonAsync<Post>("/api/v1/posts/draft-welcome");
    var unchangedPub = await client.GetFromJsonAsync<Post>("/api/v1/posts/hello-laranet");
    if (unchangedDraft is not { Title: "Draft Welcome", Status: PostStatus.Draft } ||
        unchangedPub is not { Title: "Hello LaraNet", Status: PostStatus.Published })
        throw new InvalidOperationException($"{label}: denied edit mutated database rows.");

    // 10. Owner editing draft-welcome (owner=1, caller=1) -> 200, 2 SQL + fresh readback
    using (var req = BuildPut("draft-welcome", """{"title":"Draft Welcome Revised","body":"Updated by Ada"}""", authorTokens[1], "val-200-owner"))
    {
        var (resp, cmds) = await SendAndMeasureAsync(req);
        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.OK || cmds != 2 ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != "val-200-owner" ||
                resp.Headers.GetValues("X-Author-Id").Single() != "1")
                throw new InvalidOperationException($"{label}: owner draft edit failed (status={(int)resp.StatusCode}, cmds={cmds}).");

            var updated = await resp.Content.ReadFromJsonAsync<Post>();
            if (updated is not { Id: > 0, Slug: "draft-welcome", Title: "Draft Welcome Revised", Body: "Updated by Ada", Status: PostStatus.Draft })
                throw new InvalidOperationException($"{label}: unexpected owner edit response: {updated}");
        }
    }

    var readback = await client.GetFromJsonAsync<Post>("/api/v1/posts/draft-welcome");
    if (readback is not { Slug: "draft-welcome", Title: "Draft Welcome Revised", Body: "Updated by Ada", Status: PostStatus.Draft })
        throw new InvalidOperationException($"{label}: fresh readback mismatch after owner edit: {readback}");

    // 11. Interleaved concurrent multi-user isolation check over reused connections (MaxConnectionsPerServer = 2)
    await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(connectionString, 20, "iso-draft");
    using var reuseHandler = new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
    using var reuseClient = new HttpClient(reuseHandler) { BaseAddress = new Uri(baseUrl) };

    var tasks = Enumerable.Range(1, 40).Select(async i =>
    {
        var kind = i % 5;
        var corr = $"iso-{i}-{kind}";
        if (kind == 0)
        {
            // Owner edit (200)
            var draftIdx = (i % 20) + 1;
            var ownerId = (draftIdx % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            var title = $"Iso Title {i}";
            using var req = BuildPut($"iso-draft-{draftIdx:D6}", $"{{\"title\":\"{title}\",\"body\":\"Body {i}\"}}", authorTokens[ownerId], corr);
            using var resp = await reuseClient.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.OK ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != corr ||
                resp.Headers.GetValues("X-Author-Id").Single() != ownerId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException($"{label}: isolation failure on owner edit {i}.");
            var post = await resp.Content.ReadFromJsonAsync<Post>();
            if (post is null || post.Title != title)
                throw new InvalidOperationException($"{label}: isolation payload mismatch on owner edit {i}.");
        }
        else if (kind == 1)
        {
            // Other author (403)
            var draftIdx = (i % 20) + 1;
            var ownerId = (draftIdx % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            var otherId = (ownerId % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            using var req = BuildPut($"iso-draft-{draftIdx:D6}", """{"title":"Denied","body":"Body"}""", authorTokens[otherId], corr);
            using var resp = await reuseClient.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.Forbidden ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != corr ||
                resp.Headers.GetValues("X-Author-Id").Single() != otherId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException($"{label}: isolation failure on 403 case {i}.");
        }
        else if (kind == 2)
        {
            // Anonymous (401)
            using var req = BuildPut("draft-welcome", """{"title":"Anon","body":"Body"}""", null, corr);
            using var resp = await reuseClient.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.Unauthorized ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != corr ||
                resp.Headers.Contains("X-Author-Id"))
                throw new InvalidOperationException($"{label}: isolation failure on anonymous case {i}.");
        }
        else if (kind == 3)
        {
            // Missing post (404)
            var authorId = (i % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            using var req = BuildPut($"missing-iso-{i}", """{"title":"Miss","body":"Body"}""", authorTokens[authorId], corr);
            using var resp = await reuseClient.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.NotFound ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != corr ||
                resp.Headers.GetValues("X-Author-Id").Single() != authorId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException($"{label}: isolation failure on 404 case {i}.");
        }
        else
        {
            // Invalid payload (422)
            var authorId = (i % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1;
            using var req = BuildPut("draft-welcome", """{"title":"","body":"Body"}""", authorTokens[authorId], corr);
            using var resp = await reuseClient.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.UnprocessableEntity ||
                resp.Headers.GetValues("X-Correlation-Id").Single() != corr ||
                resp.Headers.GetValues("X-Author-Id").Single() != authorId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException($"{label}: isolation failure on 422 case {i}.");
        }
    });
    await Task.WhenAll(tasks);
}

static async Task CancelBlockedLookupAsync(HttpClient client, string label, string connectionString)
{
    await using (var lockConn = new NpgsqlConnection(connectionString))
    {
        await lockConn.OpenAsync();
        await using var tx = await lockConn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("LOCK TABLE posts IN ACCESS EXCLUSIVE MODE;", lockConn, tx))
        {
            await lockCmd.ExecuteNonQueryAsync();
        }

        using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lookup = client.GetAsync("/api/v1/posts/hello-laranet", cancelCts.Token);
        await PostDatabaseInitializer.WaitForPostReaderAsync(tx, blocked: true);
        cancelCts.Cancel();
        try
        {
            using var response = await lookup;
            throw new InvalidOperationException($"{label}: in-flight lookup returned {response.StatusCode} after cancellation.");
        }
        catch (OperationCanceledException) when (cancelCts.IsCancellationRequested) { }

        await PostDatabaseInitializer.WaitForPostReaderAsync(tx, blocked: false);
        await tx.RollbackAsync();
    }
}

static async Task ValidateDatabaseBehaviorAsync(HttpClient client, string label, string connectionString)
{
    // 1. Seeded lookup hit -> 200 OK
    using (var hitResp = await client.GetAsync("/api/v1/posts/hello-laranet"))
    {
        if (hitResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 for seeded post, got {(int)hitResp.StatusCode}.");
        var post = await hitResp.Content.ReadFromJsonAsync<Post>();
        if (post is not { Id: > 0, Slug: "hello-laranet", Title: "Hello LaraNet", Status: PostStatus.Published })
            throw new InvalidOperationException($"{label}: unexpected seeded post payload: {post}");
    }

    // 2. Lookup miss -> 404 Not Found
    using (var missResp = await client.GetAsync("/api/v1/posts/does-not-exist"))
    {
        if (missResp.StatusCode != HttpStatusCode.NotFound)
            throw new InvalidOperationException($"{label}: expected 404 for missing post, got {(int)missResp.StatusCode}.");
        var missBody = await missResp.Content.ReadAsStringAsync();
        if (missBody != "Not Found")
            throw new InvalidOperationException($"{label}: unexpected 404 body '{missBody}'.");
    }

    // 3. Draft creation -> 201 Created + fresh-scope readback -> 200 OK
    const string createSlug = "runner-validation-draft";
    var createJson = $$"""{"slug":"{{createSlug}}","title":"Runner Draft","body":"Created during validation"}""";
    Post? created;
    using (var createResp = await client.PostAsync("/api/v1/posts", new StringContent(createJson, Encoding.UTF8, "application/json")))
    {
        if (createResp.StatusCode != HttpStatusCode.Created)
            throw new InvalidOperationException($"{label}: expected 201 for draft create, got {(int)createResp.StatusCode}.");
        created = await createResp.Content.ReadFromJsonAsync<Post>();
        if (created is not { Id: > 0, Slug: createSlug, Title: "Runner Draft", Body: "Created during validation", Status: PostStatus.Draft })
            throw new InvalidOperationException($"{label}: unexpected created post payload: {created}");
    }

    using (var readbackResp = await client.GetAsync($"/api/v1/posts/{createSlug}"))
    {
        if (readbackResp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: expected 200 on readback, got {(int)readbackResp.StatusCode}.");
        var readback = await readbackResp.Content.ReadFromJsonAsync<Post>();
        if (readback != created)
            throw new InvalidOperationException($"{label}: readback mismatch. Expected {created}, got {readback}");
    }

    // 4. Simultaneous duplicate slug creation -> one 201, one 409, one row in PostgreSQL
    const string raceSlug = "runner-race-slug";
    var raceJson = $$"""{"slug":"{{raceSlug}}","title":"Race Draft","body":"Duplicate check"}""";
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task<(HttpStatusCode Status, string Body)> RaceCreateAsync()
    {
        await gate.Task;
        using var resp = await client.PostAsync("/api/v1/posts", new StringContent(raceJson, Encoding.UTF8, "application/json"));
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    var r1 = RaceCreateAsync();
    var r2 = RaceCreateAsync();
    gate.SetResult();
    var raceResults = await Task.WhenAll(r1, r2);
    if (raceResults.Count(r => r.Status == HttpStatusCode.Created) != 1 ||
        raceResults.Count(r => r.Status == HttpStatusCode.Conflict) != 1)
    {
        throw new InvalidOperationException($"{label}: expected one 201 and one 409 on duplicate slug race, got {raceResults[0].Status} and {raceResults[1].Status}.");
    }

    var conflictBody = raceResults.Single(r => r.Status == HttpStatusCode.Conflict).Body;
    if (!JsonNode.DeepEquals(JsonNode.Parse(conflictBody), JsonNode.Parse("""{"error":"Post slug already exists."}""")))
        throw new InvalidOperationException($"{label}: unexpected 409 body '{conflictBody}'.");

    await using (var conn = new NpgsqlConnection(connectionString))
    {
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM posts WHERE slug = $1;", conn);
        cmd.Parameters.AddWithValue(raceSlug);
        var count = (long)(await cmd.ExecuteScalarAsync() ?? 0L);
        if (count != 1)
            throw new InvalidOperationException($"{label}: expected 1 row for '{raceSlug}', found {count}.");
    }

    // 5. Cancel an in-flight lookup while stalled on a table lock and verify subsequent requests acquire connections
    await CancelBlockedLookupAsync(client, label, connectionString);

    var recoveryTasks = Enumerable.Range(0, 10).Select(async _ =>
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var resp = await client.GetAsync("/api/v1/posts/hello-laranet", cts.Token);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"{label}: post-cancellation lookup returned {(int)resp.StatusCode}.");
    });
    await Task.WhenAll(recoveryTasks);

    var dbDiag = await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db");
    if (dbDiag is not { Enabled: true, CommandsExecuted: > 0 })
        throw new InvalidOperationException($"{label}: DB diagnostics not reporting executed commands: {dbDiag}");
}

static async Task<(long Total, long Errors, double[] LatenciesUs)> ExecuteLoadAsync(
    HttpClient client,
    Scenario scenario,
    int concurrency,
    TimeSpan duration,
    bool recordLatencies,
    string runTag,
    SharedSequence? sharedSeq = null,
    string[]? authorTokens = null,
    ConcurrentBag<(long[] Starts, double[] LatenciesUs)>? timeline = null)
{
    if (timeline is not null && (!recordLatencies || !scenario.IsDatabase))
        throw new ArgumentException("A request timeline needs every latency of a database scenario.");
    using var cts = new CancellationTokenSource(duration);
    long total = 0;
    long errors = 0;
    var samples = new ConcurrentBag<double[]>();
    var bodyBytes = scenario.Body is not null ? Encoding.UTF8.GetBytes(scenario.Body) : null;

    var tasks = new Task[concurrency];
    for (var w = 0; w < concurrency; w++)
    {
        var workerId = w;
        tasks[w] = Task.Run(async () =>
        {
            var localLatencies = recordLatencies ? new List<double>(4096) : null;
            var localStarts = timeline is not null ? new List<long>(4096) : null;
            var localCount = 0L;
            var localErrors = 0L;
            var seq = 0L;
            var sampleStride = 0;

            while (!cts.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    using var req = CreateRequest(scenario, bodyBytes, workerId, ++seq, runTag, sharedSeq, authorTokens);
                    // Stop issuing new work at the deadline, then count in-flight requests
                    // before taking the final allocation snapshot.
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                    if ((int)resp.StatusCode != scenario.ExpectedStatus)
                        localErrors++;
                    else if (scenario.Kind is ScenarioKind.PolicyOwnerEdit or ScenarioKind.PolicyOtherAuthorDenied or ScenarioKind.PolicyAnonymousDenied or ScenarioKind.PolicyMissingPost)
                    {
                        var expectedCorr = req.Headers.GetValues("X-Correlation-Id").First();
                        if (!HasSingleHeaderValue(resp.Headers, "X-Correlation-Id", expectedCorr))
                            localErrors++;
                        else if (scenario.Kind == ScenarioKind.PolicyAnonymousDenied)
                        {
                            if (resp.Headers.Contains("X-Author-Id"))
                                localErrors++;
                        }
                        else
                        {
                            var expectedAuthor = expectedCorr[(expectedCorr.LastIndexOf("-a", StringComparison.Ordinal) + 2)..];
                            if (!HasSingleHeaderValue(resp.Headers, "X-Author-Id", expectedAuthor))
                                localErrors++;
                        }
                    }

                    localCount++;
                    if (localLatencies is not null && (scenario.IsDatabase || (++sampleStride & 3) == 0))
                    {
                        localLatencies.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                        localStarts?.Add(start);
                    }
                }
                catch
                {
                    localErrors++;
                }
            }

            Interlocked.Add(ref total, localCount);
            Interlocked.Add(ref errors, localErrors);
            if (localLatencies is not null && localLatencies.Count > 0)
                samples.Add(localLatencies.ToArray());
            if (localStarts is not null && localStarts.Count > 0)
                timeline!.Add((localStarts.ToArray(), localLatencies!.ToArray()));
        });
    }

    await Task.WhenAll(tasks);

    if (!recordLatencies)
        return (total, errors, []);

    var mergedCount = 0;
    foreach (var arr in samples) mergedCount += arr.Length;
    var merged = new double[mergedCount];
    var offset = 0;
    foreach (var arr in samples)
    {
        Array.Copy(arr, 0, merged, offset, arr.Length);
        offset += arr.Length;
    }

    return (total, errors, merged);
}

static bool HasSingleHeaderValue(HttpResponseHeaders headers, string name, string expected)
{
    if (!headers.TryGetValues(name, out var values))
        return false;

    using var enumerator = values.GetEnumerator();
    return enumerator.MoveNext() &&
        string.Equals(enumerator.Current, expected, StringComparison.Ordinal) &&
        !enumerator.MoveNext();
}

static double Percentile(double[] sorted, double p)
{
    if (sorted.Length == 0) return 0;
    var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
    return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
}

sealed class SharedSequence
{
    private long _value;
    public long Current => Volatile.Read(ref _value);
    public long Next() => Interlocked.Increment(ref _value);
}

static class PolicyTokens
{
    public static readonly string SigningKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    public static readonly string[] ByAuthorId = Build();

    private static string[] Build()
    {
        var authenticator = new AuthorTokenAuthenticator(SigningKey);
        var tokens = new string[PostDatabaseInitializer.CanonicalSeedAuthors.Count + 1];
        foreach (var seedAuthor in PostDatabaseInitializer.CanonicalSeedAuthors)
            tokens[seedAuthor.Id] = authenticator.CreateToken(seedAuthor.Id);
        return tokens;
    }
}

enum ScenarioKind
{
    Health,
    UserRead,
    UserCreate,
    DbPostLookupHit,
    DbPostLookupMiss,
    DbPostCreateDraft,
    InvalidDraft,
    MalformedDraft,
    DataPublishedLookupHit,
    DataPublishedLookupMiss,
    DataPostsPage,
    DataPublishPost,
    PolicyOwnerEdit,
    PolicyOtherAuthorDenied,
    PolicyAnonymousDenied,
    PolicyMissingPost,
    NotifyPublishPost,
    NotifyInspectDelivered,
    WebEditCycle,
    // M10 page GETs (PageWorkloads.IsPage relies on this order).
    PageList10,
    PageList100,
    PageEncoded,
    PageEdit,
    PageEditErrors,
    PageHome,
    PageError,
    // Benchmark backlog (M11): Inertia page responses (InertiaWorkloads.IsInertia relies on this order).
    InertiaFirstVisit,
    InertiaJsonVisit,
    InertiaPartialReload,
    // Keep the issue kinds last: ValidateInMemoryScenarioAsync skips kinds from IssueList on.
    IssueList,
    IssueShow,
    IssueCreateInvalid,
    IssueUpdateDenied,
    IssueUpdateOwner,
    IssueCreate
}

sealed record EngineSpec(string Label, string ShortLabel, string DllPath, int Port, string? DataMode = null, string[]? ExtraArgs = null, Dictionary<string, string>? Env = null);
sealed record UserPayload(int Id, string Name, string Email, string Role);
sealed record Scenario(
    string Name,
    ScenarioKind Kind,
    HttpMethod Method,
    string Path,
    string? Body,
    int ExpectedStatus,
    int? CommandsPerRequest,
    bool EnforceExactCommandCount = true)
{
    // Null skips DB instrumentation. A rejected form must actively prove it executed zero commands.
    public bool IsDatabase => CommandsPerRequest.HasValue;
}
sealed record GcSnapshot(long TotalAllocatedBytes, int Gen0, int Gen1, int Gen2, long HeapBytes, int ThreadCount, long PendingWorkItems, long? PauseTicks, int? ProcessId = null, bool IsServerGC = false);
sealed record RunResult(
    string ScenarioName,
    double RequestsPerSec,
    double MeanLatencyMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double BytesPerRequest,
    double AllocRateMbPerSec,
    int Gen0,
    int Gen1,
    int Gen2,
    int ThreadCount,
    long Errors,
    double CommandsPerRequest,
    double MeanCommandMs,
    double MeanPoolWaitMs,
    long PoolWaits,
    long ConnectionTimeouts,
    long Requests,
    double? GcPauseMs,
    TailCorrelation? Tail = null);

sealed record RunnerOptions(
    string LaraNetDll,
    string MinimalDll,
    bool ValidateOnly,
    bool ReverseOrder,
    int Concurrency,
    int WarmupSeconds,
    int DurationSeconds,
    string? ConnectionString,
    int DbMaxPoolSize,
    string Suite,
    int Rotation,
    int? MaxNotifyBacklog,
    bool OnlyPublish = false,
    string? TraceDir = null,
    bool BaselineBuild = false,
    string? HtmlDir = null)
{
    public static RunnerOptions Parse(string[] args)
    {
        var positional = new List<string>();
        var validateOnly = false;
        var reverseOrder = false;
        int? rotation = null;
        int? maxNotifyBacklog = null;
        string? connectionString = null;
        var dbMaxPoolSize = PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
        string? suite = null;
        var onlyPublish = false;
        string? traceDir = null;
        string? baselineBuild = null;
        string? htmlDir = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--validate-only":
                    validateOnly = true;
                    break;
                case "--reverse-order":
                    reverseOrder = true;
                    break;
                case "--max-notify-backlog":
                    if (++i >= args.Length || !int.TryParse(args[i], out var limit) || limit < 0)
                        throw new ArgumentException("--max-notify-backlog requires a nonnegative event count.");
                    maxNotifyBacklog = limit;
                    break;
                case "--rotation":
                    if (++i >= args.Length || !int.TryParse(args[i], out var shift) || shift is < 0 or > 2)
                        throw new ArgumentException("--rotation must be 0, 1 or 2.");
                    rotation = shift;
                    break;
                case "--connection-string" when i + 1 < args.Length:
                    connectionString = args[++i];
                    break;
                case "--db-max-pool-size" when i + 1 < args.Length && int.TryParse(args[i + 1], out var pool):
                    dbMaxPoolSize = pool;
                    i++;
                    break;
                case "--only-publish":
                    onlyPublish = true;
                    break;
                case "--trace-dir" when i + 1 < args.Length:
                    traceDir = Path.GetFullPath(args[++i]);
                    break;
                case "--baseline-build" when i + 1 < args.Length:
                    baselineBuild = args[++i];
                    break;
                case "--html-dir" when i + 1 < args.Length:
                    htmlDir = Path.GetFullPath(args[++i]);
                    break;
                case "--suite" when i + 1 < args.Length:
                    suite = args[++i].ToLowerInvariant();
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        suite ??= string.IsNullOrWhiteSpace(connectionString) ? "inmemory" : "db";
        if (suite is not ("inmemory" or "db" or "validation" or "data" or "comparison" or "policy" or "notify" or "issues" or "web" or "pages" or "cache" or "inertia" or "all"))
            throw new ArgumentException($"Unsupported --suite '{suite}'. Use: inmemory, db, validation, data, comparison, policy, notify, issues, web, pages, cache, inertia, all.");
        if (baselineBuild is not null && suite is not ("inmemory" or "db" or "data" or "policy" or "pages"))
            throw new ArgumentException("--baseline-build compares two Publishing.App builds on --suite inmemory, db, data, policy or pages.");
        if (suite is "cache" or "inertia" && connectionString is null)
            throw new ArgumentException("--suite cache and --suite inertia need a database.");
        if (suite == "web" && connectionString is null)
            throw new ArgumentException("--suite web needs a database: the draft pages and the PostgreSQL session store use it.");
        if (suite == "pages" && connectionString is null)
            throw new ArgumentException("--suite pages needs a database: the post list and draft pages use it.");
        if (htmlDir is not null && suite != "pages")
            throw new ArgumentException("--html-dir saves the pages of --suite pages.");
        if (suite == "issues" && connectionString is not null)
            throw new ArgumentException("--suite issues uses the in-memory issue store and takes no connection string.");
        if (maxNotifyBacklog.HasValue && (suite != "notify" || validateOnly))
            throw new ArgumentException("--max-notify-backlog requires a measured --suite notify run.");
        if (suite != "comparison" && rotation is not null)
            throw new ArgumentException("--rotation requires --suite comparison.");
        if ((onlyPublish || traceDir is not null) && (suite != "comparison" || connectionString is null || validateOnly))
            throw new ArgumentException("--only-publish and --trace-dir require a measured --suite comparison run with a database.");

        var laraNetDll = positional.Count > 0 ? positional[0] : throw new ArgumentException("Pass path to Publishing.App.dll as arg 0");
        string minimalDll;
        int numericStart;

        if (baselineBuild is not null || suite is "web" or "cache" or "inertia")
        {
            // Arg 0 is the current Publishing.App build; --baseline-build names the other one.
            minimalDll = baselineBuild ?? laraNetDll;
            numericStart = 1;
        }
        else if (suite == "data")
        {
            if (positional.Count > 1 && !int.TryParse(positional[1], out _))
            {
                minimalDll = positional[1];
                numericStart = 2;
            }
            else
            {
                minimalDll = laraNetDll;
                numericStart = 1;
            }
        }
        else
        {
            minimalDll = positional.Count > 1 ? positional[1] : throw new ArgumentException("Pass path to MinimalApi.Baseline.dll as arg 1");
            numericStart = 2;
        }

        var concurrency = positional.Count > numericStart && int.TryParse(positional[numericStart], out var c) ? c : 64;
        var warmupSeconds = positional.Count > numericStart + 1 && int.TryParse(positional[numericStart + 1], out var w) ? w : 3;
        var durationSeconds = positional.Count > numericStart + 2 && int.TryParse(positional[numericStart + 2], out var d) ? d : 8;

        return new RunnerOptions(
            laraNetDll,
            minimalDll,
            validateOnly,
            reverseOrder,
            concurrency,
            warmupSeconds,
            durationSeconds,
            connectionString,
            dbMaxPoolSize,
            suite,
            rotation ?? 0,
            maxNotifyBacklog,
            onlyPublish,
            traceDir,
            baselineBuild is not null,
            htmlDir);
    }
}
