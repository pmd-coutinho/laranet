using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Cache;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Queue.Middleware;

/// <summary>
/// Runs one job at a time per key (Laravel's <c>WithoutOverlapping</c>): a cache lock on
/// <c>laravel-queue-overlap:{class}:{key}</c>. An overlapping job is released after <see cref="ReleaseAfterSeconds"/>
/// (at once by default), or deleted after <see cref="DontRelease"/>.
/// </summary>
public sealed class WithoutOverlapping(string key = "", int? releaseAfter = 0, int expiresAfter = 0) : IJobMiddleware
{
    public string Key { get; } = key;

    public int? ReleaseAfterSeconds { get; private set; } = releaseAfter;

    public int ExpiresAfter { get; private set; } = expiresAfter;

    public string Prefix { get; private set; } = "laravel-queue-overlap:";

    public bool ShareKeyAcrossJobs { get; private set; }

    public WithoutOverlapping ReleaseAfter(int seconds)
    {
        ReleaseAfterSeconds = seconds;
        return this;
    }

    public WithoutOverlapping DontRelease()
    {
        ReleaseAfterSeconds = null;
        return this;
    }

    public WithoutOverlapping ExpireAfter(int seconds)
    {
        ExpiresAfter = seconds;
        return this;
    }

    public WithoutOverlapping WithPrefix(string prefix)
    {
        Prefix = prefix;
        return this;
    }

    /// <summary>One lock for every job class with this key (<c>shared()</c>).</summary>
    public WithoutOverlapping Shared()
    {
        ShareKeyAcrossJobs = true;
        return this;
    }

    public string GetLockKey(Job job)
        => Prefix + (ShareKeyAcrossJobs ? string.Empty : (job.GetType().FullName + ":")) + Key;

    public async ValueTask HandleAsync(Job job, Func<Job, ValueTask> next)
    {
        var cache = Cache(job);
        var @lock = cache.Lock(GetLockKey(job), ExpiresAfter);
        if (await @lock.GetAsync().ConfigureAwait(false))
        {
            try
            {
                await next(job).ConfigureAwait(false);
            }
            finally
            {
                await @lock.ReleaseAsync().ConfigureAwait(false);
            }
        }
        else if (ReleaseAfterSeconds is { } release)
        {
            await job.ReleaseAsync(release).ConfigureAwait(false);
        }
    }

    internal static CacheRepository Cache(Job job)
        => job.CurrentJob?.Services.GetService<CacheManager>()?.Store()
           ?? throw new InvalidOperationException("Job middleware needs a cache: call services.AddCache(...).");
}

/// <summary>
/// Rate limits a job with a named limiter registered with <c>RateLimiter.ForJobs</c> (Laravel's <c>RateLimited</c>):
/// over the limit, the job is released until the limit allows it again, or deleted after <see cref="DontRelease"/>.
/// </summary>
public sealed class RateLimited(string limiterName) : IJobMiddleware
{
    public string LimiterName { get; } = limiterName;

    public bool ShouldRelease { get; private set; } = true;

    public int? ReleaseAfterSeconds { get; private set; }

    public RateLimited DontRelease()
    {
        ShouldRelease = false;
        return this;
    }

    public RateLimited ReleaseAfter(int seconds)
    {
        ReleaseAfterSeconds = seconds;
        return this;
    }

    public async ValueTask HandleAsync(Job job, Func<Job, ValueTask> next)
    {
        var limiter = job.CurrentJob?.Services.GetService<RateLimiter>()
            ?? throw new InvalidOperationException("RateLimited needs the rate limiter: call services.AddCache(...).");
        if (limiter.JobLimiter(LimiterName) is not { } named)
        {
            await next(job).ConfigureAwait(false);
            return;
        }
        var limits = named(job);
        if (limits.All(static l => l.IsUnlimited))
        {
            await next(job).ConfigureAwait(false);
            return;
        }
        foreach (var limit in limits)
        {
            var key = Md5(LimiterName + limit.Key);
            if (await limiter.TooManyAttemptsAsync(key, limit.MaxAttempts).ConfigureAwait(false))
            {
                // Laravel: $this->releaseAfter ?: $this->getTimeUntilNextRetry($key), so 0 means "computed".
                if (ShouldRelease)
                    await job.ReleaseAsync(ReleaseAfterSeconds is { } after && after != 0 ? after : await TimeUntilNextRetryAsync(limiter, key).ConfigureAwait(false)).ConfigureAwait(false);
                return;
            }
            await limiter.HitAsync(key, limit.DecaySeconds).ConfigureAwait(false);
        }
        await next(job).ConfigureAwait(false);
    }

    internal static string Md5(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Laravel's <c>getTimeUntilNextRetry</c>: the limiter's <c>availableIn</c> plus 3 seconds, so the job comes back after the window reset.</summary>
    internal static async ValueTask<int> TimeUntilNextRetryAsync(RateLimiter limiter, string key)
        => (int)await limiter.AvailableInAsync(key).ConfigureAwait(false) + 3;
}

/// <summary>
/// Backs off a job that keeps throwing (Laravel's <c>ThrottlesExceptions</c>): after <see cref="MaxAttempts"/>
/// exceptions within <see cref="DecaySeconds"/>, the job is released until the window ends instead of running.
/// </summary>
public sealed class ThrottlesExceptions(int maxAttempts = 10, int decaySeconds = 600) : IJobMiddleware
{
    public int MaxAttempts { get; } = maxAttempts;

    public int DecaySeconds { get; } = decaySeconds;

    public int RetryAfterMinutes { get; private set; }

    public string? Key { get; private set; }

    public bool ByJobId { get; private set; }

    public Func<Exception, bool>? WhenCallback { get; private set; }

    public Func<Exception, bool>? DeleteWhenCallback { get; private set; }

    private readonly List<Func<Exception, bool>> _failWhen = [];

    public Func<Exception, bool>? ReportCallback { get; private set; }

    public string Prefix { get; private set; } = "laravel_throttles_exceptions:";

    /// <summary>Minutes to wait before retrying after an exception (<c>backoff()</c>).</summary>
    public ThrottlesExceptions Backoff(int minutes)
    {
        RetryAfterMinutes = minutes;
        return this;
    }

    public ThrottlesExceptions By(string key)
    {
        Key = key;
        return this;
    }

    /// <summary>Throttle each queued job on its own (its uuid) instead of the whole job class (<c>byJob()</c>).</summary>
    public ThrottlesExceptions ByJob()
    {
        ByJobId = true;
        return this;
    }

    /// <summary>Only throttle exceptions this accepts; others are rethrown (<c>when()</c>).</summary>
    public ThrottlesExceptions When(Func<Exception, bool> callback)
    {
        WhenCallback = callback;
        return this;
    }

    /// <summary>Delete the job instead of releasing it on these exceptions (<c>deleteWhen()</c>).</summary>
    public ThrottlesExceptions DeleteWhen(Func<Exception, bool> callback)
    {
        DeleteWhenCallback = callback;
        return this;
    }

    /// <summary>Delete the job instead of releasing it on exceptions of this type (<c>deleteWhen(Exception::class)</c>).</summary>
    public ThrottlesExceptions DeleteWhen(Type exceptionType) => DeleteWhen(exceptionType.IsInstanceOfType);

    /// <summary>Fail the job for good instead of releasing it on these exceptions (<c>failWhen()</c>); may be called more than once.</summary>
    public ThrottlesExceptions FailWhen(Func<Exception, bool> callback)
    {
        _failWhen.Add(callback);
        return this;
    }

    /// <summary>Fail the job for good on exceptions of this type (<c>failWhen(Exception::class)</c>).</summary>
    public ThrottlesExceptions FailWhen(Type exceptionType) => FailWhen(exceptionType.IsInstanceOfType);

    /// <summary>Report throttled exceptions (<c>report()</c>).</summary>
    public ThrottlesExceptions Report(Func<Exception, bool>? callback = null)
    {
        ReportCallback = callback ?? (static _ => true);
        return this;
    }

    public ThrottlesExceptions WithPrefix(string prefix)
    {
        Prefix = prefix;
        return this;
    }

    public string GetKey(Job job)
    {
        if (Key is not null)
            return Prefix + Key;
        // Laravel: byJob() keys on the queued job's uuid (one queued job, not every job of the type); the default
        // keys on hash('xxh128', displayName()). LaraNet hashes with MD5: the same input, another digest.
        if (ByJobId)
            return Prefix + (job.CurrentJob?.Uuid ?? RateLimited.Md5(job.GetType().FullName + "-" + job.UniqueId));
        return Prefix + RateLimited.Md5(job.DisplayName);
    }

    public async ValueTask HandleAsync(Job job, Func<Job, ValueTask> next)
    {
        var limiter = job.CurrentJob?.Services.GetService<RateLimiter>()
            ?? throw new InvalidOperationException("ThrottlesExceptions needs the rate limiter: call services.AddCache(...).");
        var key = GetKey(job);
        if (await limiter.TooManyAttemptsAsync(key, MaxAttempts).ConfigureAwait(false))
        {
            await job.ReleaseAsync(await RateLimited.TimeUntilNextRetryAsync(limiter, key).ConfigureAwait(false)).ConfigureAwait(false);
            return;
        }
        try
        {
            await next(job).ConfigureAwait(false);
            await limiter.ClearAsync(key).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (WhenCallback is { } when && !when(error))
                throw;
            if (ReportCallback is { } report && report(error))
                job.CurrentJob?.Services.GetService<ILogger<ThrottlesExceptions>>()?.LogError(error, "{Job} threw and is throttled", job.DisplayName);
            if (DeleteWhenCallback is { } deleteWhen && deleteWhen(error))
            {
                await job.DeleteAsync().ConfigureAwait(false);
                return;
            }
            if (_failWhen.Any(f => f(error)))
            {
                await job.FailAsync(error).ConfigureAwait(false);
                return;
            }
            await limiter.HitAsync(key, DecaySeconds).ConfigureAwait(false);
            await job.ReleaseAsync(RetryAfterMinutes * 60).ConfigureAwait(false);
        }
    }
}

/// <summary>Skips the job (it is deleted without running) when a condition holds (Laravel's <c>Skip</c>).</summary>
public sealed class Skip : IJobMiddleware
{
    private readonly Func<bool> _skip;

    private Skip(Func<bool> skip) => _skip = skip;

    public static Skip When(bool condition) => new(() => condition);

    public static Skip When(Func<bool> condition) => new(condition);

    public static Skip Unless(bool condition) => new(() => !condition);

    public static Skip Unless(Func<bool> condition) => new(() => !condition());

    public ValueTask HandleAsync(Job job, Func<Job, ValueTask> next) => _skip() ? ValueTask.CompletedTask : next(job);
}

/// <summary>Skips a batched job whose batch was cancelled (Laravel's <c>SkipIfBatchCancelled</c>).</summary>
public sealed class SkipIfBatchCancelled : IJobMiddleware
{
    public async ValueTask HandleAsync(Job job, Func<Job, ValueTask> next)
    {
        if (await job.BatchCancelledAsync().ConfigureAwait(false))
            return;
        await next(job).ConfigureAwait(false);
    }
}

/// <summary>Fails the job for good on these exceptions instead of retrying it (Laravel's <c>FailOnException</c>).</summary>
public sealed class FailOnException : IJobMiddleware
{
    private readonly Func<Exception, Job, bool> _shouldFail;

    public FailOnException(params Type[] exceptionTypes)
        => _shouldFail = (error, _) => exceptionTypes.Any(t => t.IsInstanceOfType(error));

    public FailOnException(Func<Exception, Job, bool> shouldFail) => _shouldFail = shouldFail;

    public async ValueTask HandleAsync(Job job, Func<Job, ValueTask> next)
    {
        try
        {
            await next(job).ConfigureAwait(false);
        }
        catch (Exception error) when (_shouldFail(error, job))
        {
            await job.FailAsync(error).ConfigureAwait(false);
            throw;
        }
    }
}
