using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Eloquent's global scopes (M23) as EF Core named query filters: a scope is a filter with a name, applied to every
/// query of the entity type, composed with the other filters (soft deletes among them), and removed by name.
/// </summary>
/// <remarks>
/// EF Core's <c>IgnoreQueryFilters(names)</c> lifts a name from every entity type of the query, <c>Include</c>d ones
/// too. Laravel's scopes belong to one model: <c>Post::withoutGlobalScope('tenant')-&gt;with('comments')</c> keeps
/// the comments' tenant scope. So the EF Core filter of a scope is keyed by the scope's name and the root entity type
/// (<see cref="FilterKey"/>), and <see cref="WithoutGlobalScope{T}"/> lifts only the key of the query's own entity
/// type. An <c>Include</c> of the same entity type (a self-referencing navigation) shares that key, so it loses the
/// scope too. A filter declared with EF Core's own <c>HasQueryFilter(name, ...)</c> keeps EF Core's meaning: removing
/// it by name lifts it from every entity type that declares that name.
/// </remarks>
public static class GlobalScopes
{
    /// <summary>
    /// Adds a global scope (<c>static::addGlobalScope('name', fn)</c>): <paramref name="filter"/> applies to every
    /// query of the entity type, and to <c>Include</c>d collections of it.
    /// </summary>
    public static EntityTypeBuilder<T> AddGlobalScope<T>(this EntityTypeBuilder<T> builder, string name, Expression<Func<T, bool>> filter)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(filter);
        return builder.HasQueryFilter(FilterKey(name, builder.Metadata), filter);
    }

    /// <summary>
    /// The key of the EF Core query filter that holds scope <paramref name="name"/> of <paramref name="entityType"/>:
    /// the name and the root entity type's name, so lifting it from one entity type leaves the others' scopes alone.
    /// </summary>
    public static string FilterKey(string name, IReadOnlyEntityType entityType)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(entityType);
        return name + ":" + entityType.GetRootType().Name;
    }

    /// <summary>
    /// Removes one global scope from the query's own entity type (<c>withoutGlobalScope('name')</c>). Entities
    /// loaded through <c>Include</c> keep their scopes.
    /// </summary>
    public static IQueryable<T> WithoutGlobalScope<T>(this IQueryable<T> query, string name) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return query.IgnoreQueryFilters(Keys(query, [name]));
    }

    /// <summary>
    /// Removes global scopes from the query's own entity type (<c>withoutGlobalScopes([...])</c>): the named ones, or
    /// all of them, soft deletes included, when none is named. Entities loaded through <c>Include</c> keep theirs.
    /// </summary>
    public static IQueryable<T> WithoutGlobalScopes<T>(this IQueryable<T> query, params string[] names) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(names);
        if (names.Length > 0)
            return query.IgnoreQueryFilters(Keys(query, names));
        if (EntityTypes.FindRoot(query.Expression, typeof(T)) is not { } entity)
            return query.IgnoreQueryFilters();
        var filters = entity.GetRootType().GetDeclaredQueryFilters();
        // An unnamed filter cannot be lifted by name: only IgnoreQueryFilters() (every filter of the query) lifts it.
        if (filters.Any(static f => f.Key is null))
            return query.IgnoreQueryFilters();
        return query.IgnoreQueryFilters([.. filters.Select(static f => f.Key!)]);
    }

    // The filter keys of these scope names on the query's root entity type. A name the entity declared through EF Core
    // itself (HasQueryFilter(name, ...)) is lifted under that name too. When the query has no EF Core root (a test
    // double, LINQ to objects), the keys of T and its base types are used.
    internal static string[] Keys<T>(IQueryable<T> query, IReadOnlyList<string> names)
    {
        var keys = new List<string>(names.Count);
        if (EntityTypes.FindRoot(query.Expression, typeof(T)) is { } entity)
        {
            var root = entity.GetRootType();
            foreach (var name in names)
            {
                keys.Add(FilterKey(name, root));
                if (root.FindDeclaredQueryFilter(name) is not null)
                    keys.Add(name);
            }
            return [.. keys];
        }
        foreach (var name in names)
        {
            for (var type = typeof(T); type is not null && type != typeof(object); type = type.BaseType)
                keys.Add(name + ":" + type.FullName);
        }
        return [.. keys];
    }
}
