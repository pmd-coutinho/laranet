namespace LaraNet.Testing.Time;

/// <summary>
/// A <see cref="TimeProvider"/> a test can move (Laravel's <c>InteractsWithTime</c>, which sets Carbon's test now). It
/// tells the real time until the test travels; after <see cref="TravelTo"/>, <see cref="Travel(TimeSpan)"/> or
/// <see cref="FreezeTime"/> it is frozen at that moment, as Carbon's test now is, until <see cref="TravelBack"/>.
/// <see cref="TimeProvider.GetTimestamp"/> and timers keep running on the real clock: they measure elapsed time, not
/// the date, and Laravel's travel does not stop them either.
/// </summary>
public sealed class TestClock(TimeProvider? real = null) : TimeProvider
{
    private readonly TimeProvider _real = real ?? System;
    private DateTimeOffset? _frozen;
    private readonly Lock _lock = new();

    /// <summary>The frozen moment, or null while the clock follows the real time.</summary>
    public DateTimeOffset? Frozen
    {
        get { lock (_lock) return _frozen; }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
            return _frozen ?? _real.GetUtcNow();
    }

    public override TimeZoneInfo LocalTimeZone => _real.LocalTimeZone;

    /// <summary>Freezes time at <paramref name="moment"/> (Laravel's <c>travelTo</c>).</summary>
    public void TravelTo(DateTimeOffset moment)
    {
        lock (_lock)
            _frozen = moment.ToUniversalTime();
    }

    /// <summary>Moves time by <paramref name="by"/> from now, and freezes it there (Laravel's <c>travel(...)</c>).</summary>
    public void Travel(TimeSpan by)
    {
        lock (_lock)
            _frozen = (_frozen ?? _real.GetUtcNow()) + by;
    }

    /// <summary>Returns to the real time (Laravel's <c>travelBack</c>).</summary>
    public void TravelBack()
    {
        lock (_lock)
            _frozen = null;
    }

    /// <summary>Freezes time now and returns that moment (Laravel's <c>freezeTime</c>).</summary>
    public DateTimeOffset FreezeTime()
    {
        lock (_lock)
            return (DateTimeOffset)(_frozen ??= _real.GetUtcNow());
    }

    /// <summary>Freezes time at the start of the current second (Laravel's <c>freezeSecond</c>).</summary>
    public DateTimeOffset FreezeSecond()
    {
        lock (_lock)
        {
            var now = _frozen ?? _real.GetUtcNow();
            _frozen = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
            return _frozen.Value;
        }
    }

    internal void Restore(DateTimeOffset? frozen)
    {
        lock (_lock)
            _frozen = frozen;
    }
}

/// <summary>Laravel's <c>travel(5)</c>, waiting for its unit: <c>app.Travel(5).Days()</c>. A negative value travels back.</summary>
public readonly struct TravelAmount
{
    private readonly TestClock _clock;
    private readonly int _value;

    internal TravelAmount(TestClock clock, int value)
    {
        _clock = clock;
        _value = value;
    }

    public void Milliseconds() => _clock.Travel(TimeSpan.FromMilliseconds(_value));
    public void Seconds() => _clock.Travel(TimeSpan.FromSeconds(_value));
    public void Minutes() => _clock.Travel(TimeSpan.FromMinutes(_value));
    public void Hours() => _clock.Travel(TimeSpan.FromHours(_value));
    public void Days() => _clock.Travel(TimeSpan.FromDays(_value));
    public void Weeks() => _clock.Travel(TimeSpan.FromDays(7 * _value));

    /// <summary>Calendar months, as Carbon adds them.</summary>
    public void Months() => _clock.TravelTo(_clock.GetUtcNow().AddMonths(_value));

    /// <summary>Calendar years, as Carbon adds them.</summary>
    public void Years() => _clock.TravelTo(_clock.GetUtcNow().AddYears(_value));
}
