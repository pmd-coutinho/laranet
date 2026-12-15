# LaraNet PoC

Laravel-inspired .NET 10 web framework Proof of Concept built directly on raw Kestrel (`IHttpApplication<DefaultHttpContext>`), a zero-allocation method-isolated Radix Tree router, a functional `IMiddleware` pipeline, two-phase `ServiceProvider` bootstrapping, and Roslyn Incremental Source Generators (`IIncrementalGenerator`).

## Next milestone

The [M1 database retest](docs/decisions/2026-12-13-m1-persistent-posts.md#retest-results), [M2 form requests](docs/decisions/2026-12-13-m2-form-requests.md), [M3 data-access comparison](docs/decisions/2026-12-13-m3-data-access.md#comparison-with-minimal-api), [M4 access policies & isolation](docs/decisions/2026-12-14-m4-access-policies.md), [M5 publish & notify](docs/decisions/2026-12-14-m5-publish-notify.md) [M6 second application](docs/decisions/2026-12-14-m6-second-application.md) [M6.1 developer experience](docs/decisions/2026-12-14-m6.1-developer-experience.md) and [M6.2 query strings, form fields and route listing](docs/decisions/2026-12-14-m6.2-developer-experience.md), with its [correction pass](docs/decisions/2026-12-14-m62-correction.md), supported continuing to M7. The [M7 decision](docs/decisions/2026-12-14-m7-pilot.md) is a limited pilot on raw Kestrel. The ASP.NET Core hosting adapter (`--aspnet-host`) remains an opt-in alternative. The [M5 review](docs/evidence/m5-review/summary.md) separates HTTP throughput from the time the worker needs to finish delivery. The [backlog follow-up](docs/evidence/m5-backlog/summary.md) tests the worker under sustained publishing load.

[Run the M6 issue tracker benchmark](#m6-issue-tracker-from-packages), [rerun the M7 endurance test](#m7-mixed-workload-and-hosting-experiment) or see the [roadmap](ROADMAP.md).

## Solution Structure

- `src/LaraNet.Core` — Transport (`ServerBootstrap`, `FrameworkHttpApplication`), HTTP abstractions (`Request`, `Response`, `IMiddleware`, `HttpKernel`), `RadixRouter` & fluent route groups, two-phase `ServiceProvider`, `AppConfig`, and `Application` builder.
- `src/LaraNet.Generators` — `netstandard2.0` Roslyn `IIncrementalGenerator` emitting static zero-reflection action dispatchers, DI/route/body parameter binding, `[CurrentUser]` and `[Can<TUser>]` checks, typed `[FromQuery]` query-string binding, binder and policy registration by convention, compile-time diagnostics (`LN001`–`LN019`) and the metadata for the startup route and service checks. Packed inside `LaraNet.Core` as an analyzer.
- `src/LaraNet.Data` — Optional provider-agnostic EF Core helpers (`IQueryScope<T>`, `PageRequest`/`PagedResult<T>`/`ToPageAsync`, `ITransactionRunner<TDbContext>`, and non-throwing `FirstOrNotFoundAsync`).
- `src/LaraNet.Templates` — `dotnet new laranet-api` project template (package `LaraNet.Templates`).
- `samples/` — The M6 issue tracker built from the local packages (`IssueTracker.LaraNet`) and with Minimal API (`IssueTracker.MinimalApi`), the shared `IssueTracker.Domain`, the HTTP contract (`SPEC.md`) and its executable check (`contract_check.py`).
- `scripts/` — `pack-local.sh` packs Core, Data and the template into `artifacts/packages`; `run-m6-benchmarks.sh`, `run-m61-benchmarks.sh` and `run-m62-benchmarks.sh` run the M6, M6.1 and M6.2 benchmark sets.
- `src/PoC.Data` — Framework-agnostic EF Core + PostgreSQL persistence layer (`PublishingDbContext`, migrations, repeatable seeder, `IPostStore`, `EfPostStore`, `InMemoryPostStore`, `DbDiagnosticsTracker`, and shared JSON contracts).
- `src/PoC.App` — Sample Laravel-structured application implementing in-memory control scenarios, validated persistent posts, and side-by-side M3 endpoints (`--data-mode direct|helper`).
- `tests/LaraNet.Tests` — xUnit unit & live Kestrel integration test suite.
- `benchmarks/MinimalApi.Baseline` — Equivalent stock ASP.NET Core Minimal APIs baseline app.
- `benchmarks/RazorPages.Baseline` — The publishing app's pages in ASP.NET Core Razor Pages, the M10 reference (`--suite pages`, see `scripts/run-m10-bench.sh`).
- `benchmarks/LaraNet.Benchmarks` — BenchmarkDotNet microbenchmarks (`RadixRouter` & `HttpKernel`).
- `benchmarks/LaraNet.LoadRunner` — Sustained multi-worker HTTP load tester + server-side GC/allocation profiler.
- `BENCHMARK_REPORT.md` — Full benchmark measurements and Go/No-Go architectural review.

## Build & Test

The PostgreSQL tests use `LARANET_TEST_CONNECTION_STRING` or the local `laranet_test` database on port 5432. The database must exist and the role needs permission to create schemas. Each persistence test and each benchmark host uses a new `laranet_test_<id>` schema for migrations, resets and lock checks. The harness drops its schema on disposal. An interrupted process can leave its schema behind.

The cache tests (M13) also need Redis: `LARANET_TEST_REDIS`, or Redis 7 on `127.0.0.1:6379`. Start it once as the `laranet-redis` container:

```bash
docker run -d --name laranet-redis -p 127.0.0.1:6379:6379 redis:7
```

The tests use Redis databases 1 to 4 and flush them; keep application data out of those. When Redis is not reachable, every Redis test fails at once with a message that names this command.

```bash
dotnet build LaraNet.PoC.sln -c Release -m:1
dotnet test LaraNet.PoC.sln -c Release -m:1
```

The allocation regression test runs in Release. Debug builds allocate async state machines even when the operation completes synchronously.

## Request lifecycle

Route handlers, `IMiddleware.HandleAsync`, `NextMiddleware` and `IHttpKernel.HandleAsync` now return `ValueTask<Response>`. For synchronous route lambdas use `ValueTask.FromResult(response)`. Await each result once. Controller actions still support `Response`, `Task<Response>` and `ValueTask<Response>`.

Middleware should pass the current request to `next(request)`. Keep request-specific data on the request or in method locals. Use scoped middleware when it needs scoped constructor dependencies. Hosted requests and HTTP contexts can be reused after completion. Call `.Freeze()` on cached responses before sharing them across requests.

The host passes the output response to the kernel so it can write while the DI scope is alive. Omitting the output is intended for standalone kernel calls that inspect the result after the scope closes.

## Run PoC App

In-memory mode (default):
```bash
dotnet run --project src/PoC.App -c Release -- --port 8080
```

PostgreSQL database mode (runs migration + repeatable seed with `--migrate`):
```bash
dotnet run --project src/PoC.App -c Release -- --port 8080 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" \
  --db-max-pool-size 32 --migrate
```

Use `--enable-worker` with PostgreSQL to process notifications. Without it, publishing still saves the event and pending notification for a later worker. The sample receiver deduplicates by event ID in memory. A durable external receiver needs to keep those IDs across restarts.

Only draft edits require author authentication. Both hosts use a random process-local signing key unless you set `LARANET_AUTH_SIGNING_KEY`. To issue sample tokens in another process, pass the same configured key to `new AuthorTokenAuthenticator(key).CreateToken(authorId)` and send the result as a Bearer token. The benchmark supplies its own temporary key. Keep these sample hosts on a trusted network. Publishing and the notification inspection endpoints, including stored delivery error messages, are open.

Test endpoints:
```bash
curl -i http://localhost:8080/health
curl -i http://localhost:8080/api/v1/users/42
curl -i -X POST http://localhost:8080/api/v1/users \
  -H "Content-Type: application/json" \
  -H "X-Correlation-Id: demo-1" \
  -d '{"name":"Alice","email":"alice@laranet.dev","role":"admin"}'
curl -i http://localhost:8080/api/v1/posts/hello-laranet
curl -i -X POST http://localhost:8080/api/v1/posts \
  -H "Content-Type: application/json" \
  -d '{"slug":"my-draft","title":"My Draft","body":"Draft content"}'
```

## Web routes

The sample app also serves browser pages ([WebRoutes.cs](src/PoC.App/Routes/WebRoutes.cs)): sign in at `/login`, an upload form at `/uploads`, and with PostgreSQL the draft pages at `/posts` (create, edit, publish). Sign in as any seeded author, for example `ada@laranet.dev`, with the demo password `password`. Only the web routes use sessions, cookies and CSRF; the JSON API under `/api/v1` and `/health` behave as before. See [Browser routes](src/LaraNet.Core/README.md#browser-routes) and the [M9 decision](docs/decisions/2026-12-14-m9-browser-foundations.md).

The posts page caches its list of published posts (M13) under a versioned key; publishing a post or editing a draft, on the pages or through the API, bumps the version after the commit, so no later page view serves the old list. `LARANET_CACHE_STORE` picks the store: `array` (default, per process), `file` (under `LARANET_CACHE_PATH`), `database` or `null`; `LARANET_SESSION_STORE=cache` keeps sessions in it. See [Cache](src/LaraNet.Core/README.md#cache) and the [M13 decision](docs/decisions/2026-12-15-m13-cache.md).

- Sessions live in PostgreSQL when a connection string is given (run `--migrate` once for the `laranet_sessions` table) and in the encrypted cookie otherwise. Choose with `--session-store cookie|database` or `LARANET_SESSION_STORE`.
- Cookie keys are in memory unless `LARANET_KEYS_DIRECTORY` names a directory, so sessions end when the process restarts.
- Static files come from `src/PoC.App/public`.
- The pages are Blade-style views in [`src/PoC.App/Views`](src/PoC.App/Views): `layouts/app` (navigation, signed-in author, flash message), components `field`, `textarea` and `flash`, the pages under `pages/`, and `errors/error` for every HTML error page. Controllers return `Views_Pages_Posts_Index.Render(request, model)`. View models are in [`ViewModels.cs`](src/PoC.App/App/Http/Views/ViewModels.cs). See [Server-rendered views](src/LaraNet.Core/README.md#server-rendered-views) and the [dialect specification](docs/views/blade-dialect.md). For a fast loop, run `dotnet watch --project src/PoC.App` (Debug): template edits show without a restart.

### Vue pages through Inertia (M11)

The same pages also exist as Vue 3 pages through [Inertia](src/LaraNet.Core/README.md#inertia), under `/inertia` (`/inertia/login`, `/inertia/uploads`, and with PostgreSQL `/inertia/posts`). They sit next to the Blade pages, which are unchanged. The Vue code is in [`src/PoC.App/resources/js`](src/PoC.App/resources/js), the controllers are in `App/Http/Controllers/Vue`, the page models are in `App/Http/InertiaPages`, and the root view is `Views/inertia/app.blade.html`. Build the front end before running the app (Node 22; on NixOS use `nix shell nixpkgs#nodejs_22`):

```bash
cd src/PoC.App
npm ci
npm run build        # public/build (client) and bootstrap/ssr/app.js (SSR)
npm run typecheck    # vue-tsc against the generated resources/js/types/inertia.generated.d.ts
```

For server-side rendering, run `node bootstrap/ssr/app.js` (port 13714) and start the app with `LARANET_INERTIA_SSR=1`. A .NET build regenerates `resources/js/types/inertia.generated.d.ts` from the page models. `scripts/run-m11-browser.sh` runs the Playwright suite in `tests/browser-m11` with and without SSR. The Laravel differential test is in [`conformance/`](conformance) (see the [M11 decision](docs/decisions/2026-12-15-m11-inertia.md)).

### Broadcasting and live props (M12)

The app runs a Reverb-compatible websocket server in its own process, on its own port. Echo in the Vue pages connects to it with the key `laranet-key` (`REVERB_APP_ID`, `REVERB_APP_KEY` and `REVERB_APP_SECRET` override the app; without a secret each process makes its own). `/inertia/live` lists the newest posts as an Inertia live prop: publishing a post sends the new list in the `PostPublished` event, so open pages change without a request. A signed-in author also sees their drafts there; saving a draft makes those pages reload them. The page shows who else is reading through the `posts.live` presence channel. The draft editor's `post` prop is live too: a save in another tab offers to load the saved version. The channel rules are in [`App/Broadcasting`](src/PoC.App/App/Broadcasting/LiveBroadcasting.cs). Only the Inertia publish and save actions broadcast; the JSON API does not. `scripts/run-m12-browser.sh` runs the two-browser Playwright suite in `tests/browser-m12`, and [`conformance/broadcast`](conformance/broadcast/README.md) holds the Reverb differential (see the [M12 decision](docs/decisions/2026-12-15-m12-broadcasting.md)).

## Validating draft requests

A typed `[FromBody]` parameter can implement `IFormRequest`. Its `Rules()` method declares Laravel validation rules (M15, see the [validation parity table](docs/validation/parity.md)), and a hand-written `Validate()` remains an escape hatch. In the [draft endpoint](src/PoC.App/App/Http/Controllers/PostController.cs), the body comes first so the generated dispatcher validates it before resolving the controller and post store. The [draft rules](src/PoC.App/App/Http/Requests/CreateDraftRequest.cs) give the same results as the hand-written checks in [`PoC.Data`](src/PoC.Data/Contracts.cs) that they replace, and `SampleRulesM15Tests` compares the two.

| Input to `POST /api/v1/posts` | HTTP response | Database behavior |
|---|---|---|
| Empty body, JSON null or malformed JSON | 400 with a generic `error` | No SQL |
| Nonempty body without a JSON media type | 415 with a generic `error` | No SQL |
| Body exceeds Kestrel's request size limit | 413 | No SQL |
| Invalid fields | 422 with an `errors` object keyed by field | No SQL |
| New draft | 201 with the post | One insert |
| Existing slug | 409 with a duplicate-slug `error` | Unique constraint rejects the insert |
| Unexpected action failure | 500 with a generic `error` and `X-Correlation-Id` | Use the ID to find the exception in server logs |

Use a nonblank title of at most 200 Unicode code points and a slug of at most 160 lowercase ASCII letters or digits separated by single hyphens. A string body is required and may be empty. Neither the title nor the body may contain a NUL character.

The generated dispatcher recognizes the common JSON and UTF-8 content types directly and delegates other values to ASP.NET Core. For typed form objects with generated JSON metadata, it can check for incomplete input before deserialization when Kestrel already has the complete body in one segment and the declared size is at most 4 KiB. Large, chunked and fragmented requests still use streaming deserialization. Kestrel’s request size limit still applies.

## Run Benchmarks

### BenchmarkDotNet Microbenchmarks
```bash
dotnet run --project benchmarks/LaraNet.Benchmarks -c Release -- --filter "*"
```

### Sustained HTTP Load & GC Diagnostics (LaraNet vs Minimal API Baseline)
```bash
dotnet build LaraNet.PoC.sln -c Release -m:1

# In-memory controls (add --reverse-order to start Minimal API first)
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  64 3 8

# PostgreSQL database scenarios (lookup hit, lookup miss 404, draft create)
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  32 3 8 --suite db --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" --db-max-pool-size 32
```

### M2 validation comparison

Use `--suite validation` for four separate POST workloads. Each host runs a valid draft insert (201, one SQL command), invalid fields (422), a truncated JSON object (400) and a closed object with invalid syntax (400). All rejections must execute zero commands. Before warmup the runner checks the error JSON, media types, empty and null input, type mismatches and trailing data. It reads back a draft and races two creates for the same slug. Only one may succeed.

The progress lines include collection counts by generation and total server GC pause time during each measurement. The pause total covers all generations. Compare it with the duration of the run and review P99 separately.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite validation --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test" --db-max-pool-size 32
```

### M3 data-access comparison

The M3 routes require PostgreSQL. Without a connection string the sample keeps its in-memory lookup and draft creation routes and returns 404 for the database-only routes. The [balanced retest](docs/decisions/2026-12-13-m3-data-access.md#independent-review-and-balanced-retest) compares the optional package with direct EF Core. Start helper transactions with no pending edits on the scoped context. Save any tracked writes inside the callback. A rollback clears the tracker.

Use `--suite data` to compare `PoC.App --data-mode helper` (`LaraNet.Data`) against `PoC.App --data-mode direct` (plain EF Core) across published lookup hit (200), draft/unknown miss (404), author-joined pagination (`pageSize=20`, 2 SQL queries), and transactional publish + event creation (5 Npgsql commands including `BEGIN`/`COMMIT`, bulk-seeded via binary `COPY`).

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite data --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test" --db-max-pool-size 32
```

Replace the three numeric arguments with `--validate-only` to check the HTTP payloads, status codes and middleware headers on both servers without running load. These checks also run before warmup in a normal comparison. Run `--suite data` for M3 separately from `--suite all`, which compares the controls, M1 and M2 with Minimal API. The runner verifies process identity, mode and pool settings before writes and checks matching publish events after measurement. Errors during warmup or measurement invalidate a run.

The DB table reports mean Npgsql command duration and estimated connection queue time per HTTP request. The tracker integrates pending requests over time, including overlapping waits. `Other/Req` also includes the client, transport and scheduling. The runner rejects a measurement with a command count different from the scenario’s expected count, connection timeouts or requests still queued after draining. Use `--reverse-order` to alternate which host runs first.

### M3 comparison with Minimal API

Run from `LaraNet.PoC` with the [local test database](#build--test) available. The [comparison driver](benchmarks/Compare.cs) uses .NET 10 and reads `LARANET_TEST_CONNECTION_STRING` or defaults to `laranet_test` on localhost. Use a new or empty output directory. Reserve ports 18080–18082.

```bash
dotnet build LaraNet.PoC.sln -c Release
dotnet run --file benchmarks/Compare.cs -- BenchmarkDotNet.Artifacts/comparison
```

This runs the four M3 workloads in sequence on each host. Each host runs first, second and third once per load. There are three rotations at 16 workers and three at 32, with a pool of 32, 3 seconds of warmup and 8 seconds of measurement per workload. Allow about 17 minutes on the original test machine. Each rotation writes a text log ending in a `COMPARISON_JSON` line. The driver also writes `summary.md` with paired ratios and allocation deltas against Minimal API. To recalculate from existing logs without starting servers, append `--summarize` to the driver command.

Read the [M3 results](docs/decisions/2026-12-13-m3-data-access.md#comparison-with-minimal-api) or regenerate the [comparison table](docs/evidence/m3-comparison/summary.md) from the six original logs without starting either application.

```bash
dotnet run --file benchmarks/Compare.cs -- docs/evidence/m3-comparison --summarize
```

For a closer look at host order, use the same build and machine and append `--balance 16` or `--balance 32` to the driver command. This reuses the three original logs at that load, runs the three reversed orders and writes a separate six-order report. Use `--summarize` with that flag to recalculate without load. These commands print the committed retests.

```bash
dotnet run --file benchmarks/Compare.cs -- docs/evidence/m3-comparison --balance 16 --summarize
dotnet run --file benchmarks/Compare.cs -- docs/evidence/m3-comparison --balance 32 --summarize
```

For a single preflight without load, use the runner directly. Replace `--validate-only` with `16 3 8` for one measured rotation. Rotation 0 starts Minimal API, rotation 1 starts direct EF in LaraNet and rotation 2 starts the helper. `--reverse-order` reverses the chosen sequence. The reference stays Minimal API.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  --suite comparison --rotation 0 --validate-only --db-max-pool-size 1 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test"
```

### M4 access policies & isolation

Use `--suite policy` to compare LaraNet (`PUT /api/v1/posts/{slug}` behind `CorrelationIdMiddleware`, `AuthorAuthenticationMiddleware`, `UpdateDraftRequest`, and `DraftEditPolicy`) against Minimal API across four workloads: owner draft edits interleaved across multiple authors on reused connections (200, 2 SQL commands), other-author denials (403, 1 SQL read), anonymous denials (401, 0 SQL), and missing posts (404, 1 SQL read). Preflight verifies all permission cases, zero writes on denied paths, and a 40-request interleaved keep-alive isolation check.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite policy --db-max-pool-size 32 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test"
```

### M5 publish & notify

Use `--suite notify` to compare LaraNet against Minimal API with `--enable-worker` active on both hosts across two PostgreSQL workloads: transactional publish + outbox enqueue with live background `PublicationNotificationWorker` draining (`POST /api/v1/posts/{slug}/publish`, verifying 100% drain to `delivered` and zero duplicate visible effects after each run), and notification inspection (`GET /api/v1/notifications?status=delivered&limit=20`). Preflight validates transactional outbox creation, worker delivery, and status/eventId inspection on both hosts.

For a regression check, add `--max-notify-backlog 1024` to a measured notify run. It fails if more than 1,024 committed events have yet to reach the receiver just after HTTP load stops, even if all of them arrive later. The threshold is optional and specific to the workload.

The worker claims up to 128 notifications at once. All items in a batch share a 30-second lease. When integrating a slower receiver, reduce `NotificationWorkerOptions.BatchSize` or increase `LeaseDuration` to cover the time to deliver and acknowledge the whole batch.

The HTTP table stops timing when responses finish. For publishing, the runner also reports the receiver count just after HTTP load, the remaining backlog, and deliveries per second from load start through confirmed database drain. The final check joins each notification to its post and event and verifies the published content and timestamps.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite notify --db-max-pool-size 32 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test"
```

### M6 issue tracker from packages

The samples reference `LaraNet.Core` from `artifacts/packages`, never from the source tree. `samples/nuget.config` takes `LaraNet.*` only from that folder and restores into `samples/.packages`. Pack first; the script clears cached copies of the version it packs.

```bash
scripts/pack-local.sh
dotnet build samples/IssueTracker.LaraNet -c Release
dotnet build samples/IssueTracker.MinimalApi -c Release
dotnet samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll --port 5080 &
python3 samples/contract_check.py http://127.0.0.1:5080   # needs a freshly started app
```

`--suite issues` compares the two issue trackers across six scenarios (list, show, invalid create 422, non-owner update 403, owner update, create 201). Each host runs in its own process with an in-memory store; the runner reads allocations and GC counts from `/_diagnostics/gc`, which the samples expose only when the runner sets `ISSUES_BENCH_DIAGNOSTICS=1`. `scripts/run-m6-benchmarks.sh` runs six issue pairs (three reversed), six in-memory control pairs (three reversed) and two policy pairs, and writes the output to `docs/evidence/m6/`. `scripts/run-m61-benchmarks.sh` runs the same set and writes to `docs/evidence/m6.1/`. `scripts/run-m62-benchmarks.sh` runs it with three policy pairs and writes to `docs/evidence/m6.2/`. Summarize with `python3 benchmarks/summarize_pairs.py docs/evidence/m6.2/issues-*.txt`.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll \
  samples/IssueTracker.MinimalApi/bin/Release/net10.0/IssueTracker.MinimalApi.dll \
  64 3 8 --suite issues
```

To try the template without changing your machine's template list, install it into a custom hive:

```bash
dotnet new install artifacts/packages/LaraNet.Templates.0.4.0-local.nupkg --debug:custom-hive /tmp/laranet-hive
dotnet new laranet-api -n MyApi --feed "$PWD/artifacts/packages" --debug:custom-hive /tmp/laranet-hive
```

## M7 mixed workload and hosting experiment

The [pilot decision](docs/decisions/2026-12-14-m7-pilot.md) compares raw Kestrel, the same publishing app under ASP.NET Core, and Minimal API. It chose raw Kestrel for a limited pilot. `PoC.App` retains raw hosting by default. Pass `--aspnet-host` to try the adapter with the same application options. For example, `dotnet run -c Release --project src/PoC.App -- --aspnet-host --port 8080` runs the in-memory sample. Both hosts listen on all interfaces. Use a trusted network.

For the benchmark, build the Release solution first. The runner needs PostgreSQL, a role that can create schemas, port 18083 and POSIX signals. It creates and drops its own isolated schemas. The benchmark-only receiver adds a 5 ms delay and persists event IDs in PostgreSQL. The 30-minute runs induce one full collection per minute to measure retained memory. They end by holding a delivery and a read through shutdown and checking recovery. Each run takes about 31 minutes including warmup and lease expiry.

```bash
export M7_OUTPUT="$PWD/artifacts/m7"
scripts/run-m7.sh pairs
M7_PAIR_SECONDS=90 M7_OUTPUT="$PWD/artifacts/m7/retest" scripts/run-m7.sh pairs
scripts/run-m7.sh soak
scripts/run-m7.sh adapter
python3 benchmarks/summarize_mixed.py "$M7_OUTPUT"
python3 benchmarks/summarize_mixed.py "$M7_OUTPUT/retest"
```

## Inspect Roslyn-Generated Code

To see what the generated code does for each route (middleware order, user requirement, `[Can]` checks, binders and the registered class and lifetime of each service) without reading it, run an application with `--routes`, for example `dotnet run -c Release --project samples/IssueTracker.LaraNet -- --routes`. See "Listing routes" in `src/LaraNet.Core/README.md`.

After building `PoC.App`, inspect the compile-time generated dispatchers and route registry at:
`src/PoC.App/obj/Generated/LaraNet.Generators/LaraNet.Generators.RouteDispatcherGenerator/GeneratedRouteRegistry.g.cs`
