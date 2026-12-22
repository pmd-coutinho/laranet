namespace LaraNet.Core.Configuration;

/// <summary>
/// <c>realpath</c> for the files LaraNet reads and writes on the developer's or the operator's behalf: every component that
/// is a symbolic link is followed, so a link in the middle of a path (a linked sub-folder) cannot lead somewhere the final
/// name does not show. Components that do not exist are kept as written.
/// </summary>
internal static class RealPath
{
    private const int MaxLinks = 40;

    /// <summary>The canonical path of <paramref name="path"/>, with every symbolic link resolved.</summary>
    public static string Resolve(string path)
    {
        path = Path.GetFullPath(path);
        var root = Path.GetPathRoot(path)!;
        var pending = new Stack<string>();
        Push(pending, path[root.Length..]);
        var current = root;
        var links = 0;
        while (pending.Count > 0)
        {
            var segment = pending.Pop();
            if (segment is "" or ".")
                continue;
            if (segment == "..")
            {
                current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current)) ?? root;
                continue;
            }

            var next = Path.Combine(current, segment);
            string? target;
            try
            {
                target = new FileInfo(next).LinkTarget;
            }
            catch (IOException)
            {
                target = null;
            }
            if (target is null)
            {
                current = next;
                continue;
            }
            if (++links > MaxLinks)
                throw new InvalidOperationException($"Too many levels of symbolic links in {path}.");
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target)!;
                Push(pending, target[current.Length..]);
            }
            else
            {
                Push(pending, target);
            }
        }
        return current;
    }

    /// <summary>Whether <paramref name="path"/> is strictly inside <paramref name="folder"/>, both resolved with <see cref="Resolve"/>.</summary>
    public static bool IsInside(string folder, string path)
    {
        var real = Resolve(path);
        var parent = Path.TrimEndingDirectorySeparator(Resolve(folder));
        return real.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void Push(Stack<string> pending, string relative)
    {
        var parts = relative.Split(['/', '\\'], StringSplitOptions.None);
        for (var i = parts.Length - 1; i >= 0; i--)
            pending.Push(parts[i]);
    }
}
