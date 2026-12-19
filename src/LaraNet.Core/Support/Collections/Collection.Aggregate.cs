using System.Numerics;

namespace LaraNet.Core.Support;

public sealed partial class Collection<TKey, TValue> : IDataSource
{
    /// <summary>Reads an item by string key for dot paths: a key matches when its text is equal.</summary>
    bool IDataSource.TryGetData(string key, out object? value)
    {
        for (var i = 0; i < _values.Count; i++)
        {
            if (string.Equals(Convert.ToString(KeyAt(i), System.Globalization.CultureInfo.InvariantCulture), key, StringComparison.Ordinal))
            {
                value = _values[i];
                return true;
            }
        }
        value = null;
        return false;
    }

    // ------------------------------------------------------------------------------------------ first, last, sole

    /// <summary><c>first()</c>: the first value, or the default when empty.</summary>
    public TValue? First() => _map is not null ? (_map.Count == 0 ? default : _map.GetAt(0).Value) : (_values.Count == 0 ? default : _values[0]);

    /// <summary><c>first($callback, $default)</c>.</summary>
    public TValue? First(Func<TValue, bool> callback, TValue? @default = default)
    {
        foreach (var value in _values)
        {
            if (callback(value))
                return value;
        }
        return @default;
    }

    /// <summary><c>first($callback, $default)</c> with a default factory.</summary>
    public TValue First(Func<TValue, bool> callback, Func<TValue> @default)
    {
        foreach (var value in _values)
        {
            if (callback(value))
                return value;
        }
        return @default();
    }

    /// <summary>The key of the first value (<c>array_key_first</c>).</summary>
    public bool TryFirstKey(out TKey key)
    {
        if (_values.Count == 0)
        {
            key = default!;
            return false;
        }
        key = KeyAt(0);
        return true;
    }

    /// <summary><c>last()</c>.</summary>
    public TValue? Last() => _map is not null ? (_map.Count == 0 ? default : _map.GetAt(_map.Count - 1).Value) : (_values.Count == 0 ? default : _values[^1]);

    /// <summary><c>last($callback, $default)</c>.</summary>
    public TValue? Last(Func<TValue, bool> callback, TValue? @default = default)
    {
        for (var i = _values.Count - 1; i >= 0; i--)
        {
            if (callback(_values[i]))
                return _values[i];
        }
        return @default;
    }

    /// <summary><c>firstWhere($key, $operator, $value)</c>.</summary>
    public TValue? FirstWhere<TField>(Func<TValue, TField> selector, string @operator, TField value) => Where(selector, @operator, value).First();

    /// <summary><c>firstWhere($key, $value)</c>.</summary>
    public TValue? FirstWhere<TField>(Func<TValue, TField> selector, TField value) => Where(selector, value).First();

    /// <summary><c>firstOrFail()</c>: throws <see cref="ItemNotFoundException"/> when there is none.</summary>
    public TValue FirstOrFail()
        => Count == 0 ? throw new ItemNotFoundException() : First()!;

    /// <summary><c>firstOrFail($callback)</c>.</summary>
    public TValue FirstOrFail(Func<TValue, bool> callback)
    {
        foreach (var value in _values)
        {
            if (callback(value))
                return value;
        }
        throw new ItemNotFoundException();
    }

    /// <summary><c>sole()</c>: the only item; <see cref="ItemNotFoundException"/> for none, <see cref="MultipleItemsFoundException"/> for more.</summary>
    public TValue Sole()
        => Count switch
        {
            0 => throw new ItemNotFoundException(),
            1 => First()!,
            var n => throw new MultipleItemsFoundException(n),
        };

    /// <summary><c>sole($callback)</c>: the only item the callback accepts.</summary>
    public TValue Sole(Func<TValue, bool> callback) => Filter(callback).Sole();

    /// <summary><c>hasSole()</c>.</summary>
    public bool HasSole() => Count == 1;

    /// <summary><c>containsOneItem()</c>.</summary>
    public bool ContainsOneItem() => Count == 1;

    /// <summary><c>containsManyItems()</c>.</summary>
    public bool ContainsManyItems() => Count > 1;

    /// <summary><c>value($key)</c>: the selected field of the first item that has it, or the default.</summary>
    public TField? Value<TField>(Func<TValue, TField> selector, TField? @default = default) => _values.Count == 0 ? @default : selector(_values[0]);

    // ------------------------------------------------------------------------------------------ search

    /// <summary><c>contains($value)</c>: loose for <see cref="object"/> values.</summary>
    public bool Contains(TValue value) => _values.Contains(value, ValueEquality);

    /// <summary><c>contains($callback)</c>.</summary>
    public bool Contains(Func<TValue, bool> callback) => _values.Any(callback);

    /// <summary><c>containsStrict($value)</c>.</summary>
    public bool ContainsStrict(TValue value) => _values.Contains(value);

    /// <summary><c>doesntContain($value)</c>.</summary>
    public bool DoesntContain(TValue value) => !Contains(value);

    /// <summary><c>doesntContain($callback)</c>.</summary>
    public bool DoesntContain(Func<TValue, bool> callback) => !Contains(callback);

    /// <summary><c>every($callback)</c>.</summary>
    public bool Every(Func<TValue, bool> callback) => _values.All(callback);

    /// <summary><c>some($callback)</c> (an alias of <c>contains</c>).</summary>
    public bool Some(Func<TValue, bool> callback) => Contains(callback);

    /// <summary><c>search($value)</c>: the key of the first equal value, or false (here: not found).</summary>
    public bool TrySearch(TValue value, out TKey key, bool strict = false)
    {
        var comparer = strict ? EqualityComparer<TValue>.Default : ValueEquality;
        for (var i = 0; i < _values.Count; i++)
        {
            if (comparer.Equals(_values[i], value))
            {
                key = KeyAt(i);
                return true;
            }
        }
        key = default!;
        return false;
    }

    /// <summary><c>search($callback)</c>.</summary>
    public bool TrySearch(Func<TValue, bool> callback, out TKey key)
    {
        for (var i = 0; i < _values.Count; i++)
        {
            if (callback(_values[i]))
            {
                key = KeyAt(i);
                return true;
            }
        }
        key = default!;
        return false;
    }

    /// <summary><c>before($value)</c>: the item before the first equal value, or false (here: not found).</summary>
    public bool TryBefore(TValue value, out TValue before, bool strict = false)
    {
        var comparer = strict ? EqualityComparer<TValue>.Default : ValueEquality;
        for (var i = 0; i < _values.Count; i++)
        {
            if (comparer.Equals(_values[i], value))
            {
                before = i == 0 ? default! : _values[i - 1];
                return i > 0;
            }
        }
        before = default!;
        return false;
    }

    /// <summary><c>after($value)</c>.</summary>
    public bool TryAfter(TValue value, out TValue after, bool strict = false)
    {
        var comparer = strict ? EqualityComparer<TValue>.Default : ValueEquality;
        for (var i = 0; i < _values.Count; i++)
        {
            if (comparer.Equals(_values[i], value))
            {
                after = i == _values.Count - 1 ? default! : _values[i + 1];
                return i < _values.Count - 1;
            }
        }
        after = default!;
        return false;
    }

    // ------------------------------------------------------------------------------------------ reduce and strings

    /// <summary><c>reduce($callback, $initial)</c>.</summary>
    public TResult Reduce<TResult>(Func<TResult, TValue, TResult> callback, TResult initial)
    {
        var carry = initial;
        foreach (var value in _values)
            carry = callback(carry, value);
        return carry;
    }

    /// <summary><c>reduce</c> with the key.</summary>
    public TResult Reduce<TResult>(Func<TResult, TValue, TKey, TResult> callback, TResult initial)
    {
        var carry = initial;
        for (var i = 0; i < _values.Count; i++)
            carry = callback(carry, _values[i], KeyAt(i));
        return carry;
    }

    /// <summary><c>implode($glue)</c> / <c>join</c>: values as text (PHP's string casts).</summary>
    public string Implode(string glue = "") => string.Join(glue, _values.Select(Text));

    /// <summary><c>implode($callback, $glue)</c>.</summary>
    public string Implode(Func<TValue, string> callback, string glue = "") => string.Join(glue, _values.Select(callback));

    /// <summary><c>join($glue, $finalGlue)</c>: <c>a, b and c</c>.</summary>
    public string Join(string glue, string finalGlue = "")
    {
        if (finalGlue.Length == 0)
            return Implode(glue);
        if (_values.Count == 0)
            return string.Empty;
        if (_values.Count == 1)
            return Text(_values[0]);
        return string.Join(glue, _values.Take(_values.Count - 1).Select(Text)) + finalGlue + Text(_values[^1]);
    }

    private static string Text(TValue? value)
        => value switch
        {
            null => string.Empty,
            bool b => b ? "1" : string.Empty,
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };

    // ------------------------------------------------------------------------------------------ numbers

    /// <summary><c>sum($callback)</c>.</summary>
    public TNumber Sum<TNumber>(Func<TValue, TNumber> selector) where TNumber : INumber<TNumber>
    {
        var sum = TNumber.Zero;
        foreach (var value in _values)
            sum += selector(value);
        return sum;
    }

    /// <summary><c>avg($callback)</c>: null when empty.</summary>
    public double? Avg<TNumber>(Func<TValue, TNumber> selector) where TNumber : INumber<TNumber>
        => _values.Count == 0 ? null : double.CreateChecked(Sum(selector)) / _values.Count;

    /// <summary><c>average($callback)</c>.</summary>
    public double? Average<TNumber>(Func<TValue, TNumber> selector) where TNumber : INumber<TNumber> => Avg(selector);

    /// <summary><c>min($callback)</c>: null-valued items are ignored; null when nothing is left.</summary>
    public TField? Min<TField>(Func<TValue, TField?> selector)
    {
        var order = PhpCompare.ComparerFor<TField?>();
        var found = false;
        TField? best = default;
        foreach (var value in _values)
        {
            var field = selector(value);
            if (field is null)
                continue;
            if (!found || order.Compare(field, best) < 0)
            {
                best = field;
                found = true;
            }
        }
        return best;
    }

    /// <summary><c>max($callback)</c>.</summary>
    public TField? Max<TField>(Func<TValue, TField?> selector)
    {
        var order = PhpCompare.ComparerFor<TField?>();
        var found = false;
        TField? best = default;
        foreach (var value in _values)
        {
            var field = selector(value);
            if (field is null)
                continue;
            if (!found || order.Compare(field, best) > 0)
            {
                best = field;
                found = true;
            }
        }
        return best;
    }

    /// <summary><c>median($callback)</c>: the middle value (the mean of the two middle ones); null when there are no numbers.</summary>
    public double? Median<TNumber>(Func<TValue, TNumber?> selector) where TNumber : struct, INumber<TNumber>
    {
        var values = _values.Select(selector).Where(n => n is not null).Select(n => double.CreateChecked(n!.Value)).OrderBy(n => n).ToArray();
        if (values.Length == 0)
            return null;
        var middle = values.Length / 2;
        return values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    /// <summary><c>mode($callback)</c>: the most frequent values in first-seen order, or null when empty.</summary>
    public Collection<int, TField>? Mode<TField>(Func<TValue, TField> selector) where TField : notnull
    {
        if (_values.Count == 0)
            return null;
        var counts = new Dictionary<TField, int>();
        var order = new List<TField>();
        foreach (var value in _values)
        {
            var field = selector(value);
            if (counts.TryGetValue(field, out var count))
                counts[field] = count + 1;
            else
            {
                counts[field] = 1;
                order.Add(field);
            }
        }
        var highest = counts.Values.Max();
        return Collection<int, TField>.FromValues(order.Where(f => counts[f] == highest).OrderBy(f => f));
    }

    /// <summary><c>percentage($callback, $precision)</c>: the share of items the callback accepts.</summary>
    public double? Percentage(Func<TValue, bool> callback, int precision = 2)
        => _values.Count == 0 ? null : Math.Round(_values.Count(callback) / (double)_values.Count * 100, precision, MidpointRounding.AwayFromZero);

    // ------------------------------------------------------------------------------------------ output

    /// <summary>
    /// <c>toJson()</c>: a JSON array when the keys are 0, 1, 2… and an object otherwise (PHP's <c>json_encode</c> rule),
    /// with each value written through a source-generated <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo{T}"/>.
    /// </summary>
    public string ToJson(System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> valueInfo)
    {
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            if (IsList())
            {
                writer.WriteStartArray();
                foreach (var value in _values)
                    System.Text.Json.JsonSerializer.Serialize(writer, value, valueInfo);
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteStartObject();
                for (var i = 0; i < _values.Count; i++)
                {
                    writer.WritePropertyName(Convert.ToString(KeyAt(i), System.Globalization.CultureInfo.InvariantCulture)!);
                    System.Text.Json.JsonSerializer.Serialize(writer, _values[i], valueInfo);
                }
                writer.WriteEndObject();
            }
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <inheritdoc/>
    public override string ToString() => $"Collection<{typeof(TKey).Name}, {typeof(TValue).Name}>[{_values.Count}]";
}

/// <summary>Numeric aggregates for collections whose values are numbers: <c>sum()</c>, <c>avg()</c>, <c>min()</c>, <c>max()</c>, <c>median()</c>, <c>mode()</c>.</summary>
public static class CollectionNumbers
{
    /// <summary><c>sum()</c>.</summary>
    public static TNumber Sum<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : INumber<TNumber>
        => source.Sum(static v => v);

    /// <summary><c>avg()</c>.</summary>
    public static double? Avg<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : INumber<TNumber>
        => source.Avg(static v => v);

    /// <summary><c>average()</c>.</summary>
    public static double? Average<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : INumber<TNumber>
        => source.Avg(static v => v);

    /// <summary><c>min()</c>.</summary>
    public static TNumber? Min<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : struct, INumber<TNumber>
        => source.Min<TNumber?>(static v => v);

    /// <summary><c>max()</c>.</summary>
    public static TNumber? Max<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : struct, INumber<TNumber>
        => source.Max<TNumber?>(static v => v);

    /// <summary><c>median()</c>.</summary>
    public static double? Median<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : struct, INumber<TNumber>
        => source.Median<TNumber>(static v => v);

    /// <summary><c>mode()</c>.</summary>
    public static Collection<int, TNumber>? Mode<TKey, TNumber>(this Collection<TKey, TNumber> source) where TKey : notnull where TNumber : struct, INumber<TNumber>
        => source.Mode(static v => v);
}
