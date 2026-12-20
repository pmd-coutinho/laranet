using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LaraNet.Data.Events;

/// <summary>
/// EF Core <see cref="IMaterializationInterceptor"/> that dispatches <see cref="ModelHydrated"/> through
/// <see cref="IEventDispatcher"/>. Short-circuits with zero allocations when no listener is registered.
/// </summary>
public sealed class ModelHydrationInterceptor(IEventDispatcher events) : IMaterializationInterceptor
{
    private readonly IEventDispatcher _events = events ?? throw new ArgumentNullException(nameof(events));

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (!_events.HasListeners<ModelHydrated>())
            return entity;

        var type = entity.GetType();
        try
        {
            _events.Dispatch(new ModelHydrated(type, type.FullName ?? type.Name));
        }
        catch
        {
            // Observability must never break entity materialization.
        }

        return entity;
    }
}
