using System.Text.RegularExpressions;

namespace LaraNet.Core.Validation.Internal;

/// <summary>Laravel's <c>Arr</c> and <c>data_*</c> helpers over <see cref="ValidationArray"/>, with dot paths.</summary>
internal static class Arr
{
    /// <summary>A value that is not there (<c>UndefinedValue</c>, <c>new stdClass</c> in <c>validated()</c>).</summary>
    public static readonly object Missing = new();

    public static bool Exists(ValidationArray array, string key) => array.ContainsKey(key);

    /// <summary><c>Arr::get($array, $key, $default)</c>.</summary>
    public static object? Get(ValidationArray array, string? key, object? @default = null)
    {
        if (key is null)
            return array;
        if (array.TryGetValue(key, out var direct))
            return direct;
        if (!key.Contains('.'))
            return @default;
        return TryWalk(array, key, out var found) ? found : @default;
    }

    // Follows the dot path of `key` through nested arrays, one segment at a time (no Split allocation).
    private static bool TryWalk(object? current, string key, out object? found)
    {
        var start = 0;
        while (true)
        {
            var dot = key.IndexOf('.', start);
            var segment = dot < 0 ? key[start..] : key[start..dot];
            if (current is not ValidationArray nested || !nested.TryGetValue(segment, out current))
            {
                found = null;
                return false;
            }
            if (dot < 0)
            {
                found = current;
                return true;
            }
            start = dot + 1;
        }
    }

    /// <summary><c>Arr::has($array, $key)</c>.</summary>
    public static bool Has(ValidationArray array, string key)
    {
        if (key.Length == 0)
            return false;
        if (array.ContainsKey(key))
            return true;
        return key.Contains('.') && TryWalk(array, key, out _);
    }

    /// <summary><c>Arr::has($array, $keys)</c>: every key.</summary>
    public static bool HasAll(ValidationArray array, IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
            return false;
        foreach (var key in keys)
        {
            if (!Has(array, key))
                return false;
        }
        return true;
    }

    /// <summary><c>Arr::hasAny($array, $keys)</c>.</summary>
    public static bool HasAny(ValidationArray array, IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            if (Has(array, key))
                return true;
        }
        return false;
    }

    /// <summary><c>Arr::set($array, $key, $value)</c>: missing or non-array segments become arrays.</summary>
    public static void Set(ValidationArray array, string key, object? value)
    {
        var segments = key.Split('.');
        var current = array;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!current.TryGetValue(segments[i], out var next) || next is not ValidationArray nested)
            {
                nested = new ValidationArray();
                current.Set(segments[i], nested);
            }
            current = nested;
        }
        current.Set(segments[^1], value);
    }

    /// <summary><c>Arr::forget($array, $key)</c>.</summary>
    public static void Forget(ValidationArray array, string key)
    {
        if (array.Remove(key))
            return;
        var parts = key.Split('.');
        var current = array;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (current.TryGetValue(parts[i], out var next) && next is ValidationArray nested)
                current = nested;
            else
                return;
        }
        current.Remove(parts[^1]);
    }

    /// <summary><c>Arr::dot($array)</c>: nested non-empty arrays are flattened; empty arrays stay as values.</summary>
    public static List<KeyValuePair<string, object?>> Dot(ValidationArray array)
    {
        var results = new List<KeyValuePair<string, object?>>();
        Flatten(array, string.Empty, results);
        return results;
    }

    private static void Flatten(ValidationArray array, string prefix, List<KeyValuePair<string, object?>> results)
    {
        foreach (var (key, value) in array)
        {
            var newKey = prefix + key;
            if (value is ValidationArray { Count: > 0 } nested)
                Flatten(nested, newKey + ".", results);
            else
                results.Add(new(newKey, value));
        }
    }

    /// <summary><c>data_get($target, $key, $default)</c> without wildcards.</summary>
    public static object? DataGet(object? target, string key, object? @default)
        => TryWalk(target, key, out var found) ? found : @default;

    /// <summary>
    /// <c>data_set($target, $key, $value, $overwrite)</c> with <c>*</c> segments; returns the (possibly replaced) target.
    /// </summary>
    public static object? DataSet(object? target, ReadOnlySpan<string> segments, object? value, bool overwrite)
    {
        var segment = segments[0];
        var rest = segments[1..];
        if (segment == "*")
        {
            if (target is not ValidationArray array)
                return new ValidationArray();
            if (rest.Length > 0)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    var (key, inner) = array.At(i);
                    var updated = DataSet(inner, rest, value, overwrite);
                    if (!ReferenceEquals(updated, inner))
                        array.Set(key, updated);
                }
            }
            else if (overwrite)
            {
                foreach (var key in array.Keys.ToList())
                    array.Set(key, value);
            }
            return array;
        }
        if (target is ValidationArray accessible)
        {
            if (rest.Length > 0)
            {
                if (!accessible.TryGetValue(segment, out var inner))
                {
                    inner = new ValidationArray();
                    accessible.Set(segment, inner);
                }
                var updated = DataSet(inner, rest, value, overwrite);
                if (!ReferenceEquals(updated, inner))
                    accessible.Set(segment, updated);
            }
            else if (overwrite || !accessible.ContainsKey(segment))
            {
                accessible.Set(segment, value);
            }
            return accessible;
        }
        var created = new ValidationArray();
        if (rest.Length > 0)
            created.Set(segment, DataSet(null, rest, value, overwrite));
        else if (overwrite)
            created.Set(segment, value);
        return created;
    }

    /// <summary><c>Str::is($pattern, $value)</c>: <c>*</c> matches anything, including dots.</summary>
    public static bool StrIs(string pattern, string value)
    {
        if (pattern == value)
            return true;
        if (!pattern.Contains('*'))
            return false;
        return WildcardKey.Glob(pattern, value);
    }

    /// <summary>A rule key with <c>*</c> as a regex fragment: each <c>*</c> matches one segment (<c>[^.]*</c>).</summary>
    public static string WildcardPattern(string attribute)
        => Regex.Escape(attribute).Replace("\\*", "[^.]*", StringComparison.Ordinal);
}

/// <summary>Laravel's <c>ValidationData</c>: the data a wildcard rule key expands over.</summary>
internal static class WildcardData
{
    /// <summary><c>ValidationData::initializeAndGatherData</c>: the dotted data under the key's explicit prefix.</summary>
    public static List<KeyValuePair<string, object?>> InitializeAndGatherData(string attribute, ValidationArray masterData)
    {
        var initialized = InitializeAttributeOnData(attribute, masterData);
        var data = initialized is ValidationArray array ? Arr.Dot(array) : [];
        // Linear: a set for the matched prefixes and an index for array_merge, where Laravel's arrays are hash maps.
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pattern = new Regex("^" + Arr.WildcardPattern(attribute), RegexOptions.CultureInvariant);
        foreach (var (key, _) in data)
        {
            var match = pattern.Match(key);
            if (match.Success && seen.Add(match.Value))
                keys.Add(match.Value);
        }
        // array_merge: a key already present keeps its place and takes the new value.
        var merged = new List<KeyValuePair<string, object?>>(data);
        var positions = new Dictionary<string, int>(merged.Count, StringComparer.Ordinal);
        for (var i = 0; i < merged.Count; i++)
            positions.TryAdd(merged[i].Key, i);
        foreach (var key in keys)
        {
            var value = Arr.Get(masterData, key);
            if (positions.TryGetValue(key, out var index))
            {
                merged[index] = new(key, value);
            }
            else
            {
                positions[key] = merged.Count;
                merged.Add(new(key, value));
            }
        }
        return merged;
    }

    private static object? InitializeAttributeOnData(string attribute, ValidationArray masterData)
    {
        var explicitPath = LeadingExplicitAttributePath(attribute);
        var data = ExtractDataFromPath(explicitPath, masterData);
        if (!attribute.Contains('*') || attribute.EndsWith('*'))
            return data;
        return Arr.DataSet(data, attribute.Split('.'), null, overwrite: true);
    }

    /// <summary><c>ValidationData::extractDataFromPath</c>: a copy holding only the value at the path.</summary>
    public static object? ExtractDataFromPath(string? path, ValidationArray masterData)
    {
        if (path is null)
            return masterData.Clone();
        var value = Arr.Get(masterData, path, Arr.Missing);
        var results = new ValidationArray();
        if (!ReferenceEquals(value, Arr.Missing))
            Arr.Set(results, path, value is ValidationArray nested ? nested.Clone() : value);
        return results;
    }

    /// <summary><c>ValidationData::getLeadingExplicitAttributePath</c>: the key before its first <c>*</c>, or null.</summary>
    public static string? LeadingExplicitAttributePath(string attribute)
    {
        var star = attribute.IndexOf('*');
        var head = (star < 0 ? attribute : attribute[..star]).TrimEnd('.');
        return head.Length == 0 ? null : head;
    }
}
