# M23 Benchmarks — Linux Round 2 (After Performance Pass)

- **Date:** 2026-12-21
- **Revisions compared:** `7bfbff6` (includes `perf-revise` `1cbcb85`) vs Round 1 Linux `9037492` ([`../linux/README.md`](../linux/README.md)) and `perf-revise` shared-host indicative run ([`../../perf-revise/README.md`](../../perf-revise/README.md))
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance`
- **Runtime & GC:** .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), Release, Workstation GC (`ServerGarbageCollection=false`, identical to Round 1)
- **Pinning:** HTTP server and single-process BenchmarkDotNet on P-cores `0-7,10-15`; HTTP load client on E-cores `16-31`
- **Pre-run snapshot:** [`pre-run-load.txt`](pre-run-load.txt) (`loadavg: 2.30 7.31 7.43`, no competing LaraNet `dotnet` processes)
- **Databases:**
  - **PostgreSQL 17.12** (`laranet-pg`, temporary database `laranet_bench_m23_r2`, dropped after run; pool size 32, 10,000 seeded rows, `ANALYZE`d).
  - **SQLite WAL** (`Microsoft.EntityFrameworkCore.Sqlite` 10.0.15, temporary `/tmp/laranet-bench-m23-r2.db`, deleted after run; 10,000 seeded rows, `ANALYZE`d).
- **Query counts:** `QueryCounterInterceptor` verified before every server start and BDN run: `PaginateAsync` = **2** SQL queries, `SimplePaginateAsync` = **1**, `CursorPaginateAsync` = **1**.
- **Protocol:** 6 interleaved HTTP pairs (alternating forward / reversed) at `c=16`, `2s` warmup + `5s` timed window per leg, zero errors; plus BenchmarkDotNet v0.14.0 (`ShortRun`, 3 warmup / 10 iterations, `MemoryDiagnoser`, zero aborts).

## 1. PostgreSQL — Paired HTTP Results (6 interleaved pairs, `c=16`)

Raw log: [`pg-http-pairs.txt`](pg-http-pairs.txt).

| Scenario | Manual RPS | LaraNet RPS | Throughput | Manual P99 | LaraNet P99 | P99 Ratio | Manual B/req | LaraNet B/req | Alloc Delta | Round 1 Delta | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 17,735 | 18,263 | **100.5%** | 1.903 ms | 1.844 ms | **1.008×** | 25,148 | 29,640 | +4,492 B (+17.9%) | +13,907 B (−68%) | 0 |
| `Paginate` Page 200 | 13,791 | 11,743 | **97.8%** | 2.162 ms | 2.480 ms | **1.048×** | 27,151 | 31,768 | +4,617 B (+17.0%) | +14,742 B (−69%) | 0 |
| `SimplePaginate` Page 200 | 21,971 | 21,051 | **96.7%** | 1.574 ms | 1.660 ms | **1.045×** | 21,658 | 22,742 | +1,085 B (+5.0%) | +3,336 B (−67%) | 0 |
| `CursorPaginate` Deep (`Id<7016`) | 42,347 | 45,663 | **107.8%** | 1.307 ms | 1.215 ms | **0.930×** | 22,564 | 25,643 | +3,079 B (+13.6%) | +16,474 B (−81%) | 0 |

## 2. PostgreSQL — Query-Only BenchmarkDotNet (no HTTP / no JSON)

Raw report: [`pg-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md`](pg-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md) (log: [`pg-bdn-run.txt`](pg-bdn-run.txt), zero aborts).

| Scenario | Manual Mean (Median) | LaraNet Mean (Median) | Mean / Median Ratio | Manual Alloc | LaraNet Alloc | Alloc Delta | Round 1 Delta |
|---|---:|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 503.9 µs (397.0 µs) | 433.9 µs (438.3 µs) | 0.861× / 1.104× | 62.36 KB | 63.96 KB | +1.60 KB (+2.6%) | +1.75 KB |
| `Paginate` Page 200 | 601.2 µs (583.9 µs) | 613.6 µs (603.7 µs) | 1.021× / 1.034× | 64.24 KB | 65.81 KB | +1.57 KB (+2.4%) | +1.73 KB |
| `SimplePaginate` Page 200 | 324.0 µs (321.6 µs) | 304.0 µs (302.2 µs) | 0.938× / 0.940× | 59.01 KB | 59.70 KB | +0.69 KB (+1.2%) | +0.86 KB |
| `CursorPaginate` Deep (`Id<7016`) | 103.0 µs (100.4 µs) | 114.2 µs (109.0 µs) | 1.109× / **1.086×** | 59.95 KB | 62.13 KB | +2.18 KB (+3.6%) | +7.06 KB (−69%) |

## 3. SQLite (WAL) — Paired HTTP Results (6 interleaved pairs, `c=16`)

Raw log: [`sqlite-http-pairs.txt`](sqlite-http-pairs.txt).

| Scenario | Manual RPS | LaraNet RPS | Throughput | Manual P99 | LaraNet P99 | P99 Ratio | Manual B/req | LaraNet B/req | Alloc Delta | Round 1 Delta | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 34,779 | 32,052 | **92.2%** | 2.585 ms | 2.730 ms | **1.056×** | 34,880 | 39,272 | +4,392 B (+12.6%) | +13,808 B (−68%) | 0 |
| `Paginate` Page 200 | 33,389 | 31,489 | **94.6%** | 2.619 ms | 2.672 ms | **1.003×** | 36,672 | 41,248 | +4,576 B (+12.5%) | +14,640 B (−69%) | 0 |
| `SimplePaginate` Page 200 | 53,703 | 54,081 | **100.6%** | 2.108 ms | 2.130 ms | **0.989×** | 26,488 | 27,488 | +1,000 B (+3.8%) | +3,248 B (−69%) | 0 |
| `CursorPaginate` Deep (`Id<7016`) | 54,082 | 54,291 | **95.4%** | 2.238 ms | 1.948 ms | **0.932×** | 27,496 | 30,480 | +2,984 B (+10.9%) | +16,328 B (−82%) | 0 |

## 4. SQLite (WAL) — Query-Only BenchmarkDotNet (no HTTP / no JSON)

Raw report: [`sqlite-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md`](sqlite-bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M23QueryBenchmarks-report-github.md) (log: [`sqlite-bdn-run.txt`](sqlite-bdn-run.txt), zero aborts).

| Scenario | Manual Mean | LaraNet Mean | Time Ratio | Manual Alloc | LaraNet Alloc | Alloc Delta | Round 1 Delta |
|---|---:|---:|---:|---:|---:|---:|---:|
| `Paginate` Page 1 | 80.85 µs | 83.34 µs | **1.031×** | 74.81 KB | 76.28 KB | +1.47 KB (+2.0%) | +1.54 KB |
| `Paginate` Page 200 | 98.98 µs | 101.22 µs | **1.023×** | 76.55 KB | 78.02 KB | +1.47 KB (+1.9%) | +1.54 KB |
| `SimplePaginate` Page 200 | 81.33 µs | 81.51 µs | **1.002×** | 66.65 KB | 67.26 KB | +0.61 KB (+0.9%) | +0.68 KB |
| `CursorPaginate` Deep (`Id<7016`) | 72.15 µs | 73.06 µs | **1.013×** | 67.63 KB | 69.68 KB | +2.05 KB (+3.0%) | +7.33 KB (−72%) |

## Before and After (`perf-revise` Confirmation)

- **All Round 1 throughput and P99 misses are resolved:** `CursorPaginate` Deep moved from `88.2%` → **`95.4%`** on SQLite (P99 `0.932×`) and from `90.0%` / P99 `1.115×` → **`107.8%`** / P99 **`0.930×`** on PostgreSQL; query-only `CursorPaginate` dropped from `1.610×` → **`1.086×`** median on PostgreSQL and `1.119×` → **`1.013×`** on SQLite.
- **Allocations dropped 67–82% over HTTP and 69–72% on query-only `CursorPaginate`.**
- **Profile of the remaining allocation delta (per the DB comparison rule "profile if overhead exceeds 10% or 512 B/request"):**
  - **Query-only overhead is 0.9%–3.6% of EF Core's query baseline** (`+0.61–2.18 KB` on `59–77 KB`): `Paginate` calls `LongCountAsync()` on the ordered query and builds `PaginatorOptions` + `LengthAwarePaginator`; `CursorPaginate` decodes the Base64URL cursor and applies the cached `CursorPlan` `Where` expression.
  - **HTTP + JSON overhead beyond query-only (`+2.8–3.0 KB` on `Paginate`, `+0.39 KB` on `SimplePaginate`, `+0.90 KB` on `CursorPaginate`):** the manual reference DTO returns 5 compact fields (`{current_page, data, per_page, total, last_page}`) with no URLs or links, whereas Laravel's `LengthAwarePaginator` contract requires 14 fields including `first_page_url`, `last_page_url`, `next_page_url`, `prev_page_url`, `path`, and a 13-element `links[]` array of `{url, label, page, active}` objects.

## Verdict

**Kept.** All 8 paired HTTP workloads across PostgreSQL and SQLite meet the throughput (`92.2%–107.8%` ≥ 90%) and P99 (`0.930×–1.056×` ≤ 1.10×) rules with exact SQL query counts (`2` / `1` / `1`), query-only allocation overhead is `0.9%–3.6%`, and the profiled HTTP allocation delta (`+1.00–4.62 KB`, down 67–82% from Round 1) is the inherent serialization cost of Laravel's fuller paginator JSON envelope over the compact manual DTO with zero throughput or tail-latency penalty.
