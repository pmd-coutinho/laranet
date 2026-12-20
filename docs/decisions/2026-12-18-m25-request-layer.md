# M25 · Finish the request layer

**Status** — **Kept** (Linux benchmarks 2026-12-20, [evidence](../evidence/m25-bench/linux/README.md); implemented and reviewed through an independent review, two fix rounds, a recheck and a third review). Every finding fixed or answered (decisions 22–34; see the review history below).

**Scope.** Laravel's default global middleware, named middleware with string parameters, groups and priority; CORS from
`config/cors.php`; the `file` and `redis` session stores and values other than strings; Vite's HMR WebSocket proxy;
`config/logging.php` channels, `Log.WithContext`/`ShareContext` and Laravel's `Context`, carried into queued jobs and
broadcasts.

**Performance evidence until the benchmarks run.** No load benchmarks were run. Allocation tests on a warm request:

- With Laravel's default global stack, a request allocates no more than with no global middleware, on a plain path
  and on `api/*`, where `HandleCors` adds its header
  (`RequestLayerAllocationM25Tests.TheDefaultGlobalStackAddsNoAllocationToAWarmRequest`,
  `RequestLayerAllocationM25Tests.TheDefaultGlobalStackAddsNoAllocationToAWarmApiRequestThatGetsCorsHeaders`).
- What the stack decides for a request (the trusted proxies, trimming, empty-to-null) is one reference on `Request`,
  to a shared immutable state. Requests from the server are pooled, so it allocates nothing; a request made with
  `Request.Create` is 8 bytes larger than before M25 (`P4AuthTests`: TokenGuard 1,568 B before M25, 1,576 B now).
- `TrimStrings` and `ConvertEmptyStringsToNull` allocate nothing when no value changes: query reads, the form and a
  JSON body that needs no rewrite
  (`RequestLayerAllocationM25Tests.TrimStringsAndConvertEmptyStringsToNullAllocateNothingWhenNothingChanges`).
- The existing allocation tests (`AllocationTests`, `QueryBindingM62Tests`, `QueryBindingReviewM62Tests`) pass. The
  two M6.2 query-binding classes now opt out of `TrimStrings` and `ConvertEmptyStringsToNull` (below); with the two
  middleware back in, their allocation assertions still pass.

**Tests changed by M25.** Five existing test classes opt out of `TrimStrings` and `ConvertEmptyStringsToNull`, because
they pin M6.2's binders themselves: `QueryBindingM62Tests`, `QueryBindingReviewM62Tests`,
`QueryBindingSecondConsumerTests`, `FormNullabilityM62Tests` and `DraftFormTests`. `RouteListingM62Tests` lists the new
global middleware. With the defaults in, 13 of their outcomes change, all as Laravel's do:

- strict query binding accepts `count=%201`, `count=5%00`, `price=5%00`, `ratio=5%00`, `big=5%00%00`,
  `day=2026-12-14%00`, `at=...Z%00`, `id=<guid>%00`, `owner=%201`, `owner=1%00` and `page=%001` (each trimmed by
  `Str::trim`, which includes NUL);
- `DraftForm` accepts `{"title":"a\u0000","body":"b\u0000"}`;
- `FormNullability`'s `{"title":""}` is a 422 (the empty string becomes null).

`DefaultInputNormalizationM25Tests` pins the new default outcomes. M24's `HttpClientM24Tests` and
`HttpReviewFixesM24Tests` now count the handlers their own factory used (decision 30).

**Parity tables:** [middleware](../parity/middleware.md), [sessions](../parity/session.md),
[logging and Context](../parity/logging.md), and the [overview](../parity/overview.md).

**Guides:** [middleware](../guide/middleware.md), [sessions](../guide/sessions.md), [logging](../guide/logging.md),
[Vite's HMR proxy](../guide/browser.md#static-files-and-vite).

**Conformance.** The Laravel answers come from [a pinned Laravel 12.77.0 app](../../conformance/m25-laravel) with
`fruitcake/php-cors` and Monolog 3 on PHP 8.4 (`run-laravel.sh`; `nix shell nixpkgs#php84 nixpkgs#php84Packages.composer`
on NixOS). `recorded/laravel.json` holds:

- `TrimStrings`/`ConvertEmptyStringsToNull` on query, form and JSON input, every code point of `Str::trim`, and except
  patterns.
- `TrustProxies` and `TrustHosts` over a matrix of peers, forwarded headers and patterns.
- `ValidatePostSize` and `SetCacheHeaders`, ETags and 304s included.
- `HandleCors` on seven configurations and fifteen requests each.
- Middleware name resolution, groups, priority sorting and the default aliases, groups, priority and global stack.
- Eight multi-request session flash scenarios.
- `Context` operations, scopes, its job payload, log records, Monolog's line format and placeholder replacement.

The tests compare LaraNet with the recording without PHP. Each allowed difference is listed in the test with its
reason, and any other difference fails.

**AOT proof.** `tests/aot/LaraNet.RequestLayer.AotProof` publishes with Native AOT and checks:

- the global stack in production (forged and trusted forwarded headers, `TrustHosts`);
- CORS with credentials;
- JSON trimming through a source-generated context;
- `cache.headers` with an ETag and a 304;
- `ValidatePathEncoding`;
- `Context` in a sync-queue job;
- the file and Redis session stores;
- log channels.

It is in `scripts/dev/aot-proofs.sh` and the CI AOT matrix. Run it with `nix shell nixpkgs#clang nixpkgs#lld
nixpkgs#zlib -c scripts/dev/aot-proofs.sh RequestLayer`. It reads `LARANET_REDIS`, as the Cache.Redis proof does.

## Decisions

1. **Laravel's default global stack, built once.** Every application runs `ValidatePathEncoding`, `TrustProxies`,
   `TrustHosts` (when enabled), `HandleCors`, maintenance mode, `ValidatePostSize`, `TrimStrings` and
   `ConvertEmptyStringsToNull` before its own global middleware.
   - The instances are built at startup and are singletons, so the stack adds no allocation to a warm request.
   - `InvokeDeferredCallbacks` is left out: LaraNet has no `defer()`.
   - `m.Remove<T>()`, `m.Replace<T>(...)` and `m.UseOnly(...)` follow Laravel's `remove`, `replace` and `use`.
2. **`TrustHosts` runs after `TrustProxies`.** Laravel lists it first but checks the host lazily, whenever it is read,
   so a trusted proxy's `X-Forwarded-Host` is checked too. LaraNet checks once per request, so it must run after
   `TrustProxies` to see the same host. Running it first would let a trusted proxy's forwarded host through
   unchecked.
3. **Names are resolved, and parameters parsed, once.** `MiddlewareCatalog` maps names to `MiddlewareAliasFactory`
   (`string[] → factory`), and the router resolves `RouteMiddleware.Named(...)` and `router.Middleware("...")` when the
   route is mapped.
   - The name ends at the first colon and the rest is split on commas, as `Pipeline::parsePipeString` does. `name:`
     has one empty parameter.
   - An unknown name, or invalid parameters (`cache.headers:` with an unknown option), fail at startup, not on the
     first request.
   - No class names in strings: a class name would need reflection. Register an alias instead.
4. **Groups and priority at mapping time.** Groups expand recursively, then route middleware is sorted with Laravel's
   `SortedMiddleware` algorithm and deduplicated as `uniqueMiddleware` does. The priority list holds types and
   interfaces (`IAuthenticatesRequests`, `IAuthorizesRequests` ...), since a factory has no class name.
5. **Input normalization where input is read.** `TrimStrings` and `ConvertEmptyStringsToNull` do not copy the request.
   They mark it, and `Query`, `QueryValues`, forms and `JsonAsync` apply the rules when they read.
   - Nothing is allocated when no value changes. A JSON body is rewritten only when a value changes.
   - Typed query and form binders keep `""` for an empty field. Validation treats it as Laravel treats the null
     (present, failing `required`), and `StringValues` has no null element.
   - The top-level password keys are not trimmed by default (Laravel's except list, dotted keys: a nested
     `user.password` is trimmed, in Laravel too).
6. **`TrustProxies` trusts nothing by default.** From an untrusted peer, forwarded headers change nothing: client IP,
   scheme, host and port.
   - For a multi-valued `X-Forwarded-Proto`, `-Host` or `-Port`, LaraNet takes the rightmost value, the one the trusted
     proxy appended. Symfony takes the leftmost, which the client can set.
   - `WebOptions.TrustedProxies` (before M25) is still honoured for the scheme and host. `m.TrustProxies` is the new
     way, and it also sets the client IP.
7. **`TrustHosts` patterns are anchored.** Laravel's `{pattern}i` matches anywhere, so `example\.com` trusts
   `example.com.evil.test`. LaraNet requires the pattern to match the whole host. An untrusted host is a 404 every
   time; Symfony throws once and then returns an empty host.
8. **`ValidatePostSize` checks before the body is buffered.** A `Content-Length` over the limit is a 413 before
   anything reads the body. By default the limit is the server's own (`MaxRequestBodySize`, Kestrel's 30,000,000
   bytes unless the application changed it), which the middleware reads and never changes, so nothing accepted before
   M25 is refused (decision 23). An explicit `m.ValidatePostSize(bytes)` also lowers the server's limit for the
   request, so a chunked body without a length is cut off at it while it is read.
9. **`SetCacheHeaders` as Laravel's.** It has the same options and `Cache-Control` text, and ETags are XXH128 of the
   body (`System.IO.Hashing`). `If-None-Match` (weak, `*`, lists) and `If-Modified-Since` give a 304 without the body.
   Symfony's default `Cache-Control: no-cache, private` is not added to other responses.
10. **CORS is secure where `fruitcake/php-cors` is permissive.**
    - `allowed_origins: ["*"]` with `supports_credentials: true` is refused at startup, because it would reflect any
      origin with credentials.
    - With a single allowed origin, php-cors sends it on every response. LaraNet sends it only to that origin, with
      `Vary: Origin`.
    - A disallowed origin gets no CORS headers.
    - Preflights are answered before routing and never reach the handler.
    - Everything else matches php-cors header for header.
11. **Session values are JSON through source-generated contexts.** The session's data stays a string map, and a value
    other than a string is stored as its JSON. Numbers and booleans have their own overloads. Other types take a
    `JsonTypeInfo<T>`. There is no `object` overload and no type-named serializer, so a session payload cannot create
    arbitrary types. Laravel's `push`, `increment`, `remember`, `keep`, `only` and `except` are on `Session`, and flash
    aging matches the eight recorded scenarios.
12. **The file store cannot be walked out of.** Only a well-formed ID (43 base64url characters) becomes a path, and the
    path must be directly inside the directory.
    - Writes go to a temporary file and are renamed over the old one, so they are atomic on one file system. The file
      mode is 0600 on Unix.
    - The file's content names its session, and a file naming another session is refused.
    - Garbage collection uses Laravel's lottery (2 in 100) and lifetime.
13. **The Redis store is its own, with prefixed keys.** `AddRedisSessions` writes `SET key value EX ttl`. A new session
    uses `NX` and an update `XX`, so a destroyed session is never written back. Keys are built only from well-formed
    IDs. `session.driver = redis` in `config/session.php` uses the `redis` cache store instead, as Laravel's
    cache-based handler does.
14. **Fixation is tested on every server-side store.** Regeneration on login destroys the old ID in the memory, file,
    Redis and cache stores. A planted ID does not load afterwards.
15. **Vite's HMR proxy is development only.**
    - `AddVite` does not register it in `production`, and it is idle without a dev server URL.
    - It connects only to the configured dev server.
    - It takes the same clients and hosts as the HTTP proxy, and the WebSocket `Origin` must be the page's own origin
      or an allowed host.
    - Only the `vite-hmr` and `vite-ping` subprotocols are forwarded.
16. **`Context` is an `AsyncLocal` per request and per job.**
    - The kernel starts a new context for each request, and the worker for each job. An async method restores the
      caller's on return, so nothing reaches the next request.
    - Until code first asks for a context, the kernel writes nothing, so an application that never uses `Context`
      pays nothing. After that, each request allocates a small repository.
    - A queue job alone does not turn this on: a job always gets its own context.
    - What turns it on is any read of `Context.Current`, anywhere in the process, and the read also leaves a context in
      the reading flow. Round 2 blamed `Context.EnterJob` for a full-run allocation failure; that was wrong. With the
      flag set, a request allocates a repository (+288 B), so `P4AuthTests` measures 1,864 B against its 1,664 B bound
      whenever a test that reads `Context.Current` ran first, and 1,576 B alone. The allocation tests now measure inside
      `Context.IsolateForTests()` (an async-local that hides the flag and the ambient context), so they do not depend
      on test order or on tests that run in parallel; the bound is unchanged.
17. **Only a safe subset goes into a context.** Strings, numbers, booleans, null, and lists and maps of them, up to 32
    levels deep, are allowed; anything else is refused when added.
    - The job payload carries `illuminate:log:context` with `data` and `hidden` as JSON values. Laravel's values are
      PHP `serialize()` strings, so payloads are not shared with PHP workers.
    - Hydration builds only these types.
    - A payload whose context cannot be read fails the job; the worker keeps running.
18. **LaraNet's own channel handlers, mapped to Microsoft.Extensions.Logging.** Laravel's channels are built from the
    `logging` configuration with handlers that follow Monolog (`single`, `daily`, `stack`, `stderr`, `syslog`,
    `errorlog`, `null`, `custom` via `Extend`), and they write Monolog's line format.
    - `AddLogChannels` registers an `ILoggerProvider`, so `ILogger` writes to the default channel with the context.
    - The [logging parity table](../parity/logging.md) maps each driver to its MEL counterpart.
    - `slack` and `papertrail` are documented only. Using one falls back to Laravel's emergency logger, as a broken
      channel does in Laravel.
    - A stack replaces placeholders when any of its channels does.
19. **Hidden context never reaches logs.** `ContextLogProcessor` adds `Context::all()` as `extra`, never the hidden
    values. The MEL bridge does the same.
20. **Sanctum's stateful middleware gets Laravel's options.** `validate_csrf_token` and `authenticate_session` can be
    turned off. `__SANCTUM_CURRENT_REQUEST_HOST__` reads the host through `TrustProxies`, so a forged forwarded host
    from an untrusted peer does not make a request stateful.
21. **`can:ability,param` with models.** Each named parameter is an argument. A parameter the generated dispatcher binds
    to a model is checked once it is bound, and the gate finds the policy by the model's runtime type. Any other
    parameter is its string value.

22. **CORS headers on error responses** (review finding 1). Laravel's routing pipeline renders an exception inside each
    stage, so `HandleCors` decorates a 500, `abort(404)`, a 422 and `ValidatePostSize`'s 413. `HandleCors` now catches
    what the rest of the pipeline throws, renders it with the application's `ExceptionHandler` (reported once, as the
    kernel would) and adds its headers. A client abort is rethrown. Recorded through Laravel's HTTP kernel for the
    default and a credentials configuration.
23. **`ValidatePostSize` never lowers a server limit** (finding 2). By default it checks `Content-Length` against the
    server's own `MaxRequestBodySize` and changes nothing; an application that raised or removed the limit keeps it.
    Only an explicit `m.ValidatePostSize(bytes)` sets a limit of its own, and it only lowers the server's.
24. **`config/session.php` never weakens cookies set in code** (finding 3, security). `secure` applies only when true:
    `null` (Laravel's published default) means "not set". `same_site` applies only over the default `lax` or when
    stricter. Parity where code sets nothing; security where it does.
25. **`can:` passes every parameter** (finding 4). As `Authorize::getGateArguments`: a bound model, a quoted literal, a
    route value's string, or `null` for a missing name, in order. The gate takes at most two typed arguments, so a
    third parameter is refused when the route is mapped, not answered with a 500. A parameter bound to no model is a
    404, as `.Can<TUser, TResource>()` answers. Recorded.
26. **`WithoutMiddleware<T>()` matches by the type a factory builds** (finding 5), so named (`can:`, `throttle:`) and
    framework middleware are removed too. The `can` alias keeps its concrete type, so priority still finds it through
    `IAuthorizesRequests`.
27. **`X-Forwarded-Prefix` is read, through one request root** (finding 7, reversed in round 3). Round 2 refused the
    header because routing, redirects, signed URLs and pagination had no shared base path. They have one now:
    `request.BaseUrl()` is a trusted proxy's prefix followed by `PathBase` (what `UsePathBase` sets), and
    `request.Root()` is the scheme, host, port and base URL, as Laravel's `Request::root()`.
    - `UrlGenerator.Route(request, ...)`, `AbsoluteRoute`, `Redirect.Route`/`To`, the fallbacks of `Back` and
      `Intended`, the intended and previous URL, signed URLs (signing and checking), pagination and `@vite` tags all
      start from it. Routing never does: a route matches the path the application receives.
    - Read only from a peer that `TrustProxies` trusts, only when `XForwardedPrefix` is in `headers:` (it is in
      `TrustedHeaders.LaravelDefault` and `XForwardedTraefik` again), and only the first value, as Symfony reads it.
    - Validation is Laravel 12.77's `normalizeForwardedPrefix` (round 4): every comma-separated value gets a leading
      slash if it lacks one and must match `^(/[A-Za-z0-9\-._~%!$&*+;=:@]+)*/?$`; one failing value drops the whole header.
      `'`, `(`, `)`, `?`, `#`, `\`, spaces, non-ASCII, `//` and `/app//` are refused as in Laravel (round 3 let `'()`
      and `/app//`-like shapes through). Extra, for safety: dot segments (also `%2e`, which Laravel's pattern allows), bad `%` escapes,
      encoded slashes and backslashes, control characters and more than 2,048 characters also drop it, because a browser would
      normalise a generated or signed URL to another path. Recorded (23 cases) and diffed.
    - **Deployment (as in Laravel):** a client-supplied prefix moves a signature between routes (the signed path is
      `prefix + path`), so a trusted proxy must set or clear the header (nginx `proxy_set_header X-Forwarded-Prefix "";`,
      Traefik's `StripPrefix`), and an application not under a prefix should leave `XForwardedPrefix` out of `headers:`.
      The round 3 note that a client "only changes its own response's links, and a signed URL it builds is not valid for any
      other prefix" was wrong and is withdrawn.
    - A signed URL is signed over the root with its prefix and verified against the request's root with its prefix:
      under `/app` it verifies only behind `/app`. A forced `UrlSigner.Root` is used as it is, with no base added.
    - `route(..., absolute: false)` leaves the root out in Laravel (`/posts/1`); the request overload keeps the base URL
      (`/app/posts/1`), the form a browser can follow. `AbsoluteRoute` is Laravel's default. Recorded (13 cases,
      `forwarded_prefix`) and diffed.
28. **Host and pattern hardening** (findings 13, 14). `StripPort` removes only a numeric port, as Symfony's
    `/:\d+$/`, so `app.test:abc` is not trusted as `app.test`. `TrustHosts` patterns use `RegexOptions.NonBacktracking`
    (linear time), falling back to the backtracking engine with a 50 ms timeout only for a pattern it cannot run
    (backreferences, lookarounds).
29. **The Vite HMR proxy exists only in `local` and `development`** (finding 12). Not in `staging`, `testing` or an
    application without an environment, whatever `public/hot` says. The `Origin` must match the request's scheme,
    port and host (or an allowed host): another app on another port of `localhost` is another origin. Sockets close
    after an hour without traffic and after twelve hours (`ViteOptions.HmrIdleTimeout`, `HmrMaxLifetime`). The HTTP
    dev proxy keeps "not production", as before, so existing setups in other environments keep working.
30. **M24 follow-ups fixed.** `ClientMessages.JsonToPhp` keeps a JSON integer a `long` (the conditional promoted it to
    `double`); `HttpJsonIntegersM25Tests`. The HTTP client tests count the handlers their own factory used
    (`HttpFactory.HandlersUsed`) instead of the process-wide count another test can change.
31. **Smaller fixes.** `ValidatePathEncoding` accepts a surrogate pair next to a `%` escape (finding 8); the `syslog`
    driver uses `Str::snake(app.name, '-')` as its ident and Laravel's line format, as Laravel's `prepareHandler` sets
    it; the file session store creates its directory `0700` (finding 16); `GateModelMiddleware` follows
    `RouteCanMiddleware`'s answers (finding 15).

32. **Round 3: the session file and syslog.** `secure` follows PHP's `(bool)` (`1`, `on`, `yes`, `true`), so
    `SESSION_SECURE_COOKIE=1` makes cookies `Secure`, as in Laravel. An explicit `WebOptions.SameSite` in code, `Lax`
    included, is only ever raised by the file. A failed syslog send closes the socket and the next record connects
    again, as `syslog(3)` does. Round 3 cut every record at 8 KiB; round 4 (F3) sends records whole and cuts, on a
    character boundary, only when the socket refuses the size (EMSGSIZE, a quarter of the send buffer, never below 8 KiB);
    a 50 kB record arrives whole, a 1 MB one is cut, and a send to a stalled daemon gives up after two seconds. HMR time limits over about 49.7 days mean no limit.
33. **`can:ability,Namespace\Type`** (`Authorize::isClassName`) decides the ability for the class through the policy
    registered for it. The name is matched by exact `Namespace\Type` against the `AddPolicy` model types, by string
    (no reflection per request). It is bound at startup where it can be seen (routes, groups on a route, the global
    stack: round 4, F4) and on the first request otherwise (published once with `Interlocked.CompareExchange`); a
    registered class never answers 500. A name no policy has stops the application, naming the registered ones. Laravel
    instead falls back, in `Gate::resolveAuthCallback`, to a defined ability of that name with the class string as the
    argument, runs the `before` hooks, and answers 403 only when nothing decides; LaraNet refuses it so a typo is never
    silent. It must be the only
    parameter. Quotes around a literal need not match (`/^['"](.*)['"]$/`). Recorded (`can_class`).

34. **Round 4: what the third review found (F1–F6).** F1 `X-Forwarded-Prefix` matches `normalizeForwardedPrefix` exactly (item 27).
    F2 the deployment note: the proxy sets or clears the header. F3 syslog sends records whole (item 32). F4 `can:` class
    names bind in the global stack and on first use. F5 the context's cost: any read of `Context.Current` makes every
    request allocate a context, +288 B on a minimal request (528 B before any read, 816 B after in the review's run;
    the test pins the difference, 150 to 420 B, not the absolute figure). A lazily created repository was not
    adopted: the per-request `AsyncLocal` write is part of that cost and a holder would save only the repository, while
    a context created lazily in a nested async method would be lost to its caller. An application that never reads
    `Context` pays nothing. F6 the `can:` class wording above.

## Review history

Implemented, then an independent review (3 blocking findings and a series of smaller ones), two fix rounds, a recheck, and a
third review. Round 1 fixed CORS on error responses, the server's body limit (never raised or removed), session cookie options
(never weakened), `can:` parameters, the HMR proxy limited to development, and trusted-proxy parsing. Round 2 added the one request root for
`X-Forwarded-Prefix`, `can:` class names and PHP truthiness for `secure`. Round 3 (review: 5,278 tests, 16/16 AOT proofs, M11 14+14, M12 5+5, build
0 warnings, recorder byte-identical) found F1–F6, fixed in round 4. Benchmarks are deferred to the final benchmark round.

## Differences from Laravel

Every difference is in the parity tables, with the test that pins it. The security ones:

- Anchored `TrustHosts` patterns.
- The rightmost forwarded value.
- No reflected origin with credentials, and a single allowed origin sent only to itself.
- Typed session values, never a type-named serializer.
- A safe context subset in job payloads.
- Vite's HMR proxy only in `local` and `development`, with a full-origin check and time limits.
- `X-Forwarded-Prefix` is checked as Laravel checks it, and a dot segment, a bad escape or an encoded slash is refused on top (Laravel keeps them).
- `can:` with a class name no policy has refuses the application at startup; Laravel falls back to a gate ability of that name and answers 403 when nothing decides.
- `config/session.php` never weakens `secure` or `same_site` set in code.
- At most two `can:` arguments (refused at startup).

The others:

- Startup errors instead of first-request errors.
- No class-name strings.
- No `InvokeDeferredCallbacks`.
- Typed binders keep `""`.
- No default `Cache-Control`.
- The cookie session store is the default.
- JSON job context.
- `pop` on a missing key throws `InvalidOperationException`.

## Follow-ups

- ~~Run the benchmarks in the final round: the default stack's cost per request against a pipeline without it.~~ Done (2026-12-20, kept).
- ~~`ClientMessages.cs` turns JSON integers into doubles~~: fixed (decision 30).
- ~~`HttpFactory.HandlerCount` race in the M24 tests~~: fixed (decision 30).
- Route middleware from `RouteMiddleware.Named(...)` runs before attribute middleware (`[Middleware<T>]`), and only
  types on the priority list are reordered across them: a custom authentication middleware given as an attribute runs
  after a route-level `can:`. Laravel merges the two lists before sorting.
- Terminable middleware, session blocking (`->block()`), `Log::fake`, and the other Monolog handlers.

## 2026-12-20 — Benchmarks (Linux)

Ran on Linux (Intel Core i9-14900HX, .NET 10.0.15, Server GC, host on `0-7,10-15`, `LaraNet.LoadRunner` on `16-31`) comparing M25 (`0bbf7c4`) against pre-M25 (`0ae9795`) on identical `Publishing.App` routes. Full evidence: [`docs/evidence/m25-bench/linux/README.md`](../evidence/m25-bench/linux/README.md).

- **`inmemory` (`c=64`, 6 interleaved pairs):**
  - `GET /health`: **99.6%** throughput (428.9k vs 433.8k RPS), P99 **1.047×**, **+0 B/req** (408 vs 408 B).
  - `GET /api/v1/users/42` (`api/*` CORS): **96.3%** throughput (434.6k vs 446.5k RPS), P99 **1.060×**, **+0 B/req** (736 vs 736 B on Gen2-free pairs).
  - `POST /api/v1/users + 3 MW`: **99.3%** throughput (308.7k vs 306.7k RPS), P99 **1.003×**, **+40 B/req** (1,200 vs 1,160 B).
- **`db` (`c=32`, pool 32, 4 interleaved pairs, temp DB `laranet_bench_m25`):**
  - `DB 1` hit **98.5%** (P99 **1.020×**, +346 B / +2.2%), `DB 2` miss 404 **102.9%** (P99 **0.953×**, +424 B / +2.8%), `DB 3` draft create **105.7%** (P99 **1.018×**, ~+210 B / +0.8%).
- **Verdict:** **Kept** — every scenario meets the throughput (≥ 90%), P99 (≤ 1.10×), and allocation comparison rules with zero errors.
