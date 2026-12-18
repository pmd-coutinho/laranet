using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Query;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Eloquent's automatic timestamps (M23): <see cref="EloquentInterceptor"/> sets the created-at property of a new
/// model and the updated-at property of a new or changed one, to the current UTC time in whole seconds (Laravel's
/// <c>freshTimestamp()</c> as stored), unless the code set the value itself. Opt in per entity with
/// <see cref="HasTimestamps{T}"/>, or for every entity with a <c>CreatedAt</c> or <c>UpdatedAt</c> property with
/// <see cref="UseTimestamps"/>. The properties are <see cref="DateTime"/> or <see cref="DateTimeOffset"/>, nullable or not.
/// </summary>
public static class Timestamps
{
    internal const string Annotation = "LaraNet:Timestamps";

    private static readonly AsyncLocal<int> Disabled = new();

    /// <summary>
    /// Gives every entity type with a <c>CreatedAt</c> or <c>UpdatedAt</c> date property timestamps (Laravel's default
    /// <c>$timestamps = true</c>). Call it at the end of <c>OnModelCreating</c>.
    /// </summary>
    public static ModelBuilder UseTimestamps(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            if (entity.IsOwned() || entity.FindAnnotation(Annotation) is not null)
                continue;
            var created = IsDate(entity.FindProperty("CreatedAt")) ? "CreatedAt" : null;
            var updated = IsDate(entity.FindProperty("UpdatedAt")) ? "UpdatedAt" : null;
            if (created is not null || updated is not null)
                entity.SetAnnotation(Annotation, Encode(created, updated));
        }
        return modelBuilder;
    }

    /// <summary>
    /// Gives this entity type timestamps, in the named properties (Laravel's <c>CREATED_AT</c> and <c>UPDATED_AT</c>;
    /// null leaves one out).
    /// </summary>
    public static EntityTypeBuilder<T> HasTimestamps<T>(this EntityTypeBuilder<T> builder, string? createdAt = "CreatedAt", string? updatedAt = "UpdatedAt")
        where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Metadata.SetAnnotation(Annotation, Encode(createdAt, updatedAt));
        return builder;
    }

    /// <summary>Turns automatic timestamps off for this entity type (Laravel's <c>$timestamps = false</c>).</summary>
    public static EntityTypeBuilder<T> WithoutTimestamps<T>(this EntityTypeBuilder<T> builder) where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Metadata.SetAnnotation(Annotation, string.Empty);
        return builder;
    }

    /// <summary>
    /// Turns automatic timestamps off until the result is disposed, in this async flow (Laravel's
    /// <c>Model::withoutTimestamps(fn)</c>): <c>using (Timestamps.Disable()) { ... }</c>.
    /// </summary>
    public static IDisposable Disable()
    {
        Disabled.Value++;
        return new Restore();
    }

    /// <summary>Whether automatic timestamps are off in this async flow.</summary>
    public static bool AreDisabled => Disabled.Value > 0;

    /// <summary>
    /// Sets the model's updated-at property to now and saves the context (<c>touch()</c>), with the update events.
    /// False when the entity has no updated-at property.
    /// </summary>
    public static async Task<bool> TouchAsync<T>(this DbContext db, T model, TimeProvider? time = null, CancellationToken ct = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(model);
        var entry = db.Entry(model);
        if (entry.State == EntityState.Detached)
            db.Attach(model);
        if (Of(entry.Metadata) is not { UpdatedAt: { } updated })
            return false;
        Assign(entry.Property(updated.Name), updated, Fresh(time));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The current UTC time in whole seconds.</summary>
    internal static DateTimeOffset Fresh(TimeProvider? time)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    internal readonly record struct Columns(IProperty? CreatedAt, IProperty? UpdatedAt);

    internal static Columns? Of(IEntityType entity)
    {
        for (var type = entity; type is not null; type = type.BaseType)
        {
            if (type.FindAnnotation(Annotation)?.Value is string value)
            {
                if (value.Length == 0)
                    return null;
                var bar = value.IndexOf('|');
                var created = bar > 0 ? entity.FindProperty(value[..bar]) : null;
                var updated = bar < value.Length - 1 ? entity.FindProperty(value[(bar + 1)..]) : null;
                return new Columns(created, updated);
            }
        }
        return null;
    }

    internal static IProperty? UpdatedAtOf<T>(IQueryable<T> query)
        => EntityTypes.Find(query.Expression, typeof(T)) is { } entity ? Of(entity)?.UpdatedAt : null;

    internal static void SetUpdatedAt<T>(UpdateSettersBuilder<T> setters, IProperty property, DateTimeOffset now)
    {
        var name = property.Name;
        var type = property.ClrType;
        if (type == typeof(DateTime))
            setters.SetProperty(e => EF.Property<DateTime>(e!, name), now.UtcDateTime);
        else if (type == typeof(DateTime?))
            setters.SetProperty(e => EF.Property<DateTime?>(e!, name), now.UtcDateTime);
        else if (type == typeof(DateTimeOffset))
            setters.SetProperty(e => EF.Property<DateTimeOffset>(e!, name), now);
        else if (type == typeof(DateTimeOffset?))
            setters.SetProperty(e => EF.Property<DateTimeOffset?>(e!, name), now);
    }

    internal static void Assign(Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry entry, IProperty property, DateTimeOffset now)
    {
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        entry.CurrentValue = type == typeof(DateTimeOffset) ? (object)now : now.UtcDateTime;
        entry.IsModified = true;
    }

    internal static bool IsDefault(object? value) => value is null || (value is DateTime date && date == default) || (value is DateTimeOffset offset && offset == default);

    private static bool IsDate(IReadOnlyProperty? property)
        => property is not null && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) is var type
           && (type == typeof(DateTime) || type == typeof(DateTimeOffset));

    private static string Encode(string? createdAt, string? updatedAt) => (createdAt ?? string.Empty) + "|" + (updatedAt ?? string.Empty);

    private sealed class Restore : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                Disabled.Value--;
        }
    }
}
