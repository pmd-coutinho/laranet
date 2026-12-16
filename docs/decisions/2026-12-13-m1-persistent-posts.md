# M1 · Persist posts with real async I/O

**Status · PASS on retest, 2026-12-13.** All nine workload and concurrency combinations met the agreed targets. See the [retest results](#retest-results) for the comparison after the pool diagnostics fix. The original measurements below explain why we repeated M1.

- **Date and revision**: 2026-12-13 · original evidence archived in `87abd39`
- **Question and alternative tested**: Does the LaraNet HTTP kernel (`FrameworkHttpApplication`, `HttpKernel`, `RadixRouter`, and Roslyn-generated `IRouteModelBinder<Post, string>` dispatchers) hold up across real asynchronous PostgreSQL + EF Core I/O compared against ASP.NET Core Minimal APIs (`MinimalApi.Baseline`) sharing the exact same schema, provider, unique index, connection pool limits, data-access code (`PoC.Data`), and JSON contract?
- **Pass criteria agreed before the run** (from [ROADMAP.md](../../ROADMAP.md)):
  - Matching payloads, headers, status codes, and side effects across both hosts; zero unexpected errors.
  - Exactly 1 SQL query per post lookup (both 200 hit and 404 miss).
  - Draft creation returns 201, reads back in a fresh scope, and two simultaneous creates for the same slug yield one 201, one 409, and one database row.
  - Cancelling an in-flight lookup releases the DI scope and returns the pooled connection so subsequent requests succeed (verified down to `MaxPoolSize=1`).
  - Paired Release benchmarks (3 runs per load level, alternating host order): median LaraNet/Minimal API throughput ≥ 90%, median P99 ≤ 1.10×, and allocations profiled if overhead exceeds 10% or 512 B/request.

## Environment, commands and evidence links

- **Machine**: Apple M1 Pro (10 cores), macOS (Darwin 27.2.0, `osx-arm64`)
- **Runtime / SDK**: .NET SDK `10.0.405`, Runtime `.NET 10.0.16`, Release build, Server GC enabled on both hosts
- **Database**: PostgreSQL `17.12` (Homebrew, `127.0.0.1:5432`, `max_connections = 100`), EF Core / `Npgsql.EntityFrameworkCore.PostgreSQL` `10.0.4`, `AddDbContextPool` over shared `NpgsqlDataSource`, `MaxPoolSize = 32` (and `16` for saturation probe)
- **Commands**:
  ```bash
  dotnet build LaraNet.PoC.sln -c Release -m:1
  dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build

  # Below pool capacity (3 paired runs, alternating --reverse-order)
  dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
    src/PoC.App/bin/Release/net10.0/PoC.App.dll \
    benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
    16 3 8 --suite db --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" --db-max-pool-size 32

  # Near pool capacity (3 paired runs, alternating --reverse-order)
  dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
    src/PoC.App/bin/Release/net10.0/PoC.App.dll \
    benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
    32 3 8 --suite db --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" --db-max-pool-size 32

  # Pool saturation probe (3x oversubscription: 48 workers / 16 connections)
  dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
    src/PoC.App/bin/Release/net10.0/PoC.App.dll \
    benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
    48 2 5 --suite db --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" --db-max-pool-size 16
  ```
- **Raw evidence files**:
  - Below pool capacity (`c=16, pool=32`): [run 1](../evidence/m1/db-c16-pool32-run1.txt), [run 2 (reverse order)](../evidence/m1/db-c16-pool32-run2-rev.txt), [run 3](../evidence/m1/db-c16-pool32-run3.txt)
  - Near pool capacity (`c=32, pool=32`): [run 1](../evidence/m1/db-c32-pool32-run1.txt), [run 2 (reverse order)](../evidence/m1/db-c32-pool32-run2-rev.txt), [run 3](../evidence/m1/db-c32-pool32-run3.txt)
  - Pool saturation probe (`c=48, pool=16`): [saturation run](../evidence/m1/db-c48-pool16-saturation.txt)
  - In-memory controls check (`c=64`): [controls run](../evidence/m1/inmemory-controls-run1.txt)

## Original results before the pool diagnostics fix

The historical “Mean SQL” column measures Npgsql command duration. The archived “Pool Waits” and “Mean Pool Wait” values are unavailable despite being printed as zero. “Est App” includes queueing and client overhead, so it cannot isolate the kernel.

### Near connection-pool capacity (`concurrency = 32`, `MaxPoolSize = 32`, 3 paired runs)

| Scenario | Throughput Lara/Ref (median · range) | P99 Ratio (median · range) | Alloc Delta (median · range) | Cmds/Req | Mean SQL (ms) | GC G1/G2 | Errors |
|---|---|---|---|---:|---:|---|---:|
| DB 1 (`GET /api/v1/posts/{slug}` hit) | **97.5%** (94.3%–100.9%) | **1.10×** (1.00×–1.11×) | **+489 B / +3.1%** (+478 to +568 B) | 1.00 | 0.38–0.43 | 0/0 | 0 |
| DB 2 (`GET /api/v1/posts/{slug}` miss 404) | **99.9%** (90.9%–100.8%) | **1.05×** (0.96×–1.27×) | **−289 B / −1.9%** (−362 to −232 B) | 1.00 | 0.36–0.43 | 0/0 | 0 |
| DB 3 (`POST /api/v1/posts` draft create) | **99.5%** (89.4%–103.1%) | **1.01×** (0.99×–1.04×) | **+116 B / +0.7%** (+82 to +116 B) | 1.00 | 0.79–0.90 | 0/0 | 0 |

### Below connection-pool capacity (`concurrency = 16`, `MaxPoolSize = 32`, 3 paired runs)

| Scenario | Throughput Lara/Ref (median · range) | P99 Ratio (median · range) | Alloc Delta (median · range) | Cmds/Req | Mean SQL (ms) | GC G1/G2 | Errors |
|---|---|---|---|---:|---:|---|---:|
| DB 1 (`GET /api/v1/posts/{slug}` hit) | **100.2%** (96.8%–101.3%) | **1.09×** (0.95×–1.13×) | **+732 B / +4.8%** (+623 to +976 B) | 1.00 | 0.19–0.20 | 0/0 | 0 |
| DB 2 (`GET /api/v1/posts/{slug}` miss 404) | **98.1%** (95.7%–100.7%) | **1.15×** (1.00×–1.15×) | **−71 B / −0.5%** (−244 to +173 B) | 1.00 | 0.18–0.20 | 0/0 | 0 |
| DB 3 (`POST /api/v1/posts` draft create) | **97.0%** (67.1%*–101.7%) | **1.05×** (1.01×–2.97×*) | **+124 B / +0.7%** (+80 to +166 B) | 1.00 | 0.40–0.64* | 0/0 | 0 |

Run 2 DB 3 recorded mean command durations of 0.641 ms for LaraNet and 0.398 ms for Minimal API. The evidence contains no PostgreSQL checkpoint trace. The cause of the outlier remains open.

### Pool saturation probe (`concurrency = 48`, `MaxPoolSize = 16`, 1 paired run)

| Scenario | Throughput Lara/Ref | P99 Lara/Ref | Allocation delta |
|---|---:|---:|---:|
| DB 1 hit | 105.1% | 1.00× | +325 B |
| DB 2 miss | **78.8%** | **1.71×** | −389 B |
| DB 3 create | 101.2% | 1.00× | +81 B |

All three had zero reported errors, timeouts and Gen1/Gen2 collections. The single DB 2 outlier prompted the three-pair retest.

### In-memory controls check (`concurrency = 64`)

- Zero regressions: `GET /health` `360 B/req` vs `1,016 B/req` (`105.7%` throughput), `GET /api/v1/users/42` `688 B/req` vs `712 B/req` (`100.5%`), `POST /api/v1/users + 3 MW` `1,112 B/req` vs `1,800 B/req` (`113.0%`).

### Allocation profiling notes (DB 1 > 512 B threshold)

DB 1 exceeded the profiling threshold in all three pairs at 16 workers and in one pair at 32 workers. The reported ~15.5 KB/request covers the server process, including HTTP, application and data access. The paired results alone cannot assign this cost to EF Core or to framework abstractions.

## Correctness and failure cases

All 20 xUnit Release tests in `tests/LaraNet.Tests` (including 4 new PostgreSQL M1 tests in `PersistentPostsM1Tests.cs`) and `LaraNet.LoadRunner --validate-only --suite all` passed on both hosts:

- **Migration & repeatable seed**: `db.Database.HasPendingModelChanges()` is `false`; running `MigrateAndSeedAsync` twice keeps exact seeded count (`102` rows); `pg_indexes` confirms `UNIQUE INDEX ix_posts_slug` on `posts(slug)`.
- **Single-query lookups**: `QueryCountInterceptor` verified `ExecutedCount == 1` for both a 200 hit and a 404 miss.
- **Draft creation & concurrent conflict**: `POST /api/v1/posts` returns `201 Created`, reads back identically in a fresh HTTP request and fresh EF scope, and two simultaneous creates for the same slug produce exactly one `201`, one `409 Conflict` (`{"error":"Post slug already exists."}`), and one database row.
- **In-flight cancellation** – The original test checked disposal after releasing the table lock. It also passed when the binder deliberately ignored cancellation. The revised test observes PostgreSQL blocking the lookup and verifies the reader leaves the queue and the scope closes while the lock is still held.

## Example of developer effort saved or added

`PostController.Show(Post post)` receives a resolved post and a missing post short-circuits to 404. One [binder](../../samples/Publishing/Publishing.App/App/Services/PostRouteModelBinder.cs) now supports either store. Shared DTOs still need local JSON metadata for generated body binding because the generator discovers contexts in the compiling assembly.

## Changes before the retest

- **Connection metrics.** With Npgsql 10.0.4 a forced ~150 ms pool wait produced zero reported waits and −1 pending. The driver emitted signed pending-request changes and no wait-duration histogram. The tracker now integrates queue depth over time per pool, counts entries and reports time per request. DI now owns the data source and tracker lifetimes.
- **Allocation probe.** In an isolated warmed Release check, resolving a scoped store, binder and controller in a fresh scope cost 904 B. Changing only the two stateless adapters to transient reduced this to 544 B. The store and DbContext remain scoped. These figures exclude HTTP and SQL. Both hosts now avoid a redundant async wrapper on reads. Generated missing-model responses share a frozen 404.
- **Verification.** The Release suite passed 23 tests. Both hosts passed validation with a one-connection pool. A one-second smoke check with four workers and one connection measured nonzero queue time on all six paths, one command per request and zero errors. The smoke check only verifies instrumentation.

## Retest results

The retest follows the fixes in `b6ad0a4`. Each load level used three paired runs with Minimal API first in run 2. Runs used the commands above, including the shorter 2 s warmup and 5 s measurement at saturation. Each cell gives the median of paired values and the range. Throughput and P99 are LaraNet divided by Minimal API. Allocation deltas are LaraNet minus Minimal API.

| Workers / pool | Scenario | Throughput | P99 | Extra B/request |
|---|---|---:|---:|---:|
| 16 / 32 | DB 1 hit | 101.8% (97.7–103.5%) | 1.06× (0.92–1.09×) | +155 (+95 to +174) |
| 16 / 32 | DB 2 miss | 101.3% (98.5–102.6%) | 1.04× (0.91–1.08×) | -841 (-873 to -775) |
| 16 / 32 | DB 3 create | 100.4% (98.6–101.1%) | 1.01× (0.96–1.03×) | -282 (-359 to -277) |
| 32 / 32 | DB 1 hit | 100.8% (98.8–105.0%) | 1.00× (0.94–1.03×) | +181 (-205 to +455) |
| 32 / 32 | DB 2 miss | 99.5% (99.1–102.0%) | 1.06× (0.96–1.06×) | -804 (-1081 to -523) |
| 32 / 32 | DB 3 create | 97.5% (95.5–99.4%) | 0.99× (0.97–1.00×) | -240 (-279 to -239) |
| 48 / 16 | DB 1 hit | 104.5% (98.0–106.9%) | 0.94× (0.92–0.99×) | +209 (+105 to +419) |
| 48 / 16 | DB 2 miss | 101.6% (99.1–102.3%) | 0.98× (0.94–0.99×) | -716 (-719 to -605) |
| 48 / 16 | DB 3 create | 101.7% (97.0–110.3%) | 0.98× (0.95–0.99×) | -322 (-325 to -200) |

- DB 1 median overhead fell from +732 to +155 B at 16 workers and from +489 to +181 B at 32 workers. The largest individual overhead was +455 B (+3.0%).
- DB 2 median P99 at 16 workers fell from 1.15× to 1.04×. The original saturation outlier did not recur. All three saturation runs for misses were below 1.00× P99.
- Both hosts passed response checks, issued one command per request and recorded zero unexpected errors, timeouts and Gen1/Gen2 collections. Queue time was zero with 16 and 32 workers. With 48 workers, median queue time per request for hits, misses and creates was 0.374, 0.353 and 0.813 ms on LaraNet versus 0.384, 0.361 and 0.917 ms on Minimal API.

### Retest evidence

- 16 workers, pool 32 · [run 1](../evidence/m1-retest/db-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m1-retest/db-c16-pool32-run2-rev.txt) · [run 3](../evidence/m1-retest/db-c16-pool32-run3.txt)
- 32 workers, pool 32 · [run 1](../evidence/m1-retest/db-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m1-retest/db-c32-pool32-run2-rev.txt) · [run 3](../evidence/m1-retest/db-c32-pool32-run3.txt)
- 48 workers, pool 16 · [run 1](../evidence/m1-retest/db-c48-pool16-run1.txt) · [run 2 (reversed)](../evidence/m1-retest/db-c48-pool16-run2-rev.txt) · [run 3](../evidence/m1-retest/db-c48-pool16-run3.txt)

## Decision — Continue to M2

All 27 individual comparisons cleared the 90% throughput and 1.10× P99 targets and stayed below the allocation profiling thresholds. The data supports keeping generated route model binding and the existing host. Three short pairs establish feasibility for this workload. They do not establish a general throughput lead or long-term GC behavior.

## What would change the decision

- Any cross-request state or connection leak under concurrent multi-user workloads (to be tested in M4).
- Sustained allocation growth or tail latency regressions once request validation, middleware, and multi-query workflows are added in M2–M5.
- If `RouteDispatcherGenerator`'s same-assembly `JsonSerializerContext` limitation creates recurring friction when consuming DTOs from shared class libraries (worth addressing before M6 packaging).

## Next smallest experiment

Measure valid draft creation, invalid fields and malformed JSON separately on both hosts. Require one command for creation and zero for rejected input. Preserve the duplicate-slug race and verify that unexpected exceptions produce a generic 500 with a correlated server log.
