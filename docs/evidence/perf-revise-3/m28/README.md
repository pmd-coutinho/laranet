# M28 Performance Revision 3 (`perf-revise-3`) — Evidence

**Date:** 2026-12-21
**Change:** Lazy, cached `RequestHandled.MemoryBytes` (`src/LaraNet.Core/Http/HttpEvents.cs`) and removal of eager `GC.GetTotalMemory(false)` calls from both `HttpKernel` `RequestHandled` dispatch sites (`src/LaraNet.Core/Http/HttpKernel.cs`).
**Baseline ("Before"):** Quiet Linux Round 3 ([`docs/evidence/m28-bench/linux-2/README.md`](../../m28-bench/linux-2/README.md)) and paired eager-vs-lazy BenchmarkDotNet runs.

## Environment and caveats

- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs), NixOS 27.05, .NET SDK `10.0.404` / runtime `10.0.15`, Server GC (`GCSettings.IsServerGC = True`).
- **CPU pinning:** Builds on `0-7,10-31` (`dotnet build-server shutdown` before benchmarking); BenchmarkDotNet and HTTP server pinned to `0-7,10-15`; HTTP load client pinned to `16-31` (CPUs 8–9 excluded throughout). No other LaraNet `dotnet` processes were running.
- **Load average (HTTP run):** Pre-run `4.58 4.10 4.17`, post-run `18.73 13.64 8.35`.
- **Services:** PostgreSQL `laranet-pg` using temporary databases (`laranet_bench_perf3_app` and `laranet_bench_perf3_obs`, dropped on completion); Redis `laranet-redis` DB 11 key `m28:bench:pulse:ingest` (deleted on completion).
- **Timing caveat:** Allocation deltas and BenchmarkDotNet microbenchmark ratios are directly measured here; **HTTP RPS and P99 numbers below are indicative only**. No timing verdict is claimed from this run — the confirming quiet-machine round comes after review.

---

## Part 1 — BenchmarkDotNet Microbenchmark (`MemoryDiagnoser`, Server GC, Pinned `0-7,10-15`)

`BenchmarkDotNet v0.14.0`, `Job=ShortRun` (`Server=True`, `IterationCount=3`, `WarmupCount=3`, `LaunchCount=1`), `OperationsPerInvoke = 320,000` (`16 threads × 20,000 ops/thread`) for 16T cases.

| Benchmark | Mean (ns/op) | Error | StdDev | Gen0 | Gen1 | Gen2 | Allocated | Speedup |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Pulse default 1T — Before (eager `GC.GetTotalMemory`) | 124.332 | 11.308 | 0.6198 | 0.0033 | — | — | 120 B | — |
| Pulse default 1T — After (lazy `MemoryBytes`) | **37.658** | 13.538 | 0.7421 | 0.0034 | — | — | **120 B** | **3.3× (−69.7%)** |
| Pulse default 16T — Before (eager `GC.GetTotalMemory`) | 202.432 | 473.712 | 25.9657 | 0.0042 | 0.0003 | 0.0003 | — | — |
| Pulse default 16T — After (lazy `MemoryBytes`) | **7.743** | 2.730 | 0.1496 | 0.0035 | — | — | **120 B** | **26.1× (−96.2%)** |
| Telescope dropped 16T — Before (eager `GC.GetTotalMemory`) | 256.570 | 35.873 | 1.9663 | 0.0103 | 0.0004 | 0.0004 | — | — |
| Telescope dropped 16T — After (lazy `MemoryBytes`) | **190.974** | 36.397 | 1.9951 | 0.0347 | — | — | **264 B** | **1.34× (−25.6%)** |
| Telescope ignored 16T — Before (eager `GC.GetTotalMemory`) | 259.760 | 41.699 | 2.2857 | 0.0073 | — | — | 264 B | — |
| Telescope ignored 16T — After (lazy `MemoryBytes`) | **28.671** | 4.360 | 0.2390 | 0.0075 | — | — | **264 B** | **9.1× (−89.0%)** |

Notes:
- `RequestHandled` remains 64 B (no extra fields, closures, or delegates); single-thread and 16-thread Pulse default dispatch allocates the exact same `120 B/op` as before.
- On 16-thread Server GC, eliminating eager `GC.GetTotalMemory(false)` removes cross-heap Server GC contention, cutting aggregate Pulse default `RequestHandled` dispatch from `202.43 ns/op` (`3,239 ns/op` per-thread) to **`7.74 ns/op`** (`123.9 ns/op` per-thread) — **26.1× faster**, with zero Gen1/Gen2 GCs.
- Telescope's `RequestWatcher` now never triggers `GC.GetTotalMemory(false)` on ignored paths (**9.1× faster** at 16T) or full-buffer drops (**1.34× faster** at 16T, with remaining tight-loop contention in `TelescopeBuffer.RecordDrop`'s atomic counter).

---

## Part 2 — M28 HTTP Harness (Allocations + Indicative Paired Interleaved Timings)

Protocol: 3 interleaved rounds (`R1` forward, `R2` reversed, `R3` interleaved) pairing `off`, `pulse-default-pg`, `pulse-redis-default`, and `telescope-default-pg` across the 4 `Publishing.App` endpoints (`c=16`, 2 s warmup + 4 s timed window, 0 HTTP errors, 0 storage/ingest errors).

### Allocation delta vs `off` (B/req, median of 3 interleaved rounds)

| Endpoint | Mode | Round 3 Before (`Δ vs off`) | After (`Δ vs off`) | Status |
|---|---|---:|---:|---|
| `GET /health` | `pulse-default-pg` | +120 B | **+120.2 B** | Unchanged (≤ 512 B) |
| `GET /health` | `pulse-redis-default` | +120 B | **+120.2 B** | Unchanged (≤ 512 B) |
| `GET /health` | `telescope-default-pg` | +557 B | **+835.5 B** | Active capture |
| `GET /api/v1/users/42` | `pulse-default-pg` | +120 B | **+120.2 B** | Unchanged (≤ 512 B) |
| `GET /api/v1/users/42` | `pulse-redis-default` | +120 B | **+120.2 B** | Unchanged (≤ 512 B) |
| `GET /api/v1/users/42` | `telescope-default-pg` | +1,113 B | **+1,017.1 B** | Active capture |
| `POST /api/v1/users` | `pulse-default-pg` | +120 B | **+120.2 B** | Unchanged (≤ 512 B) |
| `POST /api/v1/users` | `pulse-redis-default` | +120 B | **+120.0 B** | Unchanged (≤ 512 B) |
| `POST /api/v1/users` | `telescope-default-pg` | +1,327 B | **+1,281.7 B** | Active capture |
| `GET /api/v1/posts` | `pulse-default-pg` | +2,202 B (+5.7%) | **+2,182.6 B (+5.7%)** | Unchanged (≤ 10%) |
| `GET /api/v1/posts` | `pulse-redis-default` | +2,094 B (+5.4%) | **+1,908.1 B (+4.9%)** | Unchanged (≤ 10%) |
| `GET /api/v1/posts` | `telescope-default-pg` | +8,350 B | **+8,996.6 B** | Active capture |

### Indicative HTTP timings (paired medians of 3 interleaved rounds — NOT a timing verdict)

| Endpoint | Mode | Round 3 Quiet RPS | Indicative After RPS | Indicative After P99 | Drops | Errors |
|---|---|---:|---:|---:|---:|---:|
| `GET /health` | `pulse-default-pg` | 98.3% | 92.3% (84.2 / 92.3 / 97.1%) | 1.096× | 0 | 0 |
| `GET /health` | `pulse-redis-default` | 99.7% | 80.5% (89.0 / 75.0 / 80.5%) | 1.337× | 0 | 0 |
| `GET /health` | `telescope-default-pg` | 104.2% | 97.8% (104.3 / 90.7 / 97.8%) | 1.002× | 998,284 | 0 |
| `GET /api/v1/users/42` | `pulse-default-pg` | 88.4% *(miss)* | **92.8%** (92.8 / 100.4 / 86.2%) | 1.038× | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-redis-default` | 90.5% | **97.4%** (95.7 / 103.0 / 97.4%) | 1.007× | 0 | 0 |
| `GET /api/v1/users/42` | `telescope-default-pg` | 85.7% | **91.4%** (91.4 / 96.3 / 86.9%) | 1.016× | 870,290 | 0 |
| `POST /api/v1/users` | `pulse-default-pg` | 87.4% *(miss)* | **93.9%** (93.2 / 93.9 / 94.3%) | 1.019× | 0 | 0 |
| `POST /api/v1/users` | `pulse-redis-default` | 89.1% *(miss)* | **91.2%** (88.4 / 91.2 / 95.8%) | 1.057× | 0 | 0 |
| `POST /api/v1/users` | `telescope-default-pg` | 88.0% | 87.6% (85.0 / 89.6 / 87.6%) | 1.044× | 746,448 | 0 |
| `GET /api/v1/posts` | `pulse-default-pg` | 97.6% | **100.6%** (100.6 / 98.5 / 102.7%) | 0.942× | 0 | 0 |
| `GET /api/v1/posts` | `pulse-redis-default` | 92.5% | **99.8%** (99.8 / 97.9 / 100.2%) | 0.988× | 0 | 0 |
| `GET /api/v1/posts` | `telescope-default-pg` | 89.7% | **90.5%** (93.1 / 90.5 / 81.1%) | 1.493× | 213,576 | 0 |

**Timing verdict.** [Linux Round 4](../../m28-bench/linux-3/README.md) confirmed the three throughput improvements. Two default Pulse Health tails missed the rule.

### Post-review re-verification

After overriding `Equals`, `GetHashCode`, and `PrintMembers`, restoring the 6-argument `long` constructor alongside the 5-argument lazy constructor, and keeping `long.MinValue` as the reserved uncomputed sentinel (preserving the 64 B object size with cached-after-first-read semantics), the Server GC BenchmarkDotNet microbenchmark (`taskset -c 0-7,10-15`, `MemoryDiagnoser`) confirmed unchanged allocation and speed:

- `PulseDefault_1T`: **34.05 ns**, **120 B** allocated
- `PulseDefault_16T`: **9.88 ns/op**, **120 B** allocated

## Quiet Linux confirmation · 2026-12-21

On the [same machine](../../linux-bench/baseline-4/README.md), [Round 4](../../m28-bench/linux-3/README.md) measured `ba4ccdf` with the original 3 s warmup, 6 s timed windows and 16 workers. These paired medians supersede the indicative HTTP timings above.

| Pulse default cell | Round 3 throughput | Round 4 throughput | Round 3 P99 | Round 4 P99 |
|---|---:|---:|---:|---:|
| User GET, PostgreSQL | 88.4% | 96.1% | 1.088× | 0.982× |
| User POST, PostgreSQL | 87.4% | 98.5% | 1.088× | 1.028× |
| User POST, Redis | 89.1% | 93.5% | 1.089× | 1.066× |
| Health, PostgreSQL | 98.3% | 90.1% | 1.033× | **1.149×** |
| Health, Redis | 99.7% | 92.9% | 0.993× | **1.103×** |

**Pulse needs revision.** All eight throughput medians clear 90% across seven pairs. Allocations stay near +120 B/request on non-DB endpoints and +5.7–5.8% on Posts. Both Health tails miss 1.10×. [Controls](../../m28-bench/linux-3/README.md#diagnostics) found 64 B for the event and 56 B in dispatch, higher GC time and first-window variability. They did not reproduce the full HTTP gap.

**Telescope stays kept for production-disabled use** at 98.6–108.8% throughput and 0.936–1.027× P99 over five pairs. With default watchers, PostgreSQL User moves from 85.7% to 90.2%, but Create still misses at 86.8%. Active Posts reaches 89.5% / 82.8% and 1.531× / 1.570× P99 (PostgreSQL / SQLite), with drops on both backends.
