using LaraNet.Core.Support;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Sleep::fake()</c>. Use <see cref="Fake(TestApplication)"/> to attach the fake to a
/// <see cref="TestApplication"/> (automatically disposed with the app), <see cref="Start()"/> for an application-wide
/// fake that reaches across async setup helpers and background tasks, or <see cref="StartScoped()"/> when you
/// explicitly want <see cref="AsyncLocal{T}"/> isolation inside one async flow.
/// </summary>
public sealed class SleepFake : ISleepInterceptor, IDisposable, IOwnedFake
{
    private readonly ISleepInterceptor? _previous;
    private readonly bool _scoped;
    private readonly List<TimeSpan> _recorded = [];
    private readonly List<Action<TimeSpan>> _callbacks = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    private SleepFake(ISleepInterceptor? previous, bool scoped)
    {
        _previous = previous;
        _scoped = scoped;
    }

    TestApplication? IOwnedFake.Owner { get; set; }
    bool IOwnedFake.IsLive => !_disposed;
    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;
    string IOwnedFake.Facade => "Sleep";

    /// <summary>Installs an application-wide sleep fake owned by <paramref name="app"/> (disposed with the app).</summary>
    public static SleepFake Fake(TestApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Track(Start);
    }

    /// <summary>Starts faking <see cref="Sleep"/> across the application.</summary>
    public static SleepFake Start()
    {
        lock (FakeSlots.Gate)
        {
            var fake = new SleepFake(Sleep.GlobalInterceptor, scoped: false);
            Sleep.GlobalInterceptor = fake;
            return fake;
        }
    }

    /// <summary>Starts faking <see cref="Sleep"/> only within the current <see cref="AsyncLocal{T}"/> async flow.</summary>
    public static SleepFake StartScoped()
    {
        var fake = new SleepFake(Sleep.ScopedInterceptor.Value, scoped: true);
        Sleep.ScopedInterceptor.Value = fake;
        return fake;
    }

    /// <summary>All recorded sleep durations in order.</summary>
    public IReadOnlyList<TimeSpan> Recorded
    {
        get { lock (_gate) return [.. _recorded]; }
    }

    /// <summary>Registers a callback invoked on each fake sleep (<c>Sleep::whenFakingSleep</c>).</summary>
    public SleepFake WhenFakingSleep(Action<TimeSpan> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
            _callbacks.Add(callback);
        return this;
    }

    /// <summary>Asserts a matching sleep occurred (optionally an exact number of times).</summary>
    public void AssertSlept(Func<TimeSpan, bool> predicate, int? times = null)
    {
        int count;
        lock (_gate)
            count = _recorded.Count(predicate);
        if (times is { } expected)
        {
            if (count != expected)
                throw new AssertionFailedException($"Expected sleep matching predicate to occur {expected} time(s), occurred {count} time(s).");
        }
        else if (count == 0)
        {
            throw new AssertionFailedException("The expected sleep did not occur.");
        }
    }

    /// <summary>Asserts a sleep of the exact <paramref name="duration"/> occurred.</summary>
    public void AssertSlept(TimeSpan duration, int? times = null) => AssertSlept(d => d == duration, times);

    /// <summary>Asserts the exact total number of sleeps.</summary>
    public void AssertSleptTimes(int expected)
    {
        int count;
        lock (_gate)
            count = _recorded.Count;
        if (count != expected)
            throw new AssertionFailedException($"Expected {expected} sleep(s), occurred {count}.");
    }

    /// <summary>Asserts the exact sequence of sleep durations.</summary>
    public void AssertSequence(params TimeSpan[] expected)
    {
        List<TimeSpan> snapshot;
        lock (_gate)
            snapshot = [.. _recorded];
        if (snapshot.Count != expected.Length)
            throw new AssertionFailedException($"Expected sleep sequence of length {expected.Length}, got {snapshot.Count}.");
        for (var i = 0; i < expected.Length; i++)
        {
            if (snapshot[i] != expected[i])
                throw new AssertionFailedException($"Sleep sequence mismatch at index {i}: expected {expected[i]}, got {snapshot[i]}.");
        }
    }

    /// <summary>Asserts no sleep occurred.</summary>
    public void AssertNeverSlept()
    {
        lock (_gate)
        {
            if (_recorded.Count > 0)
                throw new AssertionFailedException($"Expected never to sleep, but slept {_recorded.Count} time(s).");
        }
    }

    /// <summary>Alias for <see cref="AssertNeverSlept"/>.</summary>
    public void AssertInsomniac() => AssertNeverSlept();

    void ISleepInterceptor.Slept(TimeSpan duration)
    {
        Action<TimeSpan>[] callbacks;
        lock (_gate)
        {
            _recorded.Add(duration);
            callbacks = [.. _callbacks];
        }
        foreach (var cb in callbacks)
            cb(duration);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_scoped)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(Sleep.ScopedInterceptor.Value, this))
                Sleep.ScopedInterceptor.Value = LivePrevious();
            return;
        }
        lock (FakeSlots.Gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(Sleep.GlobalInterceptor, this))
                Sleep.GlobalInterceptor = LivePrevious();
        }
    }

    // Walk past any fakes already disposed out of order so disposing A then B never reinstalls dead A (N5).
    private ISleepInterceptor? LivePrevious()
    {
        var previous = _previous;
        while (previous is SleepFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }
}
