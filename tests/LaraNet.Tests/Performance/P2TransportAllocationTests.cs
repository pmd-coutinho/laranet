using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.Hosting;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// P2 transport allocation regression tests for raw Kestrel hosting (<see cref="ServerBootstrap"/>).
/// Measures process-wide allocations (<see cref="GC.GetTotalAllocatedBytes(bool)"/>) over real Kestrel sockets
/// in Release builds, taking the minimum of warmed-up rounds so one-time pool growth or JIT tier-up does not count.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P2TransportAllocationTests(ITestOutputHelper output)
{
    private const int PayloadBytes = 4 * 1024 * 1024; // 4 MiB, matching upload-local-4m
    private const int UploadConcurrency = 8;
    private const int UploadsPerWorker = 2; // 16 uploads per round
    private const int GetIterations = 64;
    private const int Rounds = 3;

    [ReleaseOnlyFact]
    public async Task ServerBootstrap_MultipartUpload_And_PlainGet_Allocations_Are_Bounded()
    {
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            using var app = Application.Configure()
                .WithRoutes(r => r.Map(router =>
                {
                    router.Get("/ping", static (_, _) => ValueTask.FromResult(Response.Text("pong")));
                    router.Post("/upload", static async (_, req) =>
                    {
                        var form = await FormBinding.TryReadAsync(req).ConfigureAwait(false);
                        var file = form?.Files["file"];
                        if (file is null || file.Length != PayloadBytes)
                            return Response.Text("bad", 422);

                        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                        try
                        {
                            long total = 0;
                            await using var stream = file.OpenReadStream();
                            int n;
                            while ((n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), req.Aborted).ConfigureAwait(false)) > 0)
                                total += n;
                            return Response.Text(total.ToString());
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    });
                }))
                .Build();

            var port = ReserveFreePort();
            var ready = new ReadyHostedService();
            using var serverCts = new CancellationTokenSource();
            var serverTask = ServerBootstrap.RunAsync(app.Kernel, port, [ready], serverCts.Token);

            try
            {
                await ready.Started.WaitAsync(TimeSpan.FromSeconds(10));

                using var handler = new SocketsHttpHandler
                {
                    MaxConnectionsPerServer = UploadConcurrency * 2,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                };
                using var http = new HttpClient(handler)
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                    Timeout = TimeSpan.FromSeconds(30),
                };

                var payload = new byte[PayloadBytes];
                new Random(42).NextBytes(payload);

                // Warm up both endpoints so connections, JIT tier-up and Kestrel's pinned block pool settle.
                for (var i = 0; i < 32; i++)
                    await GetPingAsync(http);
                await RunConcurrentUploadsAsync(http, payload, UploadConcurrency, uploadsPerWorker: 2);

                // Measure plain GET over real Kestrel sockets.
                var bestGetPerOp = long.MaxValue;
                for (var round = 0; round < Rounds; round++)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    for (var i = 0; i < GetIterations; i++)
                        await GetPingAsync(http);
                    var perOp = (GC.GetTotalAllocatedBytes(precise: true) - before) / GetIterations;
                    bestGetPerOp = Math.Min(bestGetPerOp, perOp);
                }

                // Measure 8-way concurrent 4 MiB multipart uploads over real Kestrel sockets.
                const int totalUploadsPerRound = UploadConcurrency * UploadsPerWorker;
                var bestUploadPerOp = long.MaxValue;
                for (var round = 0; round < Rounds; round++)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    await RunConcurrentUploadsAsync(http, payload, UploadConcurrency, UploadsPerWorker);
                    var perOp = (GC.GetTotalAllocatedBytes(precise: true) - before) / totalUploadsPerRound;
                    bestUploadPerOp = Math.Min(bestUploadPerOp, perOp);
                }

                output.WriteLine($"P2 Kestrel GET /ping: {bestGetPerOp:N0} B/op");
                output.WriteLine($"P2 Kestrel POST /upload (4 MiB, c={UploadConcurrency}): {bestUploadPerOp:N0} B/op ({bestUploadPerOp / 1024.0:F1} KB/op)");

                // Before the pinned block memory pool fix on this harness:
                //   GET /ping: 3,576 B/op; POST /upload (4 MiB, c=8): 379,199 B/op (370.3 KB/op).
                // After wiring UseSockets() + UseKestrelCore():
                //   GET /ping: 3,552 B/op; POST /upload (4 MiB, c=8): 115,671 B/op (113.0 KB/op).
                Assert.True(bestGetPerOp <= 10 * 1024, $"Plain GET allocated {bestGetPerOp:N0} B/op, exceeding 10 KiB bound.");
                Assert.True(bestUploadPerOp <= 220 * 1024, $"4 MiB multipart upload allocated {bestUploadPerOp:N0} B/op ({bestUploadPerOp / 1024.0:F1} KB/op), exceeding 220 KiB bound.");
            }
            finally
            {
                serverCts.Cancel();
                await serverTask.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }

    private static async Task GetPingAsync(HttpClient http)
    {
        using var resp = await http.GetAsync("/ping");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal("pong", body);
    }

    private static Task RunConcurrentUploadsAsync(HttpClient http, byte[] payload, int concurrency, int uploadsPerWorker)
    {
        var tasks = new Task[concurrency];
        for (var w = 0; w < concurrency; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                for (var i = 0; i < uploadsPerWorker; i++)
                {
                    using var form = new MultipartFormDataContent();
                    var fileContent = new ByteArrayContent(payload);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    form.Add(fileContent, "file", "upload.bin");
                    using var resp = await http.PostAsync("/upload", form);
                    Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                    var body = await resp.Content.ReadAsStringAsync();
                    Assert.Equal(PayloadBytes.ToString(), body);
                }
            });
        }
        return Task.WhenAll(tasks);
    }

    private static int ReserveFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class ReadyHostedService : IHostedService
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
