// macOS (Darwin) and this class
// ------------------------------------------------------------------------------------------------------------------
// The containment guarantee is the same on macOS as on Linux, but several calls differ:
//
// - There is no openat2, so there is no RESOLVE_BENEATH or RESOLVE_NO_SYMLINKS. Native.Openat2Usable is false on
//   macOS and every path is resolved by the component walk (OpenDirectoryHandle, then the final openat).
// - There is no statx. Metadata comes from fstat/fstatat with the 64-bit-inode struct stat, whose offsets differ from
//   Linux (mode at 4, ino at 8, uid at 16, mtime at 48/56, size at 96; st_dev is 32-bit at 0). On x64 the
//   64-bit-inode entry points are the $INODE64 symbols (fstat, fstatat, fdopendir, readdir); arm64 has only those.
// - struct dirent differs: d_namlen at 18, d_type at 20, d_name at 21, and the name is not read up to a NUL.
// - Constants differ: O_NOFOLLOW 0x100, O_DIRECTORY 0x100000, O_CLOEXEC 0x1000000, O_CREAT 0x200, O_EXCL 0x800,
//   O_NONBLOCK 0x4, AT_FDCWD -2, AT_SYMLINK_NOFOLLOW 0x20, AT_REMOVEDIR 0x80, ELOOP 62, ENOSYS 78, ENOTSUP 45.
// - openat is variadic. On Apple arm64, variadic arguments go on the stack, so the mode is passed after five
//   register-sized pads (Native.OpenAtCreate); passing it as a fourth register argument would create files with a
//   garbage mode.
// - openat(O_DIRECTORY | O_NOFOLLOW) on an intermediate symbolic link may fail with ENOTDIR rather than ELOOP, so
//   every failed step is classified with fstatat(AT_SYMLINK_NOFOLLOW), and OpenFile re-checks the final name the
//   same way.
// - System directories are links owned by root (/var, /tmp and /etc point into /private). Only OpenTrusted, which
//   storage:link uses on trusted configuration paths, follows a link, and only one owned by uid 0. Nothing beneath
//   an opened root ever follows a link.
// - APFS is case-insensitive and normalization-insensitive by default, so two names that compare equal there are one
//   entry. That cannot escape the root (every lookup is still relative to a held descriptor), but it can alias keys
//   and scopes: see docs/parity/storage.md D14 and D16.
//
// Why the walk is safe there: Split rejects "." and ".." segments, so each step names one child. Each child is opened
// relative to the descriptor of its parent with O_NOFOLLOW, so a link at any component fails instead of being
// followed. A component renamed or swapped after it was opened does not move the descriptor already held, so later
// steps stay beneath the root. The final open is O_NOFOLLOW | O_NONBLOCK, and the kind is checked with fstat on the
// opened descriptor, so a FIFO, device or directory swapped in is refused without blocking. O_NOFOLLOW_ANY (macOS 11
// and later) would give the same guarantee in one call; the walk is kept because it also works on older systems and
// matches the Linux fallback path, which the tests exercise.
// ------------------------------------------------------------------------------------------------------------------

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace LaraNet.Core.IO;

/// <summary>What a directory entry is, read without following it.</summary>
internal enum SecureEntryKind
{
    Missing = 0,
    File,
    Directory,
    Link,
    Other,
}

/// <summary>Metadata read from an open handle or, for <see cref="SecureRoot.Stat"/>, from the entry itself (no follow).</summary>
internal readonly record struct SecureEntry(
    SecureEntryKind Kind,
    long Length,
    long MtimeSeconds,
    long MtimeNanoseconds,
    UnixFileMode Mode,
    ulong Inode,
    uint Uid,
    ulong Device = 0)
{
    public DateTimeOffset LastModified => DateTimeOffset.FromUnixTimeSeconds(MtimeSeconds).AddTicks(MtimeNanoseconds / 100);
}

/// <summary>A name in a directory listing and its kind (links are reported as links, never followed).</summary>
internal readonly record struct SecureDirEntry(string Name, SecureEntryKind Kind);

/// <summary>Thrown when a path reaches a symbolic link (or, on Windows, a reparse point) that the caller may not follow.</summary>
internal sealed class SecureFsLinkException(string message) : IOException(message);

/// <summary>A regular file opened through a <see cref="SecureRoot"/>: the handle and the metadata read from that same handle.</summary>
internal sealed class SecureFile(SafeFileHandle handle, SecureEntry info) : IDisposable
{
    public SafeFileHandle Handle { get; } = handle;

    public SecureEntry Info { get; } = info;

    /// <summary>A stream over the handle; disposing the stream closes the handle.</summary>
    public FileStream OpenStream(int bufferSize = 64 * 1024) => new(Handle, FileAccess.Read, bufferSize, isAsync: false);

    public void Dispose() => Handle.Dispose();
}

/// <summary>
/// A directory opened once and used as the trusted anchor for every operation beneath it. On Linux and macOS each
/// operation walks the relative path one component at a time with <c>openat(O_NOFOLLOW)</c> from that handle (on
/// Linux, <c>openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS)</c> resolves existing paths in one call where the kernel
/// allows it), so no symbolic link anywhere below the root is followed and swapping a path component after a check
/// cannot redirect the operation. Metadata and bytes come from the same descriptor. Writes go to a private temporary
/// sibling created with its final mode and are renamed into place. Everywhere else (Windows, 32-bit processes and
/// Linux architectures the native table does not describe) it checks every existing component for a link or reparse
/// point and fails closed; that fallback is path-based and not race-free.
/// </summary>
internal sealed partial class SecureRoot : IDisposable
{
    private readonly SafeFileHandle? _handle;
    private readonly string _fullPath;

    private SecureRoot(SafeFileHandle? handle, string fullPath)
    {
        _handle = handle;
        _fullPath = fullPath;
    }

    /// <summary>True on platforms that use descriptor-relative operations (Linux and macOS).</summary>
    internal static bool IsNative { get; } = (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Native.Supported;

    /// <summary>Test seam: forces the component-by-component walk on Linux instead of <c>openat2</c>.</summary>
    internal static bool DisableOpenat2 { get; set; }

    /// <summary>The absolute path the root was opened at (for display and <c>Path()</c>; never used for access).</summary>
    public string FullPath => _fullPath;

    /// <summary>
    /// Opens <paramref name="path"/> (following links in the configured path itself, which is trusted configuration),
    /// creating it and its missing parents with <paramref name="createMode"/> when <paramref name="create"/> is set.
    /// </summary>
    public static SecureRoot Open(string path, bool create = false, UnixFileMode? createMode = null)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (create && !Directory.Exists(full))
        {
            if (OperatingSystem.IsWindows() || createMode is null)
                Directory.CreateDirectory(full);
            else
                CreateDirectoriesWithMode(full, createMode.Value);
        }
        if (!IsNative)
        {
            if (!Directory.Exists(full))
                throw new DirectoryNotFoundException($"Directory not found: '{full}'.");
            return new SecureRoot(null, full);
        }
        var fd = Native.Open(full, Native.O_RDONLY | Native.O_DIRECTORY | Native.O_CLOEXEC);
        if (fd < 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), full);
        return new SecureRoot(new SafeFileHandle(fd, ownsHandle: true), full);
    }

    /// <summary>
    /// Opens an absolute directory for <c>storage:link</c>: every ancestor is opened without following links, except
    /// links owned by root (uid 0, for example macOS <c>/var</c>), which only root can change. Any other link fails.
    /// Missing directories are created when <paramref name="create"/> is set.
    /// </summary>
    public static SecureRoot OpenTrusted(string absoluteDirectory, bool create)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(absoluteDirectory));
        if (!IsNative)
        {
            var current = Path.GetPathRoot(full)!;
            foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new SecureFsLinkException($"'{current}' is a link; refusing to follow it.");
                }
                else if (create)
                    Directory.CreateDirectory(current);
                else
                    throw new DirectoryNotFoundException($"Directory not found: '{current}'.");
            }
            return new SecureRoot(null, full);
        }

        var fd = Native.Open("/", Native.O_RDONLY | Native.O_DIRECTORY | Native.O_CLOEXEC);
        if (fd < 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), "/");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            var walked = "";
            foreach (var segment in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                walked += "/" + segment;
                var next = Native.OpenAt(handle, segment, Native.O_RDONLY | Native.O_DIRECTORY | Native.O_NOFOLLOW | Native.O_CLOEXEC);
                if (next < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    var entry = Native.StatAt(handle, segment);
                    if (entry.Kind == SecureEntryKind.Link)
                    {
                        if (entry.Uid != 0)
                            throw new SecureFsLinkException($"'{walked}' is a symbolic link not owned by root; refusing to follow it.");
                        next = Native.OpenAt(handle, segment, Native.O_RDONLY | Native.O_DIRECTORY | Native.O_CLOEXEC);
                    }
                    else if (entry.Kind == SecureEntryKind.Missing && create)
                    {
                        if (Native.mkdirat(Native.Fd(handle), segment, 0x1FF) != 0 && Marshal.GetLastPInvokeError() != Native.EEXIST)
                            throw Native.Error(Marshal.GetLastPInvokeError(), walked);
                        next = Native.OpenAt(handle, segment, Native.O_RDONLY | Native.O_DIRECTORY | Native.O_NOFOLLOW | Native.O_CLOEXEC);
                    }
                    else
                    {
                        throw Native.Error(errno, walked);
                    }
                    if (next < 0)
                        throw Native.Error(Marshal.GetLastPInvokeError(), walked);
                }
                handle.Dispose();
                handle = new SafeFileHandle(next, ownsHandle: true);
            }
            return new SecureRoot(handle, full);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose() => _handle?.Dispose();

    /// <summary>
    /// Keeps the root descriptor open for one operation: disposing the root while an operation runs (a purged disk)
    /// closes it only when the operation ends, so a descriptor number is never reused underneath it.
    /// </summary>
    private Lease Use()
    {
        if (_handle is null)
            return default;
        var added = false;
        _handle.DangerousAddRef(ref added);
        return new Lease(added ? _handle : null);
    }

    private readonly struct Lease(SafeFileHandle? handle) : IDisposable
    {
        public void Dispose() => handle?.DangerousRelease();
    }

    // ------------------------------------------------------------------------------------------------ paths

    /// <summary>Splits a relative, already-normalized path. Empty means the root itself.</summary>
    private static string[] Split(string relative)
    {
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Contains('\0') || (OperatingSystem.IsWindows() && (segment.Contains('\\') || segment.Contains(':'))))
                throw new SecureFsLinkException($"Path segment '{segment}' is not allowed.");
        }
        return segments;
    }

    private string Display(string relative) => relative.Length == 0 ? _fullPath : _fullPath + "/" + relative.Trim('/');

    // ------------------------------------------------------------------------------------------------ reads

    /// <summary>Metadata of the entry at <paramref name="relative"/> without following it; Missing when absent.</summary>
    public SecureEntry Stat(string relative)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (!IsNative)
            return ManagedStat(segments);
        if (segments.Length == 0)
            return Native.FStat(_handle!);
        using var parent = OpenDirectoryHandle(segments, segments.Length - 1, create: false, mode: 0, missingIsNull: true);
        return parent is null ? default : Native.StatAt(parent, segments[^1]);
    }

    /// <summary>Opens a regular file for reading. Throws FileNotFoundException when it is missing or not a regular file.</summary>
    public SecureFile OpenFile(string relative)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (segments.Length == 0)
            throw new FileNotFoundException("The root is not a file.", _fullPath);
        if (!IsNative)
            return ManagedOpenFile(segments);

        int fd;
        if (Native.Openat2Usable && !DisableOpenat2)
        {
            fd = Native.OpenBeneath(_handle!, string.Join('/', segments), Native.O_RDONLY | Native.O_NOFOLLOW | Native.O_NONBLOCK | Native.O_CLOEXEC, out var errno);
            if (fd < 0 && errno != Native.ENOSYS_FALLBACK)
                throw Native.ResolveError(errno, Display(relative), file: true);
        }
        else
        {
            fd = -1;
        }
        if (fd < 0)
        {
            using var parent = OpenDirectoryHandle(segments, segments.Length - 1, create: false, mode: 0, missingIsNull: true)
                ?? throw new FileNotFoundException($"File not found: '{Display(relative)}'.", Display(relative));
            fd = Native.OpenAt(parent, segments[^1], Native.O_RDONLY | Native.O_NOFOLLOW | Native.O_NONBLOCK | Native.O_CLOEXEC);
            if (fd < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == Native.ELOOP || (OperatingSystem.IsMacOS() && Native.StatAt(parent, segments[^1]).Kind == SecureEntryKind.Link))
                    throw new SecureFsLinkException($"'{Display(relative)}' is a symbolic link; links inside a disk are never followed.");
                throw Native.ResolveError(errno, Display(relative), file: true);
            }
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        SecureEntry info;
        try
        {
            info = Native.FStat(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        if (info.Kind != SecureEntryKind.File)
        {
            handle.Dispose();
            throw new FileNotFoundException($"'{Display(relative)}' is not a regular file.", Display(relative));
        }
        return new SecureFile(handle, info);
    }

    /// <summary>Opens a subdirectory as its own root (a scoped disk's anchor).</summary>
    public SecureRoot OpenDirectory(string relative, bool create, UnixFileMode mode)
    {
        using var lease = Use();
        var segments = Split(relative);
        var full = Display(string.Join('/', segments));
        if (!IsNative)
        {
            var path = ManagedResolve(segments, segments.Length);
            if (!Directory.Exists(path))
            {
                if (!create)
                    throw new DirectoryNotFoundException($"Directory not found: '{full}'.");
                ManagedCreateDirectories(segments, segments.Length);
            }
            return new SecureRoot(null, path);
        }
        var handle = OpenDirectoryHandle(segments, segments.Length, create, mode, missingIsNull: false)!;
        return new SecureRoot(handle, full);
    }

    /// <summary>
    /// The device and inode of the root directory itself: two roots with the same identity are the same directory,
    /// whatever path reached them. Null on the managed fallback, which has no descriptor.
    /// </summary>
    public (ulong Device, ulong Inode)? Identity()
    {
        if (!IsNative)
            return null;
        using var lease = Use();
        var entry = Native.FStat(_handle!);
        return (entry.Device, entry.Inode);
    }

    /// <summary>
    /// Opens a configured mount: every component but the last is walked without following links; the last may be a
    /// link (the mount itself, for example <c>public/storage</c>) and is followed. Callers compare the result's
    /// <see cref="Identity"/> with the directory the mount is configured to reach.
    /// </summary>
    public SecureRoot? OpenMount(string relative)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (segments.Length == 0)
            return null;
        var full = Display(string.Join('/', segments));
        if (!IsNative)
        {
            var parent = ManagedResolve(segments, segments.Length - 1);
            var target = Path.Combine(parent, segments[^1]);
            return Directory.Exists(target) ? new SecureRoot(null, Path.GetFullPath(target)) : null;
        }
        using var parentHandle = OpenDirectoryHandle(segments, segments.Length - 1, create: false, mode: 0, missingIsNull: true);
        if (parentHandle is null)
            return null;
        var fd = Native.OpenAt(parentHandle, segments[^1], Native.O_RDONLY | Native.O_DIRECTORY | Native.O_CLOEXEC);
        return fd < 0 ? null : new SecureRoot(new SafeFileHandle(fd, ownsHandle: true), full);
    }

    /// <summary>Lists a directory. Throws DirectoryNotFoundException when it is missing.</summary>
    public List<SecureDirEntry> List(string relative)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (!IsNative)
            return ManagedList(segments);
        using var dir = OpenDirectoryHandle(segments, segments.Length, create: false, mode: 0, missingIsNull: false)!;
        return Native.ReadDirectory(dir);
    }

    // ------------------------------------------------------------------------------------------------ writes

    /// <summary>
    /// Writes a file atomically: creates a private temporary sibling with <paramref name="fileMode"/>, lets
    /// <paramref name="write"/> fill it, then renames it over the target. Missing parents are created with
    /// <paramref name="directoryMode"/>. On any failure, cancellation included, the temporary file is removed and the
    /// old target is left untouched. A target that is a link or a directory is refused. With
    /// <paramref name="keepExistingMode"/>, a file that already exists keeps its permission bits (Laravel's rewrite of
    /// an existing file, which keeps its mode unless a visibility is given).
    /// </summary>
    public async Task WriteAtomicAsync(
        string relative,
        Func<Stream, CancellationToken, Task> write,
        UnixFileMode fileMode,
        UnixFileMode directoryMode,
        CancellationToken ct,
        bool keepExistingMode = false)
    {
        using var lease = Use();
        ct.ThrowIfCancellationRequested();
        var segments = Split(relative);
        if (segments.Length == 0)
            throw new IOException("Cannot write to the root directory.");
        if (!IsNative)
        {
            await ManagedWriteAtomicAsync(segments, write, ct).ConfigureAwait(false);
            return;
        }

        using var parent = OpenDirectoryHandle(segments, segments.Length - 1, create: true, mode: directoryMode, missingIsNull: false)!;
        var existing = RefuseLinkOrDirectory(parent, segments[^1], relative);
        if (keepExistingMode && existing.Kind == SecureEntryKind.File)
            fileMode = existing.Mode & (UnixFileMode)0x1FF;
        var temp = TempName();
        var fd = Native.OpenAtCreate(parent, temp, Native.O_WRONLY | Native.O_CREAT | Native.O_EXCL | Native.O_NOFOLLOW | Native.O_CLOEXEC, (uint)fileMode);
        if (fd < 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), Display(relative));
        var renamed = false;
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            // The umask may have narrowed the creation mode; set it exactly (never wider than requested).
            if (Native.fchmod(Native.Fd(handle), (uint)fileMode) != 0)
                throw Native.Error(Marshal.GetLastPInvokeError(), Display(relative));
            await using (var stream = new FileStream(handle, FileAccess.Write, 64 * 1024, isAsync: false))
            {
                await write(stream, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            RefuseLinkOrDirectory(parent, segments[^1], relative);
            if (Native.renameat(Native.Fd(parent), temp, Native.Fd(parent), segments[^1]) != 0)
                throw Native.Error(Marshal.GetLastPInvokeError(), Display(relative));
            renamed = true;
        }
        finally
        {
            handle.Dispose();
            if (!renamed)
                _ = Native.unlinkat(Native.Fd(parent), temp, 0);
        }
    }

    /// <summary>Deletes a file (or a link itself). Returns false when it does not exist; throws for a directory.</summary>
    public bool DeleteFile(string relative)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (segments.Length == 0)
            throw new IOException("Cannot delete the root as a file.");
        if (!IsNative)
            return ManagedDeleteFile(segments);
        using var parent = OpenDirectoryHandle(segments, segments.Length - 1, create: false, mode: 0, missingIsNull: true);
        if (parent is null)
            return false;
        var entry = Native.StatAt(parent, segments[^1]);
        if (entry.Kind == SecureEntryKind.Missing)
            return false;
        if (entry.Kind == SecureEntryKind.Directory)
            throw new IOException($"'{Display(relative)}' is a directory.");
        if (entry.Kind == SecureEntryKind.Link)
            throw new SecureFsLinkException($"'{Display(relative)}' is a symbolic link; links inside a root are never followed or removed through a file operation.");
        if (Native.unlinkat(Native.Fd(parent), segments[^1], 0) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == Native.ENOENT)
                return false;
            throw Native.Error(errno, Display(relative));
        }
        return true;
    }

    /// <summary>
    /// Deletes a directory and everything in it without following links (a link is removed, never its target). The
    /// root itself is only emptied. Returns false when the directory does not exist.
    /// </summary>
    public bool DeleteDirectory(string relative)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (!IsNative)
            return ManagedDeleteDirectory(segments);
        var dir = OpenDirectoryHandle(segments, segments.Length, create: false, mode: 0, missingIsNull: true);
        if (dir is null)
            return false;
        using (dir)
            EmptyDirectory(dir, Display(relative));
        if (segments.Length == 0)
            return true;
        using var parent = OpenDirectoryHandle(segments, segments.Length - 1, create: false, mode: 0, missingIsNull: false)!;
        if (Native.unlinkat(Native.Fd(parent), segments[^1], Native.AT_REMOVEDIR) != 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), Display(relative));
        return true;
    }

    private static void EmptyDirectory(SafeFileHandle dir, string display)
    {
        foreach (var entry in Native.ReadDirectory(dir))
        {
            if (entry.Kind == SecureEntryKind.Directory)
            {
                var fd = Native.OpenAt(dir, entry.Name, Native.O_RDONLY | Native.O_DIRECTORY | Native.O_NOFOLLOW | Native.O_CLOEXEC);
                if (fd < 0)
                    throw Native.Error(Marshal.GetLastPInvokeError(), display + "/" + entry.Name);
                using (var child = new SafeFileHandle(fd, ownsHandle: true))
                    EmptyDirectory(child, display + "/" + entry.Name);
                if (Native.unlinkat(Native.Fd(dir), entry.Name, Native.AT_REMOVEDIR) != 0)
                    throw Native.Error(Marshal.GetLastPInvokeError(), display + "/" + entry.Name);
            }
            else if (Native.unlinkat(Native.Fd(dir), entry.Name, 0) != 0)
            {
                throw Native.Error(Marshal.GetLastPInvokeError(), display + "/" + entry.Name);
            }
        }
    }

    /// <summary>Creates a directory and its missing parents; new directories get exactly <paramref name="mode"/>.</summary>
    public void CreateDirectory(string relative, UnixFileMode mode)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (!IsNative)
        {
            ManagedCreateDirectories(segments, segments.Length);
            return;
        }
        OpenDirectoryHandle(segments, segments.Length, create: true, mode, missingIsNull: false)!.Dispose();
    }

    /// <summary>Renames a file within the root, replacing the target. Missing target parents get <paramref name="directoryMode"/>.</summary>
    public void Rename(string from, string to, UnixFileMode directoryMode)
    {
        using var lease = Use();
        var source = Split(from);
        var target = Split(to);
        if (source.Length == 0 || target.Length == 0)
            throw new IOException("Cannot rename the root directory.");
        if (!IsNative)
        {
            ManagedRename(source, target);
            return;
        }
        using var sourceParent = OpenDirectoryHandle(source, source.Length - 1, create: false, mode: 0, missingIsNull: true)
            ?? throw new FileNotFoundException($"File not found: '{Display(from)}'.", Display(from));
        var entry = Native.StatAt(sourceParent, source[^1]);
        if (entry.Kind == SecureEntryKind.Link)
            throw new SecureFsLinkException($"'{Display(from)}' is a symbolic link; links inside a disk are never followed.");
        if (entry.Kind != SecureEntryKind.File)
            throw new FileNotFoundException($"File not found: '{Display(from)}'.", Display(from));
        using var targetParent = OpenDirectoryHandle(target, target.Length - 1, create: true, mode: directoryMode, missingIsNull: false)!;
        RefuseLinkOrDirectory(targetParent, target[^1], to);
        if (Native.renameat(Native.Fd(sourceParent), source[^1], Native.Fd(targetParent), target[^1]) != 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), Display(to));
    }

    /// <summary>Sets the permission bits of a file or directory without following a link.</summary>
    public void SetMode(string relative, UnixFileMode mode)
    {
        using var lease = Use();
        var segments = Split(relative);
        if (!IsNative)
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(ManagedResolve(segments, segments.Length), mode);
            return;
        }
        if (segments.Length == 0)
        {
            if (Native.fchmod(Native.Fd(_handle!), (uint)mode) != 0)
                throw Native.Error(Marshal.GetLastPInvokeError(), _fullPath);
            return;
        }
        using var parent = OpenDirectoryHandle(segments, segments.Length - 1, create: false, mode: 0, missingIsNull: true)
            ?? throw new FileNotFoundException($"Path not found: '{Display(relative)}'.", Display(relative));
        var entry = Native.StatAt(parent, segments[^1]);
        if (entry.Kind == SecureEntryKind.Missing)
            throw new FileNotFoundException($"Path not found: '{Display(relative)}'.", Display(relative));
        if (entry.Kind == SecureEntryKind.Link)
            throw new SecureFsLinkException($"'{Display(relative)}' is a symbolic link; links inside a disk are never followed.");
        if (Native.fchmodat(Native.Fd(parent), segments[^1], (uint)mode, Native.AT_SYMLINK_NOFOLLOW) == 0)
            return;
        var errno = Marshal.GetLastPInvokeError();
        if (errno != Native.ENOTSUP && errno != Native.EOPNOTSUPP && errno != Native.ENOSYS)
            throw Native.Error(errno, Display(relative));
        // Older C libraries cannot change a mode without following: open the entry without following, then fchmod.
        var fd = Native.OpenAt(parent, segments[^1], Native.O_RDONLY | Native.O_NOFOLLOW | Native.O_NONBLOCK | Native.O_CLOEXEC);
        if (fd < 0)
            throw Native.ResolveError(Marshal.GetLastPInvokeError(), Display(relative), file: true);
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (Native.fchmod(Native.Fd(handle), (uint)mode) != 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), Display(relative));
    }

    /// <summary>Creates a symbolic link named <paramref name="name"/> in this directory pointing at <paramref name="target"/>.</summary>
    public void CreateSymbolicLink(string name, string target)
    {
        using var lease = Use();
        Split(name);
        if (!IsNative)
        {
            Directory.CreateSymbolicLink(Path.Combine(_fullPath, name), target);
            return;
        }
        if (Native.symlinkat(target, Native.Fd(_handle!), name) != 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), Display(name));
    }

    /// <summary>Removes a non-directory entry (typically a link) named <paramref name="name"/> in this directory, without following it.</summary>
    public void Unlink(string name)
    {
        using var lease = Use();
        Split(name);
        if (!IsNative)
        {
            var path = Path.Combine(_fullPath, name);
            if (Directory.Exists(path))
                Directory.Delete(path);
            else
                File.Delete(path);
            return;
        }
        if (Native.unlinkat(Native.Fd(_handle!), name, 0) != 0)
            throw Native.Error(Marshal.GetLastPInvokeError(), Display(name));
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private static string TempName() => ".laranet-tmp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    /// <summary>True for the temporary names this class writes (listings skip them).</summary>
    internal static bool IsTemporaryName(string name) => name.StartsWith(".laranet-tmp-", StringComparison.Ordinal);

    private SecureEntry RefuseLinkOrDirectory(SafeFileHandle parent, string name, string relative)
    {
        var existing = Native.StatAt(parent, name);
        if (existing.Kind == SecureEntryKind.Link)
            throw new SecureFsLinkException($"'{Display(relative)}' is a symbolic link; links inside a disk are never followed.");
        if (existing.Kind == SecureEntryKind.Directory)
            throw new IOException($"'{Display(relative)}' is a directory.");
        return existing;
    }

    /// <summary>
    /// Opens the directory made of the first <paramref name="count"/> segments, relative to the root handle. Missing
    /// components are created with <paramref name="mode"/> when <paramref name="create"/> is set; otherwise a missing
    /// directory returns null (<paramref name="missingIsNull"/>) or throws DirectoryNotFoundException. A link anywhere
    /// throws <see cref="SecureFsLinkException"/>.
    /// </summary>
    private SafeFileHandle? OpenDirectoryHandle(string[] segments, int count, bool create, UnixFileMode mode, bool missingIsNull)
    {
        var flags = Native.O_RDONLY | Native.O_DIRECTORY | Native.O_NOFOLLOW | Native.O_CLOEXEC;
        var display = Display(string.Join('/', segments.Take(count)));
        if (count == 0)
        {
            var dup = Native.OpenAt(_handle!, ".", Native.O_RDONLY | Native.O_DIRECTORY | Native.O_CLOEXEC);
            if (dup < 0)
                throw Native.Error(Marshal.GetLastPInvokeError(), _fullPath);
            return new SafeFileHandle(dup, ownsHandle: true);
        }

        if (!create && Native.Openat2Usable && !DisableOpenat2)
        {
            var fd = Native.OpenBeneath(_handle!, string.Join('/', segments, 0, count), flags, out var errno);
            if (fd >= 0)
                return new SafeFileHandle(fd, ownsHandle: true);
            if (errno != Native.ENOSYS_FALLBACK)
            {
                if (missingIsNull && errno is Native.ENOENT or Native.ENOTDIR)
                    return null;
                throw Native.ResolveError(errno, display, file: false);
            }
        }

        SafeFileHandle? current = null;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var anchor = current ?? _handle!;
                var fd = Native.OpenAt(anchor, segments[i], flags);
                if (fd < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    var entry = Native.StatAt(anchor, segments[i]);
                    if (entry.Kind == SecureEntryKind.Link || errno == Native.ELOOP)
                        throw new SecureFsLinkException($"'{Display(string.Join('/', segments.Take(i + 1)))}' is a symbolic link; links inside a disk are never followed.");
                    if (entry.Kind == SecureEntryKind.Missing && create)
                    {
                        if (Native.mkdirat(Native.Fd(anchor), segments[i], (uint)mode) != 0 && Marshal.GetLastPInvokeError() != Native.EEXIST)
                            throw Native.Error(Marshal.GetLastPInvokeError(), Display(string.Join('/', segments.Take(i + 1))));
                        fd = Native.OpenAt(anchor, segments[i], flags);
                        if (fd < 0)
                            throw Native.ResolveError(Marshal.GetLastPInvokeError(), display, file: false);
                        // mkdirat applies the umask; set the configured mode exactly.
                        if (Native.fchmod(fd, (uint)mode) != 0)
                        {
                            var chmodErrno = Marshal.GetLastPInvokeError();
                            _ = Native.close(fd);
                            throw Native.Error(chmodErrno, Display(string.Join('/', segments.Take(i + 1))));
                        }
                    }
                    else if (entry.Kind is SecureEntryKind.Missing or SecureEntryKind.File or SecureEntryKind.Other)
                    {
                        if (missingIsNull)
                        {
                            current?.Dispose();
                            return null;
                        }
                        throw new DirectoryNotFoundException($"Directory not found: '{display}'.");
                    }
                    else
                    {
                        throw Native.Error(errno, display);
                    }
                }
                current?.Dispose();
                current = new SafeFileHandle(fd, ownsHandle: true);
            }
            return current;
        }
        catch
        {
            current?.Dispose();
            throw;
        }
    }

    private static void CreateDirectoriesWithMode(string full, UnixFileMode mode)
    {
        var missing = new Stack<string>();
        for (var current = full; !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
            missing.Push(current);
        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(dir, mode);
        }
    }

    // ------------------------------------------------------------------------------------------------ managed fallback

    private string ManagedResolve(string[] segments, int count)
    {
        var current = _fullPath;
        for (var i = 0; i < count; i++)
        {
            current = Path.Combine(current, segments[i]);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new SecureFsLinkException($"'{current}' is a link or reparse point; links inside a disk are never followed.");
        }
        return current;
    }

    private SecureEntry ManagedStat(string[] segments)
    {
        var path = ManagedResolve(segments, Math.Max(0, segments.Length - 1));
        if (segments.Length > 0)
            path = Path.Combine(path, segments[^1]);
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists)
            return default;
        var kind = (info.Attributes & FileAttributes.ReparsePoint) != 0 ? SecureEntryKind.Link
            : info is DirectoryInfo ? SecureEntryKind.Directory : SecureEntryKind.File;
        var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        var mode = OperatingSystem.IsWindows() ? (UnixFileMode)0 : info.UnixFileMode;
        return new SecureEntry(kind, info is FileInfo f ? f.Length : 0, modified.ToUnixTimeSeconds(),
            (modified.UtcTicks % TimeSpan.TicksPerSecond) * 100, mode, 0, 0);
    }

    private SecureFile ManagedOpenFile(string[] segments)
    {
        var path = ManagedResolve(segments, segments.Length);
        if (!File.Exists(path))
            throw new FileNotFoundException($"File not found: '{path}'.", path);
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = RandomAccess.GetLength(handle);
        var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(handle), TimeSpan.Zero);
        return new SecureFile(handle, new SecureEntry(SecureEntryKind.File, length, modified.ToUnixTimeSeconds(),
            (modified.UtcTicks % TimeSpan.TicksPerSecond) * 100, 0, 0, 0));
    }

    private List<SecureDirEntry> ManagedList(string[] segments)
    {
        var path = ManagedResolve(segments, segments.Length);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Directory not found: '{path}'.");
        var result = new List<SecureDirEntry>();
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            var kind = (info.Attributes & FileAttributes.ReparsePoint) != 0 ? SecureEntryKind.Link
                : info is DirectoryInfo ? SecureEntryKind.Directory : SecureEntryKind.File;
            result.Add(new SecureDirEntry(info.Name, kind));
        }
        return result;
    }

    private void ManagedCreateDirectories(string[] segments, int count)
    {
        var current = _fullPath;
        for (var i = 0; i < count; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (Directory.Exists(current) || File.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new SecureFsLinkException($"'{current}' is a link or reparse point; links inside a disk are never followed.");
            }
            else
            {
                Directory.CreateDirectory(current);
            }
        }
    }

    private async Task ManagedWriteAtomicAsync(string[] segments, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
    {
        ManagedCreateDirectories(segments, segments.Length - 1);
        var parent = ManagedResolve(segments, segments.Length - 1);
        var target = ManagedResolve(segments, segments.Length);
        if (Directory.Exists(target))
            throw new IOException($"'{target}' is a directory.");
        var temp = Path.Combine(parent, TempName());
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                await write(stream, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private bool ManagedDeleteFile(string[] segments)
    {
        var parent = ManagedResolve(segments, segments.Length - 1);
        var path = Path.Combine(parent, segments[^1]);
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new SecureFsLinkException($"'{path}' is a link; links inside a root are never followed or removed through a file operation.");
        if (Directory.Exists(path))
            throw new IOException($"'{path}' is a directory.");
        File.Delete(path);
        return true;
    }

    private bool ManagedDeleteDirectory(string[] segments)
    {
        var path = ManagedResolve(segments, segments.Length);
        if (!Directory.Exists(path))
            return false;
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if (info is DirectoryInfo dir && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                dir.Delete(recursive: true);
            else
                info.Delete();
        }
        if (segments.Length > 0)
            Directory.Delete(path);
        return true;
    }

    private void ManagedRename(string[] source, string[] target)
    {
        var from = ManagedResolve(source, source.Length);
        if (!File.Exists(from))
            throw new FileNotFoundException($"File not found: '{from}'.", from);
        ManagedCreateDirectories(target, target.Length - 1);
        var to = ManagedResolve(target, target.Length);
        File.Move(from, to, overwrite: true);
    }
}
