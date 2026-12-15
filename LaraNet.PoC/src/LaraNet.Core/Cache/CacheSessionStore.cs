using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Cache;

/// <summary>
/// Keeps browser sessions in a cache store (Laravel's <c>CacheBasedSessionHandler</c>, used by the <c>redis</c>,
/// <c>memcached</c> and <c>array</c> session drivers). The cookie carries only the encrypted session ID; the session
/// is stored under that ID and expires with the session's idle timeout.
/// </summary>
/// <remarks>
/// M9 requires that a save never re-creates a session deleted while the request ran (logout, regeneration). Laravel's
/// handler simply writes. This store checks that the entry still exists before updating it; the check and the write
/// are two cache operations, so a logout that lands between them can lose. The PostgreSQL session store has no such
/// window. Use this store for its speed and shared storage (Redis), not for revocation-critical sessions.
/// </remarks>
public sealed class CacheSessionStore(CacheRepository cache, TimeProvider? time = null, string prefix = "") : ISessionStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public CacheRepository Cache { get; } = cache ?? throw new ArgumentNullException(nameof(cache));

    public async ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
    {
        var payload = await Cache.GetAsync<string>(prefix + cookieValue, ct).ConfigureAwait(false);
        // The key is the ID; a payload naming another ID is corrupt, never a way to switch sessions.
        return payload is null ? null : SessionSerializer.Deserialize(payload) is { } state && state.Id == cookieValue ? state : null;
    }

    public async ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        var seconds = Ttl.Until(expiresAt).ToSeconds(_time);
        if (seconds <= 0)
            return null;
        var key = prefix + state.Id;
        var payload = SessionSerializer.Serialize(state);
        if (!exists)
            return await Cache.PutAsync(key, payload, seconds, ct).ConfigureAwait(false) ? state.Id : null;
        // Update only: a session destroyed after this request loaded it stays revoked.
        if (!await Cache.HasAsync(key, ct).ConfigureAwait(false))
            return null;
        return await Cache.PutAsync(key, payload, seconds, ct).ConfigureAwait(false) ? state.Id : null;
    }

    public async ValueTask DestroyAsync(string id, CancellationToken ct)
        => await Cache.ForgetAsync(prefix + id, ct).ConfigureAwait(false);
}

public static class CacheSessionServiceCollectionExtensions
{
    /// <summary>
    /// Stores web sessions in the cache store <paramref name="store"/> (the default store when null). Call after
    /// <c>AddWeb()</c> and <c>AddCache()</c>.
    /// </summary>
    public static IServiceCollection AddCacheSessions(this IServiceCollection services, string? store = null, string prefix = "")
        => services.AddSessionStore(sp => new CacheSessionStore(
            sp.GetRequiredService<CacheManager>().Store(store),
            sp.GetService<TimeProvider>(),
            prefix));
}
