using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LaraNet.Core.Hosting;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// Counts process-wide <see cref="DiagnosticListener"/>s, so nothing else may create one while it runs.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class KestrelDiagnosticsCollection
{
    public const string Name = "KestrelDiagnostics";
}

[Collection(KestrelDiagnosticsCollection.Name)]
public sealed class KestrelHostFactoryTests
{
    [Fact]
    public async Task Connections_RentFromKestrelsPinnedBlockPool()
    {
        string? poolType = null;
        await using var kestrel = KestrelHostFactory.Create(o => o.Listen(IPAddress.Loopback, 0));
        await kestrel.Server.StartAsync(new App(ctx =>
        {
            poolType = ctx.Features.Get<IMemoryPoolFeature>()?.MemoryPool.GetType().Name;
            return Task.CompletedTask;
        }), CancellationToken.None);

        using var http = new HttpClient();
        using var resp = await http.GetAsync(AddressOf(kestrel.Server));
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);

        // MemoryPool<byte>.Shared (ArrayMemoryPool, over the shared array pool) is what the transport fell back to.
        Assert.Equal("PinnedBlockMemoryPool", poolType);
        await kestrel.Server.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Server_PublishesNoDiagnosticListener()
    {
        var published = new List<string>();
        var observer = new ListenerObserver(published);
        using var subscription = DiagnosticListener.AllListeners.Subscribe(observer);
        lock (published)
            published.Clear(); // Subscribe replays the listeners that already exist.

        await using (var kestrel = KestrelHostFactory.Create(o => o.Listen(IPAddress.Loopback, 0)))
        {
            await kestrel.Server.StartAsync(new App(_ => Task.CompletedTask), CancellationToken.None);
            using var http = new HttpClient();
            using var resp = await http.GetAsync(AddressOf(kestrel.Server));
            await kestrel.Server.StopAsync(CancellationToken.None);
        }

        // HttpClient's own listener (HttpHandlerDiagnosticListener) may appear the first time a client is made.
        lock (published)
            Assert.DoesNotContain("Microsoft.AspNetCore", published);
    }

    [Fact]
    public async Task OwnOptions_StillApply()
    {
        await using var kestrel = KestrelHostFactory.Create(o =>
        {
            o.Listen(IPAddress.Loopback, 0);
            o.AddServerHeader = false;
            o.Limits.MaxRequestHeadersTotalSize = 4 * 1024;
        });
        await kestrel.Server.StartAsync(new App(_ => Task.CompletedTask), CancellationToken.None);

        using var http = new HttpClient();
        using (var ok = await http.GetAsync(AddressOf(kestrel.Server)))
            Assert.Empty(ok.Headers.Server);

        using var big = new HttpRequestMessage(HttpMethod.Get, AddressOf(kestrel.Server));
        big.Headers.Add("X-Big", new string('a', 8 * 1024));
        using var rejected = await http.SendAsync(big);
        Assert.Equal(HttpStatusCode.RequestHeaderFieldsTooLarge, rejected.StatusCode);
        await kestrel.Server.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Handle_DisposesAfterFailedStart_AndTwice()
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var port = ((IPEndPoint)taken.LocalEndpoint).Port;

        var kestrel = KestrelHostFactory.Create(o => o.Listen(IPAddress.Loopback, port));
        await Assert.ThrowsAsync<IOException>(() => kestrel.Server.StartAsync(new App(_ => Task.CompletedTask), CancellationToken.None));
        await kestrel.DisposeAsync();
        await kestrel.DisposeAsync();
        kestrel.Dispose();

        var started = KestrelHostFactory.Create(o => o.Listen(IPAddress.Loopback, 0));
        await started.Server.StartAsync(new App(_ => Task.CompletedTask), CancellationToken.None);
        started.Dispose(); // Synchronous dispose of a running server stops it.
        await started.DisposeAsync();
    }

    private static string AddressOf(IServer server)
        => server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    private sealed class ListenerObserver(List<string> published) : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener value)
        {
            lock (published)
                published.Add(value.Name);
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }

    private sealed class App(Func<HttpContext, Task> handle) : IHttpApplication<HttpContext>
    {
        public HttpContext CreateContext(IFeatureCollection contextFeatures) => new DefaultHttpContext(contextFeatures);

        public async Task ProcessRequestAsync(HttpContext context)
        {
            context.Response.StatusCode = 204;
            await handle(context);
        }

        public void DisposeContext(HttpContext context, Exception? exception)
        {
        }
    }
}
