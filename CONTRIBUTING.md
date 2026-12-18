# Contributing to LaraNet

How to build LaraNet, run its test services and suites, prove the Native AOT support, pack the packages and run the benchmarks. The [README](README.md) says what LaraNet is; the [guide](docs/guide/README.md) says how to use it.

## Repository layout

```text
src/                 the framework packages (LaraNet.*); LaraNet.Generators is the source generator inside LaraNet.Core
samples/Publishing/  the publishing sample (Publishing.App, Publishing.Data), used by the benchmarks and many tests
samples/IssueTracker.*  the issue tracker built from the packed packages, with a Minimal API twin and its HTTP contract
tests/LaraNet.Tests  the xUnit suite (unit, in-process and live Kestrel tests)
tests/hosts/         processes the suite starts (queue and mail workers, a websocket node)
tests/aot/           the Native AOT proofs, one small app per feature
tests/browser/       the Playwright suites (m11, m12, m17)
conformance/         differential tests against real Laravel, Inertia and Reverb apps, with their recorded answers
benchmarks/          the load runner, the Minimal API and Razor Pages baselines, microbenchmarks and summarizers
scripts/bench/       benchmark runs        scripts/browser/  the browser suites        scripts/dev/  packing, template check, AOT proofs
docs/guide/          how to use each feature            docs/parity/      Laravel parity tables
docs/decisions/      decision records                   docs/evidence/    the raw results behind them
docs/history/        finished milestone plans and the original plan
```

`LaraNet.slnx` holds the packages (except the template package, `LaraNet.Templates`), the publishing sample, the test suite and its hosts, and the main benchmarks (`LaraNet.Benchmarks`, the load runner and the two baselines). `LaraNet.Backlog.Benchmarks`, `LaraNet.Mail.Benchmarks`, `LaraNet.BroadcastSoak` and `LaraNet.Templates` are built on their own (CI builds them in a separate step), and so are the AOT proofs and the issue tracker, so the normal build needs no native toolchain and no packed packages. `global.json` pins the .NET 10 SDK (any later 10.0 feature band is accepted), and `Directory.Build.props` holds the package version and metadata every project shares; each project keeps its own compiler settings.

## Build

Install the .NET 10 SDK. From the repository root:

```bash
dotnet build LaraNet.slnx -c Release
```

Build in Release for the tests: the allocation regression test runs in Release, because Debug builds allocate async state machines even when the operation completes synchronously.

## Test services

The suite needs PostgreSQL, Redis, Mailpit and MinIO. `docker-compose.yml` starts all four on ports that do not clash with other local services:

```bash
docker compose up -d --wait
export LARANET_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=55432;Database=laranet_test;Username=postgres"
export LARANET_TEST_REDIS=127.0.0.1:16379 LARANET_REDIS=127.0.0.1:16379
export LARANET_TEST_MAILPIT_SMTP_PORT=19490 LARANET_TEST_MAILPIT_API_PORT=19491
export LARANET_TEST_MINIO_ENDPOINT=http://127.0.0.1:19800
# ...
docker compose down -v
```

Without those variables the tests use the defaults: PostgreSQL's `laranet_test` database on `127.0.0.1:5432` as the current user, Redis on `127.0.0.1:6379`, Mailpit with SMTP on `127.0.0.1:19390` and its API on `19391`, and MinIO on `http://127.0.0.1:19700` (console `19701`).

| Variable | Default | Used by |
|---|---|---|
| `LARANET_TEST_CONNECTION_STRING` | `Host=127.0.0.1;Port=5432;Database=laranet_test` | every PostgreSQL test, the AOT proofs, the browser suites |
| `LARANET_TEST_REDIS` | `127.0.0.1:6379` | the Redis cache, queue and broadcasting tests |
| `LARANET_REDIS` | `127.0.0.1:6379` | the Redis AOT proof |
| `LARANET_TEST_MAILPIT_SMTP_PORT`, `LARANET_TEST_MAILPIT_API_PORT` | `19390`, `19391` | the Mailpit tests (`MailpitM18Tests`, the worker crash and notification tests) |
| `LARANET_TEST_MINIO_ENDPOINT`, `LARANET_TEST_MINIO_KEY`, `LARANET_TEST_MINIO_SECRET` | `http://127.0.0.1:19700`, `minioadmin`, `minioadmin` | the S3 storage tests (`S3DiskMinioM20Tests`, streaming, cover image) and the Storage AOT proof |

The database must exist and the role needs permission to create schemas. Each persistence test and each benchmark host uses a new `laranet_test_<id>` schema for migrations, resets and lock checks, and drops it on disposal; an interrupted process can leave its schema behind. The suite opens many connections at once, so PostgreSQL needs `max_connections` of about 300 (the compose file sets it). The tests use Redis databases 1 to 4 (the cache store tests; 3 is also a lock database), 6 (broadcasting), 9 (queues and the Redis AOT proof), 14 (the lock that guards the flush) and 15, which they flush; keep application data out of all of them. When Redis is not reachable, every Redis test fails at once with a message that says how to start it. Mailpit must accept any SMTP credentials over plain connections (`MP_SMTP_AUTH_ACCEPT_ANY=1`, `MP_SMTP_AUTH_ALLOW_INSECURE=1`).

## Run the suites

### The test suite

Some tests drive the official Echo and Pusher clients and `vue-tsc` from the sample's Node packages. Install them once with Node 22 (on NixOS, `nix shell nixpkgs#nodejs_22`):

```bash
(cd samples/Publishing/Publishing.App && npm ci)
dotnet build LaraNet.slnx -c Release
dotnet test LaraNet.slnx -c Release --no-build
```

The tests start `node` from `PATH` (or from `LARANET_NODE`, if set), so keep Node 22 on `PATH` while `dotnet test` runs: on NixOS, run both commands inside the same `nix shell nixpkgs#nodejs_22`.

`LARANET_SKIP_NODE_TESTS=1` skips the tests that need Node. The storage tests that need MinIO carry the trait `Category=MinIO`; to run everything else without MinIO, add `--filter "Category!=MinIO"` to `dotnet test`. The full suite has about 3,700 tests and takes a few minutes.

### Native AOT proofs

Each project in `tests/aot/` is a small app that exercises one feature (views, Inertia, broadcasting, cache, the Redis cache, validation, queues, authentication, mail, storage, routing, the console, pagination, the testing helpers) and checks its own results. `scripts/dev/aot-proofs.sh` publishes each one with Native AOT for the host RID (`linux-x64` on x86_64 Linux, `osx-arm64` on Apple Silicon macOS; override with `RID=...`), fails on any trim or AOT warning, runs the binary and requires exit code 0:

```bash
scripts/dev/aot-proofs.sh                 # all of them
scripts/dev/aot-proofs.sh Mail Queue      # some of them
```

Publishing needs a native toolchain:

- **Ubuntu:** `apt-get install clang zlib1g-dev`.
- **NixOS:** run the script inside `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib -c ...`.
- **macOS:** Apple Command Line Tools (`xcode-select --install`) and Microsoft's official .NET 10 SDK (`.pkg` installer into `/usr/local/share/dotnet` or the official `osx-arm64`/`osx-x64` `.tar.gz` extracted into `~/.dotnet`). Homebrew's `dotnet@10` bottle links against Homebrew OpenSSL/Brotli and may reference symbols missing from older Command Line Tools SDKs (such as `_pipe2`), so `scripts/dev/aot-proofs.sh` automatically prefers `/usr/local/share/dotnet/dotnet` or `~/.dotnet/dotnet` when `dotnet` on `PATH` is the Homebrew bottle (override with `DOTNET=/path/to/dotnet`).

The Cache and Queue proofs use PostgreSQL, the Redis proof uses Redis, and the Storage proof uses MinIO, through the variables above.

### Browser suites

`scripts/browser/run.sh m11|m12|m17` builds the sample's front end and the app, starts it against a throwaway schema, and runs the Playwright suite in `tests/browser/<suite>` from the Playwright Docker image: `m11` drives the Inertia pages with and without SSR, `m12` the live page in several browsers at once, and `m17` the account pages with mail read from Mailpit. It needs Docker, Node 22 (from `nix shell` unless `NODE_CMD=` is set) and PostgreSQL reachable through `docker exec $PG_CONTAINER psql -U $PG_USER` (defaults `laranet-pg` and the current user). With the compose services:

```bash
LARANET_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=55432;Database=laranet_test;Username=postgres" \
PG_CONTAINER=laranet-dev-pg PG_USER=postgres MAILPIT_SMTP_PORT=19490 MAILPIT_API=http://127.0.0.1:19491 \
  scripts/browser/run.sh m11
```

The scripts pin themselves to the CPUs of the machine they were written on (`taskset -c 0-7,10-31`); set `CPU_PIN=` to run unpinned.

### Conformance runners

The `conformance/` folders record what real Laravel answers, and the test suite compares LaraNet with those recordings. Re-record them after changing a scenario. Each runner needs PHP 8.4 and Composer (on NixOS, `nix shell nixpkgs#php84 nixpkgs#php84Packages.composer`):

| Runner | Records |
|---|---|
| `conformance/run-laravel.sh` (also Node 22) | Inertia v3 responses of a pinned Laravel app (`InertiaDifferentialM11Tests`) |
| `conformance/broadcast/run.sh`, then `self-test.sh` (also Node 22) | Reverb's websocket transcript, diffed live against LaraNet's broadcasting AOT proof, and the mutation self-test of that diff |
| `conformance/m14-laravel/run-laravel.sh` | translations, pluralization and locale formatting |
| `conformance/m15-laravel/run-laravel.sh` | validation rules |
| `conformance/m17-laravel/run-laravel.sh` | hashing, encryption and password reset tokens |
| `conformance/m18-laravel/run-laravel.sh` | Markdown mail rendering and the CSS inliner |
| `conformance/m20-laravel/run-laravel.sh` | storage `hashName`, `Content-Disposition`, MIME detection, `Url` and `TemporaryUrl` |
| `conformance/m22-laravel/run-laravel.sh` | `.env` parsing and `env()`, the config repository, signatures and input, tables, progress bars and components, cron run dates, schedule frequencies and `schedule:list`, `route:list`, `key:generate`, `down`/`up` |
| `conformance/m24-laravel/run-laravel.sh` (Composer also installs PHPUnit, for the assertion messages) | `Crypt` payloads both ways (LaraNet's payloads are in `recorded/laranet.json`; regenerate them with `LARANET_M24_RECORD=1` and the Crypt conformance tests), PHP `serialize`, the gate and policy case table, the HTTP fake, retry, throw and pool semantics, the exception handler's JSON, `abort()` and an `e()` corpus |
| `conformance/m25-laravel/run-laravel.sh` | `TrimStrings` and `ConvertEmptyStringsToNull` (with `Str::trim`'s whitespace set), `TrustProxies` and `TrustHosts` on forged and forwarded headers, `ValidatePostSize`, `SetCacheHeaders` and ETags, `HandleCors` on seven configurations, middleware names, groups and priority sorting, session flash data across requests, `Context` and its job payload, log records and Monolog's line format |

After a run, `git status conformance/` shows whether Laravel's answers changed.

### The issue tracker and its contract

The issue tracker in `samples/` is built from packed packages, never from the source tree, as an outside developer would build it. `samples/nuget.config` takes `LaraNet.*` only from `artifacts/packages` and restores into `samples/.packages`.

```bash
scripts/dev/pack-local.sh
dotnet build samples/IssueTracker.LaraNet -c Release
dotnet samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll --port 5080 &
python3 samples/contract_check.py http://127.0.0.1:5080   # needs a freshly started app
```

## Packages and the template

`scripts/dev/pack-local.sh [version]` packs LaraNet.Core (with the source generator), LaraNet.Data and the `laranet-api` template into `artifacts/packages` (default version 0.4.0-local, which must match the template's `laranetVersion`). NuGet caches packages by id and version, so the script clears cached copies of the version it packs. `scripts/dev/check-template.sh` packs into a scratch NuGet home, installs the template into an isolated hive, creates an app with it and checks that `--routes` lists `GET /health`.

To try the template without changing your machine's template list, install it into a custom hive:

```bash
dotnet new install artifacts/packages/LaraNet.Templates.0.4.0-local.nupkg --debug:custom-hive /tmp/laranet-hive
dotnet new laranet-api -n MyApi --feed "$PWD/artifacts/packages" --debug:custom-hive /tmp/laranet-hive
```

## Continuous integration

`.github/workflows/ci.yml` runs on every push to `main` and every pull request: the Release build and the full suite against the compose services, each AOT proof in its own job, and `git diff --check` on the pushed changes. `.github/workflows/browser.yml` runs the three browser suites nightly and on demand. `.github/workflows/secret-scan.yml` runs gitleaks over the whole history with `.gitleaks.toml`; a test value that looks like a secret goes into that file's allowlist, by exact path and value, with the reason it is safe.

## Decisions and evidence

Each milestone ends with a [decision record](docs/decisions/) (the template is in the [ROADMAP](ROADMAP.md#decision-record)) that cites its raw results in [docs/evidence](docs/evidence/README.md). Benchmarks follow the ROADMAP's [comparison rules](ROADMAP.md#comparison-rules). Finished milestone plans move to [docs/history](docs/history/).

## Benchmarks

The benchmarks compare LaraNet with ASP.NET Core Minimal API (and, for pages, Razor Pages) on the same machine, database and workload. Run them on a quiet machine, one at a time, and follow the [comparison rules](ROADMAP.md#comparison-rules). The scripts in `scripts/bench/` run the paired sets each decision record reports and write the logs to `docs/evidence/<milestone>`; `scripts/bench/run-pairs.sh <evidence folder> <policy pairs> [all|issues|inmemory|policy]` replaced the per-milestone M6 scripts (M6: `m6 2`, M6.1: `m6.1 2`, M6.2: `m6.2 3`).

For a short smoke run of one benchmark, use the runner's `--validate-only` instead of the three numeric arguments, or short warmup and measurement times such as `16 1 2`.

### BenchmarkDotNet Microbenchmarks
```bash
dotnet run --project benchmarks/LaraNet.Benchmarks -c Release -- --filter "*"
```

### Sustained HTTP Load & GC Diagnostics (LaraNet vs Minimal API Baseline)
```bash
dotnet build LaraNet.slnx -c Release -m:1

# In-memory controls (add --reverse-order to start Minimal API first)
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  64 3 8

# PostgreSQL database scenarios (lookup hit, lookup miss 404, draft create)
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  32 3 8 --suite db --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" --db-max-pool-size 32
```

### M2 validation comparison

Use `--suite validation` for four separate POST workloads. Each host runs a valid draft insert (201, one SQL command), invalid fields (422), a truncated JSON object (400) and a closed object with invalid syntax (400). All rejections must execute zero commands. Before warmup the runner checks the error JSON, media types, empty and null input, type mismatches and trailing data. It reads back a draft and races two creates for the same slug. Only one may succeed.

The progress lines include collection counts by generation and total server GC pause time during each measurement. The pause total covers all generations. Compare it with the duration of the run and review P99 separately.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite validation --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test" --db-max-pool-size 32
```

### M3 data-access comparison

The M3 routes require PostgreSQL. Without a connection string the sample keeps its in-memory lookup and draft creation routes and returns 404 for the database-only routes. The [balanced retest](docs/decisions/2026-12-13-m3-data-access.md#independent-review-and-balanced-retest) compares the optional package with direct EF Core. Start helper transactions with no pending edits on the scoped context. Save any tracked writes inside the callback. A rollback clears the tracker.

Use `--suite data` to compare `Publishing.App --data-mode helper` (`LaraNet.Data`) against `Publishing.App --data-mode direct` (plain EF Core) across published lookup hit (200), draft/unknown miss (404), author-joined pagination (`pageSize=20`, 2 SQL queries), and transactional publish + event creation (5 Npgsql commands including `BEGIN`/`COMMIT`, bulk-seeded via binary `COPY`).

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite data --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test" --db-max-pool-size 32
```

Replace the three numeric arguments with `--validate-only` to check the HTTP payloads, status codes and middleware headers on both servers without running load. These checks also run before warmup in a normal comparison. Run `--suite data` for M3 separately from `--suite all`, which compares the controls, M1 and M2 with Minimal API. The runner verifies process identity, mode and pool settings before writes and checks matching publish events after measurement. Errors during warmup or measurement invalidate a run.

The DB table reports mean Npgsql command duration and estimated connection queue time per HTTP request. The tracker integrates pending requests over time, including overlapping waits. `Other/Req` also includes the client, transport and scheduling. The runner rejects a measurement with a command count different from the scenario’s expected count, connection timeouts or requests still queued after draining. Use `--reverse-order` to alternate which host runs first.

### M3 comparison with Minimal API

Run from the repository root with the [test database](#test-services) available. The [comparison driver](benchmarks/Compare.cs) uses .NET 10 and reads `LARANET_TEST_CONNECTION_STRING` or defaults to `laranet_test` on localhost. Use a new or empty output directory. Reserve ports 18080–18082.

```bash
dotnet build LaraNet.slnx -c Release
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
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  --suite comparison --rotation 0 --validate-only --db-max-pool-size 1 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test"
```

### M4 access policies & isolation

Use `--suite policy` to compare LaraNet (`PUT /api/v1/posts/{slug}` behind `CorrelationIdMiddleware`, `AuthorAuthenticationMiddleware`, `UpdateDraftRequest`, and `DraftEditPolicy`) against Minimal API across four workloads: owner draft edits interleaved across multiple authors on reused connections (200, 2 SQL commands), other-author denials (403, 1 SQL read), anonymous denials (401, 0 SQL), and missing posts (404, 1 SQL read). Preflight verifies all permission cases, zero writes on denied paths, and a 40-request interleaved keep-alive isolation check.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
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
  samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  16 3 8 --suite notify --db-max-pool-size 32 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test"
```

### M6 issue tracker from packages

The samples reference `LaraNet.Core` from `artifacts/packages`, never from the source tree. `samples/nuget.config` takes `LaraNet.*` only from that folder and restores into `samples/.packages`. Pack first; the script clears cached copies of the version it packs.

```bash
scripts/dev/pack-local.sh
dotnet build samples/IssueTracker.LaraNet -c Release
dotnet build samples/IssueTracker.MinimalApi -c Release
dotnet samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll --port 5080 &
python3 samples/contract_check.py http://127.0.0.1:5080   # needs a freshly started app
```

`--suite issues` compares the two issue trackers across six scenarios (list, show, invalid create 422, non-owner update 403, owner update, create 201). Each host runs in its own process with an in-memory store; the runner reads allocations and GC counts from `/_diagnostics/gc`, which the samples expose only when the runner sets `ISSUES_BENCH_DIAGNOSTICS=1`. `scripts/bench/run-pairs.sh m6 2` runs six issue pairs (three reversed), six in-memory control pairs (three reversed) and two policy pairs, and writes the output to `docs/evidence/m6/`. `scripts/bench/run-pairs.sh m6.1 2` runs the same set and writes to `docs/evidence/m6.1/`. `scripts/bench/run-pairs.sh m6.2 3` runs it with three policy pairs and writes to `docs/evidence/m6.2/`. Summarize with `python3 benchmarks/summarize_pairs.py docs/evidence/m6.2/issues-*.txt`.

```bash
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll \
  samples/IssueTracker.MinimalApi/bin/Release/net10.0/IssueTracker.MinimalApi.dll \
  64 3 8 --suite issues
```

### M7 mixed workload and hosting experiment

The [pilot decision](docs/decisions/2026-12-14-m7-pilot.md) compares raw Kestrel, the same publishing app under ASP.NET Core, and Minimal API. It chose raw Kestrel for a limited pilot. `Publishing.App` retains raw hosting by default. Pass `--aspnet-host` to try the adapter with the same application options. For example, `dotnet run -c Release --project samples/Publishing/Publishing.App -- --aspnet-host --port 8080` runs the in-memory sample. Both hosts listen on all interfaces. Use a trusted network.

For the benchmark, build the Release solution first. The runner needs PostgreSQL, a role that can create schemas, port 18083 and POSIX signals. It creates and drops its own isolated schemas. The benchmark-only receiver adds a 5 ms delay and persists event IDs in PostgreSQL. The 30-minute runs induce one full collection per minute to measure retained memory. They end by holding a delivery and a read through shutdown and checking recovery. Each run takes about 31 minutes including warmup and lease expiry.

```bash
export M7_OUTPUT="$PWD/artifacts/m7"
scripts/bench/run-m7.sh pairs
M7_PAIR_SECONDS=90 M7_OUTPUT="$PWD/artifacts/m7/retest" scripts/bench/run-m7.sh pairs
scripts/bench/run-m7.sh soak
scripts/bench/run-m7.sh adapter
python3 benchmarks/summarize_mixed.py "$M7_OUTPUT"
python3 benchmarks/summarize_mixed.py "$M7_OUTPUT/retest"
```

## Inspect the generated code

To see what the generated code does for each route (middleware order, user requirement, `[Can]` checks, binders and the registered class and lifetime of each service) without reading it, run an application with `route:list -vv`, for example `dotnet run -c Release --project samples/IssueTracker.LaraNet -- route:list -vv`. See [Listing routes](docs/guide/routing.md#listing-routes).

After building `Publishing.App`, inspect the compile-time generated dispatchers and route registry at:
`samples/Publishing/Publishing.App/obj/Generated/LaraNet.Generators/LaraNet.Generators.RouteDispatcherGenerator/GeneratedRouteRegistry.g.cs`
