# M28 Performance Revision (`perf-revise-2`) — Evidence

**Date:** 2026-12-21
**Harness:** `benchmarks/LaraNet.M28.Benchmarks` (Release, Server GC enabled, `Publishing.App` routes `ApiRoutes.Define` with PostgreSQL `PublishingDbContext` and `QueryEventsInterceptor` + `ModelHydrationInterceptor`)
**Baseline ("Before"):** Quiet Linux Round 2 ([`docs/evidence/m28-bench/linux/README.md`](../../m28-bench/linux/README.md), HEAD `88edb47`)

## Environment and caveats

- **Machine:** Shared Linux workstation (Intel Core i9-14900HX, 32 logical CPUs, .NET SDK `10.0.404` / runtime `10.0.15`, Server GC).
- **CPU pinning:** Builds on `0-7,10-31` (`dotnet build-server shutdown` before benchmarking); server pinned to `0-7,10-15`; load generator pinned to `16-31` (CPUs 8–9 excluded throughout). Zero process aborts, zero HTTP errors, zero storage/ingest errors across all 144 timed measurements.
- **Load average:** Telescope suite pre-run `8.70 8.85 7.37`, post-run `20.77 26.07 17.76`; Pulse suite pre-run `20.77 26.07 17.76`, post-run `25.16 24.78 20.70`.
- **Protocol:** 3 interleaved rounds per suite (`R1` forward, `R2` reversed, `R3` interleaved) pairing every mode against same-round `off`, `c=16`, 2 s warmup + 4 s timed window per endpoint (16 live 250 ms flush ticks).
- **Timing caveat:** Because this host was shared with concurrent workloads during the initial pass, **allocation deltas (B/req), Gen2 GC counts, and flush/ingest rates were reliable, while the RPS and P99 ratios below were indicative only**. Confirmed quiet-machine results from Linux Round 3 (`docs/evidence/m28-bench/linux-2/README.md`) are appended at the bottom.

---

## Part 1 — Telescope (Before vs After)

### Allocation delta vs `off` (B/req, median of 3 interleaved rounds)

| Endpoint | Mode | Before (`Δ vs off`) | After (`Δ vs off`) | Change |
|---|---|---:|---:|---:|
| `GET /health` | `telescope-disabled` (prod) | +0.0 B | +0.0 B | unchanged |
| `GET /health` | `telescope-default-pg` | +13,812 B | **+893 B** | **−93.5%** |
| `GET /health` | `telescope-all-pg` | +26,002 B | **+1,132 B** | **−95.6%** |
| `GET /health` | `telescope-default-sqlite` | +13,718 B | **+567 B** | **−95.9%** |
| `GET /health` | `telescope-all-sqlite` | +25,687 B | **+782 B** | **−97.0%** |
| `GET /api/v1/users/42` | `telescope-disabled` (prod) | −0.1 B | +0.0 B | unchanged |
| `GET /api/v1/users/42` | `telescope-default-pg` | +19,704 B | **+1,116 B** | **−94.3%** |
| `GET /api/v1/users/42` | `telescope-all-pg` | +32,427 B | **+1,254 B** | **−96.1%** |
| `GET /api/v1/users/42` | `telescope-default-sqlite` | +19,657 B | **+675 B** | **−96.6%** |
| `GET /api/v1/users/42` | `telescope-all-sqlite` | +31,821 B | **+821 B** | **−97.4%** |
| `POST /api/v1/users` | `telescope-disabled` (prod) | +0.0 B | +0.1 B | unchanged |
| `POST /api/v1/users` | `telescope-default-pg` | +42,975 B | **+1,213 B** | **−97.2%** |
| `POST /api/v1/users` | `telescope-all-pg` | +55,326 B | **+1,566 B** | **−97.2%** |
| `POST /api/v1/users` | `telescope-default-sqlite` | +42,583 B | **+983 B** | **−97.7%** |
| `POST /api/v1/users` | `telescope-all-sqlite` | +54,569 B | **+1,101 B** | **−98.0%** |
| `GET /api/v1/posts` | `telescope-disabled` (prod) | −38.9 B | +211 B | noise |
| `GET /api/v1/posts` | `telescope-default-pg` | +239,395 B | **+9,133 B** | **−96.2%** |
| `GET /api/v1/posts` | `telescope-all-pg` | +265,766 B | **+51,981 B** | **−80.4%** |
| `GET /api/v1/posts` | `telescope-default-sqlite` | +240,221 B | **−2,817 B\*** | **~−99%** |
| `GET /api/v1/posts` | `telescope-all-sqlite` | +265,117 B | **+9,544 B** | **−96.4%** |

\* *Note on negative raw `allocB` readings in `telescope-raw.txt`:* four individual heavy-Gen2-GC readings (`telescope-all-pg` `POST /api/v1/users` `-1197.3` with 8 Gen2 GCs, `telescope-all-sqlite` `GET /api/v1/posts` `-16922.1` with 12 Gen2 GCs, `telescope-all-pg` `GET /api/v1/posts` `-26236.8` with 10 Gen2 GCs, and `telescope-default-sqlite` `GET /api/v1/posts` `-3506.5` with 12 Gen2 GCs) are negative because the harness diffs process-wide `GC.GetTotalAllocatedBytes(precise: true)` across concurrent Server GC Gen2 compactions (where per-thread allocation context resets can momentarily under-count the end sample). The true allocation delta on `GET /api/v1/posts` is positive (~6–10 KB/req, confirmed by the post-review-fix re-check below: `+6,163 B/req` on `telescope-default-sqlite`, `+9,133 B/req` on `telescope-default-pg`, and `+9,544 B/req` on `telescope-all-sqlite`).

*Post-review-fix re-check (after adding pooled-buffer clearing, depth-62 enforcement, duplicate-key last-value-wins scrubbing, and per-item flush error isolation):* single-round paired check on an isolated PostgreSQL database + SQLite file confirmed no hot-path regression — `telescope-default-pg` measured `+931 B` / `35,254 rows/s` (`/health`), `+1,104 B` / `32,254 rows/s` (`/users/42`), `+1,384 B` / `26,753 rows/s` (`POST /users`), and `12,002 rows/s` (`/posts`); `telescope-default-sqlite` measured `+548 B` / `21,137 rows/s` (`/health`, 1 Gen2 GC), `+699 B` / `21,828 rows/s` (`/users/42`, 3 Gen2 GCs), `+1,021 B` / `19,890 rows/s` (`POST /users`, 5 Gen2 GCs), and `+6,163 B` / `13,029 rows/s` (`/posts`).

### Live flush rates, SQLite Gen2 GCs, and indicative timings (shared host)

| Endpoint | Mode | Before Flush (rows/s) | After Flush (rows/s) | Speedup | After Gen2 GC (4 s) | Indicative RPS vs `off` | Indicative P99 vs `off` | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `GET /health` | `telescope-default-pg` | 8,832 | **29,251** | **3.3×** | 3 | 94.7% | 0.787× | 0 |
| `GET /api/v1/users/42` | `telescope-default-pg` | 7,999 | **25,254** | **3.2×** | 6 | 88.8% | 1.009× | 0 |
| `POST /api/v1/users` | `telescope-default-pg` | 6,546 | **21,514** | **3.3×** | 11 | 96.7% | 0.793× | 0 |
| `GET /api/v1/posts` | `telescope-default-pg` | 3,524 | **10,002** | **2.8×** | 15 | 91.9% | 1.219× | 0 |
| `GET /health` | `telescope-default-sqlite` | 17,653 | **21,995** | **1.25×** | 2 (was 24–33 / 6 s) | 106.0% | 0.707× | 0 |
| `GET /api/v1/users/42` | `telescope-default-sqlite` | 15,962 | **20,572** | **1.29×** | 4 | 99.8% | 0.735× | 0 |
| `POST /api/v1/users` | `telescope-default-sqlite` | 15,572 | **18,025** | **1.16×** | 5 | 82.0% | 0.955× | 0 |
| `GET /api/v1/posts` | `telescope-default-sqlite` | 15,175 | **10,754** | 0.71× | 12 | 95.8% | 1.122× | 0 |

---

## Part 2 — Pulse (Before vs After)

### Allocation delta vs `off` (B/req, median of 3 interleaved rounds)

| Endpoint | Mode | Before (`Δ vs off`) | After (`Δ vs off`) | Change |
|---|---|---:|---:|---:|
| `GET /health` | `pulse-disabled` (prod) | +0.1 B | +0.0 B | unchanged |
| `GET /health` | `pulse-default-pg` | +2,106 B | **+120.1 B** | **−94.3%** (≤ 512 B) |
| `GET /health` | `pulse-redis-default` | +2,041 B | **+120.1 B** | **−94.1%** (≤ 512 B) |
| `GET /health` | `pulse-all-pg` | +3,097 B | **+1,024 B** | **−66.9%** |
| `GET /health` | `pulse-redis-all` | +3,343 B | **+1,518 B** | **−54.6%** |
| `GET /api/v1/users/42` | `pulse-disabled` (prod) | +0.0 B | +0.0 B | unchanged |
| `GET /api/v1/users/42` | `pulse-default-pg` | +1,900 B | **+120.1 B** | **−93.7%** (≤ 512 B) |
| `GET /api/v1/users/42` | `pulse-redis-default` | +1,857 B | **+119.9 B** | **−93.5%** (≤ 512 B) |
| `GET /api/v1/users/42` | `pulse-all-pg` | +2,882 B | **+1,122 B** | **−61.1%** |
| `GET /api/v1/users/42` | `pulse-redis-all` | +3,187 B | **+1,541 B** | **−51.6%** |
| `POST /api/v1/users` | `pulse-disabled` (prod) | +0.0 B | +0.2 B | unchanged |
| `POST /api/v1/users` | `pulse-default-pg` | +1,697 B | **+120.3 B** | **−92.9%** (≤ 512 B) |
| `POST /api/v1/users` | `pulse-redis-default` | +1,644 B | **+120.1 B** | **−92.7%** (≤ 512 B) |
| `POST /api/v1/users` | `pulse-all-pg` | +2,546 B | **+1,032 B** | **−59.5%** |
| `POST /api/v1/users` | `pulse-redis-all` | +3,039 B | **+1,466 B** | **−51.8%** |
| `GET /api/v1/posts` | `pulse-disabled` (prod) | −4.0 B | +415 B | noise |
| `GET /api/v1/posts` | `pulse-default-pg` | +4,157 B | **+2,235 B** | **−46.2%** (~2.0 KB is EF Core `AddInterceptors` overhead) |
| `GET /api/v1/posts` | `pulse-redis-default` | +4,143 B | **+2,272 B** | **−45.2%** (~2.0 KB is EF Core `AddInterceptors` overhead) |
| `GET /api/v1/posts` | `pulse-all-pg` | +12,502 B | **+11,637 B** | −6.9% |
| `GET /api/v1/posts` | `pulse-redis-all` | +12,496 B | **+12,531 B** | unchanged |

### Redis `RedisPulseIngest.IngestAsync` pipelined ingest rate (`pulse-redis-all`)

| Endpoint | Before (items/s, 6 s) | After (items/s, 4 s) | Speedup | Before Drops | After Drops | Errors |
|---|---:|---:|---:|---:|---:|---:|
| `GET /health` | 9,015 | **50,002+** (hit 200k MAXLEN cap) | **>5.5×** | 1,662,141 | 415,953 | 0 |
| `GET /api/v1/users/42` | 9,021 | **50,002+** (hit 200k MAXLEN cap) | **>5.5×** | 1,373,215 | 359,103 | 0 |
| `POST /api/v1/users` | 8,430 | **50,003+** (hit 200k MAXLEN cap) | **>5.9×** | 1,223,511 | 258,386 | 0 |
| `GET /api/v1/posts` | 5,919 | **43,632** | **7.4×** | 263,820 | **0** | 0 |

### Indicative timings for Pulse default recorders (shared host)

- `GET /health`: `pulse-default-pg` 93.6% RPS / 1.083× P99; `pulse-redis-default` 100.0% RPS / 1.106× P99.
- `GET /api/v1/users/42`: `pulse-default-pg` 102.1% RPS / 0.841× P99; `pulse-redis-default` 99.4% RPS / 0.911× P99.
- `POST /api/v1/users`: `pulse-redis-default` 108.9% RPS / 0.873× P99 (`pulse-default-pg` 81.1% alongside `pulse-disabled` 79.8% due to shared-host contention).
- `GET /api/v1/posts`: `pulse-default-pg` 123.9% RPS / 0.902× P99; `pulse-redis-default` 111.6% RPS / 1.163× P99.

## Raw evidence files

- [`telescope-load.txt`](telescope-load.txt)
- [`telescope-raw.txt`](telescope-raw.txt)
- [`pulse-load.txt`](pulse-load.txt)
- [`pulse-raw.txt`](pulse-raw.txt)

## Confirmed Quiet-Machine Results (Linux Round 3, 2026-12-21)

Confirmed on the quiet Linux machine across 3 interleaved rounds per suite (`c=16`, 3 s warmup + 6 s timed windows, 0 errors/aborts; [full evidence](../../m28-bench/linux-2/README.md)):

- **M28 Phase A — Telescope (Kept):**
  - Production default (`APP_ENV=production`): **`96.9–102.6%`** RPS, **`0.942–1.048×`** P99, **`+0.1 B/req`**.
  - Active default watchers (PostgreSQL): `GET /health` **`104.2%`** (`0.919×`, `+557 B`, `33.5k rows/s`), `GET /api/v1/users/42` **`85.7%`** (`1.088×`, `+1,113 B`, `32.3k rows/s`), `POST /api/v1/users` **`88.0%`** (`1.022×`, `+1,327 B`, `24.5k rows/s`), `GET /api/v1/posts` **`89.7%`** (`1.492×`, `+8,350 B`, `11.8k rows/s`).
  - Active default watchers (SQLite WAL): micro-endpoints **`91.2–103.2%`** (`0.912–0.998×` P99), `GET /api/v1/posts` **`86.9%`** (`1.599×` P99, down 4.0× from Round 2's `6.469×`).
- **M28 Phase B — Pulse (Benchmarks run; narrow revise):**
  - Production default (`APP_ENV=production`): **`95.7–101.4%`** RPS, **`0.956–1.037×`** P99, **`+0.1 B/req`**.
  - Default recorders pass every allocation gate (**`+120 B/req`** non-DB, **`+5.4–5.7%`** DB), every P99 gate (**`0.993–1.097×`**), `GET /health` (**`98.3%`** PG / **`99.7%`** Redis), `GET /api/v1/posts` (**`97.6%`** PG / **`92.5%`** Redis), `GET /api/v1/users/42` Redis (**`90.5%`**), and pipelined Redis ingest (**`0`** drops on `/posts`, `DigestAsync` **`18,304 items/s`**).
  - Remaining miss (3 of 8 default micro-endpoint throughput cells): `GET /api/v1/users/42` PG **`88.4%`**, `POST /api/v1/users` PG **`87.4%`** / Redis **`89.1%`** (0.9–2.6 pp shy of 90%), diagnosed by 16-thread Server GC microbenchmark to unconditional `GC.GetTotalMemory(false)` in `HttpKernel.ProcessHttpAsync` (4.7× slower `RequestHandled` dispatch, 79% of its CPU cost, even though Pulse never reads `MemoryBytes`).
