using System.Net;
using System.Runtime.InteropServices;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LaraNet.Core.Hosting;

public static class ServerBootstrap
{
    public static async Task RunAsync(IHttpKernel kernel, int port = 8080, CancellationToken cancellationToken = default)
    {
        var serverOptions = new KestrelServerOptions();
        serverOptions.Listen(IPAddress.Any, port);

        var transportFactory = new SocketTransportFactory(
            Options.Create(new SocketTransportOptions()),
            NullLoggerFactory.Instance);

        using var server = new KestrelServer(
            Options.Create(serverOptions),
            transportFactory,
            NullLoggerFactory.Instance);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });
        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });

        var application = new FrameworkHttpApplication(kernel);
        await server.StartAsync(application, CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine($"LaraNet PoC running on http://localhost:{port} (Press Ctrl+C to stop)");

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cts.Token.Register(() => tcs.TrySetResult());
        await tcs.Task.ConfigureAwait(false);

        Console.WriteLine("Shutting down Kestrel...");
        await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
