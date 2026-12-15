using System.Security.Cryptography;

namespace LaraNet.Core.Cache;

/// <summary>Thrown when <see cref="AtomicLock.BlockAsync(int, CancellationToken)"/> gives up (Laravel's <c>LockTimeoutException</c>).</summary>
public sealed class LockTimeoutException : Exception
{
    public LockTimeoutException() : base("Unable to acquire the cache lock in time.") { }

    public LockTimeoutException(string message) : base(message) { }

    public LockTimeoutException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The outcome of <see cref="AtomicLock.GetAsync{T}"/>: Laravel returns the callback's result or <c>false</c>.</summary>
public readonly record struct LockResult<T>(bool Acquired, T? Value);

/// <summary>
/// An atomic lock (Laravel's <c>Illuminate\Cache\Lock</c>). The owner is a random token unless given, so a lock
/// acquired in one request can be released in another with <see cref="ILockProvider.RestoreLock"/>.
/// </summary>
public abstract class AtomicLock
{
    private int _sleepMilliseconds = 250;

    protected AtomicLock(string name, int seconds, string? owner, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        Seconds = seconds;
        Owner = owner ?? RandomOwner();
        Time = time ?? TimeProvider.System;
    }

    public string Name { get; }

    /// <summary>How long the lock is held once acquired, in seconds; 0 until released (or the store's default).</summary>
    public int Seconds { get; }

    /// <summary>The owner token (Laravel's <c>owner()</c>).</summary>
    public string Owner { get; }

    protected TimeProvider Time { get; }

    /// <summary>Tries once. True when this owner now holds the lock.</summary>
    public abstract ValueTask<bool> AcquireAsync(CancellationToken ct = default);

    /// <summary>Releases the lock when this owner holds it. True when it did.</summary>
    public abstract ValueTask<bool> ReleaseAsync(CancellationToken ct = default);

    /// <summary>Releases the lock whoever holds it.</summary>
    public abstract ValueTask ForceReleaseAsync(CancellationToken ct = default);

    /// <summary>The owner currently stored for <see cref="Name"/>, or null.</summary>
    protected abstract ValueTask<string?> GetCurrentOwnerAsync(CancellationToken ct);

    /// <summary>Extends the lock this owner holds by <paramref name="seconds"/> (default <see cref="Seconds"/>).</summary>
    public virtual ValueTask<bool> RefreshAsync(int? seconds = null, CancellationToken ct = default)
        => throw new NotSupportedException("This lock driver does not support refreshing locks.");

    /// <summary>Laravel's <c>get()</c> without a callback: one attempt.</summary>
    public ValueTask<bool> GetAsync(CancellationToken ct = default) => AcquireAsync(ct);

    /// <summary>Runs <paramref name="callback"/> if the lock is free, then releases it. False when it was not acquired.</summary>
    public async ValueTask<bool> GetAsync(Func<CancellationToken, ValueTask> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!await AcquireAsync(ct).ConfigureAwait(false))
            return false;
        try
        {
            await callback(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Runs <paramref name="callback"/> if the lock is free and returns its result, then releases the lock.</summary>
    public async ValueTask<LockResult<T>> GetAsync<T>(Func<CancellationToken, ValueTask<T>> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!await AcquireAsync(ct).ConfigureAwait(false))
            return new(false, default);
        try
        {
            return new(true, await callback(ct).ConfigureAwait(false));
        }
        finally
        {
            await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Waits up to <paramref name="seconds"/> for the lock. Throws <see cref="LockTimeoutException"/>.</summary>
    public async ValueTask<bool> BlockAsync(int seconds, CancellationToken ct = default)
    {
        await WaitAsync(seconds, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Waits up to <paramref name="seconds"/>, runs <paramref name="callback"/>, then releases the lock.</summary>
    public async ValueTask BlockAsync(int seconds, Func<CancellationToken, ValueTask> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        await WaitAsync(seconds, ct).ConfigureAwait(false);
        try
        {
            await callback(ct).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Waits up to <paramref name="seconds"/>, runs <paramref name="callback"/> and returns its result, then releases the lock.</summary>
    public async ValueTask<T> BlockAsync<T>(int seconds, Func<CancellationToken, ValueTask<T>> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        await WaitAsync(seconds, ct).ConfigureAwait(false);
        try
        {
            return await callback(ct).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>The pause between attempts in <c>BlockAsync</c> (250 ms by default).</summary>
    public AtomicLock BetweenBlockedAttemptsSleepFor(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        _sleepMilliseconds = milliseconds;
        return this;
    }

    public ValueTask<bool> IsOwnedByCurrentProcessAsync(CancellationToken ct = default) => IsOwnedByAsync(Owner, ct);

    public async ValueTask<bool> IsOwnedByAsync(string owner, CancellationToken ct = default)
        => string.Equals(await GetCurrentOwnerAsync(ct).ConfigureAwait(false), owner, StringComparison.Ordinal);

    /// <summary>Laravel's <c>block</c> loop: give up when the next pause would pass the deadline.</summary>
    private async ValueTask WaitAsync(int seconds, CancellationToken ct)
    {
        var started = Time.GetTimestamp();
        var limit = TimeSpan.FromSeconds(seconds);
        while (!await AcquireAsync(ct).ConfigureAwait(false))
        {
            if (Time.GetElapsedTime(started) + TimeSpan.FromMilliseconds(_sleepMilliseconds) >= limit)
                throw new LockTimeoutException();
            await Task.Delay(TimeSpan.FromMilliseconds(_sleepMilliseconds), Time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Laravel's <c>Str::random()</c>: 16 letters and digits.</summary>
    public static string RandomOwner(int length = 16)
        => RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", length);
}

/// <summary>
/// A lock kept as an ordinary cache entry (Laravel's <c>CacheLock</c>): the owner is the value. Uses the store's
/// atomic add when it has one and the lock expires; otherwise reads, then writes.
/// </summary>
public class StoreLock : AtomicLock
{
    public StoreLock(ICacheStore store, string name, int seconds, string? owner = null, TimeProvider? time = null)
        : base(name, seconds, owner, time)
    {
        Store = store;
    }

    protected ICacheStore Store { get; }

    public override async ValueTask<bool> AcquireAsync(CancellationToken ct = default)
    {
        var payload = CacheSerializer.Default.Serialize(Owner);
        if (Store is ICacheStoreWithAdd add && Seconds > 0)
            return await add.AddAsync(Name, payload, Seconds, ct).ConfigureAwait(false);
        if (!CacheSerializer.IsMissing(await Store.GetAsync(Name, ct).ConfigureAwait(false)))
            return false;
        return Seconds > 0
            ? await Store.PutAsync(Name, payload, Seconds, ct).ConfigureAwait(false)
            : await Store.ForeverAsync(Name, payload, ct).ConfigureAwait(false);
    }

    public override async ValueTask<bool> ReleaseAsync(CancellationToken ct = default)
        => await IsOwnedByCurrentProcessAsync(ct).ConfigureAwait(false) && await Store.ForgetAsync(Name, ct).ConfigureAwait(false);

    public override async ValueTask ForceReleaseAsync(CancellationToken ct = default)
        => await Store.ForgetAsync(Name, ct).ConfigureAwait(false);

    protected override async ValueTask<string?> GetCurrentOwnerAsync(CancellationToken ct)
    {
        var payload = await Store.GetAsync(Name, ct).ConfigureAwait(false);
        return CacheSerializer.IsMissing(payload) ? null : CacheSerializer.Default.Deserialize<string>(payload!);
    }
}

/// <summary>A lock that always succeeds (Laravel's <c>NoLock</c>, used by the null store).</summary>
public sealed class NoLock(string name, int seconds, string? owner = null) : AtomicLock(name, seconds, owner)
{
    public override ValueTask<bool> AcquireAsync(CancellationToken ct = default) => new(true);

    public override ValueTask<bool> RefreshAsync(int? seconds = null, CancellationToken ct = default) => new(true);

    public override ValueTask<bool> ReleaseAsync(CancellationToken ct = default) => new(true);

    public override ValueTask ForceReleaseAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    protected override ValueTask<string?> GetCurrentOwnerAsync(CancellationToken ct) => new(Owner);
}
