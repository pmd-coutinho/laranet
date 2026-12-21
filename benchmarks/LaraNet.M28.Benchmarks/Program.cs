using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Logging;
using LaraNet.Core.Routing;
using LaraNet.Data.Diagnostics;
using LaraNet.Data.Events;
using LaraNet.Pulse;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Redis;
using LaraNet.Pulse.Storage;
using LaraNet.Telescope;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.App.App.Providers;
using Publishing.App.Routes;
using Publishing.Data;
using StackExchange.Redis;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: server --mode <mode> --port <port> --pg <appPg> [--obs-pg <obsPg>] [--obs-sqlite <path>] [--redis <redis>]");
    Console.Error.WriteLine("       load --url <baseUrl> --label <label> --concurrency <c> --warmup <sec> --duration <sec> [--health-profile]");
    Console.Error.WriteLine("       probe (in-process kernel and event dispatch, no storage)");
    Console.Error.WriteLine("       seed --pg <appPg>");
    return 1;
}

switch (args[0])
{
    case "probe":
        DispatchProbe.Run();
        return 0;
    case "seed":
        return await SeedAsync(args[1..]);
    case "server":
        return await RunServerAsync(args[1..]);
    case "load":
        return await RunLoadAsync(args[1..]);
    default:
        Console.Error.WriteLine($"Unknown command: {args[0]}");
        return 1;
}

static string? GetArg(string[] a, string name, string? def = null)
{
    for (var i = 0; i < a.Length - 1; i++)
        if (a[i] == name)
            return a[i + 1];
    return def;
}

static async Task<int> SeedAsync(string[] a)
{
    var pg = GetArg(a, "--pg") ?? throw new ArgumentException("--pg required");
    await PostDatabaseInitializer.MigrateAndSeedAsync(pg);
    Console.WriteLine("Seeded Publishing database.");
    return 0;
}

static async Task<int> RunServerAsync(string[] a)
{
    var mode = GetArg(a, "--mode") ?? throw new ArgumentException("--mode required");
    var port = int.Parse(GetArg(a, "--port", "18180")!, CultureInfo.InvariantCulture);
    var appPg = GetArg(a, "--pg") ?? throw new ArgumentException("--pg required");
    var obsPg = GetArg(a, "--obs-pg", appPg)!;
    var obsSqlite = GetArg(a, "--obs-sqlite");
    var redisConn = GetArg(a, "--redis", "127.0.0.1:6379,defaultDatabase=11")!;
    const string redisStreamKey = "m28:bench:pulse:ingest";

    var isProductionDisabled = mode is "telescope-disabled" or "pulse-disabled";
    var envName = isProductionDisabled ? "production" : "local";
    Environment.SetEnvironmentVariable("APP_ENV", envName);
    if (isProductionDisabled && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_KEY")))
        Environment.SetEnvironmentVariable("APP_KEY", "base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    var useObservabilityInterceptors = mode is
        "telescope-default-pg" or "telescope-all-pg" or "telescope-default-sqlite" or "telescope-all-sqlite" or
        "pulse-default-pg" or "pulse-all-pg" or "pulse-redis-default" or "pulse-redis-all";

    var sharedEvents = new EventDispatcher();
    // Diagnostic control: enable kernel timing and dispatch without a telemetry backend.
    if (mode == "listener-only")
        sharedEvents.Listen<RequestHandled>(static _ => { });
    IConnectionMultiplexer? redisMux = null;
    if (mode is "pulse-redis-default" or "pulse-redis-all")
        redisMux = await ConnectionMultiplexer.ConnectAsync(redisConn);

    var shutdownCts = new CancellationTokenSource();

    var builder = Application.Configure()
        .WithServices(services =>
        {
            services.AddSingleton(new ApplicationEnvironment(envName));
            if (mode != "off")
            {
                services.AddSingleton(sharedEvents);
                services.AddSingleton<IEventDispatcher>(sharedEvents);
            }
        })
        .WithProviders(providers =>
        {
            providers.Add(new AppServiceProvider(
                appPg,
                maxPoolSize: 32,
                configureDbContext: useObservabilityInterceptors
                    ? opts => opts.AddInterceptors(
                        new QueryEventsInterceptor(sharedEvents, "pgsql"),
                        new ModelHydrationInterceptor(sharedEvents))
                    : null));
        })
        .WithServices(services =>
        {
            if (mode.StartsWith("telescope-", StringComparison.Ordinal))
            {
                services.AddTelescope(opts =>
                {
                    if (!isProductionDisabled)
                        opts.Enabled = true;

                    opts.IgnorePaths.Add("_bench*");
                    opts.IgnorePaths.Add("_diagnostics*");

                    if (mode is "telescope-default-sqlite" or "telescope-all-sqlite")
                    {
                        var sqliteConn = $"Data Source={obsSqlite};Cache=Shared;Pooling=True";
                        opts.ConnectionFactory = _ =>
                        {
                            var conn = new SqliteConnection(sqliteConn);
                            conn.Open();
                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
                            cmd.ExecuteNonQuery();
                            return conn;
                        };
                    }
                    else
                    {
                        opts.ConnectionFactory = _ => new NpgsqlConnection(obsPg);
                    }

                    if (mode is "telescope-all-pg" or "telescope-all-sqlite")
                    {
                        opts.IgnoreFrameworkEvents = false;
                        opts.Watchers.Log.Level = LogSeverity.Debug;
                        opts.Watchers.Query.SlowMs = 0;
                        opts.Watchers.Model.Hydrations = true;
                        opts.Watchers.Dump.Always = true;
                    }
                });
            }
            else if (mode.StartsWith("pulse-", StringComparison.Ordinal))
            {
                services.AddPulse(opts =>
                {
                    if (!isProductionDisabled)
                        opts.Enabled = true;

                    opts.Recorders.SlowRequests.Ignore.Add("^/_bench($|/)");
                    opts.Recorders.SlowRequests.Ignore.Add("^/_diagnostics($|/)");
                    opts.Recorders.UserRequests.Ignore.Add("^/_bench($|/)");
                    opts.Recorders.UserRequests.Ignore.Add("^/_diagnostics($|/)");
                    opts.ConnectionFactory = _ => new NpgsqlConnection(obsPg);

                    if (mode is "pulse-all-pg" or "pulse-redis-all")
                    {
                        opts.Recorders.SlowRequests.SampleRate = 1.0;
                        opts.Recorders.SlowRequests.ThresholdMs = 0;
                        opts.Recorders.SlowQueries.SampleRate = 1.0;
                        opts.Recorders.SlowQueries.ThresholdMs = 0;
                        opts.Recorders.SlowJobs.SampleRate = 1.0;
                        opts.Recorders.SlowJobs.ThresholdMs = 0;
                        opts.Recorders.SlowOutgoingRequests.SampleRate = 1.0;
                        opts.Recorders.SlowOutgoingRequests.ThresholdMs = 0;
                        opts.Recorders.Exceptions.SampleRate = 1.0;
                        opts.Recorders.Queues.SampleRate = 1.0;
                        opts.Recorders.CacheInteractions.SampleRate = 1.0;
                        opts.Recorders.UserRequests.SampleRate = 1.0;
                        opts.Recorders.UserJobs.SampleRate = 1.0;
                    }
                });

                if (mode is "pulse-redis-default" or "pulse-redis-all")
                    services.AddPulseRedisIngest(redisMux!, streamKey: redisStreamKey, chunkSize: 1000, maxStreamLength: 200_000);
            }
        })
        .WithRoutes(routes =>
        {
            routes.Map(r =>
            {
                ApiRoutes.Define(r, useDataHelpers: false, includeDiagnostics: true);
                r.Get("/_bench/gc", static (_, _) =>
                {
                    var alloc = GC.GetTotalAllocatedBytes(precise: true);
                    return ValueTask.FromResult(Response.Text($"{alloc}|{GC.CollectionCount(0)}|{GC.CollectionCount(1)}|{GC.CollectionCount(2)}|{GC.GetTotalPauseDuration().Ticks}"));
                });

                r.Get("/_bench/telemetry", async (sp, req) =>
                {
                    var flush = req.Query("flush") == "1";
                    long dropped = 0, errors = 0, persisted = 0, streamLen = 0;

                    if (sp.GetService<TelescopeBuffer>() is { } tbuf)
                    {
                        if (flush) await tbuf.FlushAsync(req.Aborted);
                        dropped = tbuf.DroppedEntries;
                        errors = tbuf.StorageErrors;
                        var tOpts = sp.GetRequiredService<TelescopeOptions>();
                        if (tOpts.ConnectionFactory is { } cf)
                        {
                            await using var conn = cf(sp);
                            if (conn.State != System.Data.ConnectionState.Open)
                                await conn.OpenAsync(req.Aborted);
                            await using var cmd = conn.CreateCommand();
                            cmd.CommandText = "SELECT COUNT(*) FROM telescope_entries";
                            persisted = Convert.ToInt64(await cmd.ExecuteScalarAsync(req.Aborted), CultureInfo.InvariantCulture);
                        }
                    }
                    else if (sp.GetService<PulseBuffer>() is { } pbuf)
                    {
                        if (flush) await pbuf.FlushAsync(req.Aborted);
                        dropped = pbuf.DroppedItems;
                        errors = pbuf.IngestErrors;
                        var pOpts = sp.GetRequiredService<PulseOptions>();
                        if (pOpts.ConnectionFactory is { } cf)
                        {
                            await using var conn = cf(sp);
                            if (conn.State != System.Data.ConnectionState.Open)
                                await conn.OpenAsync(req.Aborted);
                            await using var cmd = conn.CreateCommand();
                            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM pulse_entries) + (SELECT COUNT(*) FROM pulse_aggregates)";
                            persisted = Convert.ToInt64(await cmd.ExecuteScalarAsync(req.Aborted), CultureInfo.InvariantCulture);
                        }
                        if (redisMux is not null)
                        {
                            var db = redisMux.GetDatabase();
                            streamLen = await db.StreamLengthAsync(redisStreamKey);
                        }
                    }

                    var json = JsonSerializer.Serialize(new { dropped, errors, persisted, streamLen });
                    return Response.Text(json).WithHeader("Content-Type", "application/json");
                });

                r.Post("/_bench/reset-telemetry", async (sp, req) =>
                {
                    if (sp.GetService<TelescopeBuffer>() is { } tbuf)
                    {
                        await tbuf.FlushAsync(req.Aborted);
                        if (sp.GetService<IEntriesRepository>() is { } repo)
                            await repo.ClearAsync(req.Aborted);
                    }
                    else if (sp.GetService<PulseBuffer>() is { } pbuf)
                    {
                        await pbuf.FlushAsync(req.Aborted);
                        if (sp.GetService<IPulseStorage>() is { } storage)
                            await storage.PurgeAsync(ct: req.Aborted);
                        if (redisMux is not null)
                            await redisMux.GetDatabase().KeyDeleteAsync(redisStreamKey);
                    }
                    return Response.Text("ok");
                });

                r.Post("/_bench/digest-redis", async (sp, req) =>
                {
                    var ingest = sp.GetRequiredService<IPulseIngest>();
                    var storage = sp.GetRequiredService<IPulseStorage>();
                    var sw = Stopwatch.StartNew();
                    long total = 0;
                    while (true)
                    {
                        var n = await ingest.DigestAsync(storage, req.Aborted);
                        total += n;
                        if (n == 0) break;
                    }
                    sw.Stop();
                    var rate = sw.Elapsed.TotalSeconds > 0 ? total / sw.Elapsed.TotalSeconds : 0;
                    var json = JsonSerializer.Serialize(new { digested = total, elapsedMs = sw.Elapsed.TotalMilliseconds, ratePerSec = rate });
                    return Response.Text(json).WithHeader("Content-Type", "application/json");
                });

                r.Post("/_bench/shutdown", (_, _) =>
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(50);
                        shutdownCts.Cancel();
                    });
                    return ValueTask.FromResult(Response.Text("bye"));
                });
            });
        });

    await using var app = builder.Build();

    if (app.Services.GetService<IEntriesRepository>() is { } tRepo)
        await tRepo.EnsureSchemaAsync();
    if (app.Services.GetService<IPulseStorage>() is { } pStorage)
        await pStorage.EnsureSchemaAsync();

    var resolvedEnabled = app.Services.GetService<Telescope>()?.IsEnabled
        ?? app.Services.GetService<LaraNet.Pulse.Pulse>()?.IsEnabled
        ?? false;

    Console.WriteLine($"M28_READY mode={mode} port={port} env={envName} enabled={resolvedEnabled} gcServer={System.Runtime.GCSettings.IsServerGC}");
    await Console.Out.FlushAsync();

    try
    {
        await app.RunAsync(port, new ServerOptions { BindAddress = IPAddress.Loopback }, shutdownCts.Token);
    }
    catch (OperationCanceledException)
    {
    }
    finally
    {
        if (redisMux is not null)
            await redisMux.DisposeAsync();
    }

    return 0;
}

static async Task<int> RunLoadAsync(string[] a)
{
    var url = GetArg(a, "--url") ?? throw new ArgumentException("--url required");
    var label = GetArg(a, "--label", "host")!;
    var concurrency = int.Parse(GetArg(a, "--concurrency", "16")!, CultureInfo.InvariantCulture);
    var warmupSec = int.Parse(GetArg(a, "--warmup", "3")!, CultureInfo.InvariantCulture);
    var durationSec = int.Parse(GetArg(a, "--duration", "8")!, CultureInfo.InvariantCulture);

    using var handler = new SocketsHttpHandler
    {
        MaxConnectionsPerServer = Math.Max(64, concurrency * 2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    };
    using var client = new HttpClient(handler) { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };

    var userPayload = """{"name":"Bench User","email":"bench@example.com","role":"editor"}""";

    (string Name, Func<HttpRequestMessage> MakeRequest, int ExpectedStatus)[] scenarios =
    [
        ("GET /health", () => new HttpRequestMessage(HttpMethod.Get, "/health"), 200),
        ("GET /api/v1/users/42", () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/users/42"), 200),
        ("POST /api/v1/users", () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/users")
            {
                Content = new StringContent(userPayload, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Api-Key", "bench-key");
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", "bench-corr");
            return req;
        }, 201),
        ("GET /api/v1/posts", () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/posts?page=1&pageSize=20"), 200),
    ];

    // Pre-warm Kestrel, ThreadPool, and tiered JIT across all 4 routes before scenario 1 begins.
    foreach (var sc in scenarios)
        await RunWindowAsync(client, sc.MakeRequest, sc.ExpectedStatus, concurrency, TimeSpan.FromMilliseconds(500), collectLatencies: false);

    // Compare the first measured route with an immediate repeat on the same server and client.
    var healthProfile = a.Contains("--health-profile");
    if (healthProfile)
        scenarios = [scenarios[0], ("GET /health repeat", scenarios[0].MakeRequest, scenarios[0].ExpectedStatus)];

    foreach (var sc in scenarios)
    {
        using (var probe = await client.SendAsync(sc.MakeRequest()))
        {
            if ((int)probe.StatusCode != sc.ExpectedStatus)
                throw new InvalidOperationException($"{label} {sc.Name} returned {(int)probe.StatusCode}, expected {sc.ExpectedStatus}");
        }

        using (var _ = await client.PostAsync("/_bench/reset-telemetry", null)) { }
        await RunWindowAsync(client, sc.MakeRequest, sc.ExpectedStatus, concurrency, TimeSpan.FromSeconds(warmupSec), collectLatencies: false);

        using (var _ = await client.PostAsync("/_bench/reset-telemetry", null)) { }
        var telBefore = await ReadTelemetryAsync(client, flush: false);
        var gcBefore = await ReadGcAsync(client);

        var (reqs, errors, elapsedSec, latenciesMs) = await RunWindowAsync(client, sc.MakeRequest, sc.ExpectedStatus, concurrency, TimeSpan.FromSeconds(durationSec), collectLatencies: true);

        var gcAfter = await ReadGcAsync(client);
        var telLive = await ReadTelemetryAsync(client, flush: false);
        var telFlushed = await ReadTelemetryAsync(client, flush: true);

        Array.Sort(latenciesMs);
        double Pct(double p) => latenciesMs.Length == 0 ? 0 : latenciesMs[Math.Min(latenciesMs.Length - 1, (int)(latenciesMs.Length * p))];
        var rps = reqs / elapsedSec;
        var bytesPerReq = reqs > 0 ? (double)(gcAfter.Alloc - gcBefore.Alloc) / reqs : 0;
        var drops = telLive.Dropped - telBefore.Dropped;
        var storageErrs = telFlushed.Errors - telBefore.Errors;

        Console.WriteLine(
            $"RESULT|{label}|{sc.Name}|{rps:F1}|{Pct(0.50):F3}|{Pct(0.95):F3}|{Pct(0.99):F3}|{bytesPerReq:F1}|" +
            $"{gcAfter.G0 - gcBefore.G0}/{gcAfter.G1 - gcBefore.G1}/{gcAfter.G2 - gcBefore.G2}|{errors}|" +
            $"drops={drops}|errs={storageErrs}|liveRows={telLive.Persisted}|flushedRows={telFlushed.Persisted}|streamLen={telFlushed.StreamLen}");
        if (healthProfile)
            Console.WriteLine($"PAUSE|{label}|{sc.Name}|ms={TimeSpan.FromTicks(gcAfter.PauseTicks - gcBefore.PauseTicks).TotalMilliseconds:F3}");
    }

    return 0;
}

static async Task<(long Reqs, long Errors, double ElapsedSec, double[] LatenciesMs)> RunWindowAsync(
    HttpClient client,
    Func<HttpRequestMessage> makeRequest,
    int expectedStatus,
    int concurrency,
    TimeSpan duration,
    bool collectLatencies)
{
    using var cts = new CancellationTokenSource(duration);
    var perWorker = new List<double>[concurrency];
    var counts = new long[concurrency];
    var errs = new long[concurrency];
    var sw = Stopwatch.StartNew();

    var tasks = new Task[concurrency];
    for (var w = 0; w < concurrency; w++)
    {
        var idx = w;
        var list = collectLatencies ? new List<double>(8192) : null;
        perWorker[idx] = list!;
        tasks[idx] = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var t0 = Stopwatch.GetTimestamp();
                try
                {
                    using var req = makeRequest();
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                    _ = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                    if ((int)resp.StatusCode == expectedStatus)
                    {
                        counts[idx]++;
                        if (list is not null)
                            list.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
                    else
                    {
                        errs[idx]++;
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    if (!cts.IsCancellationRequested)
                        errs[idx]++;
                }
            }
        });
    }

    await Task.WhenAll(tasks);
    sw.Stop();

    long totalReqs = 0, totalErrs = 0;
    for (var i = 0; i < concurrency; i++) { totalReqs += counts[i]; totalErrs += errs[i]; }

    double[] allLat = [];
    if (collectLatencies)
    {
        var total = 0;
        for (var i = 0; i < concurrency; i++) total += perWorker[i].Count;
        allLat = new double[total];
        var pos = 0;
        for (var i = 0; i < concurrency; i++)
        {
            perWorker[i].CopyTo(allLat, pos);
            pos += perWorker[i].Count;
        }
    }

    return (totalReqs, totalErrs, sw.Elapsed.TotalSeconds, allLat);
}

static async Task<(long Alloc, int G0, int G1, int G2, long PauseTicks)> ReadGcAsync(HttpClient client)
{
    var txt = (await client.GetStringAsync("/_bench/gc")).Trim();
    var p = txt.Split('|');
    return (long.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture),
        int.Parse(p[2], CultureInfo.InvariantCulture), int.Parse(p[3], CultureInfo.InvariantCulture),
        long.Parse(p[4], CultureInfo.InvariantCulture));
}

static async Task<(long Dropped, long Errors, long Persisted, long StreamLen)> ReadTelemetryAsync(HttpClient client, bool flush)
{
    var json = await client.GetStringAsync(flush ? "/_bench/telemetry?flush=1" : "/_bench/telemetry");
    using var doc = JsonDocument.Parse(json);
    var r = doc.RootElement;
    return (r.GetProperty("dropped").GetInt64(), r.GetProperty("errors").GetInt64(), r.GetProperty("persisted").GetInt64(), r.GetProperty("streamLen").GetInt64());
}
