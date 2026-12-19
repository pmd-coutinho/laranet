using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LaraNet.Core.Support;

public sealed partial class Collection<TKey, TValue>
{
    /// <summary><c>hasMany()</c>: true when the collection has more than one item (alias of <see cref="ContainsManyItems"/>).</summary>
    public bool HasMany() => Count > 1;

    /// <summary><c>whereInStrict($key, $values)</c>.</summary>
    public Collection<TKey, TValue> WhereInStrict<TField>(Func<TValue, TField> selector, IEnumerable<TField> values)
        => WhereIn(selector, values, strict: true);

    /// <summary><c>whereNotInStrict($key, $values)</c>.</summary>
    public Collection<TKey, TValue> WhereNotInStrict<TField>(Func<TValue, TField> selector, IEnumerable<TField> values)
        => WhereNotIn(selector, values, strict: true);

    /// <summary><c>getOrPut($key, $value)</c>: returns the existing value or inserts and returns <paramref name="value"/>.</summary>
    public TValue GetOrPut(TKey key, TValue value)
    {
        if (TryGetValue(key, out var existing))
            return existing;
        Put(key, value);
        return value;
    }

    /// <summary><c>getOrPut($key, fn () => ...)</c>: returns the existing value or computes, inserts and returns it.</summary>
    public TValue GetOrPut(TKey key, Func<TValue> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (TryGetValue(key, out var existing))
            return existing;
        var value = factory();
        Put(key, value);
        return value;
    }

    /// <summary><c>doesntContainStrict($value)</c>.</summary>
    public bool DoesntContainStrict(TValue value) => !ContainsStrict(value);

    /// <summary><c>reduceWithKeys($callback, $initial)</c>.</summary>
    public TAcc ReduceWithKeys<TAcc>(Func<TAcc, TValue, TKey, TAcc> callback, TAcc initial)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureMaterialized();
        var acc = initial;
        for (var i = 0; i < _values.Count; i++)
            acc = callback(acc, _values[i], KeyAt(i));
        return acc;
    }

    /// <summary><c>reduceSpread($callback, ...$initial)</c> with a 2-tuple accumulator.</summary>
    public (T1, T2) ReduceSpread<T1, T2>(Func<T1, T2, TValue, (T1, T2)> callback, T1 initial1, T2 initial2)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureMaterialized();
        var state = (initial1, initial2);
        for (var i = 0; i < _values.Count; i++)
            state = callback(state.Item1, state.Item2, _values[i]);
        return state;
    }

    /// <summary><c>duplicatesStrict()</c>.</summary>
    public Collection<TKey, TValue> DuplicatesStrict()
    {
        EnsureMaterialized();
        var seen = new HashSet<TValue>(EqualityComparer<TValue>.Default);
        var builder = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            if (!seen.Add(_values[i]))
                builder.Append(KeyAt(i), _values[i]);
        }
        return builder.Build();
    }

    /// <summary><c>mapToDictionary($callback)</c>: groups mapped values into lists by key.</summary>
    public Collection<TGroup, List<TResult>> MapToDictionary<TGroup, TResult>(Func<TValue, TKey, KeyValuePair<TGroup, TResult>> callback)
        where TGroup : notnull
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureMaterialized();
        var map = new OrderedDictionary<TGroup, List<TResult>>();
        for (var i = 0; i < _values.Count; i++)
        {
            var (group, value) = callback(_values[i], KeyAt(i));
            if (!map.TryGetValue(group, out var list))
                map[group] = list = [];
            list.Add(value);
        }
        return Collection<TGroup, List<TResult>>.FromOrderedDictionary(map);
    }

    /// <summary><c>diffUsing($items, $callback)</c>: items whose values are not in <paramref name="items"/> according to <paramref name="comparer"/>.</summary>
    public Collection<TKey, TValue> DiffUsing(IEnumerable<TValue> items, Comparison<TValue> comparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(comparer);
        EnsureMaterialized();
        var other = items.ToList();
        var builder = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            var v = _values[i];
            if (!other.Exists(o => comparer(v, o) == 0))
                builder.Append(KeyAt(i), v);
        }
        return builder.Build();
    }

    /// <summary><c>diffAssocUsing($items, $callback)</c>: pairs whose key/value are not in <paramref name="items"/> using <paramref name="keyComparer"/>.</summary>
    public Collection<TKey, TValue> DiffAssocUsing(IEnumerable<KeyValuePair<TKey, TValue>> items, Comparison<TKey> keyComparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(keyComparer);
        EnsureMaterialized();
        var other = items.ToList();
        var valEq = ValueEquality;
        var builder = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            var k = KeyAt(i);
            var v = _values[i];
            if (!other.Exists(o => keyComparer(k, o.Key) == 0 && valEq.Equals(v, o.Value)))
                builder.Append(k, v);
        }
        return builder.Build();
    }

    /// <summary><c>diffKeysUsing($items, $callback)</c>: pairs whose keys are not in <paramref name="items"/> using <paramref name="keyComparer"/>.</summary>
    public Collection<TKey, TValue> DiffKeysUsing(IEnumerable<KeyValuePair<TKey, TValue>> items, Comparison<TKey> keyComparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(keyComparer);
        EnsureMaterialized();
        var otherKeys = items.Select(p => p.Key).ToList();
        var builder = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            var k = KeyAt(i);
            if (!otherKeys.Exists(ok => keyComparer(k, ok) == 0))
                builder.Append(k, _values[i]);
        }
        return builder.Build();
    }

    /// <summary><c>intersectUsing($items, $callback)</c>: items whose values are also in <paramref name="items"/> using <paramref name="comparer"/>.</summary>
    public Collection<TKey, TValue> IntersectUsing(IEnumerable<TValue> items, Comparison<TValue> comparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(comparer);
        EnsureMaterialized();
        var other = items.ToList();
        var builder = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            var v = _values[i];
            if (other.Exists(o => comparer(v, o) == 0))
                builder.Append(KeyAt(i), v);
        }
        return builder.Build();
    }

    /// <summary><c>intersectAssocUsing($items, $callback)</c>: pairs whose key/value are also in <paramref name="items"/> using <paramref name="keyComparer"/>.</summary>
    public Collection<TKey, TValue> IntersectAssocUsing(IEnumerable<KeyValuePair<TKey, TValue>> items, Comparison<TKey> keyComparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(keyComparer);
        EnsureMaterialized();
        var other = items.ToList();
        var valEq = ValueEquality;
        var builder = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            var k = KeyAt(i);
            var v = _values[i];
            if (other.Exists(o => keyComparer(k, o.Key) == 0 && valEq.Equals(v, o.Value)))
                builder.Append(k, v);
        }
        return builder.Build();
    }

    /// <summary><c>pipeInto($class)</c>: passes this collection to a factory/constructor delegate (AOT-safe, no reflection).</summary>
    public TResult PipeInto<TResult>(Func<Collection<TKey, TValue>, TResult> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return factory(this);
    }

    /// <summary><c>unshift($value)</c>: prepends an item to the beginning of the collection (alias of <c>Prepend</c>).</summary>
    public Collection<TKey, TValue> Unshift(TValue value) => Prepend(value);

    /// <summary><c>toBase()</c>: returns a shallow copy as a base <see cref="Collection{TKey, TValue}"/>.</summary>
    public Collection<TKey, TValue> ToBase()
    {
        if (_map is not null)
            return FromOrderedDictionary(new OrderedDictionary<TKey, TValue>(_map));
        return new Collection<TKey, TValue>([.. _values], _keys is null ? null : [.. _keys]);
    }

    /// <summary><c>toPrettyJson()</c>: AOT-safe indented JSON serialization.</summary>
    public string ToPrettyJson(JsonTypeInfo<List<TValue>> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var raw = JsonSerializer.Serialize(ToList(), typeInfo);
        using var doc = JsonDocument.Parse(raw);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            doc.RootElement.WriteTo(writer);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>Extension methods on <see cref="Collection{TKey, TValue}"/> for nested/spread shapes.</summary>
public static class CollectionShapeExtensions
{
    /// <summary><c>mapSpread($callback)</c>: unpacks each 2-element inner list into <paramref name="callback"/>.</summary>
    public static Collection<TKey, TOut> MapSpread<TKey, TItem, TOut>(
        this Collection<TKey, IReadOnlyList<TItem>> source,
        Func<TItem, TItem, TOut> callback)
        where TKey : notnull
        => source.Map(chunk => callback(chunk[0], chunk[1]));

    /// <summary><c>eachSpread($callback)</c>: unpacks each 2-element inner list into <paramref name="callback"/>.</summary>
    public static Collection<TKey, IReadOnlyList<TItem>> EachSpread<TKey, TItem>(
        this Collection<TKey, IReadOnlyList<TItem>> source,
        Action<TItem, TItem> callback)
        where TKey : notnull
        => source.Each(chunk => callback(chunk[0], chunk[1]));

    /// <summary><c>collapseWithKeys()</c>: merges nested keyed collections into one, preserving keys (later keys overwrite earlier).</summary>
    public static Collection<TInnerKey, TItem> CollapseWithKeys<TOuterKey, TInnerKey, TItem>(
        this Collection<TOuterKey, Collection<TInnerKey, TItem>> source)
        where TOuterKey : notnull
        where TInnerKey : notnull
    {
        var map = new OrderedDictionary<TInnerKey, TItem>();
        foreach (var inner in source)
        {
            foreach (var (k, v) in inner.Entries)
                map[k] = v;
        }
        return Collection<TInnerKey, TItem>.FromOrderedDictionary(map);
    }

    /// <summary><c>mergeRecursive($items)</c>: recursively merges dictionary values, combining conflicting values into lists (matching PHP <c>array_merge_recursive</c>).</summary>
    public static Collection<string, object?> MergeRecursive(
        this Collection<string, object?> source,
        IEnumerable<KeyValuePair<string, object?>> other)
    {
        var merged = MergeDict(source.ToDictionary(), other, depth: 0);
        return Collection<string, object?>.FromOrderedDictionary(merged);
    }

    /// <summary><c>replaceRecursive($items)</c>: recursively replaces values by key (matching PHP <c>array_replace_recursive</c>).</summary>
    public static Collection<string, object?> ReplaceRecursive(
        this Collection<string, object?> source,
        IEnumerable<KeyValuePair<string, object?>> other)
    {
        var replaced = ReplaceDict(source.ToDictionary(), other, depth: 0);
        return Collection<string, object?>.FromOrderedDictionary(replaced);
    }

    private static OrderedDictionary<string, object?> MergeDict(
        OrderedDictionary<string, object?> target,
        IEnumerable<KeyValuePair<string, object?>> other,
        int depth)
    {
        if (depth > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        foreach (var (key, value) in other)
        {
            if (target.TryGetValue(key, out var existing))
            {
                if (existing is IReadOnlyDictionary<string, object?> existingDict && value is IReadOnlyDictionary<string, object?> valueDict)
                {
                    var copy = new OrderedDictionary<string, object?>(existingDict);
                    target[key] = MergeDict(copy, valueDict, depth + 1);
                }
                else if (existing is List<object?> existingList)
                {
                    var combined = new List<object?>(existingList);
                    if (value is IEnumerable<object?> valueList)
                        combined.AddRange(valueList);
                    else
                        combined.Add(value);
                    target[key] = combined;
                }
                else
                {
                    target[key] = new List<object?> { existing, value };
                }
            }
            else
            {
                target[key] = value;
            }
        }
        return target;
    }

    private static OrderedDictionary<string, object?> ReplaceDict(
        OrderedDictionary<string, object?> target,
        IEnumerable<KeyValuePair<string, object?>> other,
        int depth)
    {
        if (depth > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        foreach (var (key, value) in other)
        {
            if (target.TryGetValue(key, out var existing)
                && existing is IReadOnlyDictionary<string, object?> existingDict
                && value is IReadOnlyDictionary<string, object?> valueDict)
            {
                var copy = new OrderedDictionary<string, object?>(existingDict);
                target[key] = ReplaceDict(copy, valueDict, depth + 1);
            }
            else
            {
                target[key] = value;
            }
        }
        return target;
    }
}
