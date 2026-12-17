using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LaraNet.Core.Hosting;

/// <summary>
/// Builds a raw Kestrel <see cref="IServer"/> through ASP.NET Core's public <c>UseSockets()</c> and
/// <c>UseKestrelCore()</c> registrations so <c>SocketTransportFactory</c> receives Kestrel's
/// <c>PinnedBlockMemoryPoolFactory</c> (4 KiB POH-pinned blocks) and registers its heartbeat eviction handler,
/// instead of falling back to <see cref="System.Buffers.MemoryPool{T}.Shared"/>.
/// </summary>
/// <remarks>
/// In ASP.NET Core 10 the transport's memory pool factory (<c>SocketTransportOptions.MemoryPoolFactory</c>) is internal,
/// and the public <c>SocketTransportFactory</c> and <c>KestrelServer</c> constructors take no pool. The only supported way
/// to set it is the public <see cref="Microsoft.AspNetCore.Connections.IMemoryPoolFactory{T}"/> service that
/// <c>UseSockets()</c> reads from DI, so this builds the same small container ASP.NET Core's own hosting builds. Nothing
/// here reads configuration or the environment: no <c>IConfiguration</c> is registered, and the builder ignores settings.
/// </remarks>
internal static class KestrelHostFactory
{
    internal static KestrelServerHandle Create(Action<KestrelServerOptions> configureOptions)
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        // KestrelServerImpl requires a DiagnosticSource. A DiagnosticListener would join DiagnosticListener.AllListeners,
        // so a process-wide subscriber (an APM agent, OpenTelemetry) would start receiving Kestrel's events. The public
        // KestrelServer constructor passed none, and this keeps it that way.
        services.AddSingleton<DiagnosticSource>(DisabledDiagnosticSource.Instance);

        IWebHostBuilder builder = new MinimalWebHostBuilder(services);
        builder.UseSockets();
        builder.UseKestrelCore();
        services.Configure(configureOptions);

        var provider = services.BuildServiceProvider();
        try
        {
            var server = provider.GetRequiredService<IServer>();
            return new KestrelServerHandle(provider, server);
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    private sealed class DisabledDiagnosticSource : DiagnosticSource
    {
        internal static readonly DisabledDiagnosticSource Instance = new();

        public override bool IsEnabled(string name) => false;

        // Matches the base's annotation (IL2046). Kestrel calls Write only after IsEnabled, which is always false.
        [RequiresUnreferencedCode("DiagnosticSource.Write reflects over the payload; this one is never enabled.")]
        public override void Write(string name, object? value)
        {
        }
    }

    private sealed class MinimalWebHostBuilder(IServiceCollection services) : IWebHostBuilder
    {
#pragma warning disable ASPDEPR008 // UseSockets/UseKestrelCore only extend IWebHostBuilder; Build() is never called.
        public IWebHost Build() => throw new NotSupportedException();
#pragma warning restore ASPDEPR008

        public IWebHostBuilder ConfigureAppConfiguration(Action<WebHostBuilderContext, IConfigurationBuilder> configureDelegate)
            => this;

        public IWebHostBuilder ConfigureServices(Action<IServiceCollection> configureServices)
        {
            configureServices(services);
            return this;
        }

        public IWebHostBuilder ConfigureServices(Action<WebHostBuilderContext, IServiceCollection> configureServices)
        {
            configureServices(new WebHostBuilderContext(), services);
            return this;
        }

        public string? GetSetting(string key) => null;

        public IWebHostBuilder UseSetting(string key, string? value) => this;
    }
}

internal sealed class KestrelServerHandle : IAsyncDisposable, IDisposable
{
    private readonly ServiceProvider _services;

    internal KestrelServerHandle(ServiceProvider services, IServer server)
    {
        _services = services;
        Server = server;
    }

    internal IServer Server { get; }

    public void Dispose() => _services.Dispose();

    public ValueTask DisposeAsync() => _services.DisposeAsync();
}
