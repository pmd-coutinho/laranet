using System.Net;
using System.Runtime.InteropServices;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LaraNet.Core.Hosting;

public static class ServerBootstrap
{
    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(10);

    public static Task RunAsync(IHttpKernel kernel, int port = 8080, CancellationToken cancellationToken = default)
        => RunAsync(kernel, port, hostedServices: [], cancellationToken);

    public static async Task RunAsync(
        IHttpKernel kernel,
        int port,
        IEnumerable<IHostedService> hostedServices,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var services = hostedServices as IHostedService[] ?? hostedServices.ToArray();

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
        Console.WriteLine($"LaraNet listening on all interfaces, port {port}: http://localhost:{port} (Press Ctrl+C to stop)");

        var started = new List<IHostedService>(services.Length);
        Exception? startError = null;
        try
        {
            foreach (var service in services)
            {
                if (cts.IsCancellationRequested)
                    break;

                // BackgroundService links its lifetime to this token. Detach after
                // startup so shutdown reaches each worker via StopAsync, in order.
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                await service.StartAsync(startup.Token).ConfigureAwait(false);
                started.Add(service);
            }

            if (!cts.IsCancellationRequested)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = cts.Token.Register(() => tcs.TrySetResult());
                await tcs.Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Normal shutdown requested during startup.
        }
        catch (Exception ex)
        {
            startError = ex;
            throw;
        }
        finally
        {
            Console.WriteLine("Shutting down Kestrel...");
            using var stopCts = new CancellationTokenSource(DefaultShutdownTimeout);
            List<Exception>? stopErrors = null;

            try
            {
                await server.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (stopErrors ??= []).Add(ex);
            }

            for (var i = started.Count - 1; i >= 0; i--)
            {
                try
                {
                    await started[i].StopAsync(stopCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (stopErrors ??= []).Add(ex);
                }
            }

            if (startError is null)
            {
                if (stopErrors is { Count: 1 })
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopErrors[0]).Throw();
                if (stopErrors is { Count: > 1 })
                    throw new AggregateException("One or more errors occurred while stopping hosted services.", stopErrors);
            }
        }
    }
}
