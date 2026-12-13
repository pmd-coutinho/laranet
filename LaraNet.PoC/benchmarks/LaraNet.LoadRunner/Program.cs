using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using PoC.Data;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

var options = RunnerOptions.Parse(args);

Console.WriteLine("=== LaraNet PoC Sustained Load Benchmark ===");
Console.WriteLine(
    $"Suite: {options.Suite} | Order: {(options.ReverseOrder ? "Minimal API -> LaraNet" : "LaraNet -> Minimal API")}" +
    (options.ConnectionString is not null ? $" | DB Pool: {options.DbMaxPoolSize}" : ""));
if (!options.ValidateOnly)
    Console.WriteLine($"Concurrency: {options.Concurrency} | Warmup: {options.WarmupSeconds}s | Duration: {options.DurationSeconds}s per scenario");
Console.WriteLine();

var scenarios = BuildScenarios(options);

var engines = options.ReverseOrder
    ? new[]
    {
        new EngineSpec("Minimal API Baseline", options.MinimalDll, 18081, IsLaraNet: false),
        new EngineSpec("LaraNet PoC", options.LaraNetDll, 18080, IsLaraNet: true)
    }
    : new[]
    {
        new EngineSpec("LaraNet PoC", options.LaraNetDll, 18080, IsLaraNet: true),
        new EngineSpec("Minimal API Baseline", options.MinimalDll, 18081, IsLaraNet: false)
    };

List<RunResult>? laraResults = null;
List<RunResult>? minimalResults = null;

foreach (var engine in engines)
{
    var results = await RunSuiteForServerAsync(engine, scenarios, options);
    if (engine.IsLaraNet)
        laraResults = results;
    else
        minimalResults = results;
}

if (options.ValidateOnly)
{
    Console.WriteLine("All validation checks passed on both hosts.");
    return;
}

Console.WriteLine();
Console.WriteLine("=== SIDE-BY-SIDE COMPARISON ===");
Console.WriteLine();
Console.WriteLine("| Scenario | Engine | Req/sec | Lara/Ref | P50 (ms) | P95 (ms) | P99 (ms) | P99 Ratio | Alloc/Req (B) | Alloc Delta | GC (G0/G1/G2) | Errors |");
Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|---:|");

for (var i = 0; i < scenarios.Length; i++)
{
    var l = laraResults![i];
    var m = minimalResults![i];
    var throughputRatio = l.RequestsPerSec / m.RequestsPerSec * 100.0;
    var p99Ratio = m.P99Ms > 0 ? l.P99Ms / m.P99Ms : 1.0;
    var allocDelta = l.BytesPerRequest - m.BytesPerRequest;
    var allocDeltaPct = m.BytesPerRequest > 0 ? allocDelta / m.BytesPerRequest * 100.0 : 0.0;

    Console.WriteLine($"| {scenarios[i].Name} | Minimal API | {m.RequestsPerSec:N0} | baseline | {m.P50Ms:F2} | {m.P95Ms:F2} | {m.P99Ms:F2} | baseline | {m.BytesPerRequest:N0} | baseline | {m.Gen0}/{m.Gen1}/{m.Gen2} | {m.Errors} |");
    Console.WriteLine($"| {scenarios[i].Name} | **LaraNet PoC** | **{l.RequestsPerSec:N0}** | **{throughputRatio:F1}%** | {l.P50Ms:F2} | {l.P95Ms:F2} | {l.P99Ms:F2} | {p99Ratio:F3}x | {l.BytesPerRequest:N0} | {allocDelta:+0;-0;0} B ({allocDeltaPct:+0.0;-0.0;0.0}%) | {l.Gen0}/{l.Gen1}/{l.Gen2} | {l.Errors} |");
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
        foreach (var (name, r) in new[] { ("Minimal API", minimalResults![i]), ("**LaraNet PoC**", laraResults![i]) })
        {
            var otherMs = r.MeanLatencyMs - r.MeanCommandMs - r.MeanPoolWaitMs;
            Console.WriteLine($"| {scenarios[i].Name} | {name} | {r.CommandsPerRequest:F2} | {r.MeanLatencyMs:F3} | {r.MeanCommandMs:F3} | {r.MeanPoolWaitMs:F3} | {otherMs:F3} | {r.PoolWaits:N0} | {r.ConnectionTimeouts} |");
        }
    }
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

    return list.ToArray();
}

static async Task<List<RunResult>> RunSuiteForServerAsync(
    EngineSpec engine,
    Scenario[] scenarios,
    RunnerOptions options)
{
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
    psi.ArgumentList.Add(engine.DllPath);
    psi.ArgumentList.Add("--port");
    psi.ArgumentList.Add(engine.Port.ToString());
    if (!string.IsNullOrWhiteSpace(options.ConnectionString))
    {
        psi.Environment["LARANET_CONNECTION_STRING"] = options.ConnectionString;
        psi.ArgumentList.Add("--db-max-pool-size");
        psi.ArgumentList.Add(options.DbMaxPoolSize.ToString());
    }

    using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {engine.DllPath}");

    var baseUrl = $"http://127.0.0.1:{engine.Port}";
    using var handler = new SocketsHttpHandler
    {
        MaxConnectionsPerServer = Math.Max(options.Concurrency * 2, 64),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };
    using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };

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

        // Validate in-memory control endpoints if present
        foreach (var scenario in scenarios.Where(static s => !s.IsDatabase))
            await ValidateInMemoryScenarioAsync(client, scenario);

        // Validate DB endpoints, concurrent conflict, fresh-scope readback, and in-flight cancellation recovery
        if (hasDb)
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
            if (!options.ValidateOnly)
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);
        }

        Console.WriteLine($"  {engine.Label} passed all response checks.");
        if (options.ValidateOnly) return results;

        var runTag = Guid.NewGuid().ToString("N")[..8];
        foreach (var scenario in scenarios)
        {
            if (scenario.Kind == ScenarioKind.DbPostCreateDraft)
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);

            Console.Write($"  Running {scenario.Name} (warmup {options.WarmupSeconds}s + load {options.DurationSeconds}s)...");
            // Warmup
            await ExecuteLoadAsync(client, scenario, options.Concurrency, TimeSpan.FromSeconds(options.WarmupSeconds), recordLatencies: false, runTag: $"{runTag}w");

            // Reset table right before measurement for DB writes so both hosts start from identical seeded state
            if (scenario.Kind == ScenarioKind.DbPostCreateDraft)
                await PostDatabaseInitializer.ResetAndSeedAsync(options.ConnectionString!);

            var gcBefore = await client.GetFromJsonAsync<GcSnapshot>("/_diagnostics/gc")
                ?? throw new InvalidOperationException("Failed to read GC snapshot before");
            var dbBefore = scenario.IsDatabase
                ? await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
                    ?? throw new InvalidOperationException("Failed to read DB snapshot before")
                : null;

            var sw = Stopwatch.StartNew();
            var (count, errors, latenciesUs) = await ExecuteLoadAsync(client, scenario, options.Concurrency, TimeSpan.FromSeconds(options.DurationSeconds), recordLatencies: true, runTag: $"{runTag}m");
            sw.Stop();

            var gcAfter = await client.GetFromJsonAsync<GcSnapshot>("/_diagnostics/gc")
                ?? throw new InvalidOperationException("Failed to read GC snapshot after");
            var dbAfter = scenario.IsDatabase
                ? await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db")
                    ?? throw new InvalidOperationException("Failed to read DB snapshot after")
                : null;

            if (count == 0 || errors != 0)
                throw new InvalidOperationException($"{engine.Label} {scenario.Name}: {count} responses, {errors} errors. Comparison invalid.");

            var elapsedSec = sw.Elapsed.TotalSeconds;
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

            if (dbAfter is not null &&
                (dbCmds != count * scenario.CommandsPerRequest || dbTimeouts != 0 || dbAfter.PendingRequests != 0))
                throw new InvalidOperationException(
                    $"{engine.Label} {scenario.Name}: {count} responses, {dbCmds} commands " +
                    $"(expected {scenario.CommandsPerRequest} per request), {dbTimeouts} timeouts, " +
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
                ConnectionTimeouts: dbTimeouts);

            results.Add(result);
            var dbNote = scenario.IsDatabase
                ? $" | cmd={result.MeanCommandMs:F2}ms ({result.CommandsPerRequest:F2} cmd/req) | wait={result.MeanPoolWaitMs:F2}ms"
                : string.Empty;
            var pauses = gcAfter.PauseTicks is long end && gcBefore.PauseTicks is long start
                ? $" | GC pause={TimeSpan.FromTicks(end - start).TotalMilliseconds:F2}ms"
                : string.Empty;
            Console.WriteLine($" {rps:N0} req/s | P99={p99:F2}ms | {bytesPerReq:N0} B/req | GC={result.Gen0}/{result.Gen1}/{result.Gen2}{pauses} | err={errors}{dbNote}");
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

static HttpRequestMessage CreateRequest(Scenario scenario, byte[]? staticBody, int workerId, long seq, string runTag)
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
    string runTag)
{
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
            var localCount = 0L;
            var localErrors = 0L;
            var seq = 0L;
            var sampleStride = 0;

            while (!cts.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    using var req = CreateRequest(scenario, bodyBytes, workerId, ++seq, runTag);
                    // Stop issuing new work at the deadline, then count in-flight requests
                    // before taking the final allocation snapshot.
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                    if ((int)resp.StatusCode != scenario.ExpectedStatus)
                        localErrors++;

                    localCount++;
                    if (localLatencies is not null && (scenario.IsDatabase || (++sampleStride & 3) == 0))
                    {
                        localLatencies.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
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

static double Percentile(double[] sorted, double p)
{
    if (sorted.Length == 0) return 0;
    var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
    return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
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
    MalformedDraft
}

sealed record EngineSpec(string Label, string DllPath, int Port, bool IsLaraNet);
sealed record UserPayload(int Id, string Name, string Email, string Role);
sealed record Scenario(string Name, ScenarioKind Kind, HttpMethod Method, string Path, string? Body, int ExpectedStatus, int? CommandsPerRequest)
{
    // Null skips DB instrumentation. A rejected form must actively prove it executed zero commands.
    public bool IsDatabase => CommandsPerRequest.HasValue;
}
sealed record GcSnapshot(long TotalAllocatedBytes, int Gen0, int Gen1, int Gen2, long HeapBytes, int ThreadCount, long PendingWorkItems, long? PauseTicks);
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
    long ConnectionTimeouts);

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
    string Suite)
{
    public static RunnerOptions Parse(string[] args)
    {
        var positional = new List<string>();
        var validateOnly = false;
        var reverseOrder = false;
        string? connectionString = null;
        var dbMaxPoolSize = PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
        string? suite = null;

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
                case "--connection-string" when i + 1 < args.Length:
                    connectionString = args[++i];
                    break;
                case "--db-max-pool-size" when i + 1 < args.Length && int.TryParse(args[i + 1], out var pool):
                    dbMaxPoolSize = pool;
                    i++;
                    break;
                case "--suite" when i + 1 < args.Length:
                    suite = args[++i].ToLowerInvariant();
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        var laraNetDll = positional.Count > 0 ? positional[0] : throw new ArgumentException("Pass path to PoC.App.dll as arg 0");
        var minimalDll = positional.Count > 1 ? positional[1] : throw new ArgumentException("Pass path to MinimalApi.Baseline.dll as arg 1");
        var concurrency = positional.Count > 2 && int.TryParse(positional[2], out var c) ? c : 64;
        var warmupSeconds = positional.Count > 3 && int.TryParse(positional[3], out var w) ? w : 3;
        var durationSeconds = positional.Count > 4 && int.TryParse(positional[4], out var d) ? d : 8;

        suite ??= string.IsNullOrWhiteSpace(connectionString) ? "inmemory" : "db";
        if (suite is not ("inmemory" or "db" or "validation" or "all"))
            throw new ArgumentException($"Unsupported --suite '{suite}'. Use: inmemory, db, validation, all.");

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
            suite);
    }
}
