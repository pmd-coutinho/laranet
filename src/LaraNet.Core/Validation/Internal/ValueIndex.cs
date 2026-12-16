using System.Globalization;

namespace LaraNet.Core.Validation.Internal;

/// <summary>How <see cref="ValueIndex"/> compares values.</summary>
internal enum ValueComparison
{
    /// <summary>PHP's <c>==</c>.</summary>
    Loose,

    /// <summary>PHP's <c>===</c>.</summary>
    Strict,

    /// <summary><c>distinct:ignore_case</c>: <c>preg_match('/^'.preg_quote($value).'$/iu', $other)</c>.</summary>
    IgnoreCase,
}

/// <summary>
/// The values <c>distinct</c> and <c>in_array</c> search, hashed so that each lookup costs about O(1) instead of
/// Laravel's O(n) <c>in_array</c>. Values are put in buckets such that two values that compare equal always share a
/// bucket (numbers and numeric strings by their float value, other strings by their text); values whose equality is
/// wider than that (booleans, null, arrays, objects, NaN and infinities) are compared with every lookup. The exact
/// PHP comparison then runs on the candidates only, so the answer is the one a linear scan gives.
/// </summary>
internal sealed class ValueIndex
{
    private readonly List<KeyValuePair<string, object?>> _entries;
    private readonly ValueComparison _comparison;
    private readonly Dictionary<string, List<int>> _buckets = new(StringComparer.Ordinal);
    private readonly List<int> _wide = [];

    public ValueIndex(List<KeyValuePair<string, object?>> entries, ValueComparison comparison)
    {
        _entries = entries;
        _comparison = comparison;
        for (var i = 0; i < entries.Count; i++)
        {
            if (BucketKey(entries[i].Value) is { } key)
            {
                if (!_buckets.TryGetValue(key, out var bucket))
                    _buckets[key] = bucket = [];
                bucket.Add(i);
            }
            else
            {
                _wide.Add(i);
            }
        }
    }

    /// <summary>True when an entry other than <paramref name="skipKey"/> equals <paramref name="value"/>.</summary>
    public bool Contains(object? value, string? skipKey = null)
    {
        if (BucketKey(value) is not { } key)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (Matches(i, value, skipKey))
                    return true;
            }
            return false;
        }
        if (_buckets.TryGetValue(key, out var bucket))
        {
            foreach (var i in bucket)
            {
                if (Matches(i, value, skipKey))
                    return true;
            }
        }
        foreach (var i in _wide)
        {
            if (Matches(i, value, skipKey))
                return true;
        }
        return false;
    }

    private bool Matches(int index, object? value, string? skipKey)
    {
        var (key, other) = _entries[index];
        if (skipKey is not null && key == skipKey)
            return false;
        return Equal(value, other, _comparison);
    }

    /// <summary>The comparison of <c>distinct</c> (<paramref name="value"/> against an <paramref name="other"/> value).</summary>
    public static bool Equal(object? value, object? other, ValueComparison comparison)
    {
        switch (comparison)
        {
            case ValueComparison.Strict:
                return Php.StrictEquals(other, value);
            case ValueComparison.IgnoreCase:
            {
                // preg_match('/^'.preg_quote($value).'$/iu', (string) $other): a case-insensitive whole match, '$'
                // also before a final newline.
                if (value is ValidationArray || other is ValidationArray)
                    return false;
                var a = Php.ToString(value);
                var b = Php.ToString(other);
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(a, b.EndsWith('\n') ? b[..^1] : b, StringComparison.OrdinalIgnoreCase);
            }
            default:
                return Php.LooseEquals(other, value);
        }
    }

    // Null when the value may equal values of other buckets.
    private string? BucketKey(object? value)
    {
        if (value is int small)
            value = (long)small;
        switch (_comparison)
        {
            case ValueComparison.Strict:
                return value switch
                {
                    string text => "s" + text,
                    long number => "i" + number.ToString(CultureInfo.InvariantCulture),
                    double number when double.IsFinite(number) => "d" + Normal(number),
                    _ => null,
                };
            case ValueComparison.IgnoreCase:
                // Equal strings have equal upper-case forms once every trailing newline is gone.
                return value is ValidationArray ? null : "c" + Php.ToString(value).TrimEnd('\n').ToUpperInvariant();
            default:
                // Numbers and numeric strings compare by value (as integers, or else as floats: equal integers are
                // equal floats); a non-numeric string equals only the same string (a number's text is numeric).
                switch (value)
                {
                    case long number:
                        return "n" + Normal(number);
                    case double number when double.IsFinite(number):
                        return "n" + Normal(number);
                    case string text when Php.IsNumericString(text):
                        var parsed = Php.ToDouble(text);
                        return double.IsFinite(parsed) ? "n" + Normal(parsed) : null;
                    case string text:
                        return "s" + text;
                    default:
                        return null;
                }
        }
    }

    private static string Normal(double number) => (number == 0 ? 0d : number).ToString("R", CultureInfo.InvariantCulture);
}
