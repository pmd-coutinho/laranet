using System.Net;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// Runs a <see cref="BroadcastServer"/> on its own Kestrel listener, without the app's kernel: the equivalent of
/// <c>php artisan reverb:start</c>. Every request goes to the server's routes; anything else is 404 <c>Not found.</c>.
/// </summary>
public sealed class BroadcastServerHost : IAsyncDisposable
{
    private KestrelServer? _kestrel;

    public BroadcastServerHost(BroadcastServer server) => Server = server;

    public BroadcastServer Server { get; }

    /// <summary>The port the host listens on, once started.</summary>
    public int Port { get; private set; }

    /// <summary>Starts listening on <paramref name="address"/>:<paramref name="port"/> (0 picks a free port).</summary>
    public async Task StartAsync(int port, IPAddress? address = null, CancellationToken cancellationToken = default)
    {
        await Server.StartAsync(cancellationToken).ConfigureAwait(false);
        var options = new KestrelServerOptions();
        options.Listen(address ?? IPAddress.Any, port);
        // Reverb bounds the whole HTTP request; Kestrel bounds the headers and the server bounds the body.
        options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
        options.AddServerHeader = false;
        var transport = new SocketTransportFactory(Microsoft.Extensions.Options.Options.Create(new SocketTransportOptions()), NullLoggerFactory.Instance);
        _kestrel = new KestrelServer(Microsoft.Extensions.Options.Options.Create(options), transport, NullLoggerFactory.Instance);
        await _kestrel.StartAsync(new Application(Server), cancellationToken).ConfigureAwait(false);
        var addresses = _kestrel.Features.Get<IServerAddressesFeature>()?.Addresses;
        Port = port;
        if (port == 0 && addresses is not null)
        {
            foreach (var bound in addresses)
            {
                if (Uri.TryCreate(bound, UriKind.Absolute, out var uri))
                    Port = uri.Port;
            }
        }
    }

    /// <summary>Closes every socket (1001), leaves the cluster and stops listening.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await Server.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_kestrel is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _kestrel.StopAsync(timeout.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _kestrel?.Dispose();
        await Server.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Application(BroadcastServer server) : IHttpApplication<DefaultHttpContext>
    {
        public DefaultHttpContext CreateContext(IFeatureCollection contextFeatures)
        {
            if (contextFeatures is IHostContextContainer<DefaultHttpContext> { HostContext: { } context })
            {
                context.Initialize(contextFeatures);
                return context;
            }
            var created = new DefaultHttpContext(contextFeatures);
            if (contextFeatures is IHostContextContainer<DefaultHttpContext> container)
                container.HostContext = created;
            return created;
        }

        public async Task ProcessRequestAsync(DefaultHttpContext context)
        {
            if (!await server.HandleHttpAsync(context).ConfigureAwait(false))
            {
                context.Response.StatusCode = 404;
                context.Response.ContentLength = 10;
                await context.Response.Body.WriteAsync("Not found."u8.ToArray()).ConfigureAwait(false);
            }
        }

        public void DisposeContext(DefaultHttpContext context, Exception? exception) => context.Uninitialize();
    }
}

/// <summary>Starts and stops an in-process <see cref="BroadcastServer"/> with the app (<c>Application.WithWorker</c>).</summary>
public sealed class BroadcastServerService(BroadcastServer server) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => server.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => server.StopAsync(cancellationToken);
}

/// <summary>Mounts the websocket server and its HTTP API on the app's own router and port.</summary>
public static class BroadcastServerRouting
{
    /// <summary>
    /// Maps <c>GET {path}/app/{key}</c> (the websocket) and the <c>{path}/apps/{id}/...</c> HTTP API to
    /// <paramref name="server"/>, outside the web group (no session or CSRF). Register
    /// <see cref="BroadcastServerService"/> as a worker so the server starts and stops with the app.
    /// </summary>
    public static IRouter MapBroadcastServer(this IRouter router, BroadcastServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return Map(router, server.Options.NormalizedPath, _ => server);
    }

    /// <summary>
    /// Maps the server registered with <c>services.AddBroadcastServer(...)</c>, resolved per request, under
    /// <paramref name="path"/> (its <see cref="BroadcastServerOptions.Path"/>).
    /// </summary>
    public static IRouter MapBroadcastServer(this IRouter router, string path = "")
        => Map(router, path.TrimEnd('/'), static services => (BroadcastServer)(services.GetService(typeof(BroadcastServer))
            ?? throw new InvalidOperationException("The broadcast server is not registered: call services.AddBroadcastServer(...).")));

    private static IRouter Map(IRouter router, string prefix, Func<IServiceProvider, BroadcastServer> resolve)
    {
        ArgumentNullException.ThrowIfNull(router);
        RouteHandler handler = (services, request) => ValueTask.FromResult(Response.Custom(200, string.Empty, async (response, _) =>
        {
            if (!await resolve(services).HandleHttpAsync(response.HttpContext).ConfigureAwait(false))
                response.StatusCode = 404;
        }));
        router.Map("GET", prefix + "/app/{appKey}", handler);
        router.Map("POST", prefix + "/apps/{appId}/events", handler);
        router.Map("POST", prefix + "/apps/{appId}/batch_events", handler);
        router.Map("GET", prefix + "/apps/{appId}/connections", handler);
        router.Map("GET", prefix + "/apps/{appId}/channels", handler);
        router.Map("GET", prefix + "/apps/{appId}/channels/{channel}", handler);
        router.Map("GET", prefix + "/apps/{appId}/channels/{channel}/users", handler);
        router.Map("POST", prefix + "/apps/{appId}/users/{userId}/terminate_connections", handler);
        return router;
    }
}
