# P2 · Performance rerun: 4 MiB upload, `JsonResource` and transport control (macOS)

**Date:** 2026-12-17
**Revision:** `4d97009` (after `01babac` writing `JsonResource` straight to `Utf8JsonWriter` and `4d97009` giving the raw Kestrel transport a pinned block memory pool)
**Control baseline:** `a82defa` (`01babac`'s parent, before both P2 changes)

These results are **not comparable in absolute terms** with Linux results; only the paired ratios against the reference or baseline measured in the same interleaved run on this machine are comparable.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`), `arm64`, on AC power, kept awake with `caffeinate -dimsu` for every run.
- **Toolchain:** Official .NET SDK 10.0.405 (runtime 10.0.16, `~/.dotnet`), Release builds.
- **GC mode:** Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>` / `DOTNET_gcServer=1`) for all HTTP hosts (`LaraNet.Storage.Benchmarks`, `LaraNet.Routing.Benchmarks --resource-server`, `Publishing.App`); Concurrent Workstation GC for BenchmarkDotNet (`M21JsonResourceBenchmarks`).
- **No core pinning:** macOS does not support thread-to-core pinning (`taskset` is unavailable). Workloads ran one at a time on an idle machine; pre-run load averages and top CPU users are recorded in [`pre-upload-load.txt`](pre-upload-load.txt), [`pre-bdn-load.txt`](pre-bdn-load.txt), [`pre-resource-http-load.txt`](pre-resource-http-load.txt) and [`pre-control-load.txt`](pre-control-load.txt).
- **Native services (Homebrew):** PostgreSQL 17.12 (`127.0.0.1:5432`, `laranet_test`) for the database control suite.

## 1. M20 `upload-local-4m` after `4d97009` (3 paired, interleaved Release runs)

Harness: [`benchmarks/LaraNet.Storage.Benchmarks`](../../../../benchmarks/LaraNet.Storage.Benchmarks/Program.cs) `--bench-http --runs 3`. Raw log and JSON: [`m20-http/http-bench.log`](m20-http/http-bench.log), [`m20-http/http-results.json`](m20-http/http-results.json).

| Workload | Reference | Earlier (round 3, `4575586`) | After `4d97009` (median, range) | P50 ratio | P99 ratio | Alloc delta / op | Peak RSS (LaraNet / Ref) | Verdict |
|---|---|---|---|---:|---:|---:|---|---|
| `upload-local-4m` (c=4, 4 MiB) | `IFormFile.CopyToAsync` | 93.4%, P99 1.02×, +503.3 KB | **94.3%** (92.2–95.0%) | **1.07×** (1.05–1.07×) | **1.00×** (0.98–1.09×) | **+14.8 KB** (+14.6 to +15.3 KB) | 180.8 / 189.4 MiB | **Pass** |
| `download-local-16m` (c=8, 16 MiB) | `Results.File` | 130.7%, P99 0.74×, +66.6 KB | **101.0%** (100.0–101.1%) | **1.05×** (1.05–1.06×) | **0.82×** (0.79–0.90×) | **+80.7 KB** (+80.1 to +81.8 KB) | 163.8 / 174.3 MiB | **Pass** |
| `download-public-16m` (c=8, 16 MiB) | `Results.File` | 119.7%, P99 0.79×, +62.3 KB | **95.3%** (94.5–96.6%) | **1.11×** (1.11–1.11×) | **0.88×** (0.83–0.88×) | **+77.8 KB** (+76.7 to +79.1 KB) | 165.0 / 175.0 MiB | **Pass** |

- `upload-local-4m` allocations dropped from **+503.3 KB/op** (591.5 vs 88.2 KB/op) to **+14.8 KB/op** (102.9 vs 88.2 KB/op) — a 97% reduction in allocation overhead — while throughput improved to **94.3%** (≥ 90%) and P99 improved to **1.00×** (≤ 1.10×). Peak RSS stayed below ASP.NET Core (180.8 vs 189.4 MiB), and 1 MB → 1 GB streaming remained bounded.
- **Verdict:** **Pass** — M20 now meets every target (**Kept**).

## 2. M21 `JsonResource` after `01babac` (vs plain source-generated DTO)

Both paths produce byte-identical JSON payloads (verified before measurement: 123 B single, 9,436 B 100-item collection, 200 B conditional admin).

### BenchmarkDotNet (`M21JsonResourceBenchmarks`, Concurrent Workstation GC)

Raw log and report: [`m21-bdn/bdn.log`](m21-bdn/bdn.log), [`m21-bdn/results/M21JsonResourceBenchmarks-report-github.md`](m21-bdn/results/M21JsonResourceBenchmarks-report-github.md).

| Scenario | Plain DTO | `JsonResource` | Earlier time / alloc (`4575586`) | After `01babac` time ratio | After `01babac` alloc delta |
|---|---:|---:|---|---:|---:|
| Single object | 199.9 ns, 224 B | 288.5 ns, 504 B | 2.46×, +1,480 B | **1.44×** | **+280 B** |
| 100-item collection | 12,211.2 ns, 6,248 B | 17,200.0 ns, 34,016 B | 2.65×, +110,648 B | **1.41×** | **+27,768 B** |
| Conditional (`When` + `MergeWhen`, admin=true) | 267.5 ns, 248 B | 419.2 ns, 824 B | 3.04×, +2,768 B | **1.57×** | **+576 B** |
| Conditional (`When` + `MergeWhen`, guest=false) | 201.4 ns, 248 B | 287.4 ns, 568 B | 2.48×, +1,520 B | **1.43×** | **+320 B** |

### HTTP pairs (`--bench-resource-http --runs 3`, Server GC, c=32)

Raw log and JSON: [`m21-resource-http/resource-http.log`](m21-resource-http/resource-http.log), [`m21-resource-http/resource-http-results.json`](m21-resource-http/resource-http-results.json).

| Scenario | Earlier (`4575586`) | Throughput (`res`/`dto`, median, range) | P50 ratio | P99 ratio (median, range) | Alloc delta B/req | Verdict |
|---|---|---|---:|---|---:|---|
| `single` | 97.4%, P99 1.01×, +1,480 B | **100.2%** (98.6–100.9%) | **1.00×** (0.99–1.00×) | **1.02×** (0.99–1.04×) | **+280 B** | **Pass** |
| `conditional-admin` | 98.4%, P99 1.02×, +2,744 B | **100.7%** (99.1–100.9%) | **1.00×** (0.99–1.01×) | **1.00×** (0.97–1.03×) | **+576 B** | **Pass** |
| `collection-100` | 69.3%, P99 2.43×, +110,655 B | **92.8%** (91.9–93.2%) | **1.10×** (1.09–1.13×) | **1.14×** (1.10–1.15×) | **+27,768 B** | **Revise** (P99 / alloc) |

- `collection-100` improved substantially: throughput rose from **69.3%** to **92.8%** (now passing ≥ 90%), BenchmarkDotNet time dropped from **2.65×** to **1.41×**, allocations dropped 75% from **+110.7 KB/req** to **+27.8 KB/req**, and P99 dropped from **2.43×** to **1.14×**.
- **Verdict (strict comparison rules):** **Revise** — `collection-100` median paired P99 is **1.14×** (1.10–1.15× across the 3 pairs), still above the ≤ 1.10× target, driven by the remaining +27.8 KB/req of per-item `ResourceObject` entry arrays (145–151 Gen0 and 26–28 Gen1 collections per run vs 30 Gen0 and 0–1 Gen1 for the plain DTO).

## 3. Transport regression control (`a82defa` vs `4d97009`, `Publishing.App`, LoadRunner)

3 paired, interleaved Release runs via `scripts/bench/run-backlog-ab.sh` (`WARMUP=3 DURATION=8`, Server GC, `inmemory` c=64 and `policy` c=16 / pool=32). Raw logs in [`control-loadrunner/`](control-loadrunner/).

*Note on the `data` suite:* `data` was attempted first and aborted at `M3 3 (publish + event tx 200)` on the harness's `EnforceExactCommandCount` check (6.04 SQL commands/req vs expected 5, because M16/M18 added the queue/mail job insert on publish — the same reason M21 ran `inmemory` + `policy`). The 7 M21 LoadRunner routes (`inmemory` + `policy`) were run in full.

| Scenario | Throughput (`4d97009`/`a82defa`, median, range) | P99 ratio (median, range) | Alloc delta B/req (median, range) | Errors | Verdict |
|---|---|---|---:|---:|---|
| `GET /health` | **101.0%** (97.6–101.4%) | **0.961×** (0.957–1.050×) | **−24 B** (−24 to −24 B) | 0 | **Pass** |
| `GET /api/v1/users/42` | **100.6%** (97.8–101.5%) | **0.984×** (0.950–1.026×) | **−24 B** (−24 to −24 B) | 0 | **Pass** |
| `POST /api/v1/users + 3 MW` | **99.4%** (99.0–101.1%) | **0.995×** (0.990–1.007×) | **−24 B** (−24 to −24 B) | 0 | **Pass** |
| `M4 1 (owner draft edit 200)` | **100.6%** (99.2–103.7%) | **1.005×** (0.944–1.038×) | **−314 B** (−339 to −51 B) | 0 | **Pass** |
| `M4 2 (other author denied 403)` | **99.6%** (99.3–100.2%) | **1.073×** (0.925–1.090×) | **−29 B** (−232 to −17 B) | 0 | **Pass** |
| `M4 3 (anonymous denied 401)` | **98.0%** (97.9–101.5%) | **1.092×** (0.913–1.111×) | **−24 B** (−24 to −24 B) | 0 | **Pass** |
| `M4 4 (missing post 404)` | **100.1%** (100.0–100.4%) | **0.994×** (0.963–1.082×) | **−29 B** (−227 to −18 B) | 0 | **Pass** |

- **Verdict:** **Pass** — zero regressions from `4d97009` across all 7 routes (throughput 98.0–101.0%, P99 0.961–1.092×, 0 errors), and every route allocates **24–314 B/req less** with Kestrel's pinned block memory pool.
