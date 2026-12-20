using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LaraNet.Core.Support;

/// <summary>Factories for <see cref="Collection{TKey, TValue}"/> and <see cref="LazyCollection{TKey, TValue}"/> (<c>collect()</c>, <c>Collection::times</c>, <c>Collection::range</c>).</summary>
public static class Collection
{
    /// <summary><c>collect($items)</c>: a list collection, keys 0, 1, 2…</summary>
    public static Collection<int, T> Make<T>(IEnumerable<T> items) => Collection<int, T>.FromValues(items);

    /// <summary><c>collect()</c> from the params.</summary>
    public static Collection<int, T> Of<T>(params ReadOnlySpan<T> items) => Collection<int, T>.FromValues(items.ToArray());

    /// <summary><c>collect($array)</c> from keyed pairs; a later pair with the same key replaces an earlier one, as in a PHP array.</summary>
    public static Collection<TKey, TValue> Make<TKey, TValue>(IEnumerable<KeyValuePair<TKey, TValue>> items) where TKey : notnull
        => Collection<TKey, TValue>.FromPairs(items);

    /// <summary><c>collect($dictionary)</c>.</summary>
    public static Collection<TKey, TValue> Make<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> items) where TKey : notnull
        => Collection<TKey, TValue>.FromPairs(items);

    /// <summary><c>Collection::wrap($value)</c>: a collection is returned as is, anything else wrapped.</summary>
    public static Collection<int, T> Wrap<T>(T value) => Collection<int, T>.FromValues([value]);

    /// <summary><c>Collection::empty()</c>: an empty list collection.</summary>
    public static Collection<int, T> Empty<T>() => new();

    /// <summary><c>Collection::fromJson($json)</c>: AOT-safe deserialization using a source-generated <see cref="JsonTypeInfo{T}"/>.</summary>
    public static Collection<int, T> FromJson<T>(string json, JsonTypeInfo<List<T>> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var list = JsonSerializer.Deserialize(json, typeInfo) ?? [];
        return Collection<int, T>.AdoptValues(list);
    }

    /// <summary><c>Collection::times($number, $callback)</c>: callback arguments are 1 to <paramref name="count"/>.</summary>
    public static Collection<int, T> Times<T>(int count, Func<int, T> callback)
    {
        var list = new List<T>(Math.Max(count, 0));
        for (var i = 1; i <= count; i++)
            list.Add(callback(i));
        return Collection<int, T>.AdoptValues(list);
    }

    /// <summary><c>Collection::range($from, $to, $step)</c>.</summary>
    public static Collection<int, int> Range(int from, int to, int step = 1)
    {
        if (step == 0)
            throw new ArgumentException("The step must not be zero.", nameof(step));
        var list = new List<int>();
        if (from <= to)
        {
            for (long i = from; i <= to; i += Math.Abs(step))
                list.Add((int)i);
        }
        else
        {
            for (long i = from; i >= to; i -= Math.Abs(step))
                list.Add((int)i);
        }
        return Collection<int, int>.AdoptValues(list);
    }

    /// <summary><c>LazyCollection::make</c> over an enumerable (re-enumerated on each pass).</summary>
    public static LazyCollection<int, T> Lazy<T>(IEnumerable<T> source) => LazyCollection<int, T>.FromValues(() => source);

    /// <summary><c>LazyCollection::make</c> over a generator function (called again for each pass).</summary>
    public static LazyCollection<int, T> Lazy<T>(Func<IEnumerable<T>> generator) => LazyCollection<int, T>.FromValues(generator);
}

/// <summary>
/// Laravel's <c>Collection</c>: an ordered map from keys to values. PHP arrays keep their keys through <c>filter</c>,
/// <c>sort</c>, <c>chunk</c> and most other methods, so this type is <c>Collection&lt;TKey, TValue&gt;</c>; a plain list is
/// <c>Collection&lt;int, T&gt;</c> (<see cref="Collection.Make{T}(IEnumerable{T})"/>), which stores no keys while they are 0, 1, 2…
/// Enumerating yields the values, as <c>foreach ($collection as $value)</c> does; <see cref="Entries"/> yields key and value.
/// Methods that PHP's <c>values()</c> or <c>array_values()</c> reindex return <c>Collection&lt;int, …&gt;</c>.
/// </summary>
/// <remarks>
/// Methods are the same as Laravel's, with typed selectors where Laravel takes a property name. Where PHP compares
/// loosely (<c>==</c>), a collection of <see cref="object"/> compares with <see cref="PhpCompare"/> and a typed collection
/// with .NET's equality; <c>*Strict</c> variants always use .NET equality. A collection is not thread-safe.
/// </remarks>
public sealed partial class Collection<TKey, TValue> : IReadOnlyCollection<TValue>, IEquatable<Collection<TKey, TValue>> where TKey : notnull
{
    // Values in order; keys only when they are not 0..n-1 (and always when TKey is not int).
    // When constructed via KeyBy, _map holds the OrderedDictionary directly (single allocation, matching LINQ ToDictionary).
    private List<TValue> _values;
    private List<TKey>? _keys;
    private Dictionary<TKey, int>? _index;
    private OrderedDictionary<TKey, TValue>? _map;

    private static readonly List<TValue> SharedEmptyValues = [];
    private static readonly bool IntKeys = typeof(TKey) == typeof(int);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AsInt(TKey key) => Unsafe.As<TKey, int>(ref key);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TKey FromInt(int value) => Unsafe.As<int, TKey>(ref value);

    /// <summary>An empty collection.</summary>
    public Collection()
    {
        _values = [];
        _keys = IntKeys ? null : [];
    }

    private Collection(List<TValue> values, List<TKey>? keys)
    {
        _values = values;
        _keys = keys;
    }

    private Collection(OrderedDictionary<TKey, TValue> map)
    {
        _values = SharedEmptyValues;
        _map = map;
    }

    internal static Collection<TKey, TValue> FromOrderedDictionary(OrderedDictionary<TKey, TValue> map) => new(map);

    internal static Collection<TKey, TValue> AdoptValues(List<TValue> values)
    {
        if (!IntKeys)
            throw new InvalidOperationException("Only a collection with int keys can be made from a list.");
        return new Collection<TKey, TValue>(values, null);
    }

    private void EnsureMaterialized()
    {
        if (_map is null)
            return;
        var map = _map;
        _map = null;
        var count = map.Count;
        _values = new List<TValue>(count);
        _keys = new List<TKey>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = map.GetAt(i);
            _keys.Add(entry.Key);
            _values.Add(entry.Value);
        }
    }

    internal static Collection<TKey, TValue> FromValues(IEnumerable<TValue> values)
    {
        if (!IntKeys)
            throw new InvalidOperationException("Only a collection with int keys can be made from a list.");
        return new Collection<TKey, TValue>(values is List<TValue> list ? new List<TValue>(list) : [.. values], null);
    }

    internal static Collection<TKey, TValue> FromPairs(IEnumerable<KeyValuePair<TKey, TValue>> pairs)
    {
        var builder = new Builder(pairs is ICollection<KeyValuePair<TKey, TValue>> c ? c.Count : 0);
        foreach (var (key, value) in pairs)
            builder.Put(key, value);
        return builder.Build();
    }

    // ------------------------------------------------------------------------------------------ building

    /// <summary>Builds a collection from pairs (last wins for a repeated key, first position kept), staying in list mode while keys are 0, 1, 2…</summary>
    internal sealed class Builder
    {
        private readonly List<TValue> _values;
        private List<TKey>? _keys;
        private Dictionary<TKey, int>? _index;

        public Builder(int capacity = 0)
        {
            _values = new List<TValue>(capacity);
            _keys = IntKeys ? null : new List<TKey>(capacity);
        }

        public int Count => _values.Count;

        /// <summary>Appends without checking for a repeated key (the caller guarantees the keys are distinct).</summary>
        public void Append(TKey key, TValue value)
        {
            if (_keys is null && IntKeys && AsInt(key) == _values.Count)
            {
                _values.Add(value);
                return;
            }
            Materialize();
            _keys!.Add(key);
            _values.Add(value);
            _index?.Add(key, _values.Count - 1);
        }

        /// <summary><c>$array[$key] = $value</c>.</summary>
        public void Put(TKey key, TValue value)
        {
            if (_keys is null && IntKeys && AsInt(key) == _values.Count)
            {
                _values.Add(value);
                return;
            }
            Materialize();
            _index ??= BuildIndex(_keys!, _values.Capacity);
            if (_index.TryGetValue(key, out var at))
            {
                _values[at] = value;
                return;
            }
            _keys!.Add(key);
            _values.Add(value);
            _index[key] = _values.Count - 1;
        }

        public bool Contains(TKey key)
        {
            if (_keys is null)
                return IntKeys && AsInt(key) is var idx && idx >= 0 && idx < _values.Count;
            _index ??= BuildIndex(_keys, _values.Capacity);
            return _index.ContainsKey(key);
        }

        private void Materialize()
        {
            if (_keys is not null)
                return;
            _keys = new List<TKey>(_values.Capacity);
            for (var i = 0; i < _values.Count; i++)
                _keys.Add(FromInt(i));
        }

        public Collection<TKey, TValue> Build() => new(_values, _keys);
    }

    private static Dictionary<TKey, int> BuildIndex(List<TKey> keys, int capacity = 0)
    {
        var index = new Dictionary<TKey, int>(Math.Max(keys.Count, capacity));
        for (var i = 0; i < keys.Count; i++)
            index[keys[i]] = i;
        return index;
    }

    private TKey KeyAt(int position) => _map is not null ? _map.GetAt(position).Key : (_keys is null ? FromInt(position) : _keys[position]);

    private bool TryFind(TKey key, out int position)
    {
        if (_map is not null)
        {
            position = _map.IndexOf(key);
            return position >= 0;
        }
        if (_keys is null)
        {
            if (IntKeys && AsInt(key) is var i && i >= 0 && i < _values.Count)
            {
                position = i;
                return true;
            }
            position = -1;
            return false;
        }
        _index ??= BuildIndex(_keys);
        return _index.TryGetValue(key, out position);
    }

    private void Materialize()
    {
        EnsureMaterialized();
        if (_keys is not null)
            return;
        _keys = new List<TKey>(_values.Count);
        for (var i = 0; i < _values.Count; i++)
            _keys.Add(FromInt(i));
    }

    // ------------------------------------------------------------------------------------------ reading

    /// <summary>The number of items (<c>count()</c>).</summary>
    public int Count => _map is not null ? _map.Count : _values.Count;

    /// <summary><c>isEmpty()</c>.</summary>
    public bool IsEmpty() => Count == 0;

    /// <summary><c>isNotEmpty()</c>.</summary>
    public bool IsNotEmpty() => Count != 0;

    /// <summary>The key and value of each item, in order.</summary>
    public IEnumerable<KeyValuePair<TKey, TValue>> Entries
    {
        get
        {
            if (_map is not null)
            {
                foreach (var kv in _map)
                    yield return kv;
                yield break;
            }
            for (var i = 0; i < _values.Count; i++)
                yield return new KeyValuePair<TKey, TValue>(KeyAt(i), _values[i]);
        }
    }

    internal IEnumerable<KeyValuePair<TKey, TValue>> Pairs() => Entries;

    /// <inheritdoc/>
    public IEnumerator<TValue> GetEnumerator() => _map is not null ? _map.Values.GetEnumerator() : _values.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary><c>all()</c>: a copy of the items as pairs.</summary>
    public List<KeyValuePair<TKey, TValue>> All() => [.. Entries];

    /// <summary><c>values()</c>: the values with keys 0, 1, 2…</summary>
    public Collection<int, TValue> Values()
        => _map is not null
            ? Collection<int, TValue>.AdoptValues([.. _map.Values])
            : Collection<int, TValue>.FromValues(_values);

    /// <summary><c>keys()</c>.</summary>
    public Collection<int, TKey> Keys()
    {
        if (_map is not null)
            return Collection<int, TKey>.AdoptValues([.. _map.Keys]);
        var keys = new List<TKey>(_values.Count);
        for (var i = 0; i < _values.Count; i++)
            keys.Add(KeyAt(i));
        return Collection<int, TKey>.AdoptValues(keys);
    }

    /// <summary>The values as a list.</summary>
    public List<TValue> ToList() => _map is not null ? [.. _map.Values] : [.. _values];

    /// <summary><c>toArray()</c>: the values as an array (use <see cref="ToDictionary"/> for a keyed dictionary).</summary>
    public TValue[] ToArray() => _map is not null ? [.. _map.Values] : [.. _values];

    /// <summary><c>toArray()</c> of a keyed collection: an insertion-ordered dictionary.</summary>
    public OrderedDictionary<TKey, TValue> ToDictionary()
    {
        if (_map is not null)
            return new OrderedDictionary<TKey, TValue>(_map);
        var result = new OrderedDictionary<TKey, TValue>(_values.Count);
        for (var i = 0; i < _values.Count; i++)
            result[KeyAt(i)] = _values[i];
        return result;
    }

    /// <summary>Whether the keys are exactly 0, 1, 2… (PHP's <c>array_is_list</c>).</summary>
    public bool IsList()
    {
        if (_map is not null)
        {
            if (!IntKeys)
                return false;
            for (var i = 0; i < _map.Count; i++)
            {
                if (AsInt(_map.GetAt(i).Key) != i)
                    return false;
            }
            return true;
        }
        if (_keys is null)
            return true;
        if (!IntKeys)
            return false;
        for (var i = 0; i < _keys.Count; i++)
        {
            if (AsInt(_keys[i]) != i)
                return false;
        }
        return true;
    }

    /// <summary><c>get($key, $default)</c>.</summary>
    public TValue? Get(TKey key, TValue? @default = default)
    {
        if (_map is not null)
            return _map.TryGetValue(key, out var v) ? v : @default;
        return TryFind(key, out var at) ? _values[at] : @default;
    }

    /// <summary><c>get($key, fn () => ...)</c>.</summary>
    public TValue Get(TKey key, Func<TValue> @default)
    {
        if (_map is not null)
            return _map.TryGetValue(key, out var v) ? v : @default();
        return TryFind(key, out var at) ? _values[at] : @default();
    }

    /// <summary>Looks a key up; false when it is not there (a null value counts as there).</summary>
    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_map is not null)
            return _map.TryGetValue(key, out value!);
        if (TryFind(key, out var at))
        {
            value = _values[at];
            return true;
        }
        value = default!;
        return false;
    }

    /// <summary><c>$collection[$key]</c>: throws <see cref="KeyNotFoundException"/> when the key is missing; assigning is <see cref="Put"/>.</summary>
    public TValue this[TKey key]
    {
        get => TryGetValue(key, out var v) ? v : throw new KeyNotFoundException($"The key '{key}' is not in the collection.");
        set => Put(key, value);
    }

    /// <summary><c>has($key)</c>: whether the key exists, even with a null value.</summary>
    public bool Has(TKey key) => TryFind(key, out _);

    /// <summary><c>has([$a, $b])</c>: every key exists.</summary>
    public bool HasAll(IEnumerable<TKey> keys) => keys.All(Has);

    /// <summary><c>hasAny($keys)</c>.</summary>
    public bool HasAny(IEnumerable<TKey> keys) => keys.Any(Has);

    // ------------------------------------------------------------------------------------------ mutation

    /// <summary><c>put($key, $value)</c>: sets, keeping the position of an existing key.</summary>
    public Collection<TKey, TValue> Put(TKey key, TValue value)
    {
        if (_map is not null)
        {
            _map[key] = value;
            return this;
        }
        if (TryFind(key, out var at))
        {
            _values[at] = value;
            return this;
        }
        if (_keys is null && IntKeys && (int)(object)key == _values.Count)
        {
            _values.Add(value);
            return this;
        }
        Materialize();
        _keys!.Add(key);
        _values.Add(value);
        _index?.Add(key, _values.Count - 1);
        return this;
    }

    /// <summary><c>add($key, $value)</c>: only when the key is not there.</summary>
    public Collection<TKey, TValue> Add(TKey key, TValue value) => Has(key) ? this : Put(key, value);

    /// <summary><c>push(...$values)</c>: appends with the next integer key (only for collections with <c>int</c> keys).</summary>
    public Collection<TKey, TValue> Push(params ReadOnlySpan<TValue> values)
    {
        if (!IntKeys)
            throw new InvalidOperationException("Push needs int keys; use Put for a keyed collection.");
        foreach (var value in values)
        {
            var next = NextIntKey();
            if (_keys is null)
                _values.Add(value);
            else
            {
                _keys.Add((TKey)(object)next);
                _values.Add(value);
                _index?.Add((TKey)(object)next, _values.Count - 1);
            }
        }
        return this;
    }

    private int NextIntKey()
    {
        if (_keys is null)
            return _values.Count;
        var max = -1;
        foreach (var key in _keys)
            max = Math.Max(max, (int)(object)key);
        return max + 1;
    }

    /// <summary><c>prepend($value)</c>: prepends to the front and renumbers integer keys like <c>array_unshift</c>.</summary>
    public Collection<TKey, TValue> Prepend(TValue value)
    {
        EnsureMaterialized();
        if (!IntKeys)
            throw new InvalidOperationException("Prepend needs a key for a keyed collection.");
        _values.Insert(0, value);
        if (_keys is not null)
        {
            var renumbered = new List<TKey>(_keys.Count + 1) { FromInt(0) };
            var next = 1;
            foreach (var existing in _keys)
                renumbered.Add(FromInt(next++));
            _keys = renumbered;
            _index = null;
        }
        return this;
    }

    /// <summary><c>prepend($value, $key)</c>: prepends at the front under <paramref name="key"/>.</summary>
    public Collection<TKey, TValue> Prepend(TValue value, TKey key)
    {
        EnsureMaterialized();
        if (TryFind(key, out var at))
        {
            _values.RemoveAt(at);
            _keys?.RemoveAt(at);
            _index = null;
        }
        Materialize();
        _keys!.Insert(0, key);
        _values.Insert(0, value);
        _index = null;
        return this;
    }

    /// <summary><c>forget($key)</c>.</summary>
    public Collection<TKey, TValue> Forget(TKey key)
    {
        if (!TryFind(key, out var at))
            return this;
        if (_keys is null && at == _values.Count - 1)
        {
            _values.RemoveAt(at);
            return this;
        }
        Materialize();
        _values.RemoveAt(at);
        _keys!.RemoveAt(at);
        _index = null;
        return this;
    }

    /// <summary><c>forget([$a, $b])</c>.</summary>
    public Collection<TKey, TValue> Forget(IEnumerable<TKey> keys)
    {
        foreach (var key in keys.ToList())
            Forget(key);
        return this;
    }

    /// <summary><c>pull($key, $default)</c>: gets and removes.</summary>
    public TValue? Pull(TKey key, TValue? @default = default)
    {
        if (!TryFind(key, out var at))
            return @default;
        var value = _values[at];
        Forget(key);
        return value;
    }

    /// <summary><c>pop()</c>: removes and returns the last value, or the default when empty.</summary>
    public TValue? Pop()
    {
        if (_values.Count == 0)
            return default;
        var last = _values[^1];
        _values.RemoveAt(_values.Count - 1);
        _keys?.RemoveAt(_keys.Count - 1);
        _index = null;
        return last;
    }

    /// <summary><c>pop($count)</c>: the last values, last first.</summary>
    public Collection<int, TValue> Pop(int count)
    {
        var popped = new List<TValue>();
        for (var i = 0; i < count && _values.Count > 0; i++)
            popped.Add(Pop()!);
        return Collection<int, TValue>.FromValues(popped);
    }

    /// <summary><c>shift()</c>: removes and returns the first value, renumbering int keys like <c>array_shift</c>.</summary>
    public TValue? Shift()
    {
        if (_values.Count == 0)
            return default;
        var first = _values[0];
        _values.RemoveAt(0);
        if (_keys is not null)
        {
            _keys.RemoveAt(0);
            if (IntKeys)
            {
                for (var i = 0; i < _keys.Count; i++)
                    _keys[i] = (TKey)(object)i;
            }
        }
        _index = null;
        return first;
    }

    /// <summary><c>shift($count)</c>.</summary>
    public Collection<int, TValue> Shift(int count)
    {
        var shifted = new List<TValue>();
        for (var i = 0; i < count && _values.Count > 0; i++)
            shifted.Add(Shift()!);
        return Collection<int, TValue>.FromValues(shifted);
    }

    /// <summary>
    /// <c>splice($offset, $length, $replacement)</c>: removes a slice and returns it; integer keys are renumbered
    /// from 0 on both the removed slice and the remaining collection, matching PHP's <c>array_splice</c>. Passing a
    /// non-empty <paramref name="replacement"/> on a non-integer-keyed collection throws
    /// <see cref="NotSupportedException"/> (PHP inserts integer keys 0, 1, … which C# generic keys cannot hold).
    /// </summary>
    public Collection<TKey, TValue> Splice(int offset, int? length = null, IEnumerable<TValue>? replacement = null)
    {
        EnsureMaterialized();
        var inserted = replacement?.ToList() ?? [];
        if (inserted.Count > 0 && !IntKeys)
            throw new NotSupportedException("Splice with replacement items is only supported on integer-keyed collections (PHP inserts numeric keys 0, 1, ...).");

        var (from, count) = Mb.Window(_values.Count, offset, length);
        var removed = new Builder(count);
        for (var i = 0; i < count; i++)
            removed.Append(IntKeys ? FromInt(i) : KeyAt(from + i), _values[from + i]);

        var remaining = new List<KeyValuePair<TKey, TValue>>(_values.Count - count);
        for (var i = 0; i < from; i++)
            remaining.Add(new(KeyAt(i), _values[i]));
        for (var i = from + count; i < _values.Count; i++)
            remaining.Add(new(KeyAt(i), _values[i]));

        var rebuilt = new Builder(remaining.Count + inserted.Count);
        var next = 0;
        for (var i = 0; i < remaining.Count; i++)
        {
            if (i == from)
            {
                foreach (var item in inserted)
                    rebuilt.Append(FromInt(next++), item);
            }
            var (key, value) = remaining[i];
            if (IntKeys)
                rebuilt.Append(FromInt(next++), value);
            else
                rebuilt.Append(key, value);
        }
        if (from >= remaining.Count)
        {
            foreach (var item in inserted)
                rebuilt.Append(FromInt(next++), item);
        }
        var result = rebuilt.Build();
        _values = result._values;
        _keys = result._keys;
        _index = null;
        return removed.Build();
    }

    /// <summary><c>transform($callback)</c>: replaces each value in place.</summary>
    public Collection<TKey, TValue> Transform(Func<TValue, TValue> callback)
    {
        for (var i = 0; i < _values.Count; i++)
            _values[i] = callback(_values[i]);
        return this;
    }

    /// <summary><c>transform</c> with the key.</summary>
    public Collection<TKey, TValue> Transform(Func<TValue, TKey, TValue> callback)
    {
        for (var i = 0; i < _values.Count; i++)
            _values[i] = callback(_values[i], KeyAt(i));
        return this;
    }

    // ------------------------------------------------------------------------------------------ equality

    /// <summary>Same keys and values in the same order.</summary>
    public bool Equals(Collection<TKey, TValue>? other)
    {
        if (other is null || other.Count != Count)
            return false;
        EnsureMaterialized();
        other.EnsureMaterialized();
        var comparer = EqualityComparer<TValue>.Default;
        var keyComparer = EqualityComparer<TKey>.Default;
        for (var i = 0; i < _values.Count; i++)
        {
            if (!keyComparer.Equals(KeyAt(i), other.KeyAt(i)) || !comparer.Equals(_values[i], other._values[i]))
                return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Collection<TKey, TValue> other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Count;

    /// <summary>A view of the list backing this collection, for the methods in this assembly that only read.</summary>
    internal ReadOnlySpan<TValue> ValueSpan
    {
        get
        {
            EnsureMaterialized();
            return CollectionsMarshal.AsSpan(_values);
        }
    }

    internal List<TKey>? RawKeys
    {
        get
        {
            EnsureMaterialized();
            return _keys;
        }
    }
}
