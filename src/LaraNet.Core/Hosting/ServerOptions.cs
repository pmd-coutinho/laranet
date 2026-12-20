using System.Net;
using LaraNet.Core.Http;

namespace LaraNet.Core.Hosting;

/// <summary>
/// Options controlling how <see cref="ServerBootstrap"/> binds sockets, drains on shutdown,
/// and optionally hosts a separate loopback-only diagnostics/health listener.
/// </summary>
public sealed class ServerOptions
{
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Address the main HTTP listener binds to. Defaults to <see cref="IPAddress.Any"/>.</summary>
    public IPAddress BindAddress { get; set; } = IPAddress.Any;

    /// <summary>Maximum time allowed to drain HTTP connections and stop hosted services on SIGTERM/SIGINT.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = DefaultShutdownTimeout;

    /// <summary>
    /// Optional port for a separate diagnostics/health listener, always bound strictly to
    /// <see cref="IPAddress.Loopback"/> (<c>127.0.0.1</c>). Ignored unless <see cref="DiagnosticsKernel"/> is also set.
    /// </summary>
    public int? DiagnosticsPort { get; set; }

    /// <summary>HTTP kernel served exclusively on <see cref="DiagnosticsPort"/> over loopback.</summary>
    public IHttpKernel? DiagnosticsKernel { get; set; }
}
