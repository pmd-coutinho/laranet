# Sessions

The basics (`request.Session()`, flash data, the cookie, CSRF, the cookie and PostgreSQL stores) are in
[Browser routes](browser.md#sessions). This page covers what M25 added: the `file` and `redis` stores, values other than
strings, the rest of Laravel's session methods, and `config/session.php`. Every difference from Laravel is in the
[session parity table](../parity/session.md).

## Values

Strings go in and come out as they are. Numbers and booleans have their own overloads, and other values are stored as JSON
through a source-generated context:

```csharp
var session = request.Session();
session.Put("visits", 3L);
session.Put("beta", true);
session.Put("cart", cart, AppJsonContext.Default.Cart);    // [JsonSerializable(typeof(Cart))] in your context

long? visits = session.GetInteger("visits");
bool? beta = session.GetBoolean("beta");
Cart? saved = session.Get("cart", AppJsonContext.Default.Cart);
```

There is no `Put(string, object)`. A serializer that writes type names could let a tampered session create arbitrary
types, so LaraNet never uses one. Keep the type's `JsonTypeInfo` in a `JsonSerializerContext`, as for request bodies.

Laravel's other methods are there: `Push` (a list), `Increment`/`Decrement`, `Remember`, `Only`, `Except`, `Exists`,
`Missing`, `Forget`, `Flush`, `Pull(key, default)`, `Keep(keys)` (keep some flash data one more request),
`Reflash()`, `Migrate()`, and `Flash<T>`/`Now<T>` for typed flash data. Flash data ages exactly as Laravel's does:
the conformance tests replay eight recorded multi-request scenarios.

## Stores

| Store | Register | Notes |
|---|---|---|
| Cookie (default) | — | The whole session, encrypted, in the cookie ([Browser routes](browser.md#sessions)) |
| File | `services.AddFileSessions()` or `"driver": "file"` | One file per session in `storage/framework/sessions` |
| Redis | `services.AddRedisSessions()` (LaraNet.Cache.Redis) or `"driver": "redis"` | A dedicated store, or the `redis` cache store |
| PostgreSQL | `services.AddPostgresSessions()` (LaraNet.Data) | [LaraNet.Data](database.md#sessions) |
| Cache | `"driver": "<cache store>"` | Laravel's cache-based handler over any registered cache store |
| Memory | `"driver": "array"` | Tests and single-process demos |

The server-side stores delete the old ID when a login regenerates the session, so a planted or stolen ID stops working.
Session fixation tests run against each of them.

### File

`FileSessionStore` writes each session to a file named by its ID:

- Only an ID the framework could have issued (43 base64url characters) becomes a path, and the path must be directly
  in the directory. A tampered cookie cannot read or write another file.
- Each write goes to a temporary file that is then renamed over the old one, so a crash never leaves half a session. On
  Unix the files are readable by the owner only.
- A file older than the lifetime is not read. Garbage collection deletes such files on 2 requests in 100 by default
  (Laravel's lottery: `WebOptions.SessionLotteryChances` and `SessionLotteryOutOf`, or `session.lottery`).

Use one directory per application and keep it out of the public directory. Several processes can share it on one
machine; across machines, use Redis or PostgreSQL.

### Redis

`services.AddRedisSessions()` uses the `IConnectionMultiplexer` in the container (or the one you pass). Every key gets
a prefix (`laranet_session:` by default; pass `prefix:` to share a Redis between applications), and a key is built only
from a well-formed ID, so a tampered ID never reaches another key. A new session is written with `NX` and an update with
`XX`, so a request that finishes after a logout cannot bring the session back. The key expires with the idle timeout.

## `config/session.php`

With a `session` configuration file (an [`IConfigFile`](configuration.md) named `session`; LaraNet does not load
`config/*.json` files), `AddWeb()` reads Laravel's keys, shown here as JSON:

```json
{
  "driver": "file",
  "lifetime": 120,
  "files": "/var/lib/myapp/sessions",
  "lottery": [2, 100],
  "cookie": "myapp_session",
  "secure": true,
  "same_site": "lax"
}
```

`driver` is `cookie`, `file`, `array`, `redis`, or the name of a cache store (`store` picks another one). A store
registered in code wins over `driver`. An unknown driver is an error at startup. `memcached`, `dynamodb` and `apc`
keep sessions in the cache store of that name (register one with `AddCache`), as Laravel's `CacheBasedSessionHandler`
does.

`secure` and `same_site` never weaken what code set. `secure` follows PHP's `(bool)`, which Symfony's `Cookie` applies to Laravel's
`'secure' => env('SESSION_SECURE_COOKIE')`: `true`, a non-zero number, or any string but `""` and `"0"` (`1`, `on`, `yes`,
`true`) makes cookies `Secure`; `null`, `false`, `0`, `"0"` and `""` leave `WebOptions.SecureCookies` as it is. `same_site`
replaces the value in `WebOptions` only when code never assigned `SameSite` (an explicit `Lax` counts as assigned), or
when the file's value is stricter (`strict` over `lax` over `none`). A session directory the `file` driver creates is `0700` on Unix. `expire_on_close`, `encrypt`,
`path`, `domain`, `http_only` and `partitioned` are not read: the cookie is always encrypted and `HttpOnly`.
