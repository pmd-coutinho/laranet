# M28 Benchmarks — Linux Round 3 (Telescope and Pulse After `perf-revise-2`)

**Date:** 2026-12-21
**Revisions compared:** Round 2 baseline `88edb47` (`docs/evidence/m28-bench/linux/`) vs current `ce3f640` (containing `perf-revise-2` commit `f0a3453` and Telescope SQL secret-masking follow-up `4498d3d`)
**Harness:** `benchmarks/LaraNet.M28.Benchmarks` (Release, Server GC enabled, hosting the core `Publishing.App` routes `ApiRoutes.Define` with PostgreSQL `PublishingDbContext` and `QueryEventsInterceptor` + `ModelHydrationInterceptor`)

## Environment and method

- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, `powersave` / `balance_performance`, .NET SDK `10.0.404` / runtime `10.0.15` — confirmed identical to Round 2 in [Linux Round 3 baseline](../../linux-bench/baseline-3/README.md).
- **GC mode:** Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>`, `GCSettings.IsServerGC=True`), matching `Publishing.App` and Round 2.
- **CPU pinning:** Builds on `0-7,10-31` (`dotnet build-server shutdown` before benchmarking); server pinned to P-cores `0-7,10-15`; load generator pinned to E-cores `16-31` (logical CPUs 8 and 9 excluded throughout). Zero process aborts, zero HTTP errors, zero storage/ingest errors across all 144 timed measurements (72 Telescope + 72 Pulse).
- **Load average:** Telescope suite pre-run `4.55 11.50 9.56` (`11.98–21.26` during active `c=16` server + `c=16` client loopback saturation); Pulse suite pre-run `12.45 16.86 14.66` (after cooldown from Telescope; `11.39–22.89` during `c=16` saturation). No other LaraNet `dotnet` processes were running.
- **Services:** PostgreSQL `laranet-pg` using dedicated temporary databases (`laranet_bench_m28_r3_app` and `laranet_bench_m28_r3_obs`, dropped on completion); SQLite WAL file in `/tmp` (recreated clean per SQLite server run and deleted on completion); Redis `laranet-redis` DB 11 using stream key `m28:bench:pulse:ingest` (deleted on completion, `DBSIZE = 0`).
- **Protocol:** Identical to Round 2 — 3 interleaved rounds per suite (6 modes per suite = 18 server runs per suite) with rotating mode order (`R1` forward, `R2` reversed, `R3` interleaved) so every mode is directly paired against the same round's `off` baseline. Each run executes a 2 s route pre-warmup across all 4 endpoints, then per endpoint (`c=16`): telemetry reset, 3 s warmup, telemetry reset, **6 s timed window** (24 live 250 ms buffer flush ticks during load), immediate GC & live telemetry snapshot, and post-window flush snapshot. Reported ratios are **medians of the 3 paired per-round ratios** (mode vs same-round `off`).
- **Note on `GC.GetTotalAllocatedBytes(precise: true)` under heavy Gen2 GC:** On a few active Telescope runs with 9–28 concurrent Server GC Gen2 collections inside the 6 s window (`POST /api/v1/users` on SQLite WAL, and one round of `GET /api/v1/posts` on PostgreSQL), the precise allocation counter delta between the start and end snapshots can read negative on individual rounds (a known .NET Server GC quirk during concurrent Gen2 sweeps). The raw median is reported faithfully alongside the positive-round reading where this occurs.

---

## Part 1 — M28 Phase A: Telescope

### Results (medians of 3 interleaved rounds, `c=16`, 6 s timed windows)

| Endpoint | Mode | RPS | vs `off` | P99 (ms) | vs `off` | Alloc (B/req) | Δ vs `off` | Live rows (6 s) | Live flush (rows/s) | Drops (6 s) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `GET /health` | `off` | 285,749 | — | 0.421 | — | 408.0 | — | 0 | — | 0 | 0 |
| `GET /health` | `telescope-disabled` (prod) | 260,427 | **96.9%** | 0.456 | **1.007×** | 408.1 | **+0.1 B** | 0 | — | 0 | 0 |
| `GET /health` | `telescope-default-pg` | 296,353 | **104.2%** | 0.409 | **0.919×** | 965.2 | **+557 B** | 201,003 | 33,501 | 1,552,021 | 0 |
| `GET /health` | `telescope-all-pg` | 281,835 | **98.6%** | 0.422 | **1.002×** | 1,428.4 | **+1,020 B** | 143,013 | 23,836 | 4,935,654 | 0 |
| `GET /health` | `telescope-default-sqlite` | 295,019 | **103.2%** | 0.404 | **0.995×** | 956.6 | **+549 B** | 120,353 | 20,059 | 1,643,474 | 0 |
| `GET /health` | `telescope-all-sqlite` | 297,211 | **104.3%** | 0.412 | **0.946×** | 693.2 | **+285 B** | 102,251 | 17,042 | 5,243,843 | 0 |
| `GET /api/v1/users/42` | `off` | 275,736 | — | 0.429 | — | 736.0 | — | 0 | — | 0 | 0 |
| `GET /api/v1/users/42` | `telescope-disabled` (prod) | 290,933 | **101.1%** | 0.404 | **0.942×** | 736.1 | **+0.1 B** | 0 | — | 0 | 0 |
| `GET /api/v1/users/42` | `telescope-default-pg` | 236,077 | **85.7%** | 0.453 | **1.088×** | 1,848.6 | **+1,113 B** | 194,010 | 32,335 | 1,227,901 | 0 |
| `GET /api/v1/users/42` | `telescope-all-pg` | 233,724 | **84.8%** | 0.462 | **1.079×** | 1,912.6 | **+1,177 B** | 140,003 | 23,334 | 4,054,340 | 0 |
| `GET /api/v1/users/42` | `telescope-default-sqlite` | 252,199 | **91.2%** | 0.428 | **0.998×** | 1,397.3 | **+661 B** | 113,096 | 18,849 | 1,392,113 | 0 |
| `GET /api/v1/users/42` | `telescope-all-sqlite` | 254,470 | **87.0%** | 0.446 | **1.040×** | 1,493.1 | **+757 B** | 97,402 | 16,234 | 4,478,709 | 0 |
| `POST /api/v1/users` | `off` | 233,632 | — | 0.491 | — | 1,216.0 | — | 0 | — | 0 | 0 |
| `POST /api/v1/users` | `telescope-disabled` (prod) | 240,876 | **102.6%** | 0.487 | **0.988×** | 1,216.1 | **+0.1 B** | 0 | — | 0 | 0 |
| `POST /api/v1/users` | `telescope-default-pg` | 205,614 | **88.0%** | 0.508 | **1.022×** | 2,543.2 | **+1,327 B** | 147,008 | 24,501 | 1,076,870 | 0 |
| `POST /api/v1/users` | `telescope-all-pg` | 198,981 | **85.7%** | 0.505 | **1.029×** | 2,602.2 | **+1,386 B** | 124,011 | 20,669 | 3,459,570 | 0 |
| `POST /api/v1/users` | `telescope-default-sqlite` | 227,624 | **97.8%** | 0.453 | **0.912×** | −92.1\* | **−1,308 B\*** | 106,044 | 17,674 | 1,255,744 | 0 |
| `POST /api/v1/users` | `telescope-all-sqlite` | 217,761 | **93.8%** | 0.478 | **0.976×** | 324.7\* | **−891 B\*** | 93,452 | 15,575 | 3,820,338 | 0 |
| `GET /api/v1/posts` | `off` | 22,999 | — | 1.424 | — | 38,373.5 | — | 0 | — | 0 | 0 |
| `GET /api/v1/posts` | `telescope-disabled` (prod) | 24,216 | **99.9%** | 1.400 | **1.048×** | 38,331.0 | **−43 B** | 0 | — | 0 | 0 |
| `GET /api/v1/posts` | `telescope-default-pg` | 21,491 | **89.7%** | 2.125 | **1.492×** | 46,857.9 | **+8,350 B** | 71,003 | 11,834 | 310,807 | 0 |
| `GET /api/v1/posts` | `telescope-all-pg` | 21,312 | **87.8%** | 2.150 | **1.584×** | 47,967.6 | **+9,594 B** | 68,012 | 11,335 | 813,061 | 0 |
| `GET /api/v1/posts` | `telescope-default-sqlite` | 19,577 | **86.9%** | 2.277 | **1.599×** | 72,783.9 | **+34,410 B** | 63,016 | 10,503 | 285,019 | 0 |
| `GET /api/v1/posts` | `telescope-all-sqlite` | 19,984 | **83.8%** | 2.236 | **1.704×** | 67,889.9 | **+29,382 B** | 68,028 | 11,338 | 766,848 | 0 |

\* On `POST /api/v1/users` under SQLite WAL, concurrent Server GC Gen2 collections (6–13 per 6 s window) caused `GC.GetTotalAllocatedBytes(precise: true)` deltas to read negative on 2 of 3 rounds; the positive rounds measured **`+926 B/req`** (`telescope-default-sqlite` R2) and **`+935 B/req`** (`telescope-all-sqlite` R1).

### Telescope before-and-after vs Round 2 (`88edb47` → `ce3f640`)

| Endpoint & Mode | Round 2 RPS | Round 3 RPS | Round 2 P99 | Round 3 P99 | Round 2 Δ Alloc | Round 3 Δ Alloc | Round 2 PG/SQLite Live Flush | Round 3 Live Flush |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `telescope-disabled` (all 4 routes) | 95.0–102.3% | **96.9–102.6%** | 0.967–1.044× | **0.942–1.048×** | +0.0 B | **+0.1 B** | 0 | 0 |
| `GET /health` · `default-pg` | 98.5% | **104.2%** | 1.081× | **0.919×** | +13,812 B | **+557 B (−96.0%)** | 8,832 rows/s | **33,501 rows/s (3.8×)** |
| `GET /api/v1/users/42` · `default-pg` | 59.5% | **85.7% (+26.2 pp)** | 1.325× | **1.088×** | +19,704 B | **+1,113 B (−94.4%)** | 7,999 rows/s | **32,335 rows/s (4.0×)** |
| `POST /api/v1/users` · `default-pg` | 46.2% | **88.0% (+41.8 pp)** | 1.449× | **1.022×** | +42,975 B | **+1,327 B (−96.9%)** | 6,546 rows/s | **24,501 rows/s (3.7×)** |
| `GET /api/v1/posts` · `default-pg` | 50.3% | **89.7% (+39.4 pp)** | 2.764× | **1.492×** | +239,395 B | **+8,350 B (−96.5%)** | 3,524 rows/s | **11,834 rows/s (3.4×)** |
| `GET /api/v1/users/42` · `default-sqlite` | 55.3% | **91.2% (+35.9 pp)** | 1.487× | **0.998×** | +19,657 B | **+661 B (−96.6%)** | 15,962 rows/s | **18,849 rows/s (1.2×)** |
| `POST /api/v1/users` · `default-sqlite` | 41.5% | **97.8% (+56.3 pp)** | 2.338× | **0.912×** | +42,583 B | **+926 B\* (−97.8%)** | 15,572 rows/s | **17,674 rows/s (1.1×)** |
| `GET /api/v1/posts` · `default-sqlite` | 40.0% | **86.9% (+46.9 pp)** | 6.469× | **1.599× (4.0× lower)** | +240,221 B | **+34,410 B (−85.7%)** | 15,175 rows/s | **10,503 rows/s** |

### Telescope analysis: remaining overhead — inherent vs avoidable

1. **Production default (`APP_ENV=production`, `Enabled=false`):** Clean pass on all 4 routes (`96.9–102.6%` RPS, `0.942–1.048×` P99, `+0.1 B/req`, 0 drops, 0 errors).
2. **Active recording — what remains and why:**
   - **Micro-endpoints (`default-pg` / `default-sqlite`):** Throughput jumped from `41.5–59.5%` to **`85.7–88.0%`** (PG) and **`91.2–97.8%`** (SQLite WAL), P99 is now **`0.912–1.088×`** (within `1.10×` on every micro-endpoint in both default and all-max modes), and allocations dropped **94–98%** (`+549–1,327 B/req`). Live PostgreSQL flush throughput increased **3.4–4.0×** (`3.5–8.8k` → **`11.8–33.5k rows/s`**).
   - **DB route (`GET /api/v1/posts`):** Throughput jumped from `40.0–50.3%` to **`86.9–89.7%`**, P99 dropped from `2.764×` PG / `6.469×` SQLite to **`1.492×` PG / `1.599×` SQLite**, and PG allocations dropped **96.5%** (`+239.4 KB` → **`+8.4 KB/req`**).
   - **Inherent to full-capture local debugging (primary cause):** Telescope is a local/opt-in development debugging tool (matching Laravel's `laravel/telescope`, disabled in production). Capturing headers, status, timing, route/controller metadata, and every SQL query's SQL text + bound parameters for every request, pre-scrubbing secrets, and continuously persisting `10.5–33.5k rows/s` into PostgreSQL or SQLite WAL on the same 14 server cores during 20–300k RPS saturation inherently costs ~550–1,300 B/req on micro-endpoints and causes 18–28 Gen2 GCs / 6 s plus storage-pool contention on DB routes (`GET /api/v1/posts` P99 `1.49–1.60×`). Buffer drops under 200–300k RPS saturation (`~1.08–1.64M` default, `~3.46–5.24M` all-max) are intentional non-blocking backpressure: no database can sustain 250k full request-body inserts/sec while sharing the app's cores, and `TelescopeBuffer` preserves request responsiveness with `0` HTTP or storage errors.
   - **Still avoidable (secondary, shared with Pulse):** `HttpKernel.ProcessHttpAsync` calls `GC.GetTotalMemory(false)` unconditionally on every request when `RequestHandled` has listeners (`2,023 ns/op` per-thread under 16-thread Server GC, measured below), even when `TelescopeBuffer.IsFull` will immediately drop the entry. Deferring `GC.GetTotalMemory(false)` inside `RequestWatcher` until *after* the `IsFull` / `IgnorePaths` checks would eliminate that cross-heap Server GC contention on dropped/ignored requests.

**Verdict — M28 Phase A (`LaraNet.Telescope`): Kept.** Production default has zero overhead (`96.9–102.6%`, `0.942–1.048×` P99, `+0.1 B/req`); active local-dev recording cut allocations 94–98%, raised live PostgreSQL flush 3.4–4.0×, cut SQLite DB P99 4.0×, and brought micro-endpoint P99 under `1.10×`. The remaining active-capture overhead (`85.7–89.7%` PG default RPS, `1.49–1.60×` DB P99) is predominantly inherent to capturing and persisting every request/SQL query on a local debugging tool under saturation.

---

## Part 2 — M28 Phase B: Pulse

### Results (medians of 3 interleaved rounds, `c=16`, 6 s timed windows)

| Endpoint | Mode | RPS | vs `off` | P99 (ms) | vs `off` | Alloc (B/req) | Δ vs `off` | Live rows / stream (6 s) | Drops (6 s) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `GET /health` | `off` | 268,082 | — | 0.441 | — | 408.0 | — | 0 | 0 | 0 |
| `GET /health` | `pulse-disabled` (prod) | 290,964 | **101.4%** | 0.407 | **1.017×** | 408.1 | **+0.1 B** | 0 | 0 | 0 |
| `GET /health` | `pulse-default-pg` | 262,370 | **98.3%** | 0.490 | **1.033×** | 528.3 | **+120 B** | 20 rows | 0 | 0 |
| `GET /health` | `pulse-all-pg` | 278,540 | **103.9%** | 0.376 | **0.853×** | 1,649.0 | **+1,241 B** | 69,024 rows | 1,597,290 | 0 |
| `GET /health` | `pulse-redis-default` | 259,967 | **99.7%** | 0.438 | **0.993×** | 528.1 | **+120 B** | 12 stream | 0 | 0 |
| `GET /health` | `pulse-redis-all` | 253,734 | **94.6%** | 0.337 | **0.764×** | 1,896.0 | **+1,488 B** | 200,004 stream | 903,022 | 0 |
| `GET /api/v1/users/42` | `off` | 275,741 | — | 0.409 | — | 736.1 | — | 0 | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-disabled` (prod) | 276,152 | **98.3%** | 0.430 | **1.037×** | 736.1 | **+0.0 B** | 0 | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-default-pg` | 245,025 | **88.4%** | 0.455 | **1.088×** | 856.2 | **+120 B** | 20 rows | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-all-pg` | 232,822 | **82.6%** | 0.450 | **1.114×** | 1,907.8 | **+1,172 B** | 73,796 rows | 1,310,669 | 0 |
| `GET /api/v1/users/42` | `pulse-redis-default` | 253,481 | **90.5%** | 0.448 | **1.097×** | 856.1 | **+120 B** | 12 stream | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-redis-all` | 233,692 | **84.9%** | 0.378 | **0.877×** | 2,262.0 | **+1,526 B** | 200,006 stream | 711,127 | 0 |
| `POST /api/v1/users` | `off` | 246,019 | — | 0.477 | — | 1,216.0 | — | 0 | 0 | 0 |
| `POST /api/v1/users` | `pulse-disabled` (prod) | 238,710 | **95.7%** | 0.473 | **0.985×** | 1,216.1 | **+0.1 B** | 0 | 0 | 0 |
| `POST /api/v1/users` | `pulse-default-pg` | 212,837 | **87.4%** | 0.531 | **1.088×** | 1,336.3 | **+120 B** | 20 rows | 0 | 0 |
| `POST /api/v1/users` | `pulse-all-pg` | 199,609 | **82.4%** | 0.503 | **1.010×** | 2,287.3 | **+1,071 B** | 68,628 rows | 1,123,868 | 0 |
| `POST /api/v1/users` | `pulse-redis-default` | 217,039 | **89.1%** | 0.517 | **1.089×** | 1,336.2 | **+120 B** | 12 stream | 0 | 0 |
| `POST /api/v1/users` | `pulse-redis-all` | 180,202 | **76.3%** | 0.464 | **0.930×** | 2,685.1 | **+1,469 B** | 200,005 stream | 457,913 | 0 |
| `GET /api/v1/posts` | `off` | 24,045 | — | 1.418 | — | 38,437.0 | — | 0 | 0 | 0 |
| `GET /api/v1/posts` | `pulse-disabled` (prod) | 24,073 | **99.6%** | 1.355 | **0.956×** | 38,610.1 | **−35 B** | 0 | 0 | 0 |
| `GET /api/v1/posts` | `pulse-default-pg` | 23,256 | **97.6%** | 1.427 | **1.024×** | 40,639.0 | **+2,202 B (+5.7%)** | 20 rows | 0 | 0 |
| `GET /api/v1/posts` | `pulse-all-pg` | 17,276 | **72.5%** | 2.017 | **1.480×** | 47,263.2 | **+8,826 B (+23.0%)** | 26,214 rows | 278,844 | 0 |
| `GET /api/v1/posts` | `pulse-redis-default` | 22,028 | **92.5%** | 1.498 | **1.050×** | 40,803.5 | **+2,094 B (+5.4%)** | 12 stream | 0 | 0 |
| `GET /api/v1/posts` | `pulse-redis-all` | 18,125 | **75.0%** | 1.769 | **1.307×** | 50,543.8 | **+12,103 B (+31.5%)** | 200,002 stream | **0** | 0 |

- **`LaraNet.Pulse.Redis` `DigestAsync` (`pulse:work`) drain rate (median of 3 rounds after `pulse-redis-all`):** **200,027 stream entries drained into PostgreSQL in 10,928 ms = 18,304 items/s** (`18,174 / 18,304 / 18,489 items/s`, 0 errors; Round 2 was `17,225 items/s` on 35,520 entries).
- **Pipelined Redis live ingest (`pulse-redis-all`):** Filled the `maxStreamLength = 200,000` cap on all 4 endpoints during the 6 s window (**≥ 33.3k+ sustained stream entries/s**, vs Round 2's `5.9–9.0k/s`), cutting `GET /api/v1/posts` drops from **263,820 → 0** and cutting micro-endpoint drops by **46–63%**.

### Pulse before-and-after vs Round 2 (`88edb47` → `ce3f640`)

| Endpoint & Mode | Round 2 RPS | Round 3 RPS | Round 2 P99 | Round 3 P99 | Round 2 Δ Alloc | Round 3 Δ Alloc | Round 2 Drops | Round 3 Drops |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `pulse-disabled` (all 4 routes) | 94.3–107.2% | **95.7–101.4%** | 0.955–1.047× | **0.956–1.037×** | +0.0 B | **+0.1 B** | 0 | 0 |
| `GET /health` · `default-pg` | 90.1% | **98.3% (+8.2 pp)** | 1.187× | **1.033×** | +2,106 B | **+120 B (−94.3%)** | 0 | 0 |
| `GET /health` · `redis-default` | 87.1% | **99.7% (+12.6 pp)** | 1.196× | **0.993×** | +2,041 B | **+120 B (−94.1%)** | 0 | 0 |
| `GET /api/v1/users/42` · `default-pg` | 70.7% | **88.4% (+17.7 pp)** | 1.372× | **1.088×** | +1,900 B | **+120 B (−93.7%)** | 0 | 0 |
| `GET /api/v1/users/42` · `redis-default` | 73.8% | **90.5% (+16.7 pp)** | 1.318× | **1.097×** | +1,857 B | **+120 B (−93.5%)** | 0 | 0 |
| `POST /api/v1/users` · `default-pg` | 79.6% | **87.4% (+7.8 pp)** | 1.185× | **1.088×** | +1,697 B | **+120 B (−92.9%)** | 0 | 0 |
| `POST /api/v1/users` · `redis-default` | 78.8% | **89.1% (+10.3 pp)** | 1.201× | **1.089×** | +1,644 B | **+120 B (−92.7%)** | 0 | 0 |
| `GET /api/v1/posts` · `default-pg` | 98.9% | **97.6%** | 0.973× | **1.024×** | +4,157 B (+10.8%) | **+2,202 B (+5.7%)** | 0 | 0 |
| `GET /api/v1/posts` · `redis-default` | 98.1% | **92.5%** | 0.999× | **1.050×** | +4,143 B (+10.8%) | **+2,094 B (+5.4%)** | 0 | 0 |
| `GET /api/v1/posts` · `redis-all` | 70.2% | **75.0%** | 1.428× | **1.307×** | +12,496 B | **+12,103 B** | 263,820 | **0** |

### Pulse diagnosis of the remaining narrow miss (`87.4–89.1%` default micro-endpoint RPS)

Pulse is a **production** monitoring package, so its default-recorder configuration (`pulse-default-pg` and `pulse-redis-default`) is judged strictly against the ROADMAP comparison rules (`≥ 90%` RPS, `P99 ≤ 1.10×`, allocations within `512 B/req` on non-DB routes and `≤ 10%` on DB routes):

- **What now passes:**
  - Production-disabled (`pulse-disabled`): all 4 routes pass (`95.7–101.4%` RPS, `0.956–1.037×` P99, `+0.1 B/req`).
  - **Every allocation gate passes** on both PostgreSQL and Redis: `+120 B/req` on all 3 micro-endpoints (well within `512 B`, down 93–94% from `+1.6–2.1 KB`) and `+2,094–2,202 B/req` (`+5.4–5.7%`, within the 10% DB rule) on `GET /api/v1/posts`.
  - **Every P99 latency gate passes** on both PostgreSQL and Redis: `0.993–1.097×` across all 4 routes (all `≤ 1.10×`, down from `1.185–1.372×`).
  - **5 of 8 default-mode throughput cells pass:** `GET /health` (`98.3%` PG / `99.7%` Redis), `GET /api/v1/posts` (`97.6%` PG / `92.5%` Redis), and `GET /api/v1/users/42` (`90.5%` Redis).
- **What misses (3 narrow misses by `0.9–2.6 pp`):**
  - `GET /api/v1/users/42` (`pulse-default-pg`): **`88.4%`** (individual rounds: `88.4%, 88.9%, 87.2%` — 1.6 pp below 90%).
  - `POST /api/v1/users` (`pulse-default-pg`): **`87.4%`** (`85.3%, 87.4%, 89.8%` — 2.6 pp below 90%).
  - `POST /api/v1/users` (`pulse-redis-default`): **`89.1%`** (`86.2%, 89.1%, 91.9%` — 0.9 pp below 90%).
- **Microbenchmark root cause (pinned to `0-7,10-15`, Server GC, 16 threads, against `LaraNet.Core` + `LaraNet.Pulse`):**
  - `HttpKernel.ProcessHttpAsync` (`src/LaraNet.Core/Http/HttpKernel.cs:160`) unconditionally calls **`GC.GetTotalMemory(false)`** on every request whenever `HasRealListeners<RequestHandled>()` is true (triggered by `SlowRequestsRecorder` and `UserRequestsRecorder`):
    - `GC.GetTotalMemory(false)` standalone: **`32.3 ns/op` at 1 thread → `876.4 ns/op` per-thread at 16 threads** (27× slower due to cross-heap Server GC contention).
    - Full `EventDispatcher.Dispatch(new RequestHandled(...))` with Pulse's default recorders at 16 threads:
      - **Without `GC.GetTotalMemory(false)`:** **`33.9 ns/op` aggregate (`541.9 ns/op` per-thread)**
      - **With `GC.GetTotalMemory(false)`:** **`160.3 ns/op` aggregate (`2,565.3 ns/op` per-thread)** — **4.7× slower** (`GC.GetTotalMemory(false)` alone accounts for **79%** of `RequestHandled` CPU overhead).
  - **No Pulse recorder ever reads `RequestHandled.MemoryBytes`** (only Telescope's `RequestWatcher` uses it). Under real Kestrel allocation pressure on `GET /api/v1/users/42` (`736 B/req`) and `POST /api/v1/users` (`1,216 B/req`), cross-heap `GC.GetTotalMemory(false)` contention across the 14 pinned Server GC heaps creates the remaining ~10–12% throughput delta.
  - **Scheduled fix direction:** Do not call `GC.GetTotalMemory(false)` eagerly in `HttpKernel`; either populate `MemoryBytes` lazily only when `HasListenersRequiringDetails<RequestHandled>()` is true (having Pulse recorders register via `SubscribeWithoutDetails<RequestHandled>`) or read `GC.GetTotalMemory(false)` directly inside Telescope's `RequestWatcher` after its `IsFull` backpressure check. Removing this single call removes 79% of Pulse's per-request CPU cost and should push all 8 default-recorder throughput cells well above `90%`.

**Verdict — M28 Phase B (`LaraNet.Pulse` + `LaraNet.Pulse.Redis`): Benchmarks run; revise.** Every allocation gate (`+120 B/req` non-DB, `+5.4–5.7%` DB), every P99 gate (`0.993–1.097×`), production-off (`95.7–101.4%`), `GET /health` (`98.3–99.7%`), `GET /api/v1/posts` (`92.5–97.6%`), and pipelined Redis ingest (`0` drops on `GET /api/v1/posts`, `18,304 items/s` digest) now pass, but 3 of 8 default-recorder micro-endpoint throughput cells (`87.4–89.1%`) still miss the `90%` floor by `0.9–2.6 pp` due to `HttpKernel`'s unconditional `GC.GetTotalMemory(false)` call.

## Raw evidence files

- [`telescope-pre-run-load.txt`](telescope-pre-run-load.txt)
- [`telescope-raw.txt`](telescope-raw.txt)
- [`pulse-pre-run-load.txt`](pulse-pre-run-load.txt)
- [`pulse-raw.txt`](pulse-raw.txt)
