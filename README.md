# LaraNet

LaraNet is a Laravel-inspired web framework for .NET 10. It brings Laravel's way of building an application (routes and controllers, [resource controllers, JSON resources and streaming responses](docs/guide/resources.md), [middleware with Laravel's global stack, named middleware and CORS](docs/guide/middleware.md), [sessions](docs/guide/sessions.md), [logging with `Context`](docs/guide/logging.md), form requests with Laravel's validation rules, policies and guards, Blade-style views, Inertia, broadcasting, cache, queues, events, mail, notifications, file storage, localization, [`.env` configuration](docs/guide/configuration.md), an [Artisan-style console](docs/guide/console.md), [task scheduling](docs/guide/scheduling.md), [pagination](docs/guide/pagination.md), [Eloquent-style conveniences on EF Core](docs/guide/database-conveniences.md) (soft deletes, timestamps, `FindOrFail`, transactions with deadlock retry, pruning, `migrate` commands) and feature tests) to C#. It runs directly on Kestrel, and a source generator turns controllers, views and jobs into reflection-free code at build time, so applications start fast and publish with Native AOT.

LaraNet is an independent project, inspired by Laravel and not affiliated with or endorsed by Laravel or its maintainers. "Laravel" is a trademark of its owner.

```csharp
// Adapted from the publishing sample: Laravel's validation rules on a typed form request...
public sealed record CreateDraftRequest(string Slug, string Title, string Body) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "bail|required|max:200",
        ["body"] = "present",
        ["slug"] = ["bail", "required", "max:160", "regex:/^[a-z0-9]+(?:-[a-z0-9]+)*$/D"],
    };
}

// ...an action routed by attribute, with route model binding, the current user and a policy check.
[Put("/api/v1/posts/{post}")]
[Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
public async Task<Response> UpdateDraft([CurrentUser] AuthenticatedAuthor author, [FromBody] UpdateDraftRequest payload,
    EditablePost post, PublishingDbContext db, CancellationToken ct)
```

## Why LaraNet, and when not to use it

ASP.NET Core is a mature, general-purpose framework, and for most .NET teams it is the right choice. LaraNet is for a narrower case: you like how Laravel organizes an application and want that on .NET. It has these traits:

- **Laravel's way of working.** You get form requests with Laravel's validation rule strings, policies and gates, guards, Blade-style views, Inertia, queues and jobs, broadcasting with Echo, mail, `Storage` disks and feature tests. Each area has a [parity table](docs/parity/overview.md) against Laravel 12, and where behaviour is observable, tests compare LaraNet's output with output recorded from a real Laravel app.
- **No runtime reflection.** A Roslyn source generator turns controllers, routes, form requests, views and jobs into plain C# at build time. Mistakes such as a route parameter that doesn't match, a missing resource action or an invalid validation rule are build errors, not runtime surprises.
- **Native AOT.** Apps publish as one native binary. The issue tracker sample started in 16 ms and used 20 MiB RSS, against 277 ms and 41 MiB for a trimmed JIT build ([measurements](docs/decisions/2026-12-14-native-aot.md#measurements)). Fifteen AOT proof apps, one per feature area, publish and run in CI.

Don't use it in these cases:
- **You need something production-ready, supported or stable.** LaraNet is experimental, maintained by one person, and its APIs still change.
- **You depend on the ASP.NET Core ecosystem.** LaraNet runs on raw Kestrel with its own request pipeline, so ASP.NET Core middleware, Identity, OpenAPI tooling and the like don't plug in directly. An ASP.NET Core hosting adapter exists, but it is opt-in.
- **You're happy with Minimal APIs or MVC.** LaraNet gives you a different style, not more speed.

## Performance, honestly

Each milestone is benchmarked against the closest .NET (or Laravel) equivalent under fixed [comparison rules](ROADMAP.md#comparison-rules). The targets are throughput of at least 90% and P99 latency of at most 1.10× the reference. "Revise" means a result missed its target and is still open.

- **Machines:** the numbers come from one Linux workstation (M0–M11, the 2026-12-20 Linux Round 1 for the machine baseline, M12, M13, M17 and M22–M26, and the 2026-12-21 quiet Linux Round 2 confirming `perf-revise` on M12, M17, M23, M24 and M26 plus measuring M28 Telescope and Pulse) and an Apple M1 Pro (macOS rounds for M14–M16, M18, M20 and M21, plus macOS history for M12, M13 and M17). The same Linux workstation ran Round 3 on M24 and M28 and [Round 4 on M28](docs/evidence/linux-bench/baseline-4/README.md).
- **What compares:** only the paired ratios measured on the same machine, not absolute figures across machines.
- **Throughput** is LaraNet's as a percentage of the reference.
- **P99** is LaraNet's 99th-percentile latency as a multiple of the reference, so lower is better.

| Area | Compared with | Result | Verdict |
|---|---|---|---|
| JSON API with database I/O (M1, M9; Linux baseline rerun) | Minimal API | 97.7–99.8% throughput, P99 1.00–1.04× (policy routes 97.7–105.5%, P99 0.93–1.03×) | Kept |
| In-memory JSON routes (M9; Linux baseline rerun) | Minimal API | 95.8–102.9% throughput, P99 0.90–1.07× | Kept |
| Server-rendered pages (M10) | Razor Pages | 101.6–133.4% throughput, P99 0.74–0.93× | Kept |
| Queue dispatch on the request path (M16) | Hangfire, same PostgreSQL | 0.20× the time and allocation; 4.5× the jobs per second | Kept |
| Translations (M14, after the P1 fixes) | `IStringLocalizer` and `.resx` | plural lookups 0.81–0.83× the time | Kept |
| File downloads (M20) | `Results.File` | 96.5–106.5% throughput, P99 0.83–0.84× | Kept for downloads |
| Validation (M15, after the P4 fixes) | hand-written checks, and FluentValidation | +152 to +289 B per request over hand-written checks; throughput 99.7–101.3%, P99 0.96–1.05× against the pre-P4 build; 2.43× FluentValidation's time with 0.51× its allocation | Kept |
| Cache `get`, `put`, `remember` & stampede (M13, Linux rerun) | `HybridCache` L2; `remember` miss vs write-awaiting `IDistributedCache` | `get`/`put`/hit 0.37–1.10× `HybridCache` (lower allocs); `remember` miss 0.95× `IDistributedCache` on Redis (+25 B) and PG (−4.5 KB) (context vs `HybridCache` L2: 1.14× Redis, 2.12× PG); stampede 1/node across 140 trials; cached post list 127.1–127.4% throughput, P99 0.81× | Kept |
| Auth guards & hashing (M17, Linux Round 2) | hand-written bearer check; PHP 8.4 hashing | bcrypt cost 12 matches PHP 8.4 (`0.996×` make / `1.026×` check, `0 B` alloc); argon2id `0.731–0.744×` PHP 8.4; scoped controller & closure guards both pass (`0.679–0.828×` time, `SanctumGuard` `+352 B`, `TokenGuard` `+392 B`) ([evidence](docs/evidence/m17-bench/linux-2/README.md)) | Kept |
| Broadcasting 10-minute soak (M12, Linux Round 2) | Laravel Reverb 1.15.0 (PHP 8.4) | `laranet-aot` with guide GC (`DOTNET_gcServer=0 DOTNET_GCgen0size=200000`, unprefixed hex): **30.76 KiB/conn (`1.41×` Reverb, flat)**, total RSS **38.9 MiB (`0.46×` Reverb)**, P50 `0.29×`, P99 `0.28×`, CPU `0.76×`, 100% delivery (540,180/540,180); caveats: default Linux GC hits `2.30×` and JIT hosts remain `1.69–3.39×` delta RSS/conn ([evidence](docs/evidence/m12-bench/linux-2/README.md)) | Kept (AOT + guide GC) |
| S3 uploads of 16 MiB and 64 MiB (M20) | AWS SDK `PutObjectAsync` and `TransferUtility` | 16 MiB: 183% / P99 0.56× vs `PutObjectAsync`, 223% / P99 0.45× vs `TransferUtility`; 64 MiB: 201% / P99 0.50× vs `PutObjectAsync`, 248% / P99 0.38× vs `TransferUtility` | Kept for S3 uploads¹ |
| File uploads of 4 MiB (M20) | `IFormFile.CopyToAsync` | 94.3% throughput, P99 1.00× (+14.8 KB/op, down from +503 KB/op) | Kept |
| Route matching, 350+ resource routes & existing HTTP routes (M21) | Pre-M21 router (`c1ccb00`) | 1.01–1.05× match time (0 B); HTTP 98.2–100.0% throughput, P99 0.96–1.06× | Kept for routing |
| `JsonResource` API resources (M21) | Plain source-generated DTO | single/conditional HTTP 99.5–99.6% throughput, P99 1.01–1.02×; 100-item collection 98.1% throughput, P99 1.07× (1.02× BDN time, +14.3 KB/req) | Kept |
| `.env`/config startup & scheduler tick (M22, Linux) | Plain host & `ConfigurationBuilder` | cold `.env` + 3 configs +8.2 ms (+5.6 ms cached); warm load 24.6 µs / 41.8 KB (beats `ConfigurationBuilder`); `schedule:run` 9.4 µs (10 tasks) / 129.3 µs (100 tasks) | Kept |
| Database pagination on PG & SQLite (M23, Linux Round 2) | Hand-written `Skip`/`Take` + `Count` | all 8 HTTP workloads pass (**92.2–107.8%** throughput, P99 **0.930–1.056×**, exact 2/1/1 queries), including `CursorPaginate` Deep (`107.8%` PG / `95.4%` SQLite); HTTP allocs cut 67–82% (`+1.00–4.62 KB` Laravel envelope floor; query-only `+0.61–2.18 KB` / `0.9–3.6%`) ([evidence](docs/evidence/m23-bench/linux-2/README.md)) | Kept |
| Gates & HTTP client (M24, Linux Round 3) | Inline check; plain `HttpClient` | gates pass (`97.7–99.5%`, P99 `1.01–1.02×`, `+0 B`); HTTP client passes all rules at both `c=1` (`96.3%` GET / `99.3%` POST+Bearer, P99 `1.042–1.067×`, `+185 / +368 B`) and `c=16` (`96.1%` GET / `90.4%` POST+Bearer, P99 `1.032–1.069×`, `+185 / +371 B`) vs plain default, and beats like-for-like `AutomaticDecompression.All` outright (`105.3–111.9%`, P99 `0.925–0.981×`, `−128 to −555 B`) ([evidence](docs/evidence/m24-bench/linux-3/README.md)) | Kept |
| Default global middleware stack (M25, Linux) | Pre-M25 revision (`0ae9795`) | in-memory 96.3–99.6% throughput, P99 1.00–1.06× (+0 B GETs, +40 B POST); DB routes 98.5–105.7% throughput, P99 0.95–1.02× (+210–424 B) | Kept |
| `Collection` & `Str` helpers (M26, Linux Round 2) | Plain LINQ; hand-written `string` equivalents | all 5 previously missing transforming `Str` helpers beat hand-written C# (`Limit` `0.96×` / `0 B` delta, `Slug` `0.90×` / `−152 B`, `Snake` `0.10×` / `0 B`, `Camel` `0.13×` / `0 B`, `Studly` `0.11×` / `0 B`); zero `Collection` regressions ([evidence](docs/evidence/m26-bench/linux-2/README.md)) | Kept |
| Observability (M28, Linux Round 4) | `Publishing.App` without M28 | Both production-disabled defaults pass (98.6–108.8% throughput, 0.936–1.027× P99, ≤0.1 B extra per non-DB request). Pulse defaults reach 90.1–101.8% across all eight route/backend combinations, but `/health` P99 misses at **1.149× PostgreSQL / 1.103× Redis**. Active Telescope still drops entries under saturation and reaches 89.5% / 82.8% on `/posts` with default watchers on PostgreSQL / SQLite ([evidence](docs/evidence/m28-bench/linux-3/README.md)). | **Telescope kept, Pulse revise** |

¹ Measured against a local MinIO. Against `PutObjectAsync`, most of the gain comes from sending parts concurrently, as Laravel's uploader does, where `PutObjectAsync` sends one request; it is not a faster client. `TransferUtility` was given the same threshold, part size and concurrency, but measured slower; the cause has not been investigated. Against real S3 over a network, expect smaller differences.

The Native AOT build's throughput under load has not been measured yet. Each row links to its evidence through the [ROADMAP](ROADMAP.md) status table, and the raw results are under [`docs/evidence/`](docs/evidence/README.md).

## How it's built

LaraNet is written with AI coding agents, and the commits say so with their `Co-Authored-By` lines.

- **Who does what:** one maintainer sets the direction, the scope and the design trade-offs, and decides what lands. AI agents write most of the code, the tests and the docs.
- **The process for each milestone:**
  - It starts from a written plan in the [ROADMAP](ROADMAP.md).
  - An agent implements the plan.
  - A different AI model then gives it an independent adversarial review, with runnable probes against security, Laravel parity and regressions. Reviews regularly find blockers: M20, file storage, had 7 and M21, routing, had 1.
  - Fix rounds follow, with a regression test for each finding that fails on the old code, then a recheck.
  - Only then is it committed.
- **The checks:**
  - more than 4,000 tests;
  - 15 Native AOT proofs;
  - Playwright browser suites;
  - differential conformance tests against real Laravel, Inertia and Reverb;
  - CI with a secret scan.
- **The record:** the reviews, the findings and what changed are summarized in each milestone's [decision record](docs/decisions/).

None of this makes the code production-proven. It means the claims in this repository are tested, and the misses are written down rather than hidden.

## Status

LaraNet is an experimental feasibility project, not a released or production-ready framework: its APIs may change without notice, the packages are built locally, and nothing runs in production yet. Every milestone so far ends with a [decision record](docs/decisions/) and has benchmarks, run or scheduled, against ASP.NET Core Minimal API under fixed [comparison rules](ROADMAP.md#comparison-rules).

- **Done:** the HTTP runtime and its benchmarks (M0–M7), browser foundations and Blade-style views (M9–M10), full Inertia v3 with Vue (M11), broadcasting with a Reverb-compatible websocket server (M12), and Laravel parity for cache, localization, validation, queues and events, authentication, mail and notifications, testing helpers, and file storage (M13–M20). M21 adds routing, resource controllers and API resources. M22 adds `.env` configuration, the Artisan-style console with `make:*` generators, and task scheduling. M23 adds Laravel's paginators and Eloquent-style conveniences on EF Core: soft deletes, timestamps, global scopes, `FindOrFail`, transactions with deadlock retry, pruning and Laravel's migration commands. M24 adds Laravel's HTTP client with `Http.Fake`, gates beside policies on one authorization path, `Crypt`-compatible encryption with key rotation and encrypted EF Core columns, and Laravel's exception handler with error views and a development-only debug page. M25 finishes the request layer: Laravel's default global middleware (trusted proxies and hosts, CORS from `config/cors.php`, post size, input trimming), named middleware with parameters, groups and priority, file and Redis sessions with typed values, Vite's HMR proxy in development, and `config/logging.php` channels with `Log.WithContext` and Laravel's `Context` carried into queued jobs. M26 adds Laravel's helpers: [`Str` and `Stringable`](docs/guide/strings.md) (with safe-by-default Markdown, generated ASCII/inflector tables, ReDoS-safe regexes and CSPRNG IDs), [`Arr`, `Collection` and `LazyCollection`](docs/guide/collections.md), and [`Pipeline`, `Process` (with `ProcessFake`), `Concurrency`, `Lottery`, `Sleep` (with `SleepFake`) and completed `Number`](docs/guide/helpers.md). M27 adds the starter kit template (`laranet-starter`, usability test pending). M28 adds [`LaraNet.Telescope`](docs/guide/telescope.md) and [`LaraNet.Pulse`](docs/guide/pulse.md) (plus optional `LaraNet.Pulse.Redis`).
- **Pending:** [Pulse](docs/decisions/2026-12-20-m28-pulse.md#2026-12-21--benchmarks-linux-after-the-lazy-memory-reading) is the remaining benchmark revision. Lazy request memory cleared all three Round 3 throughput misses. The default `/health` P99 still exceeds 1.10× on both backends. [Diagnostics](docs/evidence/m28-bench/linux-3/README.md#diagnostics) isolate 120 B of listener overhead per request and show substantial variation in the first measurement window.
- **Next:** work through M28 is benchmarked; **M29 (Pennant)** waits for the owner's go (while the [M8 live pilot](ROADMAP.md#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting) — rehearsed on 2026-12-20, [decision](docs/decisions/2026-12-20-m8-pilot.md) — and M27's usability test also wait on the owner).

The [ROADMAP](ROADMAP.md) has the status of every milestone, and the [parity report](docs/parity/overview.md) rates each Laravel area against LaraNet and ranks the biggest gaps.

### Upgrading an application that has `config/*.json` files

The starter kit used to generate `config/app.json`, `auth.json`, `cache.json`, `database.json`, `fortify.json`, `mail.json`, `queue.json` and `session.json` as reference copies that nothing loaded. LaraNet now loads `config/*.json` ([Configuration](docs/guide/configuration.md#config-json), [decision](docs/decisions/2026-12-22-config-json.md)), so the old files, with literals such as `"env": "local"`, would override `APP_ENV`. The application refuses to start (server and every console command) while an old file is present (an unchanged copy, or an `app.json` that writes `name`, `env`, `debug`, `url`, `locale` and `fallback_locale` all as literals), and names the file (other files you wrote or edited yourself load as they are): replace it with the current starter kit's version (values written `{"$env": "NAME", "default": ...}`) or delete it. With no environment variable set, a literal `env` or `debug` in `config/app.json` is used as written, so run `config:cache` with the deployment's `APP_ENV` (and `APP_DEBUG`); `config:cache` prints a notice when it cached a literal without `APP_ENV`. Also new: `PULSE_ENABLED` and `TELESCOPE_ENABLED` follow Laravel's cast, so `off` and `no` now mean on (a warning is logged, and in production they keep the feature off); the shipped kit seeder does not create its Test User in production; `make:test` writes into the application's test project.

### Upgrading an application to M25

- **Laravel's global middleware runs first.** Every application now runs `ValidatePathEncoding`, `TrustProxies`, `HandleCors`, maintenance mode, `ValidatePostSize`, `TrimStrings` and `ConvertEmptyStringsToNull`, in that order, and then its own global middleware: middleware the application adds with `m.Use`/`m.Append` now runs *after* the defaults, and maintenance mode runs after `TrustProxies` and `HandleCors` ([Middleware](docs/guide/middleware.md#laravels-global-stack-m25)). Take one out with `m.Remove<T>()`, or replace the list with `m.UseOnly(...)`.
- **Input is trimmed and empty strings are null.** Query, form and JSON strings lose leading and trailing whitespace and NUL (`Str::trim`), and an empty string becomes `null`:
  - `request.Query("x")` returns `null` for `?x=` and for `?x=%20`;
  - an empty JSON string is `null`, so a required `string` member of a form request answers 422 for `{"title":""}`;
  - strict typed query binding sees the trimmed value, so `?count=%201`, `?count=5%00`, a NUL-padded date or GUID are now accepted;
  - typed query and form binding still gets `""` for an empty field, and `QueryValues` keeps `""`.

  Only the top-level `password`, `password_confirmation` and `current_password` keys are kept as sent: a nested `user.password` is trimmed, as in Laravel. Use `m.TrimStrings(except: [...])` (dotted keys, `*` wildcards) for fields that must keep their whitespace.
- **CORS headers on `api/*`, error responses included.** With no `cors` configuration file, Laravel's defaults apply: any origin may call `api/*` and `sanctum/csrf-cookie` without credentials (`Access-Control-Allow-Origin: *`), and preflights get a 204 before routing. A 500, a 404, a 413 or a 422 on those paths carries the same headers, as Laravel's does. `allowed_origins: ["*"]` together with `supports_credentials: true` now stops the application at startup.
- **Route middleware is sorted by priority.** Middleware on the priority list (`StartSession`, authentication, `ThrottleRequests`, authorization ...) runs in Laravel's order whatever order the route lists it in, and a middleware listed twice runs once.
- **`can:ability,a,b` passes every parameter.** Each bound model by name, each quoted name as a string, any other route value as a string, and `null` for a name the route does not have. A route that names more than two parameters fails at startup (abilities take at most two arguments). `WithoutMiddleware<T>()` now also removes middleware added by name (`can:...`, `throttle:...`).
- **Body size.** `ValidatePostSize` answers 413 to a `Content-Length` over the server's own limit (Kestrel's 30,000,000 bytes by default), before the body is read. It never changes that limit: a limit the application raised or removed stays as it is. `m.ValidatePostSize(bytes)` sets a lower limit explicitly. A path that is not valid UTF-8 gets a 400.
- **Proxies.** `WebOptions.TrustedProxies` is still honoured, but `m.TrustProxies(at: [...])` is preferred: it also sets `ClientIp` and the port. `m.TrustHosts()` now also checks a trusted proxy's `X-Forwarded-Host`. `X-Forwarded-Prefix` is read from a trusted proxy, as in Laravel's default set: every comma-separated value must be a path (Laravel's pattern; one bad value drops the whole header, `'`, `(`, `)` and `/app//` included), and the first joins `request.BaseUrl()` and `request.Root()`, the one root that `UrlGenerator.Route(request, ...)`, redirects, signed URLs, pagination and `@vite` tags start from; it never changes routing. A trusted proxy must set or clear this header (nginx: `proxy_set_header X-Forwarded-Prefix "";`; Traefik's `StripPrefix` sets the real one), because a client-supplied prefix can move a signature between routes, as in Laravel; an application not under a prefix should leave `XForwardedPrefix` out of `headers:`. `UsePathBase` feeds the same root. `Forwarded` (RFC 7239) is not supported: naming it in `headers:` stops the application at startup.
- **`config/session.php` never weakens cookies set in code.** `secure => null` (Laravel's published default) and `false` leave `WebOptions.SecureCookies` as it is; only `true` sets it. `same_site` applies only when it is stricter than the value in code, or when code left the default `lax`.
- **`cache.headers:` without options throws** at startup, with Laravel's message.
- **Vite.** `AddVite` maps the HMR WebSocket proxy only in the `local` and `development` environments (not in `staging`, `testing` or an application without an environment), and the dev-server proxy in no environment named `production`. The HMR proxy refuses an `Origin` whose scheme, host or port differs from the page's, closes a socket after an hour without traffic (`ViteOptions.HmrIdleTimeout`) and after twelve hours (`HmrMaxLifetime`).
- **Job payloads carry context.** A job dispatched while `Context` holds values has an `illuminate:log:context` key, which the worker restores. A payload whose context cannot be read fails the job.
- **File sessions.** A session directory the store creates is `0700` on Unix (an existing one keeps its mode).

### Upgrading an application to M24

- **Laravel's error bodies.** An unhandled exception on an API route now returns `{"message": "Server Error"}` (pretty-printed, with `X-Correlation-Id`), not `{"error":"Internal Server Error"}`. HTTP exceptions return `{"message": "..."}` with their status, and a web request that expects JSON gets the same JSON.
- **`'` is escaped as `&#039;`.** `{{ }}`, `e()` and encoded attributes write `&#039;`, as PHP's `htmlspecialchars` does, instead of `&#39;`. Update any snapshot or assertion that expects `&#39;`.
- **`AuthorizationException` is rendered.** `PolicyResult.Authorize()`, `request.Gate().Authorize(...)` and a form request's `Authorize` throw it, and it renders as Laravel does: a 403 with `This action is unauthorized.` (or the denial's message and status). Route `[Can]` and `.Can(...)` denials keep M4's `{"error": "..."}` body.
- **`APP_DEBUG` is honoured only in development.** With `APP_DEBUG=true` in `local`, `development`, `dev`, `testing` or `test`, an unexpected exception shows the debug page or debug JSON. In any other environment it is ignored, with a warning at startup.
- **Validation without authorization is obsolete.** `FormRequest.Validate<T>`, `QueryBinding.Validate`, `QueryBinding.ValidateAndMerge` and `QueryBinding.CollectErrors` take no request, so they cannot run a form's `Authorize`; they are now `[Obsolete]` (a warning, or an error under `TreatWarningsAsErrors`). Use `LocalizedValidation.Validate`, `ValidateQuery` or `ValidateAndMerge` with the request; the generated dispatchers already do. A form's `Authorize` now runs after `PrepareForValidation`, as in Laravel, so it sees what `PrepareForValidation` set.
- **A custom `IViewAuthorizer` answers `@can` alone.** With a gate registered, `@can` goes through the gate (its `Before` and `After` hooks, then the policy), the same path as `[Can]`. If you registered your own `IViewAuthorizer`, it keeps answering `@can` by itself and the gate is not asked.
- **HTTP client responses are limited to 64 MiB.** A body longer than 64 MiB after decompression throws `ResponseTooLargeException`. Raise or remove the limit with `AddHttp(o => o.WithMaxResponseSize(...))` (null for none), or per request with `MaxResponseSize(bytes)` or `WithoutResponseSizeLimit()`.
- **Invalid HTTP headers throw.** A header name that is not a token, or a value with CR, LF, NUL or another control character but tab, throws `ArgumentException` where it is set (`WithHeader`, `WithToken`, `WithCookies`, `Attach`, middleware), as Guzzle does. A cookie value may not contain `;`.
- **Queries on encrypted columns throw.** With `AddLaraNetInterceptors` (or `AddEncryptedColumnGuard`), a query that filters, sorts or groups on an `IsEncrypted` property throws `InvalidOperationException` when it is compiled, instead of quietly matching nothing.
- **URL attachments download when the mail is sent.** `Attachment.FromUrl` is fetched asynchronously by the mailer, without the HTTP client's global options.

### Upgrading an application to M22

- **`.env` is read only when you ask.** Call `WithEnvironmentFile()` on the builder to load `.env` with phpdotenv's rules. Without it nothing changes, so a `.env` your application never read (a docker-compose file, say) cannot stop it starting `key:generate` needs it: without it, the command prints a key for you to set as `APP_KEY` and exits 1.
- **Maintenance mode is on.** The maintenance middleware is now in every application's global pipeline, so `down` returns 503 for every request. Call `WithoutMaintenanceMode()` to leave it out.
- **The first argument can be a command.** `dotnet App.dll something` used to start the server and ignore `something`; now it runs the command `something`, or prints `Command "something" is not defined.` and exits 1. Arguments that start with `-` (`--port 8080`) still start the server.
- **Commands check the application first.** A command such as `queue:work` exits 1 with the startup errors when a check fails, as the server does; the framework's `list`, `help`, `about`, `env`, `route:list`, `key:generate`, `config:clear`, `down`, `up` and `make:*` generators still run. `--version` or `-V` after a command prints the version and runs nothing, as in Laravel.
- **`--routes` is deprecated.** It prints a notice on standard error and then what `route:list -vv` prints.
- **Fewer public types.** Implementation types of the console and the configuration loader (`DotEnvParser`, `RouteListRow`, `TextWidth`, `FrameworkConfig` and others) are now internal.

## Quick start

Install the .NET 10 SDK, then start the publishing sample in memory, with no database:

```sh
dotnet run --project samples/Publishing/Publishing.App -c Release -- --port 8080
```

In another terminal, create a draft and read it back:

```sh
curl -i http://localhost:8080/health

curl -i http://localhost:8080/api/v1/posts \
  -H 'Content-Type: application/json' \
  -d '{"slug":"first-post","title":"First post","body":"Hello from LaraNet."}'

curl -i http://localhost:8080/api/v1/posts/first-post
```

The [sample's README](samples/Publishing/README.md) runs it with PostgreSQL for publishing, the browser pages, the Vue pages and the live page. Keep it on a trusted network: its publishing and diagnostic endpoints are open.

To run the tests, start the services and run the suite (details in [Contributing](CONTRIBUTING.md)):

```sh
docker compose up -d --wait
export LARANET_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=55432;Database=laranet_test;Username=postgres"
export LARANET_TEST_REDIS=127.0.0.1:16379 LARANET_TEST_MAILPIT_SMTP_PORT=19490 LARANET_TEST_MAILPIT_API_PORT=19491
(cd samples/Publishing/Publishing.App && npm ci)       # Node 22, for the tests that drive the JavaScript clients;
                                                      # the tests start `node` from PATH (or LARANET_NODE), so keep Node 22 there
dotnet build LaraNet.slnx -c Release
dotnet test LaraNet.slnx -c Release --no-build
```

To start your own application, pack the packages and use the `laranet-api` template: see [Getting started](docs/guide/getting-started.md).

## Documentation

- [Guide](docs/guide/README.md): how to use each feature, in the order of Laravel's documentation.
- [Parity tables](docs/parity/overview.md): Laravel's API mapped to LaraNet's, area by area.
- [Contributing](CONTRIBUTING.md): building, the test services, the test, AOT, browser and conformance suites, packing, and the benchmarks.
- [ROADMAP](ROADMAP.md): milestone status and the plans ahead.
- [Decision records](docs/decisions/) and their [evidence](docs/evidence/README.md); the [benchmark report](docs/benchmarks/report.md) of the first proof of concept.
- [History](docs/history/): the finished milestone plans and the [original plan](docs/history/original-plan.md).

## Repository

| Folder | What it holds |
|---|---|
| [`src/`](src) | The framework packages: `LaraNet.Core` (with the source generator), `LaraNet.Data`, `LaraNet.Mail`, `LaraNet.Storage`, `LaraNet.Testing`, the Redis and PostgreSQL drivers, and the project template. |
| [`samples/`](samples) | The [publishing sample](samples/Publishing/README.md), and an [issue tracker](samples/SPEC.md) built from the packed packages with a Minimal API twin. |
| [`tests/`](tests) | The xUnit suite, the Native AOT proofs and the Playwright browser suites. |
| [`conformance/`](conformance) | Differential tests against real Laravel, Inertia and Reverb apps. |
| [`benchmarks/`](benchmarks) | The load runner, the Minimal API and Razor Pages baselines, and microbenchmarks. |
| [`scripts/`](scripts) | Benchmark, browser-suite and development scripts. |

LaraNet is released under the [MIT license](LICENSE). Some files are ported from Laravel, Symfony and other projects; [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists them with their licenses. To report a vulnerability, see [SECURITY.md](SECURITY.md).
