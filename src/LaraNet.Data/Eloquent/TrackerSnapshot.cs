using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// The change tracker as it was when a retryable transaction began (M23): before a retry, entities the failed attempt
/// started tracking are detached, and the entities tracked before the transaction get back their state, property
/// values and navigations. The rolled-back attempt's saves are then undone in memory as in the database, so the
/// callback starts again from the same point, and a change it makes to an entity loaded before the transaction is
/// saved again.
/// </summary>
/// <remarks>
/// Navigations are put back first, and EF Core's own change detection then records them: it deletes or adds the
/// join entities of many-to-many links and refreshes its snapshot of every relationship, so a link the callback adds
/// or removes again is seen as a change. Join entities (shared-type property bags) are tracked again through their
/// own set.
/// <para>
/// What cannot be put back is refused with <see cref="TransactionRetryException"/> instead of retried with a wrong
/// tracker: an entity added before the transaction that the failed attempt inserted (its generated key is gone with
/// the rollback, and dependents may hold it), an entity whose key the attempt changed, an entity the attempt
/// detached that cannot be tracked again, and anything else EF Core will not take back. A refusal clears the change
/// tracker, so a half-restored tracker can never be saved.
/// </para>
/// </remarks>
internal sealed class TrackerSnapshot
{
    private readonly record struct PropertyValue(IProperty Property, object? Original, object? Current, bool Modified);

    private readonly record struct NavigationValue(INavigationBase Navigation, object? Reference, object[]? Members);

    private sealed record Entry(object Entity, IEntityType EntityType, EntityState State, PropertyValue[] Properties, NavigationValue[] Navigations);

    private readonly List<Entry> _entries;

    // The cascade timing goes back too: a soft delete removed before the transaction while it was Immediate was
    // cascaded by EF Core, and the save interceptor undoes that cascade only while the timing says it can have run
    // (the first save moves it to OnSaveChanges).
    private readonly CascadeTiming _cascadeDeleteTiming;

    private TrackerSnapshot(List<Entry> entries, CascadeTiming cascadeDeleteTiming)
    {
        _entries = entries;
        _cascadeDeleteTiming = cascadeDeleteTiming;
    }

    public static TrackerSnapshot Take(DbContext db)
    {
        if (db.ChangeTracker.AutoDetectChangesEnabled)
            db.ChangeTracker.DetectChanges();
        var entries = new List<Entry>();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            var properties = new PropertyValue[entry.Properties.Count()];
            var i = 0;
            foreach (var property in entry.Properties)
                properties[i++] = new(property.Metadata, property.OriginalValue, property.CurrentValue, property.IsModified);
            var navigations = new List<NavigationValue>();
            foreach (var navigation in entry.Navigations)
            {
                if (navigation is CollectionEntry collection)
                {
                    object[]? members = collection.CurrentValue is { } items ? [.. items.Cast<object>()] : null;
                    navigations.Add(new(navigation.Metadata, null, members));
                }
                else
                {
                    navigations.Add(new(navigation.Metadata, navigation.CurrentValue, null));
                }
            }
            entries.Add(new(entry.Entity, entry.Metadata, entry.State, properties, [.. navigations]));
        }
        return new TrackerSnapshot(entries, db.ChangeTracker.CascadeDeleteTiming);
    }

    public void Restore(DbContext db, Exception error)
    {
        var tracker = db.ChangeTracker;
        var detect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            // The navigations as they were, then EF's change detection over them: it deletes the join entities of
            // links the attempt added, adds ones for links it removed, deletes orphans the attempt created, and
            // takes a new snapshot of each relationship, so the retry's own changes to them are detected again.
            foreach (var entry in _entries)
                RestoreNavigations(db, entry);
            tracker.DetectChanges();

            var known = new HashSet<object>(_entries.Select(static e => e.Entity), ReferenceEqualityComparer.Instance);
            foreach (var entry in tracker.Entries().Where(e => !known.Contains(e.Entity)).ToList())
                entry.State = EntityState.Detached;

            // Owners before owned entities: an owned entity is tracked again through its owner.
            foreach (var entry in _entries.OrderBy(static e => e.EntityType.IsOwned() ? 1 : 0))
                RestoreValues(db, entry, error);
            // Setting one entity's state can cascade to another (a Deleted principal): put every state back last.
            foreach (var entry in _entries)
            {
                var current = EntryOf(db, entry);
                if (current.State != entry.State)
                    current.State = entry.State;
            }
            tracker.CascadeDeleteTiming = _cascadeDeleteTiming;
        }
        catch (TransactionRetryException)
        {
            tracker.Clear();
            throw;
        }
        catch (Exception inner) when (inner is InvalidOperationException or ArgumentException or InvalidCastException)
        {
            tracker.Clear();
            throw new TransactionRetryException(
                $"The transaction failed with a concurrency error and was rolled back, but it cannot be retried: EF Core could not put the change tracker back as it was before the transaction ({inner.Message}). The change tracker was cleared. Load or add the entities the transaction changes inside its callback, or save them before it starts.",
                error);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = detect;
        }
    }

    // A join entity of a many-to-many relationship is a shared-type property bag: db.Entry cannot find its entity type
    // from the CLR type, its own set can.
    private static EntityEntry EntryOf(DbContext db, Entry snapshot)
        => snapshot.EntityType.HasSharedClrType && snapshot.Entity is Dictionary<string, object> bag
            ? db.Set<Dictionary<string, object>>(snapshot.EntityType.Name).Entry(bag)
            : db.Entry(snapshot.Entity);

    private static void RestoreValues(DbContext db, Entry snapshot, Exception error)
    {
        var entry = EntryOf(db, snapshot);
        if (snapshot.State == EntityState.Added && entry.State != EntityState.Added)
            throw Refuse(snapshot, "it was added before the transaction and the failed attempt inserted it, so its generated key went with the rollback", error);
        foreach (var value in snapshot.Properties)
        {
            if (value.Property.IsPrimaryKey() && !Equals(entry.Property(value.Property.Name).CurrentValue, value.Current))
            {
                throw Refuse(snapshot, snapshot.EntityType.IsOwned()
                    ? "the failed attempt removed this owned entity, and EF Core gives an owned entity a new key when it is tracked again"
                    : "the failed attempt changed its key", error);
            }
        }
        if (entry.State == EntityState.Detached)
        {
            try
            {
                entry.State = EntityState.Unchanged;
            }
            catch (InvalidOperationException inner)
            {
                throw Refuse(snapshot, "the failed attempt detached it and it cannot be tracked again (" + inner.Message + ")", error);
            }
        }
        if (snapshot.State == EntityState.Added)
        {
            // Still a pending insert: only its values change back.
            foreach (var value in snapshot.Properties)
            {
                if (!value.Property.IsPrimaryKey())
                    entry.Property(value.Property.Name).CurrentValue = value.Current;
            }
            return;
        }
        entry.State = EntityState.Unchanged;
        var anyModified = false;
        foreach (var value in snapshot.Properties)
        {
            if (value.Property.IsPrimaryKey())
                continue;
            var property = entry.Property(value.Property.Name);
            property.OriginalValue = value.Original;
            property.CurrentValue = value.Current;
            // Setting the current value marks it modified when it differs from the attempt's value; the snapshot
            // says which ones were. (An unmodified value equals its original, so clearing the flag reverts nothing.)
            property.IsModified = value.Modified;
            anyModified |= value.Modified;
        }
        if (snapshot.State == EntityState.Modified && !anyModified)
            entry.State = EntityState.Modified;
    }

    private static void RestoreNavigations(DbContext db, Entry snapshot)
    {
        if (snapshot.Navigations.Length == 0)
            return;
        var entry = EntryOf(db, snapshot);
        foreach (var value in snapshot.Navigations)
        {
            var navigation = entry.Navigation(value.Navigation.Name);
            if (value.Navigation.IsCollection)
            {
                var members = value.Members ?? [];
                var current = navigation.CurrentValue is IEnumerable items ? items.Cast<object>().ToList() : [];
                var accessor = value.Navigation.GetCollectionAccessor()!;
                var wanted = new HashSet<object>(members, ReferenceEqualityComparer.Instance);
                foreach (var item in current)
                {
                    if (!wanted.Contains(item))
                        accessor.Remove(snapshot.Entity, item);
                }
                var have = new HashSet<object>(current, ReferenceEqualityComparer.Instance);
                foreach (var item in members)
                {
                    if (!have.Contains(item))
                        accessor.Add(snapshot.Entity, item, forMaterialization: false);
                }
            }
            else if (!ReferenceEquals(navigation.CurrentValue, value.Reference))
            {
                navigation.CurrentValue = value.Reference;
            }
        }
    }

    private static TransactionRetryException Refuse(Entry snapshot, string reason, Exception error)
        => new($"The transaction failed with a concurrency error and was rolled back, but it cannot be retried: a {snapshot.EntityType.DisplayName()} tracked before the transaction cannot be put back as it was, because {reason}. Load or add the entities the transaction changes inside its callback, or save them before it starts.", error);
}

/// <summary>
/// Thrown instead of retrying a transaction whose change tracker cannot be put back as it was before the failed
/// attempt (see <c>TransactionAsync</c>). The transaction was rolled back; the concurrency error is the inner exception.
/// </summary>
public sealed class TransactionRetryException(string message, Exception inner) : InvalidOperationException(message, inner);
