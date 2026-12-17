using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using LaraNet.Storage;
using LaraNet.Storage.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RuleSet = LaraNet.Core.Validation.RuleSet;

// M20 Storage Benchmark Harness:
//   --server laranet --port <p> --local-root <dir> --public-root <pub> --storage-root <pubstorage>
//   --server aspnet  --port <p> --local-root <dir> --storage-root <pubstorage>
//   --bench-http --runs 3 --out <dir>
//   --bench-s3   --runs 3 --out <dir>

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: --server laranet|aspnet ... | --bench-http --runs 3 --out <dir> | --bench-s3 --runs 3 --out <dir>");
    return 1;
}

if (args[0] == "--server")
{
    var mode = args[1];
    var port = int.Parse(GetArg(args, "--port") ?? "18090", CultureInfo.InvariantCulture);
    var localRoot = GetArg(args, "--local-root")!;
    var publicRoot = GetArg(args, "--public-root") ?? localRoot;
    var storageRoot = GetArg(args, "--storage-root") ?? localRoot;
    if (mode == "laranet")
        await RunLaraNetServerAsync(port, localRoot, publicRoot, storageRoot);
    else if (mode == "aspnet")
        await RunAspNetServerAsync(port, localRoot, storageRoot);
    else
        throw new ArgumentException("Unknown server mode: " + mode);
    return 0;
}

if (args[0] == "--bench-http")
{
    var runs = int.Parse(GetArg(args, "--runs") ?? "3", CultureInfo.InvariantCulture);
    var outDir = GetArg(args, "--out") ?? Path.Combine(Path.GetTempPath(), "m20-bench-http");
    Directory.CreateDirectory(outDir);
    await RunHttpBenchAsync(runs, outDir);
    return 0;
}

if (args[0] == "--bench-s3")
{
    var runs = int.Parse(GetArg(args, "--runs") ?? "3", CultureInfo.InvariantCulture);
    var outDir = GetArg(args, "--out") ?? Path.Combine(Path.GetTempPath(), "m20-bench-s3");
    Directory.CreateDirectory(outDir);
    await RunS3BenchAsync(runs, outDir);
    return 0;
}

Console.Error.WriteLine("Unknown command: " + args[0]);
return 1;

static string? GetArg(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

// ---------------------------------------------------------------------------
// Server hosts
// ---------------------------------------------------------------------------

static async Task RunLaraNetServerAsync(int port, string localRoot, string publicRoot, string storageRoot)
{
    Directory.CreateDirectory(localRoot);
    Directory.CreateDirectory(publicRoot);
    Directory.CreateDirectory(storageRoot);
    var linkPath = Path.Combine(publicRoot, "storage");

    var app = Application.Configure()
        .WithServices(services =>
        {
            services.AddWeb(o =>
            {
                o.MaxRequestBodyBytes = 2L * 1024 * 1024 * 1024;
                o.MaxFileBytes = 2L * 1024 * 1024 * 1024;
            });
            services.AddStaticFiles(publicRoot);
            services.AddStorage(storage =>
            {
                storage.Default = "local";
                storage.AddLocal("local", o => { o.Root = localRoot; o.Throw = true; });
                storage.AddPublic("public", o => { o.Root = storageRoot; o.Url = "/storage"; o.Throw = true; });
                storage.Links[linkPath] = storageRoot;
                StorageLinkCommand.Run(storage, force: true);
            });
            services.AddTransient<StorageBenchController>();
        })
        .WithRoutes(routes => routes.Map(router =>
        {
            router.Get("/download/{name}", GeneratedDispatchers.StorageBenchController_Download);
            router.Post("/upload", GeneratedDispatchers.StorageBenchController_Upload);
            router.Get("/_diag", (_, _) => new ValueTask<Response>(Response.Text(GetDiagJson(), 200)));
        }))
        .Build();

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    await app.RunAsync(port, cts.Token);
}

static async Task RunAspNetServerAsync(int port, string localRoot, string storageRoot)
{
    Directory.CreateDirectory(localRoot);
    Directory.CreateDirectory(storageRoot);
    Directory.CreateDirectory(Path.Combine(localRoot, "uploads"));

    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024;
        k.Listen(System.Net.IPAddress.Loopback, port);
    });
    builder.Services.Configure<FormOptions>(o =>
    {
        o.MultipartBodyLengthLimit = 2L * 1024 * 1024 * 1024;
        o.ValueLengthLimit = int.MaxValue;
    });

    var app = builder.Build();
    long uploadSeq = 0;

    app.MapGet("/download/{name}", (string name) =>
    {
        var full = Path.Combine(localRoot, name);
        return Results.File(full, "application/octet-stream", name, enableRangeProcessing: true);
    });

    app.MapGet("/storage/{name}", (string name) =>
    {
        var full = Path.Combine(storageRoot, name);
        return Results.File(full, "application/octet-stream", enableRangeProcessing: true);
    });

    app.MapPost("/upload", async (HttpRequest req) =>
    {
        var form = await req.ReadFormAsync(req.HttpContext.RequestAborted);
        var file = form.Files["file"];
        if (file is null || file.Length == 0)
            return Results.UnprocessableEntity();
        var id = Interlocked.Increment(ref uploadSeq) % 32;
        var dest = Path.Combine(localRoot, "uploads", $"u-{id}.bin");
        await using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
        {
            await file.CopyToAsync(fs, req.HttpContext.RequestAborted);
        }
        return Results.Created($"/uploads/u-{id}.bin", $"u-{id}.bin");
    });

    app.MapGet("/_diag", () => Results.Content(GetDiagJson(), "application/json"));

    await app.RunAsync();
}

static string GetDiagJson()
{
    using var proc = Process.GetCurrentProcess();
    proc.Refresh();
    return JsonSerializer.Serialize(new DiagSnapshot(
        GC.GetTotalAllocatedBytes(false),
        proc.WorkingSet64,
        GC.GetTotalMemory(false),
        GC.CollectionCount(0),
        GC.CollectionCount(1),
        GC.CollectionCount(2),
        System.Runtime.GCSettings.IsServerGC));
}

// ---------------------------------------------------------------------------
// HTTP benchmark runner (3 paired interleaved runs + 1MB..1GB scaling check)
// ---------------------------------------------------------------------------

static async Task RunHttpBenchAsync(int runs, string outDir)
{
    var workRoot = Path.Combine(Path.GetTempPath(), "laranet-m20-http-" + Guid.NewGuid().ToString("N")[..8]);
    var localRoot = Path.Combine(workRoot, "local");
    var publicRoot = Path.Combine(workRoot, "public");
    var storageRoot = Path.Combine(workRoot, "storage-public");
    Directory.CreateDirectory(localRoot);
    Directory.CreateDirectory(publicRoot);
    Directory.CreateDirectory(storageRoot);

    try
    {
        Console.WriteLine("Preparing benchmark files (1MB, 16MB, 128MB, 1GB)...");
        await CreateFileAsync(Path.Combine(localRoot, "f-1m.bin"), 1L * 1024 * 1024);
        await CreateFileAsync(Path.Combine(localRoot, "f-16m.bin"), 16L * 1024 * 1024);
        await CreateFileAsync(Path.Combine(localRoot, "f-128m.bin"), 128L * 1024 * 1024);
        await CreateFileAsync(Path.Combine(localRoot, "f-1g.bin"), 1024L * 1024 * 1024);

        await CreateFileAsync(Path.Combine(storageRoot, "f-1m.bin"), 1L * 1024 * 1024);
        await CreateFileAsync(Path.Combine(storageRoot, "f-16m.bin"), 16L * 1024 * 1024);
        await CreateFileAsync(Path.Combine(storageRoot, "f-128m.bin"), 128L * 1024 * 1024);
        await CreateFileAsync(Path.Combine(storageRoot, "f-1g.bin"), 1024L * 1024 * 1024);

        var uploadPayload4m = new byte[4 * 1024 * 1024];
        new Random(42).NextBytes(uploadPayload4m);

        var results = new List<HttpWorkloadResult>();
        var exe = Environment.ProcessPath!;
        var dll = typeof(StorageBenchController).Assembly.Location;

        // 3 paired, interleaved runs
        for (var pair = 1; pair <= runs; pair++)
        {
            var order = pair % 2 == 1 ? new[] { "laranet", "aspnet" } : new[] { "aspnet", "laranet" };
            Console.WriteLine($"\n=== Pair {pair}/{runs} (order: {order[0]} -> {order[1]}) ===");
            foreach (var server in order)
            {
                var port = GetFreePort();
                using var proc = StartServer(exe, dll, server, port, localRoot, publicRoot, storageRoot);
                try
                {
                    using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromMinutes(5) };
                    await WaitReadyAsync(http);

                    // 1. Download local (16 MB, c=8, 2s warmup, 6s measure)
                    var r1 = await MeasureDownloadAsync(http, proc, "/download/f-16m.bin", 16L * 1024 * 1024, concurrency: 8, warmupSec: 2, measureSec: 6, pair, server, "download-local-16m");
                    results.Add(r1);
                    PrintResult(r1);

                    // 2. Download public static (16 MB, c=8, 2s warmup, 6s measure)
                    var r2 = await MeasureDownloadAsync(http, proc, "/storage/f-16m.bin", 16L * 1024 * 1024, concurrency: 8, warmupSec: 2, measureSec: 6, pair, server, "download-public-16m");
                    results.Add(r2);
                    PrintResult(r2);

                    // 3. Upload local (4 MB, c=4, 2s warmup, 6s measure)
                    var r3 = await MeasureUploadAsync(http, proc, uploadPayload4m, concurrency: 4, warmupSec: 2, measureSec: 6, pair, server, "upload-local-4m");
                    results.Add(r3);
                    PrintResult(r3);
                }
                finally
                {
                    StopServer(proc);
                }
            }
        }

        // Memory scaling check: 1 MB -> 16 MB -> 128 MB -> 1 GB
        Console.WriteLine("\n=== Memory scaling check (1 MB to 1 GB) ===");
        var scaling = new List<MemoryScaleRow>();
        var sizes = new (string Label, string Name, long Bytes)[]
        {
            ("1MB", "f-1m.bin", 1L * 1024 * 1024),
            ("16MB", "f-16m.bin", 16L * 1024 * 1024),
            ("128MB", "f-128m.bin", 128L * 1024 * 1024),
            ("1GB", "f-1g.bin", 1024L * 1024 * 1024),
        };

        foreach (var server in new[] { "laranet", "aspnet" })
        {
            var port = GetFreePort();
            using var proc = StartServer(exe, dll, server, port, localRoot, publicRoot, storageRoot);
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromMinutes(5) };
                await WaitReadyAsync(http);
                // Warmup 1MB once
                await DrainGetAsync(http, "/download/f-1m.bin", 1L * 1024 * 1024);
                await DrainGetAsync(http, "/storage/f-1m.bin", 1L * 1024 * 1024);

                foreach (var (label, name, bytes) in sizes)
                {
                    foreach (var (kind, url) in new[] { ("download-local", $"/download/{name}"), ("download-public", $"/storage/{name}") })
                    {
                        var before = await GetDiagAsync(http);
                        long peakRss = before.WorkingSetBytes;
                        var sw = Stopwatch.StartNew();
                        using var cts = new CancellationTokenSource();
                        var poll = Task.Run(async () =>
                        {
                            while (!cts.IsCancellationRequested)
                            {
                                proc.Refresh();
                                var ws = proc.WorkingSet64;
                                if (ws > peakRss) peakRss = ws;
                                await Task.Delay(25);
                            }
                        });
                        await DrainGetAsync(http, url, bytes);
                        sw.Stop();
                        cts.Cancel();
                        await poll;
                        var after = await GetDiagAsync(http);
                        if (after.WorkingSetBytes > peakRss) peakRss = after.WorkingSetBytes;
                        var row = new MemoryScaleRow(server, kind, label, bytes, sw.Elapsed.TotalMilliseconds, after.TotalAllocatedBytes - before.TotalAllocatedBytes, peakRss, after.GcHeapBytes);
                        scaling.Add(row);
                        Console.WriteLine($"  {server,-8} {kind,-16} {label,-6} time={row.Ms,7:F1}ms  alloc={row.AllocBytes / 1024.0 / 1024.0,6:F2} MiB  peakRSS={row.PeakRssBytes / 1024.0 / 1024.0,6:F1} MiB  gcHeap={row.GcHeapBytes / 1024.0 / 1024.0,5:F1} MiB");
                    }
                }

                // Upload scaling: 1 MB, 16 MB (note: LaraNet raw Kestrel default MaxRequestBodySize is 30 MB; test 1 MB and 16 MB over HTTP, plus 1 MB..1 GB via LocalDisk.WriteStreamAsync below)
                foreach (var (label, bytes) in new[] { ("1MB", 1L * 1024 * 1024), ("16MB", 16L * 1024 * 1024) })
                {
                    var before = await GetDiagAsync(http);
                    long peakRss = before.WorkingSetBytes;
                    var sw = Stopwatch.StartNew();
                    using var cts = new CancellationTokenSource();
                    var poll = Task.Run(async () =>
                    {
                        while (!cts.IsCancellationRequested)
                        {
                            proc.Refresh();
                            var ws = proc.WorkingSet64;
                            if (ws > peakRss) peakRss = ws;
                            await Task.Delay(25);
                        }
                    });
                    await UploadStreamingAsync(http, bytes);
                    sw.Stop();
                    cts.Cancel();
                    await poll;
                    var after = await GetDiagAsync(http);
                    if (after.WorkingSetBytes > peakRss) peakRss = after.WorkingSetBytes;
                    var row = new MemoryScaleRow(server, "upload-http", label, bytes, sw.Elapsed.TotalMilliseconds, after.TotalAllocatedBytes - before.TotalAllocatedBytes, peakRss, after.GcHeapBytes);
                    scaling.Add(row);
                    Console.WriteLine($"  {server,-8} {"upload-http",-16} {label,-6} time={row.Ms,7:F1}ms  alloc={row.AllocBytes / 1024.0 / 1024.0,6:F2} MiB  peakRSS={row.PeakRssBytes / 1024.0 / 1024.0,6:F1} MiB  gcHeap={row.GcHeapBytes / 1024.0 / 1024.0,5:F1} MiB");
                }
            }
            finally
            {
                StopServer(proc);
            }
        }

        // LocalDisk WriteStreamAsync scaling 1 MB -> 1 GB (proves disk write path never buffers)
        {
            using var disk = new LocalDisk("scale", new LocalDiskOptions { Root = localRoot, Throw = true });
            using var proc = Process.GetCurrentProcess();
            foreach (var (label, bytes) in new[] { ("1MB", 1L * 1024 * 1024), ("16MB", 16L * 1024 * 1024), ("128MB", 128L * 1024 * 1024), ("1GB", 1024L * 1024 * 1024) })
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var allocBefore = GC.GetTotalAllocatedBytes(true);
                var sw = Stopwatch.StartNew();
                await using var src = new RepeatingStream(bytes);
                await disk.PutAsync($"scale-write-{label}.bin", src);
                sw.Stop();
                var allocDelta = GC.GetTotalAllocatedBytes(true) - allocBefore;
                proc.Refresh();
                var row = new MemoryScaleRow("laranet", "disk-put-stream", label, bytes, sw.Elapsed.TotalMilliseconds, allocDelta, proc.WorkingSet64, GC.GetTotalMemory(false));
                scaling.Add(row);
                Console.WriteLine($"  {"laranet",-8} {"disk-put-stream",-16} {label,-6} time={row.Ms,7:F1}ms  alloc={row.AllocBytes / 1024.0 / 1024.0,6:F2} MiB  RSS={row.PeakRssBytes / 1024.0 / 1024.0,6:F1} MiB  gcHeap={row.GcHeapBytes / 1024.0 / 1024.0,5:F1} MiB");
            }
        }

        var jsonPath = Path.Combine(outDir, "http-results.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(new { results, scaling }, new JsonSerializerOptions { WriteIndented = true }));
        PrintHttpSummary(results);
        Console.WriteLine($"\nWrote {jsonPath}");
    }
    finally
    {
        if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
    }
}

// ---------------------------------------------------------------------------
// S3 benchmark runner (3 paired interleaved runs + 1MB..1GB scaling check)
// ---------------------------------------------------------------------------

static async Task RunS3BenchAsync(int runs, string outDir)
{
    var endpoint = Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_ENDPOINT") ?? "http://127.0.0.1:19700";
    var key = Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_KEY") ?? "minioadmin";
    var secret = Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_SECRET") ?? "minioadmin";
    var bucket = "m20-bench-" + Guid.NewGuid().ToString("N")[..10];

    var s3Config = new AmazonS3Config
    {
        ServiceURL = endpoint,
        ForcePathStyle = true,
        AuthenticationRegion = "us-east-1",
        UseHttp = endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
    };
    using var rawClient = new AmazonS3Client(new BasicAWSCredentials(key, secret), s3Config);
    await rawClient.PutBucketAsync(new PutBucketRequest { BucketName = bucket });

    using var s3Disk = new S3Disk("s3", new S3DiskOptions
    {
        Key = key,
        Secret = secret,
        Region = "us-east-1",
        Bucket = bucket,
        Endpoint = endpoint,
        UsePathStyleEndpoint = true,
        Throw = true,
    });

    try
    {
        var payload1m = new byte[1024 * 1024];
        new Random(123).NextBytes(payload1m);
        await s3Disk.PutAsync("seed-1m.bin", payload1m);

        var payload16m = new byte[16 * 1024 * 1024];
        new Random(456).NextBytes(payload16m);
        await s3Disk.PutAsync("seed-16m.bin", payload16m);

        var payload64m = new byte[64 * 1024 * 1024];
        new Random(789).NextBytes(payload64m);

        // The AWS SDK's own multipart path, configured as S3Disk's defaults (Laravel's: 16 MiB threshold, 5 MiB
        // parts, 3 parts in flight), so puts at or above the threshold also have a like-for-like reference.
        using var transfer = new TransferUtility(rawClient, new TransferUtilityConfig
        {
            ConcurrentServiceRequests = 3,
            MinSizeBeforePartUpload = 16L * 1024 * 1024,
        });

        var results = new List<S3WorkloadResult>();
        using var proc = Process.GetCurrentProcess();

        for (var pair = 1; pair <= runs; pair++)
        {
            var order = pair % 2 == 1 ? new[] { "laranet", "awssdk" } : new[] { "awssdk", "laranet" };
            Console.WriteLine($"\n=== S3 Pair {pair}/{runs} (order: {order[0]} -> {order[1]}) ===");
            foreach (var impl in order)
            {
                // 1. S3 PUT 1 MB (c=4, 1s warmup, 5s measure)
                var rPut1 = await MeasureS3Async(impl, "s3-put-1m", pair, 1024 * 1024, concurrency: 4, warmupSec: 1, measureSec: 5, async idx =>
                {
                    var objKey = $"put1m/{impl}-{idx % 32}.bin";
                    if (impl == "laranet")
                    {
                        using var ms = new MemoryStream(payload1m, writable: false);
                        await s3Disk.PutAsync(objKey, ms);
                    }
                    else
                    {
                        using var ms = new MemoryStream(payload1m, writable: false);
                        await rawClient.PutObjectAsync(new PutObjectRequest
                        {
                            BucketName = bucket,
                            Key = objKey,
                            InputStream = ms,
                            AutoCloseStream = false,
                        });
                    }
                });
                results.Add(rPut1);
                PrintS3Result(rPut1);

                // 2. S3 GET 1 MB (c=4, 1s warmup, 5s measure)
                var rGet1 = await MeasureS3Async(impl, "s3-get-1m", pair, 1024 * 1024, concurrency: 4, warmupSec: 1, measureSec: 5, async _ =>
                {
                    if (impl == "laranet")
                    {
                        await using var s = await s3Disk.ReadStreamAsync("seed-1m.bin");
                        await DrainStreamAsync(s!, 1024 * 1024);
                    }
                    else
                    {
                        using var resp = await rawClient.GetObjectAsync(bucket, "seed-1m.bin");
                        await DrainStreamAsync(resp.ResponseStream, 1024 * 1024);
                    }
                });
                results.Add(rGet1);
                PrintS3Result(rGet1);

                // 3. S3 GET 16 MB (12 ops sequential)
                var rGet16 = await MeasureS3FixedOpsAsync(impl, "s3-get-16m", pair, 16 * 1024 * 1024, warmupOps: 2, measureOps: 12, async _ =>
                {
                    if (impl == "laranet")
                    {
                        await using var s = await s3Disk.ReadStreamAsync("seed-16m.bin");
                        await DrainStreamAsync(s!, 16 * 1024 * 1024);
                    }
                    else
                    {
                        using var resp = await rawClient.GetObjectAsync(bucket, "seed-16m.bin");
                        await DrainStreamAsync(resp.ResponseStream, 16 * 1024 * 1024);
                    }
                });
                results.Add(rGet16);
                PrintS3Result(rGet16);
            }

            // 4-5. S3 PUT 16 MB and 64 MB, at or above the multipart threshold: S3Disk's concurrent multipart (4 and
            // 13 parts) against a direct single PutObjectAsync ("awssdk") and TransferUtility ("awsxfer"). 12 ops
            // sequential each; the order of the three rotates with the pair.
            var largeOrder = new[] { "laranet", "awssdk", "awsxfer" };
            largeOrder = [.. largeOrder.Skip((pair - 1) % 3), .. largeOrder.Take((pair - 1) % 3)];
            foreach (var (workload, payload) in new[] { ("s3-put-16m", payload16m), ("s3-put-64m", payload64m) })
            {
                foreach (var impl in largeOrder)
                {
                    var rPut = await MeasureS3FixedOpsAsync(impl, workload, pair, payload.Length, warmupOps: 2, measureOps: 12, async idx =>
                    {
                        var objKey = $"{workload}/{impl}-{idx % 4}.bin";
                        using var ms = new MemoryStream(payload, writable: false);
                        switch (impl)
                        {
                            case "laranet":
                                await s3Disk.PutAsync(objKey, ms);
                                break;
                            case "awssdk":
                                await rawClient.PutObjectAsync(new PutObjectRequest
                                {
                                    BucketName = bucket,
                                    Key = objKey,
                                    InputStream = ms,
                                    AutoCloseStream = false,
                                });
                                break;
                            default:
                                await transfer.UploadAsync(new TransferUtilityUploadRequest
                                {
                                    BucketName = bucket,
                                    Key = objKey,
                                    InputStream = ms,
                                    PartSize = 5L * 1024 * 1024,
                                    AutoCloseStream = false,
                                });
                                break;
                        }
                    });
                    results.Add(rPut);
                    PrintS3Result(rPut);
                }
            }
        }

        // S3 streaming memory scaling check: 1 MB, 16 MB, 128 MB, 1 GB
        Console.WriteLine("\n=== S3 Memory scaling check (1 MB to 1 GB) ===");
        var scaling = new List<MemoryScaleRow>();
        foreach (var (label, bytes) in new[] { ("1MB", 1L * 1024 * 1024), ("16MB", 16L * 1024 * 1024), ("128MB", 128L * 1024 * 1024), ("1GB", 1024L * 1024 * 1024) })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var allocBefore = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            await using (var src = new RepeatingStream(bytes))
                await s3Disk.PutAsync($"scale-{label}.bin", src);
            sw.Stop();
            var allocPut = GC.GetTotalAllocatedBytes(true) - allocBefore;
            proc.Refresh();
            var putRow = new MemoryScaleRow("laranet", "s3-put-stream", label, bytes, sw.Elapsed.TotalMilliseconds, allocPut, proc.WorkingSet64, GC.GetTotalMemory(false));
            scaling.Add(putRow);
            Console.WriteLine($"  laranet  {"s3-put-stream",-16} {label,-6} time={putRow.Ms,7:F1}ms  alloc={putRow.AllocBytes / 1024.0 / 1024.0,6:F2} MiB  RSS={putRow.PeakRssBytes / 1024.0 / 1024.0,6:F1} MiB  gcHeap={putRow.GcHeapBytes / 1024.0 / 1024.0,5:F1} MiB");

            GC.Collect();
            GC.WaitForPendingFinalizers();
            allocBefore = GC.GetTotalAllocatedBytes(true);
            sw.Restart();
            await using (var rs = await s3Disk.ReadStreamAsync($"scale-{label}.bin"))
                await DrainStreamAsync(rs!, bytes);
            sw.Stop();
            var allocGet = GC.GetTotalAllocatedBytes(true) - allocBefore;
            proc.Refresh();
            var getRow = new MemoryScaleRow("laranet", "s3-get-stream", label, bytes, sw.Elapsed.TotalMilliseconds, allocGet, proc.WorkingSet64, GC.GetTotalMemory(false));
            scaling.Add(getRow);
            Console.WriteLine($"  laranet  {"s3-get-stream",-16} {label,-6} time={getRow.Ms,7:F1}ms  alloc={getRow.AllocBytes / 1024.0 / 1024.0,6:F2} MiB  RSS={getRow.PeakRssBytes / 1024.0 / 1024.0,6:F1} MiB  gcHeap={getRow.GcHeapBytes / 1024.0 / 1024.0,5:F1} MiB");
        }

        var jsonPath = Path.Combine(outDir, "s3-results.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(new { results, scaling }, new JsonSerializerOptions { WriteIndented = true }));
        PrintS3Summary(results);
        Console.WriteLine($"\nWrote {jsonPath}");
    }
    finally
    {
        // Clean up bucket
        string? token = null;
        do
        {
            var list = await rawClient.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, ContinuationToken = token });
            if (list.S3Objects is { Count: > 0 })
            {
                await rawClient.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = bucket,
                    Objects = list.S3Objects.Select(o => new KeyVersion { Key = o.Key }).ToList(),
                });
            }
            token = list.IsTruncated == true ? list.NextContinuationToken : null;
        } while (token is not null);
        await rawClient.DeleteBucketAsync(bucket);
    }
}

// ---------------------------------------------------------------------------
// Measurement helpers
// ---------------------------------------------------------------------------

static async Task<HttpWorkloadResult> MeasureDownloadAsync(
    HttpClient http, Process proc, string path, long expectedBytes, int concurrency, int warmupSec, int measureSec, int pair, string server, string workload)
{
    using (var wCts = new CancellationTokenSource(TimeSpan.FromSeconds(warmupSec)))
    {
        var wTasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            while (!wCts.IsCancellationRequested)
            {
                try { await DrainGetAsync(http, path, expectedBytes, wCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }));
        await Task.WhenAll(wTasks);
    }

    var diagBefore = await GetDiagAsync(http);
    var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
    long peakRss = diagBefore.WorkingSetBytes;
    var swTotal = Stopwatch.StartNew();

    using var mCts = new CancellationTokenSource(TimeSpan.FromSeconds(measureSec));
    var rssPoll = Task.Run(async () =>
    {
        while (!mCts.IsCancellationRequested)
        {
            proc.Refresh();
            var ws = proc.WorkingSet64;
            if (ws > peakRss) peakRss = ws;
            try { await Task.Delay(50, mCts.Token); } catch (OperationCanceledException) { break; }
        }
    });

    var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
    {
        while (!mCts.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await DrainGetAsync(http, path, expectedBytes, mCts.Token);
                sw.Stop();
                latencies.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) { break; }
        }
    }));
    await Task.WhenAll(tasks);
    swTotal.Stop();
    await rssPoll;

    var diagAfter = await GetDiagAsync(http);
    if (diagAfter.WorkingSetBytes > peakRss) peakRss = diagAfter.WorkingSetBytes;
    var sorted = latencies.ToArray();
    Array.Sort(sorted);
    var ops = sorted.Length;
    var elapsedSec = swTotal.Elapsed.TotalSeconds;
    var rps = ops / elapsedSec;
    var mibPerSec = (ops * (double)expectedBytes) / (1024.0 * 1024.0) / elapsedSec;
    var allocPerOp = ops > 0 ? (diagAfter.TotalAllocatedBytes - diagBefore.TotalAllocatedBytes) / (double)ops : 0;

    return new HttpWorkloadResult(pair, server, workload, ops, elapsedSec, rps, mibPerSec,
        Percentile(sorted, 0.50), Percentile(sorted, 0.99), allocPerOp, peakRss,
        diagAfter.Gen0 - diagBefore.Gen0, diagAfter.Gen1 - diagBefore.Gen1, diagAfter.Gen2 - diagBefore.Gen2);
}

static async Task<HttpWorkloadResult> MeasureUploadAsync(
    HttpClient http, Process proc, byte[] payload, int concurrency, int warmupSec, int measureSec, int pair, string server, string workload)
{
    using (var wCts = new CancellationTokenSource(TimeSpan.FromSeconds(warmupSec)))
    {
        var wTasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            while (!wCts.IsCancellationRequested)
            {
                try { await PostUploadAsync(http, payload, wCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }));
        await Task.WhenAll(wTasks);
    }

    var diagBefore = await GetDiagAsync(http);
    var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
    long peakRss = diagBefore.WorkingSetBytes;
    var swTotal = Stopwatch.StartNew();

    using var mCts = new CancellationTokenSource(TimeSpan.FromSeconds(measureSec));
    var rssPoll = Task.Run(async () =>
    {
        while (!mCts.IsCancellationRequested)
        {
            proc.Refresh();
            var ws = proc.WorkingSet64;
            if (ws > peakRss) peakRss = ws;
            try { await Task.Delay(50, mCts.Token); } catch (OperationCanceledException) { break; }
        }
    });

    var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
    {
        while (!mCts.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await PostUploadAsync(http, payload, mCts.Token);
                sw.Stop();
                latencies.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) { break; }
        }
    }));
    await Task.WhenAll(tasks);
    swTotal.Stop();
    await rssPoll;

    var diagAfter = await GetDiagAsync(http);
    if (diagAfter.WorkingSetBytes > peakRss) peakRss = diagAfter.WorkingSetBytes;
    var sorted = latencies.ToArray();
    Array.Sort(sorted);
    var ops = sorted.Length;
    var elapsedSec = swTotal.Elapsed.TotalSeconds;
    var rps = ops / elapsedSec;
    var mibPerSec = (ops * (double)payload.Length) / (1024.0 * 1024.0) / elapsedSec;
    var allocPerOp = ops > 0 ? (diagAfter.TotalAllocatedBytes - diagBefore.TotalAllocatedBytes) / (double)ops : 0;

    return new HttpWorkloadResult(pair, server, workload, ops, elapsedSec, rps, mibPerSec,
        Percentile(sorted, 0.50), Percentile(sorted, 0.99), allocPerOp, peakRss,
        diagAfter.Gen0 - diagBefore.Gen0, diagAfter.Gen1 - diagBefore.Gen1, diagAfter.Gen2 - diagBefore.Gen2);
}

static async Task<S3WorkloadResult> MeasureS3Async(
    string impl, string workload, int pair, long bytesPerOp, int concurrency, int warmupSec, int measureSec, Func<int, Task> op)
{
    int seq = 0;
    using (var wCts = new CancellationTokenSource(TimeSpan.FromSeconds(warmupSec)))
    {
        var wTasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            while (!wCts.IsCancellationRequested)
                await op(Interlocked.Increment(ref seq));
        }));
        await Task.WhenAll(wTasks);
    }

    var allocBefore = GC.GetTotalAllocatedBytes(false);
    var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
    var swTotal = Stopwatch.StartNew();
    using var mCts = new CancellationTokenSource(TimeSpan.FromSeconds(measureSec));
    var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
    {
        while (!mCts.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            await op(Interlocked.Increment(ref seq));
            sw.Stop();
            latencies.Add(sw.Elapsed.TotalMilliseconds);
        }
    }));
    await Task.WhenAll(tasks);
    swTotal.Stop();
    var allocAfter = GC.GetTotalAllocatedBytes(false);
    using var proc = Process.GetCurrentProcess();
    proc.Refresh();

    var sorted = latencies.ToArray();
    Array.Sort(sorted);
    var ops = sorted.Length;
    var elapsedSec = swTotal.Elapsed.TotalSeconds;
    return new S3WorkloadResult(pair, impl, workload, ops, elapsedSec, ops / elapsedSec,
        (ops * (double)bytesPerOp) / (1024.0 * 1024.0) / elapsedSec,
        Percentile(sorted, 0.50), Percentile(sorted, 0.99),
        ops > 0 ? (allocAfter - allocBefore) / (double)ops : 0, proc.WorkingSet64);
}

static async Task<S3WorkloadResult> MeasureS3FixedOpsAsync(
    string impl, string workload, int pair, long bytesPerOp, int warmupOps, int measureOps, Func<int, Task> op)
{
    for (var i = 0; i < warmupOps; i++) await op(i);
    var allocBefore = GC.GetTotalAllocatedBytes(false);
    var latencies = new double[measureOps];
    var swTotal = Stopwatch.StartNew();
    for (var i = 0; i < measureOps; i++)
    {
        var sw = Stopwatch.StartNew();
        await op(i);
        sw.Stop();
        latencies[i] = sw.Elapsed.TotalMilliseconds;
    }
    swTotal.Stop();
    var allocAfter = GC.GetTotalAllocatedBytes(false);
    using var proc = Process.GetCurrentProcess();
    proc.Refresh();
    Array.Sort(latencies);
    var elapsedSec = swTotal.Elapsed.TotalSeconds;
    return new S3WorkloadResult(pair, impl, workload, measureOps, elapsedSec, measureOps / elapsedSec,
        (measureOps * (double)bytesPerOp) / (1024.0 * 1024.0) / elapsedSec,
        Percentile(latencies, 0.50), Percentile(latencies, 0.99),
        (allocAfter - allocBefore) / (double)measureOps, proc.WorkingSet64);
}

static async Task DrainGetAsync(HttpClient http, string url, long expectedBytes, CancellationToken ct = default)
{
    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
    resp.EnsureSuccessStatusCode();
    await using var s = await resp.Content.ReadAsStreamAsync(ct);
    await DrainStreamAsync(s, expectedBytes, ct);
}

static async Task PostUploadAsync(HttpClient http, byte[] payload, CancellationToken ct = default)
{
    using var form = new MultipartFormDataContent();
    var fileContent = new ByteArrayContent(payload);
    fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    form.Add(fileContent, "file", "upload.bin");
    using var resp = await http.PostAsync("/upload", form, ct);
    resp.EnsureSuccessStatusCode();
}

static async Task UploadStreamingAsync(HttpClient http, long bytes)
{
    using var form = new MultipartFormDataContent();
    var streamContent = new StreamContent(new RepeatingStream(bytes), 64 * 1024);
    streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    form.Add(streamContent, "file", "scale.bin");
    using var resp = await http.PostAsync("/upload", form);
    resp.EnsureSuccessStatusCode();
}

static async Task DrainStreamAsync(Stream s, long expectedBytes, CancellationToken ct = default)
{
    var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
    try
    {
        long total = 0;
        int n;
        while ((n = await s.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
            total += n;
        if (total != expectedBytes)
            throw new InvalidOperationException($"Expected {expectedBytes} bytes, got {total}");
    }
    finally
    {
        System.Buffers.ArrayPool<byte>.Shared.Return(buf);
    }
}

static async Task CreateFileAsync(string path, long bytes)
{
    var chunk = new byte[1024 * 1024];
    new Random(7).NextBytes(chunk);
    await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
    long remaining = bytes;
    while (remaining > 0)
    {
        var toWrite = (int)Math.Min(chunk.Length, remaining);
        await fs.WriteAsync(chunk.AsMemory(0, toWrite));
        remaining -= toWrite;
    }
}

static Process StartServer(string exe, string dll, string mode, int port, string localRoot, string publicRoot, string storageRoot)
{
    var psi = new ProcessStartInfo
    {
        FileName = "dotnet",
        Arguments = $"\"{dll}\" --server {mode} --port {port} --local-root \"{localRoot}\" --public-root \"{publicRoot}\" --storage-root \"{storageRoot}\"",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start server");
    return proc;
}

static void StopServer(Process proc)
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

static async Task WaitReadyAsync(HttpClient http)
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
    throw new TimeoutException("Server did not become ready");
}

static async Task<DiagSnapshot> GetDiagAsync(HttpClient http)
{
    var json = await http.GetStringAsync("/_diag");
    return JsonSerializer.Deserialize<DiagSnapshot>(json)!;
}

static int GetFreePort()
{
    using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start();
    return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
}

static double Percentile(double[] sorted, double p)
{
    if (sorted.Length == 0) return 0;
    var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
    return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
}

static void PrintResult(HttpWorkloadResult r)
    => Console.WriteLine($"  P{r.Pair} {r.Server,-8} {r.Workload,-20} {r.MiBPerSec,7:F1} MiB/s ({r.ReqPerSec,6:F1} req/s)  P50={r.P50Ms,6:F2}ms P99={r.P99Ms,6:F2}ms  alloc={r.AllocBytesPerOp / 1024.0,7:F1} KB/op  peakRSS={r.PeakRssBytes / 1024.0 / 1024.0,5:F1} MiB  GC={r.Gen0}/{r.Gen1}/{r.Gen2}");

static void PrintS3Result(S3WorkloadResult r)
    => Console.WriteLine($"  P{r.Pair} {r.Impl,-8} {r.Workload,-14} {r.MiBPerSec,7:F1} MiB/s ({r.OpsPerSec,6:F1} op/s)  P50={r.P50Ms,6:F2}ms P99={r.P99Ms,6:F2}ms  alloc={r.AllocBytesPerOp / 1024.0,7:F1} KB/op  RSS={r.RssBytes / 1024.0 / 1024.0,5:F1} MiB");

static void PrintHttpSummary(List<HttpWorkloadResult> results)
{
    Console.WriteLine("\n=== HTTP Paired Summary (median of paired LaraNet / ASP.NET Core ratios) ===");
    foreach (var wl in results.Select(r => r.Workload).Distinct())
    {
        var pairs = results.Where(r => r.Workload == wl).GroupBy(r => r.Pair).OrderBy(g => g.Key);
        var tRatios = new List<double>();
        var p50Ratios = new List<double>();
        var p99Ratios = new List<double>();
        var allocDeltas = new List<double>();
        foreach (var g in pairs)
        {
            var l = g.First(x => x.Server == "laranet");
            var a = g.First(x => x.Server == "aspnet");
            tRatios.Add(l.MiBPerSec / a.MiBPerSec);
            p50Ratios.Add(l.P50Ms / a.P50Ms);
            p99Ratios.Add(l.P99Ms / a.P99Ms);
            allocDeltas.Add(l.AllocBytesPerOp - a.AllocBytesPerOp);
        }
        Console.WriteLine($"  {wl,-20} throughput={Median(tRatios) * 100:F1}%  P50={Median(p50Ratios):F2}x  P99={Median(p99Ratios):F2}x  allocDelta={Median(allocDeltas) / 1024.0:+0.0;-0.0} KB/op");
    }
}

static void PrintS3Summary(List<S3WorkloadResult> results)
{
    Console.WriteLine("\n=== S3 Paired Summary (median of paired LaraNet S3Disk / AWS SDK ratios) ===");
    Console.WriteLine("  awssdk = direct PutObjectAsync/GetObjectAsync; awsxfer = TransferUtility (16 MiB threshold, 5 MiB parts, 3 in flight)");
    foreach (var wl in results.Select(r => r.Workload).Distinct())
    {
        foreach (var reference in new[] { "awssdk", "awsxfer" })
        {
            var pairs = results.Where(r => r.Workload == wl).GroupBy(r => r.Pair).OrderBy(g => g.Key)
                .Where(g => g.Any(x => x.Impl == reference)).ToList();
            if (pairs.Count == 0)
                continue;
            var tRatios = new List<double>();
            var p50Ratios = new List<double>();
            var p99Ratios = new List<double>();
            var allocDeltas = new List<double>();
            foreach (var g in pairs)
            {
                var l = g.First(x => x.Impl == "laranet");
                var a = g.First(x => x.Impl == reference);
                tRatios.Add(l.MiBPerSec / a.MiBPerSec);
                p50Ratios.Add(l.P50Ms / a.P50Ms);
                p99Ratios.Add(l.P99Ms / a.P99Ms);
                allocDeltas.Add(l.AllocBytesPerOp - a.AllocBytesPerOp);
            }
            Console.WriteLine($"  {wl,-14} vs {reference,-7} throughput={Median(tRatios) * 100:F1}%  P50={Median(p50Ratios):F2}x  P99={Median(p99Ratios):F2}x  allocDelta={Median(allocDeltas) / 1024.0:+0.0;-0.0} KB/op");
        }
    }
}

static double Median(List<double> v)
{
    v.Sort();
    return v[v.Count / 2];
}

// ---------------------------------------------------------------------------
// Types
// ---------------------------------------------------------------------------

public sealed record BenchUploadRequest(IFormFile File) : IFormRequest
{
    public RuleSet Rules() => new() { ["file"] = "required|file" };
}

public sealed class StorageBenchController(IStorageManager storage)
{
    private static long s_seq;

    [Get("/download/{name}")]
    public Task<Response> Download(string name, CancellationToken ct)
        => storage.Disk("local").DownloadAsync(name, ct: ct);

    [Post("/upload")]
    public async Task<Response> Upload([FromBody] BenchUploadRequest payload, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref s_seq) % 32;
        var stored = await payload.File.StoreAsAsync(storage, "uploads", $"u-{id}.bin", "local", ct: ct);
        return Response.Text(stored ?? "", 201);
    }
}

public sealed record DiagSnapshot(long TotalAllocatedBytes, long WorkingSetBytes, long GcHeapBytes, int Gen0, int Gen1, int Gen2, bool IsServerGc);
public sealed record HttpWorkloadResult(int Pair, string Server, string Workload, int Ops, double ElapsedSec, double ReqPerSec, double MiBPerSec, double P50Ms, double P99Ms, double AllocBytesPerOp, long PeakRssBytes, int Gen0, int Gen1, int Gen2);
public sealed record S3WorkloadResult(int Pair, string Impl, string Workload, int Ops, double ElapsedSec, double OpsPerSec, double MiBPerSec, double P50Ms, double P99Ms, double AllocBytesPerOp, long RssBytes);
public sealed record MemoryScaleRow(string Server, string Workload, string SizeLabel, long Bytes, double Ms, long AllocBytes, long PeakRssBytes, long GcHeapBytes);

public sealed class RepeatingStream(long length) : Stream
{
    private long _pos;
    private readonly byte[] _pattern = CreatePattern();
    private static byte[] CreatePattern() { var b = new byte[64 * 1024]; new Random(99).NextBytes(b); return b; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _pos; set => _pos = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        var rem = length - _pos;
        if (rem <= 0) return 0;
        var toRead = (int)Math.Min(buffer.Length, rem);
        int written = 0;
        while (written < toRead)
        {
            var chunk = Math.Min(_pattern.Length, toRead - written);
            _pattern.AsSpan(0, chunk).CopyTo(buffer.Slice(written, chunk));
            written += chunk;
        }
        _pos += toRead;
        return toRead;
    }
    public override long Seek(long offset, SeekOrigin origin)
    {
        _pos = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, SeekOrigin.End => length + offset, _ => _pos };
        return _pos;
    }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
