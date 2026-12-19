using System.Diagnostics;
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
    /// Post-exit pipe idle drain window (200 ms). After the direct child exits and its process group is empty,
    /// stdout and stderr continue draining until EOF as long as data keeps arriving or an output callback is
    /// actively running; pipes are only closed early if both streams remain completely idle for this duration
    /// (for example, when an escaped <c>setsid</c> descendant keeps a pipe open without writing).
    /// </summary>
    public static readonly TimeSpan PostExitIdleDrainWindow = TimeSpan.FromMilliseconds(200);

    internal static readonly AsyncLocal<IProcessInterceptor?> ScopedInterceptor = new();
    internal static IProcessInterceptor? GlobalInterceptor;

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
        => RunAsync(output).GetAwaiter().GetResult();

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

    private async Task<ProcessResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        var invoked = StartReal(cancellationToken);
        return await invoked.WaitAsync(cancellationToken).ConfigureAwait(false);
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
    private Exception? _fatalError;
    private readonly Task<ProcessResult> _waitTask;
    private readonly CancellationTokenSource _internalCts;
    private readonly CancellationTokenRegistration _externalReg;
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
        _processGroupId = spawned.Pid;
        _command = command;
        _timeout = timeout;
        _idleTimeout = idleTimeout;
        _maxOutputBytes = maxOutputBytes;
        _callback = callback;
        _lastActivityTicks = Stopwatch.GetTimestamp();
        _internalCts = new CancellationTokenSource();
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
        _processGroupId = processGroupId;
        _command = command;
        _timeout = timeout;
        _idleTimeout = idleTimeout;
        _maxOutputBytes = maxOutputBytes;
        _callback = callback;
        _lastActivityTicks = Stopwatch.GetTimestamp();
        _internalCts = new CancellationTokenSource();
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
        Process.SafeKillTree(_process, _processGroupId);
        try { _internalCts.Cancel(); } catch (ObjectDisposedException) { }
        // Close pipe handles so any blocked synchronous ReadAsync on a grandchild's inherited pipe unblocks promptly.
        try { _macProcess?.StandardOutput.Dispose(); } catch { }
        try { _macProcess?.StandardError.Dispose(); } catch { }
        try { _process?.StandardOutput.Dispose(); } catch { }
        try { _process?.StandardError.Dispose(); } catch { }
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

    private async Task PumpStreamAsync(StreamReader reader, ProcessOutputType type)
    {
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), _internalCts.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                Interlocked.Exchange(ref _lastActivityTicks, Stopwatch.GetTimestamp());
                var span = buffer.AsSpan(0, read);
                var bytes = Encoding.UTF8.GetByteCount(span);
                var limitExceeded = false;
                lock (_outLock)
                {
                    if (type == ProcessOutputType.Out)
                    {
                        _stdoutBytes += bytes;
                        if (_stdoutBytes > _maxOutputBytes)
                            limitExceeded = true;
                        else
                            _stdout.Append(span);
                    }
                    else
                    {
                        _stderrBytes += bytes;
                        if (_stderrBytes > _maxOutputBytes)
                            limitExceeded = true;
                        else
                            _stderr.Append(span);
                    }
                }
                if (limitExceeded)
                {
                    Interlocked.CompareExchange(ref _fatalError, new ProcessOutputLimitException(_command, _maxOutputBytes), null);
                    Terminate();
                    break;
                }
                if (_callback is not null)
                {
                    Interlocked.Increment(ref _activeCallbacks);
                    try
                    {
                        _callback(type, new string(span));
                    }
                    finally
                    {
                        // Refresh activity before decrementing so the post-exit idle check never observes
                        // _activeCallbacks == 0 with a pre-callback timestamp.
                        Interlocked.Exchange(ref _lastActivityTicks, Stopwatch.GetTimestamp());
                        Interlocked.Decrement(ref _activeCallbacks);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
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
            // Wait for the direct child to exit, or for timeout/cancellation/output-limit to fire.
            try
            {
                exitCode = await exitTask.WaitAsync(_internalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (_internalCts.IsCancellationRequested)
            {
                // Hard timeout/cancellation bound (N2): Terminate() already killed the group and closed pipes.
                // Never block on an escaped descendant holding stdout/stderr open.
                try { await pipesTask.WaitAsync(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false); } catch { }
            }
            else if (_processGroupId > 0 && UnixProcessGroup.IsProcessGroupAlive(_processGroupId))
            {
                // A grandchild in OUR process group is still alive (e.g. backgrounded child holding stdout open).
                // Keep watching timeouts while our group is alive; if every descendant later leaves our process group
                // (e.g. via setsid()), keep draining until EOF or idle (N2).
                while (!_internalCts.IsCancellationRequested && !pipesTask.IsCompleted)
                {
                    if (!UnixProcessGroup.IsProcessGroupAlive(_processGroupId))
                    {
                        await DrainPipesUntilEofOrIdleAsync(pipesTask).ConfigureAwait(false);
                        break;
                    }
                    try { await pipesTask.WaitAsync(TimeSpan.FromMilliseconds(25), _internalCts.Token).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                    catch (OperationCanceledException) { break; }
                }
            }
            else
            {
                // Direct child exited and our process group is empty (normal exit, or an escaped setsid descendant).
                // Keep draining both pipes until EOF; only close early if both streams stay completely idle for
                // Process.PostExitIdleDrainWindow so slow callbacks never lose data while escaped descendants
                // cannot hold the call open indefinitely (N2).
                await DrainPipesUntilEofOrIdleAsync(pipesTask).ConfigureAwait(false);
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
        }

        var fatal = Volatile.Read(ref _fatalError);
        if (fatal is not null)
            throw fatal;
        if (externalCt.IsCancellationRequested)
            externalCt.ThrowIfCancellationRequested();

        return new ProcessResult(_command, Output, ErrorOutput, exitCode);
    }

    private async Task DrainPipesUntilEofOrIdleAsync(Task pipesTask)
    {
        if (pipesTask.IsCompleted)
        {
            if (!_internalCts.IsCancellationRequested)
                await pipesTask.ConfigureAwait(false);
            return;
        }

        var drainStarted = Stopwatch.GetTimestamp();
        var pollInterval = TimeSpan.FromMilliseconds(20);

        while (!_internalCts.IsCancellationRequested && !pipesTask.IsCompleted)
        {
            if (Volatile.Read(ref _activeCallbacks) == 0)
            {
                var lastActivity = Interlocked.Read(ref _lastActivityTicks);
                var idleSince = lastActivity > drainStarted ? lastActivity : drainStarted;
                if (Stopwatch.GetElapsedTime(idleSince) >= Process.PostExitIdleDrainWindow)
                {
                    ClosePipes();
                    break;
                }
            }

            try
            {
                await pipesTask.WaitAsync(pollInterval, _internalCts.Token).ConfigureAwait(false);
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

        if (_internalCts.IsCancellationRequested && !pipesTask.IsCompleted)
        {
            try { await pipesTask.WaitAsync(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false); } catch { }
        }
    }

    private void ClosePipes()
    {
        try { _internalCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _macProcess?.StandardOutput.Dispose(); } catch { }
        try { _macProcess?.StandardError.Dispose(); } catch { }
        try { _process?.StandardOutput.Dispose(); } catch { }
        try { _process?.StandardError.Dispose(); } catch { }
    }

    private async Task WatchTimeoutsAsync(long started, CancellationToken ct)
    {
        var pollInterval = TimeSpan.FromMilliseconds(25);
        while (!ct.IsCancellationRequested)
        {
            if (_timeout is { } total && Stopwatch.GetElapsedTime(started) >= total)
            {
                Interlocked.CompareExchange(ref _fatalError, new ProcessTimedOutException(_command, total, isIdleTimeout: false), null);
                Terminate();
                return;
            }
            if (_idleTimeout is { } idle
                && Volatile.Read(ref _activeCallbacks) == 0
                && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivityTicks)) >= idle)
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
