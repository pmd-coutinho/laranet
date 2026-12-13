# M3 · Decide how much of Eloquent to build

**2026-12-13 · GO for the optional EF Core helpers.** Keep direct EF Core as the default. The [balanced retest](#independent-review-and-balanced-retest) passed all eight database throughput and P99 gates. The 16-worker publish path triggered allocation profiling. Pagination and transaction handling justify keeping the package for M4. Do not start a custom ORM or restore exceptions for expected misses.

## What we tested

Does a small, optional EF Core helper package (`LaraNet.Data`) remove repeated application code across three real tasks while preserving identical SQL, query counts, transactional safety, and performance against direct EF Core inside LaraNet?

The [M3 gate](../../ROADMAP.md#m3--decide-how-much-of-eloquent-to-build) evaluates three tasks built first with direct EF Core ([DirectPublishingController.cs](../../src/PoC.App/App/Http/Controllers/DirectPublishingController.cs)) and then through `LaraNet.Data` ([HelperPublishingController.cs](../../src/PoC.App/App/Http/Controllers/HelperPublishingController.cs)) on identical routes (`--data-mode direct|helper`), schema, indexes, connection pool, and JSON contracts:

1. **Find a published post by slug** (`GET /api/v1/published-posts/{slug}`) — reusable scopes and find-or-fail/find-or-404, 1 SQL lookup, equivalent SQL, 404 for both draft and unknown slugs.
2. **Page through posts with author names** (`GET /api/v1/posts?page=&pageSize=`) — compile-time ordered pagination (`IOrderedQueryable<T>`) and projection (`ToPageAsync`), stable ordering (`created_at_utc DESC, id DESC`), constant query count (2 queries: `COUNT(*)` + `INNER JOIN authors LIMIT/OFFSET`, 1 query when empty or beyond last page) as `pageSize` grows from 5 to 20 to 50.
3. **Publish and record an event** (`POST /api/v1/posts/{slug}/publish`) — explicit transaction updating `posts` (`status = 'published'`, `published_at_utc`) and inserting a `post_events` (`post.published`) row; both persist or both roll back under injected failures, with concurrent publish races producing one 200, one 409, and one event row.

The [comparison rules](../../ROADMAP.md#comparison-rules) use the median of at least three paired Release runs at each load. The targets are throughput ≥ 90% of direct EF Core, P99 ≤ 1.10×, profile DB allocations if overhead exceeds 10% or 512 B/request, zero unexpected errors, and unchanged in-memory controls.

## Correctness before independent review

- All 60 Release tests in `tests/LaraNet.Tests` passed on three consecutive runs (zero skipped, zero failed), covering both `direct` and `helper` modes.
- **Schema & migrations.** `PublishingDbContext` added `authors`, `post_events` (unique index `ix_post_events_post_id_event_type`), `posts.author_id` (FK -> `authors`), `posts.published_at_utc`, and composite index `ix_posts_status_created_at_id`. `HasPendingModelChanges()` is `false`. Upgrading from Migration 1 with existing rows preserves FK integrity and backfills `published_at_utc` for published rows.
- **SQL & query-count equivalence.** `SqlCaptureInterceptor` verified identical normalized SQL between direct EF and `LaraNet.Data` on all three tasks: 1 SQL query for Task 1 hit/miss, constant 2 SQL queries for Task 2 across page sizes 5, 20, and 50 (zero N+1 author queries), and 1 query when empty or `page > totalPages`.
- **Pagination safety.** Adversarial review caught 32-bit `offset` overflow on large `page` parameters (e.g., `?page=999999999&pageSize=100`). Both implementations now use `long` offset math, clamp `pageSize` to `[1, 100]`, and short-circuit when `totalCount == 0 || page > totalPages`.
- **Transactions, rollback & concurrency.** Injecting failures both after `UPDATE posts` (before `INSERT post_events`) and after `INSERT post_events` (before `CommitAsync`) rolled back both writes and cleared `ChangeTracker` in both modes, verified in fresh scopes. Guarded rollback preserves the original exception (including cancellation `499`) if the connection breaks. Concurrent publish races yield one 200, one 409, and one event row; mid-transaction cancellation with `maxPoolSize = 1` returns the connection cleanly.
- **Preflight.** Both `--suite data` and `--suite all` passed `--validate-only --db-max-pool-size 1 --reverse-order`.

## Initial experiment (Revision 1: exception-based `FirstOrFailAsync` + chained scopes)

Before benchmarking, adversarial review caught a fairness bias where `HelperPublishingController` used cached static `Expression<Func<...>>` projections while `DirectPublishingController` allocated inline expressions (~1.3–2.2 KB/req). Both controllers were aligned to identical static projections before collecting Revision 1 measurements.

Revision 1 tested Laravel-style exception-based `FirstOrFailAsync` (`ModelNotFoundException` + `ModelNotFoundMiddleware`) and chained `.Apply(PostScopes.Published).Where(p => p.Slug == slug)`. Ratios are `DataPkg / Direct EF` (medians and min–max ranges across 3 runs):

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, DataPkg / Direct |
|---:|---|---:|---:|---:|---:|
| 16 | M3 1a (hit 200) | 100.2% (98.9–100.9%) | 1.103× (0.949–1.107×) | +1,335 (+1,089 to +1,372) | 16,072 / 14,737 |
| 16 | M3 1b (miss 404) | **88.5%** (87.3–89.4%) | **1.146×** (0.971–1.183×) | **+3,019 (+21.8%)** | 16,856 / 13,836 |
| 16 | M3 2 (page 20) | 99.8% (99.7–100.1%) | 1.039× (0.963–1.059×) | +313 (-32 to +440) | 37,949 / 37,532 |
| 16 | M3 3 (publish tx) | 101.0% (96.8–101.0%) | 0.959× (0.886–1.061×) | +576 (+484 to +718) | 44,274 / 43,607 |
| 32 | M3 1a (hit 200) | 100.6% (100.3–102.3%) | 0.961× (0.961–1.006×) | +1,275 (+1,057 to +1,295) | 16,142 / 14,854 |
| 32 | M3 1b (miss 404) | **88.0%** (86.4–88.9%) | **1.254×** (1.253–1.298×) | **+2,995 (+21.6%)** | 16,907 / 13,874 |
| 32 | M3 2 (page 20) | 98.7% (94.5–99.5%) | 1.069× (0.989–1.092×) | +368 (+27 to +552) | 38,114 / 37,686 |
| 32 | M3 3 (publish tx) | 99.9% (99.4–101.8%) | **1.121×** (0.991–1.189×) | +472 (+136 to +565) | 44,245 / 43,734 |

- **M3 1b missed throughput and P99 targets and triggered allocation profiling at both loads**, invariant to run order (88.0–88.5% throughput, 1.15–1.25× P99, +2,995 to +3,019 B/req, and GC pauses rising from 51–52 ms to 65.5–74.1 ms per 8 s window).
- **M3 1a hit exceeded 512 B/req** (+1,275 to +1,335 B, +8.6–9.1%) despite throwing zero exceptions.

### Isolated allocation probe

An [isolated Release probe](../evidence/m3/alloc-probe.md) (3,000 post-PGO sequential calls per read variant, 1,000 sequential publishes against PostgreSQL) measured the following differences.

- **Two chained `.Where()` nodes in EF Core** (`.Apply(Published).Where(slug)` vs one `.Where(a && b)`) cost **+1,051 B/call** inside EF Core's expression-tree and parameter-extraction pipeline. `Apply(IQueryScope<T>)` itself added **0 B** compared to two direct `.Where()` calls.
- **Exception-based 404 control flow (`FirstOrFailAsync` + `ModelNotFoundMiddleware`)** cost **+2,147 B/call** on misses (+1,184 B exception/stack trace/faulted task + +963 B async catch across middleware) and **+278 B/call** on hits (+135 B `FirstOrFailAsync` state machine + +143 B middleware).
- **`EfTransactionRunner` (capturing closure)** cost **+322 B/call** (+0.75% of a 43 KB publish). A state-passing `static` lambda overload tested **+183 B worse** (+505 B/call) because EF Core's `Where(p => p.Id == state.Post.Id)` still captures `state` while widening the async state machine; we kept the simpler capturing closure overload.

## Revision 2 results (non-throwing `FirstOrNotFoundAsync` + single-predicate lookup scope)

Revision 2 removed `ModelNotFoundException` and `ModelNotFoundMiddleware`, replaced `FirstOrFailAsync` with non-throwing `FirstOrNotFoundAsync` (returning a frozen 404 or JSON 200 directly), used a single-predicate `PublishedBySlug(slug)` extension on the hot lookup, and removed `FirstOrFailAsync` / middleware from `Publish`.

Ratios are `DataPkg / Direct EF` for `--suite data` and `LaraNet / Minimal API` for the 64-worker in-memory controls (medians and ranges across 3 paired runs):

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, DataPkg / Direct |
|---:|---|---:|---:|---:|---:|
| 16 | M3 1a (hit 200) | 99.9% (99.7–100.5%) | 1.102×* (0.911–1.124×) | +83 (-13 to +278) | 14,737 / 14,711 |
| 16 | M3 1b (miss 404) | 99.5% (98.6–99.7%) | 1.054× (0.924–1.110×) | +103 (-4 to +287) | 13,876 / 13,812 |
| 16 | M3 2 (page 20) | 99.8% (98.8–100.6%) | 1.068× (0.962–1.076×) | +133 (+122 to +472) | 37,837 / 37,571 |
| 16 | M3 3 (publish tx) | 98.5% (97.2–101.1%) | 1.018× (0.869–1.033×) | +626 (+304 to +890) | 44,098 / 43,515 |
| 32 | M3 1a (hit 200) | 98.6% (98.1–104.3%) | 1.073× (0.931–1.073×) | +2 (-80 to +58) | 14,873 / 14,902 |
| 32 | M3 1b (miss 404) | 99.3% (98.5–101.2%) | 0.972× (0.966–1.020×) | +35 (-37 to +73) | 13,910 / 13,875 |
| 32 | M3 2 (page 20) | 99.3% (99.0–101.2%) | 0.965× (0.942–1.144×) | +416 (+402 to +450) | 38,006 / 37,565 |
| 32 | M3 3 (publish tx) | 100.4% (100.2–100.4%) | 0.984× (0.847–1.066×) | +409 (+288 to +512) | 44,083 / 43,730 |
| 64 | Health (control) | 100.6% (99.9–101.7%) | 0.996× (0.993–1.012×) | -656 | 360 / 1,016 |
| 64 | User read (control) | 100.1% (99.3–100.9%) | 1.015× (1.009–1.017×) | -24 | 688 / 712 |
| 64 | User create (control) | 101.5% (100.0–102.1%) | 1.006× (1.001–1.006×) | -688 | 1,112 / 1,800 |

- **404 misses recovered completely.** M3 1b moved from 88.0–88.5% throughput and +2,995 to +3,019 B/req to **99.3–99.5% throughput**, **0.972–1.054× P99**, and **+35 to +103 B/req (+0.3–0.7%)**, with GC pauses matching direct EF (44.2–51.1 ms vs 50.9–52.5 ms).
- **\*Order-dependent 16w M3 1a P99.** At 16 workers, M3 1a P99 flipped cleanly with host order: `1.124×` (DataPkg first: 1.41 vs 1.25 ms), **`0.911×`** (Direct first: 1.26 vs 1.38 ms), and `1.102×` (DataPkg first: 1.39 vs 1.26 ms). Whichever host runs first on the first scenario sees ~1.39 ms vs ~1.26 ms. At 32 workers, M3 1a passed outright (`1.073×` P99, `+2 B/req`). The median narrowly missed the target, prompting the balanced retest below.
- **Transactional publish allocations.** M3 3 passed all thresholds at 32 workers (`100.4%`, `0.984×`, `+409 B / +0.9%`). At 16 workers it was `+626 B` median (`+1.4%`, range `+304 to +890 B`), while the earlier isolated probe measured +322 B/call for the runner. The HTTP comparison cannot attribute the rest of the difference.
- **Database and GC health.** Exact expected command counts on every run (`1.00`, `1.00`, `2.00`, `5.00` cmds/req), zero errors, zero pool waits, zero timeouts, and zero Gen2 collections across all six DB runs. In-memory controls matched M2 exactly (`360`, `688`, `1,112` B/req; 1 Gen2 on LaraNet user create in run 1 with 15.22 ms total pause vs 17.25 ms on Minimal API).

## Independent review and balanced retest

The [roadmap](../../ROADMAP.md#comparison-rules) sets a median throughput floor of 90% and a median P99 limit of 1.10×. Overhead above 512 B/request or 10% calls for profiling. The package must also preserve SQL, query counts and transactional behavior and simplify at least two tasks.

Revision 2 missed the 16-worker lookup P99 target by 0.002×. Its only reversed pair favored the helper. To separate order effects from a persistent regression, this retest used four pairs at each database load, two in each order. The controls retained three pairs. No run was discarded.

### Corrections before timing

- The in-memory host now omits the three PostgreSQL-only routes. Published lookups, pagination and publish requests on that host return 404. Existing in-memory post routes remain available.
- Both [transaction overloads](../../src/LaraNet.Data/TransactionRunner.cs) share one implementation and reject unsaved changes before opening a transaction. This prevents a callback from saving unrelated edits or a rollback from dropping them. Callbacks still call `SaveChangesAsync` for tracked writes. Rollback detaches tracked entities.
- [Tests](../../tests/LaraNet.Tests/DataAccessM3Tests.cs) exercise pending edits with automatic change detection on and off, and compare the IDs in three consecutive pages with identical creation timestamps. A unique tie-breaker remains the caller's responsibility. The two pagination queries can still observe concurrent changes.
- The [runner](../../benchmarks/LaraNet.LoadRunner/Program.cs) checks process identity, database status, selected mode and pool size before writes. It clears inherited database and mode settings, rejects warmup errors and verifies each measured publish batch against committed events and matching timestamps outside the timed window.
- Three consecutive Release runs passed all 63 tests. The data and existing HTTP suites passed preflight with one connection. In-memory preflight also passed with intentionally invalid inherited database and data-mode settings.

### Reviewed HTTP results

Each ratio is helper divided by direct EF for the database rows and LaraNet divided by Minimal API for the controls. Cells give the median and range of paired observations. With four observations the median averages the two middle values. The last column gives separate medians. A positive allocation delta means the candidate allocated more.

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, candidate / reference |
|---:|---|---:|---:|---:|---:|
| 16 | Hit | 99.35% (97.00–101.60%) | 1.0150× (0.8940–1.1730×) | +63.5 (+19.0 to +83.0) | 14,735.5 / 14,678.5 |
| 16 | Miss | 100.95% (98.70–103.70%) | 0.9800× (0.8210–1.0940×) | +32 (-3 to +106) | 13,854.5 / 13,802.5 |
| 16 | Page 20 | 99.80% (98.90–103.00%) | 0.9870× (0.9310–1.0880×) | +440.5 (+135.0 to +544.0) | 37,745 / 37,449.5 |
| 16 | Publish | 100.90% (100.00–102.00%) | 0.9290× (0.8280–0.9800×) | +522 (+102 to +594) | 44,147 / 43,674.5 |
| 32 | Hit | 98.60% (91.10–101.90%) | 1.0045× (0.9080–1.1100×) | +17.5 (-27.0 to +103.0) | 14,876.5 / 14,859 |
| 32 | Miss | 99.15% (96.80–100.30%) | 1.0380× (0.9840–1.0960×) | -28 (-110 to +101) | 13,874.5 / 13,872.5 |
| 32 | Page 20 | 100.15% (99.00–101.60%) | 1.0025× (0.7960–1.0690×) | +54.5 (-656.0 to +186.0) | 37,799.5 / 37,854.5 |
| 32 | Publish | 99.55% (98.30–106.80%) | 0.9370× (0.6910–0.9920×) | +382.5 (+81.0 to +796.0) | 44,079 / 43,685 |
| 64 | Health | 100.7% (99.7–102.9%) | 0.982× (0.963–1.020×) | -656 | 360 / 1,016 |
| 64 | User read | 100.8% (99.4–101.1%) | 1.010× (1.005–1.013×) | -24 | 688 / 712 |
| 64 | User create | 101.7% (101.4–102.3%) | 1.004× (0.993–1.031×) | -688 | 1,112 / 1,800 |

- **Lookup latency depends on order.** The helper ran first in pairs 1 and 3. At 16 workers its hit P99 ratios were 1.119× and 1.173×, compared with 0.894× and 0.911× when direct EF ran first. At 32 workers the ratios were 1.050× and 1.110× versus 0.908× and 0.959×. The first host had the higher hit P99 in all eight pairs. Three individual hit ratios exceeded 1.10×. The balanced medians were 1.015× and 1.0045×. There is no consistent winner.
- **Database work matched.** Both modes recorded one command per hit or miss, two per page and five per publish (three EF commands plus transaction control). No unexpected errors, pool waits or timeouts occurred. The runner verified 609,354 helper publishes and 603,641 direct publishes with matching events after the measured windows. The helper had zero Gen2 collections in database runs. Direct EF had one on pagination.
- **Publishing merits monitoring.** The 16-worker median overhead was 522 B/request, about 1.2% on a 44 KB path. At 32 workers it was 382.5 B. Pagination crossed 512 B in two individual runs. The [reviewed kernel allocation probe](../evidence/m3-review/alloc-probe.md) measured +135.4 B per page and +337.5 B per publish after extended warmup. These values include request dispatch and scoped EF work, excluding Kestrel and response writing. They do not explain the entire difference under HTTP concurrency. Keep the 522 B observation visible in M4.
- **Controls.** Health, user lookup and user creation matched M2 at 360, 688 and 1,112 B/request in all three pairs. User creation recorded one Gen2 collection in run 2. Continue tracking pauses and retained memory under longer workloads.

### Reviewed evidence

- 16 workers, pool 32 · [run 1](../evidence/m3-review/data-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m3-review/data-c16-pool32-run2-rev.txt) · [run 3](../evidence/m3-review/data-c16-pool32-run3.txt) · [run 4 (reversed)](../evidence/m3-review/data-c16-pool32-run4-rev.txt)
- 32 workers, pool 32 · [run 1](../evidence/m3-review/data-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m3-review/data-c32-pool32-run2-rev.txt) · [run 3](../evidence/m3-review/data-c32-pool32-run3.txt) · [run 4 (reversed)](../evidence/m3-review/data-c32-pool32-run4-rev.txt)
- 64 workers, in memory · [run 1](../evidence/m3-review/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m3-review/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m3-review/inmemory-c64-run3.txt)

## Developer experience

| Measure | Direct EF Core | `LaraNet.Data` (reviewed) | Net difference |
|---|---:|---:|---|
| Task 1 (`ShowPublished`) controller LOC | 14 | 7 (+2 in `PostScopes`) | −5 lines (marginal vs `IRouteModelBinder` or direct EF) |
| Task 2 (`Index` pagination) controller LOC | 49 | 15 | **−34 lines/endpoint** + compile-time `IOrderedQueryable<T>` + overflow guard |
| Task 3 (`Publish` transaction) controller LOC | 77 | 55 | **−22 lines/endpoint** + centralized guarded rollback & `ChangeTracker.Clear()` |
| Total feature app files / LOC | 1 file / 187 lines | 2 files / 159 lines | 28 fewer lines in the sample application |
| Package maintenance surface | 0 files | 5 C# files / 287 lines | Small, provider-agnostic, no custom SQL translator or repository layer |
| Steps to diagnose a broken query | 1 step (controller LINQ -> SQL) | 1–2 steps (controller `IQueryable` -> scope/helper -> SQL) | `.ToQueryString()` and EF Core SQL logs still work directly on `db.Posts` |

**New concepts introduced:** `IQueryScope<T>`, `PageRequest`/`PagedResult<T>`, `ToPageAsync` (requiring `IOrderedQueryable<T>`), `ITransactionRunner<TDbContext>`/`TransactionOutcome<T>`, and `FirstOrNotFoundAsync`.

**Example of a change that became harder:** Switching a high-traffic feed from offset pagination (`Skip`/`Take` + `COUNT(*)`) to keyset/cursor pagination—or returning a custom 404 JSON body instead of plain-text `"Not Found"`—cannot be expressed through `ToPageAsync` or `FirstOrNotFoundAsync`, requiring the action to drop down to direct EF Core (which remains directly injected). Similarly, composing multiple chained `.Where()` scopes on hot single-row lookups costs ~1,051 B/request in EF Core, forcing hot paths back to a single-predicate extension (`PublishedBySlug`) and limiting scope composability.

## Reproduce

The benchmark used the M3 working tree over `853a3e6`. The source SHA-256 was `88932219f7938166b1ec86128425842573fc8db6b5789903e5176ba758776904`. To reproduce the digest, sort the relative paths of all `.cs`, `.csproj`, `.props` and `.targets` files under `src`, `tests` and `benchmarks` from `LaraNet.PoC`, excluding `bin` and `obj`. Hash each UTF-8 path, a zero byte, its contents and another zero byte into a single SHA-256 stream.

Apple M1 Pro, macOS 27.2.1 arm64, .NET SDK 10.0.405, runtime 10.0.16, Server GC, PostgreSQL 17.12 on loopback, Npgsql EF Core provider 10.0.4. Each host runs in its own isolated migrated `PostTestSchema`. For Task 3, the runner bulk-seeds 200,000 drafts via PostgreSQL binary `COPY` + `ANALYZE posts` before warmup and again before measurement.

```bash
set -e
dotnet build LaraNet.PoC.sln -c Release -m:1
for attempt in 1 2 3; do dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build; done

runner=(dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll
        src/PoC.App/bin/Release/net10.0/PoC.App.dll
        benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll)
db=(--connection-string 'Host=127.0.0.1;Port=5432;Database=laranet_test')

"${runner[@]}" --suite data --validate-only --db-max-pool-size 1 --reverse-order "${db[@]}"
"${runner[@]}" --suite all --validate-only --db-max-pool-size 1 --reverse-order "${db[@]}"

for workers in 16 32 64; do
  args=(--suite data --db-max-pool-size 32 "${db[@]}")
  if [[ $workers == 64 ]]; then args=(--suite inmemory); fi
  runs=(1 2 3 4)
  if [[ $workers == 64 ]]; then runs=(1 2 3); fi
  for run in "${runs[@]}"; do
    order=()
    if [[ $run == 2 || $run == 4 ]]; then order=(--reverse-order); fi
    "${runner[@]}" "$workers" 3 8 "${args[@]}" "${order[@]}"
  done
done
```

### Raw evidence

- **Revision 1 (initial)** · [allocation probe](../evidence/m3/alloc-probe.md)
  - 16 workers, pool 32 · [run 1](../evidence/m3/data-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m3/data-c16-pool32-run2-rev.txt) · [run 3](../evidence/m3/data-c16-pool32-run3.txt)
  - 32 workers, pool 32 · [run 1](../evidence/m3/data-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m3/data-c32-pool32-run2-rev.txt) · [run 3](../evidence/m3/data-c32-pool32-run3.txt)
  - 64 workers, in memory · [run 1](../evidence/m3/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m3/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m3/inmemory-c64-run3.txt)
- **Revision 2 (before review)**
  - 16 workers, pool 32 · [run 1](../evidence/m3-rev2/data-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m3-rev2/data-c16-pool32-run2-rev.txt) · [run 3](../evidence/m3-rev2/data-c16-pool32-run3.txt)
  - 32 workers, pool 32 · [run 1](../evidence/m3-rev2/data-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m3-rev2/data-c32-pool32-run2-rev.txt) · [run 3](../evidence/m3-rev2/data-c32-pool32-run3.txt)
  - 64 workers, in memory · [run 1](../evidence/m3-rev2/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m3-rev2/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m3-rev2/inmemory-c64-run3.txt)

## Decision — Keep lean `LaraNet.Data` (default remains direct EF Core)

**GO for M4 with the optional helpers.** Pagination and explicit transactions reduced the two controller actions by 34 and 22 lines in this sample. The net reduction across application files was 28 lines once the scope and projection code was included. The package adds 287 lines of C# across five files. It earns a trial on the next feature, with reuse still to be demonstrated in a second application.

**NO-GO for a custom ORM or exception-based 404 handling.** Keep direct EF Core available and use it by default. The hot lookup gains little from an extra abstraction. Prefer a single predicate and ordinary result handling. Recheck publish allocations and lookup P99 with balanced ordering when M4 adds authorization.

## What would change the decision

- If M4–M6 features rarely use offset pagination or explicit multi-write transactions, drop `LaraNet.Data` and keep plain EF Core.
- If a second application needs retrying EF Core execution strategies (`EnableRetryOnFailure`), update `EfTransactionRunner` to wrap `Database.CreateExecutionStrategy().ExecuteAsync(...)`.
- Only reopen a custom ORM if two real features hit a recurring limitation reproduced in both direct EF Core and targeted SQL.

## Next smallest experiment

Proceed to [M4 (Enforce ownership and policies)](../../ROADMAP.md#m4--enforce-ownership-and-policies): add an authenticated author and an owner-only edit policy for drafts, define 403 vs 404 contracts, and interleave concurrent multi-user requests over reused Kestrel connections to verify zero cross-request state leakage across async suspension, exceptions, and cancellation.
