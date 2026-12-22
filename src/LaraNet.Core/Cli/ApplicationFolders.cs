using LaraNet.Core.Configuration;

namespace LaraNet.Core.Cli;

/// <summary>
/// Which folder the generators write into. Laravel's code lives in <c>app/</c>, as in the starter kits and the shipped
/// templates; older applications and some samples use <c>App/</c>. On a case-sensitive file system (Linux) both can exist
/// next to each other, so the generators and installers use the one the application already has: <c>app/</c> when it
/// exists, else <c>App/</c> when that exists, else <c>app/</c> for a new application. The same goes for <c>tests/</c>
/// and <c>Tests/</c>. The namespace of generated code does not depend on the folder's case (it is <c>App.Http.Controllers</c>
/// style, as <see cref="ApplicationNamespace"/> builds it).
/// </summary>
public static class ApplicationFolders
{
    /// <summary>The folder of <paramref name="logicalFolder"/> (<c>App</c> or <c>Tests</c>, any case) as it is on disk, or its lower-case default.</summary>
    public static string Resolve(ApplicationPaths paths, string logicalFolder)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrEmpty(logicalFolder);
        var lower = logicalFolder.ToLowerInvariant();
        var pascal = char.ToUpperInvariant(lower[0]) + lower[1..];
        if (Directory.Exists(Path.Combine(paths.BasePath, lower)))
            return lower;
        return Directory.Exists(Path.Combine(paths.BasePath, pascal)) ? pascal : lower;
    }

    /// <summary>
    /// The folder for a generator's logical folder such as <c>App/Http/Controllers</c>: its first segment resolved by
    /// <see cref="Resolve"/>, the rest unchanged. Uses <c>/</c> as the separator.
    /// </summary>
    public static string ResolvePath(ApplicationPaths paths, string logicalPath)
    {
        var slash = logicalPath.IndexOf('/');
        return slash < 0 ? Resolve(paths, logicalPath) : Resolve(paths, logicalPath[..slash]) + logicalPath[slash..];
    }

    /// <summary>
    /// <paramref name="relative"/> under the base path, or null when the result would leave it (a rooted path, <c>..</c>,
    /// or anything else that does not stay below the base path, symbolic links resolved).
    /// </summary>
    public static string? Combine(ApplicationPaths paths, string relative)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (Path.IsPathRooted(relative) || relative.StartsWith('/') || relative.StartsWith('\\'))
            return null;
        var basePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.BasePath));
        var full = Path.GetFullPath(Path.Combine(basePath, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        // A linked folder in the middle (app/Http pointing elsewhere) would write through the link: compare the real paths.
        return LaraNet.Core.Configuration.RealPath.IsInside(basePath, full) ? full : null;
    }
}
