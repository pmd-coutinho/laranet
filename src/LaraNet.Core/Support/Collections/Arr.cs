using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Arr</c>. A PHP array is a string-keyed dictionary (<see cref="System.Collections.Generic.OrderedDictionary{TKey, TValue}"/>
/// keeps insertion order, as PHP does; <see cref="Map"/> builds one) or a list (<see cref="List{T}"/> of <see cref="object"/>);
/// a numeric dot segment indexes a list. Values are <see cref="object"/>. Objects are not read by property name
/// (that needs reflection): implement <see cref="IDataSource"/>, or pass dictionaries. A dot path has at most 256
/// segments and nested data deeper than that is refused, so attacker-shaped keys cannot recurse or allocate without bound.
/// </summary>
public static class Arr
{
    /// <summary>Builds an insertion-ordered array from pairs.</summary>
    public static OrderedDictionary<string, object?> Map(params ReadOnlySpan<(string Key, object? Value)> pairs)
    {
        var result = new OrderedDictionary<string, object?>(pairs.Length);
        foreach (var (key, value) in pairs)
            result[key] = value;
        return result;
    }

    /// <summary><c>Arr::accessible($value)</c>: a dictionary, a list or an <see cref="IDataSource"/>.</summary>
    public static bool Accessible(object? value) => DataPath.Accessible(value);

    /// <summary><c>Arr::exists($array, $key)</c>: the key is present, even with a null value (a literal key, dots are not paths).</summary>
    public static bool Exists(object? array, string key) => DataPath.Exists(array, key);

    /// <summary><c>Arr::get($array, $key, $default)</c>: a literal key first, then a dot path.</summary>
    public static object? Get(object? array, string? key, object? @default = null) => DataPath.ArrGet(array, key, @default);

    /// <summary><c>Arr::get</c> with a typed result: returns <typeparamref name="T"/> when present; returns <c>default</c> when the key exists with a <c>null</c> value; returns <paramref name="default"/> when missing or incompatible.</summary>
    public static T? Get<T>(object? array, string key, T? @default = default)
    {
        var raw = DataPath.ArrGet(array, key, DataPath.Missing);
        if (ReferenceEquals(raw, DataPath.Missing))
            return @default;
        return raw is null ? default : raw is T found ? found : @default;
    }

    /// <summary><c>Arr::has($array, $keys)</c>: every key exists (literal or dot path; null values count).</summary>
    public static bool Has(object? array, string key) => DataPath.ArrHas(array, [key]);

    /// <inheritdoc cref="Has(object?, string)"/>
    public static bool Has(object? array, IEnumerable<string> keys) => DataPath.ArrHas(array, keys);

    /// <summary><c>Arr::hasAll</c>.</summary>
    public static bool HasAll(object? array, IEnumerable<string> keys) => DataPath.ArrHas(array, keys);

    /// <summary><c>Arr::hasAny</c>: at least one key exists.</summary>
    public static bool HasAny(object? array, IEnumerable<string> keys)
    {
        var list = keys.ToList();
        if (list.Count == 0 || !Accessible(array))
            return false;
        return list.Any(k => DataPath.ArrHas(array, [k]));
    }

    /// <summary><c>Arr::set($array, $key, $value)</c>: sets a dot path, creating the levels in between. A null key replaces nothing here (use the variable).</summary>
    public static IDictionary<string, object?> Set(IDictionary<string, object?> array, string key, object? value)
    {
        DataPath.Set(array, key, value);
        return array;
    }

    /// <summary><c>Arr::add($array, $key, $value)</c>: only when the key is missing or null.</summary>
    public static IDictionary<string, object?> Add(IDictionary<string, object?> array, string key, object? value)
    {
        if (Get(array, key) is null)
            Set(array, key, value);
        return array;
    }

    /// <summary><c>Arr::push($array, $key, ...$values)</c>: appends to the list at the dot path, creating it.</summary>
    public static IDictionary<string, object?> Push(IDictionary<string, object?> array, string? key, params ReadOnlySpan<object?> values)
    {
        var target = key is null ? array : Get(array, key);
        if (target is null)
        {
            target = new List<object?>();
            Set(array, key!, target);
        }
        if (target is IDictionary || target is not IList list || list.IsReadOnly || list.IsFixedSize)
            throw new InvalidOperationException($"Array value for key [{key}] must be a list, found {target.GetType().Name}.");
        foreach (var value in values)
            list.Add(value);
        return array;
    }

    /// <summary><c>Arr::forget($array, $keys)</c>: removes literal keys and dot paths.</summary>
    public static IDictionary<string, object?> Forget(IDictionary<string, object?> array, params IEnumerable<string> keys)
    {
        foreach (var key in keys)
            DataPath.Forget(array, key);
        return array;
    }

    /// <summary><c>Arr::pull($array, $key, $default)</c>: gets and removes.</summary>
    public static object? Pull(IDictionary<string, object?> array, string key, object? @default = null)
    {
        var value = Get(array, key, (object?)@default);
        Forget(array, key);
        return value;
    }

    /// <summary><c>Arr::dot($array, $prepend)</c>: nested non-empty arrays flattened to <c>a.b.c</c> keys; empty arrays stay.</summary>
    public static OrderedDictionary<string, object?> Dot(object? array, string prepend = "")
    {
        var builder = new Collection<string, object?>.Builder();
        DataPath.DotInto(builder, array, prepend, 0);
        var result = new OrderedDictionary<string, object?>();
        foreach (var (key, value) in builder.Build().Entries)
            result[key] = value;
        return result;
    }

    /// <summary><c>Arr::undot($array)</c>: the inverse of <see cref="Dot"/>. Nested sequential numeric keys (<c>0</c>, <c>1</c>, …) are rebuilt as lists, matching PHP.</summary>
    public static OrderedDictionary<string, object?> Undot(IEnumerable<KeyValuePair<string, object?>> array)
    {
        var result = new OrderedDictionary<string, object?>();
        foreach (var (key, value) in array)
            Set(result, key, value);
        var keys = new List<string>(result.Keys);
        foreach (var key in keys)
            result[key] = ToList(result[key], 1);
        return result;
    }

    /// <summary>Whether a value is a list (or a dictionary whose keys are exactly "0", "1", "2"… in order, which PHP treats as a list via <c>array_is_list</c>).</summary>
    public static bool IsList(object? value)
    {
        switch (value)
        {
            // Check dictionaries before IList: OrderedDictionary<string, object?> implements non-generic IList.
            case IReadOnlyDictionary<string, object?> ro:
                return Sequential(ro.Keys);
            case IDictionary<string, object?> rw:
                return Sequential(rw.Keys);
            case IDictionary dict:
                return SequentialObjects(dict.Keys);
            case IList:
                return true;
            default:
                return false;
        }

        static bool Sequential(IEnumerable<string> keys)
        {
            var i = 0;
            foreach (var key in keys)
            {
                if (key != i++.ToString(CultureInfo.InvariantCulture))
                    return false;
            }
            return true;
        }

        static bool SequentialObjects(ICollection keys)
        {
            var i = 0;
            foreach (var key in keys)
            {
                if (key is not int n || n != i)
                {
                    if (key is not string s || s != i.ToString(CultureInfo.InvariantCulture))
                        return false;
                }
                i++;
            }
            return true;
        }
    }

    /// <summary><c>Arr::isAssoc</c>: the keys are not 0, 1, 2…</summary>
    public static bool IsAssoc(object? value) => (value is IDictionary<string, object?> or IReadOnlyDictionary<string, object?> or IDictionary) && !IsList(value);

    /// <summary>Turns a sequential-key dictionary into the list PHP would hold, recursively; other values are returned as they are.</summary>
    public static object? ToList(object? value, int depth = 0)
    {
        if (depth > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        switch (value)
        {
            case IReadOnlyDictionary<string, object?> or IDictionary<string, object?>:
                var pairs = DataPath.Pairs(value).ToList();
                if (IsList(value))
                    return pairs.Select(p => ToList(p.Value, depth + 1)).ToList();
                var map = new OrderedDictionary<string, object?>();
                foreach (var (k, v) in pairs)
                    map[k] = ToList(v, depth + 1);
                return map;
            case IList list:
                return list.Cast<object?>().Select(v => ToList(v, depth + 1)).ToList();
            default:
                return value;
        }
    }

    /// <summary><c>Arr::wrap($value)</c>: null becomes an empty list, a list stays, anything else is wrapped.</summary>
    public static IList<T> Wrap<T>(T? value)
        => value is null ? [] : [value];

    /// <summary><c>Arr::wrap</c> for a value that may already be a list.</summary>
    public static IList<T> Wrap<T>(IEnumerable<T>? value) => value is null ? [] : value as IList<T> ?? [.. value];

    /// <summary><c>Arr::collapse</c>: lists of lists into one list.</summary>
    public static List<T> Collapse<T>(IEnumerable<IEnumerable<T>?> array)
    {
        var result = new List<T>();
        foreach (var inner in array)
        {
            if (inner is not null)
                result.AddRange(inner);
        }
        return result;
    }

    /// <summary><c>Arr::flatten($array, $depth)</c>: nested lists and dictionary values into one list; the depth is capped at 256.</summary>
    public static List<object?> Flatten(IEnumerable array, int depth = int.MaxValue)
    {
        var result = new List<object?>();
        FlattenInto(array, Math.Min(depth, DataPath.MaxSegments), result, 0);
        return result;
    }

    private static void FlattenInto(IEnumerable array, int depth, List<object?> result, int level)
    {
        if (level > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        foreach (var item in array)
        {
            var inner = item switch
            {
                IReadOnlyDictionary<string, object?> ro => ro.Values,
                IDictionary<string, object?> rw => rw.Values,
                string => null,
                IEnumerable e => e,
                _ => null,
            };
            if (inner is null)
                result.Add(item);
            else if (depth == 1)
            {
                foreach (var value in inner)
                    result.Add(value);
            }
            else
                FlattenInto(inner, depth - 1, result, level + 1);
        }
    }

    /// <summary><c>Arr::crossJoin(...$arrays)</c>: every combination.</summary>
    public static List<List<object?>> CrossJoin(params IEnumerable<object?>[] arrays)
    {
        var results = new List<List<object?>> { new() };
        foreach (var array in arrays)
        {
            var items = array.ToList();
            if (items.Count == 0)
                return [];
            var next = new List<List<object?>>(results.Count * items.Count);
            foreach (var product in results)
            {
                foreach (var item in items)
                    next.Add([.. product, item]);
            }
            results = next;
        }
        return results;
    }

    /// <summary><c>Arr::divide($array)</c>: the keys and the values.</summary>
    public static (List<string> Keys, List<object?> Values) Divide(IReadOnlyDictionary<string, object?> array)
        => ([.. array.Keys], [.. array.Values]);

    /// <summary><c>Arr::only($array, $keys)</c>.</summary>
    public static OrderedDictionary<string, object?> Only(IReadOnlyDictionary<string, object?> array, IEnumerable<string> keys)
    {
        var wanted = new HashSet<string>(keys, StringComparer.Ordinal);
        var result = new OrderedDictionary<string, object?>();
        foreach (var (k, v) in array)
        {
            if (wanted.Contains(k))
                result[k] = v;
        }
        return result;
    }

    /// <summary><c>Arr::onlyValues($array, $values)</c>: keeps only items whose values are in <paramref name="values"/>, preserving keys.</summary>
    public static OrderedDictionary<TKey, TValue> OnlyValues<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> array, IEnumerable<TValue> values, bool strict = false)
        where TKey : notnull
    {
        var wanted = values.ToList();
        var comparer = strict ? EqualityComparer<TValue>.Default : PhpCompare.EqualityFor<TValue>();
        var result = new OrderedDictionary<TKey, TValue>();
        foreach (var (k, v) in array)
        {
            if (wanted.Contains(v, comparer))
                result[k] = v;
        }
        return result;
    }

    /// <summary><c>Arr::onlyValues($array, $values)</c> for a list/sequence (returns matching values).</summary>
    public static List<T> OnlyValues<T>(IEnumerable<T> array, IEnumerable<T> values, bool strict = false)
    {
        var wanted = values.ToList();
        return [.. array.Where(v => wanted.Contains(v, strict ? EqualityComparer<T>.Default : PhpCompare.EqualityFor<T>()))];
    }

    /// <summary><c>Arr::except($array, $keys)</c>: literal keys and dot paths are removed from a copy.</summary>
    public static OrderedDictionary<string, object?> Except(IReadOnlyDictionary<string, object?> array, IEnumerable<string> keys)
    {
        var copy = DeepCopy(array);
        Forget(copy, keys);
        return copy;
    }

    /// <summary><c>Arr::exceptValues($array, $values)</c>: removes items whose values are in <paramref name="values"/>, preserving keys.</summary>
    public static OrderedDictionary<TKey, TValue> ExceptValues<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> array, IEnumerable<TValue> values, bool strict = false)
        where TKey : notnull
    {
        var unwanted = values.ToList();
        var comparer = strict ? EqualityComparer<TValue>.Default : PhpCompare.EqualityFor<TValue>();
        var result = new OrderedDictionary<TKey, TValue>();
        foreach (var (k, v) in array)
        {
            if (!unwanted.Contains(v, comparer))
                result[k] = v;
        }
        return result;
    }

    /// <summary><c>Arr::exceptValues($array, $values)</c> for a list/sequence (returns remaining values).</summary>
    public static List<T> ExceptValues<T>(IEnumerable<T> array, IEnumerable<T> values, bool strict = false)
    {
        var unwanted = values.ToList();
        return [.. array.Where(v => !unwanted.Contains(v, strict ? EqualityComparer<T>.Default : PhpCompare.EqualityFor<T>()))];
    }

    /// <summary><c>Arr::from($items)</c>: converts a dictionary, list, or sequence into a mutable <see cref="OrderedDictionary{TKey, TValue}"/> or <see cref="List{T}"/>.</summary>
    public static object From(object? items)
    {
        switch (items)
        {
            case null:
                return new List<object?>();
            case OrderedDictionary<string, object?> od:
                return DeepCopy(od);
            case IReadOnlyDictionary<string, object?> ro:
                return DeepCopy(ro);
            case IDictionary<string, object?> rw:
                var map = new OrderedDictionary<string, object?>();
                foreach (var (k, v) in rw)
                    map[k] = v;
                return map;
            case IDictionary dict:
                var map2 = new OrderedDictionary<string, object?>();
                foreach (DictionaryEntry entry in dict)
                    map2[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = entry.Value;
                return map2;
            case IEnumerable seq when items is not string:
                var list = new List<object?>();
                foreach (var item in seq)
                    list.Add(item);
                return list;
            default:
                throw new ArgumentException($"Items cannot be represented by an array (found {items.GetType().Name}).", nameof(items));
        }
    }

    /// <summary><c>Arr::mapSpread($array, $callback)</c>: unpacks each inner sequence into <paramref name="callback"/>.</summary>
    public static List<TOut> MapSpread<TIn, TOut>(IEnumerable<IReadOnlyList<TIn>> array, Func<TIn, TIn, TOut> callback)
    {
        var result = new List<TOut>();
        foreach (var chunk in array)
            result.Add(callback(chunk[0], chunk[1]));
        return result;
    }

    /// <inheritdoc cref="MapSpread{TIn, TOut}(IEnumerable{IReadOnlyList{TIn}}, Func{TIn, TIn, TOut})"/>
    public static List<TOut> MapSpread<TIn, TOut>(IEnumerable<IReadOnlyList<TIn>> array, Func<TIn, TIn, TIn, TOut> callback)
    {
        var result = new List<TOut>();
        foreach (var chunk in array)
            result.Add(callback(chunk[0], chunk[1], chunk[2]));
        return result;
    }

    private static OrderedDictionary<string, object?> DeepCopy(IReadOnlyDictionary<string, object?> array, int depth = 0)
    {
        if (depth > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        var copy = new OrderedDictionary<string, object?>();
        foreach (var (k, v) in array)
        {
            copy[k] = v switch
            {
                IReadOnlyDictionary<string, object?> ro => DeepCopy(ro, depth + 1),
                IList list and not Array => list.Cast<object?>().Select(i => i is IReadOnlyDictionary<string, object?> m ? DeepCopy(m, depth + 1) : i).ToList(),
                _ => v,
            };
        }
        return copy;
    }

    /// <summary><c>Arr::select($array, $keys)</c>: for a list of arrays, only the listed keys of each.</summary>
    public static List<OrderedDictionary<string, object?>> Select(IEnumerable<IReadOnlyDictionary<string, object?>> array, IEnumerable<string> keys)
    {
        var wanted = keys.ToList();
        return [.. array.Select(item =>
        {
            var row = new OrderedDictionary<string, object?>();
            foreach (var key in wanted)
            {
                if (item.TryGetValue(key, out var value))
                    row[key] = value;
            }
            return row;
        })];
    }

    /// <summary><c>Arr::pluck($array, $value, $key)</c>: dot paths, with the wildcard of <c>data_get</c>.</summary>
    public static List<object?> Pluck(IEnumerable<object?> array, string value)
        => [.. array.Select(item => DataPath.Get(item, value))];

    /// <summary><c>Arr::pluck($array, $value, $key)</c> keyed by another path.</summary>
    public static OrderedDictionary<string, object?> Pluck(IEnumerable<object?> array, string value, string key)
    {
        var result = new OrderedDictionary<string, object?>();
        foreach (var item in array)
            result[Convert.ToString(DataPath.Get(item, key), CultureInfo.InvariantCulture) ?? string.Empty] = DataPath.Get(item, value);
        return result;
    }

    /// <summary><c>Arr::keyBy($array, $keyBy)</c>.</summary>
    public static OrderedDictionary<string, object?> KeyBy(IEnumerable<object?> array, string keyBy)
    {
        var result = new OrderedDictionary<string, object?>();
        foreach (var item in array)
            result[Convert.ToString(DataPath.Get(item, keyBy), CultureInfo.InvariantCulture) ?? string.Empty] = item;
        return result;
    }

    /// <summary><c>Arr::prependKeysWith($array, $prependWith)</c>.</summary>
    public static OrderedDictionary<string, object?> PrependKeysWith(IReadOnlyDictionary<string, object?> array, string prependWith)
    {
        var result = new OrderedDictionary<string, object?>();
        foreach (var (k, v) in array)
            result[prependWith + k] = v;
        return result;
    }

    /// <summary><c>Arr::prepend($array, $value, $key)</c>: at the front.</summary>
    public static OrderedDictionary<string, object?> Prepend(IReadOnlyDictionary<string, object?> array, object? value, string key)
    {
        var result = new OrderedDictionary<string, object?> { [key] = value };
        foreach (var (k, v) in array)
        {
            if (k != key)
                result[k] = v;
        }
        return result;
    }

    /// <summary><c>Arr::first($array, $callback, $default)</c>.</summary>
    public static T? First<T>(IEnumerable<T> array, Func<T, bool>? callback = null, T? @default = default)
    {
        foreach (var item in array)
        {
            if (callback is null || callback(item))
                return item;
        }
        return @default;
    }

    /// <summary><c>Arr::last($array, $callback, $default)</c>.</summary>
    public static T? Last<T>(IEnumerable<T> array, Func<T, bool>? callback = null, T? @default = default)
    {
        T? found = @default;
        foreach (var item in array)
        {
            if (callback is null || callback(item))
                found = item;
        }
        return found;
    }

    /// <summary><c>Arr::take($array, $limit)</c>: the first items, or the last with a negative limit.</summary>
    public static List<T> Take<T>(IEnumerable<T> array, int limit)
    {
        var list = array as IList<T> ?? [.. array];
        return limit < 0 ? [.. list.Skip(Math.Max(list.Count + limit, 0))] : [.. list.Take(limit)];
    }

    /// <summary><c>Arr::every</c>.</summary>
    public static bool Every<T>(IEnumerable<T> array, Func<T, int, bool> callback)
    {
        var i = 0;
        foreach (var item in array)
        {
            if (!callback(item, i++))
                return false;
        }
        return true;
    }

    /// <summary><c>Arr::some</c>.</summary>
    public static bool Some<T>(IEnumerable<T> array, Func<T, int, bool> callback)
    {
        var i = 0;
        foreach (var item in array)
        {
            if (callback(item, i++))
                return true;
        }
        return false;
    }

    /// <summary><c>Arr::sole($array, $callback)</c>.</summary>
    public static T Sole<T>(IEnumerable<T> array, Func<T, bool>? callback = null)
    {
        var items = callback is null ? array.ToList() : array.Where(callback).ToList();
        return items.Count switch
        {
            0 => throw new ItemNotFoundException(),
            1 => items[0],
            var n => throw new MultipleItemsFoundException(n),
        };
    }

    /// <summary><c>Arr::where($array, $callback)</c>: the pairs the callback accepts.</summary>
    public static OrderedDictionary<string, object?> Where(IReadOnlyDictionary<string, object?> array, Func<object?, string, bool> callback)
    {
        var result = new OrderedDictionary<string, object?>();
        foreach (var (k, v) in array)
        {
            if (callback(v, k))
                result[k] = v;
        }
        return result;
    }

    /// <summary><c>Arr::reject</c>.</summary>
    public static OrderedDictionary<string, object?> Reject(IReadOnlyDictionary<string, object?> array, Func<object?, string, bool> callback)
        => Where(array, (v, k) => !callback(v, k));

    /// <summary><c>Arr::whereNotNull</c>.</summary>
    public static OrderedDictionary<string, object?> WhereNotNull(IReadOnlyDictionary<string, object?> array)
        => Where(array, (v, _) => v is not null);

    /// <summary><c>Arr::partition($array, $callback)</c>.</summary>
    public static (List<T> Passed, List<T> Failed) Partition<T>(IEnumerable<T> array, Func<T, bool> callback)
    {
        var passed = new List<T>();
        var failed = new List<T>();
        foreach (var item in array)
            (callback(item) ? passed : failed).Add(item);
        return (passed, failed);
    }

    /// <summary><c>Arr::join($array, $glue, $finalGlue)</c>.</summary>
    public static string Join(IEnumerable<object?> array, string glue, string finalGlue = "")
    {
        var items = array.Select(Text).ToList();
        if (finalGlue.Length == 0)
            return string.Join(glue, items);
        return items.Count switch
        {
            0 => string.Empty,
            1 => items[0],
            _ => string.Join(glue, items.Take(items.Count - 1)) + finalGlue + items[^1],
        };
    }

    private static string Text(object? value)
        => value switch
        {
            null => string.Empty,
            bool b => b ? "1" : string.Empty,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };

    /// <summary><c>Arr::random($array, $number)</c>: one random item; throws on an empty list.</summary>
    public static T Random<T>(IReadOnlyList<T> array)
    {
        if (array.Count == 0)
            throw new ArgumentException("You requested 1 items, but there are only 0 items available.");
        return array[RandomNumberGenerator.GetInt32(array.Count)];
    }

    /// <summary><c>Arr::random($array, $number)</c>: distinct items (in the array's order unless <paramref name="shuffled"/>).</summary>
    public static List<T> Random<T>(IReadOnlyList<T> array, int number, bool shuffled = true)
    {
        if (number > array.Count)
            throw new ArgumentException($"You requested {number} items, but there are only {array.Count} items available.");
        var picked = Enumerable.Range(0, array.Count).ToArray();
        RandomNumberGenerator.Shuffle(picked.AsSpan());
        var chosen = picked.Take(number);
        return [.. (shuffled ? chosen : chosen.OrderBy(i => i)).Select(i => array[i])];
    }

    /// <summary><c>Arr::shuffle($array)</c>: a Fisher–Yates shuffle with the operating system's random generator.</summary>
    public static List<T> Shuffle<T>(IEnumerable<T> array)
    {
        var list = array.ToList();
        RandomNumberGenerator.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list));
        return list;
    }

    /// <summary><c>Arr::sort($array, $callback)</c>: a stable ascending sort of a list.</summary>
    public static List<T> Sort<T>(IEnumerable<T> array, Func<T, object?>? callback = null)
        => [.. array.OrderBy(callback ?? (v => v), PhpCompare.ComparerFor<object?>())];

    /// <summary><c>Arr::sortDesc</c>.</summary>
    public static List<T> SortDesc<T>(IEnumerable<T> array, Func<T, object?>? callback = null)
        => [.. array.OrderByDescending(callback ?? (v => v), PhpCompare.ComparerFor<object?>())];

    /// <summary><c>Arr::sortRecursiveDesc($array)</c>: descending recursive sort.</summary>
    public static object? SortRecursiveDesc(object? array) => SortRecursive(array, descending: true);

    /// <summary><c>Arr::sortRecursive($array, $descending)</c>: sorts by key at each level for associative arrays and by value for lists.</summary>
    public static object? SortRecursive(object? array, bool descending = false, int depth = 0)
    {
        if (depth > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        var order = PhpCompare.ComparerFor<object?>();
        switch (array)
        {
            case IReadOnlyDictionary<string, object?> or IDictionary<string, object?>:
                var pairs = DataPath.Pairs(array).Select(p => new KeyValuePair<string, object?>(p.Key, SortRecursive(p.Value, descending, depth + 1))).ToList();
                var map = new OrderedDictionary<string, object?>();
                IEnumerable<KeyValuePair<string, object?>> sorted = IsList(array)
                    ? (descending ? pairs.OrderByDescending(p => p.Value, order) : pairs.OrderBy(p => p.Value, order))
                    : (descending ? pairs.OrderByDescending(p => p.Key, order) : pairs.OrderBy(p => p.Key, order));
                if (IsList(array))
                    return sorted.Select(p => p.Value).ToList();
                foreach (var (k, v) in sorted)
                    map[k] = v;
                return map;
            case IList list:
                var items = list.Cast<object?>().Select(v => SortRecursive(v, descending, depth + 1)).ToList();
                return descending ? items.OrderByDescending(v => v, order).ToList() : items.OrderBy(v => v, order).ToList();
            default:
                return array;
        }
    }

    // ------------------------------------------------------------------------------------------ typed getters

    /// <summary><c>Arr::string($array, $key, $default)</c>: throws when the value is not a string.</summary>
    public static string String(object? array, string key, string? @default = null) => Typed<string>(array, key, @default, "string");

    /// <summary><c>Arr::integer</c>.</summary>
    public static int Integer(object? array, string key, int? @default = null)
    {
        var value = Get(array, key, (object?)@default);
        return value switch { int i => i, long l when l is >= int.MinValue and <= int.MaxValue => (int)l, _ => throw Wrong(key, "integer", value) };
    }

    /// <summary><c>Arr::float</c>.</summary>
    public static double Float(object? array, string key, double? @default = null)
    {
        var value = Get(array, key, (object?)@default);
        return value switch { double d => d, float f => f, _ => throw Wrong(key, "float", value) };
    }

    /// <summary><c>Arr::boolean</c>.</summary>
    public static bool Boolean(object? array, string key, bool? @default = null)
    {
        var value = Get(array, key, (object?)@default);
        return value is bool b ? b : throw Wrong(key, "boolean", value);
    }

    /// <summary><c>Arr::array</c>: a list or dictionary.</summary>
    public static object Array_(object? array, string key, object? @default = null)
    {
        var value = Get(array, key, (object?)@default);
        return value is not null && Accessible(value) ? value : throw Wrong(key, "array", value);
    }

    private static T Typed<T>(object? array, string key, T? @default, string name)
    {
        var value = Get(array, key, (object?)@default);
        return value is T typed ? typed : throw Wrong(key, name, value);
    }

    private static InvalidOperationException Wrong(string key, string expected, object? value)
        => new($"Array value for key [{key}] must be {(expected is "integer" or "array" ? "an" : "a")} {expected}, {(value is null ? "null" : value.GetType().Name)} given.");

    // ------------------------------------------------------------------------------------------ query string, CSS

    /// <summary><c>Arr::query($array)</c>: <c>http_build_query</c> with RFC 3986 encoding; null values are skipped, booleans are 1 and 0.</summary>
    public static string Query(IReadOnlyDictionary<string, object?> array)
    {
        var parts = new List<string>();
        foreach (var (key, value) in array)
            QueryInto(parts, Uri.EscapeDataString(key), value, 0);
        return string.Join('&', parts);
    }

    private static void QueryInto(List<string> parts, string prefix, object? value, int depth)
    {
        if (depth > DataPath.MaxSegments)
            throw new InvalidOperationException("The data is nested too deeply.");
        switch (value)
        {
            case null:
                return;
            case IReadOnlyDictionary<string, object?> or IDictionary<string, object?>:
                foreach (var (k, v) in DataPath.Pairs(value))
                    QueryInto(parts, prefix + "%5B" + Uri.EscapeDataString(k) + "%5D", v, depth + 1);
                return;
            case IList list:
                for (var i = 0; i < list.Count; i++)
                    QueryInto(parts, prefix + "%5B" + i.ToString(CultureInfo.InvariantCulture) + "%5D", list[i], depth + 1);
                return;
            case bool b:
                parts.Add(prefix + "=" + (b ? "1" : "0"));
                return;
            default:
                parts.Add(prefix + "=" + Uri.EscapeDataString(Text(value)));
                return;
        }
    }

    /// <summary><c>Arr::toCssClasses($array)</c>: string items always, <c>class => condition</c> pairs when the condition is true.</summary>
    public static string ToCssClasses(IEnumerable<object?> array)
    {
        var classes = new List<string>();
        foreach (var item in array)
        {
            switch (item)
            {
                case KeyValuePair<string, bool> pair:
                    if (pair.Value)
                        classes.Add(pair.Key);
                    break;
                case ValueTuple<string, bool> tuple:
                    if (tuple.Item2)
                        classes.Add(tuple.Item1);
                    break;
                case string s:
                    classes.Add(s);
                    break;
            }
        }
        return string.Join(' ', classes);
    }

    /// <summary><c>Arr::toCssStyles($array)</c>: each style ends with a semicolon.</summary>
    public static string ToCssStyles(IEnumerable<object?> array)
    {
        var styles = new List<string>();
        foreach (var item in array)
        {
            switch (item)
            {
                case KeyValuePair<string, bool> pair:
                    if (pair.Value)
                        styles.Add(pair.Key.TrimEnd(';') + ";");
                    break;
                case ValueTuple<string, bool> tuple:
                    if (tuple.Item2)
                        styles.Add(tuple.Item1.TrimEnd(';') + ";");
                    break;
                case string s:
                    styles.Add(s.TrimEnd(';') + ";");
                    break;
            }
        }
        return string.Join(' ', styles);
    }

    // ------------------------------------------------------------------------------------------ data_*

    /// <summary><c>data_get($target, $key, $default)</c>: <c>*</c> collects every item, <c>{first}</c> and <c>{last}</c> pick an end.</summary>
    public static object? DataGet(object? target, string? key, object? @default = null) => DataPath.Get(target, key, @default);

    /// <summary><c>data_set($target, $key, $value, $overwrite)</c>.</summary>
    public static object? DataSet(object? target, string key, object? value, bool overwrite = true)
    {
        DataPath.Set(target, key, value, overwrite);
        return target;
    }

    /// <summary><c>data_fill</c>: sets only what is missing.</summary>
    public static object? DataFill(object? target, string key, object? value) => DataSet(target, key, value, false);

    /// <summary><c>data_forget</c>.</summary>
    public static object? DataForget(object? target, string key)
    {
        DataPath.Forget(target, key);
        return target;
    }
}
