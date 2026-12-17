using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace LaraNet.Core.Validation;

/// <summary>
/// The data a <see cref="Validator"/> checks: an ordered map with string keys, like a PHP array. A list is a map with
/// the keys <c>"0"</c>, <c>"1"</c>, ... A value is <c>null</c>, a <see cref="string"/>, a <see cref="long"/> (PHP int),
/// a <see cref="double"/> (PHP float), a <see cref="bool"/>, a nested <see cref="ValidationArray"/>, a
/// <see cref="ValidationFile"/>, or a <see cref="DateTimeOffset"/> (a PHP <c>DateTimeInterface</c>). Other objects pass
/// to custom rules untouched.
/// </summary>
public sealed class ValidationArray : IEnumerable<KeyValuePair<string, object?>>
{
    // Entries in order. A removed entry stays as a hole (null key) until the holes are compacted, so removing many keys
    // is linear overall. _index maps keys to positions once the array is larger than a few entries.
    private readonly List<KeyValuePair<string, object?>> _items;
    private Dictionary<string, int>? _index;
    private int _holes;
    // PHP's nNextFreeElement: one more than the largest integer key ever set (it does not go down on removal); null
    // until an integer key is set. Keeps Append O(1).
    private long? _next;

    public ValidationArray() => _items = [];

    public ValidationArray(int capacity) => _items = new List<KeyValuePair<string, object?>>(capacity);

    /// <summary>The number of entries (PHP's <c>count</c>).</summary>
    public int Count => _items.Count - _holes;

    internal bool HasDotOrAsteriskKey()
    {
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Key is null)
                continue;
            if (item.Key.Contains('.') || item.Key.Contains('*'))
                return true;
            if (item.Value is ValidationArray nested && nested.HasDotOrAsteriskKey())
                return true;
        }
        return false;
    }

    internal bool HasPlaceholderKey()
    {
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Key is null)
                continue;
            if (item.Key.Contains("__", StringComparison.Ordinal))
                return true;
            if (item.Value is ValidationArray nested && nested.HasPlaceholderKey())
                return true;
        }
        return false;
    }

    /// <summary>The keys, in order.</summary>
    public IEnumerable<string> Keys
    {
        get
        {
            foreach (var item in this)
                yield return item.Key;
        }
    }

    /// <summary>Reads or sets an entry; setting a new key appends it.</summary>
    public object? this[string key]
    {
        get => TryGetValue(key, out var value) ? value : null;
        set => Set(key, value);
    }

    /// <summary>Adds or replaces an entry. A number-like key (<c>"01"</c> is not one) is kept as written.</summary>
    public void Set(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        var index = IndexOf(key);
        if (index >= 0)
        {
            _items[index] = new(key, value);
            return;
        }
        AddNew(key, value);
    }

    /// <summary>Appends a value with the next list key (<c>$array[] = $value</c>).</summary>
    public void Append(object? value)
    {
        var next = _next ?? 0;
        if (next == long.MaxValue && _next is not null && ContainsKey(next.ToString(CultureInfo.InvariantCulture)))
            throw new InvalidOperationException("Cannot add element to the array as the next element is already occupied");
        Set(next.ToString(CultureInfo.InvariantCulture), value);
    }

    /// <summary>
    /// <see cref="Append"/>, or false when the next list key is past the largest integer (PHP's
    /// <c>$array[] = $value</c> then fails and the value is dropped).
    /// </summary>
    internal bool TryAppend(object? value)
    {
        var next = _next ?? 0;
        if (next == long.MaxValue && _next is not null && ContainsKey(next.ToString(CultureInfo.InvariantCulture)))
            return false;
        Set(next.ToString(CultureInfo.InvariantCulture), value);
        return true;
    }

    public bool ContainsKey(string key) => IndexOf(key) >= 0;

    public bool TryGetValue(string key, out object? value)
    {
        var index = IndexOf(key);
        if (index < 0)
        {
            value = null;
            return false;
        }
        value = _items[index].Value;
        return true;
    }

    public bool Remove(string key)
    {
        var index = IndexOf(key);
        if (index < 0)
            return false;
        if (index == _items.Count - 1)
        {
            _items.RemoveAt(index);
        }
        else
        {
            _items[index] = default;
            _holes++;
        }
        _index?.Remove(key);
        if (_holes > 16 && _holes > _items.Count / 2)
            Compact();
        return true;
    }

    /// <summary>PHP's <c>array_is_list</c>: the keys are 0, 1, 2, ... in order.</summary>
    public bool IsList
    {
        get
        {
            Compact();
            for (var i = 0; i < _items.Count; i++)
            {
                if (!IsIndexKey(_items[i].Key, i))
                    return false;
            }
            return true;
        }
    }

    /// <summary>A deep copy: nested arrays are copied, other values shared.</summary>
    public ValidationArray Clone()
    {
        var copy = new ValidationArray(Count) { _next = _next };
        foreach (var (key, value) in this)
            copy._items.Add(new(key, value is ValidationArray nested ? nested.Clone() : value));
        return copy;
    }

    /// <summary>A list of <paramref name="values"/>.</summary>
    public static ValidationArray List(params IEnumerable<object?> values)
    {
        var array = new ValidationArray();
        var i = 0;
        foreach (var value in values)
            array._items.Add(new((i++).ToString(CultureInfo.InvariantCulture), value));
        if (i > 0)
            array._next = i;
        return array;
    }

    /// <summary>
    /// Data from JSON as PHP's <c>json_decode($json, true)</c> reads it: objects and arrays become arrays, an integer
    /// that fits a <see cref="long"/> becomes one and any other number a <see cref="double"/>.
    /// </summary>
    public static ValidationArray FromJson(JsonElement element)
        => FromJsonValue(element) as ValidationArray ?? throw new ArgumentException("The JSON value must be an object or an array.", nameof(element));

    /// <summary>One JSON value as PHP reads it.</summary>
    public static object? FromJsonValue(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var array = new ValidationArray();
                foreach (var property in element.EnumerateObject())
                    array.Set(property.Name, FromJsonValue(property.Value));
                return array;
            }
            case JsonValueKind.Array:
            {
                var array = new ValidationArray(element.GetArrayLength());
                var i = 0;
                foreach (var item in element.EnumerateArray())
                    array._items.Add(new((i++).ToString(CultureInfo.InvariantCulture), FromJsonValue(item)));
                if (i > 0)
                    array._next = i;
                return array;
            }
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                return element.TryGetInt64(out var integer) ? (object)integer : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        if (_holes == 0)
            return _items.GetEnumerator();
        return SkipHoles();
    }

    private IEnumerator<KeyValuePair<string, object?>> SkipHoles()
    {
        // Index-based, so a Set of an existing key during the loop (Arr.DataSet) is allowed, as with List's own loop.
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Key is not null)
                yield return item;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal KeyValuePair<string, object?> At(int index)
    {
        Compact();
        return _items[index];
    }

    private void AddNew(string key, object? value)
    {
        _items.Add(new(key, value));
        _index?.Add(key, _items.Count - 1);
        if (TryParseIntegerKey(key, out var number) && (_next is null || number >= _next))
            _next = number == long.MaxValue ? long.MaxValue : number + 1;
    }

    private void Compact()
    {
        if (_holes == 0)
            return;
        _items.RemoveAll(static item => item.Key is null);
        _holes = 0;
        _index = null;
    }

    // A PHP integer key: "0", or an optional '-' then a digit 1-9 and more digits, that fits a long ("01", "+1", "-0"
    // and " 1" stay strings).
    private static bool TryParseIntegerKey(string key, out long number)
    {
        number = 0;
        if (key.Length == 0 || key.Length > 20)
            return false;
        var start = key[0] == '-' ? 1 : 0;
        if (start == key.Length || key[start] is < '0' or > '9')
            return false;
        if (key[start] == '0' && (key.Length > start + 1 || start == 1))
            return false;
        for (var i = start + 1; i < key.Length; i++)
        {
            if (key[i] is < '0' or > '9')
                return false;
        }
        return long.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
    }

    private int IndexOf(string key)
    {
        if (_index is not null)
            return _index.TryGetValue(key, out var found) ? found : -1;
        if (_items.Count > 8)
        {
            _index = new Dictionary<string, int>(_items.Count, StringComparer.Ordinal);
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Key is { } existing)
                    _index[existing] = i;
            }
            return _index.TryGetValue(key, out var found) ? found : -1;
        }
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, key, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static bool IsIndexKey(string key, int index)
    {
        if (index < 10)
            return key.Length == 1 && key[0] == (char)('0' + index);
        return key == index.ToString(CultureInfo.InvariantCulture);
    }
}
