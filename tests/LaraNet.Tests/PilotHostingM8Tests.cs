using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace LaraNet.Tests;

public sealed class PilotHostingM8Tests
{
    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task DiagnosticsListenerServesLoopbackOnlyAndIsolatesPublicPort()
    {
        var mainPort = GetFreePort();
        var diagPort = GetFreePort();

        var mainApp = Application.Configure()
            .WithRoutes(routes => routes.Map(r => r.Get("/hello", (_, _) => ValueTask.FromResult(Response.Text("ok")))))
            .Build();

        var diagApp = Application.Configure()
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/health", (_, _) => ValueTask.FromResult(Response.Text("healthy")));
                r.Get("/_diagnostics/metrics", (_, _) => ValueTask.FromResult(Response.Text("metrics-ok")));
            }))
            .Build();

        using var cts = new CancellationTokenSource();
        var options = new ServerOptions
        {
            BindAddress = IPAddress.Loopback,
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            DiagnosticsPort = diagPort,
            DiagnosticsKernel = diagApp.Kernel,
        };

        var serverTask = mainApp.RunAsync(mainPort, options, cts.Token);
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

            var mainResp = await RetryGetAsync(client, $"http://127.0.0.1:{mainPort}/hello");
            Assert.Equal(HttpStatusCode.OK, mainResp.StatusCode);
            Assert.Equal("ok", await mainResp.Content.ReadAsStringAsync());

            // Diagnostics route must NOT be reachable on the public port.
            var mainDiag = await client.GetAsync($"http://127.0.0.1:{mainPort}/_diagnostics/metrics");
            Assert.Equal(HttpStatusCode.NotFound, mainDiag.StatusCode);

            // Diagnostics routes MUST be reachable on the loopback diagnostics port.
            var diagHealth = await client.GetAsync($"http://127.0.0.1:{diagPort}/health");
            Assert.Equal(HttpStatusCode.OK, diagHealth.StatusCode);
            Assert.Equal("healthy", await diagHealth.Content.ReadAsStringAsync());

            var diagMetrics = await client.GetAsync($"http://127.0.0.1:{diagPort}/_diagnostics/metrics");
            Assert.Equal(HttpStatusCode.OK, diagMetrics.StatusCode);
            Assert.Equal("metrics-ok", await diagMetrics.Content.ReadAsStringAsync());
        }
        finally
        {
            cts.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task CustomShutdownTimeoutIsRespectedWhenStoppingHostedServices()
    {
        var port = GetFreePort();
        var observedCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new BlockingStopService(observedCancel);

        var app = Application.Configure()
            .WithRoutes(routes => routes.Map(r => r.Get("/ping", (_, _) => ValueTask.FromResult(Response.Text("pong")))))
            .Build();

        using var cts = new CancellationTokenSource();
        var options = new ServerOptions
        {
            BindAddress = IPAddress.Loopback,
            ShutdownTimeout = TimeSpan.FromMilliseconds(200),
        };

        var serverTask = ServerBootstrap.RunAsync(app.Kernel, port, [worker], options, cts.Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var resp = await RetryGetAsync(client, $"http://127.0.0.1:{port}/ping");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        cts.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await observedCancel.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task PrimaryBindFailureWithDiagnosticsConfiguredDoesNotThrowSecondaryStopError()
    {
        // Occupy a loopback port so primary server.StartAsync fails before diagnosticsKestrel starts.
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var diagPort = GetFreePort();

        var mainApp = Application.Configure()
            .WithRoutes(routes => routes.Map(r => r.Get("/ping", (_, _) => ValueTask.FromResult(Response.Text("pong")))))
            .Build();
        var diagApp = Application.Configure()
            .WithRoutes(routes => routes.Map(r => r.Get("/health", (_, _) => ValueTask.FromResult(Response.Text("ok")))))
            .Build();

        var options = new ServerOptions
        {
            BindAddress = IPAddress.Loopback,
            ShutdownTimeout = TimeSpan.FromSeconds(2),
            DiagnosticsPort = diagPort,
            DiagnosticsKernel = diagApp.Kernel,
        };

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            mainApp.RunAsync(occupiedPort, options, CancellationToken.None));
        // Must surface the bind failure itself, never an AggregateException from stopping an unstarted diagnostics listener.
        Assert.IsNotType<AggregateException>(ex);
    }

    [Fact]
    public async Task ProductionPublishingAppHidesDiagnosticsOnPublicPortWhenDiagnosticsPortUnset()
    {
        var port = GetFreePort();
        var appDll = Path.Combine(AppContext.BaseDirectory, "Publishing.App.dll");
        Assert.True(File.Exists(appDll), $"Publishing.App assembly not found at {appDll}");

        var psi = new ProcessStartInfo("dotnet", $"\"{appDll}\" --port {port} --bind-address 127.0.0.1")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["APP_ENV"] = "production";
        psi.Environment["APP_DEBUG"] = "false";
        psi.Environment["APP_KEY"] = "base64:" + Convert.ToBase64String(new byte[32]);
        psi.Environment["LARANET_METRICS"] = "1";
        psi.Environment.Remove("LARANET_DIAGNOSTICS_PORT");
        psi.Environment.Remove("LARANET_CONNECTION_STRING");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Publishing.App");
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            // Public app route is up.
            var apiResp = await RetryGetAsync(client, $"http://127.0.0.1:{port}/");
            Assert.Equal(HttpStatusCode.OK, apiResp.StatusCode);

            // All diagnostics, health, and metrics routes MUST return 404 on the public port in production.
            foreach (var path in new[] { "/health", "/_diagnostics/metrics", "/_diagnostics/gc", "/_diagnostics/db" })
            {
                var resp = await client.GetAsync($"http://127.0.0.1:{port}{path}");
                Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            }
        }
        finally
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync();
            }
        }
    }

    private static async Task<HttpResponseMessage> RetryGetAsync(HttpClient client, string url)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                return await client.GetAsync(url);
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(25);
            }
        }
        throw last ?? new TimeoutException($"Timed out waiting for {url}");
    }

    private sealed class BlockingStopService(TaskCompletionSource<bool> cancelled) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                cancelled.TrySetResult(false);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult(true);
            }
        }
    }
}
