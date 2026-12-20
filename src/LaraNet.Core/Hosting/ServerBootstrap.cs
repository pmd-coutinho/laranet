using System.Net;
using System.Runtime.InteropServices;
using LaraNet.Core.Http;
using Microsoft.Extensions.Hosting;

namespace LaraNet.Core.Hosting;

public static class ServerBootstrap
{
    public static Task RunAsync(IHttpKernel kernel, int port = 8080, CancellationToken cancellationToken = default)
        => RunAsync(kernel, port, hostedServices: [], options: null, cancellationToken);

    public static Task RunAsync(
        IHttpKernel kernel,
        int port,
        IEnumerable<IHostedService> hostedServices,
        CancellationToken cancellationToken = default)
        => RunAsync(kernel, port, hostedServices, options: null, cancellationToken);

    public static async Task RunAsync(
        IHttpKernel kernel,
        int port,
        IEnumerable<IHostedService> hostedServices,
        ServerOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var opts = options ?? new ServerOptions();
        var bindAddress = opts.BindAddress ?? IPAddress.Any;
        var shutdownTimeout = opts.ShutdownTimeout > TimeSpan.Zero ? opts.ShutdownTimeout : ServerOptions.DefaultShutdownTimeout;
        var services = hostedServices as IHostedService[] ?? hostedServices.ToArray();

        await using var kestrel = KestrelHostFactory.Create(k => k.Listen(bindAddress, port));
        var server = kestrel.Server;

        KestrelServerHandle? diagnosticsKestrel = null;
        if (opts.DiagnosticsPort is { } diagPort && opts.DiagnosticsKernel is not null)
            diagnosticsKestrel = KestrelHostFactory.Create(k => k.Listen(IPAddress.Loopback, diagPort));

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
        var started = new List<IHostedService>(services.Length);
        var diagnosticsStarted = false;
        Exception? startError = null;
        try
        {
            await server.StartAsync(application, CancellationToken.None).ConfigureAwait(false);
            var bindDisplay = IPAddress.Any.Equals(bindAddress) ? "all interfaces" : bindAddress.ToString();
            Console.WriteLine($"LaraNet listening on {bindDisplay}, port {port}: http://localhost:{port} (Press Ctrl+C to stop)");

            if (diagnosticsKestrel is not null && opts.DiagnosticsKernel is not null)
            {
                await diagnosticsKestrel.Server.StartAsync(new FrameworkHttpApplication(opts.DiagnosticsKernel), CancellationToken.None).ConfigureAwait(false);
                diagnosticsStarted = true;
                Console.WriteLine($"LaraNet diagnostics listening on 127.0.0.1:{opts.DiagnosticsPort}");
            }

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
            using var stopCts = new CancellationTokenSource(shutdownTimeout);
            List<Exception>? stopErrors = null;

            try
            {
                await server.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (stopErrors ??= []).Add(ex);
            }

            if (diagnosticsKestrel is not null)
            {
                if (diagnosticsStarted)
                {
                    try
                    {
                        await diagnosticsKestrel.Server.StopAsync(stopCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        (stopErrors ??= []).Add(ex);
                    }
                }
                await diagnosticsKestrel.DisposeAsync().ConfigureAwait(false);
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
