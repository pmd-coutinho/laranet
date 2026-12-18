using System.Runtime.CompilerServices;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Data.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Data.Events;

/// <summary>The model events LaraNet fires from EF Core's SaveChanges (Eloquent's names).</summary>
public static class ModelEventNames
{
    public const string Saving = "saving";
    public const string Saved = "saved";
    public const string Creating = "creating";
    public const string Created = "created";
    public const string Updating = "updating";
    public const string Updated = "updated";
    public const string Deleting = "deleting";
    public const string Deleted = "deleted";

    // M23 · soft deletes (Laravel's SoftDeletes trait).
    public const string Trashed = "trashed";
    public const string Restoring = "restoring";
    public const string Restored = "restored";
    public const string ForceDeleting = "forceDeleting";
    public const string ForceDeleted = "forceDeleted";

    /// <summary>The string event Laravel dispatches: <c>eloquent.created: App\Models\Post</c> (here the CLR full name).</summary>
    public static string For(string @event, Type model) => $"eloquent.{@event}: {model.FullName}";
}

/// <summary>
/// Laravel's <c>$dispatchesEvents</c>: a model that maps its model events to its own event classes. Return null
/// for an event it does not map.
/// </summary>
public interface IDispatchesModelEvents
{
    object? ModelEvent(string @event);
}

/// <summary>A model observer, non-generic (see <see cref="ModelObserver{TModel}"/>).</summary>
public interface IModelObserver
{
    Type ModelType { get; }

    /// <summary>
    /// Handles <paramref name="event"/>; false from a <c>-ing</c> event cancels the model's save.
    /// <paramref name="services"/> answer <see cref="LaraNet.Core.Queue.IBus"/> and
    /// <see cref="LaraNet.Core.Queue.IDatabaseTransactions"/> for the saving DbContext's transaction.
    /// </summary>
    ValueTask<bool> OnAsync(string @event, object model, IServiceProvider services, CancellationToken ct);
}

/// <summary>
/// Laravel's model observer: override the events to handle. Returning false from <see cref="Saving"/>,
/// <see cref="Creating"/>, <see cref="Updating"/> or <see cref="Deleting"/> cancels that model's write. Register with
/// <c>services.AddModelObserver&lt;Post, PostObserver&gt;()</c>; observers are created in a new scope per SaveChanges.
/// </summary>
public abstract class ModelObserver<TModel> : IModelObserver where TModel : class
{
    public Type ModelType => typeof(TModel);

    /// <summary>
    /// The services of this save: a job dispatched through their <see cref="LaraNet.Core.Queue.IBus"/> joins the
    /// saving DbContext's transaction (rolled back with it), and after-commit work waits for its commit.
    /// </summary>
    protected IServiceProvider Services { get; private set; } = null!;

    public virtual ValueTask<bool> Saving(TModel model, CancellationToken ct) => new(true);
    public virtual ValueTask Saved(TModel model, CancellationToken ct) => default;
    public virtual ValueTask<bool> Creating(TModel model, CancellationToken ct) => new(true);
    public virtual ValueTask Created(TModel model, CancellationToken ct) => default;
    public virtual ValueTask<bool> Updating(TModel model, CancellationToken ct) => new(true);
    public virtual ValueTask Updated(TModel model, CancellationToken ct) => default;
    public virtual ValueTask<bool> Deleting(TModel model, CancellationToken ct) => new(true);
    public virtual ValueTask Deleted(TModel model, CancellationToken ct) => default;

    /// <summary>M23: after a soft delete, before <see cref="Deleted"/>.</summary>
    public virtual ValueTask Trashed(TModel model, CancellationToken ct) => default;

    /// <summary>M23: before a restore; false cancels it.</summary>
    public virtual ValueTask<bool> Restoring(TModel model, CancellationToken ct) => new(true);

    /// <summary>M23: after a restore, after <see cref="Saved"/>.</summary>
    public virtual ValueTask Restored(TModel model, CancellationToken ct) => default;

    /// <summary>M23: before a force delete, before <see cref="Deleting"/>; false cancels it.</summary>
    public virtual ValueTask<bool> ForceDeleting(TModel model, CancellationToken ct) => new(true);

    /// <summary>M23: after a force delete, after <see cref="Deleted"/>.</summary>
    public virtual ValueTask ForceDeleted(TModel model, CancellationToken ct) => default;

    async ValueTask<bool> IModelObserver.OnAsync(string @event, object model, IServiceProvider services, CancellationToken ct)
    {
        Services = services;
        var m = (TModel)model;
        switch (@event)
        {
            case ModelEventNames.Saving: return await Saving(m, ct).ConfigureAwait(false);
            case ModelEventNames.Creating: return await Creating(m, ct).ConfigureAwait(false);
            case ModelEventNames.Updating: return await Updating(m, ct).ConfigureAwait(false);
            case ModelEventNames.Deleting: return await Deleting(m, ct).ConfigureAwait(false);
            case ModelEventNames.Restoring: return await Restoring(m, ct).ConfigureAwait(false);
            case ModelEventNames.ForceDeleting: return await ForceDeleting(m, ct).ConfigureAwait(false);
            case ModelEventNames.Saved: await Saved(m, ct).ConfigureAwait(false); break;
            case ModelEventNames.Created: await Created(m, ct).ConfigureAwait(false); break;
            case ModelEventNames.Updated: await Updated(m, ct).ConfigureAwait(false); break;
            case ModelEventNames.Deleted: await Deleted(m, ct).ConfigureAwait(false); break;
            case ModelEventNames.Trashed: await Trashed(m, ct).ConfigureAwait(false); break;
            case ModelEventNames.Restored: await Restored(m, ct).ConfigureAwait(false); break;
            case ModelEventNames.ForceDeleted: await ForceDeleted(m, ct).ConfigureAwait(false); break;
        }
        return true;
    }
}

public static class ModelObserverServiceCollectionExtensions
{
    /// <summary>Registers <typeparamref name="TObserver"/> for <typeparamref name="TModel"/> (Laravel's <c>Post::observe(PostObserver::class)</c>).</summary>
    public static IServiceCollection AddModelObserver<TModel, TObserver>(this IServiceCollection services)
        where TModel : class
        where TObserver : ModelObserver<TModel>
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModelObserver, TObserver>());
        return services;
    }
}

/// <summary>
/// The services a model event sees: a new scope, except that <see cref="IDatabaseTransactions"/> is the saving
/// DbContext's transaction and <see cref="IBus"/> dispatches inside it. Services the scope builds itself (an
/// observer's constructor taking <see cref="IBus"/>, say) join the same transaction through
/// <see cref="DatabaseTransactionContext"/>, which the interceptor sets while the events run.
/// </summary>
internal sealed class ModelEventServices(IServiceProvider scope, DbContext context) : IServiceProvider
{
    private IBus? _bus;

    public IDatabaseTransactions Transactions { get; } = new EfContextTransactions(context);

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IDatabaseTransactions))
            return Transactions;
        if (serviceType == typeof(IBus))
            return _bus ??= new Dispatcher(this);
        if (serviceType == typeof(IServiceProvider))
            return this;
        return scope.GetService(serviceType);
    }
}

/// <summary>
/// Thrown by SaveChanges when a model event cancelled the insert of a model that other models of the same save
/// depend on or point to. EF Core writes the whole graph in one SaveChanges, so it cannot leave the cancelled model
/// out and still write the rest correctly; rather than drop the dependants silently, nothing is saved. Laravel saves
/// each model on its own, so there the dependant's insert would fail or lose its parent. Nothing was changed in the
/// change tracker.
/// </summary>
public sealed class ModelSaveCancelledException(IReadOnlyList<object> cancelled, IReadOnlyList<object> dependants)
    : InvalidOperationException($"A model event cancelled saving {string.Join(", ", cancelled.Select(static m => m.GetType().Name))}, which "
        + $"{string.Join(", ", dependants.Select(static m => m.GetType().Name))} in the same SaveChanges depend on or point to. Nothing was saved.")
{
    /// <summary>The models whose save a <c>creating</c> or <c>saving</c> listener cancelled.</summary>
    public IReadOnlyList<object> Cancelled { get; } = cancelled;

    /// <summary>The models of the same save that are linked to them.</summary>
    public IReadOnlyList<object> Dependants { get; } = dependants;
}

public static class ModelEventsDbContextExtensions
{
    /// <summary>
    /// The models whose write a model event cancelled in this context's last SaveChanges (Laravel's <c>save()</c>
    /// returning false). Empty when none was.
    /// </summary>
    public static IReadOnlyList<object> CancelledModels(this DbContext context)
        => ModelEventsInterceptor.LastCancelled(context);
}

/// <summary>
/// Fires Eloquent's model events from EF Core's SaveChanges. Before the write: <c>saving</c> then
/// <c>creating</c>/<c>updating</c> for added/modified entities, <c>deleting</c> for deleted ones; a false result from
/// a listener or observer cancels that entity's write (it is detached when added, else set unchanged) and its later
/// events, and the entity is listed by <see cref="ModelEventsDbContextExtensions.CancelledModels"/>. After the write:
/// <c>created</c>/<c>updated</c> then <c>saved</c>, or <c>deleted</c>, only for entities that were written. Each event
/// goes, in order, to the model's own event class (<see cref="IDispatchesModelEvents"/>), to its observers, and to the
/// listeners of the string event <c>eloquent.{event}: {Type}</c>. Models that implement
/// <see cref="IBroadcastsEvents"/> are broadcast on created, updated and deleted (Laravel's <c>BroadcastsEvents</c>),
/// after the transaction commits when one is open.
/// </summary>
/// <remarks>
/// EF Core saves a graph in one SaveChanges, where Eloquent saves model by model. A cancelled update or delete just
/// leaves that row alone. A cancelled insert of a model that another model of the save points to (a new child whose
/// new parent's <c>creating</c> returned false, or a parent whose collection holds a cancelled child) cannot be left
/// out without dropping or re-adding the others, so SaveChanges throws <see cref="ModelSaveCancelledException"/> and
/// saves nothing.
/// </remarks>
public sealed class ModelEventsInterceptor(EventDispatcher events, IServiceScopeFactory scopes) : SaveChangesInterceptor
{
    private sealed record Change(object Entity, EntityState State, bool Force = false, bool Restore = false);

    private sealed class Pending
    {
        public readonly Stack<List<Change>> Saves = new();
        public IReadOnlyList<object> LastCancelled = [];
    }

    private static readonly ConditionalWeakTable<DbContext, Pending> State = new();

    internal static IReadOnlyList<object> LastCancelled(DbContext context)
        => State.TryGetValue(context, out var pending) ? pending.LastCancelled : [];

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        => SavingChangesAsync(eventData, result).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not { } context)
            return result;
        context.ChangeTracker.DetectChanges();
        var changes = new List<Change>();
        var cancelled = new List<(EntityEntry Entry, EntityState State)>();
        var entries = context.ChangeTracker.Entries()
            .Where(static e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && !e.Metadata.IsOwned())
            .ToList();
        await using var scope = scopes.CreateAsyncScope();
        var services = new ModelEventServices(scope.ServiceProvider, context);
        using (DatabaseTransactionContext.Use(services.Transactions))
        {
            foreach (var entry in entries)
            {
                var state = entry.State;
                var model = entry.Entity;
                var proceed = state switch
                {
                    // M23: forceDelete() fires forceDeleting before deleting; restore() fires restoring before saving.
                    EntityState.Deleted => (!Eloquent.SoftDeleteFlags.IsForceDeleting(model)
                                            || await FireAsync(ModelEventNames.ForceDeleting, model, services, halt: true, cancellationToken).ConfigureAwait(false))
                                           && await FireAsync(ModelEventNames.Deleting, model, services, halt: true, cancellationToken).ConfigureAwait(false),
                    _ => (state != EntityState.Modified || !Eloquent.SoftDeleteFlags.IsRestoring(model)
                          || await FireAsync(ModelEventNames.Restoring, model, services, halt: true, cancellationToken).ConfigureAwait(false))
                         && await FireAsync(ModelEventNames.Saving, model, services, halt: true, cancellationToken).ConfigureAwait(false)
                         && await FireAsync(state == EntityState.Added ? ModelEventNames.Creating : ModelEventNames.Updating, model, services, halt: true, cancellationToken).ConfigureAwait(false),
                };
                if (proceed)
                    changes.Add(new Change(model, state, Eloquent.SoftDeleteFlags.IsForceDeleting(model), state == EntityState.Modified && Eloquent.SoftDeleteFlags.IsRestoring(model)));
                else
                    cancelled.Add((entry, state));
            }
        }
        var pending = State.GetOrCreateValue(context);
        pending.LastCancelled = [.. cancelled.Select(static c => c.Entry.Entity)];
        if (cancelled.Count > 0)
        {
            ThrowIfLinked(context, cancelled, changes);
            foreach (var (entry, state) in cancelled)
                entry.State = state == EntityState.Added ? EntityState.Detached : EntityState.Unchanged;
        }
        pending.Saves.Push(changes);
        return result;
    }

    /// <summary>
    /// Throws when a cancelled insert is linked to a model that is still saved: that model points to it (it would
    /// lose its parent) or holds it in a collection (EF would add it back).
    /// </summary>
    private static void ThrowIfLinked(DbContext context, List<(EntityEntry Entry, EntityState State)> cancelled, List<Change> changes)
    {
        var inserts = new HashSet<object>(cancelled.Where(static c => c.State == EntityState.Added).Select(static c => c.Entry.Entity), ReferenceEqualityComparer.Instance);
        if (inserts.Count == 0)
            return;
        var linked = new List<object>();
        foreach (var change in changes)
        {
            if (change.State == EntityState.Deleted)
                continue;
            foreach (var navigation in context.Entry(change.Entity).Navigations)
            {
                var hit = navigation switch
                {
                    ReferenceEntry reference => reference.CurrentValue is { } target && inserts.Contains(target),
                    CollectionEntry collection => collection.CurrentValue is System.Collections.IEnumerable items && items.Cast<object>().Any(inserts.Contains),
                    _ => false,
                };
                if (hit)
                {
                    linked.Add(change.Entity);
                    break;
                }
            }
        }
        if (linked.Count > 0)
            throw new ModelSaveCancelledException([.. inserts], linked);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        => SavedChangesAsync(eventData, result).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not { } context || !State.TryGetValue(context, out var pending) || pending.Saves.Count == 0)
            return result;
        var changes = pending.Saves.Pop();
        if (changes.Count == 0)
            return result;
        await using var scope = scopes.CreateAsyncScope();
        var services = new ModelEventServices(scope.ServiceProvider, context);
        using (DatabaseTransactionContext.Use(services.Transactions))
        {
            foreach (var change in changes)
            {
                if (change.State == EntityState.Deleted)
                {
                    // M23: a soft delete (the row is still tracked) fires trashed before deleted, as runSoftDelete does.
                    var soft = !change.Force && change.Entity is Eloquent.ISoftDeletes && context.Entry(change.Entity).State != EntityState.Detached;
                    if (soft)
                        await FireAsync(ModelEventNames.Trashed, change.Entity, services, halt: false, cancellationToken).ConfigureAwait(false);
                    await FireAsync(ModelEventNames.Deleted, change.Entity, services, halt: false, cancellationToken).ConfigureAwait(false);
                    if (change.Force)
                        await FireAsync(ModelEventNames.ForceDeleted, change.Entity, services, halt: false, cancellationToken).ConfigureAwait(false);
                }
                else if (context.Entry(change.Entity).State != EntityState.Detached)
                {
                    await FireAsync(change.State == EntityState.Added ? ModelEventNames.Created : ModelEventNames.Updated, change.Entity, services, halt: false, cancellationToken).ConfigureAwait(false);
                    await FireAsync(ModelEventNames.Saved, change.Entity, services, halt: false, cancellationToken).ConfigureAwait(false);
                    if (change.Restore)
                        await FireAsync(ModelEventNames.Restored, change.Entity, services, halt: false, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        await BroadcastAsync(context, changes, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Discard(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => Discard(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    private static void Discard(DbContext? context)
    {
        if (context is not null && State.TryGetValue(context, out var pending) && pending.Saves.Count > 0)
            pending.Saves.Pop();
    }

    /// <summary>Fires one model event; false when a halting listener returned false.</summary>
    private async ValueTask<bool> FireAsync(string @event, object model, IServiceProvider services, bool halt, CancellationToken ct)
    {
        if (model is IDispatchesModelEvents custom && custom.ModelEvent(@event) is { } classEvent)
        {
            if (halt)
            {
                if (await events.UntilAsync(classEvent, services, ct).ConfigureAwait(false) is false)
                    return false;
            }
            else
            {
                await events.DispatchAsync(classEvent, services, ct).ConfigureAwait(false);
            }
        }
        foreach (var observer in services.GetServices<IModelObserver>())
        {
            if (observer.ModelType.IsInstanceOfType(model) && !await observer.OnAsync(@event, model, services, ct).ConfigureAwait(false) && halt)
                return false;
        }
        var name = ModelEventNames.For(@event, model.GetType());
        if (events.HasListeners(name) || events.HasWildcardListeners(name))
        {
            if (halt)
                return await events.UntilAsync(name, model).ConfigureAwait(false) is not false;
            await events.DispatchAsync(name, model).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Laravel's <c>BroadcastsEvents</c>: created, updated and deleted models are broadcast, after the commit.</summary>
    private async ValueTask BroadcastAsync(DbContext context, List<Change> changes, CancellationToken ct)
    {
        var broadcasts = new List<ModelBroadcast>();
        foreach (var change in changes)
        {
            if (change.Entity is not IBroadcastsEvents model)
                continue;
            broadcasts.Add(change.State switch
            {
                EntityState.Added => ModelBroadcast.Created(model),
                EntityState.Deleted => ModelBroadcast.Deleted(model),
                _ => ModelBroadcast.Updated(model),
            });
        }
        if (broadcasts.Count == 0)
            return;
        async ValueTask SendAsync()
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IBroadcastManager>() is not { } manager)
                return;
            foreach (var broadcast in broadcasts)
                await manager.Event(broadcast).SendAsync(CancellationToken.None).ConfigureAwait(false);
        }
        if (context.Database.CurrentTransaction?.GetDbTransaction() is { } transaction)
            TransactionCallbacksInterceptor.AfterCommit(transaction, SendAsync);
        else
            await SendAsync().ConfigureAwait(false);
    }
}
