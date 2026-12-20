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
    private const int F_GETFL = 3;
    private const int F_SETFL = 4;
    private const int FD_CLOEXEC = 1;
    private const int O_NONBLOCK_LINUX = 0x0800;
    private const int O_NONBLOCK_MAC = 0x0004;
    private const int EINTR = 4;
    private const int EAGAIN_LINUX = 11;
    private const int EAGAIN_MAC = 35;
    private const int ENOENT = 2;
    private const int ENOEXEC = 8;
    private const int EACCES = 13;
    private const int WNOHANG = 1;
    private const nuint FionReadLinux = 0x541B;
    private const nuint FionReadMac = 0x4004667F;
    private const short POLLIN = 0x0001;
    private const short POLLOUT = 0x0004;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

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

    internal static void SetNonBlocking(int fd)
    {
        if (fd < 0)
            return;
        var flags = IsMacArm64
            ? FcntlAppleArm64(fd, F_GETFL, 0, 0, 0, 0, 0, 0, 0)
            : Fcntl(fd, F_GETFL, 0);
        if (flags < 0)
            return;
        var nonBlock = OperatingSystem.IsMacOS() ? O_NONBLOCK_MAC : O_NONBLOCK_LINUX;
        if (IsMacArm64)
            _ = FcntlAppleArm64(fd, F_SETFL, 0, 0, 0, 0, 0, 0, flags | nonBlock);
        else
            _ = Fcntl(fd, F_SETFL, flags | nonBlock);
    }

    internal static SafeHandle? GetPipeSafeHandle(Stream? stream) => stream switch
    {
        FileStream fs => fs.SafeFileHandle,
        PipeStream ps => ps.SafePipeHandle,
        _ => null,
    };

    internal static int GetUnreadPipeBytesByFd(int fd)
    {
        if (fd < 0 || (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()))
            return 0;

        int rc;
        int unread;
        if (OperatingSystem.IsLinux())
        {
            rc = Ioctl(fd, FionReadLinux, out unread);
        }
        else if (IsMacArm64)
        {
            // On Apple arm64, ioctl(int, unsigned long, ...) is variadic so the third arg goes on the stack.
            rc = IoctlAppleArm64(fd, FionReadMac, 0, 0, 0, 0, 0, 0, out unread);
        }
        else
        {
            rc = Ioctl(fd, FionReadMac, out unread);
        }
        return rc == 0 && unread > 0 ? unread : 0;
    }

    /// <summary>
    /// Queries unread bytes buffered in the kernel pipe for <paramref name="reader"/> using <c>ioctl(fd, FIONREAD)</c>.
    /// Returns 0 when the stream is closed, unsupported, or has no unread bytes.
    /// </summary>
    internal static int GetUnreadPipeBytes(StreamReader? reader)
    {
        if (reader is null || (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()))
            return 0;

        SafeHandle? handle;
        try
        {
            handle = GetPipeSafeHandle(reader.BaseStream);
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }

        if (handle is null || handle.IsInvalid || handle.IsClosed)
            return 0;

        var addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            return GetUnreadPipeBytesByFd((int)handle.DangerousGetHandle());
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
        finally
        {
            if (addedRef)
                handle.DangerousRelease();
        }
    }

    internal static unsafe ProcessResult RunSyncPollLoop(
        string command,
        int pgid,
        System.Diagnostics.Process? dotNetProc,
        MacSpawnedProcess? macProc,
        StreamReader stdoutReader,
        StreamReader stderrReader,
        StreamWriter? stdinWriter,
        string? inputText,
        TimeSpan? timeout,
        TimeSpan? idleTimeout,
        long maxOutputBytes,
        Action<ProcessOutputType, string>? callback)
    {
        var outHandle = GetPipeSafeHandle(stdoutReader.BaseStream);
        var errHandle = GetPipeSafeHandle(stderrReader.BaseStream);
        var inHandle = inputText is not null && stdinWriter is not null ? GetPipeSafeHandle(stdinWriter.BaseStream) : null;

        var outRef = false;
        var errRef = false;
        var inRef = false;
        var outFd = -1;
        var errFd = -1;
        var inFd = -1;

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outDecoder = Encoding.UTF8.GetDecoder();
        var errDecoder = Encoding.UTF8.GetDecoder();
        long stdoutBytes = 0;
        long stderrBytes = 0;

        var inputBytes = inputText is not null ? Encoding.UTF8.GetBytes(inputText) : null;
        var inputOffset = 0;

        var started = Stopwatch.GetTimestamp();
        var lastActivity = started;
        var eagain = OperatingSystem.IsMacOS() ? EAGAIN_MAC : EAGAIN_LINUX;

        var byteBuf = new byte[4096];
        // Size charBuf with headroom for any carried-over incomplete UTF-8 sequence (up to 3 bytes)
        // plus a full 4096-byte read (G1).
        var charBuf = new char[Encoding.UTF8.GetMaxCharCount(byteBuf.Length + 4)];

        var childExited = false;
        var exitCode = -1;

        bool HasGroupExited()
        {
            if (!childExited)
            {
                if (dotNetProc is not null && dotNetProc.HasExited)
                {
                    childExited = true;
                    try { exitCode = dotNetProc.ExitCode; } catch (InvalidOperationException) { exitCode = -1; }
                }
                else if (macProc is not null && macProc.ExitCodeTask.IsCompleted)
                {
                    childExited = true;
                    exitCode = macProc.ExitCodeTask.GetAwaiter().GetResult();
                }
            }
            return childExited && (pgid <= 0 || !IsProcessGroupAlive(pgid));
        }

        void CheckTimeouts(bool checkTotal = true)
        {
            if (checkTotal && timeout is { } total && Stopwatch.GetElapsedTime(started) >= total)
            {
                Process.SafeKillTree(dotNetProc, pgid);
                throw new ProcessTimedOutException(command, total, isIdleTimeout: false);
            }
            if (idleTimeout is { } idle && Stopwatch.GetElapsedTime(lastActivity) >= idle)
            {
                Process.SafeKillTree(dotNetProc, pgid);
                throw new ProcessTimedOutException(command, idle, isIdleTimeout: true);
            }
        }

        int ComputePollTimeoutMs()
        {
            var ms = 20;
            if (timeout is { } total)
            {
                var rem = total - Stopwatch.GetElapsedTime(started);
                if (rem <= TimeSpan.Zero)
                    return 0;
                if (rem.TotalMilliseconds < ms)
                    ms = Math.Max(1, (int)Math.Ceiling(rem.TotalMilliseconds));
            }
            if (idleTimeout is { } idle)
            {
                var rem = idle - Stopwatch.GetElapsedTime(lastActivity);
                if (rem <= TimeSpan.Zero)
                    return 0;
                if (rem.TotalMilliseconds < ms)
                    ms = Math.Max(1, (int)Math.Ceiling(rem.TotalMilliseconds));
            }
            return ms;
        }

        void CloseStdin()
        {
            if (inRef && inHandle is not null)
            {
                inHandle.DangerousRelease();
                inRef = false;
            }
            inFd = -1;
            try { stdinWriter?.Close(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }

        bool DrainOneChunk(int fd, ProcessOutputType type, Decoder decoder, StringBuilder sb, ref long byteCount)
        {
            // Reads at most one chunk during live execution so timeouts and the sibling stream are checked
            // after every chunk and callback (G2). Returns false on EOF/error, true if fd remains open.
            fixed (byte* pBytes = byteBuf)
            {
                while (true)
                {
                    var n = ReadFd(fd, pBytes, (nuint)byteBuf.Length);
                    if (n > 0)
                    {
                        var readCount = (int)n;
                        lastActivity = Stopwatch.GetTimestamp();
                        byteCount += readCount;
                        if (byteCount > maxOutputBytes)
                        {
                            Process.SafeKillTree(dotNetProc, pgid);
                            throw new ProcessOutputLimitException(command, maxOutputBytes);
                        }
                        var charCount = decoder.GetChars(byteBuf, 0, readCount, charBuf, 0, flush: false);
                        if (charCount > 0)
                        {
                            sb.Append(charBuf, 0, charCount);
                            if (callback is not null)
                            {
                                try
                                {
                                    callback(type, new string(charBuf, 0, charCount));
                                }
                                catch
                                {
                                    Process.SafeKillTree(dotNetProc, pgid);
                                    throw;
                                }
                            }
                        }
                        CheckTimeouts(checkTotal: !HasGroupExited());
                        return true;
                    }
                    else if (n == 0)
                    {
                        return false;
                    }
                    else
                    {
                        var err = Marshal.GetLastPInvokeError();
                        if (err == EINTR)
                            continue;
                        if (err == eagain)
                            return true;
                        return false;
                    }
                }
            }
        }

        void DrainPostExitBounded(int fd, int maxBytesToRead, ProcessOutputType type, Decoder decoder, StringBuilder sb, ref long byteCount)
        {
            // After the direct child's process group exits, drain the exact finite byte count already buffered
            // in the pipe at exit (FIONREAD) regardless of Timeout (H2), while never reading beyond it so an
            // escaped fast writer cannot hold the call open or trigger ProcessOutputLimitException (G3).
            var remaining = maxBytesToRead;
            fixed (byte* pBytes = byteBuf)
            {
                while (remaining > 0)
                {
                    var toRead = Math.Min(byteBuf.Length, remaining);
                    var n = ReadFd(fd, pBytes, (nuint)toRead);
                    if (n > 0)
                    {
                        var readCount = (int)n;
                        remaining -= readCount;
                        byteCount += readCount;
                        if (byteCount > maxOutputBytes)
                        {
                            Process.SafeKillTree(dotNetProc, pgid);
                            throw new ProcessOutputLimitException(command, maxOutputBytes);
                        }
                        var charCount = decoder.GetChars(byteBuf, 0, readCount, charBuf, 0, flush: false);
                        if (charCount > 0)
                        {
                            sb.Append(charBuf, 0, charCount);
                            if (callback is not null)
                            {
                                try
                                {
                                    callback(type, new string(charBuf, 0, charCount));
                                }
                                catch
                                {
                                    Process.SafeKillTree(dotNetProc, pgid);
                                    throw;
                                }
                            }
                        }
                    }
                    else if (n == 0)
                    {
                        break;
                    }
                    else
                    {
                        var err = Marshal.GetLastPInvokeError();
                        if (err == EINTR)
                            continue;
                        break;
                    }
                }
            }
        }

        void FlushDecoder(ProcessOutputType type, Decoder decoder, StringBuilder sb)
        {
            var charCount = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuf, 0, flush: true);
            if (charCount > 0)
            {
                sb.Append(charBuf, 0, charCount);
                if (callback is not null)
                {
                    try
                    {
                        callback(type, new string(charBuf, 0, charCount));
                    }
                    catch
                    {
                        Process.SafeKillTree(dotNetProc, pgid);
                        throw;
                    }
                }
            }
        }

        try
        {
            if (outHandle is not null && !outHandle.IsInvalid && !outHandle.IsClosed)
            {
                outHandle.DangerousAddRef(ref outRef);
                outFd = (int)outHandle.DangerousGetHandle();
                SetNonBlocking(outFd);
            }
            if (errHandle is not null && !errHandle.IsInvalid && !errHandle.IsClosed)
            {
                errHandle.DangerousAddRef(ref errRef);
                errFd = (int)errHandle.DangerousGetHandle();
                SetNonBlocking(errFd);
            }
            if (inHandle is not null && !inHandle.IsInvalid && !inHandle.IsClosed)
            {
                if (inputBytes is { Length: > 0 })
                {
                    inHandle.DangerousAddRef(ref inRef);
                    inFd = (int)inHandle.DangerousGetHandle();
                    SetNonBlocking(inFd);
                }
                else
                {
                    CloseStdin();
                }
            }

            var fds = stackalloc PollFd[3];

            while (true)
            {
                if (HasGroupExited())
                {
                    CloseStdin();
                    // Direct child and its process group have exited: snapshot FIONREAD on both pipes and drain
                    // at most those already-buffered bytes so an escaped fast/slow writer cannot hold the call open
                    // or trigger ProcessOutputLimitException (G3).
                    var outOwed = outFd >= 0 ? GetUnreadPipeBytesByFd(outFd) : 0;
                    var errOwed = errFd >= 0 ? GetUnreadPipeBytesByFd(errFd) : 0;
                    if (outFd >= 0 && outOwed > 0)
                        DrainPostExitBounded(outFd, outOwed, ProcessOutputType.Out, outDecoder, stdout, ref stdoutBytes);
                    if (errFd >= 0 && errOwed > 0)
                        DrainPostExitBounded(errFd, errOwed, ProcessOutputType.Err, errDecoder, stderr, ref stderrBytes);
                    break;
                }

                CheckTimeouts();

                uint nfds = 0;
                var outIdx = -1;
                var errIdx = -1;
                var inIdx = -1;
                if (outFd >= 0)
                {
                    outIdx = (int)nfds;
                    fds[nfds++] = new PollFd { Fd = outFd, Events = POLLIN };
                }
                if (errFd >= 0)
                {
                    errIdx = (int)nfds;
                    fds[nfds++] = new PollFd { Fd = errFd, Events = POLLIN };
                }
                if (inFd >= 0)
                {
                    inIdx = (int)nfds;
                    fds[nfds++] = new PollFd { Fd = inFd, Events = POLLOUT };
                }

                if (nfds == 0)
                {
                    var sleepMs = Math.Min(5, ComputePollTimeoutMs());
                    if (sleepMs > 0)
                        Thread.Sleep(sleepMs);
                    continue;
                }

                var pollTimeoutMs = ComputePollTimeoutMs();
                var ready = OperatingSystem.IsLinux()
                    ? PollLinux(fds, nfds, pollTimeoutMs)
                    : PollMac(fds, nfds, pollTimeoutMs);
                if (ready < 0)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == EINTR)
                        continue;
                    Process.SafeKillTree(dotNetProc, pgid);
                    throw new IOException($"poll() failed with errno {err}.");
                }
                if (ready == 0)
                    continue;

                if (inIdx >= 0 && fds[inIdx].Revents != 0)
                {
                    if ((fds[inIdx].Revents & (POLLERR | POLLHUP | POLLNVAL)) != 0)
                    {
                        CloseStdin();
                    }
                    else if ((fds[inIdx].Revents & POLLOUT) != 0 && inputBytes is not null)
                    {
                        fixed (byte* pIn = inputBytes)
                        {
                            while (inputOffset < inputBytes.Length)
                            {
                                var written = WriteFd(inFd, pIn + inputOffset, (nuint)(inputBytes.Length - inputOffset));
                                if (written > 0)
                                {
                                    inputOffset += (int)written;
                                }
                                else
                                {
                                    var err = Marshal.GetLastPInvokeError();
                                    if (err == EINTR)
                                        continue;
                                    if (err == eagain)
                                        break;
                                    // EPIPE or other write error: child closed stdin.
                                    inputOffset = inputBytes.Length;
                                    break;
                                }
                            }
                        }
                        if (inputOffset >= inputBytes.Length)
                            CloseStdin();
                    }
                }

                if (outIdx >= 0 && fds[outIdx].Revents != 0)
                {
                    if ((fds[outIdx].Revents & POLLNVAL) != 0 || !DrainOneChunk(outFd, ProcessOutputType.Out, outDecoder, stdout, ref stdoutBytes))
                        outFd = -1;
                }

                if (errIdx >= 0 && fds[errIdx].Revents != 0)
                {
                    if ((fds[errIdx].Revents & POLLNVAL) != 0 || !DrainOneChunk(errFd, ProcessOutputType.Err, errDecoder, stderr, ref stderrBytes))
                        errFd = -1;
                }
            }

            FlushDecoder(ProcessOutputType.Out, outDecoder, stdout);
            FlushDecoder(ProcessOutputType.Err, errDecoder, stderr);

            return new ProcessResult(command, stdout.ToString(), stderr.ToString(), exitCode);
        }
        finally
        {
            if (inRef && inHandle is not null)
                inHandle.DangerousRelease();
            if (outRef && outHandle is not null)
                outHandle.DangerousRelease();
            if (errRef && errHandle is not null)
                errHandle.DangerousRelease();
            try { stdinWriter?.Dispose(); } catch { }
            try { stdoutReader.Dispose(); } catch { }
            try { stderrReader.Dispose(); } catch { }
            if (pgid > 0)
                UnregisterLiveGroup(pgid);
        }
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

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int fd, nuint request, out int value);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlAppleArm64(int fd, nuint request, nint pad2, nint pad3, nint pad4, nint pad5, nint pad6, nint pad7, out int value);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static unsafe partial int PollLinux(PollFd* fds, nuint nfds, int timeout);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static unsafe partial int PollMac(PollFd* fds, uint nfds, int timeout);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static unsafe partial nint ReadFd(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint WriteFd(int fd, byte* buf, nuint count);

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
