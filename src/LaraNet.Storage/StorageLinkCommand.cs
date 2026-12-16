using LaraNet.Core.IO;

namespace LaraNet.Storage;

/// <summary>
/// Outcome of a single symlink operation from <see cref="StorageLinkCommand"/>. <paramref name="TargetMismatch"/> is
/// set when the existing entry was kept although it does not reach the configured target (compared by device and
/// inode, so alias paths such as macOS <c>/var</c> and <c>/private/var</c> agree): a link that points elsewhere or
/// dangles, or a directory or file standing where the link should be (<paramref name="NotALink"/>). Static files refuse
/// to serve through such an entry until <c>storage:link --force</c> repoints the link (a directory or file must be
/// removed by hand) and the application restarts.
/// </summary>
public sealed record StorageLinkResult(string Link, string Target, bool Created, bool Replaced, string? Message, bool TargetMismatch = false, bool NotALink = false);

/// <summary>
/// Implements Laravel's <c>php artisan storage:link</c> and <c>storage:unlink</c>.
/// </summary>
public static class StorageLinkCommand
{
    /// <summary>
    /// Creates each configured link. The link's parent directory is opened from <c>/</c> without following links
    /// (links owned by root, such as macOS <c>/var</c>, excepted), and the link is created and replaced relative to
    /// that handle, so a symlinked ancestor can never redirect where the link lands.
    /// </summary>
    public static IReadOnlyList<StorageLinkResult> Run(
        StorageOptions options,
        bool relative = false,
        bool force = false,
        TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var results = new List<StorageLinkResult>();

        foreach (var (link, target) in options.Links)
        {
            var fullLink = Path.TrimEndingDirectorySeparator(Path.GetFullPath(link));
            var fullTarget = Path.GetFullPath(target);
            var linkParent = Path.GetDirectoryName(fullLink)
                ?? throw new InvalidOperationException($"The [{link}] link has no parent directory.");
            var linkName = Path.GetFileName(fullLink);

            using var parent = SecureRoot.OpenTrusted(linkParent, create: true);
            Directory.CreateDirectory(fullTarget);

            var entry = parent.Stat(linkName);
            var replaced = false;
            if (entry.Kind != SecureEntryKind.Missing)
            {
                if (entry.Kind != SecureEntryKind.Link)
                {
                    var msg = $"The [{link}] path exists and is not a symbolic link; static files are not served through it. Remove it, then run storage:link.";
                    output?.WriteLine(msg);
                    results.Add(new StorageLinkResult(fullLink, fullTarget, Created: false, Replaced: false, msg, TargetMismatch: true, NotALink: true));
                    continue;
                }
                if (!force)
                {
                    var mismatch = !SameDirectory(fullLink, fullTarget);
                    var msg = mismatch
                        ? $"The [{link}] link already exists but does not reach [{fullTarget}] (it points to [{new FileInfo(fullLink).LinkTarget}]); static files are not served through it. Run storage:link --force to repoint it."
                        : $"The [{link}] link already exists.";
                    output?.WriteLine(msg);
                    results.Add(new StorageLinkResult(fullLink, fullTarget, Created: false, Replaced: false, msg, mismatch));
                    continue;
                }
                parent.Unlink(linkName);
                replaced = true;
            }

            var linkTarget = relative ? Path.GetRelativePath(linkParent, fullTarget) : fullTarget;
            parent.CreateSymbolicLink(linkName, linkTarget);
            var okMsg = $"The [{link}] link has been connected to [{linkTarget}].";
            output?.WriteLine(okMsg);
            results.Add(new StorageLinkResult(fullLink, linkTarget, Created: true, Replaced: replaced, okMsg));
        }

        return results;
    }

    /// <summary>
    /// True when the existing link reaches the target directory: the same device and inode on both sides. On the
    /// path-based fallback, which has no descriptors, the fully resolved paths are compared instead. A dangling link
    /// reaches nothing.
    /// </summary>
    private static bool SameDirectory(string link, string target)
    {
        try
        {
            using var reached = SecureRoot.Open(link);
            using var configured = SecureRoot.Open(target);
            if (reached.Identity() is { } a && configured.Identity() is { } b)
                return a == b;
            return string.Equals(FinalPath(link), FinalPath(target), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FinalPath(string path)
    {
        var current = Path.GetFullPath(path);
        var resolved = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
    }

    /// <summary>Removes each configured link that is a symbolic link, through a trusted handle on its parent.</summary>
    public static IReadOnlyList<StorageLinkResult> Unlink(StorageOptions options, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var results = new List<StorageLinkResult>();

        foreach (var (link, target) in options.Links)
        {
            var fullLink = Path.TrimEndingDirectorySeparator(Path.GetFullPath(link));
            var linkParent = Path.GetDirectoryName(fullLink);
            var linkName = Path.GetFileName(fullLink);
            SecureRoot? parent = null;
            try
            {
                if (linkParent is not null && Directory.Exists(linkParent))
                    parent = SecureRoot.OpenTrusted(linkParent, create: false);
                if (parent is null || parent.Stat(linkName).Kind != SecureEntryKind.Link)
                {
                    var msg = $"The [{link}] link does not exist.";
                    output?.WriteLine(msg);
                    results.Add(new StorageLinkResult(fullLink, target, Created: false, Replaced: false, msg));
                    continue;
                }
                parent.Unlink(linkName);
            }
            finally
            {
                parent?.Dispose();
            }

            var okMsg = $"The [{link}] link has been deleted.";
            output?.WriteLine(okMsg);
            results.Add(new StorageLinkResult(fullLink, target, Created: false, Replaced: true, okMsg));
        }

        return results;
    }

    /// <summary>Handles <c>storage:link [--relative] [--force]</c> and <c>storage:unlink</c> CLI invocations.</summary>
    public static bool TryRunCli(string[] args, StorageOptions options, TextWriter? output = null)
    {
        if (args.Length == 0)
            return false;

        if (args[0] is "storage:link" or "--storage-link")
        {
            var relative = args.Contains("--relative", StringComparer.Ordinal);
            var force = args.Contains("--force", StringComparer.Ordinal);
            Run(options, relative, force, output ?? Console.Out);
            return true;
        }

        if (args[0] is "storage:unlink" or "--storage-unlink")
        {
            Unlink(options, output ?? Console.Out);
            return true;
        }

        return false;
    }
}
