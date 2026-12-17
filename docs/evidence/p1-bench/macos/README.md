# P1 · Performance fixes rerun on macOS

**Date:** 2026-12-17  
**Before (base):** `c364ca8` (immediately before P1 `4c7ada8`)  
**After (candidate):** `c1ccb00` (`main` with P1 `4c7ada8` and M20 benchmarks)

These results are **not comparable in absolute terms** with Linux results; only the paired before/after ratios (and ratios against references measured on this same machine) are comparable.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`), `arm64`, on AC power, kept awake with `caffeinate -dimsu` for every run.
- **Toolchain:** .NET SDK 10.0.405 (runtime 10.0.16, Homebrew `dotnet@10`), Release builds; Apple Command Line Tools `26.6.0.0.1781586589` (macOS SDK 26.5).
- **GC mode:** Concurrent Workstation GC for BenchmarkDotNet (`LaraNet.Backlog.Benchmarks`, `LaraNet.Mail.Benchmarks`); Server GC for `Publishing.App` HTTP hosts (`pages` and `policy`); both Workstation GC (`laranet-wks`) and Server GC (`laranet`) for the 10-minute `BroadcastSoak` runs.
- **No core pinning:** macOS does not support thread-to-core pinning (`taskset` is unavailable). Only the benchmark server and load generator were active during measurements; pre-run load averages and top CPU users are recorded in [`pre-bdn-load.txt`](pre-bdn-load.txt), [`pre-http-load.txt`](pre-http-load.txt) and [`pre-soak-load.txt`](pre-soak-load.txt).
- **Native services (Homebrew):** PostgreSQL 17.12 (`127.0.0.1:5432`, `laranet_test` and temporary `laranet_bench_backlog`), Redis 8.12.2 (`127.0.0.1:6379`). `LC_ALL=en_US.UTF-8`.
- **Harness note:** `benchmarks/LaraNet.LoadRunner/Program.cs` (`ValidatePolicyBehaviorAsync`) gained a single retry on preflight SQL-count checks because M16's in-process queue worker polls PostgreSQL once per second and collided with 0-SQL preflight assertions.

## 1. BenchmarkDotNet (paired `c364ca8` → `c1ccb00`)

3 warmup, 10 iterations, 1 launch, `[MemoryDiagnoser]`. Raw reports in [`bdn/`](bdn/).

### M17 · Guards (`GuardBenchmarks`)

| Method | Before (`c364ca8`) | After (`c1ccb00`) | Time ratio | Alloc delta | After vs hand-written |
|---|---:|---:|---:|---:|---:|
| `NoAuth` | 103.4 ns, 480 B | 100.8 ns, 504 B | 0.97× | +24 B | — |
| `HandWrittenBearer` | 635.6 ns, 480 B | 641.0 ns, 504 B | 1.01× | +24 B | 1.00× |
| `TokenGuard` | 857.9 ns, 2,456 B | **600.6 ns, 1,264 B** | **0.70×** | **−1,192 B (−49%)** | **0.94×, +760 B** |
| `SanctumGuard` | 1,138.6 ns, 2,688 B | **929.1 ns, 1,272 B** | **0.82×** | **−1,416 B (−53%)** | **1.45×, +768 B** |

### M15 · Validation (`ValidationBenchmarks`, `CreateIssueRequest`)

| Input | Before (`c364ca8`) | After (`c1ccb00`) | Time ratio | Alloc delta | After vs FluentValidation / DataAnnotations |
|---|---:|---:|---:|---:|---|
| Passing (`Valid=True`) | 2,479.7 ns, 7,568 B | **560.8 ns, 1,720 B** | **0.23×** | **−5,848 B (−77%)** | 4.25× Fluent (131.9 ns, 600 B); **0.68× DataAnnotations** (821.5 ns, 1,840 B) |
| Failing (`Valid=False`) | 12,284.1 ns, 21,408 B | **7,117.0 ns, 12,296 B** | **0.58×** | **−9,112 B (−43%)** | 12.3× Fluent (576.4 ns, 2,384 B); 8.1× DataAnnotations (873.8 ns, 2,544 B) |

### M14 · Translations (`TranslationBenchmarks`)

| Method | Locale | Before (`c364ca8`) | After (`c1ccb00`) | Time ratio | After vs `IStringLocalizer` (`.resx`) |
|---|---|---:|---:|---:|---:|
| `LaraNetPlain` | en | 25.76 ns, 0 B | 24.64 ns, 0 B | 0.96× | 0.42× (58.99 ns, 136 B) |
| `LaraNetPlain` | pt | 34.45 ns, 0 B | 31.71 ns, 0 B | 0.92× | 0.54× (58.51 ns, 136 B) |
| `LaraNetPlaceholders` | en | 168.17 ns, 64 B | 157.69 ns, 64 B | 0.94× | 1.36× (116.24 ns, 224 B) |
| `LaraNetPlaceholders` | pt | 170.20 ns, 64 B | 162.82 ns, 64 B | 0.96× | 1.40× (116.56 ns, 224 B) |
| `LaraNetPlural` | en | 371.42 ns, 936 B | **82.77 ns, 64 B** | **0.22×** | **0.83×** (99.97 ns, 256 B) |
| `LaraNetPlural` | pt | 391.31 ns, 928 B | **79.85 ns, 56 B** | **0.20×** | **0.81×** (98.46 ns, 248 B) |

### M18 · Mail rendering (`MailBenchmarks`)

| Method | Before (`c364ca8`) | After (`c1ccb00`) | Time ratio | Alloc delta |
|---|---:|---:|---:|---:|
| `RenderHtml` | 304.0 µs, 694.41 KB | **147.9 µs, 377.95 KB** | **0.49×** | **−316.5 KB (−46%)** |
| `SendToArrayMailer` | 436.7 µs, 1,241.71 KB | **279.2 µs, 925.17 KB** | **0.64×** | **−316.5 KB (−25%)** |

## 2. LoadRunner `pages` (M14 + M17, 3 interleaved pairs)

`SUITE=pages LAST_RUN=3 LARANET_BENCH_CACHE_STORE=null` (32 workers, pool 32, 5 s warmup, 10 s load). Summary in [`pages/summary.md`](pages/summary.md).

| Scenario | Throughput (`c1ccb00`/`c364ca8`) | P99 ratio | B/req before → after | B/req delta |
|---|---:|---:|---:|---:|
| M10 1 (post list, 10 posts) | 101.2% | 0.963× | 73,147 → 70,371 | **−2,723 B** |
| M10 2 (post list, 100 posts) | 102.2% | 0.978× | 81,116 → 70,276 | **−10,840 B** |
| M10 3 (encoding-heavy list, 100 posts) | 102.4% | 0.990× | 106,992 → 83,972 | **−23,062 B** |
| M10 4 (edit form) | 99.7% | 1.030× | 38,128 → 37,152 | −974 B |
| M10 5 (edit form, errors + old input) | 100.6% | 1.005× | 41,712 → 40,735 | −976 B |
| M10 6 (home page) | 99.3% | 0.894× | 24,011 → 23,037 | −976 B |
| M10 7 (404 error page) | 98.0% | 1.006× | 34,604 → 33,629 | −978 B |
| M10 8 (form cycle: GET + PUT + redirect) | 100.8% | 1.144× | 142,299 → 136,963 | −5,336 B |

- **M14:** The 100-post list regressions (+10.3 KB and +22.4 KB, encoding-heavy P99 1.159×) are completely eliminated (−10,840 B and −23,062 B; P99 0.978× and 0.990×).
- **M17:** Signed-in pages save ~976 B/req (~24% of M17's original ~4 KB delta over M9), leaving ~3 KB/req above M9's hand-written login.

## 3. LoadRunner `policy` (M15, 3 interleaved pairs)

`SETS=policy LAST_RUN=3` (16 workers, pool 32, 5 s warmup, 10 s load). Summary in [`policy/summary.md`](policy/summary.md).

| Scenario | Throughput (`c1ccb00`/`c364ca8`) | P99 ratio | B/req before → after | B/req delta |
|---|---:|---:|---:|---:|
| M4 1 (owner draft edit 200) | 99.2% | 1.004× | 36,390 → 33,379 | **−3,074 B** |
| M4 2 (other author denied 403) | 100.2% | 1.025× | 21,133 → 18,069 | **−3,029 B** |
| M4 3 (anonymous denied 401) | 100.2% | 1.059× | 539 → 539 | 0 B |
| M4 4 (missing post 404) | 100.0% | 0.960× | 20,520 → 17,467 | **−3,021 B** |

- **M15:** Cuts ~3.0 KB/req across all validated routes (roughly half of M15's +6.25 KB delta against pre-M15 hand-written `Validate()`), leaving ~+3.2 KB/req over hand-written validation.

## 4. M12 10-minute BroadcastSoak (Workstation GC + Server GC)

`TARGETS="laranet-wks laranet" SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10`. Logs in [`m12-soak/`](m12-soak/).

| Run (`c1ccb00`) | Idle RSS | Settled RSS / conn | Broadcast RSS / conn (min 1 → 10) | Delivered | P50 | P90 | P99 | P99.9 | Server CPU |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Workstation GC (10 min) | 57.1 MB | 33.4 KB (34,206 B) | **47.2 → 49.1 KB** (flat) | 540,630 / 540,630 | 5.73 ms | 8.62 ms | 16.38 ms | 25.42 ms | 43.3 s |
| Server GC (10 min) | 59.0 MB | 31.4 KB (32,204 B) | 51.3 → 108.9 KB | 540,450 / 540,450 | 5.84 ms | 8.23 ms | 13.41 ms | 22.14 ms | 42.9 s |

Reference from the same Mac ([`m12-bench/macos/README.md`](../../m12-bench/macos/README.md)): Reverb 1.15.0 (`ExtEvLoop`) settled 22.5 KB/conn, broadcast 22.9 KB/conn (flat), P50 13.09 ms, P99 26.77 ms, CPU 50.3 s.
- **Workstation GC (full 10 min):** confirms the P1 GC guidance over a full 10-minute run (flat 47.2 → 49.1 KB/conn, down from 55.7 → 55.8 KB/conn before P1), 1.48× Reverb settled and **2.18×** Reverb under broadcast (still over the 1.5× memory keep criterion), with P50 0.44× and P99 0.61× Reverb.
- **Server GC (10 min):** settled 1.40× Reverb (31.4 KB/conn, down from 33.7 KB), plateaued at 102.6 KB/conn (min 6–9) and ended at 108.9 KB/conn (4.76× Reverb), P50 0.45× and P99 0.50× Reverb.
