# Cache

## Cache

`LaraNet.Core.Cache` is Laravel's cache with C# names: the same operations, expiry rules, locks, events and rate
limiter, with the array, file, database, Redis, null and failover stores. The memcached, DynamoDB, APC, Octane
and `session` stores are left out. Every operation is asynchronous, and values are typed and stored as JSON from your source-generated
`JsonSerializerContext`, so the cache stays reflection-free and AOT-clean. The [parity table](../parity/cache.md)
maps each Laravel method to its LaraNet equivalent; the [M13 decision](../decisions/2026-12-15-m13-cache.md)
explains the differences.

```csharp
// config/cache.php
services.AddCache(cache =>
{
    cache.Default = "database";
    cache.Prefix = "app_";
    cache.AddArray();
    cache.AddFile("file", "/var/cache/app");
    cache.AddDatabase(dataSource: sp => sp.GetRequiredService<NpgsqlDataSource>()); // tables: cache, cache_locks
    cache.AddRedis(connection: sp => redis);                                         // LaraNet.Cache.Redis package
    cache.AddFailover("failover", "redis", "database");
    cache.AddJsonContext(AppJsonContext.Default);                                    // your cached types
});
```

Inject `CacheRepository` (the default store) or `CacheManager` (`Store("redis")`), or use `request.Cache()` in an action:

```csharp
var posts = await request.Cache().RememberAsync("posts:published", TimeSpan.FromMinutes(10),
    async ct => await LoadPostsAsync(db, ct));                                  // Cache::remember
await request.Cache().PutAsync("visits", 1, ttl: 60);                           // int seconds, TimeSpan or DateTimeOffset
var visits = await request.Cache().IncrementAsync("visits");
var stats = await request.Cache().FlexibleAsync("stats", fresh: 5, stale: 60, LoadStatsAsync); // stale-while-revalidate
await request.Cache().Tags("people", "authors").PutAsync("ada", author, 3600);  // array and redis stores
var memo = request.CacheMemo();                                                 // Cache::memo(), for this request
```

A `null` TTL stores forever and a TTL of zero or less forgets the key, as in Laravel. A stored `null` reads as a miss.
Expiry reads the registered `TimeProvider`, so tests can move the clock. `FlexibleAsync` returns the stale value and
refreshes in the background, once per key per process; its overload with an `IServiceProvider` parameter gives the
refresh its own DI scope, because the request's is gone by then. On a missing key, concurrent `RememberAsync` and
`FlexibleAsync` callers in one process share one callback run (single-flight; Laravel runs it per caller). Reading a
value as the wrong type throws `InvalidOperationException` naming the key. The array store is per process and sweeps
expired entries once a minute; the database store prunes expired rows by lottery and with `PruneExpiredAsync()`.

**Locks.** `Lock(name, seconds)` returns an `AtomicLock` with `GetAsync`, `GetAsync(callback)`, `BlockAsync(seconds,
callback)`, `ReleaseAsync` (owner only), `ForceReleaseAsync` and `Owner`; `RestoreLock(name, owner)` releases it from
another process. `WithoutOverlappingAsync` and `Funnel(name).Limit(n).ThenAsync(...)` build on them.

**Rate limiting.** Register named limiters on the `RateLimiter` at startup (in a provider's `Boot`) and put the `throttle` middleware on routes
or groups:

```csharp
limiter.For("uploads", request => RateLimit.PerMinute(10).By(request.UserId() ?? "guest"));
router.Post("/uploads", UploadController_Store, Throttle.Using("uploads"));
router.Prefix("api").Middleware(Throttle.With(maxAttempts: 60, decayMinutes: 1)).Group(api => ...);
```

A limited request gets a 429 with `Retry-After`, `X-RateLimit-Limit`, `X-RateLimit-Remaining` and `X-RateLimit-Reset`;
a `RateLimit.Response(...)` callback's response is sent as it is. `RateLimiter` also has `AttemptAsync`,
`TooManyAttemptsAsync`, `HitAsync`, `AvailableInAsync` and `ClearAsync` for use in code. Counting is atomic on the
array, file, database and redis stores, and `throttle` and `AttemptAsync` count before they compare, so of N
concurrent requests on a limit of N exactly N pass (Laravel's non-Redis limiter can let a burst through). A limit with
`After(...)` counts after the response and keeps Laravel's check-then-hit.

**Events and sessions.** `services.AddEvents(events => events.Listen<CacheMissed>(e => ...))` receives `CacheHit`,
`CacheMissed`, `KeyWritten`, `KeyForgotten` and the other cache events. `services.AddCacheSessions()` stores M9
sessions in the cache.
