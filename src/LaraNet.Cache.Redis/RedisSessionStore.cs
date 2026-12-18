using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace LaraNet.Cache.Redis;

/// <summary>
/// M25: Laravel's <c>redis</c> session driver. One key per session, <c>{prefix}{id}</c>, holding the session as JSON
/// and expiring with the idle timeout. The cookie carries only the encrypted ID.
/// </summary>
/// <remarks>
/// Laravel's driver is its cache handler over the Redis cache store (<c>SETEX</c>). This store differs where that
/// helps security: a new session is written with <c>SET ... NX</c> and an existing one with <c>SET ... XX</c>, so a
/// save never re-creates a session another request deleted (logout, regeneration), atomically, and an ID collision
/// is refused. Only IDs the framework issued (43 base64url characters) are looked up, and the stored session must
/// name the key's own ID, so a tampered cookie can never read another key.
/// </remarks>
public sealed class RedisSessionStore : ISessionStore
{
    private readonly IConnectionMultiplexer _redis;
    private readonly int _database;
    private readonly TimeProvider _time;

    /// <param name="redis">The connection (Laravel's <c>session.connection</c>).</param>
    /// <param name="prefix">Prepended to every key; <c>laranet_session:</c> by default.</param>
    /// <param name="database">The Redis database; the connection's default when -1.</param>
    /// <param name="time">The clock, for tests.</param>
    public RedisSessionStore(IConnectionMultiplexer redis, string prefix = DefaultPrefix, int database = -1, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(redis);
        _redis = redis;
        Prefix = prefix ?? string.Empty;
        _database = database;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The default key prefix.</summary>
    public const string DefaultPrefix = "laranet_session:";

    /// <summary>The key prefix.</summary>
    public string Prefix { get; }

    private IDatabase Db => _redis.GetDatabase(_database);

    /// <summary>The key for <paramref name="id"/>, or null when the ID is not one the framework could have issued.</summary>
    public string? KeyOf(string id) => SessionIdFormat.IsWellFormed(id) ? Prefix + id : null;

    public async ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
    {
        if (KeyOf(cookieValue) is not { } key)
            return null;
        var payload = await Db.StringGetAsync(key).ConfigureAwait(false);
        if (payload.IsNullOrEmpty)
            return null;
        return SessionSerializer.Deserialize(payload.ToString()) is { } state && state.Id == cookieValue ? state : null;
    }

    public async ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        if (KeyOf(state.Id) is not { } key)
            throw new InvalidOperationException("The session ID is not one the framework issued.");
        var ttl = expiresAt - _time.GetUtcNow();
        if (ttl < TimeSpan.FromSeconds(1))
            return null;
        var payload = SessionSerializer.Serialize(state);
        var written = await Db.StringSetAsync(key, payload, ttl, exists ? When.Exists : When.NotExists).ConfigureAwait(false);
        if (written)
            return state.Id;
        if (!exists)
            throw new InvalidOperationException("Session ID collision.");
        return null;
    }

    public async ValueTask DestroyAsync(string id, CancellationToken ct)
    {
        if (KeyOf(id) is { } key)
            await Db.KeyDeleteAsync(key).ConfigureAwait(false);
    }
}

/// <summary>Registration for <see cref="RedisSessionStore"/>.</summary>
public static class RedisSessionServiceCollectionExtensions
{
    /// <summary>
    /// Keeps web sessions in Redis, on the <see cref="IConnectionMultiplexer"/> registered in the container (or the one
    /// <paramref name="connection"/> returns). Call after <c>AddWeb()</c>.
    /// </summary>
    public static IServiceCollection AddRedisSessions(
        this IServiceCollection services,
        Func<IServiceProvider, IConnectionMultiplexer>? connection = null,
        string prefix = RedisSessionStore.DefaultPrefix,
        int database = -1)
        => services.AddSessionStore(sp => new RedisSessionStore(
            connection?.Invoke(sp) ?? sp.GetRequiredService<IConnectionMultiplexer>(),
            prefix,
            database,
            sp.GetService<TimeProvider>()));
}
