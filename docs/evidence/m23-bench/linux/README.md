# M23 Benchmarks (Linux) — Database Developer Experience (`Paginate`, `SimplePaginate`, `CursorPaginate`)

- **Date:** 2026-12-20
- **Revision:** `9037492` (no `src/` changes since `7f4f92a`)
- **Machine:** Intel Core i9-14900HX (24 cores / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance` ([environment](../../linux-bench/environment.md))
- **Runtime & GC:** .NET SDK `10.0.404` / runtime `10.0.15` (`linux-x64`), Release, Workstation GC (`ServerGarbageCollection=false`)
- **CPU pinning:** HTTP server and single-process BenchmarkDotNet pinned to P-cores `taskset -c 0-7,10-15`; HTTP load generator pinned to E-cores `taskset -c 16-31`
- **Databases:**
  - **PostgreSQL 17.12** (`laranet-pg`, temporary database `laranet_bench_m23`, dropped after run; pool size 32, 10,000 seeded rows in `bench_articles`, `ANALYZE`d).
  - **SQLite** (`Microsoft.EntityFrameworkCore.Sqlite` 10.0.15, temporary on-disk WAL file `/tmp/laranet-bench-m23.db`, deleted after run; 10,000 seeded rows, `ANALYZE`d).
- **Query-count verification:** `QueryCounterInterceptor` verified before every server start and BDN run that `PaginateAsync` issues exactly **2** SQL queries (`COUNT` + `LIMIT/OFFSET`), and `SimplePaginateAsync` and `CursorPaginateAsync` issue exactly **1** SQL query.
- **Workload:** `benchmarks/LaraNet.FinalRound.Benchmarks/M23Benchmarks.cs`
  - **HTTP paired runs:** 6 interleaved pairs (3 forward: manual → LaraNet; 3 reversed: LaraNet → manual), `c=16`, 2s warmup + 5s measured per endpoint, zero errors. Both sides use `AsNoTracking()`, `AddDbContextPool`, and source-generated `System.Text.Json`. Manual endpoints return compact equivalent JSON (`{current_page, data, per_page, total, last_page}` etc.); LaraNet endpoints serialize Laravel's full paginator JSON (`links[]`, `*_page_url`, `path`, etc.).
  - **Query-level microbenchmarks:** BenchmarkDotNet v0.14.0 (`ShortRun`, 3 warmup / 10 measured iterations, `MemoryDiagnoser`), zero aborts, isolating EF query execution + paginator object construction without HTTP or JSON serialization.
- **Pre-run load:** [`pre-run-load.txt`](pre-run-load.txt).

## 1. PostgreSQL — Paired HTTP Results (6 interleaved pairs, c=16)

Raw log: [`pg-http-pairs.txt`](pg-http-pairs.txt).

| Scenario | Manual RPS | LaraNet RPS | Throughput | Manual P99 | LaraNet P99 | P99 Ratio | Manual B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 18,519 | 17,778 | **102.2%** | 1.874 ms | 1.979 ms | **1.045×** | 25,181 | 39,088 | **+13,907 B** | 0 |
| `Paginate` Page 200 | 14,392 | 13,670 | **96.6%** | 2.011 ms | 2.202 ms | **1.067×** | 27,074 | 41,816 | **+14,742 B** | 0 |
| `SimplePaginate` Page 200 | 21,827 | 21,831 | **101.6%** | 1.603 ms | 1.590 ms | **0.986×** | 21,581 | 24,917 | **+3,336 B** | 0 |
| `CursorPaginate` Deep (`Id<7016`) | 45,825 | 42,880 | **90.0%** | 1.197 ms | 1.324 ms | **1.115×** | 22,595 | 39,069 | **+16,474 B** | 0 |

## 2. PostgreSQL — Query-Only BenchmarkDotNet (no HTTP / no JSON)

Raw report: [`pg-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md`](pg-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md) (log: [`pg-bdn-run.txt`](pg-bdn-run.txt), zero aborts).

| Scenario | Manual Mean | LaraNet Mean | Time Ratio | Manual Alloc | LaraNet Alloc | Alloc Delta |
|---|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 380.1 µs | 385.5 µs | 1.014× | 62.39 KB | 64.14 KB | **+1.75 KB (+1,792 B)** |
| `Paginate` Page 200 | 579.1 µs | 595.8 µs | 1.029× | 64.16 KB | 65.89 KB | **+1.73 KB (+1,772 B)** |
| `SimplePaginate` Page 200 | 286.5 µs | 277.6 µs | 0.969× | 59.01 KB | 59.87 KB | **+0.86 KB (+881 B)** |
| `CursorPaginate` Deep (`Id<7016`) | 102.4 µs | 164.9 µs | **1.610×** | 60.28 KB | 67.34 KB | **+7.06 KB (+7,230 B)** |

## 3. SQLite (WAL) — Paired HTTP Results (6 interleaved pairs, c=16)

Raw log: [`sqlite-http-pairs.txt`](sqlite-http-pairs.txt).

| Scenario | Manual RPS | LaraNet RPS | Throughput | Manual P99 | LaraNet P99 | P99 Ratio | Manual B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 21,394 | 19,557 | **91.4%** | 2.802 ms | 2.637 ms | **0.929×** | 34,840 | 48,649 | **+13,808 B** | 0 |
| `Paginate` Page 200 | 15,727 | 14,714 | **93.2%** | 2.873 ms | 2.740 ms | **0.955×** | 36,632 | 51,273 | **+14,640 B** | 0 |
| `SimplePaginate` Page 200 | 19,083 | 18,811 | **99.1%** | 2.280 ms | 2.235 ms | **0.980×** | 26,448 | 29,696 | **+3,248 B** | 0 |
| `CursorPaginate` Deep (`Id<7016`) | 26,335 | 23,098 | **88.2%** | 2.239 ms | 2.077 ms | **0.928×** | 27,456 | 43,785 | **+16,328 B** | 0 |

## 4. SQLite (WAL) — Query-Only BenchmarkDotNet (no HTTP / no JSON)

Raw report: [`sqlite-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md`](sqlite-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md) (log: [`sqlite-bdn-run.txt`](sqlite-bdn-run.txt), zero aborts).

| Scenario | Manual Mean | LaraNet Mean | Time Ratio | Manual Alloc | LaraNet Alloc | Alloc Delta |
|---|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 84.34 µs | 84.93 µs | 1.007× | 74.77 KB | 76.31 KB | **+1.54 KB (+1,577 B)** |
| `Paginate` Page 200 | 101.58 µs | 103.92 µs | 1.023× | 76.51 KB | 78.05 KB | **+1.54 KB (+1,577 B)** |
| `SimplePaginate` Page 200 | 84.80 µs | 82.35 µs | 0.971× | 66.60 KB | 67.28 KB | **+0.68 KB (+696 B)** |
| `CursorPaginate` Deep (`Id<7016`) | 69.96 µs | 78.27 µs | **1.119×** | 67.58 KB | 74.91 KB | **+7.33 KB (+7,506 B)** |

## Diagnosis of Misses

Separating the query-only BDN runs from the full HTTP + JSON pairs isolates every extra byte and microsecond across both database providers (deltas match within ~100 B between PostgreSQL and SQLite):

1. **`BuildUrl` allocates `PhpArray` + `StringBuilder` on every link (~12 KB on `Paginate`, ~2.5 KB on `SimplePaginate`, ~9 KB on `CursorPaginate`):**
   - In `src/LaraNet.Core/Pagination/Paginators.cs:385`, `BuildUrl(object? value)` allocates a `new PhpArray()`, boxes the page `long`, calls `parameters.BuildQuery()`, and allocates a `StringBuilder` on every URL call — even when `QueryParameters.Count == 0` (the common case without `WithQueryString()` / `Appends()`).
   - Serializing a `LengthAwarePaginator` evaluates `FirstPageUrl`, `LastPageUrl`, `NextPageUrl`, `PreviousPageUrl`, and the 13-element `LinkCollection` (16–18 `BuildUrl` calls per request), adding **~12.1–13.0 KB** over the query-only delta. A fast path for empty `QueryParameters` (`$"{PathValue}?{Name}={page}"`) would eliminate nearly all of this.
2. **Query-only paginator construction (+0.7–1.8 KB on `Paginate` and `SimplePaginate`):**
   - `AbstractPaginator` eagerly allocates `new PhpArray()` in its constructor even when unused, and `PaginatorOptions.For(request)` constructs URL/path strings on every call. `PaginateAsync` also runs `LongCountAsync()` on the `OrderByDescending`-wrapped query instead of stripping ordering first.
3. **`CursorPaginateAsync` per-call expression rebuilding and double cursor encoding (+7.2–7.5 KB query-only; +16.3–16.5 KB HTTP; SQLite throughput 88.2%, PG P99 1.115×):**
   - On every call, `CursorPlan<T>.For(query)` (`src/LaraNet.Data/Eloquent/PaginationQueryExtensions.cs:156`) walks the expression tree and allocates `List<Order>`, `Order[]`, `Func<T, object?>[]`, and `ParameterNames`; `plan.Build(query, cursor)` (`line 201`) rebuilds a new `Where` + `OrderBy` expression tree from scratch using a boxed `Holder(value)` closure; and `Cursor.Decode` parses Base64URL JSON via `JsonObject`/`Dictionary`.
   - On serialization, `CursorPaginator` encodes `NextCursor()` and `PreviousCursor()` twice each (once for `NextCursor`/`PreviousCursor`, again for `NextPageUrl`/`PreviousPageUrl`), each time allocating a `Dictionary`, `Cursor`, UTF-8 JSON bytes, Base64URL string, and `PhpArray` inside `BuildUrl` — adding ~9 KB on top of the ~7.3 KB query/plan overhead.

## Verdict

**Benchmarks run; revise.** `Paginate` (Page 1 & Page 200) and `SimplePaginate` meet throughput (91.4–102.2% ≥ 90%) and P99 (0.929–1.067× ≤ 1.10×) on both PostgreSQL and SQLite with exact query counts (2 and 1), and deep `CursorPaginate` is still 2.9–3.1× faster in absolute RPS than `OFFSET` pagination on PostgreSQL (42,880 vs 13,670 RPS). However, all three paginators miss the 512 B/req allocation rule (+13.8–14.7 KB `Paginate`, +3.25–3.34 KB `SimplePaginate`, +16.3–16.5 KB `CursorPaginate` over HTTP; +0.70–7.51 KB query-only), and `CursorPaginate` misses throughput on SQLite (88.2%) and P99 on PostgreSQL (1.115×) due to per-call `CursorPlan` / expression rebuilding and uncached cursor/URL generation.
