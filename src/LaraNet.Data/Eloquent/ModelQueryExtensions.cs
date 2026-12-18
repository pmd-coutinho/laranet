using System.Globalization;
using System.Linq.Expressions;
using LaraNet.Core.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Eloquent's lookups that fail (M23): <c>findOrFail</c>, <c>firstOrFail</c>, <c>sole</c>, and the <c>...Or</c> forms
/// with a fallback. A missing model throws <see cref="ModelNotFoundException"/>, which the HTTP kernel answers with a
/// 404, as Laravel's handler does.
/// </summary>
public static class ModelQueryExtensions
{
    /// <summary>
    /// The model with primary key <paramref name="id"/> (<c>findOrFail($id)</c>), read with the query's filters (soft
    /// deletes and global scopes). Throws <see cref="ModelNotFoundException"/>: <c>No query results for model [T] id</c>.
    /// An id of another type than the key is converted (a string <c>"7"</c> or a <see cref="long"/> for an
    /// <see cref="int"/> key); one that cannot be a key (<c>"abc"</c>, an overflowing number) is not found, a 404, as
    /// Laravel's <c>findOrFail('abc')</c> is on SQLite and MySQL. A collection of ids must be passed as
    /// <see cref="IEnumerable{T}"/> (or with <see cref="FindManyOrFailAsync{T, TKey}"/>); an array or list variable
    /// binds to this overload and throws <see cref="ArgumentException"/>.
    /// </summary>
    public static async Task<T> FindOrFailAsync<T, TKey>(this IQueryable<T> query, TKey id, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        var property = KeyProperty(query);
        RejectCollection(property, id);
        var model = TryKey(id, property.ClrType, out var key)
            ? await query.Where(KeyEquals<T>(property, key)).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            : null;
        return model ?? throw NotFound<T>([KeyText(id)]);
    }

    /// <summary>
    /// The models with these primary keys (<c>findOrFail([...])</c>). When fewer models are found than distinct keys,
    /// throws <see cref="ModelNotFoundException"/> listing the keys that were not found, in the order given. Ids that
    /// cannot be keys are among them.
    /// </summary>
    public static Task<List<T>> FindOrFailAsync<T, TKey>(this IQueryable<T> query, IEnumerable<TKey> ids, CancellationToken ct = default)
        where T : class
        => FindManyOrFailAsync(query, ids, ct);

    /// <summary>
    /// <see cref="FindOrFailAsync{T, TKey}(IQueryable{T}, IEnumerable{TKey}, CancellationToken)"/> under a name an
    /// array or list variable cannot mistake for the single-id overload.
    /// </summary>
    public static async Task<List<T>> FindManyOrFailAsync<T, TKey>(this IQueryable<T> query, IEnumerable<TKey> ids, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(ids);
        var keys = ids.ToList();
        var property = KeyProperty(query);
        var models = await FindManyAsync(query, property, keys, ct).ConfigureAwait(false);
        var getter = property.GetGetter();
        var found = new HashSet<object?>(models.Select(m => getter.GetClrValue(m)));
        var missing = keys.Where(k => !TryKey(k, property.ClrType, out var key) || !found.Contains(key)).ToList();
        if (missing.Count == 0)
            return models;
        throw NotFound<T>([.. missing.Select(static k => KeyText(k))]);
    }

    /// <summary>The models with these primary keys (<c>find([...])</c>), in the database's order. Ids that cannot be keys match nothing.</summary>
    public static Task<List<T>> FindManyAsync<T, TKey>(this IQueryable<T> query, IEnumerable<TKey> ids, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(ids);
        return FindManyAsync(query, KeyProperty(query), ids, ct);
    }

    private static Task<List<T>> FindManyAsync<T, TKey>(IQueryable<T> query, IProperty property, IEnumerable<TKey> ids, CancellationToken ct)
        where T : class
    {
        var converted = new List<object?>();
        foreach (var id in ids)
        {
            if (TryKey(id, property.ClrType, out var key))
                converted.Add(key);
        }
        var keys = Array.CreateInstance(property.ClrType, converted.Count);
        for (var i = 0; i < converted.Count; i++)
            keys.SetValue(converted[i], i);
        var parameter = Expression.Parameter(typeof(T), "e");
        var member = Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], parameter, Expression.Constant(property.Name));
        var enumerable = typeof(IEnumerable<>).MakeGenericType(property.ClrType);
        var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [property.ClrType], CursorValues.Parameter(keys, enumerable), member);
        return query.Where(Expression.Lambda<Func<T, bool>>(contains, parameter)).ToListAsync(ct);
    }

    /// <summary>The model with primary key <paramref name="id"/>, or <paramref name="fallback"/>'s value (<c>findOr</c>).</summary>
    public static async Task<T> FindOrAsync<T, TKey>(this IQueryable<T> query, TKey id, Func<T> fallback, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(fallback);
        var property = KeyProperty(query);
        RejectCollection(property, id);
        var model = TryKey(id, property.ClrType, out var key)
            ? await query.Where(KeyEquals<T>(property, key)).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            : null;
        return model ?? fallback();
    }

    /// <summary>The first model, or throws <see cref="ModelNotFoundException"/>: <c>No query results for model [T].</c> (<c>firstOrFail()</c>).</summary>
    public static async Task<T> FirstOrFailAsync<T>(this IQueryable<T> query, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        return await query.FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? throw NotFound<T>([]);
    }

    /// <summary>The first model matching <paramref name="predicate"/>, or throws <see cref="ModelNotFoundException"/>.</summary>
    public static Task<T> FirstOrFailAsync<T>(this IQueryable<T> query, Expression<Func<T, bool>> predicate, CancellationToken ct = default)
        where T : class
        => query.Where(predicate).FirstOrFailAsync(ct);

    /// <summary>The first model, or <paramref name="fallback"/>'s value (<c>firstOr</c>).</summary>
    public static async Task<T> FirstOrAsync<T>(this IQueryable<T> query, Func<T> fallback, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return await query.FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? fallback();
    }

    /// <summary>
    /// The only model (<c>sole()</c>): reads at most two. None throws <see cref="ModelNotFoundException"/>; more than
    /// one throws <see cref="MultipleRecordsFoundException"/>: <c>2 records were found.</c>
    /// </summary>
    public static async Task<T> SoleAsync<T>(this IQueryable<T> query, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        var models = await query.Take(2).ToListAsync(ct).ConfigureAwait(false);
        return models.Count switch
        {
            0 => throw NotFound<T>([]),
            1 => models[0],
            _ => throw new MultipleRecordsFoundException(models.Count),
        };
    }

    /// <summary>The only model matching <paramref name="predicate"/> (<c>sole()</c>).</summary>
    public static Task<T> SoleAsync<T>(this IQueryable<T> query, Expression<Func<T, bool>> predicate, CancellationToken ct = default)
        where T : class
        => query.Where(predicate).SoleAsync(ct);

    internal static ModelNotFoundException NotFound<T>(IReadOnlyList<string> ids)
        => new(typeof(T).FullName ?? typeof(T).Name, ids);

    internal static string KeyText<TKey>(TKey id) => Convert.ToString(id, CultureInfo.InvariantCulture) ?? string.Empty;

    // e => EF.Property<K>(e, key) == @key, K the key property's type and the value already one (TryKey).
    internal static Expression<Func<T, bool>> KeyEquals<T>(IProperty property, object? key)
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        var member = Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], parameter, Expression.Constant(property.Name));
        var value = CursorValues.Parameter(key, property.ClrType);
        return Expression.Lambda<Func<T, bool>>(Expression.Equal(member, value), parameter);
    }

    // A collection where one key is expected: an array or list variable picks the single-id overload (TKey = int[]).
    private static void RejectCollection<TKey>(IProperty property, TKey id)
    {
        if (id is System.Collections.IEnumerable and not string && !property.ClrType.IsInstanceOfType(id))
            throw new ArgumentException($"FindOrFailAsync was given a {typeof(TKey).Name} as one key. Pass several ids as IEnumerable<> (ids.AsEnumerable()) or call FindManyOrFailAsync.", nameof(id));
    }

    /// <summary>
    /// Converts an id to the key property's type <paramref name="keyType"/>: the same type as it is, a number of
    /// another integer type when it fits, a string parsed as the number or <see cref="Guid"/> it spells, a number
    /// written as the string a string key holds. False when it cannot be a key, so nothing matches it.
    /// </summary>
    internal static bool TryKey(object? id, Type keyType, out object? key)
    {
        key = null;
        if (id is null)
            return false;
        var target = Nullable.GetUnderlyingType(keyType) ?? keyType;
        if (target.IsInstanceOfType(id))
        {
            key = id;
            return true;
        }
        try
        {
            if (target == typeof(string))
            {
                key = Convert.ToString(id, CultureInfo.InvariantCulture);
                return id is IConvertible;
            }
            if (target == typeof(Guid))
            {
                if (id is not string text || !Guid.TryParse(text, out var guid))
                    return false;
                key = guid;
                return true;
            }
            if (id is string number)
            {
                if (!IsInteger(target) || number.Length == 0 || !number.All(static c => c is >= '0' and <= '9' || c == '-'))
                    return false;
                key = Convert.ChangeType(number, target, CultureInfo.InvariantCulture);
                return true;
            }
            if (IsInteger(target) && IsInteger(id.GetType()))
            {
                key = Convert.ChangeType(id, target, CultureInfo.InvariantCulture);
                return true;
            }
        }
        catch (Exception error) when (error is OverflowException or FormatException or InvalidCastException)
        {
            key = null;
        }
        return false;
    }

    private static bool IsInteger(Type type)
        => type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
           || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte);

    internal static IProperty KeyProperty<T>(IQueryable<T> query)
    {
        var entity = EntityTypes.Find(query.Expression, typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} is not an entity type of the query's DbContext.");
        return KeyProperty(entity);
    }

    internal static IProperty KeyProperty(IEntityType entity)
        => entity.FindPrimaryKey() is { Properties.Count: 1 } key
            ? key.Properties[0]
            : throw new InvalidOperationException($"{entity.ClrType.Name} needs a single-column primary key.");
}

/// <summary>Thrown by <c>SoleAsync</c> when more than one model matches (Laravel's <c>MultipleRecordsFoundException</c>).</summary>
public sealed class MultipleRecordsFoundException(int count) : InvalidOperationException($"{count} records were found.")
{
    /// <summary>The number of models read (at most two).</summary>
    public int Count { get; } = count;
}
