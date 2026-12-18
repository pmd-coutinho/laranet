# M25 · Sessions: parity with Laravel 12

This table maps Laravel 12's session (`Illuminate\Session\Store`, `StartSession`, the `file`, `redis` and cache-based
handlers, `config/session.php`) to LaraNet's `Session`, `StartSession` and session stores. The reference is
`laravel/framework` v12.77.0, recorded by [`conformance/m25-laravel/laravel.php`](../../conformance/m25-laravel/laravel.php)
(section `session`). The decision record is [2026-12-18-m25-request-layer.md](../decisions/2026-12-18-m25-request-layer.md);
the guide is [Sessions](../guide/sessions.md). Sessions came in M9 and the web stack ([browser.md](../guide/browser.md));
this table covers what M25 added and the parts M25 checked against Laravel.

Status words:

- **Same** behaves as Laravel's; the named test proves it.
- **Different** exists and differs as described.
- **Extension** is a LaraNet addition.
- **Left out** does not exist; the reason is given.

Tests are `Class.Method` in `tests/LaraNet.Tests/RequestLayer/`.

## Values

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `put`, `get`, `has`, `exists`, `missing`, `pull`, `forget`, `flush`, `all`, `only`, `except` | The same names; `Get(key, default)`, `Pull(key, default)` | Same | `NamesSessionContextConformanceM25Tests.SessionFlashNowReflashKeepAndValuesMatchLaravelAcrossRequests` |
| Any PHP value, stored with `serialize()` (or `json_encode` with `serialization => 'json'`) | Strings as they are; numbers and booleans (`Put(key, long/bool/double)`, `GetInteger`, `GetBoolean`, `GetNumber`); any other type as JSON through a source-generated `JsonTypeInfo<T>` (`Put(key, value, context.T)`, `Get(key, context.T)`) | Different | Never a polymorphic or type-named serializer, so a session payload cannot create arbitrary types. `SessionM25Tests.TypedValuesRoundTripAsJsonThroughSourceGeneratedContexts` |
| `push`, `increment`, `decrement`, `remember` | The same; `Push<T>` and `Remember<T>` take a `JsonTypeInfo<T>` | Same | Compared value for value with the recording. `NamesSessionContextConformanceM25Tests.SessionFlashNowReflashKeepAndValuesMatchLaravelAcrossRequests` |
| `previousUrl`, `setPreviousUrl`, `hasOldInput`, `getOldInput` | `PreviousUrl`, `SetPreviousUrl`, `HasOldInput`, `Old` | Same | M9's tests |

## Flash data

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `flash` (for this request and the next), `now` (this request only), `reflash`, `keep`, and the `_flash.new` / `_flash.old` aging at the end of each request | The same, with typed overloads (`Flash<T>`, `Now<T>`) | Same | Eight scenarios across three requests each; every request's keys and its new and old flash keys are compared with the recording. `NamesSessionContextConformanceM25Tests.SessionFlashNowReflashKeepAndValuesMatchLaravelAcrossRequests` |
| `flash($key)` without a value (`true`) | `Flash(key)` stores `"true"` | Same | Same test |

## Identity and fixation

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `regenerate()` (new ID, same data), `invalidate()` (new ID, no data), `migrate()`, `regenerateToken()` | The same | Same | `SessionM25Tests.RegeneratingOnLoginRetiresThePlantedIdWithEveryStore` |
| Login regenerates the ID; the old ID is destroyed in the store | The same with the memory, file, Redis and cache stores: a planted ID no longer loads after login (the cookie store keeps no server-side ID) | Same | Same test, once per store |
| The ID is 40 alphanumeric characters; an ID that is not well formed is replaced | 43 base64url characters (256 bits); the same rule | Different | Longer ID. M9 |

## Stores

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `file` driver (`FileSessionHandler`): one file per session in `storage/framework/sessions`, older than the lifetime not read | `FileSessionStore`, `services.AddFileSessions(directory?)` | Same | `SessionM25Tests.AFileStoreRefusesAFileWhoseContentNamesAnotherSession` |
| The file name is the ID | Only an ID the framework could have issued becomes a path, and the path must be directly inside the directory | Same | Laravel validates the ID too. `SessionM25Tests.AFileStoreNeverTurnsATamperedIdIntoAPath` |
| Writes in place under `LOCK_EX` | Writes a temporary file, then renames it over the old one; files are readable by the owner only on Unix | Different | A crash never leaves half a session. A directory the store creates is `0700`. `SessionM25Tests.AFileStoreWritesAtomicallyForTheOwnerOnly`, `SessionM25Tests.AFileStoreCreatesItsDirectoryForTheOwnerOnly` |
| Garbage collection: the `lottery` (`[2, 100]`) runs `gc($lifetime)`, which deletes files not written within the lifetime | The same, through `ISessionGarbageCollector` | Same | `SessionM25Tests.GarbageCollectionDeletesOnlyExpiredSessionFiles`, `SessionM25Tests.TheLotteryHitsAboutAsOftenAsConfigured` |
| `redis` driver (cache-based: the `redis` cache store) | `session.driver = redis` uses the cache store of that name; `services.AddRedisSessions()` (LaraNet.Cache.Redis) is a dedicated store with `SET ... EX` | Same | The dedicated store prefixes every key (`laranet_session:` by default), builds a key only from a well-formed ID, and uses NX for a new session and XX for an update, so a destroyed session is not written back. `SessionM25Tests.ARedisStorePrefixesKeysAndNeverReadsAnotherKey` |
| `array`, `cookie`, `database` drivers | `array` (memory), `cookie` (LaraNet's default, encrypted), `database` (`AddPostgresSessions` from LaraNet.Data) | Different | LaraNet's default driver is `cookie`, Laravel's is `database` |
| `memcached`, `dynamodb`, `apc` drivers | The cache store of that name (or `session.store`), when one is registered; a clear error when no cache is | Same | As Laravel's `CacheBasedSessionHandler`. LaraNet has no memcached, DynamoDB or APC store of its own: register a cache store under that name. `SessionM25Tests.ACacheBackedDriverKeepsSessionsInTheCacheStoreItNames` |
| A session written by PHP Laravel | — | Left out | The stored format is LaraNet's own JSON; sessions are not shared with a PHP application |

## `config/session.php`

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `driver`, `lifetime`, `files`, `store`, `lottery`, `cookie` | Read from the `session` configuration file into `WebOptions` and the store; a store registered in code wins | Same | `SessionM25Tests.TheSessionConfigFileChoosesTheDriverAndCookieOptions` |
| `secure` (`env('SESSION_SECURE_COOKIE')`, null by default), `same_site` | `secure` is PHP-truthy (`true`, non-zero, any string but `""` and `"0"`, so `SESSION_SECURE_COOKIE=1`, `on`, `yes` and `true` set `Secure` cookies); `null` and the falsy values leave the value set in code. `same_site` applies when code never assigned `WebOptions.SameSite` (an explicit `Lax` counts) or when it is stricter | Different | The file never weakens a cookie policy set in code (Laravel's config is the only source there). `SessionM25Tests.TheSessionConfigFileNeverLowersCookiePoliciesSetInCode`, `SessionM25Tests.TheSessionConfigFileTreatsNullAsNotSetAndMayLoosenOnlyTheDefaults`, `Round3FixesM25Tests.TheSessionFilesSecureFollowsPhpTruthinessAndNeverLowersCode`, `Round3FixesM25Tests.SessionSecureCookieFromTheEnvironmentMakesCookiesSecureAsInLaravel`, `Round3FixesM25Tests.TheSessionFileNeverLoosensASameSiteSetInCode` |
| An unknown `driver` | Startup error naming the drivers there are | Different | Laravel fails on the first request |
| `expire_on_close`, `encrypt`, `connection`, `table`, `path`, `domain`, `http_only`, `partitioned` | — | Left out | Not read: the session cookie is always `HttpOnly`, always encrypted, on `/` and the request's host; the database store is configured in code |
