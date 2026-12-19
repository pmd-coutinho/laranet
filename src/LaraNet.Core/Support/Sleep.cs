namespace LaraNet.Core.Support;

/// <summary>Where <see cref="Sleep"/> sends its waits instead of sleeping: the seam <c>LaraNet.Testing</c>'s <c>Sleep.Fake</c> uses.</summary>
internal interface ISleepInterceptor
{
    /// <summary>Called for each wait; no real time passes.</summary>
    void Slept(TimeSpan duration);
}

/// <summary>
/// Laravel's <c>Sleep</c>: <c>Sleep.For(1.5).Seconds().And(500).Milliseconds().Run()</c>. Laravel sleeps when the object
/// is destroyed; .NET has no such moment, so call <see cref="PendingSleep.Run"/> (or <see cref="PendingSleep.RunAsync"/>),
/// or dispose the value (<c>using</c>). A fake (<c>Sleep.Fake()</c> in <c>LaraNet.Testing</c>) records the waits and
/// returns at once, per async flow, so parallel tests do not see each other's.
/// </summary>
public static class Sleep
{
    internal static readonly AsyncLocal<ISleepInterceptor?> ScopedInterceptor = new();
    internal static ISleepInterceptor? GlobalInterceptor;

    internal static ISleepInterceptor? CurrentInterceptor => ScopedInterceptor.Value ?? Volatile.Read(ref GlobalInterceptor);

    /// <summary><c>Sleep::for($duration)</c>: the amount, in the unit you pick next (<c>Seconds()</c>, <c>Milliseconds()</c>…).</summary>
    public static PendingSleep For(double amount) => new(TimeSpan.Zero, amount);

    /// <summary><c>Sleep::for($duration)</c> with an exact duration.</summary>
    public static PendingSleep For(TimeSpan duration) => new(duration, null);

    /// <summary><c>Sleep::until($time)</c>: until the moment (nothing when it has passed).</summary>
    public static PendingSleep Until(DateTimeOffset time, TimeProvider? clock = null)
        => new(time - (clock ?? TimeProvider.System).GetUtcNow() is { Ticks: > 0 } remaining ? remaining : TimeSpan.Zero, null);

    /// <summary><c>Sleep::sleep($seconds)</c>: waits now.</summary>
    public static void Seconds(double seconds) => For(TimeSpan.FromSeconds(seconds)).Run();

    /// <summary><c>Sleep::usleep($microseconds)</c>: waits now.</summary>
    public static void Microseconds(double microseconds) => For(TimeSpan.FromTicks((long)(microseconds * 10))).Run();

    /// <summary><c>Sleep::usleep($microseconds)</c>: waits now (Laravel's name).</summary>
    public static void Usleep(double microseconds) => Microseconds(microseconds);

    /// <summary>Waits <paramref name="duration"/> now (or records it, under a fake).</summary>
    public static void For(TimeSpan duration, CancellationToken cancellationToken)
        => new PendingSleep(duration, null).Run(cancellationToken);

    internal static void Wait(TimeSpan duration, CancellationToken cancellationToken)
    {
        if (duration <= TimeSpan.Zero)
            return;
        if (CurrentInterceptor is { } fake)
        {
            fake.Slept(duration);
            return;
        }
        if (cancellationToken.CanBeCanceled)
            cancellationToken.WaitHandle.WaitOne(duration);
        else
            Thread.Sleep(duration);
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static async Task WaitAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        if (duration <= TimeSpan.Zero)
            return;
        if (CurrentInterceptor is { } fake)
        {
            fake.Slept(duration);
            return;
        }
        await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A wait being built by <see cref="Sleep.For(double)"/>.</summary>
public sealed class PendingSleep : IDisposable
{
    private TimeSpan _duration;
    private double? _pendingAmount;
    private bool _shouldSleep = true;
    private bool _ran;

    internal PendingSleep(TimeSpan duration, double? pendingAmount)
    {
        _duration = duration;
        _pendingAmount = pendingAmount;
    }

    /// <summary>The total wait so far.</summary>
    public TimeSpan Duration => _duration;

    private PendingSleep Unit(Func<double, TimeSpan> convert)
    {
        if (_pendingAmount is not { } amount)
            throw new InvalidOperationException("Give the amount first: Sleep.For(2).Seconds().");
        _duration += convert(amount);
        _pendingAmount = null;
        return this;
    }

    /// <summary><c>->seconds()</c>.</summary>
    public PendingSleep Seconds() => Unit(TimeSpan.FromSeconds);

    /// <summary><c>->second()</c>.</summary>
    public PendingSleep Second() => Seconds();

    /// <summary><c>->minutes()</c>.</summary>
    public PendingSleep Minutes() => Unit(TimeSpan.FromMinutes);

    /// <summary><c>->minute()</c>.</summary>
    public PendingSleep Minute() => Minutes();

    /// <summary><c>->milliseconds()</c>.</summary>
    public PendingSleep Milliseconds() => Unit(TimeSpan.FromMilliseconds);

    /// <summary><c>->millisecond()</c>.</summary>
    public PendingSleep Millisecond() => Milliseconds();

    /// <summary><c>->microseconds()</c>.</summary>
    public PendingSleep Microseconds() => Unit(us => TimeSpan.FromTicks((long)(us * 10)));

    /// <summary><c>->microsecond()</c>.</summary>
    public PendingSleep Microsecond() => Microseconds();

    /// <summary><c>->and($amount)</c>: adds another amount, in the unit you pick next.</summary>
    public PendingSleep And(double amount)
    {
        if (_pendingAmount is not null)
            throw new InvalidOperationException("Pick a unit for the previous amount first.");
        _pendingAmount = amount;
        return this;
    }

    /// <summary><c>->when($condition)</c>: waits only when true.</summary>
    public PendingSleep When(bool condition)
    {
        _shouldSleep = condition;
        return this;
    }

    /// <summary><c>->unless($condition)</c>.</summary>
    public PendingSleep Unless(bool condition) => When(!condition);

    /// <summary><c>->while($callback)</c>: sleeps repeatedly while <paramref name="condition"/> returns true.</summary>
    public void While(Func<bool> condition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        _ran = true;
        if (!_shouldSleep)
            return;
        while (condition())
            Sleep.Wait(_duration, cancellationToken);
    }

    /// <summary>Asynchronous <c>->while($callback)</c>: sleeps repeatedly while <paramref name="condition"/> returns true.</summary>
    public async Task WhileAsync(Func<bool> condition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        _ran = true;
        if (!_shouldSleep)
            return;
        while (condition())
            await Sleep.WaitAsync(_duration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>->then($callback)</c>: runs the sleep, then invokes <paramref name="callback"/>.</summary>
    public void Then(Action callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Run(cancellationToken);
        callback();
    }

    /// <summary><c>->then($callback)</c>: runs the sleep, then returns <paramref name="callback"/>'s result.</summary>
    public T Then<T>(Func<T> callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Run(cancellationToken);
        return callback();
    }

    /// <summary>Asynchronous <c>->then($callback)</c>: awaits the sleep, then returns <paramref name="callback"/>'s result.</summary>
    public async Task<T> ThenAsync<T>(Func<Task<T>> callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        await RunAsync(cancellationToken).ConfigureAwait(false);
        return await callback().ConfigureAwait(false);
    }

    /// <summary>Waits (once). Under a fake it records the wait and returns at once.</summary>
    public void Run(CancellationToken cancellationToken = default)
    {
        if (_ran)
            return;
        _ran = true;
        if (_shouldSleep)
            Sleep.Wait(_duration, cancellationToken);
    }

    /// <summary>Waits without blocking the thread.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (_ran)
            return;
        _ran = true;
        if (_shouldSleep)
            await Sleep.WaitAsync(_duration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits if it has not yet (so <c>using var _ = Sleep.For(2).Seconds();</c> sleeps at the end of the block, as Laravel does at the end of the statement).</summary>
    public void Dispose() => Run();
}
