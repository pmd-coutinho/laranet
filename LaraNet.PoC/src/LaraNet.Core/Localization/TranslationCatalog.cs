using System.Reflection;

namespace LaraNet.Core.Localization;

/// <summary>
/// Every translation line of an application, loaded once at startup and read-only afterwards, so any number of
/// requests can read it at once. Built by <see cref="TranslationCatalogBuilder"/> with Laravel's precedence: the
/// framework's lines, then the application's, each later path overriding the earlier per key.
/// </summary>
/// <remarks>
/// Laravel's <c>FileLoader</c> reads a group file the first time a key of it is used. LaraNet reads all of them at
/// startup instead, which needs no lock and no file access while serving, and fails the start on an invalid file
/// rather than the first request that needs it. Group lines are also indexed by their full key
/// (<c>messages.welcome</c>, <c>package::group.key</c>), so a lookup is one dictionary read with the key as given.
/// </remarks>
public sealed class TranslationCatalog
{
    private readonly Dictionary<string, LocaleLines> _locales;

    internal TranslationCatalog(Dictionary<string, LocaleLines> locales)
    {
        _locales = locales;
        Locales = [.. locales.Keys.Order(StringComparer.Ordinal)];
    }

    /// <summary>An empty catalog: every key is missing.</summary>
    public static TranslationCatalog Empty { get; } = new(new Dictionary<string, LocaleLines>(StringComparer.Ordinal));

    /// <summary>The locales that have at least one line, in ordinal order.</summary>
    public IReadOnlyList<string> Locales { get; }

    /// <summary>The line of a JSON key (<c>lang/{locale}.json</c>), or false.</summary>
    public bool TryGetJson(string locale, string key, out string line)
    {
        if (_locales.TryGetValue(locale, out var lines) && lines.Json.TryGetValue(key, out line!))
            return true;
        line = null!;
        return false;
    }

    /// <summary>
    /// The value of a group key (<c>group</c>, <c>group.item</c>, <c>package::group.item</c>) in one locale, as
    /// Laravel's <c>Arr::get</c> finds it: a <see cref="string"/> line, or an
    /// <see cref="IReadOnlyDictionary{TKey, TValue}"/> of lines for a group or nested array.
    /// </summary>
    public bool TryGetGroupValue(string locale, string key, out object value)
    {
        if (_locales.TryGetValue(locale, out var lines) && lines.Flat.TryGetValue(key, out value!))
            return true;
        value = null!;
        return false;
    }

    /// <summary>
    /// The lines (not groups) of one locale whose key starts with <paramref name="prefix"/> (<c>messages.</c>), as
    /// <see cref="TryGetGroupValue"/> finds them: the lines an Inertia page can look up (M14).
    /// </summary>
    public IEnumerable<KeyValuePair<string, string>> GroupLines(string locale, string prefix)
    {
        if (!_locales.TryGetValue(locale, out var lines))
            yield break;
        foreach (var (key, value) in lines.Flat)
        {
            if (value is string line && key.StartsWith(prefix, StringComparison.Ordinal))
                yield return new KeyValuePair<string, string>(key, line);
        }
    }

    /// <summary>The JSON keys of a locale, for reports and tests.</summary>
    public IEnumerable<string> JsonKeys(string locale)
        => _locales.TryGetValue(locale, out var lines) ? lines.Json.Keys : [];

    internal sealed class LocaleLines
    {
        public Dictionary<string, string> Json { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, object> Flat { get; } = new(StringComparer.Ordinal);
    }
}

/// <summary>
/// Builds a <see cref="TranslationCatalog"/> from directories, embedded resources and lines given in code, with
/// the layout and precedence of Laravel's <c>FileLoader</c>:
/// <list type="bullet">
/// <item><c>{locale}.json</c>: JSON lines, for keys that are the text itself. Later sources override earlier ones per key.</item>
/// <item><c>{locale}/{group}.json</c>, also in subfolders (<c>{locale}/admin/users.json</c> is the group
/// <c>admin/users</c>): group lines, merged recursively, later sources winning.</item>
/// <item><c>vendor/{namespace}/{locale}/{group}.json</c>: an application's override of a package's lines.</item>
/// </list>
/// </summary>
public sealed class TranslationCatalogBuilder
{
    /// <summary>The prefix of the logical name of embedded translation files: <c>laranet/lang/en/messages.json</c>.</summary>
    public const string ResourcePrefix = "laranet/lang/";

    private readonly List<(string Name, IReadOnlyList<(string Path, byte[] Content)> Files)> _paths = [];
    private readonly List<(string Name, IReadOnlyList<(string Path, byte[] Content)> Files)> _jsonPaths = [];
    private readonly List<(string Namespace, string Name, IReadOnlyList<(string Path, byte[] Content)> Files)> _namespaces = [];
    private readonly List<(string Namespace, string Locale, IReadOnlyDictionary<string, string> Lines)> _added = [];

    /// <summary>Adds a folder laid out like Laravel's <c>lang</c> folder (Laravel's <c>addPath</c>). A missing folder adds nothing.</summary>
    public TranslationCatalogBuilder AddPath(string directory)
    {
        _paths.Add((directory, ReadDirectory(directory)));
        return this;
    }

    /// <summary>Adds the translation files embedded in <paramref name="assembly"/> under <paramref name="prefix"/>.</summary>
    public TranslationCatalogBuilder AddAssembly(Assembly assembly, string prefix = ResourcePrefix)
    {
        _paths.Add((assembly.GetName().Name + ":" + prefix, ReadResources(assembly, prefix)));
        return this;
    }

    /// <summary>Adds a folder of <c>{locale}.json</c> files only (Laravel's <c>addJsonPath</c>).</summary>
    public TranslationCatalogBuilder AddJsonPath(string directory)
    {
        _jsonPaths.Add((directory, ReadDirectory(directory)));
        return this;
    }

    /// <summary>Adds a package's lines, read with <c>namespace::group.key</c> (Laravel's <c>addNamespace</c>).</summary>
    public TranslationCatalogBuilder AddNamespace(string ns, string directory)
    {
        ValidateNamespace(ns);
        _namespaces.Add((ns, directory, ReadDirectory(directory)));
        return this;
    }

    /// <summary>Adds a package's lines embedded in <paramref name="assembly"/> under <paramref name="prefix"/>.</summary>
    public TranslationCatalogBuilder AddNamespace(string ns, Assembly assembly, string prefix = ResourcePrefix)
    {
        ValidateNamespace(ns);
        _namespaces.Add((ns, assembly.GetName().Name + ":" + prefix, ReadResources(assembly, prefix)));
        return this;
    }

    /// <summary>
    /// Adds lines given in code, keyed <c>group.item</c> (Laravel's <c>addLines</c>). They are merged over the files'
    /// lines of the same group.
    /// </summary>
    public TranslationCatalogBuilder AddLines(IReadOnlyDictionary<string, string> lines, string locale, string ns = "*")
    {
        ArgumentNullException.ThrowIfNull(lines);
        Translator.ValidateLocale(locale);
        _added.Add((ns, locale, lines));
        return this;
    }

    private static void ValidateNamespace(string ns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ns);
        if (ns == "*" || ns.Contains("::", StringComparison.Ordinal) || ns.Contains('.'))
            throw new ArgumentException($"'{ns}' is not a valid translation namespace.", nameof(ns));
    }

    /// <summary>Reads every file and builds the catalog.</summary>
    /// <exception cref="InvalidDataException">A file is not valid JSON.</exception>
    public TranslationCatalog Build()
    {
        var json = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var groups = new Dictionary<(string Namespace, string Group, string Locale), Dictionary<string, object>>();

        // Laravel: array_merge($this->jsonPaths, $this->paths), later files overriding earlier ones.
        foreach (var (name, files) in _jsonPaths.Concat(_paths))
        {
            foreach (var (path, content) in files)
            {
                if (path.Contains('/', StringComparison.Ordinal) || !path.EndsWith(".json", StringComparison.Ordinal))
                    continue;
                var locale = path[..^5];
                if (!IsSafeLocale(locale))
                    continue;
                var lines = GetOrAdd(json, locale);
                foreach (var (key, value) in TranslationJson.Parse(content, name + "/" + path))
                {
                    if (value is string line)
                        lines[key] = line;
                }
            }
        }

        // Package lines first, then each path's vendor/{namespace} override (Laravel's loadNamespaceOverrides).
        foreach (var (ns, name, files) in _namespaces)
        {
            foreach (var (path, content) in files)
            {
                if (SplitGroupPath(path) is { } parts)
                    Merge(groups, (ns, parts.Group, parts.Locale), TranslationJson.Parse(content, name + "/" + path));
            }
        }
        foreach (var (name, files) in _paths)
        {
            foreach (var (path, content) in files)
            {
                if (path.StartsWith("vendor/", StringComparison.Ordinal))
                {
                    var rest = path["vendor/".Length..];
                    var slash = rest.IndexOf('/');
                    if (slash <= 0 || SplitGroupPath(rest[(slash + 1)..]) is not { } vendorParts)
                        continue;
                    var ns = rest[..slash];
                    // Laravel only reads an override for a namespace that has been registered.
                    if (_namespaces.Any(n => n.Namespace == ns))
                        Merge(groups, (ns, vendorParts.Group, vendorParts.Locale), TranslationJson.Parse(content, name + "/" + path));
                    continue;
                }
                if (SplitGroupPath(path) is { } parts)
                    Merge(groups, ("*", parts.Group, parts.Locale), TranslationJson.Parse(content, name + "/" + path));
            }
        }

        foreach (var (ns, locale, lines) in _added)
        {
            foreach (var (key, value) in lines)
            {
                var dot = key.IndexOf('.');
                if (dot <= 0)
                    throw new ArgumentException($"The added line '{key}' needs a group: 'group.item'.", nameof(lines));
                var group = GetOrAdd(groups, (ns, key[..dot], locale));
                SetPath(group, key[(dot + 1)..], value);
            }
        }

        var locales = new Dictionary<string, TranslationCatalog.LocaleLines>(StringComparer.Ordinal);
        foreach (var (locale, lines) in json)
        {
            var target = GetOrAddLocale(locales, locale);
            foreach (var (key, value) in lines)
                target.Json[key] = value;
        }
        foreach (var ((ns, group, locale), lines) in groups)
            Flatten(GetOrAddLocale(locales, locale).Flat, ns == "*" ? group : ns + "::" + group, Freeze(lines));
        return new TranslationCatalog(locales);
    }

    private static TranslationCatalog.LocaleLines GetOrAddLocale(Dictionary<string, TranslationCatalog.LocaleLines> locales, string locale)
    {
        if (!locales.TryGetValue(locale, out var lines))
            locales[locale] = lines = new TranslationCatalog.LocaleLines();
        return lines;
    }

    private static TValue GetOrAdd<TKey, TValue>(Dictionary<TKey, TValue> map, TKey key) where TKey : notnull where TValue : new()
    {
        if (!map.TryGetValue(key, out var value))
            map[key] = value = new TValue();
        return value;
    }

    private static Dictionary<string, object> GetOrAdd(Dictionary<(string, string, string), Dictionary<string, object>> map, (string, string, string) key)
    {
        if (!map.TryGetValue(key, out var value))
            map[key] = value = new Dictionary<string, object>(StringComparer.Ordinal);
        return value;
    }

    // Laravel's Arr::set: "a.b" creates or walks nested arrays.
    private static void SetPath(Dictionary<string, object> lines, string item, string value)
    {
        var segments = item.Split('.');
        var current = lines;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!current.TryGetValue(segments[i], out var next) || next is not Dictionary<string, object> nested)
                current[segments[i]] = nested = new Dictionary<string, object>(StringComparer.Ordinal);
            current = nested;
        }
        current[segments[^1]] = value;
    }

    private static void Merge(Dictionary<(string, string, string), Dictionary<string, object>> groups, (string, string, string) key, Dictionary<string, object> lines)
    {
        if (groups.TryGetValue(key, out var existing))
            ReplaceRecursive(existing, lines);
        else
            groups[key] = lines;
    }

    // PHP's array_replace_recursive.
    private static void ReplaceRecursive(Dictionary<string, object> target, Dictionary<string, object> source)
    {
        foreach (var (key, value) in source)
        {
            if (value is Dictionary<string, object> nested && target.TryGetValue(key, out var current) && current is Dictionary<string, object> existing)
                ReplaceRecursive(existing, nested);
            else
                target[key] = value;
        }
    }

    // The catalog hands groups out (GetGroup, ValidationMessages), so they are read-only wrappers: a caller cannot
    // change a line for every later request.
    private static IReadOnlyDictionary<string, object> Freeze(Dictionary<string, object> lines)
    {
        var copy = new Dictionary<string, object>(lines.Count, StringComparer.Ordinal);
        foreach (var (key, value) in lines)
            copy[key] = value is Dictionary<string, object> nested ? Freeze(nested) : value;
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, object>(copy);
    }

    // Arr::get($lines, $item): an exact key wins (even one with dots), otherwise the item is walked one segment per
    // level. Walked paths are indexed first and exact dotted keys after, so an exact key overrides a walked path.
    private static void Flatten(Dictionary<string, object> flat, string prefix, IReadOnlyDictionary<string, object> lines)
    {
        flat[prefix] = lines;
        foreach (var (key, value) in lines)
        {
            if (!key.Contains('.', StringComparison.Ordinal))
                Walk(flat, prefix + "." + key, value);
        }
        foreach (var (key, value) in lines)
        {
            if (key.Contains('.', StringComparison.Ordinal))
                flat[prefix + "." + key] = value;
        }
    }

    private static void Walk(Dictionary<string, object> flat, string path, object value)
    {
        flat[path] = value;
        if (value is not IReadOnlyDictionary<string, object> nested)
            return;
        foreach (var (key, child) in nested)
        {
            if (!key.Contains('.', StringComparison.Ordinal))
                Walk(flat, path + "." + key, child);
        }
    }

    /// <summary><c>{locale}/{group}.json</c> (the group may contain slashes), or null.</summary>
    private static (string Locale, string Group)? SplitGroupPath(string path)
    {
        if (!path.EndsWith(".json", StringComparison.Ordinal))
            return null;
        var slash = path.IndexOf('/');
        if (slash <= 0 || slash == path.Length - 1)
            return null;
        var locale = path[..slash];
        var group = path[(slash + 1)..^5];
        if (!IsSafeLocale(locale) || group.Length == 0 || group.Contains("..", StringComparison.Ordinal) || group.Contains('.'))
            return null;
        return (locale, group);
    }

    // FileLoader::isUnsafePathSegment for a locale.
    private static bool IsSafeLocale(string locale)
        => locale.Length > 0 && !locale.Contains("..", StringComparison.Ordinal) && !locale.Contains('\\') && !locale.Contains('\0') && !locale.Contains('/');

    private static IReadOnlyList<(string Path, byte[] Content)> ReadDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
            return [];
        var root = Path.GetFullPath(directory);
        return [.. Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => (Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllBytes(file)))];
    }

    private static IReadOnlyList<(string Path, byte[] Content)> ReadResources(Assembly assembly, string prefix)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var files = new List<(string, byte[])>();
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            // MSBuild's %(RecursiveDir) uses the build machine's separator.
            var normalized = name.Replace('\\', '/');
            if (!normalized.StartsWith(prefix, StringComparison.Ordinal) || !normalized.EndsWith(".json", StringComparison.Ordinal))
                continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            files.Add((normalized[prefix.Length..], buffer.ToArray()));
        }
        return files;
    }
}
