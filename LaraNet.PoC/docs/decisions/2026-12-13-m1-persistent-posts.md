# M1 · Persist posts with real async I/O

**Status · Retest before accepting M1.** The original DB 2 median P99 at 16 workers exceeded the target. Queue telemetry was also broken. The tables and linked runs below are historical. The [follow-up](#follow-up-and-retest) describes what changed.

- **Date and revision**: 2026-12-13 · original evidence archived in `bd1c686`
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

## Results by scenario, including range across runs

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

All three had zero reported errors, timeouts and Gen1/Gen2 collections. DB 2 needs a repeat. One pair cannot establish a recurring regression.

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

`PostController.Show(Post post)` receives a resolved post and a missing post short-circuits to 404. One [binder](../../src/PoC.App/App/Services/PostRouteModelBinder.cs) now supports either store. Shared DTOs still need local JSON metadata for generated body binding because the generator discovers contexts in the compiling assembly.

## Follow-up and retest

- **Connection metrics.** With Npgsql 10.0.4 a forced ~150 ms pool wait produced zero reported waits and −1 pending. The driver emitted signed pending-request changes and no wait-duration histogram. The tracker now integrates queue depth over time per pool, counts entries and reports time per request. DI now owns the data source and tracker lifetimes.
- **Allocation probe.** In an isolated warmed Release check, resolving a scoped store, binder and controller in a fresh scope cost 904 B. Changing only the two stateless adapters to transient reduced this to 544 B. The store and DbContext remain scoped. These figures exclude HTTP and SQL. Both hosts now avoid a redundant async wrapper on reads. Generated missing-model responses share a frozen 404.
- **Verification.** The Release suite passed 23 tests. Both hosts passed validation with a one-connection pool. A one-second smoke check with four workers and one connection measured nonzero queue time on all six paths, one command per request and zero errors. The smoke check only verifies instrumentation.

## Decision — **Revise and retest**

The original throughput medians met the target. DB 2 at 16 workers reached 1.15× median P99 against a 1.10× limit. DB 1 at 32 workers was on the rounded boundary. The original measurements do not establish that queueing caused either result. Keep the architecture and repeat before closing M1.

## What would change the decision

- Any cross-request state or connection leak under concurrent multi-user workloads (to be tested in M4).
- Sustained allocation growth or tail latency regressions once request validation, middleware, and multi-query workflows are added in M2–M5.
- If `RouteDispatcherGenerator`'s same-assembly `JsonSerializerContext` limitation creates recurring friction when consuming DTOs from shared class libraries (worth addressing before M6 packaging).

## Next smallest experiment

Repeat the commands above for three paired runs at each load level, alternating host order. Save new evidence separately. Check DB 1 allocation deltas, DB 2 median P99 and the command and queue contributions on both hosts. If DB 2 still misses, isolate the 404 path with a matched non-database miss before changing the router or serializer. Keep M2 validation work separate from the comparison.
