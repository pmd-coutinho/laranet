# Cache parity with Laravel 12

The M13 parity table. Each public method of Laravel's `Cache` facade (`CacheManager` and `Repository`), the stores,
`Lock`, `RateLimiter`, `Limit` and the `throttle` middleware has its LaraNet equivalent or the reason it is left out.
The reference is Laravel 12.x (`laravel/framework` branch `12.x`, commit `59f7f3e`, 2026-12-14) and the
[cache documentation](https://laravel.com/docs/12.x/cache).

LaraNet's cache lives in `LaraNet.Core.Cache` (`src/LaraNet.Core/Cache`). The Redis store is in its own package,
`LaraNet.Cache.Redis`. The [M13 decision record](../decisions/2026-12-15-m13-cache.md) explains the design choices.

## Rules that apply everywhere

| Laravel | LaraNet | Why |
|---|---|---|
| Synchronous methods | Every operation that can reach a store is `async` and ends in `Async` (`GetAsync`, `PutAsync`) and takes an optional `CancellationToken` | .NET stores do network and file I/O; blocking a Kestrel thread on it is wrong. The array and null stores complete synchronously (`ValueTask`) |
| Any PHP value, `serialize()` | A typed value `T`, serialized to UTF-8 JSON with source-generated `System.Text.Json` metadata | No reflection, AOT-clean. Register your `JsonSerializerContext` with `cache.AddJsonContext(AppJsonContext.Default)`. Primitives, `string[]`, `List<string>` and `Dictionary<string, string>` are built in. An unregistered type throws `NotSupportedException` naming the type and the fix. A stored value that cannot be read as `T` (a string read as `int?`) throws `InvalidOperationException` naming the key and `T`, with the `JsonException` inside; Laravel returns whatever is stored. `NaN` and the infinities are written as the JSON strings `"NaN"` and `"Infinity"`, so they round-trip as PHP floats do |
| `null` means "not in the cache" | The same: a stored JSON `null` reads as a miss, `has` is false and `remember` runs its callback again | Laravel parity. Use a nullable type (`GetAsync<int?>`) to tell a miss from `0` |
| TTL: `int` seconds, `DateInterval`, `DateTimeInterface`, `null` = forever | `Ttl?`: an `int` (seconds), a `TimeSpan` or a `DateTimeOffset` convert implicitly; `null` = forever | Same rounding as Laravel's `getSeconds`: an absolute time or interval rounds up to whole seconds; a result of 0 or less forgets the key (`put`) or fails (`add`) |
| `Carbon::now()` | `TimeProvider` | Every expiry, lock and rate-limiter timer reads the injected `TimeProvider`. Tests use a manual clock |
| `UnitEnum` keys | `string` keys | C# enums convert with `nameof`/`ToString()`; no implicit conversion was added |
| Events through `Illuminate\Events\Dispatcher` | Events through `LaraNet.Core.Events.IEventDispatcher` (new in M13) | LaraNet had no in-process event dispatcher. The M5 outbox is for durable domain events, not synchronous notifications; Laravel's cache events are synchronous and in-process, so M13 adds a small synchronous dispatcher. An event carries the value as its stored JSON text, not the PHP value |
| `Macroable` (`macro`, `mixin`, `hasMacro`, `flushMacros`, `macroCall`) | Left out | C# extension methods do the same job at compile time |
| `ArrayAccess` (`$cache['key']`) | Left out | An indexer cannot be asynchronous |

## Intended differences

Laravel's behaviour here was kept out on purpose, because one .NET process serves every request for a long time,
where PHP serves one request per process. Each is tested in `ReviewFindingsM13Tests`.

| Laravel | LaraNet | Why |
|---|---|---|
| `RateLimiter::increment`: add 0, increment, repair `put` (three calls) | One atomic "increment, creating with this expiry" per store: array compare-and-swap, file under the stripe lock, database one `INSERT … ON CONFLICT … DO UPDATE … RETURNING`, redis one Lua script (`INCRBY`, then `EXPIRE` when the count was 0 before it). A count that already exists without an expiry keeps none on every store | Concurrent hits were lost: 64 hits on a fresh array key counted 1 |
| `throttle` and `attempt` check, then hit | Count first, then compare; a refused or failed call takes its hit back (`TakeBackHitAsync`), and a take-back after the window ended writes nothing | A burst of N requests passed a limit of N/6 on the array store and every request passed on PostgreSQL. Stronger than Laravel's non-Redis path |
| `remember` and the cold branch of `flexible` run the callback for every caller that misses | Single-flight per process: one callback run per key, store instance, prefix and tag scope; the other callers await it. Two repositories over different stores never share a flight, whatever their names. A memo repository (`Cache::memo()`) shares the flight of the plain repository it wraps; a memo over a tagged repository and a `failover` store keep their own, because their entries, or the store that answers, differ. An exception reaches every waiter and nothing is cached. A leader cancelled by its caller hands over: a waiter runs the callback again, so it can run twice. A callback that hangs keeps its flight until it ends; waiters with a cancellation token can leave, waiters without one wait as a direct call would | 32 concurrent page views of a cold key ran 32 queries. Across processes there is no guard, as in Laravel |
| The array store lives for one request | A write sweeps expired entries at most once a minute (`TimeProvider`) | 200,000 dead rate-limiter keys were kept |
| The file store `flock`s the entry | 256 stripe lock files; `add` waits for its stripe; `forget` and `flush` delete under the stripe locks, so a clear that races a counter update is never undone, and `flush` keeps the lock files | One empty `.lock` per key was left forever |
| The database store keeps expired rows until they are read | A prune lottery on writes (it never fails the write: errors are logged) and `PruneExpiredAsync()` | Dead rate-limiter timers were never deleted |
| A value of the wrong type is returned as it is | `InvalidOperationException` naming the key and the type | Values are typed |

## `Cache` facade: the manager

| Laravel | LaraNet | Notes |
|---|---|---|
| `Cache::store($name = null)` | `CacheManager.Store(string? name = null)` | Returns the same `CacheRepository` for a name every time. An unknown name throws `InvalidOperationException("Cache store [x] is not defined.")` |
| `Cache::driver($driver = null)` | `CacheManager.Driver(string? name = null)` | Alias of `Store` |
| `Cache::memo($driver = null)` | `request.CacheMemo(string? name = null)` per request; `CacheManager.CreateMemo(name)` outside a request | Laravel's memo is a scoped binding, reset per request or job. LaraNet keeps it on the `Request`, so it ends with the request. Events come from the decorated store only, as in Laravel |
| `Cache::resolve($name)` | `CacheManager.Resolve(string name)` | Builds a new repository without remembering it |
| `Cache::build(array $config)` | `CacheManager.Build(CacheStoreDefinition definition)` | On-demand store (Laravel names it `ondemand`) |
| `Cache::repository(Store $store, array $config = [])` | `CacheManager.Repository(ICacheStore store, string? name = null, bool events = true)` | |
| `Cache::refreshEventDispatcher()` | Left out | Repositories read the dispatcher from DI when they are built; there is no container rebinding |
| `Cache::getDefaultDriver()` / `setDefaultDriver($name)` | `CacheManager.DefaultStoreName` (get and set) | |
| `Cache::forgetDriver($name)` / `purge($name)` | `CacheManager.ForgetDriver(string? name)` / `Purge(string? name)` | The next `Store(name)` builds a fresh repository |
| `Cache::extend($driver, Closure $callback)` | `CacheOptions.Extend(string driver, Func<CacheStoreContext, ICacheStore> factory)` and `options.AddStore(name, driver)` | Registered at configuration time; no runtime container |
| `Cache::setApplication($app)` | Left out | No service-container swap at runtime |
| `cache()` helper | `request.Cache()` (default store) and `request.Cache(name)` | `cache('key')` is `request.Cache().GetAsync<T>("key")`; `cache(['key' => 'value'], $ttl)` is `PutAsync`. Outside a request, inject `CacheRepository` (default store) or `CacheManager` |
| `config/cache.php` (`default`, `stores`, `prefix`) | `services.AddCache(cache => ...)` with `Default`, `Prefix` and `AddArray`, `AddFile`, `AddDatabase`, `AddNull`, `AddFailover`, `AddRedis` (package) | The same keys: `serialize` (array), `path` and `lock_path` (file), `table`, `lock_table`, `lock_lottery`, `lock_timeout` (database), `stores` (failover), `prefix` per store or global. `CACHE_STORE` and `CACHE_PREFIX` are read by the application, not by the framework |

## `Repository`

| Laravel | LaraNet `CacheRepository` | Notes |
|---|---|---|
| `has($key)` | `HasAsync(key)` | Fires `RetrievingKey`, then `CacheHit` or `CacheMissed`, as Laravel's `get` does |
| `missing($key)` | `MissingAsync(key)` | |
| `get($key, $default = null)` | `GetAsync<T>(key)`, `GetAsync<T>(key, T defaultValue)`, `GetAsync<T>(key, Func<T> defaultFactory)` | The factory runs only on a miss |
| `get(array $keys)` / `many(array $keys)` | `ManyAsync<T>(IEnumerable<string> keys)` and `ManyAsync<T>(IReadOnlyDictionary<string, T> keysWithDefaults)` | Returns every key, `default` for misses (or the given default). Values share one type `T`; Laravel's arrays can mix types |
| `getMultiple($keys, $default)` (PSR-16) | `GetMultipleAsync<T>(keys, T defaultValue)` | |
| `pull($key, $default = null)` | `PullAsync<T>(key)`, `PullAsync<T>(key, T defaultValue)` | Reads, then forgets |
| `string($key, $default)` | `StringAsync(key, string? defaultValue = null)` | Throws `InvalidOperationException` (Laravel: `InvalidArgumentException`) when the stored value is not a JSON string |
| `integer($key, $default)` | `IntegerAsync(key, long? defaultValue = null)` | Accepts a JSON integer or a string holding an integer, like `FILTER_VALIDATE_INT`; `"1.5"` throws |
| `float($key, $default)` | `FloatAsync(key, double? defaultValue = null)` | Accepts a JSON number or a numeric string |
| `boolean($key, $default)` | `BooleanAsync(key, bool? defaultValue = null)` | Only JSON `true`/`false` |
| `array($key, $default)` | Left out | A PHP array is a list or a map. Use `GetAsync<List<T>>` or `GetAsync<Dictionary<string, T>>`, which fail at the type, not at runtime |
| `put($key, $value, $ttl = null)` | `PutAsync<T>(key, value, Ttl? ttl = null)` | `null` TTL stores forever; 0 or less forgets the key. Fires `WritingKey` and `KeyWritten` or `KeyWriteFailed` |
| `put(array $values, $ttl)` / `putMany` | `PutManyAsync<T>(IEnumerable<KeyValuePair<string, T>> values, Ttl? ttl = null)` | `null` TTL stores each key forever; 0 or less forgets them. Fires `WritingManyKeys`, then one `KeyWritten`/`KeyWriteFailed` per key |
| `set` / `setMultiple` (PSR-16) | `SetAsync` / `SetMultipleAsync` | Aliases |
| `add($key, $value, $ttl = null)` | `AddAsync<T>(key, value, Ttl? ttl = null)` | Atomic on every store that has an atomic add (array, file, database, redis); `null` TTL checks `get` then `put` forever, as Laravel does |
| `increment($key, $value = 1)` / `decrement` | `IncrementAsync(key, long value = 1)` / `DecrementAsync` returning `long?` | `null` is Laravel's `false`. No events, as in Laravel. Per-store differences match Laravel's (see the store table) |
| `forever($key, $value)` | `ForeverAsync<T>(key, value)` | |
| `remember($key, $ttl, Closure $callback)` | `RememberAsync<T>(key, Ttl? ttl, callback)`, and `RememberAsync<T>(key, Func<T, Ttl?> ttl, callback)` for a TTL computed from the value | The callback is `Func<T>` or `Func<CancellationToken, ValueTask<T>>`. Intended difference: concurrent misses on one key share one callback run per process (single-flight); see [Intended differences](#intended-differences). Across processes it is not a stampede guard, as in Laravel: use a lock or `WithoutOverlappingAsync`. A hit builds no delegate and allocates nothing |
| `rememberForever` / `sear` | `RememberForeverAsync<T>` / `SearAsync<T>` | |
| `flexible($key, [$fresh, $stale], $callback, $lock = null, $alwaysDefer = false)` | `FlexibleAsync<T>(key, Ttl fresh, Ttl stale, callback, FlexibleLock? lockOptions = null)` | Same keys and lock as Laravel (`laranet:cache:flexible:created:{key}`, lock `laranet:cache:flexible:lock:{key}`). Laravel defers the refresh to after the response with `defer()`, registered once per key per request. LaraNet starts it on a background task after returning the stale value and keeps one refresh in flight per store and key for the whole process, so concurrent callers share it. The lock still guards against other processes. `alwaysDefer` is left out: there is no "after the response" hook to skip. An overload takes `Func<IServiceProvider, CancellationToken, ValueTask<T>>` and runs each refresh in a new DI scope, because the request scope is gone when a background refresh runs. A missing key is single-flight per process, as `remember` |
| `withoutOverlapping($key, $callback, $lockFor = 0, $waitFor = 10, $owner = null)` | `WithoutOverlappingAsync<T>(key, callback, int lockFor = 0, int waitFor = 10, string? owner = null)` | Throws `LockTimeoutException` |
| `funnel($name)` | `Funnel(name)` returning `ConcurrencyLimiterBuilder` (`Limit`, `ReleaseAfter`, `Block`, `Sleep`, `ThenAsync`) | Throws `NotSupportedException` when the store has no locks (Laravel: `BadMethodCallException`) |
| `forget($key)` / `delete($key)` | `ForgetAsync(key)` / `DeleteAsync(key)` | Fires `ForgettingKey`, then `KeyForgotten` or `KeyForgetFailed` |
| `deleteMultiple($keys)` (PSR-16) | `DeleteMultipleAsync(keys)` | False when any forget fails |
| `clear()` (PSR-16) / `flush()` | `ClearAsync()` / `FlushAsync()` | Fires `CacheFlushing`, then `CacheFlushed` or `CacheFlushFailed` |
| `tags($names)` | `Tags(params string[] names)` returning `TaggedCache` | Throws `NotSupportedException("This cache store does not support tagging.")` on stores without tags |
| `getName()` | `Name` | |
| `supportsTags()` | `SupportsTags` | |
| `getDefaultCacheTime()` / `setDefaultCacheTime()` | `DefaultCacheTime` (`int?` seconds, 3600) | Laravel only uses it for `offsetSet`, which is left out; kept for tagged caches |
| `getStore()` / `setStore()` | `Store` (read-only) | A repository is immutable; build another with `CacheManager.Repository(store)` |
| `getEventDispatcher()` / `setEventDispatcher()` | `Events` (get and set) | |
| `lock($name, $seconds = 0, $owner = null)` (forwarded to the store) | `Lock(name, int seconds = 0, string? owner = null)` | Throws `NotSupportedException` when the store has no locks |
| `restoreLock($name, $owner)` | `RestoreLock(name, owner)` | |
| `getPrefix()` | `Prefix` | |
| `flushStaleTags()` (Redis) | `RedisStore.FlushStaleTagsAsync()` | |

## Stores

| Laravel store | LaraNet | Prefix | Tags | Locks | Differences |
|---|---|---|---|---|---|
| `array` | `ArrayStore` | none, as Laravel | yes | `ArrayLock` | Always stores serialized JSON (Laravel's `serialize => true`); see the decision record. Thread-safe with compare-and-swap, because one .NET process serves many requests at once. `Increment` keeps the TTL and casts a non-numeric value like PHP's `(int)`. Lives as long as the process (Laravel's lives for one request), so a write sweeps expired entries at most once per `sweepInterval` (a minute) on the `TimeProvider`; memory stays bounded by the live entries. Still per process: prefer `database` or `redis` for per-client rate limits and sessions across nodes |
| `file` | `FileStore` | none, as Laravel | no | `FileLock` | Same layout: `sha1(key)` split into two directory levels, a 10-digit expiry then the payload. Writes go to a temporary file and are renamed into place, so a reader never sees half a file. `add`, `increment` and lock refresh hold an exclusive file lock, so they are atomic across processes on the same disk. Laravel locks the entry file itself; LaraNet locks one of 256 stripe files, `{path}/ab/.lock` for the entries whose hash starts with `ab`, so lock files never outnumber 256. `add` waits for its stripe instead of failing when another key holds it (Laravel's non-blocking `flock` fails only on its own key). A file that cannot be parsed reads as a miss but is not deleted, because it may be a lock being written |
| `database` | `DatabaseStore` on a `DbDataSource` (PostgreSQL SQL) | yes | no | `DatabaseLock` (`cache_locks`) | Plain ADO.NET: key lists are bound as one parameter per key (`key IN (@k0, @k1)`), so it also runs on Npgsql's slim, AOT-friendly data source. Same tables and columns (`key`, `value`, `expiration`; `key`, `owner`, `expiration`), from the PoC migration `AddCacheTables`. `add` is one `INSERT … ON CONFLICT … WHERE expired` statement instead of a read followed by `insertOrIgnore`. `increment` is one `UPDATE … RETURNING`; a missing, expired or non-integer value returns `null` (Laravel: `false` for missing or non-numeric). `forget` always returns true, as Laravel. `forever` is 10 years, as Laravel. Lock lottery `[2, 100]` and the 86,400-second default lock timeout are kept. Not in Laravel: expired rows that nobody reads are pruned, one batch of 1,000 on 1 write in 1,000 (`pruneLottery`, `(0, 1)` turns it off), and `PruneExpiredAsync()` deletes them all for a scheduled job |
| `redis` | `RedisStore` in `LaraNet.Cache.Redis` (StackExchange.Redis) | yes | yes, Laravel 12's sorted-set entries | `RedisLock` | Same commands: `SETEX`, `MGET`, `MULTI` for `putMany`, the `add`, release and refresh Lua scripts, `INCRBY`, `FLUSHDB` for `flush`. Integers are stored as plain numbers, as Laravel does, so `INCRBY` works. Cluster connections are not handled specially |
| `null` | `NullStore` | none | yes | `NoLock` | Same results: writes return false, `forget` and `flush` true, `increment` `null` |
| `failover` | `FailoverStore` | the first working store's | yes | the first working store's | Tries each named store in order, fires `CacheFailedOver` once per failing streak, as Laravel |
| `memcached`, `dynamodb`, `apc`, `octane` | Left out | | | | Not in the M13 scope; `ICacheStore` plus `Extend` adds any of them |
| `session` (cache in the session) | Left out | | | | Laravel 12's `session` cache driver stores cache entries inside the user's session. LaraNet's sessions are typed key-value strings; use `request.Session()` directly |

Tags follow Laravel 12: supported on `array`, `null`, `failover` and `redis` (and `memcached`, which is left out), rejected on
`file` and `database` with the same message.

## `TaggedCache`

| Laravel | LaraNet | Notes |
|---|---|---|
| Every `Repository` method | Inherited from `CacheRepository` | Keys become `sha1(namespace):key`, the namespace being the tags' IDs joined with `|`, as Laravel |
| `flush()` | `FlushAsync()` | Resets each tag's ID, so the old entries are unreachable and expire. Redis deletes the entries listed in each tag's sorted set, as Laravel's `RedisTaggedCache` |
| `increment` / `decrement` | Same | Use the tagged key |
| `getTags()` | `TagSet` | |
| `taggedItemKey($key)` | `TaggedItemKeyAsync(key)` | Asynchronous: it reads the tag IDs from the store |
| `flushStale()` (Redis) | `RedisTaggedCache.FlushStaleAsync()` | |

## Locks

| Laravel `Lock` | LaraNet `AtomicLock` | Notes |
|---|---|---|
| `get($callback = null)` | `GetAsync()` returning `bool`; `GetAsync(Func<CancellationToken, ValueTask> callback)` returning whether it ran; `GetAsync<T>(Func<CancellationToken, ValueTask<T>>)` returning `LockResult<T>` | The callback's lock is released in `finally`, as Laravel. Laravel returns the callback's result or `false`; C# cannot type that union |
| `block($seconds, $callback = null)` | `BlockAsync(int seconds)`, `BlockAsync(seconds, callback)`, `BlockAsync<T>(seconds, callback)` | Throws `LockTimeoutException`. Polls every 250 ms (`BetweenBlockedAttemptsSleepFor`) |
| `release()` | `ReleaseAsync()` | Only the owner releases |
| `forceRelease()` | `ForceReleaseAsync()` | |
| `owner()` | `Owner` | Random 16-character token unless given |
| `isOwnedByCurrentProcess()` | `IsOwnedByCurrentProcessAsync()` | |
| `isOwnedBy($owner)` | `IsOwnedByAsync(owner)` | |
| `refresh($seconds = null)` | `RefreshAsync(int? seconds = null)` | Supported by array, file, database and redis locks; `StoreLock` throws `NotSupportedException` like Laravel's base `Lock` |
| `betweenBlockedAttemptsSleepFor($ms)` | `BetweenBlockedAttemptsSleepFor(int milliseconds)` | |
| `Cache::lock` / `restoreLock` | `CacheRepository.Lock` / `RestoreLock` | `RestoreLock(name, owner)` is `Lock(name, 0, owner)`, as Laravel |
| `getConnectionName()` (database, redis) | Left out | LaraNet stores hold a data source or multiplexer, not a named connection |

Store-specific lock behaviour matches Laravel: a database lock lets its own owner acquire it again; array, file and
redis locks do not.

## `RateLimiter`

| Laravel | LaraNet `RateLimiter` | Notes |
|---|---|---|
| `for($name, Closure $callback)` | `For(name, Func<Request, RateLimit> callback)`, `For(name, Func<Request, IReadOnlyList<RateLimit>>)` | A callback can also return `RateLimit.None` (unlimited) or `RateLimit.Response(...)`; Laravel lets it return a response directly. Duplicate keys in a list get their fallback key, as Laravel |
| `limiter($name)` | `Limiter(name)` | `null` when not defined |
| `attempt($key, $maxAttempts, $callback, $decaySeconds = 60)` | `AttemptAsync<T>(key, maxAttempts, callback, decaySeconds = 60)` returning `RateLimitAttempt<T>` | Laravel returns the callback's result (`true` for null) or `false`. Intended difference: atomic. It counts the hit first and runs the callback only if the count is within the limit, so N concurrent callers on a limit of N run exactly N times (Laravel checks, runs, then hits). A refused call, or one whose callback throws, takes its hit back, so the count matches Laravel's |
| `tooManyAttempts($key, $maxAttempts)` | `TooManyAttemptsAsync(key, maxAttempts)` | Resets attempts when the timer has expired, as Laravel |
| `hit($key, $decaySeconds = 60)` | `HitAsync(key, decaySeconds = 60)` | `Ttl` accepted, as Laravel 12 accepts `DateInterval` |
| `increment($key, $decaySeconds, $amount)` / `decrement` | `IncrementAsync` / `DecrementAsync` | Intended difference: the add-0, increment and repair `put` are one atomic step (`CacheRepository.IncrementOrCreateAsync`) on the array, file, database and redis stores, so concurrent hits are never lost; the repair (a count that was 0 gets the window's expiry again) is kept. Other stores fall back to Laravel's sequence |
| `attempts($key)` | `AttemptsAsync(key)` | |
| `resetAttempts($key)` | `ResetAttemptsAsync(key)` | |
| `remaining($key, $max)` / `retriesLeft` | `RemainingAsync` / `RetriesLeftAsync` | |
| `clear($key)` | `ClearAsync(key)` | |
| `availableIn($key)` | `AvailableInAsync(key)` | Seconds until the timer expires, never negative |
| `cleanRateLimiterKey($key)` | `CleanRateLimiterKey(key)` | `preg_replace('/&([a-z])[a-z]+;/i', '$1', htmlentities($key))` with the same HTML 4.01 entity table: `jôhn` → `john`, `Æ` → `A`, `<b>` → `lbg`, `'` → `&#039;`. Characters without an HTML 4 entity stay as they are. Each method cleans the key once; Laravel's `remaining` cleans it twice (it calls `attempts`, which cleans again), which only changes keys containing `&`, `<`, `>`, `"` or `'`. LaraNet does not copy that |

## `Limit`

| Laravel | LaraNet `RateLimit` | Notes |
|---|---|---|
| `perSecond`, `perMinute`, `perMinutes`, `perHour`, `perDay` | Same names | |
| `none()` | `RateLimit.None` | |
| `by($key)` | `By(key)` | |
| `after($callback)` | `After(Func<Response, bool>)` | Counts a hit only when the callback returns true for the response |
| `response($callback)` | `Response(Func<Request, IReadOnlyDictionary<string, string>, Response>)` | Receives the rate-limit headers |
| `fallbackKey()` | `FallbackKey()` | |
| `GlobalLimit` | `RateLimit.Global(maxAttempts, decaySeconds)` | |

## `throttle` middleware

| Laravel | LaraNet | Notes |
|---|---|---|
| `throttle:name` (`ThrottleRequests::using`) | `Throttle.Using("name")`, a middleware factory for `router.Post(..., Throttle.Using("uploads"))` or `router.Prefix("").Middleware(Throttle.Using("api")).Group(...)` | A missing limiter name throws `MissingRateLimiterException` at the first request, which the kernel answers with a 500, as Laravel |
| `throttle:60,1,prefix` (`ThrottleRequests::with`) | `Throttle.With(maxAttempts: 60, decayMinutes: 1, prefix: "")` | `"60|120"` (guest|user) is `Throttle.With(60, userMaxAttempts: 120)` |
| 429 with `Retry-After`, `X-RateLimit-Limit`, `X-RateLimit-Remaining`, `X-RateLimit-Reset` | The same headers | The body is the framework's JSON error `{"error":"Too Many Attempts."}`; web routes render their HTML 429 page and keep the four headers. Laravel throws `ThrottleRequestsException`, which renders the same message as HTML or JSON. A `Limit::response()` callback's response is returned as it is, as in Laravel: the callback gets the headers and decides |
| `tooManyAttempts`, then `hit` | Count first, then compare (the order of `ThrottleRequestsWithRedis`) | Intended difference: of N concurrent requests on a limit of N exactly N pass, on every store. A refused request takes its hit back, so it is not counted, as in Laravel. A limit with an `after` callback counts only once the response is known, so it keeps Laravel's check-then-hit and a burst can pass it by up to the number of concurrent requests |
| Request signature: `sha1(user id)` or `sha1(domain|ip)` | `sha1(user id)` from `ThrottleOptions.UserIdentifier` (the session user on web routes by default) or `sha1(|ip)` | LaraNet routes have no domain |
| Named-limiter keys `md5(name . key)` | The same | `ThrottleRequests::shouldHashKeys(false)` is `ThrottleOptions.HashKeys = false` |
| `ThrottleRequestsWithRedis` | Left out | The plain middleware is atomic on every store, the redis store included; the Redis-specific variant's Lua leaky bucket is not in scope |
| `[Middleware]`-style attribute with parameters | Left out | Attributes cannot carry the factory; map the factory on the route or group |

## Events

All of Laravel 12's cache events are records in `LaraNet.Core.Cache.Events`: `CacheHit`, `CacheMissed`,
`KeyWritten`, `KeyWriteFailed`, `KeyForgotten`, `KeyForgetFailed`, `RetrievingKey`, `RetrievingManyKeys`,
`WritingKey`, `WritingManyKeys`, `ForgettingKey`, `CacheFlushing`, `CacheFlushed`, `CacheFlushFailed` and
`CacheFailedOver`. Each carries `StoreName`, `Key` and `Tags`; written and hit events carry the value as JSON text and
the TTL in seconds (`null` for forever). Events are built only when a listener is registered for them.

## Built on the cache

| Laravel | LaraNet | Notes |
|---|---|---|
| `CacheBasedSessionHandler` (session driver `redis`, `memcached`, `array` via cache) | `CacheSessionStore`, `services.AddCacheSessions(store: "redis")` | Keeps M9's rule that a save never re-creates a session deleted while the request ran: it checks the key before writing. That check and the write are two operations, so a logout between them can lose to the write; the database session store has no such window |
| Artisan `cache:clear`, `cache:forget` | Same (M22) | `cache:clear [store] [--tags=]` and `cache:forget key [store]`; see [console](console.md) |
| Artisan `cache:table`, `cache:prune-stale-tags` | Left out | The migration is in `Publishing.Data`; `FlushStaleTagsAsync` is the operation |

## Tests ported from Laravel

`tests/LaraNet.Tests/Cache/` holds the parity tests. Each class names the Laravel tests it ports:

| LaraNet test class | Laravel tests |
|---|---|
| `CacheStoreContractTests` | One suite, run unchanged against `array`, `file`, `database`, `redis` and `failover`: reads and writes of typed values, expiry on the test clock, `add`, `forever`, `forget`, `pull`, `flush`, `many`, `increment`, `remember`, locks (exclusive, owner-only release, `restoreLock`, expiry, `get` with a callback, `block`), real-concurrency contention for `add`, `increment` and locks, tags or their rejection, events, and `flexible` refreshing once per key under 24 concurrent callers |
| `ArrayStoreParityTests` | `CacheArrayStoreTest` |
| `StoreParityTests` | `CacheFileStoreTest`, `CacheDatabaseStoreTest`, `FileCacheLockTest`, `RedisCacheLockTest`, `RedisStoreTest`, `CacheNullStoreTest`, `NoLockTest` |
| `RepositoryParityTests` | `CacheRepositoryTest`, `CacheEventsTest`, `CacheTaggedCacheTest`, `Integration/Cache/RepositoryTest` (`flexible`, ported step by step), `MemoizedStoreTest`, `FailoverStoreTest`, `CacheManagerTest` |
| `RateLimiterParityTests` | `CacheRateLimiterTest`, `RateLimiterTest`, `LimitTest`, `ConcurrencyLimiterTest`, the `throttle` middleware, `CacheSessionStoreTest` |
| `BrowserContractM13Tests` | The publishing app's cached post list, invalidated on edit and publish, through the pages and the API (direct and helper controllers) |
| `ReviewFindingsM13Tests` | Not Laravel's: one test per finding of the M13 review (`docs/evidence/m13-review/findings.md`), for the intended differences below |

Cases that test PHP-only behaviour (serialization classes, `Mockery` expectations of internal calls, Memcached,
DynamoDB, APC, PhpRedis serializer and compression options, Psr6) are not ported. Laravel tests that mock the store
are ported as behaviour on a real store.
