# M13 cache: adversarial review findings

**Date:** 2026-12-15. **Scope:** the uncommitted M13 diff in the `m13-cache` worktree, on top of `main` at `e445008`.
The diff includes every new file under `src/LaraNet.Core/Cache`, `src/LaraNet.Core/Events`, `src/LaraNet.Cache.Redis`,
`tests/LaraNet.Tests/Cache` and `tests/LaraNet.Cache.AotProof`, plus the PoC app integration and the docs.
**Reference:** `laravel/framework` 12.x, `src/Illuminate/Cache` and `src/Illuminate/Routing/Middleware/ThrottleRequests.php`, fetched on 2026-12-15.

**Result:** 0 critical, 5 major, 3 minor and 4 nit findings. Every finding was reproduced (CONFIRMED) except where it says otherwise.

The probes were throwaway console programs outside the repository. They referenced the worktree's Release build of
`LaraNet.Core` and `LaraNet.Cache.Redis` and ran against `laranet-pg` (in a temporary schema) and `laranet-redis`
(databases 8 and 9). Each reproduction below gives the code that matters.

## Summary

| # | Severity | Finding | Verdict |
|---|---|---|---|
| 1 | major | The post list can stay stale for up to 10 minutes after a publish (cache-aside race) | CONFIRMED |
| 2 | major | The rate limiter is not atomic: bursts get past the limit, and concurrent hits are lost | CONFIRMED |
| 3 | major | The array store never removes expired entries that nobody reads; per-client keys grow without bound | CONFIRMED |
| 4 | major | `RememberAsync` and `FlexibleAsync` run the callback once per caller on a missing key; the docs suggest `flexible` prevents this | CONFIRMED |
| 5 | major | `CacheRefreshes` leaks finished tasks in `_running`, and `WhenIdleAsync` then spins forever | CONFIRMED |
| 6 | minor | `throttle` adds the rate-limit headers to a `Limit::response()` response; Laravel does not | CONFIRMED (by reading) |
| 7 | minor | The file store's sidecar `.lock` files are never deleted | CONFIRMED |
| 8 | minor | The database store never prunes expired rows that nobody reads | CONFIRMED |
| 9 | nit | A `RememberAsync` hit allocates 128 to 200 bytes in closures | CONFIRMED |
| 10 | nit | Reading a key as the wrong type throws `JsonException`, which the docs do not mention | CONFIRMED |
| 11 | nit | The decision record says the Redis AOT probe's log records its source; it does not | CONFIRMED |
| 12 | nit | The browser contract does not exercise the helper (`useDataHelpers: true`) publish path | CONFIRMED (by reading) |

---

## 1. Major: the post list can stay stale for up to 10 minutes after a publish

**Where:** `src/PoC.App/App/Services/PublishedPostsCache.cs:30` (`RememberAsync`) and `:40` (`InvalidateAsync`). It is
called from `DraftPageController.cs` (publish, edit), `DirectPublishingController.cs` and `HelperPublishingController.cs`
after the commit.

**Scenario:** the classic cache-aside race.
1. Reader R misses and starts the `SELECT`. Its snapshot does not include post P.
2. Writer W commits the publish of P and calls `ForgetAsync("posts:published")`. There is nothing to forget yet.
3. R's `RememberAsync` stores its stale list for `Lifetime` (10 minutes).

Every page view then serves the list without P until the entry expires or another publish or edit happens. The
decision record says "the next page view reads the database again", but that is not guaranteed.

**Reproduction:** the same `RememberAsync` and `ForgetAsync` calls the service makes, on the array store:

```csharp
var cache = new CacheRepository(new ArrayStore(), "array");
var db = new List<string> { "old" };
var queried = new TaskCompletionSource(); var published = new TaskCompletionSource();
var reader = Task.Run(async () => await cache.RememberAsync<List<string>>("posts:published", TimeSpan.FromMinutes(10), async ct =>
{
    var snapshot = new List<string>(db); queried.SetResult(); await published.Task; return snapshot;
}));
await queried.Task;
db.Insert(0, "new");                           // publish commits
await cache.ForgetAsync("posts:published");    // PublishedPostsCache.InvalidateAsync
published.SetResult(); await reader;
// → db = [new,old], cached after publish = [old]
```

**Actual:** the cache holds `[old]` after the publish has committed and invalidated. **Expected:** after a publish
returns, no later page view serves a list without the post.

**Fix:** version the key. `InvalidateAsync` increments `posts:published:version`; on the database store, `AddAsync`
it first, because a database `increment` of a missing key returns null. `GetAsync` reads the version before it
queries, then remembers under `posts:published:v{version}`. A reader that started before the publish then writes
under an old version that nobody reads again.

Alternatively, `InvalidateAsync` can write a short-lived "dirty" marker that `GetAsync` checks before it stores. Add a
test that holds the reader's callback open across a publish.

---

## 2. Major: the rate limiter is not atomic

Concurrent requests get past the limit, and the repair `put` in `increment` loses concurrent hits.

**Where:**
- `src/LaraNet.Core/Cache/ThrottleRequests.cs:124-127`: `TooManyAttemptsAsync`, then `HitAsync`.
- `src/LaraNet.Core/Cache/RateLimiter.cs:166-176`: `add` the timer, `add` 0, `increment`, then
  `if (!added && hits == amount) put(key, amount)`.

**Scenario 1:** N requests arrive together. All read `attempts < max` before any of them hits, so all N pass.
**Scenario 2:** a lost update.
1. A adds 0.
2. B's add fails.
3. B increments to 1.
4. A increments to 2.
5. B sees `!added && hits == 1` and puts 1.

The count drops back to 1, so the throttle forgets the burst.

**Reproduction:**

```csharp
// limiter = new RateLimiter(new CacheRepository(store, ...)); 64 tasks released together
if (!await limiter.TooManyAttemptsAsync(key, max)) { await limiter.HitAsync(key, 60); allowed++; }
```

| Store | Limit | Concurrent requests | Allowed | Attempts counted |
|---|---|---|---|---|
| array | 10 | 64 | 35 | 6 |
| database (PostgreSQL) | 5 | 64 | 64 | 64 |

With 64 concurrent `HitAsync` calls alone on a fresh array store, the first round counted **1** hit instead of 64;
four later rounds counted 64.

**Laravel:** `RateLimiter::increment` has the same add/increment/put sequence. `ThrottleRequests::handleRequest` also
calls `tooManyAttempts` and then `hit`:

```php
if ($this->limiter->tooManyAttempts($limit->key, $limit->maxAttempts)) { throw $this->buildException(...); }
if (! $limit->afterCallback) { $this->limiter->hit($limit->key, $limit->decaySeconds); }
```

The behaviour is therefore inherited. Laravel ships `ThrottleRequestsWithRedis` as the atomic variant, and the parity
table leaves it out. The problem is worse here because one .NET process serves every request against one shared
array store. Nothing in the docs warns that the `throttle` middleware is not a hard limit. A login throttle can be
passed with a burst.

**Fix:**
1. Count first, then compare the returned count (`hits = HitAsync(); if (hits > max) → 429`), as
   `ThrottleRequestsWithRedis` does.
2. Give stores an atomic "increment, creating with this TTL" operation and drop the repair `put`:
   - array: compare-and-swap, creating the entry with an expiry;
   - database: `INSERT … ON CONFLICT (key) DO UPDATE SET value = value + @n … RETURNING`;
   - redis: `INCRBY` plus `EXPIRE … NX` in one Lua script.
3. At the least, document the race in the parity table and the README.

---

## 3. Major: the array store keeps expired entries that nobody reads

**Where:** `src/LaraNet.Core/Cache/ArrayStore.cs:28` and `:140-151`. An expired entry is removed only when its key is
read again. There is no sweep and no size limit.

**Scenario:** in PHP, Laravel's array store lives for one request. Here it lives as long as the process, and it is:
- the default store (`AddCache()` with no stores adds `array`; the PoC defaults to `LARANET_CACHE_STORE=array`);
- the `RateLimiter`'s store unless `LimiterStore` is set;
- the session store with `LARANET_SESSION_STORE=cache`.

Each new client IP (trivially rotated within an IPv6 /64) adds `{key}` and `{key}:timer`. Each abandoned session adds
an entry. None of these keys is read again, so none is ever freed.

**Reproduction:**

```csharp
var store = new ArrayStore(time); var limiter = new RateLimiter(new CacheRepository(store, "array", new CacheContext(time)));
for (var i = 0; i < 100_000; i++) await limiter.HitAsync("throttle|10.0." + (i >> 8) + "." + (i & 255), 60);
time.Advance(TimeSpan.FromHours(1));
// store.All().Count = 0, but _storage.Count = 200000; managed heap after GC 38 MiB
```

**Actual:** 200,000 dead entries are kept after every one has expired. **Expected:** memory stays bounded by the live
entries.

**Fix:** sweep expired entries, either amortized (every N writes, scan a slice) or on a timer. Consider an optional
entry limit. Say in the docs that the array store is per process and unbounded, so it should not back per-client
rate limits or sessions in production.

---

## 4. Major: a missing key runs the callback once per concurrent caller

`RememberAsync` and `FlexibleAsync` do this on a cold or expired key. The docs present `flexible` as the stampede
answer.

**Where:**
- `src/LaraNet.Core/Cache/CacheRepository.cs:252-267` (`RememberCoreAsync`);
- `CacheRepository.cs:288-293` (the cold branch of `FlexibleAsync`).

**Reproduction:** 32 tasks released together on the array store. The callback takes 50 ms.

```
RememberAsync, 32 concurrent callers on a missing key: callback ran 32 times
FlexibleAsync, 32 concurrent callers on a missing key: callback ran 32 times
```

**Laravel:** `remember` is `get`, then `$callback()`, then `put`. The cold branch of `flexible` is the same:
`if (in_array(null, [$value, $created], true)) { return tap(value($callback), …putMany…) }`. Neither guards a cold key,
so the behaviour is parity.

The repository's goals differ, though:
- The roadmap's M13 benchmark requires "a stampede on one missing key runs the factory once per node", which the
  current code cannot pass.
- The parity table says `remember` is "Not a stampede guard, as in Laravel: use `flexible`, a lock or
  `WithoutOverlappingAsync`", but `flexible` does not guard a missing key either.
- In the PoC, every publish forgets `posts:published`, so each publish sends all concurrent `/posts` viewers to the
  database at once.

**Fix:** add per-process single-flight for the miss path. Keep a `ConcurrentDictionary<string, Task<byte[]>>` keyed by
store name, prefix, scope and key, as `CacheRefreshes` already does for stale refreshes. Use it in `RememberAsync` and
the cold branch of `FlexibleAsync`, or offer it as an opt-in so strict Laravel parity stays available. Correct the
parity table's advice either way.

---

## 5. Major: `CacheRefreshes` leaks finished tasks, and `WhenIdleAsync` then never returns

**Where:** `src/LaraNet.Core/Cache/CacheRefreshes.cs:109-124` (`Start`) and `:103-107` (`WhenIdleAsync`).

**Scenario:** `Start` calls `Task.Run(...)` and only then runs `_running[id] = task`. If the work finishes first,
which a refresh whose lock attempt fails synchronously does, the `finally` block's `_running.TryRemove(id)` runs
before the add. The finished task then stays in `_running` for good.

`WhenIdleAsync` loops `while (_running.Values.ToArray() is { Length: > 0 }) await Task.WhenAll(running)`. Awaiting
tasks that have already completed continues synchronously, so the loop never yields. It spins one core forever.

**Reproduction:**

```csharp
var refreshes = new CacheRefreshes();
for (var i = 0; i < 20000; i++) refreshes.TrySchedule("k" + i, () => Task.CompletedTask);
// wait until refreshes.Count == 0
// → completed tasks left in _running: 404 (652 on a second run)
var idle = Task.Run(() => refreshes.WhenIdleAsync());
// → WhenIdleAsync finished within 3 s: False
```

The first version of the probe called `WhenIdleAsync()` directly and hung until it was killed, because the spin is
synchronous.

The test suite calls `WhenIdleAsync` in `CacheTestSupport.cs:176`, `CacheStoreContractTests.cs:446` and
`RepositoryParityTests.cs:348`. A run can therefore hang at random, with a probability that grows with the number of
refreshes per test. In production the leak is one completed `Task` per key, which is small, but any shutdown hook
that calls `WhenIdleAsync` would hang.

**Fix:** put the task in `_running` before the work can finish. One way is a `TaskCompletionSource` stored first,
then completed in the `finally` block; another is `new Task<Task>(…)` added before `Start()`. In `finally`, remove
with `TryRemove(KeyValuePair.Create(id, task))`. Make `WhenIdleAsync` skip completed tasks, or `await Task.Yield()`
between rounds.

---

## 6. Minor: `throttle` adds the rate-limit headers to a custom `Response(...)` response

**Where:** `src/LaraNet.Core/Cache/ThrottleRequests.cs:158-162`.

**Laravel** (`ThrottleRequests::buildException`):

```php
return is_callable($responseCallback)
    ? new HttpResponseException($responseCallback($request, $headers))
    : new ThrottleRequestsException('Too Many Attempts.', null, $headers);
```

The callback's response is returned as it is. Laravel passes the headers to the callback and does not add them.
LaraNet adds all four headers to the callback's response, overwriting any values the callback set. The parity table
does not list this difference.

**Reproduction:** register `RateLimit.PerMinute(1).Response((req, h) => Response.Json(..., 429).WithHeader("Retry-After", "999"))`
and send two requests. The second response carries `Retry-After: <seconds left>`, not 999, plus the three
`X-RateLimit-*` headers. Laravel would send 999 and no `X-RateLimit-*` headers. This was confirmed by reading
`ThrottleRequests.cs:158-162` against the Laravel source; no HTTP probe was run.

**Fix:** when `ResponseCallback` is set, return its response unchanged. Otherwise document the difference.

---

## 7. Minor: the file store's sidecar `.lock` files are never deleted

**Where:** `src/LaraNet.Core/Cache/FileStore.cs:268-279` (`TryLock` creates `{path}.lock`). `ForgetAsync` (`:104-121`)
and expiry never delete it.

**Reproduction:** on a `FileStore` with a manual clock, 2,000 `RateLimiter.HitAsync("ip"+i)` calls, then one hour
later, then reading and forgetting every key:

```
after expiry and reads: 2000 entry files, 4000 .lock files
after forget: 4000 .lock files
```

The 2,000 remaining entry files are the `:timer` entries, which nothing reads. Laravel leaves those too.

**Actual:** every key that ever went through `add` or `increment` leaves an empty `.lock` file forever. Per-client
rate-limit keys make this unbounded. Laravel takes `flock` on the entry file itself and has no sidecar.

**Fix:** delete the `.lock` file after deleting the entry, while still holding the lock (`ForgetIfOwnedAsync`,
`ForgetIfExpiredAsync`, `ForgetAsync`). Or keep lock files in a fixed set of striped lock files, for example
`locks/{sha1[..2]}.lock`. Document that `FlushAsync` removes them.

---

## 8. Minor: the database store never prunes expired rows that nobody reads

**Where:** `src/LaraNet.Core/Cache/DatabaseStore.cs:117-144`. Expired rows are deleted only when their key is read.

**Reproduction:** 500 `PutAsync("gone"+i, i, 1)` calls, then the clock moves forward an hour: `SELECT count(*) FROM
cache WHERE expiration <= now` returns 504. That is the 500 rows plus the probe's earlier expired rows.

**Laravel:** the same. Laravel 12's database store has no prune either. LaraNet has no scheduler or Artisan to add one,
and the rate limiter's `{key}:timer` rows are never read after the window ends. This is not in the parity table.

**Fix:** add `DatabaseStore.PruneExpiredAsync()` (`DELETE FROM cache WHERE expiration <= @now`, in batches) and run it
by lottery, like the lock prune, or from a hosted service. Document it next to `FlushStaleTagsAsync`.

---

## 9. Nit: a `RememberAsync` hit allocates closures

**Where:** `src/LaraNet.Core/Cache/CacheRepository.cs:223-230`. `_ => ttl` captures `ttl`, and the `Func<T>` overload
also wraps `callback`.

**Reproduction:** 100,000 iterations after warm-up on the array store, with `GC.GetAllocatedBytesForCurrentThread`:

| Operation | Bytes per call |
|---|---|
| `GetAsync<int?>` hit | 0 |
| `HasAsync` hit | 0 |
| `GetAsync<string>` hit | 32 (the string itself) |
| `RememberAsync<int>(key, ttl, Func<CancellationToken, ValueTask<int>>)` hit | 128 |
| `RememberAsync<int>(key, ttl, Func<int>)` hit | 200 |

**Fix:** check the cache before building any delegate. Give each overload its own hit path that calls
`GetPayloadAsync` first, and build the TTL and callback wrappers only on a miss.

---

## 10. Nit: reading a key as the wrong type throws `JsonException`

**Where:** `src/LaraNet.Core/Cache/CacheSerializer.cs:187`.

**Reproduction:**
- `PutAsync("k", "text")`, then `GetAsync<int?>("k")`, throws `JsonException`.
- `PutAsync("login", "app value")`, then `new RateLimiter(cache).AttemptsAsync("login")`, throws `JsonException`.

Laravel returns whatever is stored. The typed design makes an exception reasonable, but the parity table only
documents `NotSupportedException` for unregistered types.

**Fix:** document it in the "Rules that apply everywhere" table. Optionally wrap it in an exception that names the key
and both types.

---

## 11. Nit: the Redis AOT evidence does not record the probe

**Where:** `docs/decisions/2026-12-15-m13-cache.md`, Verification table: "The probe lived in a scratch folder: it is
a dozen lines and the log records it". The log (`docs/evidence/m13-cache/redis-aot-probe-publish.log`) contains
only build output, not the probe's source.

**Fix:** commit the probe, for example as `tests/LaraNet.Cache.RedisAotProof` outside the solution, or paste its
source into the evidence folder. A probe equivalent to the one described (store, lock, tags, `flexible`, rate limiter)
was rebuilt for this review and passed; see "Checked and sound".

---

## 12. Nit: the browser contract misses the helper publish path

**Where:** `tests/LaraNet.Tests/Cache/BrowserContractM13Tests.cs` maps `ApiRoutes.Define(router, useDataHelpers:
false)`. The `HelperPublishingController` invalidation at `HelperPublishingController.cs:64` is never exercised.

**Fix:** add an `InlineData` row with `useDataHelpers: true`, or a small API-level test of that route.

---

## Judgement on events: new dispatcher instead of "the M5 event system"

Justified. M5 delivers durable domain events through an outbox (`post_events`, `post_notifications`, a worker with
leases and retries). LaraNet had no in-process synchronous dispatcher; `git grep` finds no other event bus in `src`.
Laravel's cache events are synchronous notifications fired on every read, and routing them through a table would cost
a write per cache hit.

The new `EventDispatcher` is small, thread-safe through copy-on-write arrays, and builds no event unless
`HasListeners<T>()` says something listens. A `GetAsync<int?>` hit measured 0 B per call with no dispatcher attached; with a dispatcher, an unlistened event costs one `HasListeners` check. The roadmap item's
note and the decision record both explain the change.

One caveat: a listener that throws propagates into the cache call. That matches Laravel's synchronous listeners.

## Checked and sound

- **Build and tests:**
  - `dotnet build LaraNet.PoC.sln -c Release`: 0 warnings, 0 errors.
  - `dotnet test`: **1,624 passed**, 0 failed, none aborted, the same total as the decision record.
- **AOT:**
  - The cache proof, copied to a scratch folder so the native code was regenerated, publishes with 0 warnings
    (`TreatWarningsAsErrors`, `TrimmerSingleWarn=false`). It produces a 12,521,096-byte binary that prints `OK` and
    exits 0 against PostgreSQL.
  - A rebuilt Redis probe (typed value, `increment`, lock, tags, `flexible`, rate limiter on `RedisStore`) publishes
    with 0 warnings and prints `OK`.
  - No `JsonSerializer` call in the new code lacks a `JsonTypeInfo`: every call goes through `CacheSerializer.TypeInfo<T>()`.
- **Concurrency of the stores:**
  - Array: `add`, `increment` and locks use compare-and-swap. Expired-entry removal compares the entry, so a
    concurrent `put` survives.
  - Database: `add` is one upsert. With 32 concurrent `add` calls on PostgreSQL, 1 won. `increment` is one
    `UPDATE … RETURNING`. Lock acquire is an upsert guarded by owner or expiry; 32 concurrent acquires gave 1 winner.
    Release is `DELETE … WHERE owner`.
  - Redis: Laravel's `add`, release and refresh scripts.
  - File: `add`, `increment`, refresh and release run under the `.lock`. The re-entrant expired-delete path skips when
    the lock is held, so there is no deadlock.
  - The contract suite's real-thread contention tests cover all five stores.
- **Locks:**
  - Owner tokens are 16 random alphanumerics from `RandomNumberGenerator`.
  - Release by a non-owner fails on every store.
  - Expiry while held, checked on Redis: after expiry another owner acquires, the first owner's `ReleaseAsync`
    returns false, and the second still owns the lock.
  - `block` matches Laravel's deadline rule (`elapsed + sleep >= limit`).
  - `restoreLock` is `lock(name, 0, owner)`, as in Laravel.
  - The `ArrayLock` rule that a lock without expiry is never free matches Laravel's `?? Carbon::now()->addSecond()`.
- **Parity, checked against the Laravel source:**
  - `getSeconds`: an interval or an absolute time rounds up; 0 or less forgets on `put` and fails on `add`.
  - `add` with a `null` TTL reads, then puts forever.
  - `add` on an expired key succeeds on every store.
  - `increment` on a missing key: array and file create it with no expiry; database returns null, as Laravel's
    `false`; redis starts at 0. The database store's refusal of an expired or non-integer value is documented.
  - `pull`, `forever` (database: 315,360,000 seconds), `many` with defaults and the events.
  - The `flexible` keys, the fresh check (`created + fresh > now`), the stale TTL on `putMany` and the
    "refreshed since?" check inside the lock.
  - Tag flushes: array resets the tag IDs; Redis deletes the sorted-set entries.
  - Tagged `increment` uses the tagged key.
  - The failover "once per failing streak" logic is Laravel's `failingCaches`.
  - `RateLimiter`: `tooManyAttempts` resets an expired window; `availableIn` is `timer - now`, at least 0.
  - `cleanRateLimiterKey` reproduces the HTML 4.01 entity table, including `&sup2;`, `&frac14;` and `&#039;`.
  - `throttle`: the `md5(name.key)` and `sha1(user)` / `sha1(|ip)` keys, `Limit::none`, `after`, the duplicate-key
    fallback, and the rule that the lowest remaining count wins.
  - On a 429 the headers are `Retry-After`, `X-RateLimit-Reset` (`now + retryAfter`), `X-RateLimit-Limit` and
    `X-RateLimit-Remaining: 0`.
- **Security:**
  - File paths are `sha1(key)`, so there is no traversal.
  - Database table names are validated against `[A-Za-z0-9_]`. Keys, prefixes and values are bound parameters; a key
    of `x'); DROP TABLE cache; --` round-trips.
  - Redis keys are binary-safe arguments: a key containing `\r\nSET pwned 1\r\n` round-trips and creates no `pwned`.
  - Deserialization is source-generated JSON with no polymorphic type handling.
  - The throttle IP is `Connection.RemoteIpAddress`. `X-Forwarded-For` is never read, so it cannot be spoofed by a
    header.
  - `CacheSessionStore.LoadAsync` rejects a payload whose ID differs from the cookie's. Its check-then-write window is
    documented.
- **Memo:** it is kept on the `Request`, so it is per request, as Laravel's scoped binding is.
- **Publishing app:** every write path that changes the published list invalidates after the commit, with
  `CancellationToken.None`: web publish, API publish (direct and helper) and draft edit (web and API). The `ResetAndSeed`
  truncation includes `cache` and `cache_locks`.

## Verification 1

**Date:** 2026-12-15. **Scope:** the fixes in the uncommitted diff of the `m13-cache` worktree. Every reproduction
above was rerun, each new design was attacked, and the full suite and all three AOT proofs were rerun.

**Verdict: FAIL.**
- All 12 findings are fixed.
- One new **major** finding remains, V1-1: single-flight hands one store's value to another store's caller.
- There are also 2 new minor findings and 3 nits.

### Suite and AOT proofs

| Check | Result |
|---|---|
| `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release -m:1` | 0 warnings, 0 errors |
| `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release -m:1` | **1,656 passed**, 0 failed, 0 skipped; nothing aborted |
| Cache AOT proof | 0 warnings; `OK`, exit 0 |
| Redis AOT proof (`tests/LaraNet.Cache.RedisAotProof`) | 0 warnings; `OK`, exit 0 |
| Views AOT proof | 0 warnings; `OK`, exit 0 |

For each proof, the project was copied to a scratch folder with absolute project references, so ILC really compiled
it: `Generating native code` appears once in each log.

### The original findings, rerun

The probe was rebuilt against the new binaries. It drives the real `PublishedPostsCache` from `PoC.App.dll` and runs
on the array, file, database (PostgreSQL) and Redis stores, unless a row says otherwise.

| # | Rerun | Result |
|---|---|---|
| 1 | The reviewer's race through `PublishedPostsCache.GetAsync(load, …)` and `InvalidateAsync` | The next view is `[new,old]` on all 4 stores. 64 concurrent bumps go from 1 to 65 on all 4, so no bump is lost. **Fixed** |
| 2 | 64 concurrent `AttemptAsync` on a limit of 10; 64 concurrent `HitAsync` | Exactly 10 allowed and 10 counted on all 4; 64 hits counted 64 on all 4. **Fixed** |
| 3 | 100,000 limiter keys, then an hour later one write | 200,000 entries become 2. **Fixed** |
| 4 | 32 concurrent callers on a missing key | `remember` runs once and `flexible` runs once on all 4. **Fixed** (but see V1-1) |
| 5 | 20,000 refreshes that finish at once, then `WhenIdleAsync` | It returns; `Count` 0, `Running` 0. **Fixed** |
| 6 | Read `ThrottleRequests.TooManyAttemptsAsync` | `custom(request, headers)` is returned unchanged, matching Laravel. **Fixed** |
| 7 | 2,000 limiter keys expired, read and forgotten | 256 lock files. 32 concurrent adds give 1 winner; 32 `FileLock` acquires give 1 winner. **Fixed** |
| 8 | 50,000 expired rows, then one write with the lottery forced to 1 in 1 | It prunes 1,000 rows in 28 ms; `PruneExpiredAsync()` removes the other 49,000. **Fixed** |
| 9 | `RememberAsync` hits, 100,000 iterations | 0 B/op for both overloads (128 and 200 before). **Fixed** |
| 10 | `GetAsync<int?>` on a string | `InvalidOperationException` naming the key and the type. **Fixed** |
| 11 | `tests/LaraNet.Cache.RedisAotProof` | Committed; publishes and runs. **Fixed** |
| 12 | `BrowserContractM13Tests` | Has the `("array", 19132, true)` row, which publishes through `HelperPublishingController`. **Fixed** |

### New findings

#### V1-1. Major: single-flight hands one store's value to a caller on another store

**Where:** `src/LaraNet.Core/Cache/CacheRepository.cs`, `SingleFlightAsync`. The flight ID is
`{kind}␟{Name}␟{Prefix}␟{RefreshScope}␟{key}` and does not identify the store. The `Flights` table lives on the
`CacheContext`, which every repository built by one `CacheManager` shares. The decision record says the key includes
the "store", but only the store's name is in it.

**Reproduction:**

```csharp
var ctx = new CacheContext();
var a = new CacheRepository(new ArrayStore(), null, ctx); var b = new CacheRepository(new ArrayStore(), null, ctx);
var ta = a.RememberAsync<string>("k", 60, async ct => { await gate.Task; return "from A"; });   // A misses, leads
var tb = b.RememberAsync<string>("k", 60, ct => new ValueTask<string>("from B"));              // B misses, joins A's flight
// → B got 'from A'; B's store has '' (nothing cached in B)
```

**When it happens:** two repositories on one context share a name and a prefix but use different stores. Examples:
- every `CacheManager.Build(definition)` without a name, since all are named `ondemand` and get the global prefix;
- every `CacheManager.Repository(store)`, whose name is null.

Laravel's `Cache::build([...])` per tenant is a common pattern. With it, a concurrent miss can return tenant A's value
to tenant B, and B's own store is never filled.

**Expected:** a caller only ever gets a value from its own store.

**Fix:** put a per-store identity in the flight ID, or keep one flight table per store instance. A per-store identity
can be a sequence number from a `ConditionalWeakTable<ICacheStore, …>`, or `RuntimeHelpers.GetHashCode(Store)` plus a
reference check. Add a test with two unnamed repositories on one context.

**Verdict:** CONFIRMED.

#### V1-2. Minor: the post-list version counter restarts after 30 days and can reuse a live version

**Where:** `src/PoC.App/App/Services/PublishedPostsCache.cs:35` (`VersionLifetime = 30 days`) and `:63`.
`IncrementOrCreateAsync` keeps the counter's first expiry, so the counter expires 30 days after it was created,
however often it was bumped. It then starts again at 1.

**Scenario:**
1. On day 0, one edit sets the version to 1.
2. Five minutes before day 30, a view caches the list under `v1`.
3. The counter expires.
4. A publish creates the counter again at 1.
5. Every view for the next 4 minutes reads the stale `v1` list, which does not show the new post.

**Reproduction:** run the steps above with a manual clock, on the array, file and database stores. The view after the
publish is `[old]` on all three; the probe did not run this scenario on Redis. The same happens whenever version N is
reached again within 10 minutes of a restart, so a quiet site (small N) is the most exposed.

**Fix:** never let the version restart while a list under it may be alive. Options:
- store the version forever;
- set the version to a fresh random value or timestamp on each invalidation (`PutAsync(VersionKey, Guid/ticks)`),
  so a version is never reused;
- or extend the counter's TTL on every bump.

**Verdict:** CONFIRMED.

#### V1-3. Minor: a take-back that lands after its window ends opens a new window at -1

**Where:** `RateLimiter.AttemptAsync` and `ThrottleRequests.HandleAsync` take back a refused or failed hit with
`IncrementAsync(key, window, -1)`. If the window ended between the hit and the take-back, `IncrementOrCreateAsync`
creates the key at **-1**, with a fresh window and a fresh `:timer`.

**Reproduction:**
1. With a manual clock, make 3 hits on the key.
2. Advance 61 s.
3. Call `DecrementAsync`.
4. Call `AttemptAsync(limit 2)` 5 times: 3 are allowed instead of 2.

This happens on array, file and database alike. In real use the gap is the microseconds between two store calls at a
window boundary, so the effect is at most one extra request per window.

**Fix:** never create a key on a take-back. Use a decrement that only applies to a live key, such as the store's plain
`DecrementAsync`, which on the database ignores missing and expired rows, or a `DecrementIfLiveAsync`. Alternatively,
clamp the count at 0.

**Verdict:** CONFIRMED (simulated with a manual clock).

#### Nits

- **N1. Database prune failures.** The database prune lottery runs inside the write and uses the caller's token. A
  prune that fails or is cancelled therefore reports an error for a write or count that already succeeded. Through
  `FailoverStore`, that write is then repeated on the next store, so a hit counts twice there until the window ends.
  This was not reproduced (PLAUSIBLE). **Fix:** run the prune with `CancellationToken.None` and catch and log its
  exceptions.
- **N2. Counter keys with no expiry.** A counter key that already exists with no expiry, for example written by
  `ForeverAsync` or by `Cache.IncrementAsync` on array and file, stays without one after `IncrementOrCreateAsync` on
  array, file and database. On Redis the script gives it the window (TTL 29.997 s for a 30 s window). The rate limiter
  never creates such keys itself, and array, file and database behave as Laravel does. Redis now differs from the
  other stores; document that.
- **N3. Single-flight trade-offs.** A cancelled leader makes the waiters run the callback again: two runs measured,
  which is correct. A hung factory keeps one `Flights` entry until it ends; waiters with a token leave, and waiters
  without one wait for good, as a direct call would. Neither is wrong, but the parity table could say so.

### The new designs, attacked

- **Version key (#1).** Each of the five write paths bumps the version only after its commit returns, with
  `CancellationToken.None`: web publish, web edit, API publish (direct and helper) and API edit. A failed or
  rolled-back publish returns before the bump, which is correct because nothing changed. 64 concurrent bumps lose
  none on any store. Old `v{n}` lists expire after 10 minutes: one key per version, each bounded by `Lifetime`. If the
  bump itself throws after the commit, the client gets an error, and V1-2 is the only remaining hole.
- **Atomic counter (#2).**
  - A crash between a hit and its take-back leaves the count one too high only until the window ends. Every counter
    the limiter creates has a TTL (count 0 after its window on every store), so it is never too high for good.
  - Redis: no TTL drift. After 1.5 s and 5 more increments, a 3 s window had 1.496 s left.
  - Failover: when the primary dies after counting, the next store counts the hit again. Both counts expire with
    their windows, so the extra count is bounded (see N1).
- **Single-flight (#4).** A cancelled waiter leaves (`Canceled`) while the leader and another waiter both get 7, and
  the callback runs once. A cancelled leader makes its waiters retry, and one of them computes. A failing callback
  reaches every waiter (the implementer's test). Memory is one entry per in-flight key, removed in `finally`. V1-1 is
  the defect.
- **Sweep (#3).** It runs on a writing thread, at most once per interval, with an `Interlocked` guard, and removes
  only the exact entry it saw (`TryRemove(pair)`). 16 threads writing and reading through repeated sweeps raised 0
  errors. Its cost lands on one request per minute: 136 ms to remove 1,000,000 expired entries and 37 ms to scan
  1,000,000 live ones. That is acceptable for an in-process store.
- **DB prune lottery (#8).** One indexed batch of 1,000 rows took 28 ms on 1 write in 1,000 by default. It is
  thread-safe: concurrent prunes delete disjoint or already-deleted rows. See N1.
- **Stripe locks (#7).** 256 lock files are never deleted. The file store's own expired-entry delete only tries the
  lock (`TryLock`), so it never waits for a stripe its caller already holds, and no deadlock was seen. Waiting for a
  stripe instead of failing fast is right when 1/256 of the keys share it.

### Rejected suggestions

| Suggestion | Judgement |
|---|---|
| #7, delete the `.lock` after the entry | **Accepted.** The inode race is real: a waiter blocked on the old file's inode and a newcomer that creates a new file at the same path would both "hold" the lock. Fixed stripes avoid it. `FlushAsync` still deletes the stripes under any holders, but a flush already drops every entry and lock (Laravel's too), so nothing new is lost |
| #4, single-flight as an opt-in | **Accepted**, given the roadmap's once-per-node goal. V1-1 must be fixed first |
| #2, `EXPIRE … NX` | **Accepted.** `TTL == -1` inside the same script is atomic and works before Redis 7 |
| #3, an entry limit | **Accepted.** The sweep bounds memory by the live entries, and the docs steer per-client keys to `database` and `redis` |
| #8, a hosted service | **Accepted.** There is no scheduler; the lottery and `PruneExpiredAsync()` are enough |
| #1, a "dirty" marker | **Accepted**: the version key is the better design. But its 30-day restart needs the fix in V1-2 |

### Left to do

1. Fix V1-1, then add a test with two unnamed repositories on one context.
2. Fix V1-2 and V1-3.
3. Consider N1 to N3.

## Verification 2

**Date:** 2026-12-15. **Scope:** the fixes for V1-1 to V1-3 and N1 to N3 in the uncommitted diff of the `m13-cache`
worktree. The Verification 1 reproductions were updated for the new API (the version is a string, take-backs go
through `TakeBackHitAsync`) and rerun on the array, file, database and Redis stores. New probes attacked the store
id, the GUID version key and `IncrementIfLiveAsync`. The full suite and all three AOT proofs were rerun.

**Verdict: PASS.**
- V1-1 to V1-3 and N1 to N3 are fixed.
- One new **minor** finding, V2-1. It is not caused by this round's fixes: the file store's `ForgetAsync` is not
  serialised with its locked counter updates.
- One new nit, V2-2.
- Nothing new is major or critical.

### Suite and AOT proofs

| Check | Result |
|---|---|
| `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release -m:1` | 0 warnings, 0 errors |
| `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release -m:1` | **1,670 passed**, 0 failed, 0 skipped; nothing aborted |
| Cache AOT proof | 0 warnings; `OK`, exit 0 |
| Redis AOT proof | 0 warnings; `OK`, exit 0 |
| Views AOT proof | 0 warnings; `OK` (HTTP 200, 419 without a token), exit 0 |

For each proof, the output and `bin`/`obj` folders were deleted first. Each proof was published from a scratch copy
with absolute project references, and `Generating native code` appears once in each log.

### Verification 1 findings, rerun

| Finding | Reproduction | Now |
|---|---|---|
| V1-1 (major) | Two unnamed repositories on two `ArrayStore`s share one context. A's slow `RememberAsync("k")` is in flight when B asks for the same key | **Fixed.** B gets `from B`, and B's store holds `from B`. Single-flight still runs the callback once for 32 callers on array, file, database and Redis |
| V1-2 (minor) | A version is set, then 400 days pass (formerly 30). The list is read, a post is published, and the list is read again | **Fixed** on array, file and database: the view is `[new,old]`. A publish writes a new random GUID, so a new version can never match a list cached under an old one |
| V1-3 (minor) | 3 hits, then 61 s pass. `TakeBackHitAsync`, then `AttemptAsync` with a limit of 2, five times | **Fixed** on array, file and database: the late take-back writes nothing, the key does not exist, and 2 of 5 are allowed (formerly 3). A take-back at exactly t+60 s writes nothing too. Redis uses the same `EXISTS` check, inside a script |
| N1 (nit) | Prune lottery failures | **Fixed.** `MaybePruneAsync` passes `CancellationToken.None`, catches the error and logs it as a warning, so the write succeeds and failover does not run it twice |
| N2 (nit) | A counter key with no TTL | **Fixed**, by making the stores agree. Redis's script now sets the window only when the count is new (`value == amount`), so a key that already exists with no TTL keeps no TTL, as it does on array, file and database. The probe shows Redis TTL is none, and the other stores keep the key forever (6). The script comment says so. No drift: TTL is 1.496 s after 5 more increments of a 3 s window |
| N3 (nit) | Single-flight trade-offs | **Fixed.** `SingleFlightAsync`'s summary and the decision record's parity table document that a cancelled leader makes a waiter rerun the callback, and that a hung callback keeps its flight. The probe still shows this behaviour: one `Flights` entry while the callback hangs, and a waiter with a token leaves |

Regressions on all four stores:
- **#1 race:** the next view is `[new,old]`.
- **#2 limiter:** with a limit of 10 and 64 concurrent attempts, 10 are allowed and the count is 10. 64 concurrent hits count 64.
- **64 concurrent invalidations:** each leaves exactly one GUID.

### The new designs, attacked

**Store id (`CacheContext.StoreId`).**
- **Duplicates:** none possible. An id comes from `Interlocked.Increment` on a static `long`, inside
  `ConditionalWeakTable.GetValue`, which is thread-safe and runs one factory result per key. 32 threads creating
  320,000 stores got 0 duplicates.
- **Reuse:** none. The counter only grows, so a store that has been collected never gives its id to a new one. A
  running flight also holds its repository, and so its store, alive through the closure, so its id cannot be
  collected while the flight runs.
- **Wrappers:** a wrapper has its own id, not the inner store's.
  - `MemoizedStore` is keyed on the memo instance. Probe: a base repository, a memo repository over it and a third
    store share one context; with base's flight in progress, the factory ran 3 times, and every caller got its own
    store's value. So base and memo callers on the same key each run the factory once, rather than sharing one run.
    That costs one extra factory run per request scope, never a wrong value (V2-2).
  - `FailoverStore` is the same: its id is its own, and it never shares a flight with a repository that uses one of
    its inner stores directly.
  - `TaggedCache` uses the parent's store and adds the tag scope, which is correct.

**GUID version key.**
- **A stale reader** writes its list under a version an invalidation has already replaced. Probe: the orphan exists
  after the race and is gone 11 minutes later, on array, file and database.
- **Growth is bounded:** at most one orphan per invalidation that races a reader, and each lives at most the list's
  10-minute TTL. The array sweep and the database prune remove them.
- **Lifetime:** the version key itself is `Forever`: never expires on array, file and Redis, and 10 years on the
  database. There is one key per application, so this costs nothing.
- **Flush** deletes the version key, and readers fall back to `"0"`. Probe:
  - After a flush, the version is absent.
  - The first read loads fresh data (`[newer,new,old]`): the old `v0` list, if there was one, was flushed in the same
    call.
  - A publish after the flush writes a new GUID, and the next view is `[newest,newer,new,old]`.
- **Residual risk:** a reader that started before the flush could write a `v0` list after it. That list would show
  until the next publish or its 10-minute TTL. It is the same bounded window as any stale reader, and only after a
  manual flush.

**`IncrementIfLiveAsync`: atomic with respect to expiry?**

| Store | Mechanism | Verdict |
|---|---|---|
| array | A CAS loop. It reads the entry, returns `null` if the entry is missing or expired, and swaps in `TryUpdate(key, next, existing)` with the entry's own expiry | Atomic. If the entry expires between the check and the swap, the swap writes an already-expired entry: the same as running just before the expiry |
| file | Takes the stripe lock (`LockAsync`). Reads the entry: an expired one is a miss, and its delete only tries the lock (`TryLock`), so it cannot deadlock on the stripe this call holds. Then writes with the entry's own expiry, and releases the lock | Atomic with respect to other increments, which all take the stripe lock: 100 + 64 hits − 64 concurrent take-backs gives 100. **Not atomic with respect to `ForgetAsync`**, which deletes without the lock (V2-1) |
| database | One `UPDATE … WHERE key = @key AND expiration > @now AND value ~ integer RETURNING value` | Atomic: PostgreSQL checks liveness and updates under one row lock. A missing or expired row matches nothing and returns `null` |
| redis | A Lua script: `EXISTS`, then `INCRBY` | Atomic: scripts run alone. An expired key is missing in Redis |
| memo / failover | `Drop(key)`, then forward to the inner repository; failover forwards through `AttemptAsync` | Each is as atomic as the store underneath |
| other stores | `HasAsync`, then `IncrementAsync` | Not atomic. This is documented in the method's summary, and every built-in store implements `ICounterStore` |

64 concurrent take-backs on a missing key created nothing on any of the four stores.

### New findings

#### V2-1. Minor: on the file store, a clear that races a counter update is lost

`FileStore.ForgetAsync` deletes the file without the stripe lock. `IncrementOrCreateAsync` and `IncrementIfLiveAsync`
read the count under that lock and write it back afterwards. A forget that lands between their read and their write
is undone: the write puts back the old count plus the change, with the old expiry. In 200 rounds per probe:

| Race | file | array, database, redis |
|---|---|---|
| `ClearAsync` against `TakeBackHitAsync` on a count of 2 | Count survives the clear 83 and 103 times (count 1, timer gone) | 0 |
| `ClearAsync` against `HitAsync` on a count of 5 | Count above 1 afterwards 22 times (the clear lost) | 0 |

- **Impact:** a limiter cleared after a success, such as a login, can stay at its old count until the window ends. It
  takes a concurrent request on the same key, and only the file store is affected. It is bounded by one window.
- **Cause:** not this round's fixes. The same read-then-write under the stripe lock has been there since #2's fix. The
  old take-back went through `IncrementOrCreateAsync` and had the same race.
- **Fix:** take the stripe lock in `ForgetAsync`, or in the delete-for-counters path. Then add a probe test: clear
  racing hits, for N rounds, on the file store.

#### V2-2. Nit: wrappers do not share a flight with the store they wrap

`MemoizedStore` and `FailoverStore` get their own store ids. A caller on the memo repository and a caller on its base
repository, missing the same key at the same time, each run the factory. The values are right and only one extra run
happens per wrapper. Possible fix: key the flight on the innermost store. Leaving it as is would also be reasonable.

### Left to do

1. Consider V2-1: a stripe lock in `FileStore.ForgetAsync`.
2. V2-2 needs no action unless the benchmark's once-per-node check runs through a memo repository.
