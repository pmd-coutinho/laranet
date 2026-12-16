using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LaraNet.Core.IO;

internal sealed partial class SecureRoot
{
    /// <summary>
    /// libc entry points for Linux (glibc and musl) and macOS through source-generated <c>LibraryImport</c> (Native AOT
    /// safe). Constants differ between the two systems and, on Linux, between architectures; they are chosen once.
    /// </summary>
    internal static unsafe partial class Native
    {
        private const string Lib = "libc";

        private static readonly bool Linux = OperatingSystem.IsLinux();
        private static readonly bool Mac = OperatingSystem.IsMacOS();
        private static readonly Architecture Arch = RuntimeInformation.ProcessArchitecture;

        // Linux uses the asm-generic values except on arm64 and PowerPC, which swap O_DIRECTORY and O_NOFOLLOW.
        private static readonly bool LinuxArmFlags = Linux && Arch is Architecture.Arm64 or Architecture.Ppc64le;

        /// <summary>
        /// True only for 64-bit processes on the architectures this table describes. The bindings assume LP64: C
        /// <c>long</c> is 64 bits (the <c>syscall</c> arguments and result), <c>struct dirent</c> has 64-bit
        /// <c>d_ino</c> and <c>d_off</c> (name at offset 19), and no <c>O_LARGEFILE</c> is needed. 32-bit processes
        /// (linux-arm, linux-x86) and unknown architectures use the path-based managed fallback, which is not
        /// race-free (see the class comment and docs/parity/storage.md D1).
        /// </summary>
        internal static readonly bool Supported = Environment.Is64BitProcess && (Mac
            ? Arch is Architecture.X64 or Architecture.Arm64
            : Linux && Arch is Architecture.X64 or Architecture.Arm64 or Architecture.RiscV64 or Architecture.LoongArch64
                or Architecture.Ppc64le or Architecture.S390x);

        internal const int O_RDONLY = 0;
        internal const int O_WRONLY = 1;
        internal static readonly int O_CREAT = Mac ? 0x200 : 0x40;
        internal static readonly int O_EXCL = Mac ? 0x800 : 0x80;
        internal static readonly int O_NONBLOCK = Mac ? 0x4 : 0x800;
        internal static readonly int O_DIRECTORY = Mac ? 0x100000 : LinuxArmFlags ? 0x4000 : 0x10000;
        internal static readonly int O_NOFOLLOW = Mac ? 0x100 : LinuxArmFlags ? 0x8000 : 0x20000;
        internal static readonly int O_CLOEXEC = Mac ? 0x1000000 : 0x80000;

        internal static readonly int AT_FDCWD = Mac ? -2 : -100;
        internal static readonly int AT_SYMLINK_NOFOLLOW = Mac ? 0x20 : 0x100;
        internal static readonly int AT_REMOVEDIR = Mac ? 0x80 : 0x200;
        private const int AT_EMPTY_PATH = 0x1000;

        internal const int ENOENT = 2;
        internal const int EINTR = 4;
        internal const int EACCES = 13;
        internal const int EEXIST = 17;
        internal const int ENOTDIR = 20;
        internal const int EISDIR = 21;
        internal const int EINVAL = 22;
        internal const int EPERM = 1;
        internal static readonly int ELOOP = Mac ? 62 : 40;
        internal static readonly int ENOSYS = Mac ? 78 : 38;
        internal static readonly int ENOTSUP = Mac ? 45 : 95;
        internal static readonly int EOPNOTSUPP = Mac ? 102 : 95;
        internal const int E2BIG = 7;
        internal const int EXDEV = 18;
        private const int EAGAIN = 11;
        internal static readonly int ENAMETOOLONG = Mac ? 63 : 36;

        /// <summary>Returned by <see cref="OpenBeneath"/> when openat2 is unavailable and the caller must walk.</summary>
        internal const int ENOSYS_FALLBACK = -1;

        private const int S_IFMT = 0xF000;
        private const int S_IFDIR = 0x4000;
        private const int S_IFREG = 0x8000;
        private const int S_IFLNK = 0xA000;

        private const byte DT_UNKNOWN = 0;
        private const byte DT_DIR = 4;
        private const byte DT_REG = 8;
        private const byte DT_LNK = 10;

        private const ulong RESOLVE_NO_SYMLINKS = 0x04;
        private const ulong RESOLVE_BENEATH = 0x08;
        private const long SYS_openat2 = 437;
        private static readonly long SYS_statx = Arch switch
        {
            Architecture.X64 => 332,
            Architecture.Ppc64le => 383,
            Architecture.S390x => 379,
            _ => 291, // asm-generic: arm64, riscv64, loongarch64
        };

        private static int s_openat2State; // 0 unknown, 1 usable, -1 unavailable

        /// <summary>True until openat2 has been found missing or blocked (seccomp, old kernel).</summary>
        internal static bool Openat2Usable => Linux && Volatile.Read(ref s_openat2State) >= 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct OpenHow
        {
            public ulong Flags;
            public ulong Mode;
            public ulong Resolve;
        }

        // ------------------------------------------------------------------------------------------ imports

        [LibraryImport(Lib, EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int open_(string path, int flags);

        [LibraryImport(Lib, EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int openat_(int dirfd, string path, int flags);

        [LibraryImport(Lib, EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int openat_mode(int dirfd, string path, int flags, uint mode);

        // Apple arm64 passes variadic arguments on the stack: five register-sized pads fill x3–x7 so the mode lands in
        // the first stack slot, where openat's va_arg reads it.
        [LibraryImport(Lib, EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int openat_mode_apple_arm64(int dirfd, string path, int flags, nint pad3, nint pad4, nint pad5, nint pad6, nint pad7, nint mode);

        [LibraryImport(Lib, EntryPoint = "syscall", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial long syscall_openat2(long number, int dirfd, string path, OpenHow* how, nuint size);

        [LibraryImport(Lib, EntryPoint = "syscall", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial long syscall_statx(long number, int dirfd, string path, int flags, uint mask, byte* buffer);

        [LibraryImport(Lib, EntryPoint = "fstat", SetLastError = true)]
        private static partial int fstat_mac_arm64(int fd, byte* buffer);

        [LibraryImport(Lib, EntryPoint = "fstat$INODE64", SetLastError = true)]
        private static partial int fstat_mac_x64(int fd, byte* buffer);

        [LibraryImport(Lib, EntryPoint = "fstatat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fstatat_mac_arm64(int dirfd, string path, byte* buffer, int flags);

        [LibraryImport(Lib, EntryPoint = "fstatat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fstatat_mac_x64(int dirfd, string path, byte* buffer, int flags);

        [LibraryImport(Lib, EntryPoint = "fdopendir", SetLastError = true)]
        private static partial nint fdopendir_(int fd);

        [LibraryImport(Lib, EntryPoint = "fdopendir$INODE64", SetLastError = true)]
        private static partial nint fdopendir_mac_x64(int fd);

        [LibraryImport(Lib, EntryPoint = "readdir", SetLastError = true)]
        private static partial nint readdir_(nint dir);

        [LibraryImport(Lib, EntryPoint = "readdir$INODE64", SetLastError = true)]
        private static partial nint readdir_mac_x64(nint dir);

        [LibraryImport(Lib, EntryPoint = "closedir", SetLastError = true)]
        private static partial int closedir(nint dir);

        [LibraryImport(Lib, EntryPoint = "mkdirat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int mkdirat_(int dirfd, string path, uint mode);

        [LibraryImport(Lib, EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int unlinkat_(int dirfd, string path, int flags);

        [LibraryImport(Lib, EntryPoint = "renameat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int renameat_(int oldDirfd, string oldPath, int newDirfd, string newPath);

        [LibraryImport(Lib, EntryPoint = "fchmod", SetLastError = true)]
        private static partial int fchmod_(int fd, uint mode);

        [LibraryImport(Lib, EntryPoint = "fchmodat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fchmodat_(int dirfd, string path, uint mode, int flags);

        [LibraryImport(Lib, EntryPoint = "symlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int symlinkat_(string target, int newDirfd, string linkPath);

        [LibraryImport(Lib, SetLastError = true)]
        internal static partial int close(int fd);

        // ------------------------------------------------------------------------------------------ wrappers

        // Every call that can be interrupted by a signal is retried on EINTR (close is not: Linux closes the
        // descriptor even when it reports EINTR, so retrying could close a descriptor another thread just opened).
        internal static int mkdirat(int dirfd, string path, uint mode)
        {
            int result;
            do result = mkdirat_(dirfd, path, mode);
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            return result;
        }

        internal static int unlinkat(int dirfd, string path, int flags)
        {
            int result;
            do result = unlinkat_(dirfd, path, flags);
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            return result;
        }

        internal static int renameat(int oldDirfd, string oldPath, int newDirfd, string newPath)
        {
            int result;
            do result = renameat_(oldDirfd, oldPath, newDirfd, newPath);
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            return result;
        }

        internal static int fchmod(int fd, uint mode)
        {
            int result;
            do result = fchmod_(fd, mode);
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            return result;
        }

        internal static int fchmodat(int dirfd, string path, uint mode, int flags)
        {
            int result;
            do result = fchmodat_(dirfd, path, mode, flags);
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            return result;
        }

        internal static int symlinkat(string target, int newDirfd, string linkPath)
        {
            int result;
            do result = symlinkat_(target, newDirfd, linkPath);
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            return result;
        }

        /// <summary>The descriptor number of a handle the caller keeps alive for the duration of the call.</summary>
        internal static int Fd(SafeFileHandle handle) => (int)handle.DangerousGetHandle();

        internal static int Open(string path, int flags)
        {
            int fd;
            do fd = open_(path, flags);
            while (fd < 0 && Marshal.GetLastPInvokeError() == EINTR);
            return fd;
        }

        internal static int OpenAt(SafeFileHandle dir, string name, int flags) => OpenAt(Fd(dir), name, flags);

        internal static int OpenAt(int dirfd, string name, int flags)
        {
            int fd;
            do fd = openat_(dirfd, name, flags);
            while (fd < 0 && Marshal.GetLastPInvokeError() == EINTR);
            return fd;
        }

        internal static int OpenAtCreate(SafeFileHandle dir, string name, int flags, uint mode)
        {
            int fd;
            do
            {
                fd = Mac && Arch == Architecture.Arm64
                    ? openat_mode_apple_arm64(Fd(dir), name, flags, 0, 0, 0, 0, 0, (nint)mode)
                    : openat_mode(Fd(dir), name, flags, mode);
            }
            while (fd < 0 && Marshal.GetLastPInvokeError() == EINTR);
            return fd;
        }

        /// <summary>
        /// Linux openat2 with RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS. Returns the descriptor, or -1 with
        /// <paramref name="errno"/> set; <paramref name="errno"/> is <see cref="ENOSYS_FALLBACK"/> when the call is
        /// unavailable (old kernel, seccomp) and the caller should walk components instead.
        /// </summary>
        internal static int OpenBeneath(SafeFileHandle dir, string path, int flags, out int errno)
        {
            var how = new OpenHow { Flags = (ulong)(uint)flags, Mode = 0, Resolve = RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS };
            long fd;
            do
            {
                fd = syscall_openat2(SYS_openat2, Fd(dir), path, &how, (nuint)sizeof(OpenHow));
                errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
            }
            while (fd < 0 && (errno == EINTR || errno == EAGAIN));
            if (fd >= 0)
            {
                Volatile.Write(ref s_openat2State, 1);
                return (int)fd;
            }
            // ENOSYS and E2BIG mean the kernel lacks openat2 (or this open_how). EPERM (a seccomp filter) and EINVAL
            // (flags an old kernel rejects) may also be about this one path, so they disable the fast path only when
            // a probe that must succeed, openat2 on "." beneath the same directory, fails too.
            if (DisablesOpenat2(errno, dir, ProbeOpenat2))
            {
                Volatile.Write(ref s_openat2State, -1);
                errno = ENOSYS_FALLBACK;
            }
            return -1;
        }

        /// <summary>Whether a failed openat2 shows the call itself is unavailable, rather than refused for this one path.</summary>
        internal static bool DisablesOpenat2(int errno, SafeFileHandle dir, Func<SafeFileHandle, bool> probe)
            => errno == ENOSYS || errno == E2BIG || ((errno == EPERM || errno == EINVAL) && !probe(dir));

        private static bool ProbeOpenat2(SafeFileHandle dir)
        {
            var how = new OpenHow { Flags = (ulong)(uint)(O_RDONLY | O_DIRECTORY | O_CLOEXEC), Mode = 0, Resolve = RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS };
            long fd;
            int errno;
            do
            {
                fd = syscall_openat2(SYS_openat2, Fd(dir), ".", &how, (nuint)sizeof(OpenHow));
                errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
            }
            while (fd < 0 && (errno == EINTR || errno == EAGAIN));
            if (fd < 0)
                return false;
            _ = close((int)fd);
            return true;
        }

        internal static SecureEntry FStat(SafeFileHandle handle)
        {
            var buffer = stackalloc byte[256];
            int result;
            do
            {
                if (Linux)
                    result = (int)syscall_statx(SYS_statx, Fd(handle), "", AT_EMPTY_PATH | AT_SYMLINK_NOFOLLOW, 0x7FF, buffer);
                else
                    result = Arch == Architecture.Arm64 ? fstat_mac_arm64(Fd(handle), buffer) : fstat_mac_x64(Fd(handle), buffer);
            }
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            if (result != 0)
                throw Error(Marshal.GetLastPInvokeError(), "(open handle)");
            return Decode(buffer);
        }

        /// <summary>Metadata of <paramref name="name"/> in a directory without following it; Missing when absent.</summary>
        internal static SecureEntry StatAt(SafeFileHandle dir, string name)
        {
            var buffer = stackalloc byte[256];
            int result;
            do
            {
                if (Linux)
                    result = (int)syscall_statx(SYS_statx, Fd(dir), name, AT_SYMLINK_NOFOLLOW, 0x7FF, buffer);
                else
                    result = Arch == Architecture.Arm64
                        ? fstatat_mac_arm64(Fd(dir), name, buffer, AT_SYMLINK_NOFOLLOW)
                        : fstatat_mac_x64(Fd(dir), name, buffer, AT_SYMLINK_NOFOLLOW);
            }
            while (result != 0 && Marshal.GetLastPInvokeError() == EINTR);
            if (result != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is ENOENT or ENOTDIR)
                    return default;
                throw Error(errno, name);
            }
            return Decode(buffer);
        }

        private static SecureEntry Decode(byte* buffer)
        {
            int mode;
            long size, sec, nsec;
            ulong ino, dev;
            uint uid;
            if (Linux)
            {
                // struct statx (stx_dev_major and stx_dev_minor at 136 and 140)
                dev = ((ulong)*(uint*)(buffer + 136) << 32) | *(uint*)(buffer + 140);
                uid = *(uint*)(buffer + 20);
                mode = *(ushort*)(buffer + 28);
                ino = *(ulong*)(buffer + 32);
                size = *(long*)(buffer + 40);
                sec = *(long*)(buffer + 112);
                nsec = *(uint*)(buffer + 120);
            }
            else
            {
                // struct stat with 64-bit inodes (st_dev is a 32-bit dev_t at 0)
                dev = *(uint*)buffer;
                mode = *(ushort*)(buffer + 4);
                ino = *(ulong*)(buffer + 8);
                uid = *(uint*)(buffer + 16);
                sec = *(long*)(buffer + 48);
                nsec = *(long*)(buffer + 56);
                size = *(long*)(buffer + 96);
            }
            var kind = (mode & S_IFMT) switch
            {
                S_IFREG => SecureEntryKind.File,
                S_IFDIR => SecureEntryKind.Directory,
                S_IFLNK => SecureEntryKind.Link,
                _ => SecureEntryKind.Other,
            };
            return new SecureEntry(kind, size, sec, nsec, (UnixFileMode)(mode & 0xFFF), ino, uid, dev);
        }

        internal static List<SecureDirEntry> ReadDirectory(SafeFileHandle dir)
        {
            // fdopendir takes ownership of its descriptor, so give it a fresh one.
            var fd = OpenAt(dir, ".", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
            if (fd < 0)
                throw Error(Marshal.GetLastPInvokeError(), "(directory)");
            var stream = Mac && Arch == Architecture.X64 ? fdopendir_mac_x64(fd) : fdopendir_(fd);
            if (stream == 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                _ = close(fd);
                throw Error(errno, "(directory)");
            }
            var result = new List<SecureDirEntry>();
            try
            {
                while (true)
                {
                    var entry = Mac && Arch == Architecture.X64 ? readdir_mac_x64(stream) : readdir_(stream);
                    if (entry == 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno != 0)
                            throw Error(errno, "(directory)");
                        break;
                    }
                    var p = (byte*)entry;
                    byte type;
                    string name;
                    if (Linux)
                    {
                        type = p[18];
                        name = Marshal.PtrToStringUTF8((nint)(p + 19))!;
                    }
                    else
                    {
                        var length = *(ushort*)(p + 18);
                        type = p[20];
                        name = System.Text.Encoding.UTF8.GetString(p + 21, length);
                    }
                    if (name is "." or "..")
                        continue;
                    var kind = type switch
                    {
                        DT_REG => SecureEntryKind.File,
                        DT_DIR => SecureEntryKind.Directory,
                        DT_LNK => SecureEntryKind.Link,
                        DT_UNKNOWN => StatAt(dir, name).Kind,
                        _ => SecureEntryKind.Other,
                    };
                    if (kind != SecureEntryKind.Missing)
                        result.Add(new SecureDirEntry(name, kind));
                }
            }
            finally
            {
                _ = closedir(stream);
            }
            return result;
        }

        /// <summary>Maps a failed resolution: a link (ELOOP, or EXDEV from RESOLVE_BENEATH) or a missing entry.</summary>
        internal static Exception ResolveError(int errno, string path, bool file)
        {
            if (errno == ELOOP || errno == EXDEV)
                return new SecureFsLinkException($"'{path}' reaches a symbolic link; links inside a disk are never followed.");
            if (errno is ENOENT or ENOTDIR || errno == ENAMETOOLONG)
                return file ? new FileNotFoundException($"File not found: '{path}'.", path) : new DirectoryNotFoundException($"Directory not found: '{path}'.");
            return Error(errno, path);
        }

        internal static Exception Error(int errno, string path)
        {
            if (errno == ELOOP)
                return new SecureFsLinkException($"'{path}' is a symbolic link; links inside a disk are never followed.");
            var message = $"{Marshal.GetPInvokeErrorMessage(errno)} (errno {errno}): '{path}'.";
            return errno switch
            {
                ENOENT => new FileNotFoundException(message, path),
                EACCES or EPERM => new UnauthorizedAccessException(message),
                _ => new IOException(message, errno),
            };
        }
    }
}
