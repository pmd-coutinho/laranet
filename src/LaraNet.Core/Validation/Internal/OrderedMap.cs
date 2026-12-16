namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// A PHP-array-like ordered map from string keys: O(1) lookup, replace in place, append, and remove (a removed entry
/// is a hole until compaction, so a key set again after removal goes to the end, as in PHP). Used for the exploded
/// rules, where wildcard expansion can produce one entry per input item.
/// </summary>
internal sealed class OrderedMap<TValue>
{
    private readonly List<(string? Key, TValue Value)> _entries = [];
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);

    public int Count => _index.Count;

    public bool ContainsKey(string key) => _index.ContainsKey(key);

    public bool TryGetValue(string key, out TValue value)
    {
        if (_index.TryGetValue(key, out var position))
        {
            value = _entries[position].Value;
            return true;
        }
        value = default!;
        return false;
    }

    /// <summary>Replaces the value of an existing key in place, or appends a new key.</summary>
    public void Set(string key, TValue value)
    {
        if (_index.TryGetValue(key, out var position))
        {
            _entries[position] = (key, value);
            return;
        }
        _index[key] = _entries.Count;
        _entries.Add((key, value));
    }

    public bool Remove(string key)
    {
        if (!_index.Remove(key, out var position))
            return false;
        _entries[position] = (null, default!);
        if (_entries.Count > 32 && _index.Count < _entries.Count / 2)
            Compact();
        return true;
    }

    public void Clear()
    {
        _entries.Clear();
        _index.Clear();
    }

    /// <summary>The keys, in order.</summary>
    public IEnumerable<string> Keys
    {
        get
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Key is { } key)
                    yield return key;
            }
        }
    }

    /// <summary>A copy of the entries, in order.</summary>
    public List<KeyValuePair<string, TValue>> Snapshot()
    {
        var list = new List<KeyValuePair<string, TValue>>(_index.Count);
        foreach (var (key, value) in _entries)
        {
            if (key is not null)
                list.Add(new(key, value));
        }
        return list;
    }

    private void Compact()
    {
        var kept = 0;
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.Key is null)
                continue;
            _entries[kept] = entry;
            _index[entry.Key] = kept;
            kept++;
        }
        _entries.RemoveRange(kept, _entries.Count - kept);
    }
}
