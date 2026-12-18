using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Cache;

/// <summary>Settings for <see cref="ThrottleRequests"/>.</summary>
public sealed class ThrottleOptions
{
    /// <summary>
    /// The signed-in user's identifier for the request signature, or null for a guest (then the client IP is used).
    /// Defaults to the identifier of the user the default guard resolved for this request (any guard: session, token,
    /// Sanctum, once <c>Requires.Auth(...)</c> has run), then to the session user ID on web routes. Laravel uses
    /// <c>$request->user()->getAuthIdentifier()</c>, and its middleware priority runs <c>auth</c> before
    /// <c>throttle</c>; LaraNet runs route middleware in the order given, so declare <c>Requires.Auth</c> first.
    /// </summary>
    public Func<Request, string?> UserIdentifier { get; set; } = DefaultUserIdentifier;

    /// <summary>Hash the cache keys (Laravel's <c>ThrottleRequests::shouldHashKeys</c>, true by default).</summary>
    public bool HashKeys { get; set; } = true;

    private static string? DefaultUserIdentifier(Request request)
        => request.GetItem<string>(Auth.AuthManager.UserIdItemKey)
            ?? (Web.SessionRequestExtensions.IsWeb(request) ? Web.SessionAuth.UserId(request) : null);
}

/// <summary>Thrown when <c>Throttle.Using(name)</c> names a limiter that was never registered (Laravel's <c>MissingRateLimiterException</c>).</summary>
public sealed class MissingRateLimiterException : InvalidOperationException
{
    public MissingRateLimiterException(string name) : base($"Rate limiter [{name}] is not defined.") { }

    public MissingRateLimiterException() { }

    public MissingRateLimiterException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Middleware factories for <see cref="ThrottleRequests"/>, Laravel's <c>throttle</c> middleware:
/// <code>
/// limiter.For("uploads", request => RateLimit.PerMinute(10).By(request.UserId() ?? ip));
/// web.Post("/uploads", handler, Throttle.Using("uploads"));
/// router.Prefix("api").Middleware(Throttle.With(60, 1)).Group(api => ...);
/// </code>
/// </summary>
public static class Throttle
{
    /// <summary><c>throttle:name</c>: the limits of the named limiter registered with <see cref="RateLimiter.For(string, Func{Request, RateLimit})"/>.</summary>
    public static Func<IServiceProvider, IMiddleware> Using(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return Http.MiddlewareFactory.Tag(
            services => new ThrottleRequests(services.GetRequiredService<RateLimiter>(), services.GetRequiredService<ThrottleOptions>(), name),
            typeof(ThrottleRequests));
    }

    /// <summary>
    /// M25: the <c>throttle</c> alias's parameters, as <c>ThrottleRequests::handle($request, $next, $maxAttempts = 60,
    /// $decayMinutes = 1, $prefix = '')</c> reads them: one non-numeric parameter names a limiter (<c>throttle:api</c>);
    /// otherwise the maximum attempts (<c>60</c>, or <c>60|120</c> for guests|users), the decay in minutes and a key prefix.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> FromParameters(string[] parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Length == 1 && parameters[0].Length > 0 && !parameters[0].Contains('|') &&
            !int.TryParse(parameters[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return Using(parameters[0]);
        var max = 60;
        int? userMax = null;
        if (parameters.Length > 0 && parameters[0].Length > 0)
        {
            var bar = parameters[0].IndexOf('|');
            max = ParseInt(bar < 0 ? parameters[0] : parameters[0][..bar], "maximum attempts");
            if (bar >= 0)
                userMax = ParseInt(parameters[0][(bar + 1)..], "maximum attempts for signed-in users");
        }
        var decay = parameters.Length > 1 && parameters[1].Length > 0 ? ParseInt(parameters[1], "decay minutes") : 1;
        var prefix = parameters.Length > 2 ? parameters[2] : string.Empty;
        return With(max, decay, prefix, userMax);
    }

    private static int ParseInt(string value, string what)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"throttle: the {what} must be a whole number (got '{value}'). Named limiters take a single parameter: throttle:api.");

    /// <summary>
    /// <c>throttle:60,1,prefix</c>: <paramref name="maxAttempts"/> per <paramref name="decayMinutes"/> for each user or IP.
    /// <paramref name="userMaxAttempts"/> is Laravel's <c>60|120</c> form: a different limit for signed-in users.
    /// </summary>
    public static Func<IServiceProvider, IMiddleware> With(int maxAttempts = 60, int decayMinutes = 1, string prefix = "", int? userMaxAttempts = null)
        => Http.MiddlewareFactory.Tag(services => new ThrottleRequests(
            services.GetRequiredService<RateLimiter>(),
            services.GetRequiredService<ThrottleOptions>(),
            null,
            maxAttempts,
            decayMinutes,
            prefix,
            userMaxAttempts), typeof(ThrottleRequests));
}

/// <summary>
/// Laravel's <c>ThrottleRequests</c>: counts each request against its limits and answers 429 <c>Too Many Attempts.</c>
/// with <c>Retry-After</c>, <c>X-RateLimit-Reset</c>, <c>X-RateLimit-Limit</c> and <c>X-RateLimit-Remaining</c> once a
/// limit is used up. Successful responses get <c>X-RateLimit-Limit</c> and <c>X-RateLimit-Remaining</c>.
/// </summary>
public sealed class ThrottleRequests : IMiddleware
{
    private readonly RateLimiter _limiter;
    private readonly ThrottleOptions _options;
    private readonly string? _name;
    private readonly int _maxAttempts;
    private readonly int _decayMinutes;
    private readonly string _prefix;
    private readonly int? _userMaxAttempts;

    public ThrottleRequests(
        RateLimiter limiter,
        ThrottleOptions options,
        string? name,
        int maxAttempts = 60,
        int decayMinutes = 1,
        string prefix = "",
        int? userMaxAttempts = null)
    {
        _limiter = limiter;
        _options = options;
        _name = name;
        _maxAttempts = maxAttempts;
        _decayMinutes = decayMinutes;
        _prefix = prefix;
        _userMaxAttempts = userMaxAttempts;
    }

    private readonly record struct AppliedLimit(string Key, int MaxAttempts, int DecaySeconds, RateLimit? Source);

    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        AppliedLimit[] limits;
        if (_name is not null)
        {
            var limiter = _limiter.Limiter(_name) ?? throw new MissingRateLimiterException(_name);
            var resolved = limiter(request);
            if (resolved.Count == 0 || resolved.All(static l => l.IsUnlimited))
                return await next(request).ConfigureAwait(false);
            limits = [.. resolved.Where(static l => !l.IsUnlimited).Select(l => new AppliedLimit(
                _options.HashKeys ? Md5(_name + l.Key) : _name + ":" + l.Key, l.MaxAttempts, l.DecaySeconds, l))];
        }
        else
        {
            var user = _options.UserIdentifier(request);
            var max = user is not null && _userMaxAttempts is { } forUsers ? forUsers : _maxAttempts;
            limits = [new AppliedLimit(_prefix + Signature(request, user), max, 60 * _decayMinutes, null)];
        }

        var ct = request.Aborted;
        foreach (var limit in limits)
        {
            if (limit.Source?.AfterCallback is not null)
            {
                // An after-callback limit counts only once the response is known, so it stays Laravel's
                // check-then-hit: a burst can pass it by up to the number of concurrent requests.
                if (await _limiter.TooManyAttemptsAsync(limit.Key, limit.MaxAttempts, ct).ConfigureAwait(false))
                    return await TooManyAttemptsAsync(request, limit, ct).ConfigureAwait(false);
                continue;
            }
            // Count first, then compare (ThrottleRequestsWithRedis's order): the count is atomic, so of N concurrent
            // requests on a limit of N exactly N pass. A refused request takes its hit back, so it is not counted,
            // as in Laravel, where tooManyAttempts refuses it before hit.
            if (await _limiter.HitAsync(limit.Key, limit.DecaySeconds, ct).ConfigureAwait(false) > limit.MaxAttempts)
            {
                await _limiter.TakeBackHitAsync(limit.Key).ConfigureAwait(false);
                return await TooManyAttemptsAsync(request, limit, ct).ConfigureAwait(false);
            }
        }

        var response = await next(request).ConfigureAwait(false);
        foreach (var limit in limits)
        {
            if (limit.Source?.AfterCallback is { } after && after(response))
                await _limiter.HitAsync(limit.Key, limit.DecaySeconds, ct).ConfigureAwait(false);
            var remaining = await _limiter.RetriesLeftAsync(limit.Key, limit.MaxAttempts, ct).ConfigureAwait(false);
            // With several limits, the most restrictive remaining count wins (Laravel's getHeaders check).
            if (response.GetHeader("X-RateLimit-Remaining") is { } existing &&
                long.TryParse(existing, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current) && current <= remaining)
                continue;
            response = response
                .WithHeader("X-RateLimit-Limit", limit.MaxAttempts.ToString(CultureInfo.InvariantCulture))
                .WithHeader("X-RateLimit-Remaining", remaining.ToString(CultureInfo.InvariantCulture));
        }
        return response;
    }

    private async ValueTask<Response> TooManyAttemptsAsync(Request request, AppliedLimit limit, CancellationToken ct)
    {
        var retryAfter = await _limiter.AvailableInAsync(limit.Key, ct).ConfigureAwait(false);
        var reset = _limiter.Cache.Context.Time.GetUtcNow().ToUnixTimeSeconds() + retryAfter;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-RateLimit-Limit"] = limit.MaxAttempts.ToString(CultureInfo.InvariantCulture),
            ["X-RateLimit-Remaining"] = "0",
            ["Retry-After"] = retryAfter.ToString(CultureInfo.InvariantCulture),
            ["X-RateLimit-Reset"] = reset.ToString(CultureInfo.InvariantCulture)
        };
        // Laravel returns a Limit::response() callback's response as it is: the callback gets the headers to use or not.
        if (limit.Source?.ResponseCallback is { } custom)
            return custom(request, headers);
        var response = Response.Error("Too Many Attempts.", 429);
        foreach (var (name, value) in headers)
            response = response.WithHeader(name, value);
        return response;
    }

    /// <summary>Laravel's request signature: <c>sha1(user id)</c>, or <c>sha1(domain|ip)</c> for a guest (LaraNet routes have no domain).</summary>
    private string Signature(Request request, string? user)
    {
        var value = user ?? "|" + (request.ClientIp() ?? string.Empty);
        return _options.HashKeys ? Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(value))) : value;
    }

    private static string Md5(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));
}
