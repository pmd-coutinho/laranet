using System.Collections;
using System.Globalization;

namespace LaraNet.Core.Configuration;

/// <summary>
/// A nested configuration array, as a Laravel config file returns: string keys mapping to strings, booleans, integers
/// (<see cref="long"/>), floats (<see cref="double"/>), lists, nested <see cref="ConfigTree"/>s or null. Write it with a
/// collection initializer: <c>new ConfigTree { ["name"] = Env.Get("APP_NAME", "LaraNet"), ["debug"] = Env.Get("APP_DEBUG", false) }</c>.
/// </summary>
public sealed class ConfigTree : Dictionary<string, object?>
{
    public ConfigTree() : base(StringComparer.Ordinal) { }

    public ConfigTree(IDictionary<string, object?> values) : base(values, StringComparer.Ordinal) { }
}

/// <summary>
/// A configuration file, Laravel's <c>config/{name}.php</c>: <see cref="Name"/> is the first segment of every key it
/// defines and <see cref="Define"/> returns its values, usually read from the environment with <see cref="Env.Get(string, object?)"/>.
/// The source generator registers every class that implements it (no reflection); <c>WithConfigFile&lt;T&gt;()</c>
/// adds one explicitly. A name with dots (<c>services.mail</c>) nests the file, as a subdirectory of <c>config/</c> does.
/// </summary>
public interface IConfigFile
{
    /// <summary>The file's name: <c>app</c>, <c>services</c>, …</summary>
    static abstract string Name { get; }

    /// <summary>The file's values. Runs once at startup, and not at all when the configuration is cached.</summary>
    static abstract ConfigTree Define();
}

/// <summary>The configuration files registered by generated code and by <c>WithConfigFile&lt;T&gt;()</c>.</summary>
public static class ConfigFiles
{
    private static readonly Lock Gate = new();
    private static readonly List<(string Name, Func<ConfigTree> Define)> Registered = [];

    /// <summary>Registers <typeparamref name="TFile"/> for every application built afterwards. Called by generated code.</summary>
    public static void Register<TFile>() where TFile : IConfigFile => Register(TFile.Name, TFile.Define);

    /// <summary>Registers a file by name. A name registered twice keeps the last definition.</summary>
    public static void Register(string name, Func<ConfigTree> define)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(define);
        lock (Gate)
        {
            Registered.RemoveAll(f => f.Name == name);
            Registered.Add((name, define));
        }
    }

    /// <summary>The registered files, in name order (Laravel sorts <c>config/</c> naturally).</summary>
    public static IReadOnlyList<(string Name, Func<ConfigTree> Define)> All
    {
        get
        {
            lock (Gate)
                return [.. Registered.OrderBy(static f => f.Name, StringComparer.Ordinal)];
        }
    }
}

/// <summary>
/// Laravel's config repository (<c>Illuminate\Config\Repository</c>, the <c>config()</c> helper): nested values read and
/// written with dot notation. Reads go through a flat index of every path, so <see cref="Get(string)"/> and the typed
/// readers allocate nothing on a hot path; a write rebuilds the index. Safe for concurrent reads and writes.
/// </summary>
public sealed class ConfigRepository
{
    private readonly Lock _gate = new();
    private readonly ConfigTree _items;
    private volatile Dictionary<string, object?> _index;

    /// <summary>A repository holding <paramref name="items"/> (normalized: integers become <see cref="long"/>, floats <see cref="double"/>, arrays lists).</summary>
    public ConfigRepository(IDictionary<string, object?>? items = null)
    {
        _items = items is null ? new ConfigTree() : (ConfigTree)Normalize(items)!;
        _index = BuildIndex(_items);
    }

    /// <summary>True when the repository was loaded from <c>config:cache</c>'s file instead of the configuration files.</summary>
    public bool LoadedFromCache { get; internal set; }

    /// <summary><c>config()->has($key)</c>: the key exists, even with a null value.</summary>
    public bool Has(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _index.ContainsKey(key);
    }

    /// <summary><c>config($key)</c>: the value, or null. Allocates nothing.</summary>
    public object? Get(string key) => Get(key, null);

    /// <summary>
    /// <c>config($key, $default)</c>: the value, or <paramref name="defaultValue"/> when the key does not exist. As in
    /// Laravel, a nested key that exists with a null value returns null, and a top-level key with a null value returns the default.
    /// </summary>
    public object? Get(string key, object? defaultValue)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_index.TryGetValue(key, out var value))
            return defaultValue;
        if (value is null && !key.Contains('.'))
            return defaultValue;
        return value;
    }

    /// <summary><c>config()->getMany([...])</c>: each key with its value, or the default given with it.</summary>
    public IReadOnlyDictionary<string, object?> GetMany(IEnumerable<KeyValuePair<string, object?>> keysWithDefaults)
    {
        ArgumentNullException.ThrowIfNull(keysWithDefaults);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, fallback) in keysWithDefaults)
            result[key] = Get(key, fallback);
        return result;
    }

    /// <summary><c>config()->string($key)</c>: throws <see cref="ArgumentException"/> when the value is not a string.</summary>
    public string String(string key, string? defaultValue = null)
        => Get(key, defaultValue) is string value ? value : throw TypeError(key, "a string", Get(key, defaultValue));

    /// <summary><c>config()->integer($key)</c>: throws when the value is not an integer.</summary>
    public long Integer(string key, long? defaultValue = null)
    {
        var value = Get(key, defaultValue);
        return value is long l ? l : throw TypeError(key, "an integer", value);
    }

    /// <summary><c>config()->float($key)</c>: throws when the value is not a float (an integer is not one, as in PHP).</summary>
    public double Float(string key, double? defaultValue = null)
    {
        var value = Get(key, defaultValue);
        return value is double d ? d : throw TypeError(key, "a float", value);
    }

    /// <summary><c>config()->boolean($key)</c>: throws when the value is not a boolean.</summary>
    public bool Boolean(string key, bool? defaultValue = null)
    {
        var value = Get(key, defaultValue);
        return value is bool b ? b : throw TypeError(key, "a boolean", value);
    }

    /// <summary><c>config()->array($key)</c>: a list or a nested tree; throws when the value is neither.</summary>
    public object Array(string key, object? defaultValue = null)
    {
        var value = Get(key, Normalize(defaultValue));
        return value is ConfigTree or List<object?> ? value : throw TypeError(key, "an array", value);
    }

    /// <summary>The value as a list (an <see cref="Array"/> that is a list); throws otherwise.</summary>
    public IReadOnlyList<object?> List(string key)
        => Get(key) is List<object?> list ? list : throw TypeError(key, "an array", Get(key));

    /// <summary>The value as a nested tree (an <see cref="Array"/> with keys); throws otherwise.</summary>
    public IReadOnlyDictionary<string, object?> Tree(string key)
        => Get(key) is ConfigTree tree ? tree : throw TypeError(key, "an array", Get(key));

    private static ArgumentException TypeError(string key, string expected, object? value)
        => new($"Configuration value for key [{key}] must be {expected}, {PhpType(value)} given.");

    /// <summary>The name PHP's <c>gettype()</c> gives a value of this type, as Laravel's messages print it.</summary>
    public static string PhpType(object? value) => value switch
    {
        null => "NULL",
        string => "string",
        bool => "boolean",
        long or int => "integer",
        double => "double",
        ConfigTree or IList => "array",
        _ => "object",
    };

    /// <summary><c>config([$key => $value])</c>: sets a value, creating missing levels and replacing a scalar on the way.</summary>
    public void Set(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            SetIn(_items, key, Normalize(value));
            _index = BuildIndex(_items);
        }
    }

    /// <summary>Sets several values at once.</summary>
    public void Set(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        lock (_gate)
        {
            foreach (var (key, value) in values)
                SetIn(_items, key, Normalize(value));
            _index = BuildIndex(_items);
        }
    }

    /// <summary><c>config()->prepend($key, $value)</c>: adds to the start of a list.</summary>
    public void Prepend(string key, object? value)
    {
        lock (_gate)
        {
            var list = Get(key, null) is List<object?> existing ? new List<object?>(existing) : [];
            list.Insert(0, Normalize(value));
            SetIn(_items, key, list);
            _index = BuildIndex(_items);
        }
    }

    /// <summary><c>config()->push($key, $value)</c>: adds to the end of a list.</summary>
    public void Push(string key, object? value)
    {
        lock (_gate)
        {
            var list = Get(key, null) is List<object?> existing ? new List<object?>(existing) : [];
            list.Add(Normalize(value));
            SetIn(_items, key, list);
            _index = BuildIndex(_items);
        }
    }

    /// <summary><c>config()->all()</c>: a deep copy of every value.</summary>
    public ConfigTree All()
    {
        lock (_gate)
            return (ConfigTree)DeepCopy(_items)!;
    }

    private static object? DeepCopy(object? value) => value switch
    {
        ConfigTree tree => new ConfigTree(tree.ToDictionary(static p => p.Key, static p => DeepCopy(p.Value), StringComparer.Ordinal)),
        List<object?> list => list.Select(DeepCopy).ToList(),
        _ => value,
    };

    // Arr::set: every level but the last becomes a tree, replacing a scalar or null.
    private static void SetIn(ConfigTree root, string key, object? value)
    {
        var segments = key.Split('.');
        var node = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            if (!node.TryGetValue(segment, out var child) || child is not ConfigTree tree)
            {
                tree = child is List<object?> list ? ListToTree(list) : new ConfigTree();
                node[segment] = tree;
            }
            node = tree;
        }
        node[segments[^1]] = value;
    }

    private static ConfigTree ListToTree(List<object?> list)
    {
        var tree = new ConfigTree();
        for (var i = 0; i < list.Count; i++)
            tree[i.ToString(CultureInfo.InvariantCulture)] = list[i];
        return tree;
    }

    /// <summary>Converts a value to the repository's types: integers to long, floats to double, arrays and enumerables to lists, dictionaries to trees.</summary>
    public static object? Normalize(object? value) => value switch
    {
        null or string or bool or long or double => value,
        int i => (long)i,
        short s => (long)s,
        byte b => (long)b,
        uint u => (long)u,
        float f => (double)f,
        decimal m => (double)m,
        ConfigTree tree => NormalizeTree(tree),
        IDictionary<string, object?> map => NormalizeTree(map),
        IDictionary<string, string> strings => NormalizeTree(strings.ToDictionary(static p => p.Key, static p => (object?)p.Value)),
        IEnumerable sequence when value is not string => sequence.Cast<object?>().Select(Normalize).ToList(),
        _ => value,
    };

    private static ConfigTree NormalizeTree(IDictionary<string, object?> map)
    {
        var tree = new ConfigTree();
        foreach (var (key, child) in map)
            tree[key] = Normalize(child);
        return tree;
    }

    // Every path Laravel's Arr::get reaches: nested keys joined with dots (list items by index), and top-level keys
    // that contain a dot as written. A dotted key below the top level is unreachable in Laravel, so it is not indexed.
    private static Dictionary<string, object?> BuildIndex(ConfigTree items)
    {
        var index = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in items)
        {
            if (key.Contains('.'))
                continue;
            Add(index, key, value);
        }
        foreach (var (key, value) in items)
        {
            if (key.Contains('.'))
                index[key] = value;
        }
        return index;

        static void Add(Dictionary<string, object?> index, string path, object? value)
        {
            index.TryAdd(path, value);
            switch (value)
            {
                case ConfigTree tree:
                    foreach (var (key, child) in tree)
                        if (!key.Contains('.'))
                            Add(index, path + "." + key, child);
                    break;
                case List<object?> list:
                    for (var i = 0; i < list.Count; i++)
                        Add(index, path + "." + i.ToString(CultureInfo.InvariantCulture), list[i]);
                    break;
            }
        }
    }
}
