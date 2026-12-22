using System.Collections.Concurrent;
using LaraNet.Core.Configuration.DotEnv;

namespace LaraNet.Core.Configuration;

/// <summary>
/// Where environment variables are read and written: the process environment by default (Laravel's <c>putenv</c>,
/// <c>$_ENV</c> and <c>$_SERVER</c> adapters), or an in-memory store for tests.
/// </summary>
public interface IEnvironmentStore
{
    /// <summary>The value, or null when the variable is not set. An empty value is set.</summary>
    string? Get(string name);

    /// <summary>Sets the variable. Returns false when the store refuses (a name or value with a NUL character).</summary>
    bool Set(string name, string value);

    /// <summary>Removes the variable. Returns false when the store refuses.</summary>
    bool Clear(string name);
}

/// <summary>
/// The process environment. On Unix and macOS an empty value counts as set, as with PHP's <c>getenv</c>; on Windows
/// the operating system cannot hold an empty variable, so setting one removes it.
/// </summary>
public sealed class ProcessEnvironmentStore : IEnvironmentStore
{
    /// <summary>The shared instance.</summary>
    public static ProcessEnvironmentStore Instance { get; } = new();

    public string? Get(string name)
        => string.IsNullOrEmpty(name) || name.Contains('\0') || name.Contains('=') ? null : Environment.GetEnvironmentVariable(name);

    public bool Set(string name, string value)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\0') || name.Contains('=') || value.Contains('\0'))
            return false;
        Environment.SetEnvironmentVariable(name, value);
        return true;
    }

    public bool Clear(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\0') || name.Contains('='))
            return false;
        Environment.SetEnvironmentVariable(name, null);
        return true;
    }
}

/// <summary>An environment held in memory, for tests and for loading a file without touching the process.</summary>
public sealed class InMemoryEnvironmentStore : IEnvironmentStore
{
    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    /// <summary>A store holding <paramref name="values"/>.</summary>
    public InMemoryEnvironmentStore(IEnumerable<KeyValuePair<string, string>>? values = null)
    {
        if (values is null)
            return;
        foreach (var (key, value) in values)
            _values[key] = value;
    }

    public string? Get(string name) => _values.TryGetValue(name, out var value) ? value : null;

    public bool Set(string name, string value)
    {
        _values[name] = value;
        return true;
    }

    public bool Clear(string name)
    {
        _values.TryRemove(name, out _);
        return true;
    }

    /// <summary>Every variable, for assertions.</summary>
    public IReadOnlyDictionary<string, string> All => _values;
}

/// <summary>
/// Laravel's <c>env()</c> and <c>Illuminate\Support\Env</c>. Reads the process environment, which
/// <see cref="LoadFile"/> fills from <c>.env</c> without overwriting variables that are already set. Values convert as
/// Laravel's do: <c>true</c>/<c>(true)</c> become <see langword="true"/>, <c>false</c>/<c>(false)</c>
/// <see langword="false"/>, <c>empty</c>/<c>(empty)</c> an empty string, <c>null</c>/<c>(null)</c> <see langword="null"/>
/// (case ignored), and a value wrapped in matching quotes loses them. Call <c>env()</c> from configuration files only:
/// once <c>config:cache</c> has run, <c>.env</c> is no longer loaded, so a key that only <c>.env</c> sets reads as unset
/// everywhere else, exactly as in Laravel.
/// </summary>
public static class Env
{
    private static readonly AsyncLocal<IEnvironmentStore?> Scoped = new();
    private static IEnvironmentStore _store = ProcessEnvironmentStore.Instance;

    /// <summary>The store <see cref="Get(string, object?)"/> reads: the current <see cref="UseStore"/> scope's, or the global one.</summary>
    public static IEnvironmentStore Store => Scoped.Value ?? _store;

    /// <summary>Replaces the global store (Laravel's <c>Env::extend</c>/<c>disablePutenv</c> territory). Returns the previous one.</summary>
    public static IEnvironmentStore SetGlobalStore(IEnvironmentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var previous = _store;
        _store = store;
        return previous;
    }

    /// <summary>
    /// Reads <paramref name="store"/> instead of the global store on this async flow until the returned scope is
    /// disposed: tests load and read an environment without touching the process.
    /// </summary>
    public static IDisposable UseStore(IEnvironmentStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var previous = Scoped.Value;
        Scoped.Value = store;
        return new Restore(previous);
    }

    private sealed class Restore(IEnvironmentStore? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }

    /// <summary>
    /// <c>env($key, $default)</c>: a <see cref="string"/>, <see langword="true"/>, <see langword="false"/> or
    /// <see langword="null"/> (see the class remarks), or <paramref name="defaultValue"/> when the variable is not set.
    /// </summary>
    public static object? Get(string key, object? defaultValue = null)
    {
        var raw = Store.Get(key);
        return raw is null ? defaultValue : Convert(raw);
    }

    /// <summary><c>env($key, fn () => ...)</c>: the default is computed only when the variable is not set.</summary>
    public static object? Get(string key, Func<object?> defaultValue)
    {
        ArgumentNullException.ThrowIfNull(defaultValue);
        var raw = Store.Get(key);
        return raw is null ? defaultValue() : Convert(raw);
    }

    /// <summary><c>Env::getOrFail($key)</c>: throws when the variable is not set.</summary>
    public static object? GetOrFail(string key)
    {
        var raw = Store.Get(key) ?? throw new InvalidOperationException($"Environment variable [{key}] has no value.");
        return Convert(raw);
    }

    /// <summary>
    /// The value as a string: <see cref="Get(string, object?)"/>, with <see langword="true"/> and
    /// <see langword="false"/> written as <c>true</c>/<c>false</c>; <paramref name="defaultValue"/> when the variable is not set or is
    /// <c>null</c>.
    /// </summary>
    public static string? String(string key, string? defaultValue = null) => Get(key, defaultValue) switch
    {
        null => defaultValue,
        true => "true",
        false => "false",
        string s => s,
        var other => other.ToString(),
    };

    /// <summary>The value as a boolean: <c>true</c>/<c>(true)</c> and <c>false</c>/<c>(false)</c>, else PHP's truthiness of the string (empty and <c>"0"</c> are false).</summary>
    public static bool Bool(string key, bool defaultValue = false) => Get(key, defaultValue) switch
    {
        bool b => b,
        null => false,
        string s => s.Length != 0 && s != "0",
        _ => defaultValue,
    };

    /// <summary>
    /// PHP's <c>(bool)</c> cast, which Laravel applies to <c>'enabled' =&gt; env('X', true)</c> wherever the value is used as a
    /// condition: null, <c>false</c>, <c>0</c>, <c>0.0</c>, <c>""</c>, <c>"0"</c> and an empty array are false; everything else is
    /// true, including <c>"off"</c>, <c>"no"</c>, <c>"false "</c> and <c>"0.0"</c> (<c>env()</c> itself already turned the
    /// strings <c>false</c> and <c>(false)</c> into <c>false</c>).
    /// </summary>
    public static bool IsTruthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length != 0 && s != "0",
        long l => l != 0,
        int i => i != 0,
        double d => d != 0,
        System.Collections.ICollection collection => collection.Count != 0,
        _ => true,
    };

    /// <summary>
    /// A feature flag the way Laravel's config files write it (<c>'enabled' =&gt; env(<paramref name="variable"/>, ...)</c>), cast with
    /// <see cref="IsTruthy"/>: the configuration value <paramref name="key"/> when it is set and not null (<c>config/*.json</c> or an
    /// <see cref="IConfigFile"/> that reads the variable itself), else the variable <paramref name="variable"/> when it is set at all
    /// (an empty value is false, <c>null</c> is false, as in Laravel), else null: no decision (also when the configuration came from the cache with a null here), so the caller applies its
    /// environment default (LaraNet keeps Telescope and Pulse off in production, where Laravel's <c>env('...', true)</c> is on).
    /// </summary>
    public static bool? Flag(ConfigRepository? config, string key, string variable)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(variable);
        return TryFlagValue(config, key, variable, out var value) ? IsTruthy(value) : null;
    }

    // The value a flag is decided on, or false when nothing decides it. A configuration loaded from the cache has already read the
    // variable: a cached null means "not decided" and the variable is not read again (a variable set after config:cache changes nothing).
    private static bool TryFlagValue(ConfigRepository? config, string key, string variable, out object? value)
    {
        if (config?.Get(key) is { } configured)
        {
            value = configured;
            return true;
        }
        value = null;
        if (config is { LoadedFromCache: true } && config.Has(key))
            return false;
        if (Store.Get(variable) is not { } raw)
            return false;
        value = Convert(raw);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="value"/> is a string that PHP's <c>(bool)</c> cast reads as true although it is written like a
    /// "no": <c>off</c>, <c>no</c>, <c>disabled</c>, <c>n</c>, <c>f</c>, or <c>false</c>, <c>0</c>, <c>null</c>, <c>empty</c> with spaces or
    /// quotes around them, in any case. Laravel switches the feature on for these, which is almost never what the operator meant.
    /// </summary>
    public static bool IsAmbiguousNegative(object? value)
        => value is string s && IsTruthy(s) && s.Trim().ToLowerInvariant() is "off" or "no" or "disabled" or "n" or "f" or "false" or "0" or "null" or "empty";

    /// <summary>
    /// The notice for a feature flag (<paramref name="variable"/>, read like <see cref="Flag"/>) whose value is an ambiguous negative,
    /// or null when it is not. In <c>production</c> it is an error and the caller keeps the feature off; elsewhere a warning.
    /// </summary>
    public static StartupNotice? AmbiguousFlagNotice(ConfigRepository? config, string key, string variable, string feature, string? environmentName)
    {
        if (!TryFlagValue(config, key, variable, out var value) || !IsAmbiguousNegative(value))
            return null;
        var shown = (string)value!;
        var production = string.Equals(environmentName, "production", StringComparison.OrdinalIgnoreCase);
        var text = $"{variable} is \"{(shown.Length <= 12 ? shown : "...")}\", which Laravel's env() cast reads as ON. ";
        return production
            ? new StartupNotice(true, text + $"Because this is production, {feature} stays OFF. Write false or 0 to turn it off, or true or 1 to turn it on.")
            : new StartupNotice(false, text + $"{feature} is ON. Write false or 0 to turn it off.");
    }

    /// <summary>The value as an integer, or <paramref name="defaultValue"/> when it is not set or not an integer.</summary>
    public static long Int(string key, long defaultValue = 0)
        => Get(key) is string s && long.TryParse(s.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : defaultValue;

    /// <summary>Laravel's conversion of a raw value (<c>Env::getOption</c>).</summary>
    public static object? Convert(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        switch (value.ToLowerInvariant())
        {
            case "true":
            case "(true)":
                return true;
            case "false":
            case "(false)":
                return false;
            case "empty":
            case "(empty)":
                return "";
            case "null":
            case "(null)":
                return null;
        }
        // /\A(['"])(.*)\1\z/: '.' does not match a newline, so a multiline value keeps its quotes.
        if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0] && !value.AsSpan(1, value.Length - 2).Contains('\n'))
            return value[1..^1];
        return value;
    }

    /// <summary>
    /// Loads a <c>.env</c> file into <paramref name="store"/> (default: <see cref="Store"/>) with Laravel's rules and returns
    /// what it set. Throws <see cref="DotEnvParseException"/> for an invalid file. A missing file loads nothing (Laravel's
    /// <c>safeLoad</c>).
    /// </summary>
    public static IReadOnlyDictionary<string, string?> LoadFile(string path, IEnvironmentStore? store = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!File.Exists(path))
            return new Dictionary<string, string?>();
        var entries = DotEnvParser.Parse(File.ReadAllBytes(path));
        return new DotEnvLoader(store ?? Store).Load(entries);
    }

    /// <summary>
    /// Laravel's <c>Env::writeVariable</c>: adds or replaces <paramref name="key"/> in an existing <c>.env</c> file, quoting
    /// a value that is not purely alphanumeric. An existing line is replaced only with <paramref name="overwrite"/>.
    /// </summary>
    public static void WriteVariable(string key, string value, string pathToFile, bool overwrite = false)
        => WriteVariables([new(key, value)], pathToFile, overwrite);

    /// <summary>Laravel's <c>Env::writeVariables</c>.</summary>
    public static void WriteVariables(IEnumerable<KeyValuePair<string, string>> variables, string pathToFile, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(variables);
        if (!File.Exists(pathToFile))
            throw new InvalidOperationException($"The file [{pathToFile}] does not exist.");
        var lines = File.ReadAllText(pathToFile).Split(Environment.NewLine).ToList();
        foreach (var (key, value) in variables)
            lines = AddVariable(key, value, lines, overwrite);
        File.WriteAllText(pathToFile, string.Join(Environment.NewLine, lines));
    }

    private static List<string> AddVariable(string key, string value, List<string> lines, bool overwrite)
    {
        var prefix = key.Split('_')[0] + "_";
        var lastPrefixIndex = -1;
        var shouldQuote = !(value.Length > 0 && value.All(char.IsAsciiLetterOrDigit));
        string[] variations = [key + "=" + QuoteValue(value), key + "=" + value];
        var lineToAdd = value.Length == 0 ? key + "=" : shouldQuote ? variations[0] : variations[1];
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                lastPrefixIndex = index;
            if (variations.Contains(line))
                return lines;
            if (line == key + "=")
            {
                lines[index] = lineToAdd;
                return lines;
            }
            if (line.StartsWith(key + "=", StringComparison.Ordinal))
            {
                if (overwrite)
                    lines[index] = lineToAdd;
                return lines;
            }
        }
        if (lastPrefixIndex == -1)
        {
            if (lines.Count > 0 && lines[^1].Length != 0)
                lines.Add("");
            lines.Add(lineToAdd);
            return lines;
        }
        lines.Insert(lastPrefixIndex + 1, lineToAdd);
        return lines;
    }

    private static string QuoteValue(string input)
    {
        static string AddSlashesExcept(string value, char except)
        {
            var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\0", "\\0", StringComparison.Ordinal);
            return escaped.Replace("\\" + except, except.ToString(), StringComparison.Ordinal);
        }
        return input.Contains('"') ? "'" + AddSlashesExcept(input, '"') + "'" : "\"" + AddSlashesExcept(input, '\'') + "\"";
    }
}
