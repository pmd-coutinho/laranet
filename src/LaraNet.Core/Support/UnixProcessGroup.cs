using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LaraNet.Core.Support;

/// <summary>
/// Cross-platform Unix process-group spawning, signalling, and signal-cleanup registry so timeouts, cancellations,
/// and host termination (Ctrl-C / SIGINT / SIGTERM / SIGHUP) can kill an entire process group (including reparented
/// grandchildren that still hold stdout/stderr pipes open after the direct child exits).
/// On macOS, spawns directly with <c>posix_spawn</c> + <c>POSIX_SPAWN_SETPGROUP</c> + <c>POSIX_SPAWN_CLOEXEC_DEFAULT</c>
/// (thread-safe, no shell, zero descriptor inheritance across concurrent spawns), wraps parent pipes in async
/// <see cref="AnonymousPipeClientStream"/>s (cancellable on dispose, zero blocked thread-pool reads), and reaps
/// children on one dedicated background thread (zero blocked thread-pool <c>waitpid</c> calls).
/// On Linux, wraps with <c>/usr/bin/setsid --</c> (no shell; uses .NET's <c>O_CLOEXEC</c> async pipes).
/// </summary>
internal static partial class UnixProcessGroup
{
    private const int SigKill = 9;
    private const short PosixSpawnSetPgroup = 0x0002;
    private const short PosixSpawnCloexecDefault = 0x4000;
    private const int O_RDONLY = 0;
    private const int O_CLOEXEC_MAC = 0x1000000;
    private const int F_SETFD = 2;
    private const int FD_CLOEXEC = 1;
    private const int EINTR = 4;
    private const int ENOENT = 2;
    private const int ENOEXEC = 8;
    private const int EACCES = 13;
    private const int WNOHANG = 1;

    private static readonly bool IsMacArm64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    internal static readonly bool HasLinuxSetsid = OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");

    // Live process-group IDs so SIGINT / SIGTERM / SIGHUP / ProcessExit never orphan child process groups (N3).
    private static readonly ConcurrentDictionary<int, byte> LiveGroups = new();
    private static int s_signalHandlersInstalled;
    private static int s_setsidMissingWarned;
    private static PosixSignalRegistration? s_sigIntReg;
    private static PosixSignalRegistration? s_sigTermReg;
    private static PosixSignalRegistration? s_sigHupReg;

    // Single dedicated reaper thread on macOS so waitpid never occupies thread-pool threads (N4).
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<int>> PendingReaps = new();
    private static readonly ManualResetEventSlim ReaperWake = new(initialState: false);
    private static int s_reaperStarted;

    internal static void WarnSetsidMissingOnce()
    {
        if (Interlocked.Exchange(ref s_setsidMissingWarned, 1) == 0)
            Trace.TraceWarning("[LaraNet.Core.Support.Process] /usr/bin/setsid was not found; falling back to Process.Kill(entireProcessTree: true) without process-group isolation.");
    }

    internal static void RegisterLiveGroup(int pgid)
    {
        if (pgid <= 0 || (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()))
            return;
        EnsureSignalHandlersInstalled();
        LiveGroups.TryAdd(pgid, 0);
    }

    internal static void UnregisterLiveGroup(int pgid)
    {
        if (pgid > 0)
            LiveGroups.TryRemove(pgid, out _);
    }

    /// <summary>Returns true when at least one process in <paramref name="pgid"/> is still alive (<c>kill(-pgid, 0) == 0</c>).</summary>
    internal static bool IsProcessGroupAlive(int pgid)
    {
        if (pgid <= 0 || (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()))
            return false;
        try
        {
            return Kill(-pgid, 0) == 0;
        }
        catch
        {
            return false;
        }
    }

    internal static void KillProcessGroup(int pgid)
    {
        if (pgid <= 0 || (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()))
            return;
        try
        {
            _ = Kill(-pgid, SigKill);
        }
        catch
        {
        }
    }

    private static void EnsureSignalHandlersInstalled()
    {
        if (Interlocked.Exchange(ref s_signalHandlersInstalled, 1) != 0)
            return;

        static void KillAllLiveGroups()
        {
            foreach (var pgid in LiveGroups.Keys)
                KillProcessGroup(pgid);
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            try
            {
                s_sigIntReg = PosixSignalRegistration.Create(PosixSignal.SIGINT, static ctx =>
                {
                    KillAllLiveGroups();
                    ctx.Cancel = false;
                });
                s_sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, static ctx =>
                {
                    KillAllLiveGroups();
                    ctx.Cancel = false;
                });
                s_sigHupReg = PosixSignalRegistration.Create(PosixSignal.SIGHUP, static ctx =>
                {
                    KillAllLiveGroups();
                    ctx.Cancel = false;
                });
            }
            catch
            {
            }
        }

        AppDomain.CurrentDomain.ProcessExit += static (_, _) => KillAllLiveGroups();
    }

    private static void EnsureReaperStarted()
    {
        if (Interlocked.Exchange(ref s_reaperStarted, 1) != 0)
            return;
        var thread = new Thread(ReaperLoop)
        {
            Name = "LaraNet.Process.MacReaper",
            IsBackground = true,
        };
        thread.Start();
    }

    private static void ReaperLoop()
    {
        while (true)
        {
            if (PendingReaps.IsEmpty)
            {
                ReaperWake.Reset();
                if (PendingReaps.IsEmpty)
                    ReaperWake.Wait();
                continue;
            }

            var reapedAny = false;
            foreach (var (pid, tcs) in PendingReaps)
            {
                var r = WaitPid(pid, out var status, WNOHANG);
                if (r == pid)
                {
                    PendingReaps.TryRemove(pid, out _);
                    var low = status & 0x7F;
                    var exitCode = low == 0 ? ((status >> 8) & 0xFF) : (128 + low);
                    tcs.TrySetResult(exitCode);
                    reapedAny = true;
                }
                else if (r == -1 && Marshal.GetLastPInvokeError() != EINTR)
                {
                    PendingReaps.TryRemove(pid, out _);
                    tcs.TrySetResult(-1);
                    reapedAny = true;
                }
            }

            if (!reapedAny && !PendingReaps.IsEmpty)
                Thread.Sleep(5);
        }
    }

    private static void SetCloexec(int fd)
    {
        if (fd < 0)
            return;
        // On Apple arm64, fcntl(int, int, ...) is variadic so the third arg is passed on the stack after 6 register pads (N1).
        if (IsMacArm64)
            _ = FcntlAppleArm64(fd, F_SETFD, 0, 0, 0, 0, 0, 0, FD_CLOEXEC);
        else
            _ = Fcntl(fd, F_SETFD, FD_CLOEXEC);
    }

    internal sealed class MacSpawnedProcess : IDisposable
    {
        public int Pid { get; }
        public StreamWriter? StandardInput { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public Task<int> ExitCodeTask { get; }
        public ProcessResult? SpawnFailureResult { get; }

        private bool _disposed;

        internal MacSpawnedProcess(
            int pid,
            StreamWriter? standardInput,
            StreamReader standardOutput,
            StreamReader standardError,
            Task<int> exitCodeTask)
        {
            Pid = pid;
            StandardInput = standardInput;
            StandardOutput = standardOutput;
            StandardError = standardError;
            ExitCodeTask = exitCodeTask;
        }

        internal MacSpawnedProcess(ProcessResult spawnFailureResult)
        {
            SpawnFailureResult = spawnFailureResult;
            StandardOutput = StreamReader.Null;
            StandardError = StreamReader.Null;
            ExitCodeTask = Task.FromResult(spawnFailureResult.ExitCode);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { StandardInput?.Dispose(); } catch { }
            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
        }
    }

    internal static unsafe MacSpawnedProcess SpawnOnMacOS(ProcessStartInfo info, string commandText, bool hasInput)
    {
        int* stdoutPipe = stackalloc int[2];
        int* stderrPipe = stackalloc int[2];
        int* stdinPipe = stackalloc int[2];
        stdoutPipe[0] = stdoutPipe[1] = -1;
        stderrPipe[0] = stderrPipe[1] = -1;
        stdinPipe[0] = stdinPipe[1] = -1;
        var devNullFd = -1;

        var actions = IntPtr.Zero;
        var attr = IntPtr.Zero;
        var actionsInit = false;
        var attrInit = false;

        var argvPtrs = new List<IntPtr>();
        var envpPtrs = new List<IntPtr>();
        IntPtr argvBuf = IntPtr.Zero;
        IntPtr envpBuf = IntPtr.Zero;

        try
        {
            if (Pipe(stdoutPipe) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to create stdout pipe.");
            if (Pipe(stderrPipe) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to create stderr pipe.");

            // Mark all pipe ends CLOEXEC with correct arm64 variadic ABI so unrelated spawns never inherit them.
            SetCloexec(stdoutPipe[0]);
            SetCloexec(stdoutPipe[1]);
            SetCloexec(stderrPipe[0]);
            SetCloexec(stderrPipe[1]);

            if (hasInput)
            {
                if (Pipe(stdinPipe) != 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to create stdin pipe.");
                SetCloexec(stdinPipe[0]);
                SetCloexec(stdinPipe[1]);
            }
            else
            {
                devNullFd = Open("/dev/null", O_RDONLY | O_CLOEXEC_MAC);
                if (devNullFd < 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to open /dev/null for stdin.");
            }

            ThrowIfErr(PosixSpawnFileActionsInit(out actions), "posix_spawn_file_actions_init");
            actionsInit = true;
            ThrowIfErr(PosixSpawnAttrInit(out attr), "posix_spawnattr_init");
            attrInit = true;

            // POSIX_SPAWN_CLOEXEC_DEFAULT guarantees the child ONLY inherits fds explicitly dup2'd below (0, 1, 2).
            ThrowIfErr(PosixSpawnAttrSetFlags(ref attr, (short)(PosixSpawnSetPgroup | PosixSpawnCloexecDefault)), "posix_spawnattr_setflags");
            ThrowIfErr(PosixSpawnAttrSetPgroup(ref attr, 0), "posix_spawnattr_setpgroup");

            // Wire stdin (0), stdout (1), stderr (2) in child (dup2 clears CLOEXEC on the target fd 0/1/2).
            if (hasInput)
                ThrowIfErr(PosixSpawnFileActionsAddDup2(ref actions, stdinPipe[0], 0), "dup2 stdin");
            else
                ThrowIfErr(PosixSpawnFileActionsAddDup2(ref actions, devNullFd, 0), "dup2 /dev/null");

            ThrowIfErr(PosixSpawnFileActionsAddDup2(ref actions, stdoutPipe[1], 1), "dup2 stdout");
            ThrowIfErr(PosixSpawnFileActionsAddDup2(ref actions, stderrPipe[1], 2), "dup2 stderr");

            if (!string.IsNullOrEmpty(info.WorkingDirectory))
                ThrowIfErr(PosixSpawnFileActionsAddChdirNp(ref actions, info.WorkingDirectory), "chdir");

            // Build argv (UTF-8 null-terminated).
            argvPtrs.Add(Marshal.StringToCoTaskMemUTF8(info.FileName));
            foreach (var arg in info.ArgumentList)
                argvPtrs.Add(Marshal.StringToCoTaskMemUTF8(arg));
            argvBuf = AllocPointerArray(argvPtrs);

            // Build envp from ProcessStartInfo.Environment.
            foreach (var kv in info.Environment)
            {
                if (kv.Value is not null)
                    envpPtrs.Add(Marshal.StringToCoTaskMemUTF8($"{kv.Key}={kv.Value}"));
            }
            envpBuf = AllocPointerArray(envpPtrs);

            var spawnErr = info.FileName.Contains('/', StringComparison.Ordinal)
                ? PosixSpawn(out var pid, info.FileName, ref actions, ref attr, argvBuf, envpBuf)
                : PosixSpawnP(out pid, info.FileName, ref actions, ref attr, argvBuf, envpBuf);
            if (spawnErr != 0)
            {
                // Match Linux setsid / POSIX / Laravel behavior for missing or non-executable binaries (N7):
                // return a failed ProcessResult (exit 127 for ENOENT, 126 for EACCES/ENOEXEC) instead of throwing Win32Exception.
                if (spawnErr is ENOENT or EACCES or ENOEXEC)
                {
                    CloseQuiet(ref stdoutPipe[0]);
                    CloseQuiet(ref stdoutPipe[1]);
                    CloseQuiet(ref stderrPipe[0]);
                    CloseQuiet(ref stderrPipe[1]);
                    CloseQuiet(ref stdinPipe[0]);
                    CloseQuiet(ref stdinPipe[1]);
                    CloseQuiet(ref devNullFd);
                    var exitCode = spawnErr == ENOENT ? 127 : 126;
                    var reason = spawnErr == ENOENT ? "No such file or directory" : "Permission denied";
                    return new MacSpawnedProcess(new ProcessResult(commandText, string.Empty, $"{info.FileName}: {reason}\n", exitCode));
                }
                throw new Win32Exception(spawnErr, $"Failed to spawn process \"{info.FileName}\" (errno {spawnErr}).");
            }

            RegisterLiveGroup(pid);

            // Close child ends in parent.
            CloseQuiet(ref stdoutPipe[1]);
            CloseQuiet(ref stderrPipe[1]);
            if (hasInput)
                CloseQuiet(ref stdinPipe[0]);
            else
                CloseQuiet(ref devNullFd);

            // Use AnonymousPipeClientStream for true async (kqueue) pipe I/O that aborts promptly on dispose/cancel (N2, N4).
            var outStream = new AnonymousPipeClientStream(PipeDirection.In, new SafePipeHandle(new IntPtr(stdoutPipe[0]), ownsHandle: true));
            stdoutPipe[0] = -1;
            var errStream = new AnonymousPipeClientStream(PipeDirection.In, new SafePipeHandle(new IntPtr(stderrPipe[0]), ownsHandle: true));
            stderrPipe[0] = -1;

            StreamWriter? stdinWriter = null;
            if (hasInput)
            {
                var inStream = new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(new IntPtr(stdinPipe[1]), ownsHandle: true));
                stdinPipe[1] = -1;
                stdinWriter = new StreamWriter(inStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: false);
            }

            var outReader = new StreamReader(outStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 4096, leaveOpen: false);
            var errReader = new StreamReader(errStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 4096, leaveOpen: false);

            var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingReaps[pid] = exitTcs;
            EnsureReaperStarted();
            ReaperWake.Set();

            return new MacSpawnedProcess(pid, stdinWriter, outReader, errReader, exitTcs.Task);
        }
        catch
        {
            CloseQuiet(ref stdoutPipe[0]);
            CloseQuiet(ref stdoutPipe[1]);
            CloseQuiet(ref stderrPipe[0]);
            CloseQuiet(ref stderrPipe[1]);
            CloseQuiet(ref stdinPipe[0]);
            CloseQuiet(ref stdinPipe[1]);
            CloseQuiet(ref devNullFd);
            throw;
        }
        finally
        {
            if (actionsInit)
                _ = PosixSpawnFileActionsDestroy(ref actions);
            if (attrInit)
                _ = PosixSpawnAttrDestroy(ref attr);
            if (argvBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(argvBuf);
            if (envpBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(envpBuf);
            foreach (var p in argvPtrs)
                Marshal.FreeCoTaskMem(p);
            foreach (var p in envpPtrs)
                Marshal.FreeCoTaskMem(p);
        }
    }

    private static unsafe IntPtr AllocPointerArray(List<IntPtr> pointers)
    {
        var buf = Marshal.AllocHGlobal((pointers.Count + 1) * IntPtr.Size);
        var slots = (IntPtr*)buf;
        for (var i = 0; i < pointers.Count; i++)
            slots[i] = pointers[i];
        slots[pointers.Count] = IntPtr.Zero;
        return buf;
    }

    private static void CloseQuiet(ref int fd)
    {
        if (fd >= 0)
        {
            _ = Close(fd);
            fd = -1;
        }
    }

    private static void ThrowIfErr(int err, string op)
    {
        if (err != 0)
            throw new Win32Exception(err, $"{op} failed with errno {err}.");
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "pipe", SetLastError = true)]
    private static unsafe partial int Pipe(int* fds);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int cmd, int arg);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlAppleArm64(int fd, int cmd, nint pad2, nint pad3, nint pad4, nint pad5, nint pad6, nint pad7, nint arg);

    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static partial int WaitPid(int pid, out int status, int options);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static partial int PosixSpawnFileActionsInit(out IntPtr fileActions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static partial int PosixSpawnFileActionsDestroy(ref IntPtr fileActions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static partial int PosixSpawnFileActionsAddDup2(ref IntPtr fileActions, int fd, int newFd);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int PosixSpawnFileActionsAddChdirNp(ref IntPtr fileActions, string path);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static partial int PosixSpawnAttrInit(out IntPtr attr);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static partial int PosixSpawnAttrDestroy(ref IntPtr attr);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static partial int PosixSpawnAttrSetFlags(ref IntPtr attr, short flags);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setpgroup")]
    private static partial int PosixSpawnAttrSetPgroup(ref IntPtr attr, int pgroup);

    [LibraryImport("libc", EntryPoint = "posix_spawn", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int PosixSpawn(out int pid, string path, ref IntPtr fileActions, ref IntPtr attr, IntPtr argv, IntPtr envp);

    [LibraryImport("libc", EntryPoint = "posix_spawnp", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int PosixSpawnP(out int pid, string file, ref IntPtr fileActions, ref IntPtr attr, IntPtr argv, IntPtr envp);
}
