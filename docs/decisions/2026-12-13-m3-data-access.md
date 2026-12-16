# M3 · Decide how much of Eloquent to build

**2026-12-13 · GO for direct EF Core and optional read helpers. Recheck helper publishing.** The [balanced retest](#independent-review-and-balanced-retest) passed all eight comparisons against direct EF inside LaraNet. In the [three-way comparison](#comparison-with-minimal-api), direct EF met every target against Minimal API. The transaction helper missed the 32-worker publish P99 target. Keep the package optional and use direct EF for publishing while investigating. Do not start a custom ORM or restore exceptions for expected misses.

**2026-12-15 · Helper publishing passes on retest.** In a [longer, interleaved 32-worker retest](#2026-12-15--retest-of-helper-publishing-at-32-workers) the helper's median publish P99 was 1.030× Minimal API on the btrfs database and 1.001× on a tmpfs database, with throughput ≥95.8% and allocations below 512 B/request. The earlier miss was an order effect. On btrfs, publish P99 mostly measures commit latency. The transaction helper is now an acceptable option for publishing. Direct EF remains the default.

## What we tested

Does a small, optional EF Core helper package (`LaraNet.Data`) remove repeated application code across three real tasks while preserving identical SQL, query counts, transactional safety, and performance against direct EF Core inside LaraNet?

The [M3 gate](../history/milestones-m0-m10.md#m3--decide-how-much-of-eloquent-to-build) evaluates three tasks built first with direct EF Core ([DirectPublishingController.cs](../../samples/Publishing/Publishing.App/App/Http/Controllers/DirectPublishingController.cs)) and then through `LaraNet.Data` ([HelperPublishingController.cs](../../samples/Publishing/Publishing.App/App/Http/Controllers/HelperPublishingController.cs)) on identical routes (`--data-mode direct|helper`), schema, indexes, connection pool, and JSON contracts:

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

## Comparison with Minimal API

The [balanced retest](#independent-review-and-balanced-retest) measured the incremental cost of `LaraNet.Data` inside LaraNet. This follow-up uses [ASP.NET Core Minimal API with direct EF Core](../../benchmarks/MinimalApi.Baseline/PublishingEndpoints.cs) as the reference for both [LaraNet with direct EF Core](../../samples/Publishing/Publishing.App/App/Http/Controllers/DirectPublishingController.cs) and [LaraNet with the helpers](../../samples/Publishing/Publishing.App/App/Http/Controllers/HelperPublishingController.cs). This measures the complete HTTP paths, including response writing. Direct EF on both hosts helps separate the cost of the optional package from differences between the hosts.

The [roadmap targets](../../ROADMAP.md#comparison-rules) apply to each scenario at each load. Require matching behavior, zero unexpected errors, median paired throughput of at least 90% and median paired P99 at most 1.10× Minimal API. Investigate extra allocations above 512 B/request or 10%.

| Workload | Traffic under load | Expected database commands per request |
|---|---|---:|
| Published hit | Published slugs with author and publication time | 1 |
| Published miss | Alternating draft and absent slugs, both expected 404 | 1 |
| Author page | Pages 1–5 with 20 posts each, ordered by creation time and ID | 2 |
| Publish | One fresh draft per request, conditional update and one event in a transaction | 5 |

The hosts share the EF model, migrations, indexes and JSON contracts. Each starts in an isolated PostgreSQL schema. The [runner](../../benchmarks/LaraNet.LoadRunner/Program.cs) checks lookup responses, page sizes 5, 20 and 50, ordering across pages, readback, repeat publishing and the concurrent publish race before load. It reseeds drafts after warmup and verifies the measured publishes against persisted events.

### Results across all six host orders

Throughput and P99 are median ratios against Minimal API at the same load. Allocation deltas are bytes per request over Minimal API. Each row represents six measurements of each host. The full ranges are in the [16-worker](../evidence/m3-comparison/balanced-c16.md) and [32-worker](../evidence/m3-comparison/balanced-c32.md) reports.

| Workers | Scenario | Direct throughput | Direct P99 | Direct Δ B/req | Helper throughput | Helper P99 | Helper Δ B/req |
|---:|---|---:|---:|---:|---:|---:|---:|
| 16 | Published hit | 100.7% | 1.000× | +112 | 99.7% | 1.020× | +128 |
| 16 | Published miss | 101.5% | 0.972× | −225 | 100.4% | 0.963× | −245 |
| 16 | Author page | 100.1% | 1.003× | +147 | 100.0% | 1.055× | +457 |
| 16 | Publish | 100.4% | 1.070× | +220 | 100.2% | 1.094× | +430 |
| 32 | Published hit | 98.7% | 1.023× | +146 | 99.4% | 1.013× | +170 |
| 32 | Published miss | 100.6% | 1.015× | −261 | 99.5% | 1.049× | −232 |
| 32 | Author page | 100.3% | 1.036× | +256 | 98.1% | 0.996× | +390 |
| 32 | Publish | 101.4% | 0.978× | +346 | 98.3% | **1.143×** | +493 |

**Correctness.** All 36 host preflights passed. Across 26,006,982 measured requests, the runner reported zero unexpected errors, pool waits or connection timeouts. Command counts held at 1, 1, 2 and 5. All 2,710,863 measured publishes had matching events.

**Publishing latency.** At 32 workers the median absolute P99 was 12.18 ms for Minimal API, 12.00 ms for LaraNet direct and 13.64 ms for the helper. The helper/Minimal ratios were 1.392×, 1.289× and 1.298× in the first three runs and 0.997×, 0.850× and 0.990× in the reversed runs. The combined 1.143× misses the 1.10× target. At 16 workers the helper passed narrowly at 1.094× with a wide 0.749–1.608× range.

The 32-worker helper/direct P99 median was 1.035×. No publish run recorded a Gen2 collection. Median GC pauses per 8-second publish window at 32 workers were 47.8 ms for Minimal API, 54.1 ms for direct and 51.3 ms for the helper. These totals cannot explain individual slow requests. All reverse runs came later, so time and order are confounded. The data do not establish that the transaction helper caused the difference.

**Allocations.** The largest median increase was +493 B/request on helper publishing at 32 workers, about 1.1%. Individual runs reached +999 B. Comparing helper with direct in the same rotations gives +138 B and +66 B for pages and +309 B and +352 B for publishing at 16 and 32 workers respectively. The [earlier isolated probe](../evidence/m3-review/alloc-probe.md) measured +135 B per page and +338 B per publish. Both measurements include scoped EF work. The probe excludes Kestrel, response writing and concurrent requests.

**Decision.** Keep direct EF as the default and use it for publishing. Keep the read helpers optional. Before recommending the transaction helper for this path, repeat 32-worker publishing with longer windows, interleave forward and reversed orders and correlate slow requests with database command timings. Require median paired P99 ≤1.10× Minimal API without losing throughput or correctness. Keep the comparison in M3. M4 remains the access-policy experiment.

### Reproduce the comparison

Measured on 2026-12-13 at revision `f8a10b6` on an Apple M1 Pro (10 cores), macOS 27.2.1 arm64, .NET SDK 10.0.405, .NET and ASP.NET Core 10.0.16 with Server GC, Npgsql EF Core 10.0.4 and PostgreSQL 17.12 on loopback. Run from `LaraNet.PoC` with the [local database](../../CONTRIBUTING.md#test-services) available.

```bash
dotnet build LaraNet.PoC.sln -c Release
dotnet run --file benchmarks/Compare.cs -- BenchmarkDotNet.Artifacts/comparison
dotnet run --file benchmarks/Compare.cs -- BenchmarkDotNet.Artifacts/comparison --balance 16
dotnet run --file benchmarks/Compare.cs -- BenchmarkDotNet.Artifacts/comparison --balance 32
```

At each of 16 and 32 workers the connection pool limit was 32. Each host ran the four workloads in the same sequence, with three seconds of warmup and eight seconds of measurement each. The [first three rotations](../evidence/m3-comparison/summary.md) put each host in each position once. The helper exceeded the P99 target on pagination at 16 workers (1.118×) and publishing at both loads (1.517× and 1.298×). Direct EF met the latency targets. At 32 workers the median allocation deltas triggered investigation for direct publish (+555 B), helper publish (+677 B) and helper pagination (+654 B).

We repeated the same binaries and settings in the three remaining orders at each load. Each pair of hosts now runs in each relative order three times. The six-order medians include every original run. For six observations, the median averages the two middle values.

The [twelve logs](../evidence/m3-comparison/) contain the original measurements and a final JSON line per rotation. The [16-worker](../evidence/m3-comparison/balanced-c16.md) and [32-worker](../evidence/m3-comparison/balanced-c32.md) reports give medians and ranges of within-rotation ratios and differences. Absolute bytes per request are independent medians, so subtracting the displayed columns can give a different result. Recalculate offline from the committed logs.

```bash
dotnet run --file benchmarks/Compare.cs -- docs/evidence/m3-comparison --summarize
dotnet run --file benchmarks/Compare.cs -- docs/evidence/m3-comparison --balance 16 --summarize
dotnet run --file benchmarks/Compare.cs -- docs/evidence/m3-comparison --balance 32 --summarize
```

## 2026-12-15 · Retest of helper publishing at 32 workers

**Verdict: the transaction helper meets the publish target. It can be recommended for publishing as an option. Direct EF stays the default.** In 12 interleaved runs on each storage medium, the median helper/Minimal API publish P99 was 1.030× on the existing btrfs database and 1.001× on a tmpfs database. The target is ≤1.10×. Median throughput was 95.8% and 99.9%, and the median allocation increase was +409 and +347 B/request, below the 512 B threshold. All 24 runs had zero errors and a matching event for every publish. The [1.143× result above](#comparison-with-minimal-api) came from an order effect that the interleaved design removes. Single runs still ranged up to 1.15–1.20×, so judge this path only by balanced medians.

### What changed from the original comparison

Following the [protocol](../evidence/m3-retest/PROTOCOL.md), fixed before measuring:

- Publishing only at 32 workers with pool 32.
- 10 s warmup and 30 s measurement per host, compared with 3 s and 8 s.
- 12 runs per medium: r0, r0-rev, r1, r1-rev, r2, r2-rev, twice. Forward and reversed runs alternate, so time and order are no longer confounded. Each host took each position four times.
- No other work ran. The 1-minute load average was at most 2 before every run.

The runner also timed every database command inside each host, with zero allocations on the request path. A separate connection timed one commit every 20 ms, because Npgsql's command metric omits `COMMIT`. The runner related slow requests to both, over time and per request.

The machine is an Intel i9-14900HX on NixOS, at revision `da5d68a`, so compare these runs only with each other, not with the M1 Pro results. Since M5 the publish transaction also writes an outbox notification row. This changes the work equally for all three hosts. The route, SQL and response shape are otherwise unchanged from M3.

### Results

Ratios are LaraNet over Minimal API in the same run, shown as median (range). [btrfs summary](../evidence/m3-retest/btrfs/summary.md) · [tmpfs summary](../evidence/m3-retest/tmpfs/summary.md) · [evidence and container command](../evidence/m3-retest/README.md)

| Medium | Host | Runs | Throughput | P99 | Δ B/req |
|---|---|---|---:|---:|---:|
| btrfs (laranet-pg) | helper | all 12 | 95.8% (89.9–102.5%) | **1.030×** (0.921–1.154×) | +409 (−55 to +622) |
| | | forward 6 | 95.8% (92.3–98.6%) | 1.050× (1.016–1.075×) | +391 |
| | | reversed 6 | 96.5% (89.9–102.5%) | 1.001× (0.921–1.154×) | +416 |
| | direct | all 12 | 98.5% (93.3–104.9%) | 1.047× (0.869–1.117×) | +175 (−485 to +4,398) |
| | | forward / reversed | 98.1% / 99.4% | 1.062× / 1.047× | +152 / +333 |
| tmpfs (laranet-pg-ram) | helper | all 12 | 99.9% (91.1–110.1%) | **1.001×** (0.827–1.195×) | +347 (+29 to +905) |
| | | forward 6 | 101.6% (91.1–108.7%) | 0.973× (0.850–1.195×) | +398 |
| | | reversed 6 | 98.9% (91.6–110.1%) | 1.010× (0.827–1.193×) | +319 |
| | direct | all 12 | 100.7% (90.8–110.5%) | 0.982× (0.826–1.213×) | +100 (−254 to +535) |
| | | forward / reversed | 99.8% / 101.2% | 0.981× / 0.982× | +140 / +24 |

The median helper/direct P99 was 0.983× on btrfs and 1.009× on tmpfs. Absolute Minimal API P99 was 24.4–27.5 ms at about 2,150 publishes/s on btrfs, and 3.44–4.24 ms at about 14,000 publishes/s on tmpfs. Two direct EF runs on btrfs allocated +3,141 and +4,398 B/request more than Minimal API. In both, direct EF recorded one Gen2 collection with a single Gen1. Both outliers are included in the medians.

The worst single helper ratios were on btrfs: 89.9% throughput and 1.154× P99, both in run 12, where the helper ran last. On tmpfs, the helper exceeded 1.10× only in the three runs where it ran third (1.184–1.195×). Direct EF did the same when it ran third (1.154–1.213×).

### Order effect

On btrfs, the median P99 by position in the run was flat: 26.24, 26.45 and 26.10 ms. Forward and reversed medians differ by 0.05× for the helper and by 0.015× for direct EF. The original 1.29–1.39× forward results do not reappear.

On tmpfs, whichever host ran third was slower. The median P99 by position was 3.48, 3.51 and 4.18 ms. Median throughput fell from 14,326 to 13,036 req/s, command time per request rose from 1.60 to 1.76 ms, and command P99.9 rose from 1.50 to 1.66 ms. This affects every host in third position, so it reflects database state late in a run, not the framework. The helper/Minimal P99 ratio follows the helper/Minimal command P99.9 ratio across the 12 runs (Spearman ρ = 0.96). The helper ran at 0.854× Minimal API when it ran before it and at 1.140× when it ran after it. Direct EF ran at 0.844× and 1.163×. The cause is still unidentified. Each host seeds about 1.5 million draft rows into a fresh schema, so checkpoints and autovacuum across successive schemas are likely candidates. The balanced schedule puts each host third four times, so the medians cancel the effect.

### Is publish P99 measuring the host or the disk?

**On btrfs, mostly the disk.** The protocol's disk-bound test was met:

- A commit-probe transaction took 8.64 ms at the median, 57% of the 15.13 ms mean publish request. The five timed commands, excluding `COMMIT`, took 4.91 ms per request, and pool waits were zero.
- Host P99 followed commit-probe P99 across the 36 host runs (ρ = 0.79). The helper/Minimal P99 ratio followed the helper/Minimal commit-probe ratio across the 12 runs (ρ = 0.75).
- Over 250 ms bins, request P99 correlated with command P99 (median ρ 0.60) and with the slowest commit probe (median ρ 0.55).
- The slowest overlapping commit probe had a median of 12.5 ms for slow requests and 8.8 ms for all requests.

**On tmpfs, not disk-bound.** A commit took 0.27 ms, 12% of the 2.26 ms mean request. The bin correlation with commits fell to 0.32 and the cross-run correlation to 0.46. Request P99 followed command P99.9 instead (ρ = 0.92), meaning PostgreSQL's processing of the five commands, including the third-position slowdown. The tmpfs result is the better measure of framework cost. It is still a database-heavy path: commands account for about 72% of mean latency.

**Decision.** Recommend `ITransactionRunner` from `LaraNet.Data` as an acceptable choice for publishing transactions, alongside direct EF. Both met every target on both media. Keep direct EF Core as the documented default because the package is optional. The helper's remaining costs are its extra allocations (+350–410 B/request, about 0.6%) and one more step when debugging. Latency is no longer a reason to avoid it. Do not compare single runs against 1.10× on this path. Database state late in a run can move one run by ±20% on any host.

**Open.** The tmpfs third-position slowdown is unexplained. Run `CHECKPOINT` and record `pg_stat_checkpointer` and autovacuum activity between hosts to confirm the cause if a later comparison needs single-run precision. The btrfs runs measure this machine's commit latency, not the framework, so do not use them alone to set write-path latency targets.

### Reproduce

```bash
dotnet build LaraNet.PoC.sln -c Release
M3_RETEST_MEDIUM=btrfs scripts/run-m3-retest.sh
M3_RETEST_MEDIUM=tmpfs LARANET_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=5433;Database=laranet_test" scripts/run-m3-retest.sh
python3 benchmarks/summarize_m3_retest.py docs/evidence/m3-retest/btrfs "btrfs (laranet-pg)"
python3 benchmarks/summarize_m3_retest.py docs/evidence/m3-retest/tmpfs "tmpfs (laranet-pg-ram)"
```

The harness additions are `--only-publish` and `--trace-dir` in the [runner](../../benchmarks/LaraNet.LoadRunner/Program.cs), the [tail correlation and commit probe](../../benchmarks/LaraNet.LoadRunner/TailCorrelation.cs), and an optional command trace in [`DbDiagnosticsTracker`](../../samples/Publishing/Publishing.Data/DbDiagnosticsTracker.cs). The trace is off unless `LARANET_DB_COMMAND_TRACE` is set. It is served by `GET /_diagnostics/db/trace` on both hosts.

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

The benchmark used the M3 working tree over `5613a57`. The source SHA-256 was `88932219f7938166b1ec86128425842573fc8db6b5789903e5176ba758776904`. To reproduce the digest, sort the relative paths of all `.cs`, `.csproj`, `.props` and `.targets` files under `src`, `tests` and `benchmarks` from `LaraNet.PoC`, excluding `bin` and `obj`. Hash each UTF-8 path, a zero byte, its contents and another zero byte into a single SHA-256 stream.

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

**GO for M4 with direct EF and optional read helpers.** Pagination and explicit transactions reduced the two controller actions by 34 and 22 lines in this sample. The net reduction across application files was 28 lines once the scope and projection code was included. The package adds 287 lines of C# across five files. It earns a trial on the next feature, with reuse still to be demonstrated in a second application.

**NO-GO for a custom ORM or exception-based 404 handling.** Keep direct EF Core available and use it by default. The hot lookup gains little from an extra abstraction. Prefer a single predicate and ordinary result handling. Recheck publish allocations and lookup P99 with balanced ordering when M4 adds authorization.

## What would change the decision

- If M4–M6 features rarely use offset pagination or explicit multi-write transactions, drop `LaraNet.Data` and keep plain EF Core.
- If a second application needs retrying EF Core execution strategies (`EnableRetryOnFailure`), update `EfTransactionRunner` to wrap `Database.CreateExecutionStrategy().ExecuteAsync(...)`.
- Only reopen a custom ORM if two real features hit a recurring limitation reproduced in both direct EF Core and targeted SQL.

## Next smallest experiment

Proceed to [M4 (Enforce ownership and policies)](../history/milestones-m0-m10.md#m4--enforce-ownership-and-policies): add an authenticated author and an owner-only edit policy for drafts, define 403 vs 404 contracts, and interleave concurrent multi-user requests over reused Kestrel connections to verify zero cross-request state leakage across async suspension, exceptions, and cancellation.
