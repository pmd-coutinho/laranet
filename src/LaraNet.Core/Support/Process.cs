using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;

namespace LaraNet.Core.Support;

/// <summary>Seam used by <c>LaraNet.Testing.Fakes.ProcessFake</c> to intercept processes per async flow.</summary>
internal interface IProcessInterceptor
{
    Task<ProcessResult> RunAsync(PendingProcess process, CancellationToken cancellationToken);
    InvokedProcess Start(PendingProcess process, CancellationToken cancellationToken);
}

/// <summary>Thrown when a process fails and <see cref="ProcessResult.Throw"/> is called.</summary>
public sealed class ProcessFailedException : Exception
{
    /// <summary>The failed result.</summary>
    public ProcessResult Result { get; }

    /// <summary>Creates an exception for <paramref name="result"/>.</summary>
    public ProcessFailedException(ProcessResult result, string? message = null)
        : base(message ?? FormatMessage(result))
    {
        Result = result;
    }

    private static string FormatMessage(ProcessResult result)
        => $"The command \"{result.Command}\" failed.\n\nExit Code: {result.ExitCode}\n\nOutput:\n{result.Output}\n\nError Output:\n{result.ErrorOutput}";
}

/// <summary>Thrown when a process exceeds its timeout or idle timeout.</summary>
public sealed class ProcessTimedOutException : TimeoutException
{
    /// <summary>The command that timed out.</summary>
    public string Command { get; }

    /// <summary>Whether the idle timeout fired rather than the total timeout.</summary>
    public bool IsIdleTimeout { get; }

    /// <summary>Creates a timeout exception.</summary>
    public ProcessTimedOutException(string command, TimeSpan timeout, bool isIdleTimeout = false)
        : base(isIdleTimeout
            ? $"The process \"{command}\" exceeded the idle timeout of {timeout.TotalSeconds:0.###} seconds."
            : $"The process \"{command}\" exceeded the timeout of {timeout.TotalSeconds:0.###} seconds.")
    {
        Command = command;
        IsIdleTimeout = isIdleTimeout;
    }
}

/// <summary>Thrown when a process writes more stdout/stderr bytes than <see cref="PendingProcess.MaxOutputBytes(long)"/> allows.</summary>
public sealed class ProcessOutputLimitException : InvalidOperationException
{
    /// <summary>The command that exceeded its output limit.</summary>
    public string Command { get; }

    /// <summary>The configured byte limit.</summary>
    public long LimitBytes { get; }

    /// <summary>Creates an output limit exception.</summary>
    public ProcessOutputLimitException(string command, long limitBytes)
        : base($"The process \"{command}\" exceeded the maximum captured output limit of {limitBytes} bytes.")
    {
        Command = command;
        LimitBytes = limitBytes;
    }
}

/// <summary>
/// Laravel's <c>Process</c> facade.
/// <para>
/// <b>Security:</b> Prefer the array overloads (<see cref="Run(IReadOnlyList{string}, Action{ProcessOutputType, string}?)"/>,
/// <see cref="Command(IReadOnlyList{string})"/>) for any command containing dynamic or user-controlled values:
/// they pass arguments directly via <see cref="ProcessStartInfo.ArgumentList"/> and never invoke a shell.
/// The single-string overloads invoke <c>/bin/sh -c</c> (or <c>cmd.exe /c</c> on Windows) solely for Laravel parity.
/// </para>
/// </summary>
public static class Process
{
    /// <summary>Default maximum captured output per stream (16 MiB).</summary>
    public const long DefaultMaxOutputBytes = 16 * 1024 * 1024;

    /// <summary>Default execution timeout (60 seconds, matching Symfony/Laravel).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Confirmation poll interval (20 ms) used after the direct child and its process group exit while checking
    /// whether both kernel pipes are drained (<c>FIONREAD == 0</c>), both pumps are parked in a pending read,
    /// and no output callback is running.
    /// </summary>
    internal static readonly TimeSpan PostExitDrainPollInterval = TimeSpan.FromMilliseconds(20);

    internal static readonly AsyncLocal<IProcessInterceptor?> ScopedInterceptor = new();
    internal static IProcessInterceptor? GlobalInterceptor;
    internal static readonly AsyncLocal<Action<ProcessOutputType, int>?> TestAfterReadBeforeAccounting = new();

    internal static IProcessInterceptor? CurrentInterceptor => ScopedInterceptor.Value ?? Volatile.Read(ref GlobalInterceptor);

    /// <summary>Creates a new pending process.</summary>
    public static PendingProcess NewPendingProcess() => new();

    /// <summary>Starts building a process using a shell command string (<c>/bin/sh -c</c>). Do not pass untrusted input.</summary>
    public static PendingProcess Command(string shellCommand) => new PendingProcess().Command(shellCommand);

    /// <summary>Starts building a process using an argument array (never invokes a shell).</summary>
    public static PendingProcess Command(IReadOnlyList<string> args) => new PendingProcess().Command(args);

    /// <summary>Starts building a process using an argument array (never invokes a shell).</summary>
    public static PendingProcess Command(params string[] args) => new PendingProcess().Command((IReadOnlyList<string>)args);

    /// <summary>Sets the working directory.</summary>
    public static PendingProcess Path(string path) => new PendingProcess().Path(path);

    /// <summary>Sets environment variables (inherits parent env unless <see cref="ClearEnvironment"/> is called).</summary>
    public static PendingProcess Env(IReadOnlyDictionary<string, string?> environment) => new PendingProcess().Env(environment);

    /// <summary>Clears inherited environment variables for the new process.</summary>
    public static PendingProcess ClearEnvironment() => new PendingProcess().ClearEnvironment();

    /// <summary>Provides standard input text.</summary>
    public static PendingProcess Input(string input) => new PendingProcess().Input(input);

    /// <summary>Sets the execution timeout in seconds.</summary>
    public static PendingProcess Timeout(double seconds) => new PendingProcess().Timeout(seconds);

    /// <summary>Sets the execution timeout.</summary>
    public static PendingProcess Timeout(TimeSpan timeout) => new PendingProcess().Timeout(timeout);

    /// <summary>Sets the idle timeout (max silence between output chunks) in seconds.</summary>
    public static PendingProcess IdleTimeout(double seconds) => new PendingProcess().IdleTimeout(seconds);

    /// <summary>Disables timeouts.</summary>
    public static PendingProcess Forever() => new PendingProcess().Forever();

    /// <summary>Suppresses forwarding output callbacks (quiet execution).</summary>
    public static PendingProcess Quietly() => new PendingProcess().Quietly();

    /// <summary>Sets the maximum captured bytes per output stream.</summary>
    public static PendingProcess MaxOutputBytes(long bytes) => new PendingProcess().MaxOutputBytes(bytes);

    /// <summary>Runs a shell command string (<c>/bin/sh -c</c>) synchronously. Prefer the array overload for dynamic input.</summary>
    public static ProcessResult Run(string shellCommand, Action<ProcessOutputType, string>? output = null)
        => Command(shellCommand).Run(output);

    /// <summary>Runs an argument array synchronously (never invokes a shell).</summary>
    public static ProcessResult Run(IReadOnlyList<string> args, Action<ProcessOutputType, string>? output = null)
        => Command(args).Run(output);

    /// <summary>Runs a shell command string (<c>/bin/sh -c</c>) asynchronously. Prefer the array overload for dynamic input.</summary>
    public static Task<ProcessResult> RunAsync(string shellCommand, Action<ProcessOutputType, string>? output = null, CancellationToken cancellationToken = default)
        => Command(shellCommand).RunAsync(output, cancellationToken);

    /// <summary>Runs an argument array asynchronously (never invokes a shell).</summary>
    public static Task<ProcessResult> RunAsync(IReadOnlyList<string> args, Action<ProcessOutputType, string>? output = null, CancellationToken cancellationToken = default)
        => Command(args).RunAsync(output, cancellationToken);

    /// <summary>Starts a shell command string (<c>/bin/sh -c</c>) in the background.</summary>
    public static InvokedProcess Start(string shellCommand, Action<ProcessOutputType, string>? output = null, CancellationToken cancellationToken = default)
        => Command(shellCommand).Start(output, cancellationToken);

    /// <summary>Starts an argument array in the background (never invokes a shell).</summary>
    public static InvokedProcess Start(IReadOnlyList<string> args, Action<ProcessOutputType, string>? output = null, CancellationToken cancellationToken = default)
        => Command(args).Start(output, cancellationToken);

    /// <summary>Builds a concurrent pool of processes.</summary>
    public static ProcessPool Pool(Action<ProcessPoolBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new ProcessPoolBuilder();
        configure(builder);
        return builder.Build();
    }

    /// <summary>Runs a pool of processes concurrently and returns their results keyed by name or index.</summary>
    public static Task<ProcessPoolResults> ConcurrentlyAsync(Action<ProcessPoolBuilder> configure, CancellationToken cancellationToken = default)
        => Pool(configure).RunAsync(cancellationToken);

    /// <summary>Builds and runs a pipeline of processes where each process's stdout feeds the next process's stdin.</summary>
    public static Task<ProcessResult> PipeAsync(Action<ProcessPipeBuilder> configure, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new ProcessPipeBuilder();
        configure(builder);
        return builder.RunAsync(cancellationToken);
    }

    internal static string FormatCommand(string? shellCommand, IReadOnlyList<string>? args)
    {
        if (shellCommand is not null)
            return shellCommand;
        if (args is null || args.Count == 0)
            return string.Empty;
        return string.Join(' ', args.Select(a => a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
    }

    internal static ProcessStartInfo CreateStartInfo(PendingProcess pending)
    {
        var info = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (pending.ShellCommand is { } cmd)
        {
            if (OperatingSystem.IsWindows())
            {
                info.FileName = "cmd.exe";
                info.ArgumentList.Add("/c");
                info.ArgumentList.Add(cmd);
            }
            else
            {
                info.FileName = "/bin/sh";
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add(cmd);
            }
        }
        else if (pending.Args is { Count: > 0 } args)
        {
            info.FileName = args[0];
            for (var i = 1; i < args.Count; i++)
                info.ArgumentList.Add(args[i]);
        }
        else
        {
            throw new InvalidOperationException("No command was specified for the process.");
        }

        if (pending.WorkingDirectory is { } wd)
            info.WorkingDirectory = wd;

        if (pending.EnvironmentCleared)
            info.Environment.Clear();

        foreach (var (key, value) in pending.EnvironmentVariables)
        {
            if (value is null)
                info.Environment.Remove(key);
            else
                info.Environment[key] = value;
        }

        return info;
    }

    internal static void SafeKillTree(System.Diagnostics.Process? proc, int processGroupId = 0)
    {
        if (processGroupId > 0)
            UnixProcessGroup.KillProcessGroup(processGroupId);
        if (proc is null)
            return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}

/// <summary>Output stream discriminator.</summary>
public enum ProcessOutputType
{
    /// <summary>Standard output.</summary>
    Out,

    /// <summary>Standard error.</summary>
    Err,
}

/// <summary>Configurable process builder matching Laravel's <c>PendingProcess</c>.</summary>
public sealed class PendingProcess
{
    internal string? ShellCommand { get; private set; }
    internal IReadOnlyList<string>? Args { get; private set; }
    internal string? WorkingDirectory { get; private set; }
    internal bool EnvironmentCleared { get; private set; }
    internal Dictionary<string, string?> EnvironmentVariables { get; } = new(StringComparer.Ordinal);
    internal string? InputText { get; private set; }
    internal TimeSpan? TimeoutDuration { get; private set; } = Process.DefaultTimeout;
    internal TimeSpan? IdleTimeoutDuration { get; private set; }
    internal bool IsQuiet { get; private set; }
    internal long MaxOutputLimit { get; private set; } = Process.DefaultMaxOutputBytes;
    internal Action<ProcessOutputType, string>? OutputCallback { get; private set; }

    /// <summary>Formatted command string for logs, errors and fake matching.</summary>
    public string CommandText => Process.FormatCommand(ShellCommand, Args);

    /// <summary>Whether this process uses a shell string command.</summary>
    public bool UsesShell => ShellCommand is not null;

    /// <summary>Sets a shell command string (<c>/bin/sh -c</c> on Unix). Do not pass untrusted input.</summary>
    public PendingProcess Command(string shellCommand)
    {
        ArgumentException.ThrowIfNullOrEmpty(shellCommand);
        ShellCommand = shellCommand;
        Args = null;
        return this;
    }

    /// <summary>Sets an argument array executed directly without a shell.</summary>
    public PendingProcess Command(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count == 0)
            throw new ArgumentException("Process argument list cannot be empty.", nameof(args));
        Args = args.ToArray();
        ShellCommand = null;
        return this;
    }

    /// <summary>Sets an argument array executed directly without a shell.</summary>
    public PendingProcess Command(params string[] args) => Command((IReadOnlyList<string>)args);

    /// <summary>Sets the working directory.</summary>
    public PendingProcess Path(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        WorkingDirectory = path;
        return this;
    }

    /// <summary>Sets or unsets (when null) environment variables.</summary>
    public PendingProcess Env(IReadOnlyDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        foreach (var (key, value) in environment)
            EnvironmentVariables[key] = value;
        return this;
    }

    /// <summary>Sets a single environment variable.</summary>
    public PendingProcess Env(string key, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        EnvironmentVariables[key] = value;
        return this;
    }

    /// <summary>Clears all inherited environment variables before applying <see cref="Env(IReadOnlyDictionary{string, string?})"/>.</summary>
    public PendingProcess ClearEnvironment()
    {
        EnvironmentCleared = true;
        return this;
    }

    /// <summary>Provides standard input text.</summary>
    public PendingProcess Input(string input)
    {
        InputText = input;
        return this;
    }

    /// <summary>Sets the timeout in seconds.</summary>
    public PendingProcess Timeout(double seconds)
    {
        if (seconds < 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Timeout cannot be negative.");
        TimeoutDuration = TimeSpan.FromSeconds(seconds);
        return this;
    }

    /// <summary>Sets the timeout.</summary>
    public PendingProcess Timeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout cannot be negative.");
        TimeoutDuration = timeout;
        return this;
    }

    /// <summary>Sets the idle timeout (maximum time without stdout/stderr output) in seconds.</summary>
    public PendingProcess IdleTimeout(double seconds)
    {
        if (seconds < 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Idle timeout cannot be negative.");
        IdleTimeoutDuration = TimeSpan.FromSeconds(seconds);
        return this;
    }

    /// <summary>Sets the idle timeout.</summary>
    public PendingProcess IdleTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Idle timeout cannot be negative.");
        IdleTimeoutDuration = timeout;
        return this;
    }

    /// <summary>Disables both total and idle timeouts.</summary>
    public PendingProcess Forever()
    {
        TimeoutDuration = null;
        IdleTimeoutDuration = null;
        return this;
    }

    /// <summary>Suppresses output callback invocation.</summary>
    public PendingProcess Quietly()
    {
        IsQuiet = true;
        return this;
    }

    /// <summary>Sets the maximum number of bytes captured per stream before killing the process tree.</summary>
    public PendingProcess MaxOutputBytes(long bytes)
    {
        if (bytes < 1)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Output limit must be positive.");
        MaxOutputLimit = bytes;
        return this;
    }

    /// <summary>Conditionally configures this process.</summary>
    public PendingProcess When(bool condition, Action<PendingProcess> configure)
    {
        if (condition)
            configure(this);
        return this;
    }

    /// <summary>Conditionally configures this process when <paramref name="condition"/> is false.</summary>
    public PendingProcess Unless(bool condition, Action<PendingProcess> configure)
        => When(!condition, configure);

    /// <summary>Runs the process synchronously.</summary>
    public ProcessResult Run(Action<ProcessOutputType, string>? output = null)
    {
        OutputCallback = IsQuiet ? null : output;
        if (Process.CurrentInterceptor is { } fake)
            return fake.RunAsync(this, default).GetAwaiter().GetResult();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return ExecuteSyncUnix();
        return ExecuteAsync(default).GetAwaiter().GetResult();
    }

    /// <summary>Runs the process asynchronously.</summary>
    public Task<ProcessResult> RunAsync(Action<ProcessOutputType, string>? output = null, CancellationToken cancellationToken = default)
    {
        OutputCallback = IsQuiet ? null : output;
        if (Process.CurrentInterceptor is { } fake)
            return fake.RunAsync(this, cancellationToken);
        return ExecuteAsync(cancellationToken);
    }

    /// <summary>Starts the process in the background.</summary>
    public InvokedProcess Start(Action<ProcessOutputType, string>? output = null, CancellationToken cancellationToken = default)
    {
        OutputCallback = IsQuiet ? null : output;
        if (Process.CurrentInterceptor is { } fake)
            return fake.Start(this, cancellationToken);
        return StartReal(cancellationToken);
    }

    private ProcessResult ExecuteSyncUnix()
    {
        var startInfo = Process.CreateStartInfo(this);
        if (OperatingSystem.IsMacOS())
        {
            using var spawned = UnixProcessGroup.SpawnOnMacOS(startInfo, CommandText, InputText is not null);
            if (spawned.SpawnFailureResult is { } failure)
                return failure;
            return UnixProcessGroup.RunSyncPollLoop(
                CommandText,
                spawned.Pid,
                dotNetProc: null,
                macProc: spawned,
                spawned.StandardOutput,
                spawned.StandardError,
                spawned.StandardInput,
                InputText,
                TimeoutDuration,
                IdleTimeoutDuration,
                MaxOutputLimit,
                OutputCallback);
        }

        var ownsGroup = false;
        if (OperatingSystem.IsLinux())
        {
            if (UnixProcessGroup.HasLinuxSetsid)
            {
                var targetFile = startInfo.FileName;
                var originalArgs = startInfo.ArgumentList.ToArray();
                startInfo.FileName = "/usr/bin/setsid";
                startInfo.ArgumentList.Clear();
                startInfo.ArgumentList.Add("--");
                startInfo.ArgumentList.Add(targetFile);
                foreach (var arg in originalArgs)
                    startInfo.ArgumentList.Add(arg);
                ownsGroup = true;
            }
            else
            {
                UnixProcessGroup.WarnSetsidMissingOnce();
            }
        }

        using var proc = new System.Diagnostics.Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start process \"{CommandText}\".");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 2 or 8 or 13)
        {
            var exitCode = ex.NativeErrorCode == 2 ? 127 : 126;
            var reason = ex.NativeErrorCode == 2 ? "No such file or directory" : "Permission denied";
            return new ProcessResult(CommandText, string.Empty, $"{startInfo.FileName}: {reason}\n", exitCode);
        }

        var pgid = ownsGroup ? proc.Id : 0;
        if (pgid > 0)
            UnixProcessGroup.RegisterLiveGroup(pgid);
        if (InputText is null)
        {
            try { proc.StandardInput.Close(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }

        return UnixProcessGroup.RunSyncPollLoop(
            CommandText,
            pgid,
            dotNetProc: proc,
            macProc: null,
            proc.StandardOutput,
            proc.StandardError,
            InputText is not null ? proc.StandardInput : null,
            InputText,
            TimeoutDuration,
            IdleTimeoutDuration,
            MaxOutputLimit,
            OutputCallback);
    }

    private async Task<ProcessResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        using var invoked = StartReal(cancellationToken);
        // Cancellation is already wired through StartReal -> MonitorAsync, so awaiting WaitAsync() without
        // short-circuiting ensures any in-progress output callback finishes before RunAsync throws (F4).
        return await invoked.WaitAsync().ConfigureAwait(false);
    }

    private InvokedProcess StartReal(CancellationToken cancellationToken)
    {
        var startInfo = Process.CreateStartInfo(this);
        if (OperatingSystem.IsMacOS())
        {
            var spawned = UnixProcessGroup.SpawnOnMacOS(startInfo, CommandText, InputText is not null);
            if (spawned.SpawnFailureResult is { } failure)
            {
                spawned.Dispose();
                return new InvokedProcess(failure, id: null);
            }
            return new InvokedProcess(spawned, CommandText, InputText, TimeoutDuration, IdleTimeoutDuration, MaxOutputLimit, OutputCallback, cancellationToken);
        }

        var ownsGroup = false;
        if (OperatingSystem.IsLinux())
        {
            if (UnixProcessGroup.HasLinuxSetsid)
            {
                var targetFile = startInfo.FileName;
                var originalArgs = startInfo.ArgumentList.ToArray();
                startInfo.FileName = "/usr/bin/setsid";
                startInfo.ArgumentList.Clear();
                startInfo.ArgumentList.Add("--");
                startInfo.ArgumentList.Add(targetFile);
                foreach (var arg in originalArgs)
                    startInfo.ArgumentList.Add(arg);
                ownsGroup = true;
            }
            else
            {
                UnixProcessGroup.WarnSetsidMissingOnce();
            }
        }

        var proc = new System.Diagnostics.Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start process \"{CommandText}\".");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 2 or 8 or 13)
        {
            proc.Dispose();
            var exitCode = ex.NativeErrorCode == 2 ? 127 : 126;
            var reason = ex.NativeErrorCode == 2 ? "No such file or directory" : "Permission denied";
            return new InvokedProcess(new ProcessResult(CommandText, string.Empty, $"{startInfo.FileName}: {reason}\n", exitCode), id: null);
        }

        var pgid = ownsGroup ? proc.Id : 0;
        if (pgid > 0)
            UnixProcessGroup.RegisterLiveGroup(pgid);
        return new InvokedProcess(proc, pgid, CommandText, InputText, TimeoutDuration, IdleTimeoutDuration, MaxOutputLimit, OutputCallback, cancellationToken);
    }
}

/// <summary>A running background process returned by <see cref="PendingProcess.Start"/>.</summary>
public sealed class InvokedProcess : IDisposable
{
    private readonly System.Diagnostics.Process? _process;
    private readonly UnixProcessGroup.MacSpawnedProcess? _macProcess;
    private readonly StreamReader? _stdoutReader;
    private readonly StreamReader? _stderrReader;
    private readonly int _processGroupId;
    private readonly string _command;
    private readonly TimeSpan? _timeout;
    private readonly TimeSpan? _idleTimeout;
    private readonly long _maxOutputBytes;
    private readonly Action<ProcessOutputType, string>? _callback;
    private readonly Lock _outLock = new();
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();
    private int _stdoutReadPos;
    private int _stderrReadPos;
    private long _stdoutBytes;
    private long _stderrBytes;
    private long _lastActivityTicks;
    private int _activeCallbacks;
    private Task<int>? _stdoutPendingRead;
    private Task<int>? _stderrPendingRead;
    private int _stdoutDone;
    private int _stderrDone;
    private int _groupExited;
    private int _snapshotTaken;
    internal bool TestSnapshotTaken => Volatile.Read(ref _snapshotTaken) != 0;
    private int _pauseForSnapshot;
    private int _outInReadPhase;
    private int _errInReadPhase;
    private TaskCompletionSource? _outReadSettled;
    private TaskCompletionSource? _errReadSettled;
    private readonly TaskCompletionSource _snapshotDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource? _snapshotCancelCts;
    private int _terminated;
    private long _postExitOutSnapshot = long.MaxValue;
    private long _postExitErrSnapshot = long.MaxValue;
    private long _postExitOutCap = long.MaxValue;
    private long _postExitErrCap = long.MaxValue;
    private Exception? _fatalError;
    private readonly Task<ProcessResult> _waitTask;
    private readonly CancellationTokenSource _internalCts;
    private CancellationTokenRegistration _externalReg;
    private bool _disposed;

    // For fakes
    internal InvokedProcess(ProcessResult fakeResult, int? id = 0)
    {
        _command = fakeResult.Command;
        Id = id;
        _stdout.Append(fakeResult.Output);
        _stderr.Append(fakeResult.ErrorOutput);
        _internalCts = new CancellationTokenSource();
        _waitTask = Task.FromResult(fakeResult);
    }

    internal InvokedProcess(
        UnixProcessGroup.MacSpawnedProcess spawned,
        string command,
        string? inputText,
        TimeSpan? timeout,
        TimeSpan? idleTimeout,
        long maxOutputBytes,
        Action<ProcessOutputType, string>? callback,
        CancellationToken cancellationToken)
    {
        _macProcess = spawned;
        _stdoutReader = spawned.StandardOutput;
        _stderrReader = spawned.StandardError;
        _processGroupId = spawned.Pid;
        _command = command;
        _timeout = timeout;
        _idleTimeout = idleTimeout;
        _maxOutputBytes = maxOutputBytes;
        _callback = callback;
        _lastActivityTicks = Stopwatch.GetTimestamp();
        _internalCts = new CancellationTokenSource();
        _snapshotCancelCts = CancellationTokenSource.CreateLinkedTokenSource(_internalCts.Token);
        Id = spawned.Pid;

        _externalReg = RegisterCancellation(cancellationToken);

        var outTask = PumpStreamAsync(spawned.StandardOutput, ProcessOutputType.Out);
        var errTask = PumpStreamAsync(spawned.StandardError, ProcessOutputType.Err);
        var inTask = inputText is not null && spawned.StandardInput is not null
            ? WriteInputAsync(spawned.StandardInput, inputText)
            : Task.CompletedTask;

        _waitTask = MonitorAsync(spawned.ExitCodeTask, outTask, errTask, inTask, cancellationToken);
    }

    internal InvokedProcess(
        System.Diagnostics.Process process,
        int processGroupId,
        string command,
        string? inputText,
        TimeSpan? timeout,
        TimeSpan? idleTimeout,
        long maxOutputBytes,
        Action<ProcessOutputType, string>? callback,
        CancellationToken cancellationToken)
    {
        _process = process;
        _stdoutReader = process.StandardOutput;
        _stderrReader = process.StandardError;
        _processGroupId = processGroupId;
        _command = command;
        _timeout = timeout;
        _idleTimeout = idleTimeout;
        _maxOutputBytes = maxOutputBytes;
        _callback = callback;
        _lastActivityTicks = Stopwatch.GetTimestamp();
        _internalCts = new CancellationTokenSource();
        _snapshotCancelCts = CancellationTokenSource.CreateLinkedTokenSource(_internalCts.Token);
        Id = process.Id;

        _externalReg = RegisterCancellation(cancellationToken);

        var outTask = PumpStreamAsync(process.StandardOutput, ProcessOutputType.Out);
        var errTask = PumpStreamAsync(process.StandardError, ProcessOutputType.Err);
        Task inTask;
        if (inputText is not null)
        {
            inTask = WriteInputAsync(process.StandardInput, inputText);
        }
        else
        {
            // Close stdin immediately so the child sees EOF and never inherits the host's stdin.
            try { process.StandardInput.Close(); } catch (IOException) { } catch (ObjectDisposedException) { }
            inTask = Task.CompletedTask;
        }

        _waitTask = MonitorAsync(WaitForDotNetExitAsync(process), outTask, errTask, inTask, cancellationToken);
    }

    private CancellationTokenRegistration RegisterCancellation(CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled)
        {
            return cancellationToken.Register(static state =>
            {
                var self = (InvokedProcess)state!;
                self.Terminate();
            }, this);
        }
        return default;
    }

    private async Task<int> WaitForDotNetExitAsync(System.Diagnostics.Process proc)
    {
        try
        {
            await proc.WaitForExitAsync(_internalCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        try { return proc.ExitCode; } catch (InvalidOperationException) { return -1; }
    }

    private void Terminate()
    {
        Volatile.Write(ref _terminated, 1);
        Process.SafeKillTree(_process, _processGroupId);
        ClosePipes();
    }

    /// <summary>The OS process ID (or 0 for a faked process).</summary>
    public int? Id { get; }

    /// <summary>Whether the process is still running.</summary>
    public bool Running => !_waitTask.IsCompleted;

    /// <summary>Standard output captured so far.</summary>
    public string Output
    {
        get { lock (_outLock) return _stdout.ToString(); }
    }

    /// <summary>Standard error captured so far.</summary>
    public string ErrorOutput
    {
        get { lock (_outLock) return _stderr.ToString(); }
    }

    /// <summary>New standard output since the last call to <see cref="LatestOutput"/>.</summary>
    public string LatestOutput
    {
        get
        {
            lock (_outLock)
            {
                if (_stdoutReadPos >= _stdout.Length)
                    return string.Empty;
                var chunk = _stdout.ToString(_stdoutReadPos, _stdout.Length - _stdoutReadPos);
                _stdoutReadPos = _stdout.Length;
                return chunk;
            }
        }
    }

    /// <summary>New standard error since the last call to <see cref="LatestErrorOutput"/>.</summary>
    public string LatestErrorOutput
    {
        get
        {
            lock (_outLock)
            {
                if (_stderrReadPos >= _stderr.Length)
                    return string.Empty;
                var chunk = _stderr.ToString(_stderrReadPos, _stderr.Length - _stderrReadPos);
                _stderrReadPos = _stderr.Length;
                return chunk;
            }
        }
    }

    /// <summary>Stops the process (killing the entire process tree / process group).</summary>
    public void Stop() => Terminate();

    /// <summary>Waits synchronously for the process to exit.</summary>
    public ProcessResult Wait() => WaitAsync().GetAwaiter().GetResult();

    /// <summary>Waits asynchronously for the process to exit.</summary>
    public Task<ProcessResult> WaitAsync(CancellationToken cancellationToken = default)
        => cancellationToken.CanBeCanceled ? _waitTask.WaitAsync(cancellationToken) : _waitTask;

    private async Task WriteInputAsync(StreamWriter stdin, string input)
    {
        try
        {
            await stdin.WriteAsync(input.AsMemory(), _internalCts.Token).ConfigureAwait(false);
            await stdin.FlushAsync(_internalCts.Token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Child closed stdin early; ignore as POSIX pipes do.
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            try { stdin.Close(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }
    }

    private void SetPendingRead(ProcessOutputType type, Task<int>? task)
    {
        if (type == ProcessOutputType.Out)
            Volatile.Write(ref _stdoutPendingRead, task);
        else
            Volatile.Write(ref _stderrPendingRead, task);
    }

    private void SetDone(ProcessOutputType type)
    {
        if (type == ProcessOutputType.Out)
            Volatile.Write(ref _stdoutDone, 1);
        else
            Volatile.Write(ref _stderrDone, 1);
    }

    private async Task PumpStreamAsync(StreamReader reader, ProcessOutputType type)
    {
        // Yield once so Start()/RunAsync() always return immediately and never run a blocking user callback
        // synchronously on the caller's thread if the child already wrote to the pipe before ReadAsync.
        await Task.Yield();

        // Read raw bytes directly from BaseStream with a stateful UTF-8 Decoder (matching sync RunSyncPollLoop):
        // - counts exact raw pipe bytes against FIONREAD / MaxOutputBytes (never inflated by U+FFFD re-encoding, H1);
        // - eliminates StreamReader's hidden internal char buffer between FIONREAD and the pump.
        Stream baseStream;
        try
        {
            baseStream = reader.BaseStream;
        }
        catch (ObjectDisposedException)
        {
            SetDone(type);
            return;
        }

        var byteBuf = new byte[4096];
        var charBuf = new char[Encoding.UTF8.GetMaxCharCount(byteBuf.Length + 4)];
        var decoder = Encoding.UTF8.GetDecoder();
        var flushed = false;
        var skipFlush = false;

        void FlushDecoder()
        {
            if (flushed)
                return;
            flushed = true;
            var tailChars = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuf, 0, flush: true);
            if (tailChars <= 0)
                return;
            var tailSpan = charBuf.AsSpan(0, tailChars);
            lock (_outLock)
            {
                if (type == ProcessOutputType.Out)
                    _stdout.Append(tailSpan);
                else
                    _stderr.Append(tailSpan);
            }
            if (_callback is not null && Volatile.Read(ref _terminated) == 0)
            {
                Interlocked.Increment(ref _activeCallbacks);
                try
                {
                    _callback(type, new string(tailSpan));
                    if (_idleTimeout is { } idle && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivityTicks)) >= idle)
                    {
                        Interlocked.CompareExchange(ref _fatalError, new ProcessTimedOutException(_command, idle, isIdleTimeout: true), null);
                        Terminate();
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _fatalError, ex, null);
                    Terminate();
                }
                finally
                {
                    Interlocked.Decrement(ref _activeCallbacks);
                }
            }
        }

        void ClearReadPhaseLocked()
        {
            if (type == ProcessOutputType.Out)
            {
                _outInReadPhase = 0;
                _outReadSettled?.TrySetResult();
            }
            else
            {
                _errInReadPhase = 0;
                _errReadSettled?.TrySetResult();
            }
        }

        try
        {
            while (true)
            {
                CancellationToken readToken;
                var waitForSnapshot = false;
                lock (_outLock)
                {
                    if (_pauseForSnapshot != 0)
                    {
                        waitForSnapshot = true;
                        readToken = default;
                    }
                    else
                    {
                        readToken = _snapshotTaken == 0
                            ? (_snapshotCancelCts?.Token ?? _internalCts.Token)
                            : _internalCts.Token;
                        if (type == ProcessOutputType.Out)
                            _outInReadPhase = 1;
                        else
                            _errInReadPhase = 1;
                    }
                }
                if (waitForSnapshot)
                {
                    await _snapshotDone.Task.WaitAsync(_internalCts.Token).ConfigureAwait(false);
                    continue;
                }

                int rawRead;
                try
                {
                    var vt = baseStream.ReadAsync(byteBuf.AsMemory(), readToken);
                    if (vt.IsCompleted)
                    {
                        rawRead = await vt.ConfigureAwait(false);
                    }
                    else
                    {
                        var pending = vt.AsTask();
                        SetPendingRead(type, pending);
                        try
                        {
                            rawRead = await pending.ConfigureAwait(false);
                        }
                        finally
                        {
                            SetPendingRead(type, null);
                        }
                    }
                }
                catch (OperationCanceledException) when (!_internalCts.IsCancellationRequested && Volatile.Read(ref _pauseForSnapshot) != 0)
                {
                    lock (_outLock)
                        ClearReadPhaseLocked();
                    await _snapshotDone.Task.WaitAsync(_internalCts.Token).ConfigureAwait(false);
                    continue;
                }
                if (rawRead == 0)
                {
                    lock (_outLock)
                        ClearReadPhaseLocked();
                    FlushDecoder();
                    break;
                }

                // Optional internal test hook for deterministic interleaving between read completion and accounting.
                Process.TestAfterReadBeforeAccounting.Value?.Invoke(type, rawRead);

                // Record output activity BEFORE invoking the callback, matching Symfony's idle-timeout semantics (F3).
                Interlocked.Exchange(ref _lastActivityTicks, Stopwatch.GetTimestamp());
                // Classify raw pipe bytes BEFORE decoding (J1/J2):
                // - Any read taking accepted bytes past MaxOutputBytes raises ProcessOutputLimitException, always,
                //   whether classified as owed or detached (J1). Never append beyond MaxOutputBytes.
                // - Once the exit snapshot is taken (with both pumps settled out of ReadAsync), any read crossing
                //   _postExit*Snapshot decodes/delivers only the owed prefix up to the snapshot boundary and closes
                //   only this stream (J2/I3).
                var decodeCount = rawRead;
                var limitExceeded = false;
                var closeDetachedAfterChunk = false;
                lock (_outLock)
                {
                    if (type == ProcessOutputType.Out)
                    {
                        var before = _stdoutBytes;
                        var after = before + rawRead;
                        _stdoutBytes = after;
                        if (after > _maxOutputBytes)
                        {
                            limitExceeded = true;
                            decodeCount = 0;
                        }
                        else if (after > _postExitOutSnapshot)
                        {
                            var owedInChunk = _postExitOutSnapshot > before ? (int)(_postExitOutSnapshot - before) : 0;
                            decodeCount = Math.Min(rawRead, owedInChunk);
                            closeDetachedAfterChunk = true;
                        }
                    }
                    else
                    {
                        var before = _stderrBytes;
                        var after = before + rawRead;
                        _stderrBytes = after;
                        if (after > _maxOutputBytes)
                        {
                            limitExceeded = true;
                            decodeCount = 0;
                        }
                        else if (after > _postExitErrSnapshot)
                        {
                            var owedInChunk = _postExitErrSnapshot > before ? (int)(_postExitErrSnapshot - before) : 0;
                            decodeCount = Math.Min(rawRead, owedInChunk);
                            closeDetachedAfterChunk = true;
                        }
                    }
                    ClearReadPhaseLocked();
                }
                if (limitExceeded)
                {
                    skipFlush = true;
                    Interlocked.CompareExchange(ref _fatalError, new ProcessOutputLimitException(_command, _maxOutputBytes), null);
                    Terminate();
                    break;
                }
                if (decodeCount > 0)
                {
                    var charCount = decoder.GetChars(byteBuf, 0, decodeCount, charBuf, 0, flush: false);
                    var span = charBuf.AsSpan(0, charCount);
                    if (charCount > 0)
                    {
                        lock (_outLock)
                        {
                            if (type == ProcessOutputType.Out)
                                _stdout.Append(span);
                            else
                                _stderr.Append(span);
                        }
                        // Skip callbacks only when the process was terminated (timeout/cancel/limit/throwing callback),
                        // never on a normal post-exit drain close (G5).
                        if (_callback is not null && Volatile.Read(ref _terminated) == 0)
                        {
                            Interlocked.Increment(ref _activeCallbacks);
                            var idleExceeded = false;
                            try
                            {
                                _callback(type, new string(span));
                                if (_idleTimeout is { } idle && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivityTicks)) >= idle)
                                {
                                    Interlocked.CompareExchange(ref _fatalError, new ProcessTimedOutException(_command, idle, isIdleTimeout: true), null);
                                    Terminate();
                                    idleExceeded = true;
                                }
                            }
                            catch (Exception ex)
                            {
                                // Surface callback exceptions immediately and terminate the process (F5).
                                Interlocked.CompareExchange(ref _fatalError, ex, null);
                                Terminate();
                                break;
                            }
                            finally
                            {
                                Interlocked.Decrement(ref _activeCallbacks);
                            }
                            if (idleExceeded)
                                break;
                        }
                    }
                }
                if (closeDetachedAfterChunk)
                {
                    // Close only the offending stream so its sibling finishes its own snapshot and decoder flush (I3).
                    if (Volatile.Read(ref _terminated) == 0)
                        FlushDecoder();
                    skipFlush = true;
                    CloseStream(type);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!skipFlush && Volatile.Read(ref _terminated) == 0)
                FlushDecoder();
        }
        catch (ObjectDisposedException)
        {
            if (!skipFlush && Volatile.Read(ref _terminated) == 0)
                FlushDecoder();
        }
        catch (IOException)
        {
        }
        finally
        {
            lock (_outLock)
                ClearReadPhaseLocked();
            SetPendingRead(type, null);
            SetDone(type);
        }
    }

    private async Task<ProcessResult> MonitorAsync(Task<int> exitTask, Task outTask, Task errTask, Task inTask, CancellationToken externalCt)
    {
        var started = Stopwatch.GetTimestamp();
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(_internalCts.Token);

        Task? watchdog = null;
        if (_timeout is not null || _idleTimeout is not null)
            watchdog = WatchTimeoutsAsync(started, pollCts.Token);

        var pipesTask = Task.WhenAll(outTask, errTask, inTask);
        int exitCode = -1;
        try
        {
            // Wait for the direct child to exit, or for timeout/cancellation/output-limit/callback-exception to fire.
            try
            {
                exitCode = await exitTask.WaitAsync(_internalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (_internalCts.IsCancellationRequested)
            {
                // Timeout, cancellation, output limit, or throwing callback fired: Terminate() already killed the group
                // and closed pipes. Wait for any in-progress callback to finish so no callback runs after return (F4).
                await WaitForPumpsAfterCloseAsync(outTask, errTask, inTask).ConfigureAwait(false);
            }
            else if (_processGroupId > 0 && UnixProcessGroup.IsProcessGroupAlive(_processGroupId))
            {
                // A grandchild in OUR process group is still alive (e.g. backgrounded child holding stdout open).
                // Keep watching timeouts while our group is alive; once our group is empty, stop timeouts (F2)
                // and drain buffered pipe data until FIONREAD == 0 and both pumps are parked (F1).
                while (!_internalCts.IsCancellationRequested && !pipesTask.IsCompleted)
                {
                    if (!UnixProcessGroup.IsProcessGroupAlive(_processGroupId))
                    {
                        Volatile.Write(ref _groupExited, 1);
                        await DrainPipesUntilDrainedAsync(pipesTask, outTask, errTask, inTask).ConfigureAwait(false);
                        break;
                    }
                    try { await pipesTask.WaitAsync(TimeSpan.FromMilliseconds(25), _internalCts.Token).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                    catch (OperationCanceledException) { break; }
                }

                if (_internalCts.IsCancellationRequested)
                    await WaitForPumpsAfterCloseAsync(outTask, errTask, inTask).ConfigureAwait(false);
            }
            else
            {
                // Direct child exited and our process group is empty: disable total timeout so a process that
                // already exited 0 is never reported as timed out (F2), while keeping idle timeout active during
                // callback execution (F3), then drain until both kernel pipes are empty and both pumps are parked (F1).
                Volatile.Write(ref _groupExited, 1);
                await DrainPipesUntilDrainedAsync(pipesTask, outTask, errTask, inTask).ConfigureAwait(false);
            }
        }
        finally
        {
            if (_processGroupId > 0)
                UnixProcessGroup.UnregisterLiveGroup(_processGroupId);
            pollCts.Cancel();
            if (watchdog is not null)
            {
                try { await watchdog.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            // Release external cancellation registration and redirected pipe readers as soon as monitoring ends,
            // including for a finished background InvokedProcess handle (I1).
            _externalReg.Dispose();
            _snapshotCancelCts?.Dispose();
            DisposeStreamReaders();
        }

        var fatal = Volatile.Read(ref _fatalError);
        if (fatal is not null)
            ExceptionDispatchInfo.Capture(fatal).Throw();
        if (externalCt.IsCancellationRequested)
            externalCt.ThrowIfCancellationRequested();

        return new ProcessResult(_command, Output, ErrorOutput, exitCode);
    }

    private bool TryGetDrainedSnapshot(out Task<int>? outPending, out Task<int>? errPending)
    {
        outPending = null;
        errPending = null;

        if (Volatile.Read(ref _activeCallbacks) != 0)
            return false;

        if (Volatile.Read(ref _stdoutDone) == 0)
        {
            var pending = Volatile.Read(ref _stdoutPendingRead);
            if (pending is null || pending.IsCompleted)
                return false;
            if (UnixProcessGroup.GetUnreadPipeBytes(_stdoutReader) > 0)
                return false;
            outPending = pending;
        }

        if (Volatile.Read(ref _stderrDone) == 0)
        {
            var pending = Volatile.Read(ref _stderrPendingRead);
            if (pending is null || pending.IsCompleted)
                return false;
            if (UnixProcessGroup.GetUnreadPipeBytes(_stderrReader) > 0)
                return false;
            errPending = pending;
        }

        return true;
    }

    private async Task DrainPipesUntilDrainedAsync(Task pipesTask, Task outTask, Task errTask, Task inTask)
    {
        if (pipesTask.IsCompleted)
            return;

        // Pause new reads and settle any in-flight pre-snapshot reads before sampling FIONREAD so
        // _stdoutBytes/_stderrBytes + FIONREAD is exact (neither missing an uncounted completed read nor
        // double-counting an unread one) without holding _outLock across awaits or callbacks (J1/J2).
        const long inFlightMargin = 4 * 1024;
        Task? waitOut = null;
        Task? waitErr = null;
        lock (_outLock)
        {
            _pauseForSnapshot = 1;
            if (Volatile.Read(ref _stdoutDone) == 0 && _outInReadPhase != 0)
            {
                _outReadSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitOut = _outReadSettled.Task;
            }
            if (Volatile.Read(ref _stderrDone) == 0 && _errInReadPhase != 0)
            {
                _errReadSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitErr = _errReadSettled.Task;
            }
        }
        try { _snapshotCancelCts?.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            if (waitOut is not null)
            {
                try { await waitOut.WaitAsync(_internalCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            if (waitErr is not null)
            {
                try { await waitErr.WaitAsync(_internalCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            lock (_outLock)
            {
                var outUnreadAtExit = Volatile.Read(ref _stdoutDone) == 0 ? UnixProcessGroup.GetUnreadPipeBytes(_stdoutReader) : 0;
                var errUnreadAtExit = Volatile.Read(ref _stderrDone) == 0 ? UnixProcessGroup.GetUnreadPipeBytes(_stderrReader) : 0;
                var outSnap = _stdoutBytes + outUnreadAtExit;
                var errSnap = _stderrBytes + errUnreadAtExit;
                _postExitOutSnapshot = outSnap;
                _postExitErrSnapshot = errSnap;
                _postExitOutCap = outSnap + inFlightMargin;
                _postExitErrCap = errSnap + inFlightMargin;
                Volatile.Write(ref _snapshotTaken, 1);
                _pauseForSnapshot = 0;
                _snapshotDone.TrySetResult();
            }
        }

        var wasDrained = false;
        long firstDrainedTicks = 0;
        Task<int>? prevOutPending = null;
        Task<int>? prevErrPending = null;
        var postFirstDrainCap = TimeSpan.FromMilliseconds(100);

        while (!_internalCts.IsCancellationRequested && !pipesTask.IsCompleted)
        {
            long curOutBytes, curErrBytes, curOutCap, curErrCap;
            lock (_outLock)
            {
                curOutBytes = _stdoutBytes;
                curErrBytes = _stderrBytes;
                curOutCap = _postExitOutCap;
                curErrCap = _postExitErrCap;
            }
            if (Volatile.Read(ref _stdoutDone) == 0 && curOutBytes > curOutCap)
            {
                // Consumed past all stdout bytes buffered at group exit: close only stdout so stderr finishes (I3).
                CloseStream(ProcessOutputType.Out);
            }
            if (Volatile.Read(ref _stderrDone) == 0 && curErrBytes > curErrCap)
            {
                // Consumed past all stderr bytes buffered at group exit: close only stderr so stdout finishes (I3).
                CloseStream(ProcessOutputType.Err);
            }

            if (TryGetDrainedSnapshot(out var outPending, out var errPending))
            {
                if (firstDrainedTicks == 0)
                    firstDrainedTicks = Stopwatch.GetTimestamp();

                if (wasDrained && ReferenceEquals(outPending, prevOutPending) && ReferenceEquals(errPending, prevErrPending))
                {
                    // Both kernel pipes reported FIONREAD == 0, both pumps remained parked in the exact same
                    // incomplete reads, and no callbacks ran across two consecutive polls: close pipes now.
                    ClosePipes();
                    break;
                }
                wasDrained = true;
                prevOutPending = outPending;
                prevErrPending = errPending;
            }
            else
            {
                wasDrained = false;
                prevOutPending = null;
                prevErrPending = null;
            }

            if (firstDrainedTicks != 0
                && Volatile.Read(ref _activeCallbacks) == 0
                && Stopwatch.GetElapsedTime(firstDrainedTicks) >= postFirstDrainCap)
            {
                // Both pipes already reached FIONREAD == 0 after group exit, yet an escaped writer (e.g. every 5 ms)
                // keeps sending bytes before a second consecutive quiet poll can complete: close now (G3).
                ClosePipes();
                break;
            }

            try
            {
                await pipesTask.WaitAsync(Process.PostExitDrainPollInterval, _internalCts.Token).ConfigureAwait(false);
                break;
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
                ClosePipes();
                break;
            }
        }

        if (_internalCts.IsCancellationRequested)
            await WaitForPumpsAfterCloseAsync(outTask, errTask, inTask).ConfigureAwait(false);
    }

    private static async Task WaitForPumpsAfterCloseAsync(Task outTask, Task errTask, Task inTask)
    {
        // Pipes are already closed and _internalCts is cancelled, so reads unblock promptly; waiting for
        // outTask/errTask guarantees any in-progress output callback finishes before RunAsync returns/throws (F4).
        try { await Task.WhenAll(outTask, errTask).ConfigureAwait(false); } catch { }
        if (!inTask.IsCompleted)
        {
            try { await inTask.WaitAsync(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false); } catch { }
        }
    }

    private void CloseStream(ProcessOutputType type)
    {
        if (type == ProcessOutputType.Out)
        {
            try { _macProcess?.StandardOutput.Dispose(); } catch { }
            try { _process?.StandardOutput.Dispose(); } catch { }
        }
        else
        {
            try { _macProcess?.StandardError.Dispose(); } catch { }
            try { _process?.StandardError.Dispose(); } catch { }
        }
    }

    private void DisposeStreamReaders()
    {
        try { _macProcess?.StandardInput?.Dispose(); } catch { }
        try { _macProcess?.StandardOutput.Dispose(); } catch { }
        try { _macProcess?.StandardError.Dispose(); } catch { }
        try { _process?.StandardInput.Dispose(); } catch { }
        try { _process?.StandardOutput.Dispose(); } catch { }
        try { _process?.StandardError.Dispose(); } catch { }
    }

    private void ClosePipes()
    {
        try { _internalCts.Cancel(); } catch (ObjectDisposedException) { }
        DisposeStreamReaders();
    }

    private async Task WatchTimeoutsAsync(long started, CancellationToken ct)
    {
        var pollInterval = TimeSpan.FromMilliseconds(25);
        while (!ct.IsCancellationRequested)
        {
            if (_timeout is { } total && Stopwatch.GetElapsedTime(started) >= total)
            {
                if (Volatile.Read(ref _groupExited) != 0)
                {
                    // Never cut off snapshotted post-exit bytes at Timeout (H2); only close once both streams
                    // have finished draining their exit snapshot and an escaped writer is still keeping pipes open.
                    long outSnap, errSnap, curOut, curErr;
                    lock (_outLock)
                    {
                        outSnap = _postExitOutSnapshot;
                        errSnap = _postExitErrSnapshot;
                        curOut = _stdoutBytes;
                        curErr = _stderrBytes;
                    }
                    var outSatisfied = Volatile.Read(ref _stdoutDone) != 0 || curOut >= outSnap;
                    var errSatisfied = Volatile.Read(ref _stderrDone) != 0 || curErr >= errSnap;
                    if (outSatisfied && errSatisfied && Volatile.Read(ref _activeCallbacks) == 0)
                    {
                        ClosePipes();
                        return;
                    }
                }
                else
                {
                    Interlocked.CompareExchange(ref _fatalError, new ProcessTimedOutException(_command, total, isIdleTimeout: false), null);
                    Terminate();
                    return;
                }
            }
            if (_idleTimeout is { } idle && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivityTicks)) >= idle)
            {
                Interlocked.CompareExchange(ref _fatalError, new ProcessTimedOutException(_command, idle, isIdleTimeout: true), null);
                Terminate();
                return;
            }
            await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _externalReg.Dispose();
        _macProcess?.Dispose();
        _process?.Dispose();
        _internalCts.Dispose();
    }
}

/// <summary>The completed result of a process execution.</summary>
public sealed class ProcessResult
{
    /// <summary>Creates a process result.</summary>
    public ProcessResult(string command, string output, string errorOutput, int exitCode)
    {
        Command = command;
        Output = output;
        ErrorOutput = errorOutput;
        ExitCode = exitCode;
    }

    /// <summary>The formatted command line.</summary>
    public string Command { get; }

    /// <summary>Captured standard output.</summary>
    public string Output { get; }

    /// <summary>Captured standard error.</summary>
    public string ErrorOutput { get; }

    /// <summary>The exit code.</summary>
    public int ExitCode { get; }

    /// <summary>True when <see cref="ExitCode"/> is 0.</summary>
    public bool Successful => ExitCode == 0;

    /// <summary>True when <see cref="ExitCode"/> is non-zero.</summary>
    public bool Failed => ExitCode != 0;

    /// <summary>Whether stdout contains <paramref name="needle"/>.</summary>
    public bool SeeInOutput(string needle) => Output.Contains(needle, StringComparison.Ordinal);

    /// <summary>Whether stderr contains <paramref name="needle"/>.</summary>
    public bool SeeInErrorOutput(string needle) => ErrorOutput.Contains(needle, StringComparison.Ordinal);

    /// <summary>Throws <see cref="ProcessFailedException"/> if the process failed.</summary>
    public ProcessResult Throw(Action<ProcessResult, ProcessFailedException>? callback = null)
    {
        if (Failed)
        {
            var ex = new ProcessFailedException(this);
            callback?.Invoke(this, ex);
            throw ex;
        }
        return this;
    }

    /// <summary>Throws <see cref="ProcessFailedException"/> if the process failed and <paramref name="condition"/> is true.</summary>
    public ProcessResult ThrowIf(bool condition, Action<ProcessResult, ProcessFailedException>? callback = null)
        => condition ? Throw(callback) : this;
}

/// <summary>Builder for <see cref="Process.Pool"/>.</summary>
public sealed class ProcessPoolBuilder
{
    private readonly List<(string Key, PendingProcess Process)> _entries = [];
    private int _index;

    /// <summary>Adds a named process to the pool.</summary>
    public PendingProcess As(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var pending = new PendingProcess();
        _entries.Add((name, pending));
        return pending;
    }

    /// <summary>Adds an unnamed process to the pool with a shell command string (<c>/bin/sh -c</c>).</summary>
    public PendingProcess Command(string shellCommand) => Next().Command(shellCommand);

    /// <summary>Adds an unnamed process to the pool with an argument array (no shell).</summary>
    public PendingProcess Command(IReadOnlyList<string> args) => Next().Command(args);

    /// <summary>Adds an unnamed process to the pool with an argument array (no shell).</summary>
    public PendingProcess Command(params string[] args) => Next().Command(args);

    private PendingProcess Next()
    {
        var pending = new PendingProcess();
        _entries.Add(((_index++).ToString(System.Globalization.CultureInfo.InvariantCulture), pending));
        return pending;
    }

    internal ProcessPool Build() => new(_entries);
}

/// <summary>A pool of processes that run concurrently.</summary>
public sealed class ProcessPool
{
    private readonly List<(string Key, PendingProcess Process)> _entries;

    internal ProcessPool(List<(string Key, PendingProcess Process)> entries) => _entries = entries;

    /// <summary>Runs all pooled processes concurrently and returns their results. If any member throws (e.g. timeout), remaining members are cancelled and killed promptly.</summary>
    public async Task<ProcessPoolResults> RunAsync(CancellationToken cancellationToken = default)
    {
        using var poolCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = _entries.Select(async e =>
        {
            try
            {
                var result = await e.Process.RunAsync(cancellationToken: poolCts.Token).ConfigureAwait(false);
                return (e.Key, Result: result);
            }
            catch
            {
                try { poolCts.Cancel(); } catch (ObjectDisposedException) { }
                throw;
            }
        }).ToArray();

        var completed = await Task.WhenAll(tasks).ConfigureAwait(false);
        var dict = new Dictionary<string, ProcessResult>(completed.Length, StringComparer.Ordinal);
        foreach (var (key, result) in completed)
            dict[key] = result;
        return new ProcessPoolResults(dict);
    }

    /// <summary>Runs all pooled processes concurrently and blocks until completion.</summary>
    public ProcessPoolResults Run() => RunAsync().GetAwaiter().GetResult();

    /// <summary>Starts all pooled processes in the background.</summary>
    public IReadOnlyDictionary<string, InvokedProcess> Start(CancellationToken cancellationToken = default)
    {
        var dict = new Dictionary<string, InvokedProcess>(_entries.Count, StringComparer.Ordinal);
        foreach (var (key, proc) in _entries)
            dict[key] = proc.Start(cancellationToken: cancellationToken);
        return dict;
    }
}

/// <summary>Results returned by <see cref="ProcessPool.RunAsync"/>.</summary>
public sealed class ProcessPoolResults
{
    private readonly Dictionary<string, ProcessResult> _results;

    internal ProcessPoolResults(Dictionary<string, ProcessResult> results) => _results = results;

    /// <summary>Gets a result by pool name or index string.</summary>
    public ProcessResult this[string key] => _results[key];

    /// <summary>Gets a result by numeric index string.</summary>
    public ProcessResult this[int index] => _results[index.ToString(System.Globalization.CultureInfo.InvariantCulture)];

    /// <summary>All results keyed by name or index.</summary>
    public IReadOnlyDictionary<string, ProcessResult> All => _results;

    /// <summary>Whether every process succeeded.</summary>
    public bool Successful => _results.Values.All(r => r.Successful);

    /// <summary>Whether any process failed.</summary>
    public bool Failed => _results.Values.Any(r => r.Failed);
}

/// <summary>Builder for <see cref="Process.PipeAsync"/>.</summary>
public sealed class ProcessPipeBuilder
{
    private readonly List<PendingProcess> _steps = [];

    /// <summary>Adds a step with a shell command string (<c>/bin/sh -c</c>).</summary>
    public PendingProcess Command(string shellCommand)
    {
        var p = new PendingProcess().Command(shellCommand);
        _steps.Add(p);
        return p;
    }

    /// <summary>Adds a step with an argument array (no shell).</summary>
    public PendingProcess Command(IReadOnlyList<string> args)
    {
        var p = new PendingProcess().Command(args);
        _steps.Add(p);
        return p;
    }

    /// <summary>Adds a step with an argument array (no shell).</summary>
    public PendingProcess Command(params string[] args) => Command((IReadOnlyList<string>)args);

    internal async Task<ProcessResult> RunAsync(CancellationToken cancellationToken)
    {
        if (_steps.Count == 0)
            throw new InvalidOperationException("A process pipe requires at least one command.");
        string? previousOutput = null;
        ProcessResult? last = null;
        foreach (var step in _steps)
        {
            if (previousOutput is not null)
                step.Input(previousOutput);
            last = await step.RunAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (last.Failed)
                return last;
            previousOutput = last.Output;
        }
        return last!;
    }
}
