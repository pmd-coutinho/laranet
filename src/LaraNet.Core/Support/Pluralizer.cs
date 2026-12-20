using System.Text.RegularExpressions;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Pluralizer</c> over doctrine/inflector's English rules (the tables are generated from the library, see
/// <c>conformance/m26-laravel/gen-inflector.php</c>). Only English is supported.
/// </summary>
public static class Pluralizer
{
    private static readonly string[] UncountableWords = ["recommended", "related"];

    private static readonly Regex PluralUninflected = new("^(?:" + string.Join('|', InflectorTables.PluralUninflected) + ")$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex SingularUninflected = new("^(?:" + string.Join('|', InflectorTables.SingularUninflected) + ")$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly (Regex Pattern, string Replacement)[] PluralRules = Compile(InflectorTables.PluralRules);
    private static readonly (Regex Pattern, string Replacement)[] SingularRules = Compile(InflectorTables.SingularRules);

    private static readonly Dictionary<string, string> PluralIrregular = BuildIrregular(InflectorTables.Irregular, static x => (x.Singular, x.Plural));
    private static readonly Dictionary<string, string> SingularIrregular = BuildIrregular(InflectorTables.Irregular, static x => (x.Plural, x.Singular));

    private static Dictionary<string, string> BuildIrregular((string Singular, string Plural)[] source, Func<(string Singular, string Plural), (string Key, string Value)> selector)
    {
        var dict = new Dictionary<string, string>(source.Length, StringComparer.Ordinal);
        foreach (var entry in source)
        {
            var (key, value) = selector(entry);
            dict[key] = value; // last entry wins, matching doctrine/inflector's array_flip/map ('axes' -> 'axe')
        }
        return dict;
    }

    private static (Regex, string)[] Compile((string Pattern, string Replacement)[] rules)
        => [.. rules.Select(r => (new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)), r.Replacement))];

    /// <summary><c>Pluralizer::plural($value, $count)</c>: the value itself when the count is one, the word is uncountable or does not end in a letter or digit.</summary>
    public static string Plural(string value, long count = 2)
    {
        if (Math.Abs(count) == 1 || Uncountable(value) || !EndsInWordCharacter(value))
            return value;
        return MatchCase(Inflect(value, PluralUninflected, PluralIrregular, PluralRules), value);
    }

    /// <summary><c>Pluralizer::singular($value)</c>.</summary>
    public static string Singular(string value)
        => MatchCase(Inflect(value, SingularUninflected, SingularIrregular, SingularRules), value);

    private static bool EndsInWordCharacter(string value)
    {
        if (value.Length == 0)
            return false;
        var last = value[^1];
        return last is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') || (last >= '\u0080' && last <= '￿');
    }

    private static bool Uncountable(string value)
        => Array.IndexOf(UncountableWords, value.ToLowerInvariant()) >= 0;

    private static string Inflect(string word, Regex uninflected, Dictionary<string, string> irregular, (Regex Pattern, string Replacement)[] rules)
    {
        if (word.Length == 0)
            return string.Empty;
        try
        {
            if (uninflected.IsMatch(word))
                return word;
            var lower = word.ToLowerInvariant();
            if (irregular.TryGetValue(lower, out var to))
                return lower[0] != word[0] ? char.ToUpperInvariant(to[0]) + to[1..] : to;
            foreach (var (pattern, replacement) in rules)
            {
                if (pattern.IsMatch(word))
                    return pattern.Replace(word, m => PhpRegex.Expand(replacement, m), 1);
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }
        return word;
    }

    // Laravel's matchCase: the first of lower, upper, ucfirst and ucwords that leaves the original unchanged.
    private static string MatchCase(string value, string comparison)
    {
        if (Mb.Lower(comparison) == comparison)
            return Mb.Lower(value);
        if (Mb.Upper(comparison) == comparison)
            return Mb.Upper(value);
        if (Str.PhpUcfirst(comparison) == comparison)
            return Str.PhpUcfirst(value);
        if (Str.PhpUcwords(comparison) == comparison)
            return Str.PhpUcwords(value);
        return value;
    }
}
