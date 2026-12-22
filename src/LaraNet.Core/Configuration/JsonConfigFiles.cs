using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace LaraNet.Core.Configuration;

/// <summary>
/// Loads <c>config/*.json</c>: the JSON counterpart of a Laravel <c>config/{name}.php</c> file. The file's name is its top-level
/// key (<c>config/pulse.json</c> defines <c>pulse.*</c>) and its content is that file's array, so <c>{"path": "pulse"}</c> is
/// <c>pulse.path</c>. A file never runs code. Where Laravel writes <c>env('PULSE_ENABLED', true)</c>, write
/// <c>{"$env": "PULSE_ENABLED", "default": true}</c>: the value is the variable converted as <see cref="Env.Get(string, object?)"/> does
/// (<c>true</c>, <c>(true)</c>, <c>null</c>, <c>empty</c>, quotes), or <c>default</c> (JSON <c>null</c> when it is left out) when the
/// variable is not set at all. The object may hold only those two keys and is never the file's root. Comments and trailing
/// commas are allowed.
/// </summary>
/// <remarks>
/// Security: only <c>*.json</c> files directly in the <c>config</c> folder of the base path are read; a folder or file that is a
/// symbolic link leaving the base path (or the config folder) is refused, a file is at most <see cref="MaxFileBytes"/>, and a
/// file that is not valid JSON, repeats a key, or holds a malformed <c>$env</c> object fails startup with its name (and, for
/// JSON syntax errors, the line and position), never with a value. Environment variables are read only by the names a file
/// writes down.
/// </remarks>
internal static partial class JsonConfigFiles
{
    /// <summary>The largest <c>config/*.json</c> file read, in bytes.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    private const int MaxDepth = 32;

    /// <summary>
    /// The files in <c>{base}/config</c>, parsed and with their <c>$env</c> values resolved against <see cref="Env"/>'s current
    /// store, in name order. Empty when the folder does not exist. Throws <see cref="InvalidOperationException"/> for anything unusable,
    /// including the leftovers of older starter kits that would override the environment (<see cref="LegacyConfigFiles"/>).
    /// </summary>
    public static IReadOnlyList<(string Name, ConfigTree Tree)> Load(ApplicationPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var directory = paths.ConfigPath;
        if (!Directory.Exists(directory))
            return [];

        // Real paths (every link in the middle of a path resolved), so that a linked sub-folder cannot lead out either.
        var basePath = Path.TrimEndingDirectorySeparator(RealPath.Resolve(paths.BasePath));
        var configFolder = Path.TrimEndingDirectorySeparator(RealPath.Resolve(directory));
        if (!configFolder.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The config folder is a symbolic link that leaves the application's base path, so its files are not read.");

        var result = new List<(string, ConfigTree)>();
        foreach (var file in Directory.EnumerateFiles(configFolder, "*.json", SearchOption.TopDirectoryOnly).OrderBy(static f => f, StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(file);
            var name = fileName[..^".json".Length];
            if (name.StartsWith('.'))
                continue;
            if (!IsValidName(name))
                throw new InvalidOperationException($"config/{fileName}: a configuration file's name must be letters, digits, '_' or '-' (dots nest it, as in services.mail.json).");

            if (!RealPath.IsInside(configFolder, file))
                throw new InvalidOperationException($"config/{fileName} is a symbolic link that leaves the config folder, so it is not read.");
            Parsed parsed;
            try
            {
                parsed = ReadFile(new FileInfo(file), fileName);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // A link whose target is gone: say which config file, never the absolute path the runtime puts in its message.
                throw new InvalidOperationException($"config/{fileName} cannot be read: it is a link to a file that does not exist.", error);
            }
            LegacyConfigFiles.Check(name, fileName, parsed.Tree, parsed.Literals);
            result.Add((name, parsed.Tree));
        }
        return result;
    }

    /// <summary>Parses configuration JSON; <paramref name="fileName"/> only names the file in errors. For tests and <c>Load</c>.</summary>
    internal static ConfigTree Parse(ReadOnlySpan<byte> utf8, string fileName) => ParseFile(utf8, fileName).Tree;

    /// <summary>The settings of one file and the key paths (<c>a.b.c</c>) whose value is written out rather than read from the environment.</summary>
    internal sealed record Parsed(ConfigTree Tree, HashSet<string> Literals);

    internal static Parsed ParseFile(ReadOnlySpan<byte> utf8, string fileName)
    {
        if (utf8.Length > MaxFileBytes)
            throw TooLarge(fileName);
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
            utf8 = utf8[3..];
        if (!Utf8.IsValid(utf8))
            throw new InvalidOperationException($"config/{fileName} is not valid UTF-8 text.");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = MaxDepth,
            });
        }
        catch (JsonException error)
        {
            var where = error.LineNumber is { } line ? $" at line {line + 1}, position {(error.BytePositionInLine ?? 0) + 1}" : "";
            throw new InvalidOperationException($"config/{fileName} is not valid JSON{where}: {SafeMessage(error)}", error);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"config/{fileName} must hold one JSON object (the file's settings), not {Describe(document.RootElement.ValueKind)}.");
            var literals = new HashSet<string>(StringComparer.Ordinal);
            var tree = ToTree(document.RootElement, fileName, "", literals, root: true);
            var stem = fileName.EndsWith(".json", StringComparison.Ordinal) ? fileName[..^".json".Length] : fileName;
            if (tree.Count == 1 && tree.TryGetValue(stem, out var inner) && inner is ConfigTree)
                throw new InvalidOperationException($"config/{fileName} wraps its settings in a \"{stem}\" key. The file's name is already the key, so write the settings directly (remove the wrapper); a wrapped file would define {stem}.{stem}.*.");
            return new Parsed(tree, literals);
        }
    }

    private static Parsed ReadFile(FileInfo file, string fileName)
    {
        if (file.Length > MaxFileBytes)
            throw TooLarge(fileName);
        using var stream = file.OpenRead();
        var bytes = new byte[MaxFileBytes + 1];
        var read = 0;
        int count;
        while (read < bytes.Length && (count = stream.Read(bytes, read, bytes.Length - read)) > 0)
            read += count;
        return ParseFile(bytes.AsSpan(0, read), fileName);
    }

    private static InvalidOperationException TooLarge(string fileName)
        => new($"config/{fileName} is larger than {MaxFileBytes / 1024} KiB, the most a configuration file may be.");

    // System.Text.Json's reasons can quote the offending text (an unquoted value that starts like true, false or null quotes the rest
    // of its token). Keep a quoted span only when it is one of the fixed tokens JSON itself spells out, or at most two characters.
    private static string SafeMessage(JsonException error)
    {
        var message = error.Message;
        var cut = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
        if (cut > 0)
            message = message[..cut].TrimEnd(' ', '.') + ".";
        return QuotedSpan().Replace(message, static m => m.Groups[1].Value.Length <= 2 || m.Groups[1].Value is "true" or "false" or "null" ? m.Value : "'...'");
    }

    [GeneratedRegex("'([^']*)'")]
    private static partial Regex QuotedSpan();

    private static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private static bool IsValidName(string name)
    {
        foreach (var segment in name.Split('.'))
        {
            if (segment.Length == 0)
                return false;
            foreach (var c in segment)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-'))
                    return false;
            }
        }
        return true;
    }

    private static ConfigTree ToTree(JsonElement element, string file, string path, HashSet<string> literals, bool root = false)
    {
        var tree = new ConfigTree();
        foreach (var property in element.EnumerateObject())
        {
            if (root && property.Name == "$env")
                throw new InvalidOperationException($"config/{file}: the file itself cannot be an environment reference; \"$env\" goes where a value is.");
            var childPath = path.Length == 0 ? property.Name : path + "." + property.Name;
            if (tree.ContainsKey(property.Name))
                throw new InvalidOperationException($"config/{file}: the key [{childPath}] appears twice.");
            tree[property.Name] = ToValue(property.Value, file, childPath, literals);
        }
        return tree;
    }

    private static object? ToValue(JsonElement element, string file, string path, HashSet<string> literals)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object when IsEnvReference(element):
                return ResolveEnv(element, file, path, literals);
            case JsonValueKind.Object:
                return ToTree(element, file, path, literals);
            case JsonValueKind.Array:
                literals.Add(path);
                return ToList(element, file, path, literals);
        }
        literals.Add(path);
        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => ToNumber(element, file, path),
            _ => null,
        };
    }

    private static object ToNumber(JsonElement element, string file, string path)
    {
        if (IsInteger(element.GetRawText()) && element.TryGetInt64(out var l))
            return l;
        var d = element.GetDouble();
        if (!double.IsFinite(d))
            throw new InvalidOperationException($"config/{file}: the number at [{path}] is outside the range of a double.");
        return d;
    }

    private static List<object?> ToList(JsonElement element, string file, string path, HashSet<string> literals)
    {
        var list = new List<object?>();
        var index = 0;
        foreach (var item in element.EnumerateArray())
            list.Add(ToValue(item, file, path + "." + (index++).ToString(CultureInfo.InvariantCulture), literals));
        return list;
    }

    private static bool IsInteger(string raw) => raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0;

    private static bool IsEnvReference(JsonElement element)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals("$env"))
                return true;
        }
        return false;
    }

    private static object? ResolveEnv(JsonElement element, string file, string path, HashSet<string> literals)
    {
        string? name = null;
        object? fallback = null;
        var seenEnv = false;
        var seenDefault = false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name is "$env" or "default" && (property.Name == "$env" ? seenEnv : seenDefault))
                throw new InvalidOperationException($"config/{file}: [{path}] has \"{property.Name}\" twice.");
            switch (property.Name)
            {
                case "$env":
                    seenEnv = true;
                    if (property.Value.ValueKind != JsonValueKind.String || !IsVariableName(property.Value.GetString()!))
                        throw new InvalidOperationException($"config/{file}: [{path}] has a \"$env\" that is not an environment variable name (letters, digits and '_', not starting with a digit).");
                    name = property.Value.GetString();
                    break;
                case "default":
                    seenDefault = true;
                    fallback = ToValue(property.Value, file, path + ".default", new HashSet<string>());
                    break;
                default:
                    throw new InvalidOperationException($"config/{file}: [{path}] is an environment reference (\"$env\") and may only have \"default\" besides it, not \"{property.Name}\".");
            }
        }
        // Env.Get: a variable that is set wins (converted like Laravel's env()); one that is not set gives the default.
        return Env.Get(name!, fallback);
    }

    private static bool IsVariableName(string name)
    {
        if (name.Length == 0 || char.IsAsciiDigit(name[0]))
            return false;
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;
        }
        return true;
    }
}
