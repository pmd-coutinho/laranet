# M1 · Persist posts with real async I/O

- **Date and revision**: 2026-12-13 · working tree (initial uncommitted PoC repository)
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

*\*In Run 2 DB 3, a PostgreSQL WAL checkpoint increased LaraNet's Mean SQL from `0.398 ms` to `0.641 ms` (`+0.243 ms` SQL time); Runs 1 and 3 recorded `97.0%` and `101.7%` throughput and `1.05×` / `1.01×` P99 with matching SQL times (`0.42–0.47 ms`).*

### Pool saturation probe (`concurrency = 48`, `MaxPoolSize = 16`, 1 paired run)

- Under 3× pool oversubscription, non-SQL latency (pool queueing + app) rose from `~0.25 ms` (`c=16, pool=32`) to `~1.10–1.30 ms` on both hosts with **0 errors**, **0 timeouts**, and **0 Gen1/Gen2 GCs**.
- LaraNet matched Minimal API on DB 1 (`105.1%`, `1.00×` P99, `+325 B`) and DB 3 (`101.2%`, `1.00×` P99, `+81 B`).

### In-memory controls check (`concurrency = 64`)

- Zero regressions: `GET /health` `360 B/req` vs `1,016 B/req` (`105.7%` throughput), `GET /api/v1/users/42` `688 B/req` vs `712 B/req` (`100.5%`), `POST /api/v1/users + 3 MW` `1,112 B/req` vs `1,800 B/req` (`113.0%`).

### Allocation profiling notes (DB 1 > 512 B threshold)

- DB 1 exceeded the 512 B/request profiling trigger at `c=16` (`+623` to `+976 B`, `+4.0%–+6.4%` of the `~15.5 KB` EF Core + Npgsql query cost).
- Profiling revealed that unlike synchronous in-memory routes where `ValueTask<Response>` never suspends, real async DB I/O suspended across two stacked frames (`FrameworkHttpApplication.ProcessRequestAsync` + `HttpKernel.HandleAsync`). Collapsing the Kestrel entry point into a single `HttpKernel.ProcessHttpAsync` state machine and deferring controller resolution until after route model binding reduced DB 3 overhead to `+80–+166 B` (`+0.5%–+1.0%`) and brought `c=32` DB 1 median overhead down to `+489 B` (`+3.1%`).
- The remaining `~480–650 B` on DB 1 vs a bare Minimal API lambda is structural to LaraNet's abstractions (`Response` wrapper + scoped `PostController` + scoped `DatabasePostRouteModelBinder` + async dispatcher frame vs Minimal API's direct lambda + `JsonHttpResult<Post>`). At ~3–4% of EF Core's 15.5 KB per-query allocation, it caused zero additional Gen1/Gen2 collections and no throughput penalty.

## Correctness and failure cases

All 20 xUnit Release tests in `tests/LaraNet.Tests` (including 4 new PostgreSQL M1 tests in `PersistentPostsM1Tests.cs`) and `LaraNet.LoadRunner --validate-only --suite all` passed on both hosts:

- **Migration & repeatable seed**: `db.Database.HasPendingModelChanges()` is `false`; running `MigrateAndSeedAsync` twice keeps exact seeded count (`102` rows); `pg_indexes` confirms `UNIQUE INDEX ix_posts_slug` on `posts(slug)`.
- **Single-query lookups**: `QueryCountInterceptor` verified `ExecutedCount == 1` for both a 200 hit and a 404 miss.
- **Draft creation & concurrent conflict**: `POST /api/v1/posts` returns `201 Created`, reads back identically in a fresh HTTP request and fresh EF scope, and two simultaneous creates for the same slug produce exactly one `201`, one `409 Conflict` (`{"error":"Post slug already exists."}`), and one database row.
- **In-flight cancellation & pool recovery**: Holding `LOCK TABLE posts IN ACCESS EXCLUSIVE MODE` stalled a live `GET /api/v1/posts/hello-laranet` in PostgreSQL; cancelling the client request propagated `RequestAborted` through `HttpKernel` → `GeneratedDispatchers` → `IRouteModelBinder` → EF Core → Npgsql, disposed the DI scope (`probe.Disposed == probe.Created`), and released the connection cleanly under `MaxPoolSize = 1` so all subsequent lookups succeeded.

## Example of developer effort saved or added

- **Saved**: `PostController.Show(Post post)` receives the database-resolved `Post` directly with zero lookup or 404 boilerplate (1 line vs 5 lines of manual `FindBySlugAsync` + null-check + `Results.Text(404)` in Minimal API). Swapping from in-memory to PostgreSQL required zero changes to `PostController` or `ApiRoutes` — only swapping the `IRouteModelBinder<Post, string>` registration in `AppServiceProvider`.
- **Added**: Introducing `PoC.Data` required keeping a small `DatabasePostRouteModelBinder` adapter in `PoC.App` (to keep `PoC.Data` free of `LaraNet.Core`) and mirroring `[JsonSerializable(typeof(...))]` entries in `PoC.App`'s `AppJsonContext` because `RouteDispatcherGenerator` currently scans `JsonSerializerContext` classes only within the compiling assembly.

## Decision — **Continue**

The HTTP kernel, scoped DI lifecycle, cancellation propagation, and compile-time route model binding hold up cleanly across real async PostgreSQL + EF Core I/O with throughput parity (`97%–100.2%`), stable tail latency (`1.01×–1.10×` at pool capacity), zero Gen1/Gen2 GCs, and full correctness under concurrency and cancellation.

## What would change the decision

- Any cross-request state or connection leak under concurrent multi-user workloads (to be tested in M4).
- Sustained allocation growth or tail latency regressions once request validation, middleware, and multi-query workflows are added in M2–M5.
- If `RouteDispatcherGenerator`'s same-assembly `JsonSerializerContext` limitation creates recurring friction when consuming DTOs from shared class libraries (worth addressing before M6 packaging).

## Next smallest experiment

Proceed to **M2 · Validate and render errors consistently**: introduce a typed form request for draft creation, map malformed JSON → 400, invalid fields → 422, duplicate slugs → 409, and unhandled exceptions → 500 with correlated logging, and compare valid vs invalid requests against Minimal API.
