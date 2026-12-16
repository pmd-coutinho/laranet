
namespace LaraNet.Storage;

/// <summary>
/// Normalizes relative storage paths and blocks path traversal, NUL bytes, Windows drive/UNC roots,
/// backslash smuggling, and Unicode normalization tricks.
/// </summary>
public static class PathNormalizer
{
    // Every BMP character whose NFKC form contains a dot, a slash or a backslash, with that form. Normalization is a
    // no-op under invariant globalization (Native AOT defaults), so traversal checks use this table instead of
    // string.Normalize; StorageBehaviourM20Tests.Finding33_CompatibilityTable_CoversEveryNfkcDotAndSlash keeps it complete.
    private static readonly Dictionary<char, string> CompatibilityForms = new()
    {
        ['\u2024'] = ".", ['\u2025'] = "..", ['\u2026'] = "...",
        ['\u2100'] = "a/c", ['\u2101'] = "a/s", ['\u2105'] = "c/o", ['\u2106'] = "c/u",
        ['\u2488'] = "1.", ['\u2489'] = "2.", ['\u248A'] = "3.", ['\u248B'] = "4.", ['\u248C'] = "5.",
        ['\u248D'] = "6.", ['\u248E'] = "7.", ['\u248F'] = "8.", ['\u2490'] = "9.", ['\u2491'] = "10.",
        ['\u2492'] = "11.", ['\u2493'] = "12.", ['\u2494'] = "13.", ['\u2495'] = "14.", ['\u2496'] = "15.",
        ['\u2497'] = "16.", ['\u2498'] = "17.", ['\u2499'] = "18.", ['\u249A'] = "19.", ['\u249B'] = "20.",
        ['\u33C2'] = "a.m.", ['\u33C7'] = "Co.", ['\u33D8'] = "p.m.",
        ['\uFE19'] = "...", ['\uFE30'] = "..", ['\uFE52'] = ".", ['\uFE68'] = "\\",
        ['\uFF0E'] = ".", ['\uFF0F'] = "/", ['\uFF3C'] = "\\",
    };

    /// <summary>The longest key accepted, in UTF-8 bytes: S3's limit, and well inside PATH_MAX for a local disk.</summary>
    public const int MaxKeyBytes = 1024;

    /// <summary>The longest key segment accepted, in UTF-8 bytes: NAME_MAX on Linux and macOS.</summary>
    public const int MaxSegmentBytes = 255;

    /// <summary>True for a character whose compatibility (NFKC) form contains a dot, a slash or a backslash.</summary>
    internal static bool IsCompatibilitySeparatorOrDot(char c) => CompatibilityForms.ContainsKey(c);

    /// <summary>
    /// Normalizes a storage path the way Flysystem's <c>WhitespacePathNormalizer</c> does: backslashes become slashes,
    /// empty and <c>.</c> segments are dropped, and <c>..</c> is rejected. Unicode is kept exactly as given (NFC and
    /// NFD stay distinct, as in Flysystem). A segment whose compatibility form is <c>.</c> or <c>..</c> or contains a
    /// separator is rejected too, without depending on runtime normalization. A key longer than
    /// <see cref="MaxKeyBytes"/>, or with a segment longer than <see cref="MaxSegmentBytes"/>, throws
    /// <see cref="StorageKeyTooLongException"/>.
    /// </summary>
    public static string Normalize(string? path, bool allowEmpty = false)
    {
        if (string.IsNullOrEmpty(path))
            return allowEmpty ? string.Empty : throw new StoragePathTraversalException("Storage path cannot be empty.");

        // Reject NUL bytes, which would truncate native paths.
        if (path.IndexOf('\0') >= 0)
            throw new StoragePathTraversalException("Storage path contains a NUL byte.");

        // Reject Windows UNC paths (\\server\share) and drive-letter roots (C:\ or C:/ or C:).
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new StoragePathTraversalException($"Storage path '{path}' cannot be a UNC path.");
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            throw new StoragePathTraversalException($"Storage path '{path}' cannot contain a drive prefix.");

        // Replace Windows separators with forward slashes so ..\ is inspected identically to ../.
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            if (part == ".")
                continue;
            if (part == ".." || IsCompatibilityTraversal(part))
                throw new StoragePathTraversalException($"Path traversal detected in '{path}'.");
            if (System.Text.Encoding.UTF8.GetByteCount(part) > MaxSegmentBytes)
                throw new StorageKeyTooLongException($"A segment of storage path '{Shorten(path)}' is longer than {MaxSegmentBytes} bytes.");
            clean.Add(part);
        }

        if (clean.Count == 0)
            return allowEmpty ? string.Empty : throw new StoragePathTraversalException($"Storage path '{path}' resolves to empty.");

        var joined = string.Join('/', clean);
        if (System.Text.Encoding.UTF8.GetByteCount(joined) > MaxKeyBytes)
            throw new StorageKeyTooLongException($"Storage path '{Shorten(path)}' is longer than {MaxKeyBytes} bytes.");
        return joined;
    }

    /// <summary>True when <paramref name="key"/> (already normalized) is within <see cref="MaxKeyBytes"/>.</summary>
    internal static bool WithinBounds(string key) => System.Text.Encoding.UTF8.GetByteCount(key) <= MaxKeyBytes;

    private static string Shorten(string path) => path.Length <= 80 ? path : path[..80] + "…";

    private static bool IsCompatibilityTraversal(string part)
    {
        if (part.AsSpan().IndexOfAny(CompatibilityChars) < 0)
            return false;
        var mapped = new System.Text.StringBuilder(part.Length + 4);
        foreach (var c in part)
        {
            if (CompatibilityForms.TryGetValue(c, out var form))
                mapped.Append(form);
            else
                mapped.Append(c);
        }
        var text = mapped.ToString();
        return text is "." or ".." || text.Contains('/') || text.Contains('\\');
    }

    private static readonly System.Buffers.SearchValues<char> CompatibilityChars =
        System.Buffers.SearchValues.Create(string.Concat(CompatibilityForms.Keys));

    /// <summary>Like <see cref="Normalize"/>, but refuses a leading slash or backslash.</summary>
    public static string NormalizeStrictRelative(string? path, bool allowEmpty = false)
    {
        if (!string.IsNullOrEmpty(path) && (path[0] == '/' || path[0] == '\\'))
            throw new StoragePathTraversalException($"Absolute path '{path}' is not allowed.");
        return Normalize(path, allowEmpty);
    }

    /// <summary>Joins a prefix and an already-normalized relative path.</summary>
    public static string Join(string? prefix, string relativePath)
    {
        var cleanPrefix = string.IsNullOrEmpty(prefix) ? string.Empty : Normalize(prefix, allowEmpty: true);
        if (cleanPrefix.Length == 0)
            return relativePath;
        if (relativePath.Length == 0)
            return cleanPrefix;
        return cleanPrefix + "/" + relativePath;
    }
}
