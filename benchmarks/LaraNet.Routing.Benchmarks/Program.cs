using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
#if !PRE_M21
using LaraNet.Core.Http.Resources;
#endif
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

#if !PRE_M21
if (args.Length > 0 && args[0] == "--resource-server")
{
    var port = int.Parse(GetArg(args, "--port") ?? "18210", CultureInfo.InvariantCulture);
    await RunResourceServerAsync(port);
    return 0;
}

if (args.Length > 0 && args[0] == "--bench-resource-http")
{
    var runs = int.Parse(GetArg(args, "--runs") ?? "3", CultureInfo.InvariantCulture);
    var outDir = GetArg(args, "--out") ?? Path.Combine(Path.GetTempPath(), "m21-resource-http");
    Directory.CreateDirectory(outDir);
    await RunResourceHttpBenchAsync(runs, outDir);
    return 0;
}
#endif

var config = ManualConfig.Create(DefaultConfig.Instance)
    .AddJob(Job.ShortRun
        .WithWarmupCount(3)
        .WithIterationCount(10)
        .WithLaunchCount(1));

BenchmarkSwitcher.FromAssembly(typeof(M21RouterBenchmarks).Assembly).Run(args, config);
return 0;

#if !PRE_M21
static string? GetArg(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}
#endif

// ---------------------------------------------------------------------------
// 1. Route matching: 50 resources (350 routes) + constrained routes
// ---------------------------------------------------------------------------

[MemoryDiagnoser]
public class M21RouterBenchmarks
{
    private const int ResourceCount = 50;
    private RadixRouter _router = null!;
    private HttpKernel _kernel = null!;
    private ServiceProvider _provider = null!;
    private Request _req404 = null!;
    private Request _req405 = null!;
    private Request _reqHead = null!;
    private static readonly Response OkResponse = Response.Text("OK").Freeze();

    [GlobalSetup]
    public void Setup()
    {
        _router = new RadixRouter();
        RouteHandler noop = static (_, _) => ValueTask.FromResult(OkResponse);

        // 50 full resource controllers × 7 routes = 350 routes
        for (var i = 0; i < ResourceCount; i++)
        {
            var basePath = $"/api/v1/res{i}";
            _router.Get(basePath, noop);
            _router.Get($"{basePath}/create", noop);
            _router.Post(basePath, noop);
            _router.Get($"{basePath}/{{id}}", noop);
            _router.Get($"{basePath}/{{id}}/edit", noop);
            _router.Put($"{basePath}/{{id}}", noop);
            _router.Delete($"{basePath}/{{id}}", noop);
        }

        // Constrained routes (inline constraints work on both pre-M21 and M21)
        _router.Get("/api/v1/constrained/{id:int}", noop);
        _router.Get("/api/v1/orders/{orderId:guid}", noop);
#if !PRE_M21
        // M21 fluent constraints
        _router.Get("/api/v1/fluent/{id}", noop).WhereNumber("id");
        _router.Get("/api/v1/fluent-uuid/{id}", noop).WhereUuid("id");
#endif

        _provider = new ServiceCollection().BuildServiceProvider();
        _kernel = new HttpKernel(_provider, _router);

        _req404 = Request.Create("GET", "/api/v1/res99/does-not-exist");
        _req405 = Request.Create("PATCH", "/api/v1/res25");
        _reqHead = Request.Create("HEAD", "/api/v1/res25/42");

        var s405 = _kernel.HandleAsync(_req405, CancellationToken.None).AsTask().GetAwaiter().GetResult().StatusCode;
        var sHead = _kernel.HandleAsync(_reqHead, CancellationToken.None).AsTask().GetAwaiter().GetResult().StatusCode;
#if PRE_M21
        if (s405 != 404 || sHead != 404)
            throw new InvalidOperationException($"Expected pre-M21 404/404, got 405={s405}, HEAD={sHead}");
#else
        if (s405 != 405 || sHead != 200)
            throw new InvalidOperationException($"Expected M21 405/200, got 405={s405}, HEAD={sHead}");
#endif
    }

    [GlobalCleanup]
    public void Cleanup() => _provider.Dispose();

    [Benchmark]
    public bool Match_PlainGet()
        => _router.Match("GET", "/api/v1/res25").IsMatch;

    [Benchmark]
    public bool Match_PlainGetDeep()
        => _router.Match("GET", "/api/v1/res49/create").IsMatch;

    [Benchmark]
    public bool Match_Parameterized()
        => _router.Match("GET", "/api/v1/res25/42").IsMatch;

    [Benchmark]
    public bool Match_ParameterizedDeep()
        => _router.Match("GET", "/api/v1/res49/99/edit").IsMatch;

    [Benchmark]
    public int Match_ConstrainedInt()
    {
        var match = _router.Match("GET", "/api/v1/constrained/42");
        return match.Values.GetInt("id");
    }

    [Benchmark]
    public bool Match_ConstrainedGuid()
        => _router.Match("GET", "/api/v1/orders/550e8400-e29b-41d4-a716-446655440000").IsMatch;

#if !PRE_M21
    [Benchmark]
    public bool Match_FluentWhereNumber()
        => _router.Match("GET", "/api/v1/fluent/42").IsMatch;

    [Benchmark]
    public bool Match_FluentWhereUuid()
        => _router.Match("GET", "/api/v1/fluent-uuid/550e8400-e29b-41d4-a716-446655440000").IsMatch;
#endif

    [Benchmark]
    public bool Match_404()
        => _router.Match("GET", "/api/v1/res99/does-not-exist").IsMatch;

    [Benchmark]
    public async Task<int> Kernel_404()
    {
        var resp = await _kernel.HandleAsync(_req404, CancellationToken.None).ConfigureAwait(false);
        return resp.StatusCode;
    }

    [Benchmark]
    public async Task<int> Kernel_405_WithAllow()
    {
        var resp = await _kernel.HandleAsync(_req405, CancellationToken.None).ConfigureAwait(false);
        return resp.StatusCode;
    }

    [Benchmark]
    public async Task<int> Kernel_Head()
    {
        var resp = await _kernel.HandleAsync(_reqHead, CancellationToken.None).ConfigureAwait(false);
        return resp.StatusCode;
    }
}

#if !PRE_M21
// ---------------------------------------------------------------------------
// 2. JsonResource vs plain DTO (same source-generated System.Text.Json)
// ---------------------------------------------------------------------------

[MemoryDiagnoser]
public class M21JsonResourceBenchmarks
{
    private BenchPost _single = null!;
    private BenchPost[] _collection = null!;
    private Request _adminReq = null!;
    private Request _guestReq = null!;
    private DefaultHttpContext _httpCtx = null!;

    [GlobalSetup]
    public void Setup()
    {
        _single = new BenchPost(42, "Benchmarking JsonResource", "benchmarking-jsonresource", true, "Alice", "secret-token-42", "2026-12-17T12:00:00Z", 17);
        _collection = Enumerable.Range(1, 100)
            .Select(i => new BenchPost(i, $"Post title {i}", $"post-title-{i}", i % 2 == 0, $"Author {i % 10}", $"secret-{i}", "2026-12-17T12:00:00Z", i))
            .ToArray();

        _adminReq = Request.Create("GET", "/posts/42", headers: new Dictionary<string, string> { ["X-Role"] = "admin" });
        _guestReq = Request.Create("GET", "/posts/42");

        _httpCtx = new DefaultHttpContext();
        _httpCtx.Response.Body = Stream.Null;
    }

    private Task WriteAsync(Response response)
    {
        _httpCtx.Response.Headers.Clear();
        return response.WriteToAsync(_httpCtx.Response, CancellationToken.None);
    }

    [Benchmark]
    public Task Single_PlainDto()
    {
        var dto = new WrappedDto<BenchPostDto>(new BenchPostDto(_single.Id, _single.Title, _single.Slug, _single.Published, _single.Author));
        return WriteAsync(Response.Json(dto, M21BenchJsonContext.Default.WrappedDtoBenchPostDto));
    }

    [Benchmark]
    public Task Single_JsonResource()
        => WriteAsync(new PostResource(_single).ToResponse(_guestReq));

    [Benchmark]
    public Task Collection100_PlainDto()
    {
        var items = new BenchPostDto[_collection.Length];
        for (var i = 0; i < _collection.Length; i++)
        {
            var p = _collection[i];
            items[i] = new BenchPostDto(p.Id, p.Title, p.Slug, p.Published, p.Author);
        }
        return WriteAsync(Response.Json(new WrappedDto<BenchPostDto[]>(items), M21BenchJsonContext.Default.WrappedDtoBenchPostDtoArray));
    }

    [Benchmark]
    public Task Collection100_JsonResource()
        => WriteAsync(new ResourceCollection(_collection.Select(p => new PostResource(p))).ToResponse(_guestReq));

    [Benchmark]
    public Task Conditional_Admin_PlainDto()
    {
        var isAdmin = _adminReq.Header("X-Role") == "admin";
        var dto = new WrappedDto<BenchConditionalDto>(new BenchConditionalDto(
            _single.Id, _single.Title, _single.Slug, _single.Published, _single.Author,
            isAdmin ? _single.Secret : null,
            isAdmin ? _single.UpdatedAt : null,
            isAdmin ? _single.Revisions : null));
        return WriteAsync(Response.Json(dto, M21BenchJsonContext.Default.WrappedDtoBenchConditionalDto));
    }

    [Benchmark]
    public Task Conditional_Admin_JsonResource()
        => WriteAsync(new ConditionalPostResource(_single).ToResponse(_adminReq));

    [Benchmark]
    public Task Conditional_Guest_PlainDto()
    {
        var isAdmin = _guestReq.Header("X-Role") == "admin";
        var dto = new WrappedDto<BenchConditionalDto>(new BenchConditionalDto(
            _single.Id, _single.Title, _single.Slug, _single.Published, _single.Author,
            isAdmin ? _single.Secret : null,
            isAdmin ? _single.UpdatedAt : null,
            isAdmin ? _single.Revisions : null));
        return WriteAsync(Response.Json(dto, M21BenchJsonContext.Default.WrappedDtoBenchConditionalDto));
    }

    [Benchmark]
    public Task Conditional_Guest_JsonResource()
        => WriteAsync(new ConditionalPostResource(_single).ToResponse(_guestReq));
}

// ---------------------------------------------------------------------------
// 3. HTTP pair for JsonResource vs plain DTO (3 paired interleaved Release runs)
// ---------------------------------------------------------------------------

partial class Program
{
    private static async Task RunResourceServerAsync(int port)
    {
        var single = new BenchPost(42, "Benchmarking JsonResource", "benchmarking-jsonresource", true, "Alice", "secret-token-42", "2026-12-17T12:00:00Z", 17);
        var collection = Enumerable.Range(1, 100)
            .Select(i => new BenchPost(i, $"Post title {i}", $"post-title-{i}", i % 2 == 0, $"Author {i % 10}", $"secret-{i}", "2026-12-17T12:00:00Z", i))
            .ToArray();

        var app = Application.Configure()
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/dto/single", (_, _) =>
                {
                    var dto = new WrappedDto<BenchPostDto>(new BenchPostDto(single.Id, single.Title, single.Slug, single.Published, single.Author));
                    return ValueTask.FromResult(Response.Json(dto, M21BenchJsonContext.Default.WrappedDtoBenchPostDto));
                });
                r.Get("/res/single", (_, req) =>
                    ValueTask.FromResult(new PostResource(single).ToResponse(req)));

                r.Get("/dto/collection", (_, _) =>
                {
                    var items = new BenchPostDto[collection.Length];
                    for (var i = 0; i < collection.Length; i++)
                    {
                        var p = collection[i];
                        items[i] = new BenchPostDto(p.Id, p.Title, p.Slug, p.Published, p.Author);
                    }
                    return ValueTask.FromResult(Response.Json(new WrappedDto<BenchPostDto[]>(items), M21BenchJsonContext.Default.WrappedDtoBenchPostDtoArray));
                });
                r.Get("/res/collection", (_, req) =>
                    ValueTask.FromResult(new ResourceCollection(collection.Select(p => new PostResource(p))).ToResponse(req)));

                r.Get("/dto/conditional", (_, req) =>
                {
                    var isAdmin = req.Header("X-Role") == "admin";
                    var dto = new WrappedDto<BenchConditionalDto>(new BenchConditionalDto(
                        single.Id, single.Title, single.Slug, single.Published, single.Author,
                        isAdmin ? single.Secret : null,
                        isAdmin ? single.UpdatedAt : null,
                        isAdmin ? single.Revisions : null));
                    return ValueTask.FromResult(Response.Json(dto, M21BenchJsonContext.Default.WrappedDtoBenchConditionalDto));
                });
                r.Get("/res/conditional", (_, req) =>
                    ValueTask.FromResult(new ConditionalPostResource(single).ToResponse(req)));

                r.Get("/_diag", (_, _) =>
                {
                    using var p = Process.GetCurrentProcess();
                    p.Refresh();
                    var snap = new ResourceDiagSnapshot(
                        GC.GetTotalAllocatedBytes(false),
                        p.WorkingSet64,
                        GC.CollectionCount(0),
                        GC.CollectionCount(1),
                        GC.CollectionCount(2),
                        System.Runtime.GCSettings.IsServerGC);
                    return ValueTask.FromResult(Response.Json(snap, M21BenchJsonContext.Default.ResourceDiagSnapshot));
                });
            }))
            .Build();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await app.RunAsync(port, cts.Token);
    }

    private static async Task RunResourceHttpBenchAsync(int runs, string outDir)
    {
        var dll = typeof(M21RouterBenchmarks).Assembly.Location;
        var dotnet = Environment.ProcessPath ?? "dotnet";
        var workloads = new (string Name, string DtoPath, string ResPath, bool AdminHeader)[]
        {
            ("single", "/dto/single", "/res/single", false),
            ("collection-100", "/dto/collection", "/res/collection", false),
            ("conditional-admin", "/dto/conditional", "/res/conditional", true),
        };

        var results = new List<ResourceHttpResult>();

        // Verify byte-for-byte JSON equivalence first
        {
            var port = GetFreePort();
            using var proc = StartResourceServer(dotnet, dll, port);
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                await WaitReadyAsync(http);
                foreach (var (name, dtoPath, resPath, admin) in workloads)
                {
                    var dtoJson = await GetStringAsync(http, dtoPath, admin);
                    var resJson = await GetStringAsync(http, resPath, admin);
                    if (dtoJson != resJson)
                        throw new InvalidOperationException($"Payload mismatch on {name}:\nDTO: {dtoJson[..Math.Min(200, dtoJson.Length)]}\nRES: {resJson[..Math.Min(200, resJson.Length)]}");
                    Console.WriteLine($"Verified byte-identical JSON for {name} ({dtoJson.Length} bytes)");
                }
            }
            finally { StopProcess(proc); }
        }

        for (var pair = 1; pair <= runs; pair++)
        {
            var order = pair % 2 == 1 ? new[] { "res", "dto" } : new[] { "dto", "res" };
            Console.WriteLine($"\n=== Resource HTTP Pair {pair}/{runs} (order: {order[0]} -> {order[1]}) ===");
            foreach (var mode in order)
            {
                var port = GetFreePort();
                using var proc = StartResourceServer(dotnet, dll, port);
                try
                {
                    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                    await WaitReadyAsync(http);
                    foreach (var (name, dtoPath, resPath, admin) in workloads)
                    {
                        var path = mode == "res" ? resPath : dtoPath;
                        var r = await MeasureHttpAsync(http, path, admin, concurrency: 32, warmupSec: 2, measureSec: 6, pair, mode, name);
                        results.Add(r);
                        Console.WriteLine($"  P{r.Pair} {r.Mode,-4} {r.Workload,-18} {r.ReqPerSec,9:F1} req/s  P50={r.P50Ms,5:F2}ms P99={r.P99Ms,5:F2}ms  alloc={r.AllocBytesPerOp,8:F0} B/req  GC={r.Gen0}/{r.Gen1}/{r.Gen2}");
                    }
                }
                finally { StopProcess(proc); }
            }
        }

        Console.WriteLine("\n=== JsonResource vs Plain DTO HTTP Paired Summary (median of paired res / dto ratios) ===");
        foreach (var (name, _, _, _) in workloads)
        {
            var pairs = results.Where(r => r.Workload == name).GroupBy(r => r.Pair).OrderBy(g => g.Key).ToList();
            var tRatios = pairs.Select(g => g.First(x => x.Mode == "res").ReqPerSec / g.First(x => x.Mode == "dto").ReqPerSec).OrderBy(x => x).ToList();
            var p50Ratios = pairs.Select(g => g.First(x => x.Mode == "res").P50Ms / g.First(x => x.Mode == "dto").P50Ms).OrderBy(x => x).ToList();
            var p99Ratios = pairs.Select(g => g.First(x => x.Mode == "res").P99Ms / g.First(x => x.Mode == "dto").P99Ms).OrderBy(x => x).ToList();
            var allocDeltas = pairs.Select(g => g.First(x => x.Mode == "res").AllocBytesPerOp - g.First(x => x.Mode == "dto").AllocBytesPerOp).OrderBy(x => x).ToList();
            var mid = pairs.Count / 2;
            Console.WriteLine($"  {name,-18} throughput={tRatios[mid] * 100:F1}% ({tRatios[0] * 100:F1}–{tRatios[^1] * 100:F1}%)  P50={p50Ratios[mid]:F2}x  P99={p99Ratios[mid]:F2}x  allocDelta={allocDeltas[mid]:+0;-0} B/req");
        }

        var jsonPath = Path.Combine(outDir, "resource-http-results.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Wrote {jsonPath}");
    }

    private static Process StartResourceServer(string dotnet, string dll, int port)
    {
        var psi = new ProcessStartInfo
        {
            FileName = dotnet,
            Arguments = $"\"{dll}\" --resource-server --port {port}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["DOTNET_gcServer"] = "1";
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start resource server");
    }

    private static void StopProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
        }
        catch { }
    }

    private static async Task WaitReadyAsync(HttpClient http)
    {
        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var r = await http.GetAsync("/_diag");
                if (r.IsSuccessStatusCode) return;
            }
            catch { }
            await Task.Delay(50);
        }
        throw new TimeoutException("Resource server did not become ready");
    }

    private static async Task<string> GetStringAsync(HttpClient http, string path, bool admin)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (admin) req.Headers.Add("X-Role", "admin");
        using var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    private static async Task<ResourceHttpResult> MeasureHttpAsync(
        HttpClient http, string path, bool admin, int concurrency, int warmupSec, int measureSec, int pair, string mode, string workload)
    {
        async Task SendOnce(CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            if (admin) req.Headers.Add("X-Role", "admin");
            using var resp = await http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            _ = await resp.Content.ReadAsByteArrayAsync(ct);
        }

        using (var wCts = new CancellationTokenSource(TimeSpan.FromSeconds(warmupSec)))
        {
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
            {
                while (!wCts.IsCancellationRequested)
                {
                    try { await SendOnce(wCts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            })));
        }

        var diagBefore = JsonSerializer.Deserialize(await http.GetStringAsync("/_diag"), M21BenchJsonContext.Default.ResourceDiagSnapshot)!;
        var latencies = new ConcurrentBag<double>();
        var swTotal = Stopwatch.StartNew();

        using (var mCts = new CancellationTokenSource(TimeSpan.FromSeconds(measureSec)))
        {
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
            {
                while (!mCts.IsCancellationRequested)
                {
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        await SendOnce(mCts.Token);
                        sw.Stop();
                        latencies.Add(sw.Elapsed.TotalMilliseconds);
                    }
                    catch (OperationCanceledException) { break; }
                }
            })));
        }
        swTotal.Stop();

        var diagAfter = JsonSerializer.Deserialize(await http.GetStringAsync("/_diag"), M21BenchJsonContext.Default.ResourceDiagSnapshot)!;
        var sorted = latencies.ToArray();
        Array.Sort(sorted);
        var ops = sorted.Length;
        var elapsed = swTotal.Elapsed.TotalSeconds;
        var allocPerOp = ops > 0 ? (diagAfter.TotalAllocatedBytes - diagBefore.TotalAllocatedBytes) / (double)ops : 0;

        return new ResourceHttpResult(
            pair, mode, workload, ops, elapsed, ops / elapsed,
            Percentile(sorted, 0.50), Percentile(sorted, 0.99),
            allocPerOp,
            diagAfter.Gen0 - diagBefore.Gen0,
            diagAfter.Gen1 - diagBefore.Gen1,
            diagAfter.Gen2 - diagBefore.Gen2,
            diagAfter.IsServerGc);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}

public sealed record BenchPost(int Id, string Title, string Slug, bool Published, string Author, string Secret, string UpdatedAt, int Revisions);
public sealed record WrappedDto<T>(T Data);
public sealed record BenchPostDto(int Id, string Title, string Slug, bool Published, string Author);
public sealed record BenchConditionalDto(
    int Id, string Title, string Slug, bool Published, string Author,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Revisions);

public sealed class PostResource(BenchPost post) : JsonResource<BenchPost>(post)
{
    protected override ResourceObject ToArray(Request request) =>
        new ResourceObject()
            .Add("id", Model.Id)
            .Add("title", Model.Title)
            .Add("slug", Model.Slug)
            .Add("published", Model.Published)
            .Add("author", Model.Author);
}

public sealed class ConditionalPostResource(BenchPost post) : JsonResource<BenchPost>(post)
{
    protected override ResourceObject ToArray(Request request)
    {
        var isAdmin = request.Header("X-Role") == "admin";
        return new ResourceObject()
            .Add("id", Model.Id)
            .Add("title", Model.Title)
            .Add("slug", Model.Slug)
            .Add("published", Model.Published)
            .Add("author", Model.Author)
            .When("secret", isAdmin, () => Model.Secret)
            .MergeWhen(isAdmin, () => new ResourceObject()
                .Add("updatedAt", Model.UpdatedAt)
                .Add("revisions", Model.Revisions));
    }
}

public sealed record ResourceDiagSnapshot(long TotalAllocatedBytes, long WorkingSetBytes, int Gen0, int Gen1, int Gen2, bool IsServerGc);
public sealed record ResourceHttpResult(int Pair, string Mode, string Workload, int Ops, double ElapsedSec, double ReqPerSec, double P50Ms, double P99Ms, double AllocBytesPerOp, int Gen0, int Gen1, int Gen2, bool IsServerGc);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WrappedDto<BenchPostDto>))]
[JsonSerializable(typeof(WrappedDto<BenchPostDto[]>))]
[JsonSerializable(typeof(WrappedDto<BenchConditionalDto>))]
[JsonSerializable(typeof(ResourceDiagSnapshot))]
internal sealed partial class M21BenchJsonContext : JsonSerializerContext;
#endif
