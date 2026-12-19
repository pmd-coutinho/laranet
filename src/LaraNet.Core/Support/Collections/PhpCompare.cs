using System.Globalization;

namespace LaraNet.Core.Support;

/// <summary>
/// PHP 8's loose comparison (<c>==</c>, <c>&lt;=&gt;</c>) over <see cref="object"/> values, for the collection methods
/// that compare without <c>strict</c> (<c>unique</c>, <c>contains</c>, <c>diff</c>, <c>where</c>, <c>sort</c>). Typed
/// collections compare with .NET's default equality and ordering instead.
/// </summary>
public static class PhpCompare
{
    /// <summary>PHP 8's <c>$a == $b</c> for null, booleans, numbers and strings (numeric strings compare as numbers).</summary>
    public static bool LooseEquals(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null && b is null)
            return true;
        if (a is bool || b is bool || a is null || b is null)
        {
            if ((a is null && b is string s1) || (b is null && a is string s2))
                return (a as string ?? b as string)!.Length == 0;
            return Truthy(a) == Truthy(b);
        }
        if (TryNumber(a, out var x, out _) && TryNumber(b, out var y, out _))
            return x == y;
        if (a is string sa && b is string sb)
            return sa == sb;
        if (TryNumber(a, out _, out _) && b is string bs)
            return string.Equals(ToText(a), bs, StringComparison.Ordinal);
        if (TryNumber(b, out _, out _) && a is string asv)
            return string.Equals(asv, ToText(b), StringComparison.Ordinal);
        return Equals(a, b);
    }

    /// <summary>PHP's truthiness: <c>0</c>, <c>0.0</c>, <c>""</c>, <c>"0"</c>, <c>null</c> and empty collections are false.</summary>
    public static bool Truthy(object? value)
        => value switch
        {
            null => false,
            bool b => b,
            string s => s.Length != 0 && s != "0",
            int i => i != 0,
            long l => l != 0,
            double d => d != 0,
            float f => f != 0,
            decimal m => m != 0,
            System.Collections.ICollection c => c.Count != 0,
            _ => true,
        };

    /// <summary>PHP 8's <c>$a &lt;=&gt; $b</c>.</summary>
    public static int Compare(object? a, object? b)
    {
        if (a is null && b is null)
            return 0;
        if (a is bool || b is bool || a is null || b is null)
        {
            if (a is null && b is string bs0)
                return bs0.Length == 0 ? 0 : -1;
            if (b is null && a is string as0)
                return as0.Length == 0 ? 0 : 1;
            return Truthy(a).CompareTo(Truthy(b));
        }
        var aNumber = TryNumber(a, out var x, out var xNumericString);
        var bNumber = TryNumber(b, out var y, out var yNumericString);
        if (aNumber && bNumber && (a is not string || b is not string || (xNumericString && yNumericString)))
            return x.CompareTo(y);
        if (a is string sa && b is string sb)
            return Math.Sign(string.CompareOrdinal(sa, sb));
        if (aNumber && b is string bs)
            return Math.Sign(string.CompareOrdinal(ToText(a), bs));
        if (bNumber && a is string asv)
            return Math.Sign(string.CompareOrdinal(asv, ToText(b)));
        if (a is IComparable ca && a.GetType() == b?.GetType())
            return ca.CompareTo(b);
        return 0;
    }

    internal static IEqualityComparer<T> EqualityFor<T>() => typeof(T) == typeof(object) ? (IEqualityComparer<T>)(object)LooseComparer.Instance : EqualityComparer<T>.Default;

    internal static IComparer<T> ComparerFor<T>() => typeof(T) == typeof(object) ? (IComparer<T>)(object)LooseComparer.Instance : Comparer<T>.Default;

    private sealed class LooseComparer : IEqualityComparer<object?>, IComparer<object?>
    {
        public static readonly LooseComparer Instance = new();

        public new bool Equals(object? x, object? y) => LooseEquals(x, y);

        // Loose equality is not transitive across types, so hashing cannot be exact: every value collides in one bucket per kind.
        public int GetHashCode(object? obj) => obj is null ? 0 : TryNumber(obj, out var n, out _) ? n.GetHashCode() : obj is bool ? 0 : obj.GetHashCode();

        public int Compare(object? x, object? y) => PhpCompare.Compare(x, y);
    }

    private static bool TryNumber(object? value, out double number, out bool numericString)
    {
        numericString = false;
        switch (value)
        {
            case int i: number = i; return true;
            case long l: number = l; return true;
            case double d: number = d; return true;
            case float f: number = f; return true;
            case decimal m: number = (double)m; return true;
            case short sh: number = sh; return true;
            case byte by: number = by; return true;
            case uint ui: number = ui; return true;
            case ulong ul: number = ul; return true;
            case string s:
                var trimmed = s.Trim(' ', '\t', '\n', '\r', '\v', '\f');
                if (trimmed.Length > 0 && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && !trimmed.Contains(',') && !trimmed.Contains("Infinity") && !trimmed.Contains("NaN"))
                {
                    numericString = true;
                    return true;
                }
                number = 0;
                return false;
            default:
                number = 0;
                return false;
        }
    }

    private static string ToText(object? value) => value switch
    {
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value?.ToString() ?? string.Empty,
    };
}
