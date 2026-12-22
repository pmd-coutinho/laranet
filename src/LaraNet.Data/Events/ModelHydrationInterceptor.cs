using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Events;

/// <summary>
/// EF Core <see cref="IMaterializationInterceptor"/> that dispatches <see cref="ModelHydrated"/> through
/// <see cref="IEventDispatcher"/>. Short-circuits with zero allocations when no listener is registered.
/// </summary>
/// <remarks>
/// EF Core keys its internal service provider on materialization interceptors, so an application that adds a new instance
/// to options built per scope gets a new internal provider per request and, after 20, <c>ManyServiceProvidersCreatedWarning</c>.
/// <see cref="LaraNetDataServiceCollectionExtensions.AddLaraNetObservability"/> therefore attaches one process-wide instance
/// that finds each context's dispatcher in its options; construct an instance yourself only for options built once.
/// </remarks>
public sealed class ModelHydrationInterceptor : IMaterializationInterceptor
{
    /// <summary>The process-wide instance that reads the dispatcher from each context's options.</summary>
    internal static readonly ModelHydrationInterceptor PerContext = new();

    private readonly IEventDispatcher? _events;

    public ModelHydrationInterceptor(IEventDispatcher events) =>
        _events = events ?? throw new ArgumentNullException(nameof(events));

    private ModelHydrationInterceptor()
    {
    }

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        var events = _events ?? ObservabilityOptionsExtension.Events(materializationData.Context);
        if (events is null || !events.HasListeners<ModelHydrated>())
            return entity;

        var type = entity.GetType();
        try
        {
            events.Dispatch(new ModelHydrated(type, type.FullName ?? type.Name));
        }
        catch
        {
            // Observability must never break entity materialization.
        }

        return entity;
    }
}

/// <summary>
/// Carries the application's <see cref="IEventDispatcher"/> in a context's options for
/// <see cref="ModelHydrationInterceptor.PerContext"/>. It registers no services and never asks EF Core for a different
/// internal service provider, so contexts of different applications still share one.
/// </summary>
internal sealed class ObservabilityOptionsExtension(IEventDispatcher events) : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public IEventDispatcher Dispatcher { get; } = events;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
    }

    public void Validate(IDbContextOptions options)
    {
    }

    public static IEventDispatcher? Events(DbContext context) =>
        context.GetService<IDbContextOptions>().FindExtension<ObservabilityOptionsExtension>()?.Dispatcher;

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
        }
    }
}
