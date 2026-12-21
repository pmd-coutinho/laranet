# LaraNet ↔ Laravel parity report

**Date:** 2026-12-15. **Code read:** `main` at `328c147` (M0–M11, M13, M14) and the uncommitted M12 diff on branch
`pmd-coutinho/m12-broadcast`, which was then under review. M12 has since been committed with its review fixes; the M12 row (16) and section 16 were updated to describe the committed state. M17 phase 1 (authentication) was then implemented; rows 1, 6 and 8b and sections 1, 6 and 8b describe it, from its tests ([decision](../decisions/2026-12-15-m17-auth.md)). M17 phase 2 (password reset, email verification, starter pages) followed; row 6 and section 6 describe it. **Reference:** Laravel 12 docs, with Laravel 13 where it differs, and the
`laravel/framework` source where the docs were not enough. **Method:** the code and tests were the evidence, with the docs read against them. No builds, tests or
benchmarks were run. Paths are relative to the repository root. Test counts come from counting `[Fact]`/`[Theory]` attributes in the source, not from running the tests.

**Reading time:** sections 1, 2, 4 and 5 take about ten minutes. Section 3 is the evidence for each area, for reference.

**Levels:**
- **Full:** a Laravel developer would not notice a gap.
- **High:** the everyday API is there, and the gaps are edge features.
- **Partial:** the core is there, but common features are missing.
- **Minimal:** a seed or a hook exists, but most of the area is missing.
- **None:** nothing exists at the framework level.

**Effort:** **S** is days, **M** is one milestone, **L** is several milestones.

---

## 1. Summary table

| # | Area | Level | Effort for the rest | Note |
|---|---|---|---|---|
| 1 | Routing | High | S | [M21](routing.md) · Optional segments, constraints, fallback, 405, HEAD and OPTIONS, scoped and keyed model binders. Domain routing remains open |
| 2 | Middleware (M25) | High | S | Laravel's default global stack, aliases with string parameters (`throttle:60,1`, `can:update,post`, `can:move,post,folder`), groups, priority sorting, `TrimStrings`/`ConvertEmptyStringsToNull` (top-level passwords untouched), `TrustProxies` (trusts nothing by default; `X-Forwarded-Prefix` checked as Laravel checks it, through one request root), `TrustHosts` (anchored patterns), `ValidatePostSize` (the server's limit), `cache.headers`, `config/cors.php` and `HandleCors` on error responses too (never `*` with credentials), conformance-checked. `can:` class names must name a registered policy, no terminable middleware, at most two `can:` arguments; benchmarks pending ([parity table](middleware.md)) |
| 3 | Controllers | High | S | [M21](routing.md) · Generated resources, single-action controllers and middleware filters. Scaffolding follows in M22 |
| 4 | Form requests & validation | High | S | M15: all 109 rules of 12.x, checked at build time and matching a Laravel recording ([parity table](validation.md)). Missing: `array_keys` (13.x), `Rule::can`, named error bags on redirects. Rules see the typed form, which is not filtered (read `request.Validated()`); regex runs on .NET's engine (10 differences in the table) |
| 5 | Responses | High | S | [M21](routing.md) · Downloads, streams, SSE, JSON options and API resources. Paginated resources (`links`/`meta`) since [M23](database.md) |
| 6 | Authentication | High | S | M17: guards, providers over EF Core, remember-me, throttling, `password.confirm`, Sanctum-style tokens and SPA auth, signed URLs; password reset, email verification and Breeze-style pages in Blade and Vue (phase 2). Missing: Passport, Socialite, two-factor |
| 7 | Authorization (M24) | High | S | Policies (M4) and gates share one path: `Define`, `Before`/`After`, guests, `Allows`/`Denies`/`Check`/`Any`/`None`/`Authorize`, Laravel's `Response` (`DenyWithStatus`, `DenyAsNotFound`), the `can` middleware, `@can` (or an application's own `IViewAuthorizer`) and form request `Authorize` after `PrepareForValidation`; 41 cases match a Laravel recording. Missing: `Gate::resource`, string callables, `@canany`, `Rule::can`; benchmarks pending ([parity table](authorization.md)) |
| 8a | Sessions, CSRF, cookies (M25) | High | S | M25: `file` and `redis` stores (no path traversal, atomic writes, garbage collection, prefixed keys), typed values as JSON through source-generated contexts, `flash`/`now`/`reflash`/`keep` matching a Laravel recording, `config/session.php` (never weakening `secure`/`same_site` set in code). No session blocking; benchmarks pending ([parity table](session.md)) |
| 8b | Encryption & hashing (M24) | High | S | `Hash` in PHP's formats (M17); M24's `Encrypter` in Laravel's payload format (CBC and GCM, 128 and 256 bits), decrypting both ways with PHP, `APP_PREVIOUS_KEYS` rotation, a safe, bounded `serialize()` subset and EF Core `encrypted` casts whose columns cannot be filtered or sorted by mistake (the query throws). Cookies still use Data Protection, not `APP_KEY`; benchmarks pending ([parity table](encryption.md)) |
| 9 | Blade | High | S–M | Build-checked dialect; left-out list is documented and honest |
| 10 | Vite | High | S | Manifest, `@vite`, the dev proxy and (M25) the HMR WebSocket proxy (`local` and `development` only, a full-origin check, idle and lifetime limits). No `Vite::asset()`, prefetch or CSP nonce |
| 11 | Inertia (v3) | **Full** | S | Differential test against Laravel passes; browser suite runs on Vue only |
| 12 | Precognition | High | S | Runs the whole `Validate()`; Validate-Only filters the result afterwards |
| 13 | Cache | **High→Full** | S | Parity table, Laravel tests ported; `cache:clear` and `cache:forget` since M22. Missing: memcached/dynamodb/apc drivers |
| 14 | Rate limiting | High | S | `RateLimiter`, `Limit`, `throttle` with headers |
| 15 | Localization | High | S | 649 cases conformance-checked against Laravel. Missing: non-English `spell`, locales beyond en/pt |
| 16 | Broadcasting (M12) | High | S–M | Reverb protocol (differential: 0 undocumented differences); official clients work. Notifications broadcast through M18's channel. Since M16, queued broadcasts are durable on the job queue and model broadcasting is automatic |
| 17 | Events & listeners (M16) | High | S | Class listeners with DI discovered by the generator, subscribers, wildcards, string events, halting, queued listeners, after-commit dispatch, EF model events and observers. `Event::fake` is in M19's testing helpers |
| 18 | Queues & jobs (M16) | High | S–M | `sync`, `database` (PostgreSQL `SKIP LOCKED`), `redis`, `null`; Laravel's payload, worker, retries, `failed_jobs`, unique jobs, middleware, chains, batches and `queue:*` commands; real-process crash tests. No SQS/Beanstalkd, `queue:listen` or Horizon (`Queue::fake` and `Bus::fake` are in M19's testing helpers); benchmarks pending |
| 19 | Task scheduling (M22) | High | S | `Schedule` with Laravel's frequency helpers and cron (dragonmantank's rules), filters, environments, maintenance, `WithoutOverlapping`, `OnOneServer` (two real processes on Redis and PostgreSQL), sub-minute tasks, background runs, hooks, pings, `schedule:run`/`work`/`list`/`test`/`interrupt`/`clear-cache`. Commands run in-process; no `emailOutputTo`; benchmarks pending ([parity table](console.md)) |
| 20 | Mail (M18) | High | S–M | Mailables with Blade and Markdown views (Laravel's components and theme, byte-identical for the shared corpus), own SMTP client, `log`/`array`/`failover`/`roundrobin`, attachments and embeds (including from storage disks, M20), queued mail, localized mail, preview. No SES/Postmark/Mailgun/sendmail; `Mail::fake` is in M19's testing helpers; benchmarks pending |
| 21 | Notifications (M18) | High | S | `Notifiable`, `Via`, the mail, database (`notifications` table, read/unread) and broadcast channels, queued, on-demand and localized notifications, custom channels. No Slack/SMS channels; `Notification::fake` is in M19's testing helpers; benchmarks pending |
| 22 | Database (Eloquent, builder, migrations, seeders, factories, pagination) | High for DX (via EF Core, M23) | M for DX; L+ and unwise for an Eloquent clone | EF Core stays the ORM (M3). M23: Laravel's three paginators (JSON, URLs and the eight `links()` views byte-identical, conformance-checked), `FindOrFail` → 404, soft deletes and global scopes as named query filters (with `WithTrashed` route binding), timestamps, `DB::transaction` with deadlock retry and savepoints, `Prunable`/`MassPrunable` and `model:prune`, Laravel's `migrate*`/`db:wipe`/`db:seed` over EF migrations with batches. No active-record API; benchmarks pending ([parity table](database.md)) |
| 23 | File storage (M20) | High | S | `LaraNet.Storage`: `local`, `public`, `s3` (AWS SDK v4, AOT-clean, tested on MinIO), `scoped`, `read-only`, streaming `ReadStream`/`WriteStream`/S3 multipart, single-range RFC 9110 responses with sandboxed signed serving, signed local & presigned S3 URLs, `storage:link`, `IFormFile`/`ValidationFile` form-request binding, M18 storage attachments, M19 `Storage.Fake`/`PersistentFake`, Laravel 12 conformance (`conformance/m20-laravel`). Missing: FTP/SFTP drivers; benchmarks pending ([parity table](storage.md)) |
| 24 | Logging (M25) | High | S | `config/logging.php` channels (`single`, `daily`, `stack`, `stderr`, `syslog`, `errorlog`, `null`, `custom`) with Monolog's line format, `Log::withContext`/`shareContext`, Laravel's `Context` in log records, queued jobs and broadcasts (a safe JSON subset), `ILogger` to the default channel. `slack`/`papertrail` documented only, no `Log::fake`; benchmarks pending ([parity table](logging.md)) |
| 25 | Error handling (M24) | High | S | Laravel's handler: `WithExceptions` (`Report`, `Render`, `DontReport`, `Throttle`, `Context`, `Map`, `Level`), `Abort`/`Report`/`Rescue`, Laravel's JSON (`{"message": "Server Error"}`), `errors/{status}` views (per process) and a debug page in development only that masks secret environment, configuration, connection-string and user-secrets values; Blade's `e()` writes `&#039;`. Throttling is per process; benchmarks pending ([parity table](errors.md)) |
| 26 | Config & env (M22) | High | S | phpdotenv's `.env` rules (corpus-checked) with `.env.{APP_ENV}`, `env()`, `config/*.json` with dot notation and typed getters, `config:cache`/`clear`/`show`, `App.Environment(...)`, maintenance mode. The cache is JSON, not PHP; benchmarks pending ([parity table](console.md)) |
| 27 | Container, providers, facades | Partial | S | MS DI, Register/Boot providers, registration by convention. No facades, by design |
| 28 | Artisan & CLI (M22) | High | S–M | One entry point (also under Native AOT), signatures parsed at build time, Symfony's output styles and questions, `list`/`help`/`about`/`env`/`key:generate`/`down`/`up`/`route:list`/`config:*`, `migrate*`/`db:seed`/`queue:*`/`cache:*`/`storage:link` as commands, `make:*` from stubs and `stub:publish`. No `tinker`, no Laravel Prompts components; benchmarks pending ([parity table](console.md)) |
| 29 | HTTP client (M24) | High | S | Laravel's fluent `PendingRequest` on a shared `HttpClient`: headers, tokens, forms, attachments, timeouts, retry with `when`, throw helpers, pools, named clients, events; `Http.Fake` with patterns, sequences, stray-request prevention and Laravel's assertion messages, conformance-checked; secure defaults (TLS on, timeouts, credential-stripping redirects, header names and values validated as PSR-7 does, a 64 MiB response limit after decompression, URL parameters that cannot add dot segments, an opt-in private-network guard). No Guzzle options or `async()`; benchmarks pending ([parity table](http-client.md)) |
| 30 | Testing helpers | Minimal | M | In-memory `Kernel.HandleAsync` only. No fluent assertions, `actingAs` or fakes |
| 31 | Collections, helpers, Str (M26) | High | S | `Str`, `Stringable`, `Pluralizer`, `Arr`, `Collection`, `LazyCollection`, `Pipeline`, `Process` (+ `ProcessFake`), `Concurrency`, `Lottery`, `Sleep` (+ `SleepFake`), `Benchmark`, and completed `Number` (`Clamp`, `Pairs`, `Trim`, app-wide + `AsyncLocal` locale/currency). Conformance-checked against Laravel 12.77.0 across all recorded keys and 9 locales with documented security/Unicode/C# differences; benchmarks pending ([helpers](helpers.md), [collections](collections.md)) |
| 32 | Octane-style hosting | **Full, and stronger** | — | Long-lived process by design, isolation tests, Native AOT |
| 33 | Starter kit (M27) | High | S | `dotnet new laranet-vue` mirroring `laravel/vue-starter-kit@b634812983` (12 Inertia v3 + Vue 3 pages, SQLite/PostgreSQL, TOTP 2FA with RFC 6238 + pure-C# QR SVG + encrypted secrets/recovery codes, zero CDN, bundled M19 tests). Lightweight Tailwind v4 UI instead of full shadcn-vue primitive dirs ([parity table](starter-kit.md)) |
| 34 | Telescope (M28 Phase A) | High | S | `LaraNet.Telescope` mirroring `laravel/telescope` `v5.20.0`: all 18 watchers, PostgreSQL + SQLite storage (ADO.NET + EF Core), bounded off-request-path buffer, pre-storage scrubbing (including secret query bindings), `viewTelescope` gate (local-only default, production 403), 8 Artisan commands, embedded Inertia v3 + Vue 3 dashboard (19 screens, zero CDN, sandboxed mail preview iframe), Playwright XSS suite, and Native AOT proof; benchmarks pending ([parity table](telescope.md)) |
| 35 | Pulse (M28 Phase B) | High | S | `LaraNet.Pulse` (+ optional `LaraNet.Pulse.Redis`) mirroring `laravel/pulse` `v1.12.0`: all 10 recorders, PostgreSQL + SQLite 3-table bucketed storage (4 periods, weighted avg), optional Redis Stream ingest, bounded off-request-path buffer with drop counter, pre-storage URL/SQL scrubbing, `viewPulse` gate (local-only default, production 403), 6 Artisan commands, embedded Inertia v3 + Vue 3 dashboard (9 built-in cards + custom cards, zero CDN), Playwright XSS suite, and Native AOT proof; benchmarks pending ([parity table](pulse.md)) |

By level, over the 35 rows: Full 2, High 30 (Cache counted here), Partial 2, Minimal 1, None 0. Every High or Full row is a milestone's
work (M9–M26); M24 moved authorization, encryption, error handling and the HTTP client up, M25 logging, and M26 helpers/collections. The Minimal row is an area no milestone has finished updating in this table.

---

## 2. Verdict: how far from "a Laravel developer feels at home"?

**The web front-end layer is close; the application back-end layer is far.**

**What is already at home.** A Laravel developer will feel at home at the edges of a request:
- routing with groups and names;
- middleware;
- sessions and CSRF;
- Blade, Vite and Inertia with Precognition;
- cache and rate limiting;
- localization;
- broadcasting with Echo (M12).

Several of these meet or beat Laravel. Inertia passes a recorded differential against the real adapter. Cache and localization port
Laravel's own tests and diff against Laravel's own output. Errors that Laravel finds at runtime fail the build: route
parameters, view members, component and route names, translation keys and placeholders. Native AOT works.

**What is missing.** The same developer will miss almost everything between "the request is valid" and "the
response is sent":
- there is no validation rule language, so every rule is hand-written C#;
- there is no authentication kit, and no password hashing;
- there are no queues, jobs, scheduler, mail, notifications or file storage;
- there are no factories or seeders, and no paginator that renders links;
- there are no fluent HTTP test assertions or fakes;
- there was no Artisan, so no scaffolding or `migrate` (M22 added both).

These are what make Laravel productive in its first hour (`make:model -mfs`, `$request->validate([...])`, Breeze, `dispatch()`,
`Mail::to()`, `Storage::put()`, `$this->actingAs()->post()->assertRedirect()`).

**How far.** **11 of the 33 rows** are at High or Full, and they are the ones M9–M14 targeted. The rest need roughly
**6–8 more milestones of the M13/M14 kind**:
- validation;
- the auth kit;
- queues and jobs, then mail and notifications on top;
- testing;
- the CLI, scaffolding and scheduling;
- storage, and the database developer experience.

Two of these are large: the validation rule engine and the queue. Neither is blocked by .NET. Both fit LaraNet's
source-generator approach well, and could give build-time checking that Laravel cannot.

---

## 3. Area by area

### 1. Routing — High (S)
**Exists:**
- A radix router (`src/LaraNet.Core/Routing/RadixRouter.cs`) for GET, POST, PUT, PATCH and DELETE, with `{id:int|long|guid}` constraints.
- Attribute routes `[Get]`/`[Post]`… (`RouteAttribute.cs`), with dispatchers generated by `LaraNet.Generators/RouteDispatcherGenerator.cs`.
- Groups with prefix and middleware (`IRouter.cs`, `RouteGroupBuilder`, `ScopedRouter`).
- The `web`/`api` split (`Web/WebRoutes.cs`).
- Named routes with `.Name()`, and `route()` (`Web/UrlGenerator.cs`), which is also checked at build time in Blade (LN110).
- Route model binding through `IRouteModelBinder<TModel,TKey>`, with auto-404 and a nullable opt-out.
- `route:list` with Laravel's layout and filters (M22, `Cli/RouteListCommand.cs`); `route:list -vv`, and its deprecated alias `--routes`, prints the detailed binding listing (`RouteListing.cs`).
- Build-time errors for mismatched parameters (LN004/LN005).
- Tests: `RadixRouterTests`, `RouteDiagnosticsM6Tests` (`RenamedTemplateParameterIsABuildError`…), `RouteListingM62Tests`, `BrowserM9Tests.MethodSpoofing_OnlyReachesWebRoutes`.

- M17 signed URLs and M21 HEAD, OPTIONS, 405 with Allow, optional parameters, patterns, group names, redirects, views, fallback and enum binding.
- M21 keyed and scoped model binders and policy middleware. See [routing parity](routing.md) for the recorded cases and differences.

Domain routing remains open. Applications provide EF queries for key columns, relationships and soft-deleted objects.

### 2. Middleware — High (S), M25 implemented, benchmarks pending
**Exists:**
- `IMiddleware` with `next`.
- Global middleware (`WithMiddleware`), group middleware, and `[Middleware<T>]` on a controller or action.
- Factory middleware with arguments (`Throttle.Using("api")`), scoped or singleton.
- An "after the response" hook in the rate limiter.
- Tests: `MiddlewareAndKernelTests` (`KernelExecutesGlobalAndRouteMiddlewareInOrderWithPerRequestScope`).

- M25 ([parity table](middleware.md), [decision record](../decisions/2026-12-18-m25-request-layer.md)): Laravel's default global stack (`ValidatePathEncoding`, `TrustProxies`, `TrustHosts`, `HandleCors`, maintenance, `ValidatePostSize`, `TrimStrings`, `ConvertEmptyStringsToNull`), built once at startup; `MiddlewareCatalog` with Laravel's aliases (`auth`, `can`, `throttle`, `cache.headers`, `signed`, `verified`, `precognitive` ...) and string parameters parsed once when the route is mapped; groups (`web`, `api`, your own) and Laravel's priority sorting; `m.Remove/Replace/UseOnly`; `config/cors.php`. Conformance recorded from Laravel 12 (`conformance/m25-laravel`).
- Tests: `MiddlewareM25Tests`, `RequestLayerConformanceM25Tests`, `NamesSessionContextConformanceM25Tests`, `RequestLayerAllocationM25Tests`, `CanMiddlewareM25Tests`, `CanGeneratedDispatcherM25Tests`, `ApiGroupM25Tests`, `PrecognitiveAliasM25Tests`, `DefaultInputNormalizationM25Tests`.

**Gaps:**
- ~~No string aliases with parameters~~: M25 adds them. ~~No middleware priority~~: M25 adds it. `WithoutMiddleware<T>()` exists on routes and groups.
- No terminable middleware in general.
- ~~Most built-ins are missing~~: M25 adds `TrimStrings`, `ConvertEmptyStringsToNull`, CORS, `ValidatePostSize`, `TrustProxies`, `TrustHosts`, `SetCacheHeaders`. Differences (anchored host patterns, the rightmost forwarded value, no reflected origin with credentials) are in the parity table.

**Different:** middleware is typed instead of string-keyed, deliberately: the generator can check it.

### 3. Controllers — High (S)
**Exists:**
- Plain classes with attribute routes.
- Action parameters injected from route values, models, `[FromBody]`, `[FromQuery]`, `[CurrentUser]` and DI services.
- Registration by convention (`RegisterControllers`).
- The `laranet-api` template (`src/LaraNet.Templates`).
- Tests: `DeveloperExperienceM61Tests`, `QueryBindingM62Tests`.

- M21 generated resource tables, singleton controllers, Invoke and controller middleware with Only and Except. LN320 and LN321 report missing actions and clashing routes.

**Gaps:**
- M22 added `make:controller` (plain, resource, API, invokable, singleton).
- No generic `$request->input()`/`all()`/`only()` that merges query and body: `Request` exposes `Query`, `Header`, `Cookie`, `RouteParam` and `JsonAsync` (`Http/Request.cs`).

**Stronger:** typed binding with a guaranteed non-null member (M6.2).

### 4. Form requests & validation — High (S)
**Exists (M15, [parity table](validation.md)):**
- A port of Laravel 12.77's `Validator`: all **109** rules documented for 12.x, Laravel's string syntax and a typed `Rule` builder, `bail`, `sometimes`, `nullable`, `exclude_*`, wildcards, `validated()`/`safe()`, custom messages and attributes, rule objects and closures. Messages come from M14's `validation.json`.
- `IFormRequest.Rules()`, `Messages()`, `Attributes()`, `PrepareForValidation`, `WithValidator` and `StopOnFirstFailure`, for JSON, query strings and HTML forms. A hand-written `Validate()` stays as an escape hatch. Precognition never runs the action on any route type, and filters rules with `Precognition-Validate-Only`.
- `unique`/`exists` on EF Core/PostgreSQL (`EfPresenceVerifier`). Build-time diagnostics LN200–LN210.
- A committed Laravel recording of 11,628 cases matches, except 4 documented differences.
- Linear on large input (wildcards over 20,000 items, `decimal`, `distinct`); `regex` runs on .NET's `NonBacktracking` engine or stops at 25 ms per match and 250 ms per validation run, and fails as Laravel's `preg_match` false does. The M15 review's findings are fixed (decision record).

**Gaps:**
- `array_keys` (13.x only), `Rule::can` (waits for M17's gates), and named error bags on a web redirect.
- The typed form: rules see the bound form, where missing and `null` are the same; `confirmed` needs a `[JsonPropertyName("x_confirmation")]` member (LN210); excluded and unvalidated members still reach the action, so data that must be validated is read from `request.Validated()`.
- The other differences in the parity table: the regex engine (characters outside the BMP; `not_regex` gets the true answer where PCRE's backtrack limit fails it), dates before year 1, DNS checks without MX, `email:spoof`, file type detection, `unique`/`exists` on unconvertible values, `encoding`, flat typed size messages, and no input-trimming middleware.

### 5. Responses — High (S)
**Exists:**
- `Response.Text/Html/Json/Empty/Error/ValidationFailed/NotFound/…/Custom/Utf8` (`Http/Response.cs`).
- Cookies.
- `Redirect.To/Away/Route/Back/Intended/With/WithErrors` (`Web/Redirect.cs`).
- Views (`Render(request, model)`) and Inertia responses.
- Frozen, reusable responses with zero allocation.

- [M21 resources and responses](../guide/resources.md) include conditional JSON, collection wrapping and metadata, downloads, streams, server-sent events and JSON encoding options.

**Gaps:**
- ~~Pagination links and metadata~~: M23 adds them (`ResourceCollection` over a paginator, [parity table](database.md#api-resources-and-inertia)).
- No response macros and no JSONP.

**Different:** JSON goes through source-generated `JsonTypeInfo` (AOT). Reflection is a fallback only.

### 6. Authentication — High (S)
**Exists (M17 phases 1 and 2, [parity table](auth.md)):**
- `request.Auth()` with Laravel's guard API (`AttemptAsync`, `LoginAsync`, `LoginUsingIdAsync`, `LogoutAsync`, `OnceAsync`, `UserAsync`, `Guard(name)`, `LogoutOtherDevicesAsync`), configured by `services.AddAuth` (`Auth/AuthManager.cs`, `Auth/AuthOptions.cs`).
- The session guard with Laravel's session keys, timebox and rehash on login, a token guard, `Auth::viaRequest` and custom drivers (`Auth/SessionGuard.cs`, `Auth/TokenGuard.cs`).
- User providers: in memory, any `UserProvider<TUser>`, and EF Core (`LaraNet.Data/Auth`), with `[Authenticatable]` generating the contract and queries (LN240–LN246).
- Remember-me with Laravel's cookie format and password MAC, rotated on logout; `auth`, `guest`, `password.confirm`, `auth.session`, `auth.basic` and `signed` middleware (`Auth/AuthMiddleware.cs`); login throttling over M13's `RateLimiter`; the authentication events.
- Sanctum-style personal access tokens (abilities, expiry, `last_used_at`, a PostgreSQL table), `auth:sanctum`, and SPA cookie authentication for stateful domains (`Auth/Sanctum.cs`).
- The publishing app signs in through the session guard.
- Tests: 101 in `tests/LaraNet.Tests/Auth/`, including live-HTTP security tests (fixation, stolen remember cookie, token-ability bypass, signed-URL tampering, throttling) and two-way conformance with Laravel 12.77 (`conformance/m17-laravel`).
- Phase 2: password reset (`request.Passwords()`, Laravel's broker with its statuses, timebox and throttle; database and cache token repositories that accept Laravel's rows; the `ResetPassword` notification) and email verification (`IMustVerifyEmail`, `VerifyEmail` with a temporary signed URL, `verified`, `EmailVerificationRequest`, the `Registered` listener), in `Auth/Passwords.cs`, `Auth/EmailVerification.cs` and LaraNet.Mail's `Notifications/AuthNotifications.cs`. Both mails are byte-identical to Laravel's in English and Portuguese (`PasswordsConformanceM17Tests`).
- The publishing app has Breeze's pages in Blade and in Vue (register, forgot and reset password, verify email, confirm password, dashboard, profile with password update and account deletion), tested in Chromium through Mailpit (`tests/browser/m17`).

**Gaps:**
- The `DatabaseTokenRepository` writes PostgreSQL SQL only. `current_password` needs the guard resolved earlier in the request (the route's `auth` middleware does it).
- No **Passport** (OAuth2 server), no Socialite, no two-factor authentication (Fortify).
- The token guard does not read the form body; credentials are strings only (no `whereIn` or closures); no `DatabaseUserProvider`.
- Benchmarks are pending.

**.NET note:** a Passport clone is unwise: adopt OpenIddict or an external IdP.

### 7. Authorization — High (S), M24 implemented, benchmarks pending
**Exists:**
- `IResourcePolicy<TUser,TResource>` (`Auth/IResourcePolicy.cs`) and declarative `[Can<User>("update", nameof(post))]`, which the generator checks.
- Cached denial responses (403/404 chosen per policy), and policies registered by convention.
- `@can`/`@cannot` in Blade.
- M24 ([parity table](authorization.md)): `Gate<TUser>` (`Auth/Gate.cs`) with `Define`, `DefineAllowingGuests`, `Before`, `After`, `DefaultDenialResponse`; `request.Gate()` with `Allows`, `Denies`, `Check`, `Any`, `None`, `Inspect`, `Authorize`, `ForUser`, `AllowIf`/`DenyIf` and model-less policy abilities (`AllowsFor<TResource>`); Laravel's `Response` on `PolicyResult`; the `can` middleware (`.Can(ability)`), `[Can]`, `@can` and form request `Authorize` share `RouteAuthorization.Authorize`. Conformance: 41 gate and policy cases recorded from Laravel 12 (`conformance/m24-laravel`).
- Tests: `AccessPolicyM4Tests`, `DeveloperExperienceM61Tests`, `GateConformanceM24Tests`, `GateM24Tests`, `GateHttpM24Tests`.

**Gaps:**
- No `Gate::resource`, `'Class@method'` callables or policy discovery by name (reflection).
- No `@canany`, no `Rule::can`.
- A route middleware denial keeps M4's `{"error": ...}` body; a thrown `AuthorizationException` renders Laravel's `{"message": ...}`.

### 8a. Sessions, CSRF, cookies — High (S), M25 implemented, benchmarks pending
**Exists:**
- `Session` with `Get/Put/Has/Remove/Pull/Flash/Now/Reflash/Regenerate/Invalidate`, old input and errors (`Web/Session.cs`).
- Session stores: cookie (encrypted), in-memory, PostgreSQL (`LaraNet.Data/Sessions`) and cache-backed (`Cache/CacheSessionStore.cs`, M13).
- Idle and **absolute** timeouts.
- CSRF through `_token`, `X-CSRF-TOKEN` or the `XSRF-TOKEN` cookie, answering 419 (`VerifyCsrfToken`), with `CsrfExcept`.
- Signed and encrypted cookies (`Web/Cookies.cs`), and `_method` spoofing.
- Adversarial tests in `BrowserM9Tests`: CSRF bypass, cookie tampering, open redirects, fixation, logout race, session isolation.

- M25 ([parity table](session.md)): `FileSessionStore` and `RedisSessionStore` (LaraNet.Cache.Redis), garbage collection with Laravel's lottery, typed values (`Put<T>`/`Get<T>` with a `JsonTypeInfo<T>`, numbers, booleans), `push`/`increment`/`remember`/`keep`/`only`/`except`, `config/session.php`. Tests: `SessionM25Tests`, `NamesSessionContextConformanceM25Tests`.

**Gaps:**
- ~~Session values are strings~~: M25 stores other values as JSON through source-generated contexts (never a type-named serializer).
- ~~No `file` or `redis` store~~: M25 adds both.
- No session blocking (`->block()`).
- The PostgreSQL store writes on every request (known M9 gap).

**Stronger:** absolute timeout, a revocable server store, and adversarial tests.

### 8b. Encryption & hashing — High (S), M24 implemented, benchmarks pending
**Exists:**
- `CookieProtector.Encrypt/TryDecrypt/Sign/TryUnsign` over ASP.NET Core Data Protection.
- M12's `SecretBox` for encrypted channels.
- M17's `Hash` (`Hashing/`): bcrypt, Argon2i and Argon2id in PHP's formats, `needsRehash`, `info`, Laravel's defaults. Hashes verify in both directions against PHP 8.4 (`HashingM17Tests`, `LaravelConformanceM17Tests`), and 3,403 differential vectors from libargon2, PHP's `crypt()` and OpenBSD bcrypt pass (`CryptoCorpusM17Tests`).
- `AppKey` (`APP_KEY`, `APP_PREVIOUS_KEYS`), used by signed URLs and the remember-cookie MAC.
- M24 ([parity table](encryption.md)): `Encrypter` (`Encryption/Encrypter.cs`) with `EncryptString`, `DecryptString`, `Encrypt`, `Decrypt` in Laravel's payload format for AES-128/256-CBC and GCM, MAC checked first in constant time, rotation through `APP_PREVIOUS_KEYS`; `PhpSerializer`, a scalar-and-array subset of `serialize()` that never builds objects; `IsEncrypted`/`IsEncryptedJson` EF Core converters (`LaraNet.Data/Encryption`). Payloads decrypt both ways with PHP 8.4 (`CryptConformanceM24Tests`).

**Gaps:**
- Cookies are still encrypted with Data Protection keys, not `APP_KEY`, so they do not interoperate with a Laravel app's (a decision recorded in the M24 table).
- PHP objects in serialized payloads are refused by design.

### 9. Blade — High (S–M)
**Exists:**
- A source-generated dialect (`LaraNet.Generators/Views/*`, 9 files, about 5.8k lines).
- Echo and raw output, control flow with `loop`, layouts, sections, stacks, components with slots and `@props`, `@class` and friends.
- Form directives, `@auth`/`@can`, `@vite`, `@lang`/`@choice`.
- Context-aware escaping (`HtmlContextTracker.cs`) and `#line` mapping.
- The spec is `docs/guide/blade-dialect.md`.
- Tests: 16 `Blade*M10Tests` files (escaping, fuzz, diagnostics, attribute and output-context matrices, hot reload) and `BrowserContractM10Tests`.
- Benchmarks: 101–133% of Razor Pages throughput, with 14–45% fewer allocations.

**Gaps (all listed in the spec):**
- `$attributes` forwarding (`<x-button {{ $attributes }}>`), class components, `<x-dynamic-component>`, slots inside conditionals.
- `@switch`, `@once`/`@pushOnce`, `@includeIf`/`When`/`First`, `@each`, `@env`/`@production`.
- `@php`, `@inject`, view composers and `View::share`.
- Rendering a view by name at runtime.

**Different or stronger:**
- Expressions are C#, not PHP.
- Unknown members, components, routes and translation keys fail the build.
- `@lang` is HTML-encoded, where Laravel's is raw and an XSS risk.

**Effort:** the `$attributes` bag and `@once` matter most (S–M). Runtime view-by-name and composers go against the design: leave them out.

### 10. Vite — High (S)
**Exists:**
- Manifest reading, `@vite` with CSS and preloads, and a dev-server proxy (`Web/Vite.cs`).
- Static files with ETag and precompressed variants (`Web/StaticFiles.cs`).
- Tests: `InertiaViteM11Tests`, `BrowserM9Tests.StaticFiles_…`, `ViteDevProxy_…`.

- M25: the HMR WebSocket proxy (`ViteHmrProxy`), mapped only outside production, forwarding only to the configured dev server and only from the application's own `Origin`. Tests: `ViteHmrProxyM25Tests`.

**Gaps:**
- ~~The HMR websocket is not proxied~~: M25 proxies it.
- No `Vite::asset()`, `Vite::prefetch`, CSP nonce or `@viteReactRefresh`.
- Static files have no Range requests.

### 11. Inertia v3 — Full (S)
**Exists:**
- `Core/Inertia/*` (13 files): the full page object, partial reloads with dot paths, and every prop type (optional, defer with groups and rescue, merge, deep-merge, prepend, once, scroll).
- History encryption, 409 version and location handling, and 302→303.
- SSR with fallback and the `/health` check, and error bags.
- Generated TypeScript prop types (`Generators/Inertia/InertiaPageGenerator.cs`).
- M14 translations shared in the style of `laravel-vue-i18n`.
- Evidence: the decision record reports a differential against a pinned Laravel app (`conformance/laravel-inertia`) with no undocumented difference in 106 steps (`conformance/documented-differences.json`, `InertiaDifferentialM11Tests`); this report did not re-run it. Also `InertiaProtocolM11Tests`, the Playwright browser suite (9/9 with and without SSR) and an AOT proof (`tests/aot/LaraNet.Inertia.AotProof`).

**Gaps:**
- No `inertia:start-ssr` command.
- An unmatched browser GET gets HTML, not the Inertia error page.
- JSON API benchmarks are pending.
- Live props are in M12.

**Stronger:** prop types are generated for TypeScript.

### 12. Precognition — High (S)
**Exists:**
- `Web/Precognition.cs`: 204 with `Precognition-Success`, and Laravel's 422 summary text.
- `Precognition-Validate-Only` filters the errors, and the action never runs.

**Gap:** with no rule engine, the whole `Validate()` always runs, so expensive checks run even for one field. Laravel filters the *rules* before it runs them.

### 13. Cache — High, close to Full (S)
**Exists:**
- `Core/Cache/*` (20 files) and `LaraNet.Cache.Redis`.
- The full Repository API, including `flexible` and `memo`.
- Stores: array, file, database (with migration), redis, null and failover.
- Tags where Laravel 12 supports them, locks (`block`, `restoreLock`, owner tokens) and cache events.
- `docs/parity/cache.md` maps every public method.
- Laravel's tests are ported: `RepositoryParityTests`, `StoreParityTests`, `ArrayStoreParityTests` and `RateLimiterParityTests`, plus `ReviewFindingsM13Tests` (98 tests in total, plus `CacheStoreContractTests`, which runs against every store).
- Spot check: the methods in the parity table are present in `CacheRepository.cs`, `Locks.cs` and `RateLimiter.cs`.

**Gaps:**
- No memcached, dynamodb, apc or octane drivers.
- `cache:clear` and `cache:forget` arrived in M22; `cache:table` and `cache:prune-stale-tags` are still missing.
- Benchmarks against `HybridCache` are pending.

**Stronger:**
- Single-flight `remember`.
- `TimeProvider` makes expiry testable.
- Typed, AOT-clean serialization.

### 14. Rate limiting — High (S)
**Exists:** `RateLimiter` (named limiters, `Limit.PerMinute(...).By(...)`, `attempt`, `tooManyAttempts`), a `ConcurrencyLimiter` (`funnel`), and the `throttle` middleware with 429, `Retry-After` and `X-RateLimit-*` headers (`Cache/ThrottleRequests.cs`).

**Gaps:** no `ThrottleRequestsWithRedis`, and no string syntax `throttle:60,1`.

**Stronger:** atomic on every store.

### 15. Localization — High (S)
**Exists:**
- `Core/Localization/*` (12 files): `__`/`trans`/`trans_choice`, placeholder case variants, Laravel's `MessageSelector` and plural rules for every locale.
- Fallback, namespaces, the missing-key hook, and the `SetLocale` middleware (session, user, `Accept-Language`).
- `Number` (`format`, `currency`, `percentage`, `fileSize`, `forHumans`), and `translatedFormat`/`diffForHumans`.
- Build-time key and placeholder checks in Blade (LN111/LN112).
- The parity table is `docs/parity/localization.md`.
- Conformance: 649 cases recorded from real Laravel (`conformance/m14-laravel`).
- Tests: 6 `Localization*M14Tests` files, including `PluralIndexMatchesLaravelForEveryLocale`.

**Gaps:**
- `Number::spell` only in English (.NET has no spell-out).
- Date lines only in en and pt.
- No `LocaleUpdated` event.
- Attribute names are not humanized.

**Different:** the locale belongs to the request, not to static state, which is correct for a long-lived process.

### 16. Broadcasting — High (S–M), M12 committed, benchmarks pending
**Exists:**
- `Core/Broadcasting/*`: the manager, `ShouldBroadcast[Now]`, anonymous events, `toOthers`, and the Pusher, log, null and in-process server broadcasters.
- A Pusher-protocol websocket server on raw Kestrel (`Broadcasting/Server/*`) with bounded send queues, atomic connection quotas, and a 4200 answer (not a dropped socket) when the shared store fails.
- `/broadcasting/auth` with Laravel's answers, PHP truthiness for member info, and channel rules generated by `Generators/Broadcasting/BroadcastChannelGenerator.cs`.
- Redis and PostgreSQL scaling packages. Presence is shared, a dead node's members are reaped atomically, and a node that was only paused restores its members and counts. Inertia live props (`Inertia/InertiaLive.cs`) match inertia-laravel 3.8.0.
- Tests: 89 in `tests/LaraNet.Tests/Broadcasting/`, including `OfficialClientM12Tests.Echo_and_pusher_js_work_unchanged_against_laranet`, `MultiNodeM12Tests` (2–3 server processes on Redis and on PostgreSQL), and one or more tests per review finding (`ReviewFixesM12Tests`, `ReviewFixesV1M12Tests`), each failing without its fix.
- Conformance: a differential run against Reverb 1.15.0 (`conformance/broadcast`) gives 8 documented differences and 0 undocumented, and a mutation self-test catches 7 planted bugs. The Playwright suite (`tests/browser/m12`) passes with and without SSR.

**Gaps:**
- ~~In-memory queued broadcasts~~: since M16, `services.AddQueue(...)` sends queued broadcasts through the job queue (`BroadcastEventJob`), durable on `database` and `redis`. Without a queue the in-memory fallback, and its startup warning, stay.
- ~~Notifications are manual calls~~: since M18, a notification's `broadcast` channel sends `BroadcastNotificationCreated` (see section 21). Model broadcasting is automatic since M16 for `created`, `updated` and `deleted` (EF interceptors); `trashed` and `restored` stay manual.
- No `pusher:signin`, and no `guards` channel option.
- In the publishing app, the new `/inertia/live` page and the draft editor are live; the existing post list and the public post page are not. The AOT proof does not cover `/broadcasting/auth`, the channel rules or live props.
- Soak tests and benchmarks are pending.

**Stronger:** bounded memory per slow client, correct presence when a node dies or pauses, close codes pusher-js acts on, and a PostgreSQL scaling option.

### 17. Events & listeners — High (S), M16 implemented, benchmarks pending
**Exists** (`Core/Events/*`, `Generators/Queue/QueueGenerator.cs`, `Data/Events/ModelEvents.cs`):
- One `EventDispatcher` (M13's, extended): typed and string events, closures and class listeners resolved from DI with `Handle`/`HandleAsync`, `Listen<TEvent, TListener>`, subscribers, wildcard listeners after exact ones, halting (`Until`), `Push`/`Flush`, `Forget`, `HasListeners`.
- Listener discovery: the generator finds `IListener` classes and their `Handle` event type; `AddDiscoveredListeners()` registers them with no reflection.
- Queued listeners (`IShouldQueue` listener → `CallQueuedListener` job) with Laravel's options (`IQueuedListenerOptions`: connection, queue, delay, tries, backoff, `shouldQueue`, middleware, after commit), `IShouldDispatchAfterCommit` and `IShouldHandleEventsAfterCommit`.
- EF Core model events through a `SaveChangesInterceptor`: `saving`, `creating`, `updating`, `deleting` (return `false` to cancel) and `created`, `updated`, `saved`, `deleted`, as class events, observers (`ModelObserver<T>`) and `eloquent.{event}: {Model}` string events.
- Tests: `EventsM16Tests`, `ModelEventsM16Tests`, generator diagnostics in `QueueGeneratorM16Tests`.

**Gaps:** no `retrieved`, `trashed`, `restored`, `replicating` events (EF has no load hook we use, and no soft deletes); `Event::fake` is in M19's testing helpers; model events fire per `SaveChanges`, not per `save()` call, and not for `ExecuteUpdate`/`ExecuteDelete` (Laravel's mass updates skip them too). See [docs/parity/queue.md](queue.md).

### 18. Queues & jobs — High (S–M), M16 implemented, benchmarks pending
**Exists** (`Core/Queue/*`, `LaraNet.Queue.Redis`, `Data/Queue/*`):
- `Job` classes with source-generated payloads (Laravel's payload JSON, command as a JSON object), models stored by key and fetched again, `Dispatch`, `DispatchSync`, `DispatchAfterResponse`, delay, connection and queue, `afterCommit` (also enlisting in the caller's transaction on the same database).
- `tries`, `backoff`, `maxExceptions`, `timeout`, `retryUntil`, `failOnTimeout`; unique jobs on M13 locks; `WithoutOverlapping`, `RateLimited`, `ThrottlesExceptions`, `Skip`, `SkipIfBatchCancelled`, `FailOnException`.
- Connections `sync`, `database` (PostgreSQL `FOR UPDATE SKIP LOCKED`), `redis` (Laravel's Lua scripts) and `null`; `failed_jobs` with `queue:failed`, `queue:retry`, `queue:forget`, `queue:flush`, `queue:prune-failed`.
- A worker matching Laravel's `Worker` (priorities, limits, signals, `queue:restart`, pause/resume) as `queue:work` or an in-process hosted service; chains and batches (`job_batches`).
- M5's notification outbox is now a queued job; its durability tests pass on it.
- Tests: about 120 in `tests/LaraNet.Tests/Queue/`, including real worker processes killed with SIGKILL, contention, stuck-job timeouts, poison jobs and at-least-once delivery; a Native AOT proof.

**Gaps:** no SQS, Beanstalkd or `queue:listen`; no Horizon or `queue:monitor`; `Queue::fake` and `Bus::fake` are in M19's testing helpers; closures are not queueable (use a `QueueCallback` class); benchmarks pending. See [docs/parity/queue.md](queue.md).

### 19. Task scheduling — High (S), M22 implemented, benchmarks pending
**Exists** (`Scheduling/`):
- `Schedule.Command`, `Command<T>`, `Call`, `Job` and `Exec`, Laravel's frequency helpers and cron expressions with dragonmantank's rules (checked against a corpus recorded from PHP), time zones, `When`/`Skip`, `Environments`, `EvenInMaintenanceMode`, `Between`/`UnlessBetween`.
- `WithoutOverlapping` and `OnOneServer` on M13's cache locks; `OnOneServer` is tested with two real processes on Redis and on PostgreSQL.
- Sub-minute tasks with `schedule:interrupt`, `RunInBackground`, `Before`/`After`/`OnSuccess`/`OnFailure`, output files, pings, task events.
- `schedule:run`, `schedule:work`, `schedule:list`, `schedule:test`, `schedule:interrupt` and `schedule:clear-cache`.
- Tests: `SchedulerConformanceM22Tests`, `CronConformanceM22Tests`, `SchedulerRunM22Tests`, `SchedulerApiM22Tests`, `OnOneServerM22Tests`.

**Gaps:**
- Scheduled commands run in the scheduler's process, not as a new `php artisan` process; `RunInBackground` uses tracked tasks.
- No `emailOutputTo`/`emailOutputOnFailure`.
- Per-tick benchmarks are pending.

### 20. Mail — High (S–M), M18 implemented, benchmarks pending
**Exists** (`LaraNet.Mail`):
- Mailables (`Envelope`, `Content`, `Attachments`, `Headers`, or the fluent `Build()` style) with Blade views for the HTML and text parts, and Markdown mail with Laravel's `x-mail::` components and default theme, the CSS inlined as `CssToInlineStyles` and libxml2 do it. Rendered output is byte-identical to Laravel 12's for 104 recorded cases (`conformance/m18-laravel`).
- `Mail.To(...).SendAsync`, `QueueAsync`, `LaterAsync` through M16's queue, `IShouldQueue` mailables with a source-generated payload (LN280–LN286), localized mail (M14), attachments and inline embeds, tags and metadata, `MessageSending`/`MessageSent`, a browser preview response.
- Mailers `smtp` (our own client: STARTTLS, implicit TLS, AUTH PLAIN/LOGIN, connection reuse), `log`, `array`, `failover` and `roundrobin`; `Extend` for others.
- Tests: Laravel conformance, Mailpit (container `laranet-mailpit`) for SMTP, and worker processes killed with SIGKILL during a send; a Native AOT proof.

**Gaps:** no SES, Postmark, Resend, Mailgun or sendmail transports; no attachments from URLs (storage disk attachments came with M20); `Mail::fake` and the mailable assertions are in M19's testing helpers ([parity](testing.md#mail)); Laravel's PHP mail views must be rewritten in the LaraNet Blade dialect. See [docs/parity/mail.md](mail.md).

### 21. Notifications — High (S), M18 implemented, benchmarks pending
**Exists** (`LaraNet.Mail`, namespace `LaraNet.Notifications`):
- `Notification` with `Via`, `ShouldSend`, locale, and the channel interfaces `IMailNotification`, `IDatabaseNotification`, `IBroadcastableNotification`, `IArrayNotification`; a `Via` that names a channel without its interface is a build error (LN287).
- `INotifiable` users, `Notification.Route(...)` on-demand notifications, `NotificationSending`/`Sent`/`Failed`, custom channels.
- The mail channel (Laravel's `notifications::email` view), the database channel (Laravel's `notifications` table and row, read/unread, mark as read) and the broadcast channel (M12, `BroadcastNotificationCreated` on the user's private channel).
- Queued notifications: one job per notifiable and channel, `viaQueues`, `viaConnections`, `withDelay`, notifiables stored by key.
- The publishing app notifies a post's author by mail and in the database when the post is published, with an inbox API.

**Gaps:** no Slack, SMS or other vendor channels; `Notification::fake` is in M19's testing helpers ([parity](testing.md#notifications)); no `deleteWhenMissingModels`; the database channel's queries are methods, not Eloquent scopes. See [docs/parity/mail.md](mail.md).

### 22. Database layer — High for developer experience via EF Core, M23 implemented, benchmarks pending
**Exists:**
- EF Core with PostgreSQL. The M3 decision makes direct EF the default.
- `LaraNet.Data`: `IQueryScope`, `WhereIf`, `ToPageAsync` → `PagedResult` with constant query count, `TransactionRunner`, and `HttpQueryExtensions`.
- EF migrations (`Publishing.Data/Migrations`, 5 migrations) and a repeatable seed.
- Tests: `DataAccessM3Tests` (`MigrationHasNoPendingChangesCreatesSchemaAndBulkDraftSeedWorks`).
- M23 ([parity table](database.md), [decision record](../decisions/2026-12-18-m23-database.md)): `PaginateAsync`, `SimplePaginateAsync` and `CursorPaginateAsync` with Laravel's JSON, URLs, `links()` views (Tailwind and Bootstrap 3/4/5, byte-identical), paginated API resources and Inertia scroll metadata; `FindOrFailAsync`/`FirstOrFailAsync`/`SoleAsync` and the 404; soft deletes (`ISoftDeletes`, `WithTrashed`, `RestoreAsync`, `ForceDeleteAsync`, `.WithTrashed()` route binding), timestamps and global scopes on EF Core named query filters and an interceptor; `TransactionAsync` with concurrency-error retry, savepoints and EF execution strategies; `Prunable`, `MassPrunable` and `model:prune`; `migrate`, `migrate:install`/`status`/`rollback`/`reset`/`refresh`/`fresh`, `db:wipe` and `db:seed` with Laravel's batches and output. Conformance recorded from Laravel 12 (`conformance/m23-laravel`).

**Gaps against Laravel:**
- No active-record Eloquent API. That is deliberate: EF covers relations, eager loading, casts and global filters for soft deletes.
- No **factories** with states or relationships, and no **seeders** with `db:seed`.
- ~~No model events or observers~~: M16 adds them through EF interceptors (§17).
- ~~No `paginate()`, `simplePaginate` or `cursorPaginate`~~: M23 adds them.
- No query builder separate from LINQ (EF, or Dapper, fills this).
- ~~No `migrate:fresh` or `migrate:rollback` workflow~~: M22 and M23 add Laravel's commands over EF migrations. `dotnet ef migrations add` still writes migrations; rollback of an older batch, `--path`, views and types, and `schema:dump` are missing (M23 parity table).

**.NET:** owning a query translator or migrations is unwise (the M3 rule). Factories, seeders, a paginator with Blade and Inertia links, and model events through EF interceptors are S–M each.

### 23. File storage — High (S), M20 implemented and revised after review, benchmarks pending
**Exists (`LaraNet.Storage`, [parity table](storage.md)):**
- Named disks (`IStorageManager`, `IStorageDisk`) matching `config/filesystems.php`: `local`, `public`, `s3` (via `AWSSDK.S3` v4.1.100, verified zero trim/AOT warnings under Native AOT and tested against MinIO `laranet-minio`), `scoped`, `read-only`, and custom drivers via `Extend`.
- Full file API: `Put`/`Get`/`GetString`/`Json` (source-generated `JsonTypeInfo<T>`), `Exists`/`Missing`/`FileExists`/`DirectoryExists`, `Delete`, `Copy`, `Move`, `Prepend`, `Append`, `Size`, `LastModified`, `MimeType`, `Checksum`, `Files`/`AllFiles`/`Directories`/`AllDirectories`, `MakeDirectory`/`DeleteDirectory`, `PutFile`/`PutFileAs` with Laravel's 40-char `hashName`, `GetVisibility`/`SetVisibility` (Unix modes on local; ACLs on S3 only with `UseAcls`).
- Containment through one handle-relative primitive (`openat2` or an `O_NOFOLLOW` walk): links inside a disk are never followed.
- Streaming `ReadStream`/`WriteStream` (adaptive S3 multipart), atomic local writes, `Response`/`Download`/`Serve` with a single RFC 9110 range, `416`, `If-Range`, weak local and strong S3 validators, `304`, and byte-identical `Content-Disposition` encoding.
- `Url`, `TemporaryUrl` (relative HMAC-SHA256 signed URLs on local, bound to each disk's unique prefix; SigV4 presigned GET on S3), `TemporaryUploadUrl` (presigned PUT on S3 binding length and type), and `storage:link`/`storage:unlink`.
- `IFormFile`, `ValidationFile`, `IFormFileCollection`, and file array/list member binding in `IFormRequest` (closing M9's gap), M18 `AttachFromStorage*`/`Attachment.FromStorage*`, M19 `Storage.Fake`/`PersistentFake`/`UploadedFileFake`, and cover image upload/serve in `samples/Publishing/`.
- Conformance recording (`conformance/m20-laravel/recorded/laravel.json`), security tests (traversal, symlinks, NUL, Windows roots, Unicode, signed URL tampering/expiry, header injection), streaming tests, and Native AOT proof (`tests/aot/LaraNet.Storage.AotProof`).

**Gaps:** no FTP/SFTP adapters (register via `Extend`); no local temporary upload URLs; benchmarks pending. The documented differences are in the [parity table](storage.md#documented-differences). See [2026-12-16-m20-storage.md](../decisions/2026-12-16-m20-storage.md).

### 24. Logging — High (S), M25 implemented, benchmarks pending
**Exists:** `ILogger<T>` (Microsoft.Extensions.Logging), correlation IDs on 500s, and the broadcast log driver.
- M25 ([parity table](logging.md)): `LogManager` and `Log` over `config/logging.php` (`single`, `daily`, `stack`, `stderr`, `syslog`, `errorlog`, `null`, `custom` via `Extend`, `Log.Build`, the emergency logger), Monolog's `LineFormatter` and placeholders; `Log.WithContext`/`WithoutContext`/`ShareContext`; Laravel's `Context` (data and hidden, stacks, scopes, callbacks) in log records and carried in job payloads (`illuminate:log:context`) to queued jobs and broadcasts; `AddLogChannels` makes `ILogger` write to the default channel. Tests: `ContextLoggingM25Tests`, `NamesSessionContextConformanceM25Tests`.

**Gaps:** `slack` and `papertrail` are documented only (register a handler with `LogManager.Extend`); other Monolog handlers are not mapped; no `Log::fake`.

**Deliberate:** channels are LaraNet's own handlers that follow Monolog's; the logging parity table maps each to its Microsoft.Extensions.Logging counterpart, and Serilog or OpenTelemetry providers can sit beside them.

### 25. Error handling — High (S), M24 implemented, benchmarks pending
**Exists:**
- Unhandled exceptions become a 500 with `X-Correlation-Id`, and the exception is logged.
- HTML error pages on web routes (`RenderWebErrors`, replaceable `IHtmlErrorPages`) and Inertia error pages.
- M24 ([parity table](errors.md)): `ExceptionHandler` (`Exceptions/`) with `WithExceptions`/`AddExceptionHandling` (`Report`, `Render`, `Respond`, `DontReport`, `StopIgnoring`, `DontReportDuplicates`, `Throttle`, `Context`, `Level`, `Map`, `ShouldRenderJsonWhen`); `Abort`, `AbortIf`, `AbortUnless`, `Report`, `ReportIf`, `ReportUnless`, `Rescue`; `HttpException` and `NotFoundHttpException`; Laravel's JSON bodies; `errors/{status}` and `errors/{N}xx` views; a debug page and debug JSON only with `APP_DEBUG` in a development environment, with secrets masked; Blade's `e()` writes `&#039;`.
- Tests: `MiddlewareAndKernelTests`, `BrowserM9Tests.HtmlErrorPages_…`, `ErrorConformanceM24Tests`, `ExceptionHandlerM24Tests`, `DebugPageM24Tests`.

**Gaps:**
- `Throttle` counts per process, not in a shared cache.
- The debug page is LaraNet's own, not Ignition; it shows no environment or configuration listing.
- `dontFlash` is left out.

### 26. Config & env — High (S)
**Exists (M22):**
- `.env` loading with phpdotenv 5.8's parser rules, checked against a corpus recorded from PHP, plus `.env.{APP_ENV}` and `--env`; real environment variables win (`Configuration/DotEnv/`). Opt-in with `WithEnvironmentFile()`.
- `env()` with Laravel's `true`/`false`/`null`/`empty` conversions, and a `config/*.json` repository read with dot notation and typed getters that do not allocate (`ConfigRepository.cs`).
- `config:cache`, `config:clear`, `config:show`, `App.Environment("local", "staging*")`, and maintenance mode with `down`/`up`.
- Tests: `ConsoleConformanceM22Tests` (the dotenv corpus), `ApplicationConsoleM22Tests`, `ConfigAllocationM22Tests`; differences in [the console parity table](console.md).

**Gaps:**
- The config cache is JSON (`bootstrap/cache/config.json`) with a hash, not PHP.
- `.env` is loaded only when the application calls `WithEnvironmentFile()`; Laravel always loads it.
- No typed options classes bound from `config/*.json`.

**.NET:** `Microsoft.Extensions.Configuration` plus Options binding, with the source-generated binder for AOT. The ASP.NET adapter already has it; raw Kestrel should adopt it rather than grow `AppConfig`.

### 27. Container, providers, facades — Partial (S)
**Exists:**
- Microsoft DI, and a two-phase `ServiceProvider` with `Register`/`Boot` (`DependencyInjection/ServiceProvider.cs`).
- Registration by convention with `[RegisterExplicitly]`.
- Startup validation of missing services, with readable errors.
- `route:list -vv` (formerly `--routes`) lists each service's class and lifetime.
- Tests: `MiddlewareAndKernelTests.TwoPhaseServiceProviderRunsRegisterBeforeBoot`, `RouteListingM62Tests`.

**Gaps:** no contextual binding, tagging, `make()` with parameters, deferred providers, `app()` helper or method injection outside actions.

**Deliberately different:** **no facades**. Static ambient state is unsafe in a concurrent long-lived process, and the docs say so consistently (the cache and broadcasting parity tables).

### 28. Artisan & CLI — High (S–M)
**Exists (M22):**
- One entry point, `Application.RunConsoleAsync(args)`, also under Native AOT (`tests/aot/LaraNet.Console.AotProof`). Commands are classes with a `[Signature]`, parsed and checked at build time (LN340–LN345).
- Symfony Console's output styles, verbosity, tables and questions; `list`, `help`, `about`, `env`, `key:generate`, `down`/`up` with a bypass secret, `route:list` and `config:*`.
- `migrate`, `migrate:fresh`, `migrate:rollback`, `migrate:status` and `db:seed` over EF Core migrations; `queue:*`, `cache:clear`/`forget` and `storage:link`/`unlink` as commands.
- `make:controller`, `make:request`, `make:job`, `make:mail`, `make:notification`, `make:policy`, `make:test`, from publishable stubs (`stub:publish`).
- Tests: the `*M22Tests` classes listed in [the console parity table](console.md), and output conformance against Laravel 12 (`conformance/m22-laravel`).

**Gaps:**
- No `tinker`: Roslyn scripting needs the JIT, so it cannot run under Native AOT.
- No Laravel Prompts components (`search`, `multiselect`, spinners); questions use Symfony's style.
- Fewer `make:*` generators than Laravel (no `make:model`, `make:migration`, which belongs to `dotnet ef`, or `make:command`).

### 29. HTTP client — High (S), M24 implemented, benchmarks pending
**Exists ([parity table](http-client.md)):** `LaraNet.Core.Http.Client`: `HttpFactory` and `PendingRequest` with Laravel's builder methods, named clients with a base URL, global options and middleware, retry (times, sleep, backoff, `when`), throw helpers, pools that keep their order, events, `RequestException` messages with Guzzle's summary; one shared `SocketsHttpHandler` per setting. Security: timeouts and TLS verification on by default, at most 5 redirects, credentials dropped on a cross-origin redirect, header names and values validated where they enter (CR, LF and NUL refused, as PSR-7 does), a 64 MiB default limit on the decompressed body (`MaxResponseSize`, `WithoutResponseSizeLimit`), dot segments in URL parameters encoded, and the opt-in `DenyPrivateNetworks` (no proxy while on). `Http.Fake` in `LaraNet.Testing` with patterns, sequences, `PreventStrayRequests` and Laravel's assertions and messages. Mail's `Attachment.FromUrl` uses it. Conformance recorded from Laravel 12 and Guzzle 7 (`HttpConformanceM24Tests`).

**Gaps:** no Guzzle option arrays, handler middleware, `async()`, digest/NTLM auth or `batch()`. The 64 MiB response limit is a deliberate difference from Guzzle.

### 30. Testing helpers — Minimal (M)
**Exists:**
- `app.Kernel.HandleAsync(Request.Create(...))` runs the pipeline in memory (README, "Testing without a server").
- `TimeProvider` for time travel in cache and localization.
- The repo's own harnesses are internal (`tests/LaraNet.Tests/BrowserTestSupport.cs`, `CacheTestSupport.cs`), and so is Playwright.

**Gaps:**
- No fluent `get/post/…->assertStatus/assertJson/assertRedirect/assertSessionHas/assertInertia`.
- No `actingAs`, `RefreshDatabase`/`DatabaseTransactions` or `withoutMiddleware`.
- No fakes: Event, Queue, Bus, Mail, Notification, Storage, Http.
- No `travel()` on a request-level clock.

Ship a `LaraNet.Testing` package.

### 31. Collections, helpers, Str — Minimal (S–M)
**Exists:** `Localization/Number.cs` (Laravel's `Number`).

**Gaps:** no `Str`/`Stringable` (`slug`, `limit`, `plural`, `uuid`/`ulid` helpers, `of()->…`), no `Arr`/`data_get`, and no `Collection` (LINQ covers most of it).

**.NET:** LINQ is better than a port of `Collection`. A small `Str` covers what developers reach for most: slug, plural and singular (pluralizer rules), title, and `limit`. That is S.

### 32. Octane-style hosting — Full, and stronger
**Exists:**
- The app runs as a long-lived process by design, on raw Kestrel (`Hosting/*`), with pooled `Request`/`HttpContext`. An ASP.NET Core adapter is available behind `--aspnet-host`.
- Cross-request isolation is tested adversarially (M4: 120-request interleaved keep-alive, async yields, cancellations; M9 session isolation).
- 30-minute endurance and restart runs (M7).
- Graceful shutdown of workers (`PublishNotifyM5Tests.ApplicationRunAsync_StartsAndGracefullyStopsHostedWorkersInOrder`).
- A Native AOT start in 16 ms.
- Throughput at or above Minimal API.

**Gaps:** no `Octane::concurrently` (`Task.WhenAll` covers it), ticks and intervals, or Octane tables. None of these matter much.

---

## 4. Top 10 gaps, ranked by how much a Laravel developer would miss them

1. **Validation rules (0 of 109; implemented in M15).**
   - **M15 · Validation rules:** source-generate Laravel's rule set (string or attribute syntax) into `IFormRequest`, with `validated()`, nested `*` arrays, `exists`/`unique` over EF, and build-time checks of rule names, parameters and fields.
   - **Keep** when Laravel's `ValidationValidatorTest` cases ported for the implemented rules pass and messages match `validation.json`.
2. **Authentication kit.**
   - **M16 · Authentication:** add guards, password hashing (reuse Identity's hasher), `Attempt` with login throttling, remember-me, password reset, email verification and password confirmation, and Sanctum-style API tokens and SPA auth.
   - Diff the flows against a Breeze app.
   - Phase 1 landed as M17 (section 6); password reset and email verification wait for mail (M18).
3. **Queues and jobs.**
   - **M17 · Queues:** generalize the M5 outbox into `dispatch()` jobs on PostgreSQL (`SKIP LOCKED`) and Redis, with `tries`/`backoff`, `failed_jobs` with retry, chains, batches, unique jobs, queued listeners and broadcasts, and a `queue:work` host.
   - **Keep** when M5's crash, duplicate and restart tests pass on the generic queue.
4. **Testing helpers.**
   - **M18 · Testing:** ship a `LaraNet.Testing` package with fluent HTTP assertions (status, JSON, redirect, session, Inertia), `ActingAs`, database refresh and transactions, and fakes for events, queues, mail, storage and HTTP.
   - Rewrite one existing test file with it and count the lines saved.
5. **Database developer experience.**
   - **M19 · Factories, seeders and pagination:** add typed factories with states and relations, seeders with a `db:seed` command, a `paginate()`/`simplePaginate`/cursor paginator with Blade and Inertia links, and model events through EF interceptors.
   - Leave querying to EF.
6. **Routing completeness.**
   - M17 added signed URLs and M21 implemented the [routing backlog](routing.md). Domain matching remains open.
7. **Artisan-style CLI.** Done in M22 (row 28).
   - **M21 · Commands:** add a command framework (signatures, prompts) and `make:*` item templates (controller, request, policy, job, migration), plus `migrate`, `cache:clear`, `route:list` and `queue:work` as commands.
   - Record the time to scaffold a feature, as in the M6 timings.
8. **Mail and notifications.**
   - **M22 · Mail and notifications:** add mailables rendered from Blade, SMTP, log and array transports (MailKit), markdown mail components, and `Notifiable` with mail, database and broadcast channels, all queued through M17.
9. **Task scheduling.** Done in M22 (row 19).
   - **M23 · Scheduler:** add an in-process scheduler with cron expressions, `withoutOverlapping` and `onOneServer` on M13 locks, `schedule:list`/`schedule:run`, and a test clock.
   - Small, because the locks and the long-lived host exist.
10. **File storage.**
    - **M24 · Storage:** add `Storage` disks (local, public, S3), `put`/`url`/`temporaryUrl` (signed URLs from M20), uploaded-file members in `IFormRequest`, and `Storage.Fake`.

Next tier:
- Config/`.env` (S): done in M22 with its own repository (row 26).
- An exception handler registry with `abort()` (S).
- Gates and `before` hooks (S).
- Paginated API resources (M23).
- `Str` (S).
- An `Http` fake (S).
- Download, stream and SSE responses (S).
- The Blade `$attributes` bag (S–M).

---

## 5. Parity claims that turned out to be overstated

**Update, 15 December 2026:** items 1 and 3–6 are corrected on `main` in the Core README, the root README, `ROADMAP.md`, the M14 decision record and `docs/parity/localization.md`. Item 2 was fixed in M12's commit: the decision record's headline now says that notifications and model events are manual calls and that the queue is not durable.

1. **"A Vue, React or Svelte front end written for Laravel runs unchanged"** (`src/LaraNet.Core/README.md`, Inertia section, around line 723). Only Vue is exercised: the Playwright suites (`tests/browser/m11/specs`) and the generated TypeScript are Vue-only. No React or Svelte page is tested. The protocol is framework-neutral, so this is probably true, but it is unproven.
2. **M12 decision record headline** (`docs/decisions/2026-12-15-m12-broadcasting.md`, in the worktree): *"`/broadcasting/auth`, source-generated channel rules, the broadcasting API, notifications and model events all follow Laravel."* The record's own `differences.md` says otherwise:
   - LaraNet has no notification system; the broadcast notification event is sent by hand;
   - model broadcasting is a manual `ModelBroadcast.Created(model)` call, because EF has no model events;
   - queued broadcasts go to an in-memory queue that loses them on a crash, where Laravel uses a durable job queue.

   The detailed tables are honest; the summary sentence is not.
3. **M5 and "background workers"** (`ROADMAP.md` M5 "Passed"; the Core README's opening line lists "background workers"). The reliable delivery that M5 proved (leases, retries, failed status, dedup) lives in `Publishing.Data/PublicationNotificationWorker.cs` as app-specific SQL. The framework itself offers only `WithWorker<T>()` (hosted-service registration). A reader could take it that LaraNet has a queue; it does not. The M13 roadmap item that said cache events go "through the M5 event system" assumed a system that did not exist. The M13 decision record corrects this.
4. **M14 "Validation" item** (`ROADMAP.md` M14, checked): *"`IFormRequest` messages come from `lang/{locale}/validation.json` … Ship Laravel's English validation messages."* This is literally true, and the localization parity table admits that LaraNet has no rule engine. But the commit title "Laravel-parity localization (… validation messages …)" reads as validation parity. 108 message lines ship for rules of which none exist: the sample apps use about five of them by hand.
5. **Roadmap header is stale.** The top of `ROADMAP.md` says "full Inertia v3 with Vue (M11) is in progress", while the status table says "Implemented, benchmarks pending", and the M12 row says "Planned" while M12 is implemented in the worktree. (M12's own diff may fix this; this report checked `main` only.)
6. **Minor: "Laravel's cache with C# names: the same … stores"** (Core README, Cache section). Memcached, DynamoDB, APC, Octane and the `session` cache driver are left out. `docs/parity/cache.md` documents this correctly; the README sentence is broader than the table.

Claims that were spot-checked and **held up**:
- Cache: the methods in the parity table exist, Laravel's tests are ported per store, and the contract suite runs against every store.
- Localization: the conformance corpus of 649 cases is recorded from Laravel, and plural rules are tested for every locale.
- Inertia: the differential harness and the documented differences file exist.
- Blade: the left-out list matches LN101.
- M12: the official-client test and the multi-node presence test exist.
