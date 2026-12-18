using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using LaraNet.Data.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Laravel's <c>SoftDeletes</c> trait (M23): deleting the model sets <see cref="DeletedAt"/> instead of removing the
/// row, and queries leave such rows out through the EF Core query filter of the scope <see cref="SoftDeletes.FilterName"/>
/// (keyed per entity type, <see cref="SoftDeletes.FilterKey"/>).
/// Configure it with <c>modelBuilder.UseSoftDeletes()</c> (every entity that implements this interface) or
/// <c>entity.HasSoftDeletes()</c>, and add <see cref="EloquentInterceptor"/> (included in
/// <c>AddLaraNetInterceptors</c>), which turns the delete into an update.
/// </summary>
public interface ISoftDeletes
{
    /// <summary>When the model was deleted, or null (Laravel's <c>deleted_at</c>).</summary>
    DateTime? DeletedAt { get; set; }
}

/// <summary>Soft deletes on the model, its queries and the DbContext (Laravel's <c>SoftDeletes</c> and <c>SoftDeletingScope</c>).</summary>
public static class SoftDeletes
{
    /// <summary>
    /// The scope name of the soft-delete filter (Laravel's <c>SoftDeletingScope</c>), as <c>WithoutGlobalScope</c> takes
    /// it. The EF Core filter key is per entity type: <see cref="FilterKey"/>.
    /// </summary>
    public const string FilterName = "SoftDeletes";

    internal const string PropertyName = nameof(ISoftDeletes.DeletedAt);

    /// <summary>
    /// The key of the EF Core query filter that hides the deleted models of <paramref name="entityType"/>:
    /// <c>SoftDeletes:{root entity type}</c>. Each entity type has its own, so <see cref="WithTrashed{T}(IQueryable{T})"/>
    /// on one entity type leaves the filter of <c>Include</c>d entity types in place, as Laravel's
    /// <c>Post::withTrashed()-&gt;with('comments')</c> does.
    /// </summary>
    public static string FilterKey(IReadOnlyEntityType entityType) => GlobalScopes.FilterKey(FilterName, entityType);

    /// <summary>
    /// Adds the soft-delete query filter to every entity type of the model that implements <see cref="ISoftDeletes"/>
    /// (the root of an inheritance hierarchy carries it for the derived types). Call it at the end of
    /// <c>OnModelCreating</c>. Other filters must be named too (<see cref="GlobalScopes.AddGlobalScope{T}"/>): EF Core
    /// does not combine an unnamed filter with named ones.
    /// </summary>
    public static ModelBuilder UseSoftDeletes(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
        {
            if (entity.BaseType is null && !entity.IsOwned() && typeof(ISoftDeletes).IsAssignableFrom(entity.ClrType))
                modelBuilder.Entity(entity.ClrType).HasQueryFilter(FilterKey(entity), NotDeleted(entity.ClrType));
        }
        return modelBuilder;
    }

    /// <summary>Adds the soft-delete query filter to this entity type.</summary>
    public static EntityTypeBuilder<T> HasSoftDeletes<T>(this EntityTypeBuilder<T> builder) where T : class, ISoftDeletes
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasQueryFilter(FilterKey(builder.Metadata), (Expression<Func<T, bool>>)NotDeleted(typeof(T)));
        return builder;
    }

    // e => EF.Property<DateTime?>(e, "DeletedAt") == null
    private static LambdaExpression NotDeleted(Type type)
    {
        var parameter = Expression.Parameter(type, "e");
        var body = Expression.Equal(DeletedAt(parameter), Expression.Constant(null, typeof(DateTime?)));
        return Expression.Lambda(typeof(Func<,>).MakeGenericType(type, typeof(bool)), body, parameter);
    }

    private static Expression DeletedAt(Expression model)
        => Expression.Call(typeof(EF), nameof(EF.Property), [typeof(DateTime?)], model, Expression.Constant(PropertyName));

    /// <summary>
    /// Includes deleted models of the query's own entity type (<c>withTrashed()</c>). Other query filters still apply,
    /// and entities loaded through <c>Include</c> stay filtered (unless they are of the same entity type).
    /// </summary>
    public static IQueryable<T> WithTrashed<T>(this IQueryable<T> query) where T : class, ISoftDeletes
        => Lift(query);

    // Lifts the soft-delete filter of the query's root entity type only.
    internal static IQueryable<T> Lift<T>(IQueryable<T> query) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.IgnoreQueryFilters(GlobalScopes.Keys(query, [FilterName]));
    }

    /// <summary>Includes deleted models when <paramref name="withTrashed"/> is true (<c>withTrashed($bool)</c>).</summary>
    public static IQueryable<T> WithTrashed<T>(this IQueryable<T> query, bool withTrashed) where T : class, ISoftDeletes
        => withTrashed ? query.WithTrashed() : query.WithoutTrashed();

    /// <summary>Only models that are not deleted (<c>withoutTrashed()</c>), even after <see cref="WithTrashed{T}(IQueryable{T})"/>.</summary>
    public static IQueryable<T> WithoutTrashed<T>(this IQueryable<T> query) where T : class, ISoftDeletes
        => Lift(query).Where(static e => EF.Property<DateTime?>(e, PropertyName) == null);

    /// <summary>Only deleted models (<c>onlyTrashed()</c>).</summary>
    public static IQueryable<T> OnlyTrashed<T>(this IQueryable<T> query) where T : class, ISoftDeletes
        => Lift(query).Where(static e => EF.Property<DateTime?>(e, PropertyName) != null);

    /// <summary>Whether the model is deleted (<c>trashed()</c>).</summary>
    public static bool Trashed(this ISoftDeletes model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.DeletedAt is not null;
    }

    /// <summary>
    /// Restores a deleted model (<c>restore()</c>): fires <c>restoring</c> (which can cancel), clears
    /// <see cref="ISoftDeletes.DeletedAt"/> and saves the context, with the <c>saving</c>, <c>updating</c>,
    /// <c>updated</c>, <c>saved</c> and <c>restored</c> events. False when a listener cancelled it. Like every
    /// SaveChanges, it also writes the context's other pending changes.
    /// </summary>
    public static async Task<bool> RestoreAsync<T>(this DbContext db, T model, CancellationToken ct = default) where T : class, ISoftDeletes
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(model);
        var entry = db.Entry(model);
        if (entry.State == EntityState.Detached)
            db.Attach(model);
        var original = model.DeletedAt;
        using (SoftDeleteFlags.Restore(model))
        {
            model.DeletedAt = null;
            entry.Property(PropertyName).IsModified = true;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        if (db.CancelledModels().Contains(model))
        {
            model.DeletedAt = original;
            entry.State = EntityState.Unchanged;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Deletes the row of a model for good (<c>forceDelete()</c>), with the <c>forceDeleting</c>, <c>deleting</c>,
    /// <c>deleted</c> and <c>forceDeleted</c> events. False when a listener cancelled it.
    /// </summary>
    public static async Task<bool> ForceDeleteAsync<T>(this DbContext db, T model, CancellationToken ct = default) where T : class, ISoftDeletes
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(model);
        using (SoftDeleteFlags.Force(model))
        {
            db.Remove(model);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return !db.CancelledModels().Contains(model);
    }

    /// <summary>
    /// Soft deletes the query's models in one <c>UPDATE</c> (the builder's <c>delete()</c>): sets
    /// <see cref="ISoftDeletes.DeletedAt"/>, and the updated-at column when the entity has timestamps. No model events.
    /// </summary>
    public static Task<int> SoftDeleteAsync<T>(this IQueryable<T> query, TimeProvider? time = null, CancellationToken ct = default) where T : class, ISoftDeletes
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Timestamps.Fresh(time);
        var updatedAt = Timestamps.UpdatedAtOf(query);
        return query.ExecuteUpdateAsync(setters =>
        {
            setters.SetProperty(e => EF.Property<DateTime?>(e, PropertyName), now.UtcDateTime);
            if (updatedAt is not null)
                Timestamps.SetUpdatedAt(setters, updatedAt, now);
        }, ct);
    }

    /// <summary>Restores the query's deleted models in one <c>UPDATE</c> (the builder's <c>restore()</c>). No model events.</summary>
    public static Task<int> RestoreAsync<T>(this IQueryable<T> query, TimeProvider? time = null, CancellationToken ct = default) where T : class, ISoftDeletes
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = Timestamps.Fresh(time);
        var updatedAt = Timestamps.UpdatedAtOf(query);
        return query.WithTrashed().ExecuteUpdateAsync(setters =>
        {
            setters.SetProperty(e => EF.Property<DateTime?>(e, PropertyName), (DateTime?)null);
            if (updatedAt is not null)
                Timestamps.SetUpdatedAt(setters, updatedAt, now);
        }, ct);
    }

    /// <summary>
    /// Deletes the query's rows for good in one <c>DELETE</c> (the builder's <c>forceDelete()</c>), deleted rows
    /// included, as Laravel's does. No model events. Laravel's builder <c>forceDelete()</c> skips every global scope;
    /// here only the soft-delete filter is lifted and other query filters (a tenant scope, say) still apply.
    /// </summary>
    public static Task<int> ForceDeleteAsync<T>(this IQueryable<T> query, CancellationToken ct = default) where T : class, ISoftDeletes
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.WithTrashed().ExecuteDeleteAsync(ct);
    }
}

/// <summary>Marks a model being force deleted or restored, for the interceptors of its SaveChanges.</summary>
internal static class SoftDeleteFlags
{
    private sealed class Flag
    {
        public int Force;
        public int Restore;
    }

    private static readonly ConditionalWeakTable<object, Flag> Flags = new();

    public static bool IsForceDeleting(object model) => Flags.TryGetValue(model, out var flag) && Volatile.Read(ref flag.Force) > 0;

    public static bool IsRestoring(object model) => Flags.TryGetValue(model, out var flag) && Volatile.Read(ref flag.Restore) > 0;

    public static IDisposable Force(object model)
    {
        var flag = Flags.GetOrCreateValue(model);
        Interlocked.Increment(ref flag.Force);
        return new Release(() => Interlocked.Decrement(ref flag.Force));
    }

    public static IDisposable Restore(object model)
    {
        var flag = Flags.GetOrCreateValue(model);
        Interlocked.Increment(ref flag.Restore);
        return new Release(() => Interlocked.Decrement(ref flag.Restore));
    }

    private sealed class Release(Action action) : IDisposable
    {
        private Action? _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
