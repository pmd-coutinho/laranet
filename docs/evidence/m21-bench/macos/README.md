# M21 · Routing, controllers and API resources: macOS benchmarks

**Date:** 2026-12-17
**Before (base):** `c1ccb00` (commit immediately before M21)
**After (candidate):** `4575586` (`main` with M21)

These results are **not comparable in absolute terms** with Linux results; only the paired ratios against the pre-M21 baseline or paired reference measured on this machine are comparable.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`), `arm64`, on AC power, kept awake with `caffeinate -dimsu` for every run.
- **Toolchain:** Official .NET SDK 10.0.405 (runtime 10.0.16, `~/.dotnet`), Release builds; Apple Command Line Tools `26.6.0.0.1781586589`.
- **GC mode:** Concurrent Workstation GC for BenchmarkDotNet (`LaraNet.Routing.Benchmarks`); Server GC (`DOTNET_gcServer=1` / `<ServerGarbageCollection>true</ServerGarbageCollection>`) for the Kestrel HTTP hosts (`Publishing.App` and `--resource-server`).
- **No core pinning:** macOS does not support thread-to-core pinning (`taskset` is unavailable). Only the benchmark server and load generator were active during measurements; pre-run load averages and top CPU users are recorded in [`pre-bdn-load.txt`](pre-bdn-load.txt), [`pre-resource-http-load.txt`](pre-resource-http-load.txt) and [`pre-loadrunner-load.txt`](pre-loadrunner-load.txt).
- **Native services (Homebrew):** PostgreSQL 17.12 (`127.0.0.1:5432`, `laranet_test`) for the `policy` LoadRunner suite.

## 1. Route matching (50 resources, 350+ routes, BenchmarkDotNet)

Harness: [`benchmarks/LaraNet.Routing.Benchmarks`](../../../../benchmarks/LaraNet.Routing.Benchmarks/Program.cs) (`M21RouterBenchmarks`, 3 warmup, 10 iterations, 1 launch, `[MemoryDiagnoser]`). Raw reports in [`bdn/pre/`](bdn/pre/results/M21RouterBenchmarks-report-github.md) (`c1ccb00`) and [`bdn/post/`](bdn/post/results/M21RouterBenchmarks-report-github.md) (`4575586`).

| Method | Before M21 (`c1ccb00`) | After M21 (`4575586`) | Time ratio | Alloc delta | Verdict |
|---|---:|---:|---:|---:|---|
| `Match_PlainGet` (`GET /api/v1/res25`) | 23.07 ns, 0 B | 24.24 ns, 0 B | **1.05×** | 0 B | Pass |
| `Match_PlainGetDeep` (`GET /api/v1/res49/create`) | 34.70 ns, 0 B | 35.30 ns, 0 B | **1.02×** | 0 B | Pass |
| `Match_Parameterized` (`GET /api/v1/res25/42`) | 36.78 ns, 0 B | 37.97 ns, 0 B | **1.03×** | 0 B | Pass |
| `Match_ParameterizedDeep` (`GET /api/v1/res49/99/edit`) | 45.31 ns, 0 B | 46.36 ns, 0 B | **1.02×** | 0 B | Pass |
| `Match_ConstrainedInt` (`{id:int}`) | 29.64 ns, 0 B | 29.79 ns, 0 B | **1.01×** | 0 B | Pass |
| `Match_ConstrainedGuid` (`{orderId:guid}`) | 42.53 ns, 0 B | 43.21 ns, 0 B | **1.02×** | 0 B | Pass |
| `Match_FluentWhereNumber` (new in M21) | — | 33.78 ns, 0 B | — | 0 B | Pass |
| `Match_FluentWhereUuid` (new in M21) | — | 60.01 ns, 0 B | — | 0 B | Pass |
| `Match_404` (miss) | 27.51 ns, 0 B | 27.71 ns, 0 B | **1.01×** | 0 B | Pass |
| `Kernel_404` (full kernel miss) | 90.67 ns, 200 B | 175.42 ns, 200 B | 1.93× | 0 B | Note¹ |
| `Kernel_405_WithAllow` (`PATCH /api/v1/res25`) | 68.55 ns, 200 B (404) | 698.83 ns, 2,136 B (405 + `Allow`) | — | +1,936 B | New behavior² |
| `Kernel_Head` (`HEAD /api/v1/res25/42`) | 65.24 ns, 200 B (404) | 115.55 ns, 200 B (200 via GET) | — | 0 B | New behavior² |

¹ `Kernel_404` now consults other HTTP method trees after a miss to distinguish 405 from 404, adding ~85 ns with 0 B extra allocation.
² Pre-M21 returned a cached 404 for both `PATCH /api/v1/res25` and `HEAD /api/v1/res25/42`; M21 answers 405 with `Allow: GET, HEAD, POST` and a Laravel JSON message, and 200 with no body for implicit HEAD.

## 2. HTTP throughput and P99 on existing routes (`Publishing.App`, LoadRunner)

3 paired, interleaved Release runs (`c1ccb00` vs `4575586`) via `scripts/bench/run-backlog-ab.sh` (`WARMUP=3 DURATION=8`, `inmemory` c=64 and `policy` c=16 / pool=32). Raw logs in [`loadrunner/`](loadrunner/).

| Scenario | Throughput (`4575586`/`c1ccb00`, median, range) | P99 ratio (median, range) | Alloc delta B/req | Errors | Verdict |
|---|---|---|---:|---:|---|
| `GET /health` | **99.0%** (97.9–102.1%) | **0.960×** (0.958–1.037×) | +0 B | 0 | Pass |
| `GET /api/v1/users/42` | **98.2%** (97.3–100.6%) | **0.998×** (0.977–1.013×) | +0 B | 0 | Pass |
| `POST /api/v1/users + 3 MW` | **99.3%** (97.0–100.1%) | **0.988×** (0.985–1.022×) | +0 B | 0 | Pass |
| `M4 1 (owner draft edit 200)` | **98.7%** (95.0–100.3%) | **1.012×** (0.975–1.035×) | +218 B (+0.6%) | 0 | Pass |
| `M4 2 (other author denied 403)` | **99.5%** (99.1–99.8%) | **1.060×** (0.953–1.083×) | +201 B (+1.1%) | 0 | Pass |
| `M4 3 (anonymous denied 401)` | **98.9%** (98.5–100.8%) | **1.041×** (0.973–1.076×) | +0 B | 0 | Pass |
| `M4 4 (missing post 404)` | **100.0%** (99.9–100.4%) | **1.001×** (0.978–1.043×) | +201 B (+1.1%) | 0 | Pass |

All 7 existing-route scenarios stay within the ROADMAP comparison rules (throughput ≥ 90%, P99 ≤ 1.10×, +0 B/req on in-memory routes and ≤ +218 B/req / ≤ 1.1% on database routes).

## 3. `JsonResource` vs plain DTO (same source-generated `System.Text.Json`)

Both paths produce byte-identical JSON payloads (verified before measurement: 123 B single, 9,436 B 100-item collection, 200 B conditional admin).

### BenchmarkDotNet (`M21JsonResourceBenchmarks`)

Raw report: [`bdn/post/results/M21JsonResourceBenchmarks-report-github.md`](bdn/post/results/M21JsonResourceBenchmarks-report-github.md).

| Scenario | Plain DTO | `JsonResource` | Time ratio | Alloc delta |
|---|---:|---:|---:|---:|
| Single object | 204.8 ns, 224 B | 504.5 ns, 1,704 B | **2.46×** | +1,480 B |
| 100-item collection | 12,491.2 ns, 6,248 B | 33,142.2 ns, 116,896 B | **2.65×** | +110,648 B |
| Conditional (`When` + `MergeWhen`, admin=true) | 269.9 ns, 248 B | 820.9 ns, 3,016 B | **3.04×** | +2,768 B |
| Conditional (`When` + `MergeWhen`, guest=false) | 207.8 ns, 248 B | 514.6 ns, 1,768 B | **2.48×** | +1,520 B |

### HTTP pair (`--bench-resource-http --runs 3`, Server GC, c=32)

Raw log and JSON: [`resource-http.log`](resource-http.log), [`resource-http-results.json`](resource-http-results.json).

| Scenario | Throughput (`res`/`dto`, median, range) | P50 ratio | P99 ratio | Alloc delta B/req | Verdict |
|---|---|---:|---:|---:|---|
| `single` | **97.4%** (96.2–100.1%) | 1.02× | **1.01×** | +1,480 B | Pass (throughput/P99) |
| `conditional-admin` | **98.4%** (97.3–99.5%) | 1.01× | **1.02×** | +2,744 B | Pass (throughput/P99) |
| `collection-100` | **69.3%** (66.2–70.2%) | 1.36× | **2.43×** | **+110,655 B** | **Revise** |

- **Cause of `collection-100` miss:** `ResourceObject.Add` builds a runtime `JsonObject` tree and calls `value?.DeepClone()` on every field, and `ResourceCollection.Resolve` wraps each item in a `JsonResource` + `JsonObject` + `JsonArray` before serializing `JsonNode` (500+ cloned nodes and ~117 KB/req vs 6.5 KB/req for a typed DTO, driving ~12× more Gen0/Gen1 GCs under load). Decision 5 in `docs/decisions/2026-12-17-m21-routing.md` documents this trade-off and recommends typed DTOs when conditional shaping is unnecessary; avoiding `DeepClone()` on newly created `JsonValue` primitives or streaming `ResourceObject` directly to `Utf8JsonWriter` would close the gap.
