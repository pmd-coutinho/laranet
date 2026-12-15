using System.Collections.Concurrent;
using LaraNet.Core.Http;

namespace LaraNet.Core.Cache;

/// <summary>
/// One rate limit (Laravel's <c>Illuminate\Cache\RateLimiting\Limit</c>): at most <see cref="MaxAttempts"/> hits per
/// <see cref="DecaySeconds"/> for one <see cref="Key"/>.
/// </summary>
public class RateLimit
{
    public RateLimit(string key = "", int maxAttempts = 60, int decaySeconds = 60)
    {
        Key = key;
        MaxAttempts = maxAttempts;
        DecaySeconds = decaySeconds;
    }

    public string Key { get; set; }

    public int MaxAttempts { get; }

    public int DecaySeconds { get; }

    /// <summary>Counts a hit only when this returns true for the response (Laravel's <c>after</c>).</summary>
    public Func<Response, bool>? AfterCallback { get; private set; }

    /// <summary>Builds the 429 response from the request and the rate-limit headers (Laravel's <c>response</c>).</summary>
    public Func<Request, IReadOnlyDictionary<string, string>, Response>? ResponseCallback { get; private set; }

    /// <summary>True for <see cref="None"/>: the request is not limited.</summary>
    public virtual bool IsUnlimited => false;

    public static RateLimit PerSecond(int maxAttempts, int decaySeconds = 1) => new(string.Empty, maxAttempts, decaySeconds);

    public static RateLimit PerMinute(int maxAttempts, int decayMinutes = 1) => new(string.Empty, maxAttempts, 60 * decayMinutes);

    public static RateLimit PerMinutes(int decayMinutes, int maxAttempts) => new(string.Empty, maxAttempts, 60 * decayMinutes);

    public static RateLimit PerHour(int maxAttempts, int decayHours = 1) => new(string.Empty, maxAttempts, 3600 * decayHours);

    public static RateLimit PerDay(int maxAttempts, int decayDays = 1) => new(string.Empty, maxAttempts, 86400 * decayDays);

    /// <summary>Laravel's <c>GlobalLimit</c>: one limit for every caller.</summary>
    public static RateLimit Global(int maxAttempts, int decaySeconds = 60) => new(string.Empty, maxAttempts, decaySeconds);

    /// <summary>No limit (Laravel's <c>Limit::none()</c>).</summary>
    public static RateLimit None => new UnlimitedRateLimit();

    public RateLimit By(string key)
    {
        Key = key ?? string.Empty;
        return this;
    }

    public RateLimit After(Func<Response, bool> callback)
    {
        AfterCallback = callback;
        return this;
    }

    public RateLimit Response(Func<Request, IReadOnlyDictionary<string, string>, Response> callback)
    {
        ResponseCallback = callback;
        return this;
    }

    /// <summary>The key used when two limits of one limiter share a key.</summary>
    public string FallbackKey()
        => (Key.Length > 0 ? Key + ":" : string.Empty) + $"attempts:{MaxAttempts}:decay:{DecaySeconds}";

    private sealed class UnlimitedRateLimit() : RateLimit(string.Empty, int.MaxValue)
    {
        public override bool IsUnlimited => true;
    }
}

/// <summary>The result of <see cref="RateLimiter.AttemptAsync{T}"/>: Laravel returns the callback's result or <c>false</c>.</summary>
public readonly record struct RateLimitAttempt<T>(bool Allowed, T? Value);

/// <summary>
/// Laravel's <c>RateLimiter</c> on a cache repository: counts hits per key in <c>{key}</c> and keeps the window's end
/// in <c>{key}:timer</c>. Named limiters (<see cref="For(string, Func{Request, RateLimit})"/>) feed the
/// <see cref="ThrottleRequests"/> middleware.
/// </summary>
public sealed class RateLimiter
{
    private readonly ConcurrentDictionary<string, Func<Request, IReadOnlyList<RateLimit>>> _limiters = new(StringComparer.Ordinal);

    public RateLimiter(CacheRepository cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        Cache = cache;
    }

    public CacheRepository Cache { get; }

    private TimeProvider Time => Cache.Context.Time;

    /// <summary>Registers a named limiter returning one limit (Laravel's <c>RateLimiter::for</c>).</summary>
    public RateLimiter For(string name, Func<Request, RateLimit> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _limiters[name] = request => [callback(request)];
        return this;
    }

    /// <summary>Registers a named limiter returning several limits; every one must pass.</summary>
    public RateLimiter For(string name, Func<Request, IReadOnlyList<RateLimit>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _limiters[name] = callback;
        return this;
    }

    private readonly ConcurrentDictionary<string, Func<object, IReadOnlyList<RateLimit>>> _jobLimiters = new(StringComparer.Ordinal);

    /// <summary>
    /// M16: registers a named limiter for queued jobs (Laravel's <c>RateLimiter::for</c> with a closure that takes the
    /// job), used by the <c>RateLimited</c> job middleware. Separate from <see cref="For(string, Func{Request, RateLimit})"/>
    /// because a C# lambda cannot take either a request or a job.
    /// </summary>
    public RateLimiter ForJobs(string name, Func<object, RateLimit> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _jobLimiters[name] = job => [callback(job)];
        return this;
    }

    /// <summary>M16: a named job limiter returning several limits.</summary>
    public RateLimiter ForJobs(string name, Func<object, IReadOnlyList<RateLimit>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _jobLimiters[name] = callback;
        return this;
    }

    /// <summary>M16: the named job limiter, or null.</summary>
    public Func<object, IReadOnlyList<RateLimit>>? JobLimiter(string name) => _jobLimiters.TryGetValue(name, out var limiter) ? limiter : null;

    /// <summary>
    /// The named limiter, or null. As in Laravel, limits of one result that share a key get their
    /// <see cref="RateLimit.FallbackKey"/> so they count separately.
    /// </summary>
    public Func<Request, IReadOnlyList<RateLimit>>? Limiter(string name)
    {
        if (!_limiters.TryGetValue(name, out var limiter))
            return null;
        return request =>
        {
            var limits = limiter(request);
            if (limits.Count < 2)
                return limits;
            var duplicates = limits.GroupBy(static l => l.Key, StringComparer.Ordinal).Where(static g => g.Count() > 1).Select(static g => g.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var limit in limits)
            {
                if (duplicates.Contains(limit.Key))
                    limit.Key = limit.FallbackKey();
            }
            return limits;
        };
    }

    /// <summary>
    /// Runs the callback and counts a hit, unless the key has no attempts left. Atomic, unlike Laravel's check-then-hit:
    /// the hit is counted first, so of N concurrent callers on a limit of N exactly N run. A caller over the limit, or
    /// whose callback throws, takes its hit back, so the count matches Laravel's (blocked and failed calls do not count).
    /// </summary>
    public async ValueTask<RateLimitAttempt<T>> AttemptAsync<T>(string key, int maxAttempts, Func<CancellationToken, ValueTask<T>> callback, Ttl? decay = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var window = decay ?? 60;
        if (await HitAsync(key, window, ct).ConfigureAwait(false) > maxAttempts)
        {
            await TakeBackHitAsync(key).ConfigureAwait(false);
            return new(false, default);
        }
        try
        {
            return new(true, await callback(ct).ConfigureAwait(false));
        }
        catch
        {
            await TakeBackHitAsync(key).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>True when the key has used its attempts and its window has not ended. Resets an ended window.</summary>
    public async ValueTask<bool> TooManyAttemptsAsync(string key, int maxAttempts, CancellationToken ct = default)
    {
        if (await AttemptsAsync(key, ct).ConfigureAwait(false) >= maxAttempts)
        {
            if (await Cache.HasAsync(CleanRateLimiterKey(key) + ":timer", ct).ConfigureAwait(false))
                return true;
            await ResetAttemptsAsync(key, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>Counts one hit, starting a window of <paramref name="decay"/> (60 seconds) if none is open.</summary>
    public ValueTask<long> HitAsync(string key, Ttl? decay = null, CancellationToken ct = default) => IncrementAsync(key, decay, 1, ct);

    /// <summary>
    /// Laravel's <c>increment</c>: open the window, then add to the count, starting it if the window has none. The count
    /// is one atomic step on every built-in store (<see cref="CacheRepository.IncrementOrCreateAsync"/>), where Laravel
    /// only makes it atomic on Redis; concurrent hits never lose a count or reset one.
    /// </summary>
    public async ValueTask<long> IncrementAsync(string key, Ttl? decay = null, long amount = 1, CancellationToken ct = default)
    {
        key = CleanRateLimiterKey(key);
        var seconds = (decay ?? 60).ToSeconds(Time);
        await Cache.AddAsync(key + ":timer", Time.GetUtcNow().ToUnixTimeSeconds() + seconds, seconds, ct).ConfigureAwait(false);
        return await Cache.IncrementOrCreateAsync(key, amount, seconds, ct).ConfigureAwait(false);
    }

    public ValueTask<long> DecrementAsync(string key, Ttl? decay = null, long amount = 1, CancellationToken ct = default)
        => IncrementAsync(key, decay, -amount, ct);

    /// <summary>
    /// Takes one counted hit back, for a request that was refused or failed. Only a live count changes: when the window
    /// ended between the hit and the take-back, nothing is written, so no new window opens at -1.
    /// </summary>
    public async ValueTask TakeBackHitAsync(string key)
        => await Cache.IncrementIfLiveAsync(CleanRateLimiterKey(key), -1, CancellationToken.None).ConfigureAwait(false);

    /// <summary>The hits counted in the current window.</summary>
    public async ValueTask<long> AttemptsAsync(string key, CancellationToken ct = default)
        => await Cache.GetAsync(CleanRateLimiterKey(key), 0L, ct).ConfigureAwait(false);

    public ValueTask<bool> ResetAttemptsAsync(string key, CancellationToken ct = default) => Cache.ForgetAsync(CleanRateLimiterKey(key), ct);

    /// <summary>Attempts left in the window, never negative.</summary>
    public async ValueTask<long> RemainingAsync(string key, int maxAttempts, CancellationToken ct = default)
        => Math.Max(0, maxAttempts - await AttemptsAsync(key, ct).ConfigureAwait(false));

    public ValueTask<long> RetriesLeftAsync(string key, int maxAttempts, CancellationToken ct = default) => RemainingAsync(key, maxAttempts, ct);

    /// <summary>Forgets the count and the window.</summary>
    public async ValueTask ClearAsync(string key, CancellationToken ct = default)
    {
        await ResetAttemptsAsync(key, ct).ConfigureAwait(false);
        await Cache.ForgetAsync(CleanRateLimiterKey(key) + ":timer", ct).ConfigureAwait(false);
    }

    /// <summary>Seconds until the window ends, never negative.</summary>
    public async ValueTask<long> AvailableInAsync(string key, CancellationToken ct = default)
    {
        var timer = await Cache.GetAsync(CleanRateLimiterKey(key) + ":timer", 0L, ct).ConfigureAwait(false);
        return Math.Max(0, timer - Time.GetUtcNow().ToUnixTimeSeconds());
    }

    /// <summary>Laravel's key cleaning: HTML entities reduced to their first letter (<c>jôhn</c> → <c>john</c>).</summary>
    public static string CleanRateLimiterKey(string key) => RateLimiterKeys.Clean(key);
}
