namespace LaraNet.Core.Cache;

/// <summary>Thrown when a funnel slot does not free up in time (Laravel's <c>LimiterTimeoutException</c>).</summary>
public sealed class LimiterTimeoutException : Exception
{
    public LimiterTimeoutException() : base("No funnel slot became free in time.") { }

    public LimiterTimeoutException(string message) : base(message) { }

    public LimiterTimeoutException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Lets at most <c>Limit</c> callers run at once (Laravel's <c>ConcurrencyLimiter</c>): one lock per slot,
/// <c>{name}1</c> to <c>{name}{limit}</c>, each held for at most <c>releaseAfter</c> seconds.
/// </summary>
public sealed class ConcurrencyLimiter(ILockProvider store, string name, int maxLocks, int releaseAfter, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Waits up to <paramref name="timeoutSeconds"/> for a slot, runs the callback, then frees the slot.</summary>
    public async ValueTask<T> BlockAsync<T>(int timeoutSeconds, Func<CancellationToken, ValueTask<T>> callback, int sleepMilliseconds = 250, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var slot = await WaitForSlotAsync(timeoutSeconds, sleepMilliseconds, ct).ConfigureAwait(false);
        try
        {
            return await callback(ct).ConfigureAwait(false);
        }
        finally
        {
            await slot.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async ValueTask<AtomicLock> WaitForSlotAsync(int timeoutSeconds, int sleepMilliseconds, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        var id = AtomicLock.RandomOwner(20);
        while (true)
        {
            for (var i = 1; i <= maxLocks; i++)
            {
                var slot = store.Lock(name + i, releaseAfter, id);
                if (await slot.AcquireAsync(ct).ConfigureAwait(false))
                    return slot;
            }
            if (_time.GetElapsedTime(started) >= TimeSpan.FromSeconds(timeoutSeconds))
                throw new LimiterTimeoutException();
            await Task.Delay(TimeSpan.FromMilliseconds(sleepMilliseconds), _time, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>The fluent builder returned by <see cref="CacheRepository.Funnel"/> (Laravel's <c>ConcurrencyLimiterBuilder</c>).</summary>
public sealed class ConcurrencyLimiterBuilder(CacheRepository cache, string name)
{
    private int _maxLocks = 1;
    private int _releaseAfter = 60;
    private int _timeout = 3;
    private int _sleep = 250;

    /// <summary>How many callers may run at once.</summary>
    public ConcurrencyLimiterBuilder Limit(int maxLocks)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLocks, 1);
        _maxLocks = maxLocks;
        return this;
    }

    /// <summary>A slot is freed after this long even if its holder never releases it (60 seconds by default).</summary>
    public ConcurrencyLimiterBuilder ReleaseAfter(Ttl releaseAfter)
    {
        _releaseAfter = releaseAfter.ToSeconds(cache.Context.Time);
        return this;
    }

    /// <summary>How long to wait for a slot, in seconds (3 by default).</summary>
    public ConcurrencyLimiterBuilder Block(int seconds)
    {
        _timeout = seconds;
        return this;
    }

    /// <summary>The pause between attempts, in milliseconds (250 by default).</summary>
    public ConcurrencyLimiterBuilder Sleep(int milliseconds)
    {
        _sleep = milliseconds;
        return this;
    }

    /// <summary>Runs the callback in a slot; on timeout runs <paramref name="failure"/>, or throws <see cref="LimiterTimeoutException"/>.</summary>
    public async ValueTask<T> ThenAsync<T>(
        Func<CancellationToken, ValueTask<T>> callback,
        Func<LimiterTimeoutException, ValueTask<T>>? failure = null,
        CancellationToken ct = default)
    {
        var limiter = new ConcurrencyLimiter((ILockProvider)cache.Store, name, _maxLocks, _releaseAfter, cache.Context.Time);
        try
        {
            return await limiter.BlockAsync(_timeout, callback, _sleep, ct).ConfigureAwait(false);
        }
        catch (LimiterTimeoutException error) when (failure is not null)
        {
            return await failure(error).ConfigureAwait(false);
        }
    }
}
