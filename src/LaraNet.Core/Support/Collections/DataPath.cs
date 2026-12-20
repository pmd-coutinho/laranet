using System.Collections;
using System.Globalization;

namespace LaraNet.Core.Support;

/// <summary>
/// An object that answers dot-path lookups by string key without reflection: Laravel's <c>data_get($object, 'name')</c>
/// reads a property by name, which C# cannot do without reflection, so a type opts in by implementing this (a source
/// generator or a hand-written switch). <see cref="Collection{TKey, TValue}"/> implements it.
/// </summary>
public interface IDataSource
{
    /// <summary>Looks a member up by name.</summary>
    bool TryGetData(string key, out object? value);
}

/// <summary>
/// The dot-path walker behind <see cref="Arr"/>'s <c>Get</c>/<c>Set</c>/<c>Has</c>/<c>Forget</c>/<c>Dot</c>/<c>Undot</c> and
/// <c>data_get</c> and friends. Containers are string-keyed dictionaries (<see cref="IReadOnlyDictionary{TKey, TValue}"/>,
/// <see cref="IDictionary{TKey, TValue}"/>), lists (a numeric segment is an index) and <see cref="IDataSource"/>.
/// A path has at most <see cref="MaxSegments"/> segments and the walkers recurse at most as deep, so no input can make
/// them loop, overflow the stack or build an unbounded structure.
/// </summary>
internal static class DataPath
{
    public const int MaxSegments = Collection<int, int>.MaxDepth;
    internal static readonly object Missing = new();

    public static string[] Segments(string key)
    {
        var dots = 0;
        foreach (var c in key)
        {
            if (c == '.' && ++dots >= MaxSegments)
                throw new ArgumentException($"A dot path may have at most {MaxSegments} segments.", nameof(key));
        }
        return key.Split('.');
    }

    public static bool Accessible(object? value)
        => value is IReadOnlyDictionary<string, object?> or IDictionary<string, object?> or IDataSource
            || (value is IList and not Array { Rank: > 1 });

    /// <summary>Arr::exists for a container and a segment; the value is set when it exists.</summary>
    public static bool TryGet(object? container, string key, out object? value)
    {
        switch (container)
        {
            case IReadOnlyDictionary<string, object?> ro:
                return ro.TryGetValue(key, out value);
            case IDictionary<string, object?> rw:
                return rw.TryGetValue(key, out value);
            case IDataSource source:
                return source.TryGetData(key, out value);
            case IList list:
                if (TryIndex(key, out var index) && index >= 0 && index < list.Count)
                {
                    value = list[index];
                    return true;
                }
                break;
        }
        value = null;
        return false;
    }

    private static bool TryIndex(string key, out int index)
        => int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index) && (key.Length == 1 || key[0] != '0');

    public static bool Exists(object? container, string key) => TryGet(container, key, out _);

    /// <summary>The first and last key of a container, for <c>{first}</c> and <c>{last}</c>.</summary>
    private static string? EdgeKey(object? container, bool first)
    {
        IEnumerable<string>? keys = container switch
        {
            IReadOnlyDictionary<string, object?> ro => ro.Keys,
            IDictionary<string, object?> rw => rw.Keys,
            IList list => Enumerable.Range(0, list.Count).Select(i => i.ToString(CultureInfo.InvariantCulture)),
            _ => null,
        };
        if (keys is null)
            return null;
        return first ? keys.FirstOrDefault() : keys.LastOrDefault();
    }

    /// <summary><c>Arr::get($array, $key, $default)</c> (no wildcards).</summary>
    public static object? ArrGet(object? array, string? key, object? @default)
    {
        if (!Accessible(array))
            return @default;
        if (key is null)
            return array;
        if (TryGet(array, key, out var direct))
            return direct;
        if (!key.Contains('.'))
            return @default;
        var current = array;
        foreach (var segment in Segments(key))
        {
            if (Accessible(current) && TryGet(current, segment, out var next))
                current = next;
            else
                return @default;
        }
        return current;
    }

    /// <summary><c>Arr::has($array, $keys)</c>.</summary>
    public static bool ArrHas(object? array, IEnumerable<string> keys)
    {
        var list = keys.ToList();
        if (!Accessible(array) || list.Count == 0 || IsEmptyContainer(array))
            return false;
        foreach (var key in list)
        {
            if (TryGet(array, key, out _))
                continue;
            var sub = array;
            foreach (var segment in Segments(key))
            {
                if (Accessible(sub) && TryGet(sub, segment, out var next))
                    sub = next;
                else
                    return false;
            }
        }
        return true;
    }

    private static bool IsEmptyContainer(object? value)
        => value switch
        {
            IReadOnlyDictionary<string, object?> ro => ro.Count == 0,
            IDictionary<string, object?> rw => rw.Count == 0,
            IList l => l.Count == 0,
            _ => false,
        };

    /// <summary><c>data_get($target, $key, $default)</c>: also walks object-like items, <c>*</c> and <c>{first}</c>/<c>{last}</c>.</summary>
    public static object? Get(object? target, string? key, object? @default = null)
    {
        if (key is null)
            return target;
        return GetSegments(target, Segments(key), 0, @default);
    }

    private static object? GetSegments(object? target, string[] segments, int from, object? @default)
    {
        for (var i = from; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment == "*")
            {
                IEnumerable? items = target switch
                {
                    IReadOnlyDictionary<string, object?> ro => ro.Values,
                    IDictionary<string, object?> rw => rw.Values,
                    string => null,
                    IEnumerable e when target is IList or IDataSource or Collection<int, object?> => e,
                    IEnumerable e => e,
                    _ => null,
                };
                if (target is IDataSource and IEnumerable all)
                    items = all;
                if (items is null)
                    return @default;
                var result = new List<object?>();
                foreach (var item in items)
                    result.Add(GetSegments(item, segments, i + 1, @default));
                return Array.IndexOf(segments, "*", i + 1) >= 0 ? Collapse(result) : result;
            }
            segment = segment switch
            {
                "\\*" => "*",
                "\\{first}" => "{first}",
                "\\{last}" => "{last}",
                "{first}" => EdgeKey(target, true) ?? segment,
                "{last}" => EdgeKey(target, false) ?? segment,
                _ => segment,
            };
            if (Accessible(target) && TryGet(target, segment, out var next))
                target = next;
            else
                return @default;
        }
        return target;
    }

    private static List<object?> Collapse(List<object?> lists)
    {
        var result = new List<object?>();
        foreach (var item in lists)
        {
            if (item is IEnumerable e and not string)
            {
                foreach (var inner in e)
                    result.Add(inner);
            }
        }
        return result;
    }

    // ------------------------------------------------------------------------------------------ writing

    private static IDictionary<string, object?> NewMap() => new OrderedDictionary<string, object?>();

    /// <summary><c>Arr::set</c> / <c>data_set</c> / <c>data_fill</c>: sets a dot path, creating the missing levels (and replacing non-containers on the way).</summary>
    public static void Set(object? target, string key, object? value, bool overwrite = true)
    {
        var segments = Segments(key);
        SetSegments(target, segments, 0, value, overwrite);
    }

    private static void SetSegments(object? target, string[] segments, int at, object? value, bool overwrite)
    {
        var segment = segments[at];
        if (segment == "*")
        {
            IEnumerable<object?>? items = target switch
            {
                IDictionary<string, object?> rw => rw.Values.ToList(),
                IList list => list.Cast<object?>().ToList(),
                _ => null,
            };
            if (items is null)
                return;
            foreach (var item in items)
            {
                if (at + 1 < segments.Length)
                    SetSegments(item, segments, at + 1, value, overwrite);
                else if (overwrite)
                    throw new InvalidOperationException("A trailing '*' cannot be assigned.");
            }
            return;
        }
        if (at == segments.Length - 1)
        {
            if (!overwrite && TryGet(target, segment, out var existing) && existing is not null)
                return;
            Assign(target, segment, value);
            return;
        }
        if (!(TryGet(target, segment, out var child) && child is not null && IsWritableContainer(child)))
        {
            if (!overwrite && child is not null && !IsWritableContainer(child))
            {
                // data_fill only fills what is missing: a scalar in the way stays.
                if (TryGet(target, segment, out _))
                    return;
            }
            child = NewMap();
            Assign(target, segment, child);
        }
        SetSegments(child, segments, at + 1, value, overwrite);
    }

    private static bool IsWritableContainer(object? value) => value is IDictionary<string, object?> || (value is IList { IsReadOnly: false, IsFixedSize: false });

    private static void Assign(object? container, string key, object? value)
    {
        switch (container)
        {
            case IDictionary<string, object?> map:
                map[key] = value;
                break;
            case IList list when !list.IsReadOnly && !list.IsFixedSize && TryIndex(key, out var index):
                if (index < list.Count)
                    list[index] = value;
                else if (index == list.Count)
                    list.Add(value);
                else
                    throw new ArgumentOutOfRangeException(nameof(key), $"Cannot set index {index} of a list with {list.Count} items (PHP would leave a gap; use a dictionary).");
                break;
            case IList list when !list.IsReadOnly && !list.IsFixedSize:
                throw new ArgumentException($"Cannot use the key '{key}' on a list.", nameof(key));
            default:
                throw new InvalidOperationException("The target cannot be written to.");
        }
    }

    /// <summary><c>Arr::forget</c> / <c>data_forget</c>.</summary>
    public static void Forget(object? target, string key)
    {
        if (Remove(target, key))
            return;
        ForgetSegments(target, Segments(key), 0);
    }

    private static bool Remove(object? container, string key)
    {
        switch (container)
        {
            case IDictionary<string, object?> map when map.ContainsKey(key):
                map.Remove(key);
                return true;
            case IList { IsReadOnly: false, IsFixedSize: false } list when TryIndex(key, out var index) && index < list.Count:
                list.RemoveAt(index);
                return true;
        }
        return false;
    }

    private static void ForgetSegments(object? target, string[] segments, int at)
    {
        var segment = segments[at];
        if (segment == "*")
        {
            IEnumerable<object?>? items = target switch
            {
                IDictionary<string, object?> rw => rw.Values.ToList(),
                IList list => list.Cast<object?>().ToList(),
                _ => null,
            };
            if (items is null || at + 1 >= segments.Length)
                return;
            foreach (var item in items)
                ForgetSegments(item, segments, at + 1);
            return;
        }
        if (at == segments.Length - 1)
        {
            Remove(target, segment);
            return;
        }
        if (TryGet(target, segment, out var child) && Accessible(child))
            ForgetSegments(child, segments, at + 1);
    }

    // ------------------------------------------------------------------------------------------ dot / undot

    /// <summary><c>Arr::dot</c>: appends the flattened pairs of <paramref name="data"/> to <paramref name="results"/>.</summary>
    public static void DotInto(Collection<string, object?>.Builder results, object? data, string prefix, int depth)
    {
        if (depth > MaxSegments)
            throw new InvalidOperationException($"The data is nested deeper than {MaxSegments} levels.");
        foreach (var (key, value) in Pairs(data))
            AddDot(results, value, prefix + key, prefix + key + ".", depth);
    }

    internal static void AddDot(Collection<string, object?>.Builder results, object? value, string newKey, string childPrefix, int depth)
    {
        if (value is not null && Accessible(value) && value is not IDataSource && !IsEmptyContainer(value))
            DotInto(results, value, childPrefix, depth + 1);
        else
            results.Put(newKey, value);
    }

    public static IEnumerable<KeyValuePair<string, object?>> Pairs(object? data)
    {
        switch (data)
        {
            case IReadOnlyDictionary<string, object?> ro:
                foreach (var pair in ro)
                    yield return pair;
                break;
            case IDictionary<string, object?> rw:
                foreach (var pair in rw)
                    yield return pair;
                break;
            case IList list:
                for (var i = 0; i < list.Count; i++)
                    yield return new(i.ToString(CultureInfo.InvariantCulture), list[i]);
                break;
        }
    }
}
