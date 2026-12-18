using LaraNet.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Web;

/// <summary>
/// M25: Laravel's <c>config/session.php</c>, read when the application has a <c>session</c> configuration file and
/// uses <c>AddWeb()</c>. Keys the file sets override <see cref="WebOptions"/>; keys it leaves out keep the options'
/// values. A session store registered in code (<c>AddSessionStore</c>, <c>AddRedisSessions</c> ...) wins over
/// <c>session.driver</c>.
/// </summary>
internal static class SessionConfig
{
    private static int Strictness(SameSiteMode mode) => mode switch
    {
        SameSiteMode.Strict => 3,
        SameSiteMode.Lax => 2,
        SameSiteMode.None => 1,
        _ => 0,
    };

    public static void Apply(IServiceCollection services)
    {
        if (services.LastOrDefault(static d => d.ServiceType == typeof(ConfigRepository))?.ImplementationInstance is not ConfigRepository config ||
            services.FirstOrDefault(static d => d.ServiceType == typeof(WebOptions))?.ImplementationInstance is not WebOptions web ||
            !config.Has("session"))
            return;

        if (Number(config, "session.lifetime") is { } minutes && minutes > 0)
            web.IdleTimeout = TimeSpan.FromMinutes(minutes);
        if (config.Get("session.cookie") is string { Length: > 0 } cookie)
            web.SessionCookieName = cookie;
        if (config.Get("session.lottery") is IList<object?> { Count: 2 } lottery &&
            lottery[0] is long chances && lottery[1] is long outOf)
        {
            web.SessionLotteryChances = (int)Math.Clamp(chances, 0, int.MaxValue);
            web.SessionLotteryOutOf = (int)Math.Clamp(outOf, 0, int.MaxValue);
        }
        // Security: the file never lowers a cookie policy. A null value is "not set" (Laravel's published file has
        // 'secure' => env('SESSION_SECURE_COOKIE'), null unless the variable is set), and Always set in code beats
        // the file's false, as Strict beats its lax.
        if (IsTruthy(config.Get("session.secure")))
            web.SecureCookies = CookieSecurePolicy.Always;
        if (config.Get("session.same_site") is string sameSite)
        {
            var fromFile = sameSite.ToLowerInvariant() switch
            {
                "strict" => SameSiteMode.Strict,
                "none" => SameSiteMode.None,
                _ => SameSiteMode.Lax,
            };
            // Untouched by code, the file chooses anything (none too, for a cross-site embed). Once code set it, even
            // to Lax, the file only ever raises it.
            if (!web.SameSiteSetInCode || Strictness(fromFile) > Strictness(web.SameSite))
                web.SetSameSiteFromFile(fromFile);
        }

        if (config.Get("session.driver") is not string driver || driver.Length == 0)
            return;
        // A store registered in code wins; only the default cookie store is replaced.
        var current = services.LastOrDefault(static d => d.ServiceType == typeof(ISessionStore));
        if (current is not null && current.ImplementationType != typeof(CookieSessionStore))
            return;
        switch (driver)
        {
            case "cookie":
                return;
            case "file":
                services.AddFileSessions(config.Get("session.files") as string);
                return;
            case "array":
                services.AddSessionStore(static sp => new InMemorySessionStore(sp.GetService<TimeProvider>()));
                return;
            case "redis" or "memcached" or "dynamodb" or "apc":
                // Laravel's CacheBasedSessionHandler over the cache store session.store (else the driver's name).
                var store = config.Get("session.store") as string ?? driver;
                services.AddSessionStore(sp => new Cache.CacheSessionStore(
                    sp.GetService<Cache.CacheManager>()?.Store(store)
                        ?? throw new InvalidOperationException($"session.driver is '{driver}', which keeps sessions in the cache store '{store}', but no cache is registered. Call services.AddCache(), or AddRedisSessions() from LaraNet.Cache.Redis."),
                    sp.GetService<TimeProvider>()));
                return;
            default:
                throw new InvalidOperationException(
                    $"session.driver '{driver}' has no store here: use cookie, file, array, redis (or another cache store), or register one in code " +
                    "(services.AddPostgresSessions() from LaraNet.Data for the database driver, services.AddSessionStore(...) for your own).");
        }
    }

    /// <summary>
    /// PHP's <c>(bool)</c>, which Symfony's <c>Cookie</c> applies to <c>'secure' => env('SESSION_SECURE_COOKIE')</c>:
    /// <c>true</c>, a non-zero number, or a string that is neither empty nor <c>"0"</c> (so <c>"1"</c>, <c>"on"</c>,
    /// <c>"yes"</c> and <c>"true"</c> make cookies <c>Secure</c>). Null, false, zero and <c>"0"</c> are not set.
    /// </summary>
    private static bool IsTruthy(object? value) => value switch
    {
        bool b => b,
        long l => l != 0,
        int i => i != 0,
        double d => d != 0,
        string s => s.Length != 0 && s != "0",
        _ => false,
    };

    private static double? Number(ConfigRepository config, string key) => config.Get(key) switch
    {
        long l => l,
        double d => d,
        string s when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };
}
