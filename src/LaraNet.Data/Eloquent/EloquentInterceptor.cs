using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Eloquent's write conventions on EF Core's SaveChanges (M23): a deleted <see cref="ISoftDeletes"/> model is
/// updated instead (<c>deleted_at</c>, and <c>updated_at</c> when it has timestamps), unless it is force deleted; and
/// models with timestamps get their created-at and updated-at values. It runs after <c>ModelEventsInterceptor</c> when
/// both are registered (as <c>AddLaraNetInterceptors</c> registers them), so the values are set after the
/// <c>saving</c>, <c>creating</c>, <c>updating</c> and <c>deleting</c> events, as Laravel sets them.
/// </summary>
/// <remarks>
/// A soft delete is Laravel's <c>runSoftDelete</c>: one <c>UPDATE</c> of the model's own row. Related rows, pivot rows
/// and table-split columns are left as they were. EF Core cascades a delete to the tracked dependents as soon as
/// <c>Remove</c> is called (<see cref="CascadeTiming.Immediate"/>), before any interceptor runs. So for a model with
/// soft deletes, the context's <see cref="ChangeTracker.CascadeDeleteTiming"/> is moved to
/// <see cref="CascadeTiming.OnSaveChanges"/> the first time LaraNet sees the context: a query that materializes an
/// entity (<see cref="SoftDeleteCascadeInterceptor"/>, which <c>AddLaraNetInterceptors</c> adds) or a save (this
/// interceptor). A soft delete then becomes an update before EF cascades anything, and a force delete still cascades,
/// at <c>SaveChanges</c>. <see cref="CascadeTiming.Never"/> is left alone. If the cascade already ran (an entity
/// was removed before LaraNet saw the context), the soft delete undoes it: the dependents it deleted or whose foreign
/// keys it cleared are put back, and then a dependent the code removed itself in the same save is kept too,
/// unless it is force deleted (<c>ForceDeleteAsync</c>). A transaction retry restores the cascade timing with the
/// change tracker, so a cascade put back for the retry is undone again.
/// </remarks>
public sealed class EloquentInterceptor(TimeProvider? time = null) : SaveChangesInterceptor
{

    /// <summary>An interceptor on the system clock.</summary>
    public static readonly EloquentInterceptor Instance = new();

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <inheritdoc/>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return result;
    }

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return new(result);
    }

    private void Apply(DbContext? context)
    {
        if (context is null)
            return;
        var cascadedAnything = SoftDeleteCascadeInterceptor.DeferCascades(context, saving: true);
        var cascadedBefore = SoftDeleteCascadeInterceptor.TakeCascadedBeforeDeferral(context);
        context.ChangeTracker.DetectChanges();
        if (cascadedAnything || cascadedBefore is not null)
            UndoCascades(context, entity => cascadedAnything || cascadedBefore!.Contains(entity));
        DateTimeOffset? now = null;
        var timestamps = !Timestamps.AreDisabled;
        foreach (var entry in context.ChangeTracker.Entries().ToList())
        {
            if (entry.Metadata.IsOwned())
                continue;
            switch (entry.State)
            {
                case EntityState.Deleted when entry.Entity is ISoftDeletes && !SoftDeleteFlags.IsForceDeleting(entry.Entity):
                {
                    // Laravel's runSoftDelete: UPDATE ... SET deleted_at = now, updated_at = now.
                    now ??= Timestamps.Fresh(_time);
                    entry.State = EntityState.Unchanged;
                    var deletedAt = entry.Property(SoftDeletes.PropertyName);
                    deletedAt.CurrentValue = now.Value.UtcDateTime;
                    deletedAt.IsModified = true;
                    if (timestamps && Timestamps.Of(entry.Metadata) is { UpdatedAt: { } updated })
                        Timestamps.Assign(entry.Property(updated.Name), updated, now.Value);
                    break;
                }
                case EntityState.Added when timestamps && Timestamps.Of(entry.Metadata) is { } columns:
                {
                    // Laravel's updateTimestamps on insert: both, unless the model set them.
                    now ??= Timestamps.Fresh(_time);
                    if (columns.UpdatedAt is { } updated && Timestamps.IsDefault(entry.Property(updated.Name).CurrentValue))
                        Timestamps.Assign(entry.Property(updated.Name), updated, now.Value);
                    if (columns.CreatedAt is { } created && Timestamps.IsDefault(entry.Property(created.Name).CurrentValue))
                        Timestamps.Assign(entry.Property(created.Name), created, now.Value);
                    break;
                }
                case EntityState.Modified when timestamps && Timestamps.Of(entry.Metadata) is { } columns:
                {
                    // On update: updated_at, unless the model changed it. A disconnected update (db.Update(model), or
                    // Attach then State = Modified) marks every property modified with no original values to compare
                    // with, so a value counts as set by the model only when it differs from the original and is not
                    // the default; and a default created_at is never written over the stored one.
                    if (columns.UpdatedAt is { } updated)
                    {
                        var property = entry.Property(updated.Name);
                        var setByModel = property.IsModified
                            && !Equals(property.CurrentValue, property.OriginalValue)
                            && !Timestamps.IsDefault(property.CurrentValue);
                        if (!setByModel)
                        {
                            now ??= Timestamps.Fresh(_time);
                            Timestamps.Assign(property, updated, now.Value);
                        }
                    }
                    if (columns.CreatedAt is { } created)
                    {
                        var property = entry.Property(created.Name);
                        if (property.IsModified && Timestamps.IsDefault(property.CurrentValue))
                            property.IsModified = false;
                    }
                    break;
                }
            }
        }
    }

    // Undoes what EF's cascade did to the dependents of soft-deleted models, recursively: a dependent it marked
    // deleted (a child, a pivot row, an owned or table-split entity) goes back to Unchanged with the changes the code
    // made to it still marked; a foreign key it cleared gets its value back. Only entries the cascade can have reached
    // are candidates: every entry when the timing was still Immediate at this save, else those already deleted or
    // changed when it was moved during a query. It runs before the soft deletes become updates, so a soft-deleting
    // dependent the cascade reached is put back rather than soft deleted with its principal.
    private static void UndoCascades(DbContext context, Func<object, bool> candidate)
    {
        var entries = context.ChangeTracker.Entries().ToList();
        var pending = new Queue<EntityEntry>(entries.Where(static e =>
            e.State == EntityState.Deleted && e.Entity is ISoftDeletes && !e.Metadata.IsOwned() && !SoftDeleteFlags.IsForceDeleting(e.Entity)));
        if (pending.Count == 0)
            return;
        var restored = new HashSet<object>(ReferenceEqualityComparer.Instance);
        while (pending.TryDequeue(out var principal))
        {
            foreach (var dependent in entries)
            {
                // A dependent being force deleted in the same save stays deleted, and its own cascade with it.
                if (ReferenceEquals(dependent.Entity, principal.Entity) || restored.Contains(dependent.Entity) || !candidate(dependent.Entity)
                    || SoftDeleteFlags.IsForceDeleting(dependent.Entity))
                    continue;
                foreach (var foreignKey in dependent.Metadata.GetForeignKeys())
                {
                    if (!foreignKey.PrincipalEntityType.IsAssignableFrom(principal.Metadata) || !References(dependent, foreignKey, principal))
                        continue;
                    if (dependent.State == EntityState.Deleted)
                    {
                        Keep(dependent);
                        restored.Add(dependent.Entity);
                        pending.Enqueue(dependent);
                        break;
                    }
                    if (dependent.State == EntityState.Modified && RestoreForeignKey(dependent, foreignKey, principal))
                        break;
                }
            }
        }
    }

    // The dependent's foreign key held the principal's key before the cascade (its original values).
    private static bool References(EntityEntry dependent, IForeignKey foreignKey, EntityEntry principal)
    {
        for (var i = 0; i < foreignKey.Properties.Count; i++)
        {
            var original = dependent.Property(foreignKey.Properties[i].Name).OriginalValue;
            var key = principal.Property(foreignKey.PrincipalKey.Properties[i].Name).CurrentValue;
            if (original is null || !Equals(original, key))
                return false;
        }
        return true;
    }

    // A cascade that set the foreign key to null (an optional relationship): the value and the navigation come back.
    private static bool RestoreForeignKey(EntityEntry dependent, IForeignKey foreignKey, EntityEntry principal)
    {
        var cleared = false;
        foreach (var property in foreignKey.Properties)
        {
            var entry = dependent.Property(property.Name);
            if (entry.CurrentValue is null)
            {
                entry.CurrentValue = entry.OriginalValue;
                entry.IsModified = false;
                cleared = true;
            }
        }
        if (!cleared)
            return false;
        if (foreignKey.DependentToPrincipal is { } navigation && dependent.Reference(navigation.Name).CurrentValue is null)
            dependent.Reference(navigation.Name).CurrentValue = principal.Entity;
        if (!dependent.Properties.Any(static p => p.IsModified))
            dependent.State = EntityState.Unchanged;
        return true;
    }

    private static void Keep(EntityEntry entry)
    {
        entry.State = EntityState.Unchanged;
        foreach (var property in entry.Properties)
        {
            if (!property.Metadata.IsPrimaryKey() && !Equals(property.CurrentValue, property.OriginalValue))
                property.IsModified = true;
        }
    }
}
