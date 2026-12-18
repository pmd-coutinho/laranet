using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Keeps EF Core's cascade from running before a soft delete (M23). EF cascades a delete to the tracked dependents as
/// soon as <c>Remove</c> is called (<see cref="CascadeTiming.Immediate"/>), before <see cref="EloquentInterceptor"/>
/// can turn the delete into an update. For a model with soft deletes, this interceptor moves the context's
/// <see cref="ChangeTracker.CascadeDeleteTiming"/> to <see cref="CascadeTiming.OnSaveChanges"/> when a query first
/// materializes an entity in it, so a later <c>Remove</c> cascades nothing until <c>SaveChanges</c>, and only for
/// deletes that stay deletes (force deletes). <see cref="CascadeTiming.Never"/> is left alone.
/// <c>AddLaraNetInterceptors</c> adds it; add <see cref="Instance"/> yourself when you add
/// <see cref="EloquentInterceptor"/> by hand.
/// </summary>
/// <remarks>
/// EF Core keys its internal service provider by materialization interceptors, so this one is stateless and shared:
/// use <see cref="Instance"/>.
/// </remarks>
public sealed class SoftDeleteCascadeInterceptor : IMaterializationInterceptor
{
    /// <summary>The interceptor (stateless).</summary>
    public static readonly SoftDeleteCascadeInterceptor Instance = new();

    private static readonly ConditionalWeakTable<IModel, StrongBox<bool>> SoftDeleteModels = new();

    // Entries that were already deleted or changed when the timing was moved during a query: EF may have cascaded to
    // them already.
    private static readonly ConditionalWeakTable<DbContext, HashSet<object>> CascadedBeforeDeferral = new();

    private SoftDeleteCascadeInterceptor()
    {
    }

    /// <inheritdoc/>
    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        DeferCascades(materializationData.Context, saving: false);
        return entity;
    }

    private static bool HasSoftDeletes(IModel model)
        => SoftDeleteModels.GetValue(model, static m => new(m.GetEntityTypes().Any(static t => typeof(ISoftDeletes).IsAssignableFrom(t.ClrType)))).Value;

    // Moves an Immediate cascade timing to OnSaveChanges. True when it was still Immediate at a save: the cascade may
    // then have run on anything.
    internal static bool DeferCascades(DbContext context, bool saving)
    {
        var tracker = context.ChangeTracker;
        if (tracker.CascadeDeleteTiming != CascadeTiming.Immediate || !HasSoftDeletes(context.Model))
            return false;
        tracker.CascadeDeleteTiming = CascadeTiming.OnSaveChanges;
        if (saving)
            return true;
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            HashSet<object>? touched = null;
            foreach (var entry in tracker.Entries())
            {
                if (entry.State is EntityState.Deleted or EntityState.Modified)
                    (touched ??= new(ReferenceEqualityComparer.Instance)).Add(entry.Entity);
            }
            if (touched is not null)
                CascadedBeforeDeferral.AddOrUpdate(context, touched);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = detect;
        }
        return false;
    }

    internal static HashSet<object>? TakeCascadedBeforeDeferral(DbContext context)
    {
        if (!CascadedBeforeDeferral.TryGetValue(context, out var entities))
            return null;
        CascadedBeforeDeferral.Remove(context);
        return entities;
    }
}
