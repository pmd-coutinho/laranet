using LaraNet.Core.Support;

namespace LaraNet.Testing.Fakes;

/// <summary>A canned result returned by <see cref="ProcessFake"/>.</summary>
public sealed class FakeProcessResult
{
    internal FakeProcessResult(string output = "", string errorOutput = "", int exitCode = 0)
    {
        Output = output;
        ErrorOutput = errorOutput;
        ExitCode = exitCode;
    }

    /// <summary>Standard output text.</summary>
    public string Output { get; }

    /// <summary>Standard error text.</summary>
    public string ErrorOutput { get; }

    /// <summary>Exit code.</summary>
    public int ExitCode { get; }

    internal ProcessResult ToResult(string command, Action<ProcessOutputType, string>? callback = null)
    {
        if (callback is not null)
        {
            if (!string.IsNullOrEmpty(Output))
                callback(ProcessOutputType.Out, Output);
            if (!string.IsNullOrEmpty(ErrorOutput))
                callback(ProcessOutputType.Err, ErrorOutput);
        }
        return new(command, Output, ErrorOutput, ExitCode);
    }
}

/// <summary>Builder for a richer fake process result (<c>Process::describe()</c>).</summary>
public sealed class FakeProcessDescription
{
    private readonly List<(ProcessOutputType Type, string Data)> _chunks = [];
    private int _exitCode;
    private int? _pid;

    /// <summary>Appends standard output.</summary>
    public FakeProcessDescription Output(string data)
    {
        _chunks.Add((ProcessOutputType.Out, data));
        return this;
    }

    /// <summary>Appends standard error.</summary>
    public FakeProcessDescription ErrorOutput(string data)
    {
        _chunks.Add((ProcessOutputType.Err, data));
        return this;
    }

    /// <summary>Sets the exit code.</summary>
    public FakeProcessDescription ExitCode(int exitCode)
    {
        _exitCode = exitCode;
        return this;
    }

    /// <summary>Sets a fake process ID.</summary>
    public FakeProcessDescription Id(int pid)
    {
        _pid = pid;
        return this;
    }

    internal (ProcessResult Result, int? Id) Materialize(PendingProcess process)
    {
        var stdout = string.Concat(_chunks.Where(c => c.Type == ProcessOutputType.Out).Select(c => c.Data));
        var stderr = string.Concat(_chunks.Where(c => c.Type == ProcessOutputType.Err).Select(c => c.Data));
        if (process.OutputCallback is { } cb)
        {
            foreach (var (type, data) in _chunks)
                cb(type, data);
        }
        return (new ProcessResult(process.CommandText, stdout, stderr, _exitCode), _pid);
    }
}

/// <summary>A sequence of fake results returned one by one (<c>Process::sequence()</c>).</summary>
public sealed class FakeProcessSequence
{
    private readonly Queue<Func<PendingProcess, (ProcessResult, int?)>> _items = new();
    private readonly Lock _gate = new();
    private bool _failWhenEmpty = true;
    private Func<PendingProcess, (ProcessResult, int?)>? _emptyFactory;

    /// <summary>Appends a fake result.</summary>
    public FakeProcessSequence Push(string output = "", string errorOutput = "", int exitCode = 0)
    {
        var res = new FakeProcessResult(output, errorOutput, exitCode);
        lock (_gate)
            _items.Enqueue(p => (res.ToResult(p.CommandText, p.OutputCallback), 0));
        return this;
    }

    /// <summary>Appends a fake description.</summary>
    public FakeProcessSequence Push(FakeProcessDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        lock (_gate)
            _items.Enqueue(description.Materialize);
        return this;
    }

    /// <summary>Sets the result returned when the sequence is exhausted.</summary>
    public FakeProcessSequence WhenEmpty(FakeProcessResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            _failWhenEmpty = false;
            _emptyFactory = p => (result.ToResult(p.CommandText), 0);
        }
        return this;
    }

    /// <summary>Returns an empty successful result when exhausted.</summary>
    public FakeProcessSequence DontFailWhenEmpty() => WhenEmpty(ProcessFake.Result());

    internal (ProcessResult, int?) Next(PendingProcess process)
    {
        lock (_gate)
        {
            if (_items.Count > 0)
                return _items.Dequeue()(process);
            if (!_failWhenEmpty && _emptyFactory is not null)
                return _emptyFactory(process);
        }
        throw new InvalidOperationException($"A fake process sequence is empty for command \"{process.CommandText}\".");
    }
}

/// <summary>
/// Laravel's <c>Process::fake()</c>. Use <see cref="Fake(TestApplication)"/> to attach the fake to a
/// <see cref="TestApplication"/> (automatically disposed with the app), <see cref="Start()"/> for an application-wide
/// fake that reaches across async setup helpers, hosted services and background tasks, or <see cref="StartScoped()"/>
/// when you explicitly want <see cref="AsyncLocal{T}"/> isolation inside one async flow.
/// </summary>
public sealed class ProcessFake : IProcessInterceptor, IDisposable, IOwnedFake
{
    private readonly IProcessInterceptor? _previous;
    private readonly bool _scoped;
    private readonly List<(string Pattern, Func<PendingProcess, (ProcessResult, int?)> Handler)> _stubs = [];
    private readonly List<(PendingProcess Process, ProcessResult Result)> _recorded = [];
    private readonly Lock _gate = new();
    private bool _preventStray;
    private bool _disposed;

    private ProcessFake(IProcessInterceptor? previous, bool scoped)
    {
        _previous = previous;
        _scoped = scoped;
    }

    TestApplication? IOwnedFake.Owner { get; set; }
    bool IOwnedFake.IsLive => !_disposed;
    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;
    string IOwnedFake.Facade => "Process";

    /// <summary>Installs an application-wide process fake owned by <paramref name="app"/> (disposed with the app).</summary>
    public static ProcessFake Fake(TestApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Track(Start);
    }

    /// <summary>Installs an application-wide process fake with stubs, owned by <paramref name="app"/>.</summary>
    public static ProcessFake Fake(TestApplication app, IReadOnlyDictionary<string, object?> stubs)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(stubs);
        return app.Track(() => Start(stubs));
    }

    /// <summary>Starts faking all processes across the application (reaches across async helpers, hosted services and background tasks).</summary>
    public static ProcessFake Start()
    {
        lock (FakeSlots.Gate)
        {
            var fake = new ProcessFake(Process.GlobalInterceptor, scoped: false);
            Process.GlobalInterceptor = fake;
            return fake;
        }
    }

    /// <summary>Starts faking processes across the application with a wildcard pattern table.</summary>
    public static ProcessFake Start(IReadOnlyDictionary<string, object?> stubs)
    {
        ArgumentNullException.ThrowIfNull(stubs);
        var fake = Start();
        foreach (var (pattern, stub) in stubs)
            fake.Stub(pattern, stub);
        return fake;
    }

    /// <summary>Starts faking processes only within the current <see cref="AsyncLocal{T}"/> async flow (does not cross into async setup callers or unrelated background tasks).</summary>
    public static ProcessFake StartScoped()
    {
        var fake = new ProcessFake(Process.ScopedInterceptor.Value, scoped: true);
        Process.ScopedInterceptor.Value = fake;
        return fake;
    }

    /// <summary>Starts an async-flow-scoped process fake with a wildcard pattern table.</summary>
    public static ProcessFake StartScoped(IReadOnlyDictionary<string, object?> stubs)
    {
        ArgumentNullException.ThrowIfNull(stubs);
        var fake = StartScoped();
        foreach (var (pattern, stub) in stubs)
            fake.Stub(pattern, stub);
        return fake;
    }

    /// <summary>Creates a canned <see cref="FakeProcessResult"/>.</summary>
    public static FakeProcessResult Result(string output = "", string errorOutput = "", int exitCode = 0)
        => new(output, errorOutput, exitCode);

    /// <summary>Creates a <see cref="FakeProcessDescription"/> builder.</summary>
    public static FakeProcessDescription Describe() => new();

    /// <summary>Creates a <see cref="FakeProcessSequence"/>.</summary>
    public static FakeProcessSequence Sequence() => new();

    /// <summary>Prevents any command without a matching stub from succeeding.</summary>
    public ProcessFake PreventStrayProcesses(bool prevent = true)
    {
        _preventStray = prevent;
        return this;
    }

    /// <summary>Registers a stub for commands matching <paramref name="pattern"/> (<c>*</c> wildcard).</summary>
    public ProcessFake Stub(string pattern, FakeProcessResult result)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
            _stubs.Add((pattern, p => (result.ToResult(p.CommandText, p.OutputCallback), 0)));
        return this;
    }

    /// <summary>Registers a stub using a <see cref="FakeProcessDescription"/>.</summary>
    public ProcessFake Stub(string pattern, FakeProcessDescription description)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(description);
        lock (_gate)
            _stubs.Add((pattern, description.Materialize));
        return this;
    }

    /// <summary>Registers a stub using a <see cref="FakeProcessSequence"/>.</summary>
    public ProcessFake Stub(string pattern, FakeProcessSequence sequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(sequence);
        lock (_gate)
            _stubs.Add((pattern, sequence.Next));
        return this;
    }

    /// <summary>Registers a stub using a callback.</summary>
    public ProcessFake Stub(string pattern, Func<PendingProcess, FakeProcessResult> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
            _stubs.Add((pattern, p => (handler(p).ToResult(p.CommandText, p.OutputCallback), 0)));
        return this;
    }

    private ProcessFake Stub(string pattern, object? stub) => stub switch
    {
        null => Stub(pattern, Result()),
        string output => Stub(pattern, Result(output)),
        FakeProcessResult res => Stub(pattern, res),
        FakeProcessDescription desc => Stub(pattern, desc),
        FakeProcessSequence seq => Stub(pattern, seq),
        Func<PendingProcess, FakeProcessResult> fn => Stub(pattern, fn),
        _ => throw new ArgumentException($"Unsupported process fake stub type '{stub.GetType().Name}'.", nameof(stub)),
    };

    /// <summary>Recorded processes and results.</summary>
    public IReadOnlyList<(PendingProcess Process, ProcessResult Result)> Recorded
    {
        get { lock (_gate) return [.. _recorded]; }
    }

    /// <summary>Asserts a matching command ran at least once.</summary>
    public void AssertRan(string pattern)
    {
        if (CountMatching(pattern) == 0)
            throw new AssertionFailedException($"An expected process [{pattern}] was not invoked.");
    }

    /// <summary>Asserts a process matching <paramref name="predicate"/> ran at least once.</summary>
    public void AssertRan(Func<PendingProcess, ProcessResult, bool> predicate)
    {
        if (CountMatching(predicate) == 0)
            throw new AssertionFailedException("An expected process was not invoked.");
    }

    /// <summary>Asserts a matching command ran exactly <paramref name="times"/> times.</summary>
    public void AssertRanTimes(string pattern, int times)
    {
        var count = CountMatching(pattern);
        if (count != times)
            throw new AssertionFailedException($"Expected process [{pattern}] to run {times} time(s), ran {count} time(s).");
    }

    /// <summary>Asserts no matching command ran.</summary>
    public void AssertDidntRun(string pattern)
    {
        if (CountMatching(pattern) > 0)
            throw new AssertionFailedException($"An unexpected process [{pattern}] was invoked.");
    }

    /// <summary>Alias for <see cref="AssertDidntRun"/>.</summary>
    public void AssertNotRan(string pattern) => AssertDidntRun(pattern);

    /// <summary>Asserts no processes ran at all.</summary>
    public void AssertNothingRan()
    {
        lock (_gate)
        {
            if (_recorded.Count > 0)
                throw new AssertionFailedException($"Expected no processes to run, but {_recorded.Count} ran (first: \"{_recorded[0].Process.CommandText}\").");
        }
    }

    private int CountMatching(string pattern)
    {
        lock (_gate)
            return _recorded.Count(r => Str.Is(pattern, r.Process.CommandText));
    }

    private int CountMatching(Func<PendingProcess, ProcessResult, bool> predicate)
    {
        lock (_gate)
            return _recorded.Count(r => predicate(r.Process, r.Result));
    }

    private (ProcessResult Result, int? Id) Resolve(PendingProcess process)
    {
        Func<PendingProcess, (ProcessResult, int?)>? matched = null;
        lock (_gate)
        {
            foreach (var (pattern, handler) in _stubs)
            {
                if (Str.Is(pattern, process.CommandText))
                {
                    matched = handler;
                    break;
                }
            }
        }
        if (matched is null && _preventStray)
            throw new InvalidOperationException($"Attempted to run stray process \"{process.CommandText}\".");

        var (result, id) = matched is not null
            ? matched(process)
            : (new ProcessResult(process.CommandText, string.Empty, string.Empty, 0), 0);

        lock (_gate)
            _recorded.Add((process, result));
        return (result, id);
    }

    Task<ProcessResult> IProcessInterceptor.RunAsync(PendingProcess process, CancellationToken cancellationToken)
        => Task.FromResult(Resolve(process).Result);

    InvokedProcess IProcessInterceptor.Start(PendingProcess process, CancellationToken cancellationToken)
    {
        var (result, id) = Resolve(process);
        return new InvokedProcess(result, id);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_scoped)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(Process.ScopedInterceptor.Value, this))
                Process.ScopedInterceptor.Value = LivePrevious();
            return;
        }
        lock (FakeSlots.Gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(Process.GlobalInterceptor, this))
                Process.GlobalInterceptor = LivePrevious();
        }
    }

    // Walk past any fakes already disposed out of order so disposing A then B never reinstalls dead A (N5).
    private IProcessInterceptor? LivePrevious()
    {
        var previous = _previous;
        while (previous is ProcessFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }
}
