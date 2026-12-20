using System.Security.Cryptography;

namespace LaraNet.Core.Support;

public sealed partial class Collection<TKey, TValue>
{
    private static IEqualityComparer<TValue> ValueEquality => PhpCompare.EqualityFor<TValue>();

    private static IComparer<TValue> ValueOrder => PhpCompare.ComparerFor<TValue>();

    // ------------------------------------------------------------------------------------------ map

    /// <summary><c>map($callback)</c>: keys are kept.</summary>
    public Collection<TKey, TResult> Map<TResult>(Func<TValue, TResult> callback)
    {
        EnsureMaterialized();
        var values = new List<TResult>(_values.Count);
        foreach (var value in _values)
            values.Add(callback(value));
        return new Collection<TKey, TResult>(values, _keys is null ? null : [.. _keys]);
    }

    /// <summary><c>map($callback)</c> with the key.</summary>
    public Collection<TKey, TResult> Map<TResult>(Func<TValue, TKey, TResult> callback)
    {
        EnsureMaterialized();
        var values = new List<TResult>(_values.Count);
        for (var i = 0; i < _values.Count; i++)
            values.Add(callback(_values[i], KeyAt(i)));
        return new Collection<TKey, TResult>(values, _keys is null ? null : [.. _keys]);
    }

    /// <summary><c>mapWithKeys($callback)</c>: each call yields the new key and value; a repeated key replaces.</summary>
    public Collection<TNewKey, TResult> MapWithKeys<TNewKey, TResult>(Func<TValue, TKey, KeyValuePair<TNewKey, TResult>> callback) where TNewKey : notnull
    {
        var builder = new Collection<TNewKey, TResult>.Builder(_values.Count);
        for (var i = 0; i < _values.Count; i++)
        {
            var (key, value) = callback(_values[i], KeyAt(i));
            builder.Put(key, value);
        }
        return builder.Build();
    }

    /// <inheritdoc cref="MapWithKeys{TNewKey, TResult}(Func{TValue, TKey, KeyValuePair{TNewKey, TResult}})"/>
    public Collection<TNewKey, TResult> MapWithKeys<TNewKey, TResult>(Func<TValue, KeyValuePair<TNewKey, TResult>> callback) where TNewKey : notnull
        => MapWithKeys<TNewKey, TResult>((v, _) => callback(v));

    /// <summary><c>flatMap($callback)</c>: maps, then collapses one level.</summary>
    public Collection<int, TResult> FlatMap<TResult>(Func<TValue, IEnumerable<TResult>> callback)
    {
        var values = new List<TResult>();
        foreach (var value in _values)
            values.AddRange(callback(value));
        return Collection<int, TResult>.FromValues(values);
    }

    /// <summary><c>mapToGroups($callback)</c>: each call yields a group key and a value.</summary>
    public Collection<TGroup, Collection<int, TResult>> MapToGroups<TGroup, TResult>(Func<TValue, TKey, KeyValuePair<TGroup, TResult>> callback) where TGroup : notnull
    {
        var groups = new Collection<TGroup, Collection<int, TResult>>.Builder();
        var lists = new Dictionary<TGroup, List<TResult>>();
        var order = new List<TGroup>();
        for (var i = 0; i < _values.Count; i++)
        {
            var (group, value) = callback(_values[i], KeyAt(i));
            if (!lists.TryGetValue(group, out var list))
            {
                lists[group] = list = [];
                order.Add(group);
            }
            list.Add(value);
        }
        foreach (var group in order)
            groups.Append(group, Collection<int, TResult>.FromValues(lists[group]));
        return groups.Build();
    }

    /// <summary><c>each($callback)</c>: stops when the callback returns false.</summary>
    public Collection<TKey, TValue> Each(Func<TValue, TKey, bool> callback)
    {
        for (var i = 0; i < _values.Count; i++)
        {
            if (!callback(_values[i], KeyAt(i)))
                break;
        }
        return this;
    }

    /// <summary><c>each($callback)</c>.</summary>
    public Collection<TKey, TValue> Each(Action<TValue> callback)
    {
        foreach (var value in _values.ToArray())
            callback(value);
        return this;
    }

    /// <summary><c>each($callback)</c> with the key.</summary>
    public Collection<TKey, TValue> Each(Action<TValue, TKey> callback)
    {
        for (var i = 0; i < _values.Count; i++)
            callback(_values[i], KeyAt(i));
        return this;
    }

    // ------------------------------------------------------------------------------------------ filter

    /// <summary><c>filter($callback)</c>: keeps the items the callback accepts, with their keys.</summary>
    public Collection<TKey, TValue> Filter(Func<TValue, bool> callback)
    {
        EnsureMaterialized();
        if (IntKeys && _keys is null)
        {
            var values = new List<TValue>();
            List<TKey>? keys = null;
            for (var i = 0; i < _values.Count; i++)
            {
                var item = _values[i];
                if (callback(item))
                {
                    if (keys is null && values.Count != i)
                    {
                        keys = new List<TKey>(values.Capacity);
                        for (var j = 0; j < values.Count; j++)
                            keys.Add(FromInt(j));
                    }
                    keys?.Add(FromInt(i));
                    values.Add(item);
                }
            }
            return new Collection<TKey, TValue>(values, keys);
        }
        var result = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            if (callback(_values[i]))
                result.Append(KeyAt(i), _values[i]);
        }
        return result.Build();
    }

    /// <summary><c>filter($callback)</c> with the key.</summary>
    public Collection<TKey, TValue> Filter(Func<TValue, TKey, bool> callback)
    {
        var result = new Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            if (callback(_values[i], KeyAt(i)))
                result.Append(KeyAt(i), _values[i]);
        }
        return result.Build();
    }

    /// <summary><c>filter()</c> with no callback: drops the falsy values (null, false, 0, <c>""</c>, <c>"0"</c>, empty collections).</summary>
    public Collection<TKey, TValue> Filter() => Filter(v => PhpCompare.Truthy(v));

    /// <summary><c>reject($callback)</c>.</summary>
    public Collection<TKey, TValue> Reject(Func<TValue, bool> callback) => Filter(v => !callback(v));

    /// <summary><c>reject($callback)</c> with the key.</summary>
    public Collection<TKey, TValue> Reject(Func<TValue, TKey, bool> callback) => Filter((v, k) => !callback(v, k));

    /// <summary><c>where($key, $operator, $value)</c> with a typed selector: <c>=</c>/<c>==</c> and <c>!=</c>/<c>&lt;&gt;</c> compare loosely for <see cref="object"/> fields, <c>===</c>/<c>!==</c> never; the others order.</summary>
    public Collection<TKey, TValue> Where<TField>(Func<TValue, TField> selector, string @operator, TField value)
    {
        var test = Operator<TField>(@operator);
        return Filter(item => test(selector(item), value));
    }

    /// <summary><c>where($key, $value)</c> (the <c>=</c> operator).</summary>
    public Collection<TKey, TValue> Where<TField>(Func<TValue, TField> selector, TField value) => Where(selector, "=", value);

    /// <summary><c>where</c> on a dot path of dictionary items (<c>Arr.DataGet</c>).</summary>
    public Collection<TKey, TValue> Where(string path, string @operator, object? value)
        => Filter(item => Operator<object?>(@operator)(DataPath.Get(item, path), value));

    /// <summary><c>where($key, $value)</c> on a dot path.</summary>
    public Collection<TKey, TValue> Where(string path, object? value) => Where(path, "=", value);

    /// <summary><c>whereStrict</c>.</summary>
    public Collection<TKey, TValue> WhereStrict<TField>(Func<TValue, TField> selector, TField value) => Where(selector, "===", value);

    /// <summary><c>whereNull($key)</c>.</summary>
    public Collection<TKey, TValue> WhereNull<TField>(Func<TValue, TField?> selector) => Filter(item => selector(item) is null);

    /// <summary><c>whereNotNull($key)</c>.</summary>
    public Collection<TKey, TValue> WhereNotNull<TField>(Func<TValue, TField?> selector) => Filter(item => selector(item) is not null);

    /// <summary><c>whereNull</c> on a dot path.</summary>
    public Collection<TKey, TValue> WhereNull(string path) => Filter(item => DataPath.Get(item, path) is null);

    /// <summary><c>whereNotNull</c> on a dot path.</summary>
    public Collection<TKey, TValue> WhereNotNull(string path) => Filter(item => DataPath.Get(item, path) is not null);

    /// <summary><c>whereIn($key, $values)</c>.</summary>
    public Collection<TKey, TValue> WhereIn<TField>(Func<TValue, TField> selector, IEnumerable<TField> values, bool strict = false)
    {
        var list = values.ToList();
        var comparer = strict ? EqualityComparer<TField>.Default : PhpCompare.EqualityFor<TField>();
        return Filter(item => list.Contains(selector(item), comparer));
    }

    /// <summary><c>whereNotIn($key, $values)</c>.</summary>
    public Collection<TKey, TValue> WhereNotIn<TField>(Func<TValue, TField> selector, IEnumerable<TField> values, bool strict = false)
    {
        var list = values.ToList();
        var comparer = strict ? EqualityComparer<TField>.Default : PhpCompare.EqualityFor<TField>();
        return Filter(item => !list.Contains(selector(item), comparer));
    }

    /// <summary><c>whereBetween($key, [$min, $max])</c>.</summary>
    public Collection<TKey, TValue> WhereBetween<TField>(Func<TValue, TField> selector, TField min, TField max)
    {
        var order = PhpCompare.ComparerFor<TField>();
        return Filter(item => order.Compare(selector(item), min) >= 0 && order.Compare(selector(item), max) <= 0);
    }

    /// <summary><c>whereNotBetween</c>.</summary>
    public Collection<TKey, TValue> WhereNotBetween<TField>(Func<TValue, TField> selector, TField min, TField max)
    {
        var order = PhpCompare.ComparerFor<TField>();
        return Filter(item => order.Compare(selector(item), min) < 0 || order.Compare(selector(item), max) > 0);
    }

    /// <summary><c>whereInstanceOf($class)</c>.</summary>
    public Collection<TKey, TOut> WhereInstanceOf<TOut>()
    {
        var result = new Collection<TKey, TOut>.Builder();
        for (var i = 0; i < _values.Count; i++)
        {
            if (_values[i] is TOut matched)
                result.Append(KeyAt(i), matched);
        }
        return result.Build();
    }

    internal static Func<T, T, bool> Operator<T>(string op)
    {
        var order = PhpCompare.ComparerFor<T>();
        var equality = PhpCompare.EqualityFor<T>();
        return op switch
        {
            "=" or "==" => (a, b) => equality.Equals(a, b),
            "!=" or "<>" => (a, b) => !equality.Equals(a, b),
            "===" => (a, b) => EqualityComparer<T>.Default.Equals(a, b),
            "!==" => (a, b) => !EqualityComparer<T>.Default.Equals(a, b),
            "<" => (a, b) => order.Compare(a, b) < 0,
            ">" => (a, b) => order.Compare(a, b) > 0,
            "<=" => (a, b) => order.Compare(a, b) <= 0,
            ">=" => (a, b) => order.Compare(a, b) >= 0,
            _ => throw new ArgumentException($"Unknown operator '{op}'.", nameof(op)),
        };
    }

    // ------------------------------------------------------------------------------------------ pluck, key, group

    /// <summary><c>pluck($value)</c>: a list of the selected values.</summary>
    public Collection<int, TResult> Pluck<TResult>(Func<TValue, TResult> selector)
    {
        EnsureMaterialized();
        var values = new List<TResult>(_values.Count);
        foreach (var item in _values)
            values.Add(selector(item));
        return Collection<int, TResult>.AdoptValues(values);
    }

    /// <summary><c>pluck($value, $key)</c>: keyed by the second selector.</summary>
    public Collection<TNewKey, TResult> Pluck<TNewKey, TResult>(Func<TValue, TResult> selector, Func<TValue, TNewKey> keySelector) where TNewKey : notnull
    {
        EnsureMaterialized();
        var map = new OrderedDictionary<TNewKey, TResult>(_values.Count);
        foreach (var item in _values)
            map[keySelector(item)] = selector(item);
        return Collection<TNewKey, TResult>.FromOrderedDictionary(map);
    }

    /// <summary><c>pluck('a.b')</c> on dictionary or list items: a dot path, with <c>*</c> wildcards (<see cref="Arr.DataGet"/>).</summary>
    public Collection<int, object?> Pluck(string path)
    {
        EnsureMaterialized();
        var values = new List<object?>(_values.Count);
        foreach (var item in _values)
            values.Add(DataPath.Get(item, path));
        return Collection<int, object?>.AdoptValues(values);
    }

    /// <summary><c>pluck($value, $key)</c> on dot paths; keys are the stringified key values.</summary>
    public Collection<string, object?> Pluck(string path, string keyPath)
    {
        EnsureMaterialized();
        var map = new OrderedDictionary<string, object?>(_values.Count);
        foreach (var item in _values)
            map[Convert.ToString(DataPath.Get(item, keyPath), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty] = DataPath.Get(item, path);
        return Collection<string, object?>.FromOrderedDictionary(map);
    }

    /// <summary><c>keyBy($callback)</c>: a later item with the same key replaces the earlier.</summary>
    public Collection<TNewKey, TValue> KeyBy<TNewKey>(Func<TValue, TNewKey> keySelector) where TNewKey : notnull
    {
        EnsureMaterialized();
        var map = new OrderedDictionary<TNewKey, TValue>(_values.Count);
        foreach (var item in _values)
            map[keySelector(item)] = item;
        return Collection<TNewKey, TValue>.FromOrderedDictionary(map);
    }

    /// <summary><c>keyBy('a.b')</c> on dot paths; keys are stringified.</summary>
    public Collection<string, TValue> KeyBy(string path)
        => KeyBy(item => Convert.ToString(DataPath.Get(item, path), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);

    /// <summary><c>groupBy($callback)</c>: groups are collections of the items (keys dropped unless <paramref name="preserveKeys"/>).</summary>
    public Collection<TGroup, Collection<TKey, TValue>> GroupBy<TGroup>(Func<TValue, TGroup> groupSelector, bool preserveKeys = false) where TGroup : notnull
    {
        var groups = new Dictionary<TGroup, Builder>();
        var order = new List<TGroup>();
        for (var i = 0; i < _values.Count; i++)
        {
            var group = groupSelector(_values[i]);
            if (!groups.TryGetValue(group, out var builder))
            {
                groups[group] = builder = new Builder();
                order.Add(group);
            }
            if (preserveKeys || !IntKeys)
                builder.Append(KeyAt(i), _values[i]);
            else
                builder.Append((TKey)(object)builder.Count, _values[i]);
        }
        var result = new Collection<TGroup, Collection<TKey, TValue>>.Builder(order.Count);
        foreach (var group in order)
            result.Append(group, groups[group].Build());
        return result.Build();
    }

    /// <summary><c>groupBy('a.b')</c> on dot paths; group keys are stringified (a null group key becomes <c>""</c>).</summary>
    public Collection<string, Collection<TKey, TValue>> GroupBy(string path, bool preserveKeys = false)
        => GroupBy(item => Convert.ToString(DataPath.Get(item, path), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, preserveKeys);

    /// <summary><c>countBy($callback)</c>.</summary>
    public Collection<TGroup, int> CountBy<TGroup>(Func<TValue, TGroup> groupSelector) where TGroup : notnull
    {
        var builder = new Collection<TGroup, int>.Builder();
        var counts = new Dictionary<TGroup, int>();
        var order = new List<TGroup>();
        foreach (var item in _values)
        {
            var group = groupSelector(item);
            if (counts.TryGetValue(group, out var count))
                counts[group] = count + 1;
            else
            {
                counts[group] = 1;
                order.Add(group);
            }
        }
        foreach (var group in order)
            builder.Append(group, counts[group]);
        return builder.Build();
    }

    // ------------------------------------------------------------------------------------------ slice and chunk

    /// <summary><c>chunk($size)</c>: chunks keep the keys of their items; the result is a list of chunks.</summary>
    public Collection<int, Collection<TKey, TValue>> Chunk(int size)
    {
        var chunks = new List<Collection<TKey, TValue>>();
        if (size <= 0)
            return Collection<int, Collection<TKey, TValue>>.FromValues(chunks);
        for (var start = 0; start < _values.Count; start += size)
            chunks.Add(Window(start, Math.Min(size, _values.Count - start)));
        return Collection<int, Collection<TKey, TValue>>.FromValues(chunks);
    }

    /// <summary><c>chunkWhile($callback)</c>: a new chunk starts when the callback (value, key, chunk so far) returns false.</summary>
    public Collection<int, Collection<TKey, TValue>> ChunkWhile(Func<TValue, TKey, Collection<TKey, TValue>, bool> callback)
    {
        var chunks = new List<Collection<TKey, TValue>>();
        Builder? current = null;
        Collection<TKey, TValue>? snapshot = null;
        for (var i = 0; i < _values.Count; i++)
        {
            if (current is null)
            {
                current = new Builder();
                current.Append(KeyAt(i), _values[i]);
                continue;
            }
            snapshot = current.Build();
            if (callback(_values[i], KeyAt(i), snapshot))
            {
                current = new Builder();
                foreach (var (k, v) in snapshot.Entries)
                    current.Append(k, v);
                current.Append(KeyAt(i), _values[i]);
            }
            else
            {
                chunks.Add(snapshot);
                current = new Builder();
                current.Append(KeyAt(i), _values[i]);
            }
        }
        if (current is not null)
            chunks.Add(current.Build());
        return Collection<int, Collection<TKey, TValue>>.FromValues(chunks);
    }

    /// <summary><c>sliding($size, $step)</c>: overlapping windows (keys of the windows are 0, 1, 2…, items keep their keys).</summary>
    public Collection<int, Collection<TKey, TValue>> Sliding(int size = 2, int step = 1)
    {
        if (size < 1)
            throw new ArgumentOutOfRangeException(nameof(size), "The size must be at least 1.");
        if (step < 1)
            throw new ArgumentOutOfRangeException(nameof(step), "The step must be at least 1.");
        var windows = new List<Collection<TKey, TValue>>();
        for (var start = 0; start + size <= _values.Count; start += step)
            windows.Add(Window(start, size));
        return Collection<int, Collection<TKey, TValue>>.FromValues(windows);
    }

    /// <summary><c>split($numberOfGroups)</c>: that many groups, the first ones one longer when it does not divide evenly; keys are reset.</summary>
    public Collection<int, Collection<int, TValue>> Split(int numberOfGroups)
    {
        var groups = new List<Collection<int, TValue>>();
        if (_values.Count == 0 || numberOfGroups < 1)
            return Collection<int, Collection<int, TValue>>.FromValues(groups);
        var groupSize = (int)Math.Ceiling(_values.Count / (double)numberOfGroups);
        for (var start = 0; start < _values.Count; start += groupSize)
            groups.Add(Collection<int, TValue>.FromValues(_values.Skip(start).Take(groupSize)));
        return Collection<int, Collection<int, TValue>>.FromValues(groups);
    }

    /// <summary><c>splitIn($numberOfGroups)</c>: chunks of the size that fills <paramref name="numberOfGroups"/> groups, the last one smaller.</summary>
    public Collection<int, Collection<TKey, TValue>> SplitIn(int numberOfGroups)
        => Chunk((int)Math.Ceiling(_values.Count / (double)numberOfGroups));

    private Collection<TKey, TValue> Window(int start, int count)
    {
        var values = _values.GetRange(start, count);
        if (_keys is null)
        {
            if (start == 0)
                return new Collection<TKey, TValue>(values, null);
            var keys = new List<TKey>(count);
            for (var i = 0; i < count; i++)
                keys.Add((TKey)(object)(start + i));
            return new Collection<TKey, TValue>(values, keys);
        }
        return new Collection<TKey, TValue>(values, _keys.GetRange(start, count));
    }

    /// <summary><c>partition($callback)</c>: (passing, failing), both with their keys.</summary>
    public (Collection<TKey, TValue> Passed, Collection<TKey, TValue> Failed) Partition(Func<TValue, bool> callback)
    {
        var passed = new Builder();
        var failed = new Builder();
        for (var i = 0; i < _values.Count; i++)
            (callback(_values[i]) ? passed : failed).Append(KeyAt(i), _values[i]);
        return (passed.Build(), failed.Build());
    }

    /// <summary><c>take($limit)</c>: the first items, or with a negative limit the last ones.</summary>
    public Collection<TKey, TValue> Take(int limit)
        => limit < 0 ? Window(Math.Max(_values.Count + limit, 0), Math.Min(-limit, _values.Count)) : Window(0, Math.Min(limit, _values.Count));

    /// <summary><c>skip($count)</c>.</summary>
    public Collection<TKey, TValue> Skip(int count) => Window(Math.Min(Math.Max(count, 0), _values.Count), Math.Max(_values.Count - Math.Max(count, 0), 0));

    /// <summary><c>slice($offset, $length)</c>: keys are kept.</summary>
    public Collection<TKey, TValue> Slice(int offset, int? length = null)
    {
        var (from, count) = Mb.Window(_values.Count, offset, length);
        return Window(from, count);
    }

    /// <summary><c>forPage($page, $perPage)</c>.</summary>
    public Collection<TKey, TValue> ForPage(int page, int perPage) => Slice(Math.Max(page - 1, 0) * perPage, perPage);

    /// <summary><c>takeUntil($callback)</c>.</summary>
    public Collection<TKey, TValue> TakeUntil(Func<TValue, bool> callback)
    {
        var count = 0;
        while (count < _values.Count && !callback(_values[count]))
            count++;
        return Window(0, count);
    }

    /// <summary><c>takeWhile($callback)</c>.</summary>
    public Collection<TKey, TValue> TakeWhile(Func<TValue, bool> callback) => TakeUntil(v => !callback(v));

    /// <summary><c>skipUntil($callback)</c>.</summary>
    public Collection<TKey, TValue> SkipUntil(Func<TValue, bool> callback)
    {
        var count = 0;
        while (count < _values.Count && !callback(_values[count]))
            count++;
        return Window(count, _values.Count - count);
    }

    /// <summary><c>skipWhile($callback)</c>.</summary>
    public Collection<TKey, TValue> SkipWhile(Func<TValue, bool> callback) => SkipUntil(v => !callback(v));

    /// <summary><c>nth($step, $offset)</c>: every <paramref name="step"/>th item.</summary>
    public Collection<int, TValue> Nth(int step, int offset = 0)
    {
        var result = new List<TValue>();
        for (int i = 0, position = 0; i < _values.Count; i++)
        {
            if (position++ % step == offset)
                result.Add(_values[i]);
        }
        return Collection<int, TValue>.FromValues(result);
    }

    /// <summary><c>only($keys)</c>.</summary>
    public Collection<TKey, TValue> Only(IEnumerable<TKey> keys)
    {
        var wanted = new HashSet<TKey>(keys);
        return Filter((_, key) => wanted.Contains(key));
    }

    /// <summary><c>except($keys)</c>.</summary>
    public Collection<TKey, TValue> Except(IEnumerable<TKey> keys)
    {
        var unwanted = new HashSet<TKey>(keys);
        return Filter((_, key) => !unwanted.Contains(key));
    }

    // ------------------------------------------------------------------------------------------ order

    /// <summary><c>reverse()</c>: keys are kept (so int keys are no longer 0, 1, 2…).</summary>
    public Collection<TKey, TValue> Reverse()
    {
        var result = new Builder(_values.Count);
        for (var i = _values.Count - 1; i >= 0; i--)
            result.Append(KeyAt(i), _values[i]);
        return result.Build();
    }

    /// <summary><c>shuffle()</c>: a Fisher–Yates shuffle with the operating system's random generator (Laravel seeds <c>shuffle()</c>, which is not secure).</summary>
    public Collection<TKey, TValue> Shuffle()
    {
        var order = Enumerable.Range(0, _values.Count).ToArray();
        RandomNumberGenerator.Shuffle(order.AsSpan());
        var result = new Builder(_values.Count);
        foreach (var i in order)
            result.Append(KeyAt(i), _values[i]);
        return result.Build();
    }

    /// <summary><c>random()</c>: one random value; throws when empty.</summary>
    public TValue Random()
    {
        if (_values.Count == 0)
            throw new InvalidOperationException("You requested 1 items, but there are only 0 items available.");
        return _values[RandomNumberGenerator.GetInt32(_values.Count)];
    }

    /// <summary><c>random($number)</c>: that many distinct items in their original order, with keys when <paramref name="preserveKeys"/>.</summary>
    public Collection<TKey, TValue> Random(int number, bool preserveKeys = true)
    {
        if (number > _values.Count)
            throw new InvalidOperationException($"You requested {number} items, but there are only {_values.Count} items available.");
        var picked = Enumerable.Range(0, _values.Count).ToArray();
        RandomNumberGenerator.Shuffle(picked.AsSpan());
        var chosen = picked.Take(number).OrderBy(i => i).ToList();
        var result = new Builder(number);
        var next = 0;
        foreach (var i in chosen)
            result.Append(preserveKeys || !IntKeys ? KeyAt(i) : (TKey)(object)next++, _values[i]);
        return result.Build();
    }

    private Collection<TKey, TValue> SortedBy(Comparison<int> comparison)
    {
        var order = Enumerable.Range(0, _values.Count).ToArray();
        Array.Sort(order, (a, b) =>
        {
            var c = comparison(a, b);
            return c != 0 ? c : a.CompareTo(b); // PHP 8's sort is stable
        });
        var result = new Builder(_values.Count);
        foreach (var i in order)
            result.Append(KeyAt(i), _values[i]);
        return result.Build();
    }

    /// <summary><c>sort()</c>: ascending, stable, keys kept.</summary>
    public Collection<TKey, TValue> Sort() => Sort(ValueOrder);

    /// <summary><c>sort($callback)</c>.</summary>
    public Collection<TKey, TValue> Sort(IComparer<TValue> comparer) => SortedBy((a, b) => comparer.Compare(_values[a], _values[b]));

    /// <summary><c>sort($callback)</c> with a comparison function.</summary>
    public Collection<TKey, TValue> Sort(Comparison<TValue> comparison) => SortedBy((a, b) => comparison(_values[a], _values[b]));

    /// <summary><c>sortDesc()</c>.</summary>
    public Collection<TKey, TValue> SortDesc() => SortedBy((a, b) => ValueOrder.Compare(_values[b], _values[a]));

    /// <summary><c>sortBy($callback)</c>: ordered by what the selector returns, stable.</summary>
    public Collection<TKey, TValue> SortBy<TField>(Func<TValue, TField> selector, bool descending = false)
    {
        var order = PhpCompare.ComparerFor<TField>();
        var keys = _values.Select(selector).ToArray();
        return SortedBy((a, b) => descending ? order.Compare(keys[b], keys[a]) : order.Compare(keys[a], keys[b]));
    }

    /// <summary><c>sortByDesc($callback)</c>.</summary>
    public Collection<TKey, TValue> SortByDesc<TField>(Func<TValue, TField> selector) => SortBy(selector, true);

    /// <summary><c>sortBy([[$a, 'asc'], [$b, 'desc']])</c>: several criteria in order.</summary>
    public Collection<TKey, TValue> SortBy(params IEnumerable<SortCriterion<TValue>> criteria)
    {
        var list = criteria.Select(c => c.Bind(_values)).ToArray();
        return SortedBy((a, b) =>
        {
            foreach (var compare in list)
            {
                var c = compare(a, b);
                if (c != 0)
                    return c;
            }
            return 0;
        });
    }

    /// <summary><c>sortBy('a.b')</c> on a dot path.</summary>
    public Collection<TKey, TValue> SortBy(string path, bool descending = false) => SortBy(item => DataPath.Get(item, path), descending);

    /// <summary><c>sortKeys()</c>.</summary>
    public Collection<TKey, TValue> SortKeys(bool descending = false)
    {
        var order = PhpCompare.ComparerFor<TKey>();
        return SortedBy((a, b) => descending ? order.Compare(KeyAt(b), KeyAt(a)) : order.Compare(KeyAt(a), KeyAt(b)));
    }

    /// <summary><c>sortKeysDesc()</c>.</summary>
    public Collection<TKey, TValue> SortKeysDesc() => SortKeys(true);

    /// <summary><c>sortKeysUsing($callback)</c>.</summary>
    public Collection<TKey, TValue> SortKeysUsing(Comparison<TKey> comparison) => SortedBy((a, b) => comparison(KeyAt(a), KeyAt(b)));

    // ------------------------------------------------------------------------------------------ sets

    /// <summary><c>unique()</c>: the first of each equal value, keys kept. Typed collections use a hash set; <see cref="object"/> collections compare loosely, in order.</summary>
    public Collection<TKey, TValue> Unique() => Unique(v => v);

    /// <summary><c>unique($callback)</c>.</summary>
    public Collection<TKey, TValue> Unique<TField>(Func<TValue, TField> selector) => UniqueCore(selector, PhpCompare.EqualityFor<TField>());

    /// <summary><c>uniqueStrict()</c>.</summary>
    public Collection<TKey, TValue> UniqueStrict() => UniqueStrict(v => v);

    /// <summary><c>uniqueStrict($callback)</c>: compared with <c>===</c>, so <c>1</c> and <c>"1"</c> differ.</summary>
    public Collection<TKey, TValue> UniqueStrict<TField>(Func<TValue, TField> selector) => UniqueCore(selector, EqualityComparer<TField>.Default);

    /// <summary><c>unique('a.b')</c> on a dot path.</summary>
    public Collection<TKey, TValue> Unique(string path) => Unique(item => DataPath.Get(item, path));

    private Collection<TKey, TValue> UniqueCore<TField>(Func<TValue, TField> selector, IEqualityComparer<TField> comparer)
    {
        var result = new Builder();
        if (typeof(TField) == typeof(object))
        {
            var seen = new List<TField>();
            for (var i = 0; i < _values.Count; i++)
            {
                var id = selector(_values[i]);
                if (seen.Contains(id, comparer))
                    continue;
                seen.Add(id);
                result.Append(KeyAt(i), _values[i]);
            }
        }
        else
        {
            var seen = new HashSet<TField>(comparer);
            for (var i = 0; i < _values.Count; i++)
            {
                if (seen.Add(selector(_values[i])))
                    result.Append(KeyAt(i), _values[i]);
            }
        }
        return result.Build();
    }

    /// <summary><c>duplicates()</c>: the values that occur again, keyed by the position of the repeat.</summary>
    public Collection<TKey, TValue> Duplicates()
    {
        var result = new Builder();
        var seen = new List<TValue>();
        var comparer = ValueEquality;
        var duplicated = new HashSet<int>();
        for (var i = 0; i < _values.Count; i++)
        {
            if (seen.Contains(_values[i], comparer))
                result.Append(KeyAt(i), _values[i]);
            else
                seen.Add(_values[i]);
        }
        _ = duplicated;
        return result.Build();
    }

    /// <summary><c>diff($items)</c>: values that are not in the other items (compared by value, keys kept).</summary>
    public Collection<TKey, TValue> Diff(IEnumerable<TValue> other)
    {
        var list = other.ToList();
        var comparer = ValueEquality;
        return Filter(v => !list.Contains(v, comparer));
    }

    /// <summary><c>diffKeys($items)</c>.</summary>
    public Collection<TKey, TValue> DiffKeys(IEnumerable<TKey> otherKeys) => Except(otherKeys);

    /// <summary><c>diffAssoc($items)</c>: pairs that are not in the other.</summary>
    public Collection<TKey, TValue> DiffAssoc(Collection<TKey, TValue> other)
    {
        var comparer = ValueEquality;
        return Filter((v, k) => !(other.TryGetValue(k, out var o) && comparer.Equals(o, v)));
    }

    /// <summary><c>intersect($items)</c>.</summary>
    public Collection<TKey, TValue> Intersect(IEnumerable<TValue> other)
    {
        var list = other.ToList();
        var comparer = ValueEquality;
        return Filter(v => list.Contains(v, comparer));
    }

    /// <summary><c>intersectByKeys($items)</c>.</summary>
    public Collection<TKey, TValue> IntersectByKeys(IEnumerable<TKey> otherKeys) => Only(otherKeys);

    /// <summary><c>intersectAssoc($items)</c>.</summary>
    public Collection<TKey, TValue> IntersectAssoc(Collection<TKey, TValue> other)
    {
        var comparer = ValueEquality;
        return Filter((v, k) => other.TryGetValue(k, out var o) && comparer.Equals(o, v));
    }

    /// <summary><c>union($items)</c>: this collection's keys win.</summary>
    public Collection<TKey, TValue> Union(Collection<TKey, TValue> other)
    {
        var result = Copy();
        foreach (var (key, value) in other.Entries)
            result.Add(key, value);
        return result;
    }

    /// <summary><c>merge($items)</c>: with int keys the other items are appended and renumbered; with other keys, the other's values replace.</summary>
    public Collection<TKey, TValue> Merge(Collection<TKey, TValue> other)
    {
        if (IntKeys)
        {
            var values = new List<TValue>(_values.Count + other._values.Count);
            values.AddRange(_values);
            values.AddRange(other._values);
            return new Collection<TKey, TValue>(values, null);
        }
        var result = Copy();
        foreach (var (key, value) in other.Entries)
            result.Put(key, value);
        return result;
    }

    /// <summary><c>concat($items)</c>: appends values with the next integer keys.</summary>
    public Collection<TKey, TValue> Concat(IEnumerable<TValue> items)
    {
        var result = Copy();
        if (!IntKeys)
            throw new InvalidOperationException("Concat needs int keys; use Merge for a keyed collection.");
        foreach (var item in items)
            result.Push(item);
        return result;
    }

    /// <summary><c>replace($items)</c>: values of the other win for a shared key, new keys are appended.</summary>
    public Collection<TKey, TValue> Replace(Collection<TKey, TValue> other)
    {
        var result = Copy();
        foreach (var (key, value) in other.Entries)
            result.Put(key, value);
        return result;
    }

    /// <summary>A copy that can be changed without changing this collection.</summary>
    public Collection<TKey, TValue> Copy() => new([.. _values], _keys is null ? null : [.. _keys]);

    /// <summary><c>zip($items)</c>: pairs of this collection's value and the other's at the same position (<c>default</c> when the other is shorter).</summary>
    public Collection<int, (TValue Left, TOther? Right)> Zip<TOther>(IEnumerable<TOther> other)
    {
        var right = other.ToList();
        var result = new List<(TValue, TOther?)>(_values.Count);
        for (var i = 0; i < _values.Count; i++)
            result.Add((_values[i], i < right.Count ? right[i] : default));
        return Collection<int, (TValue, TOther?)>.FromValues(result);
    }

    /// <summary><c>pad($size, $value)</c>: pads to at least <paramref name="size"/> items (to the left when negative), as a list.</summary>
    public Collection<int, TValue> Pad(int size, TValue value)
    {
        var padding = Math.Abs(size) - _values.Count;
        if (padding <= 0)
            return Values();
        var result = new List<TValue>(Math.Abs(size));
        if (size < 0)
            result.AddRange(Enumerable.Repeat(value, padding));
        result.AddRange(_values);
        if (size > 0)
            result.AddRange(Enumerable.Repeat(value, padding));
        return Collection<int, TValue>.FromValues(result);
    }

    /// <summary><c>crossJoin($items)</c>: every combination with the other list.</summary>
    public Collection<int, (TValue Left, TOther Right)> CrossJoin<TOther>(IEnumerable<TOther> other)
    {
        var right = other.ToList();
        var result = new List<(TValue, TOther)>(_values.Count * right.Count);
        foreach (var l in _values)
        {
            foreach (var r in right)
                result.Add((l, r));
        }
        return Collection<int, (TValue, TOther)>.FromValues(result);
    }

    /// <summary><c>multiply($n)</c>: this collection's values repeated.</summary>
    public Collection<int, TValue> Multiply(int count)
    {
        var result = new List<TValue>(_values.Count * Math.Max(count, 0));
        for (var i = 0; i < count; i++)
            result.AddRange(_values);
        return Collection<int, TValue>.FromValues(result);
    }

    /// <summary><c>flatten($depth)</c>: nested collections, lists and arrays (never strings) into one list. Depth is capped at <see cref="MaxDepth"/>.</summary>
    public Collection<int, object?> Flatten(int depth = int.MaxValue)
    {
        var result = new List<object?>();
        foreach (var item in _values)
            FlattenInto(item, Math.Min(depth, MaxDepth), 0, result);
        return Collection<int, object?>.FromValues(result);
    }

    /// <summary>How deep <see cref="Flatten"/> and the dot helpers follow nested data, so that a self-referencing structure cannot loop or exhaust the stack.</summary>
    public const int MaxDepth = 256;

    private static void FlattenInto(object? item, int depth, int level, List<object?> result)
    {
        if (item is System.Collections.IEnumerable enumerable and not string)
        {
            if (level >= depth)
            {
                foreach (var inner in enumerable)
                    result.Add(inner);
                return;
            }
            if (level > MaxDepth)
                throw new InvalidOperationException($"The data is nested deeper than {MaxDepth} levels.");
            foreach (var inner in enumerable)
                FlattenInto(inner, depth, level + 1, result);
            return;
        }
        result.Add(item);
    }

    /// <summary><c>collapse()</c>: a collection of lists into one list.</summary>
    public Collection<int, TItem> Collapse<TItem>()
    {
        var result = new List<TItem>();
        foreach (var item in _values)
        {
            if (item is IEnumerable<TItem> inner)
                result.AddRange(inner);
        }
        return Collection<int, TItem>.FromValues(result);
    }

    // ------------------------------------------------------------------------------------------ control flow

    /// <summary><c>pipe($callback)</c>.</summary>
    public TResult Pipe<TResult>(Func<Collection<TKey, TValue>, TResult> callback) => callback(this);

    /// <summary><c>pipeThrough($callbacks)</c>.</summary>
    public object? PipeThrough(IEnumerable<Func<object?, object?>> callbacks)
        => callbacks.Aggregate((object?)this, (carry, callback) => callback(carry));

    /// <summary><c>tap($callback)</c>.</summary>
    public Collection<TKey, TValue> Tap(Action<Collection<TKey, TValue>> callback)
    {
        callback(Copy());
        return this;
    }

    /// <summary><c>when($condition, $callback, $default)</c>.</summary>
    public Collection<TKey, TValue> When(bool condition, Func<Collection<TKey, TValue>, Collection<TKey, TValue>> callback, Func<Collection<TKey, TValue>, Collection<TKey, TValue>>? @default = null)
        => condition ? callback(this) : @default?.Invoke(this) ?? this;

    /// <summary><c>unless($condition, $callback, $default)</c>.</summary>
    public Collection<TKey, TValue> Unless(bool condition, Func<Collection<TKey, TValue>, Collection<TKey, TValue>> callback, Func<Collection<TKey, TValue>, Collection<TKey, TValue>>? @default = null)
        => When(!condition, callback, @default);

    /// <summary><c>whenEmpty</c>.</summary>
    public Collection<TKey, TValue> WhenEmpty(Func<Collection<TKey, TValue>, Collection<TKey, TValue>> callback, Func<Collection<TKey, TValue>, Collection<TKey, TValue>>? @default = null)
        => When(IsEmpty(), callback, @default);

    /// <summary><c>whenNotEmpty</c>.</summary>
    public Collection<TKey, TValue> WhenNotEmpty(Func<Collection<TKey, TValue>, Collection<TKey, TValue>> callback, Func<Collection<TKey, TValue>, Collection<TKey, TValue>>? @default = null)
        => When(IsNotEmpty(), callback, @default);

    /// <summary><c>unlessEmpty</c>.</summary>
    public Collection<TKey, TValue> UnlessEmpty(Func<Collection<TKey, TValue>, Collection<TKey, TValue>> callback, Func<Collection<TKey, TValue>, Collection<TKey, TValue>>? @default = null)
        => WhenNotEmpty(callback, @default);

    /// <summary><c>unlessNotEmpty</c>.</summary>
    public Collection<TKey, TValue> UnlessNotEmpty(Func<Collection<TKey, TValue>, Collection<TKey, TValue>> callback, Func<Collection<TKey, TValue>, Collection<TKey, TValue>>? @default = null)
        => WhenEmpty(callback, @default);

    /// <summary><c>ensure($type)</c>: throws when an item is not a <typeparamref name="TType"/>.</summary>
    public Collection<TKey, TValue> Ensure<TType>()
    {
        foreach (var item in _values)
        {
            if (item is not TType)
                throw new InvalidOperationException($"Collection should only include [{typeof(TType).FullName}] items, but '{item?.GetType().FullName ?? "null"}' found.");
        }
        return this;
    }

    // ------------------------------------------------------------------------------------------ dot paths

    /// <summary><c>dot()</c>: nested dictionaries and lists flattened to <c>a.b.c</c> keys (depth bounded by <see cref="MaxDepth"/>).</summary>
    public Collection<string, object?> Dot()
    {
        var result = new Collection<string, object?>.Builder();
        for (var i = 0; i < _values.Count; i++)
            {
            var key = Convert.ToString(KeyAt(i), System.Globalization.CultureInfo.InvariantCulture)!;
            DataPath.AddDot(result, _values[i], key, key + ".", 0);
        }
        return result.Build();
    }
}

/// <summary>One ordering rule for <see cref="Collection{TKey, TValue}.SortBy(IEnumerable{SortCriterion{TValue}})"/>.</summary>
public abstract class SortCriterion<TItem>
{
    internal abstract Func<int, int, int> Bind(IReadOnlyList<TItem> items);

    /// <summary>Order by what <paramref name="selector"/> returns.</summary>
    public static SortCriterion<TItem> By<TField>(Func<TItem, TField> selector, bool descending = false) => new Typed<TField>(selector, descending);

    private sealed class Typed<TField>(Func<TItem, TField> selector, bool descending) : SortCriterion<TItem>
    {
        internal override Func<int, int, int> Bind(IReadOnlyList<TItem> items)
        {
            var order = PhpCompare.ComparerFor<TField>();
            var keys = new TField[items.Count];
            for (var i = 0; i < keys.Length; i++)
                keys[i] = selector(items[i]);
            return (a, b) => descending ? order.Compare(keys[b], keys[a]) : order.Compare(keys[a], keys[b]);
        }
    }
}

/// <summary><c>Collection</c> methods that need the value type to be a map key or a number.</summary>
public static class CollectionExtensions
{
    /// <summary><c>flip()</c>: values become keys and keys become values.</summary>
    public static Collection<TValue, TKey> Flip<TKey, TValue>(this Collection<TKey, TValue> source) where TKey : notnull where TValue : notnull
    {
        var result = new Collection<TValue, TKey>.Builder(source.Count);
        foreach (var (key, value) in source.Entries)
            result.Put(value, key);
        return result.Build();
    }

    /// <summary><c>combine($values)</c>: this collection's values are the keys.</summary>
    public static Collection<TValue, TOther> Combine<TKey, TValue, TOther>(this Collection<TKey, TValue> keys, IEnumerable<TOther> values)
        where TKey : notnull where TValue : notnull
    {
        var other = values.ToList();
        var result = new Collection<TValue, TOther>.Builder(keys.Count);
        var i = 0;
        foreach (var key in keys)
        {
            if (i >= other.Count)
                break;
            result.Put(key, other[i++]);
        }
        return result.Build();
    }
}
