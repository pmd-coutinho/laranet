# M25 Linux benchmarks — default middleware stack vs pre-M25

- **Date:** 2026-12-20
- **Revisions compared:** M25 commit `0bbf7c4` (`feat: add M25 middleware, CORS, sessions, Vite HMR proxy and logging context`) vs pre-M25 commit `0ae9795` (`feat: add M24 HTTP client, gates, encryption and exception handling`), comparing identical routes on `samples/Publishing/Publishing.App`.
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK 10.0.404 / runtime 10.0.15, Server GC (`gcServer=true`). See [`docs/evidence/linux-bench/environment.md`](../../linux-bench/environment.md).
- **Pre-run machine state:** [`pre-run-load.txt`](pre-run-load.txt) (no competing LaraNet `dotnet` processes).
- **CPU pinning:** Kestrel host pinned to P-cores `0-7,10-15` (`LARANET_BENCH_SERVER_CPUS=0-7,10-15`); `LaraNet.LoadRunner` pinned to E-cores `16-31`.
- **Protocol:** `benchmarks/LaraNet.LoadRunner` with `--baseline-build`, alternating host order (`--reverse-order` on even runs), 3 s warmup + 8 s load per scenario.
  - `--suite inmemory`: 6 interleaved pairs, 64 concurrent workers (`GET /health`, `GET /api/v1/users/42` matching `api/*` CORS, `POST /api/v1/users + 3 MW` exercising JSON body + `ValidatePostSize` + `TrimStrings` + `ConvertEmptyStringsToNull` + CORS + 3 route middlewares).
  - `--suite db`: 4 interleaved pairs, 32 concurrent workers, EF pool 32, temporary database `laranet_bench_m25` on `laranet-pg` (dropped after the run).

## 1. In-memory routes (`c=64`, 6 interleaved pairs)

Raw logs: [`inmemory-run01.txt`](inmemory-run01.txt) .. [`inmemory-run06-rev.txt`](inmemory-run06-rev.txt)

| Scenario | Pre-M25 RPS | M25 RPS | Throughput (range) | Pre-M25 P99 (ms) | M25 P99 (ms) | P99 Ratio (range) | Pre-M25 B/req | M25 B/req | Alloc Delta¹ | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Scenario 1 (GET /health)` | 433,836 | 428,944 | **99.6%** (90.2–101.2%) | 1.04 | 1.09 | **1.047×** (0.964–1.087×) | 408 | 408 | **0 B** (5/6 Gen2-free) | 0 |
| `Scenario 2 (GET /api/v1/users/42)` | 446,548 | 434,601 | **96.3%** (92.1–102.0%) | 1.00 | 1.05 | **1.060×** (0.963–1.105×) | 736 | 736 | **0 B** (2/6 Gen2-free) | 0 |
| `Scenario 3 (POST /api/v1/users + 3 MW)` | 306,696 | 308,718 | **99.3%** (96.7–104.4%) | 1.65 | 1.67 | **1.003×** (0.908–1.123×) | 1,160 | 1,200 | **+40 B** (4/6 Gen2-free) | 0 |

¹ Reported from Gen2-free pairs where neither host had a Gen2 GC clamping the `LoadRunner` allocation snapshot. On every Gen2-free pair, `GET /health` is 408 vs 408 B (`+0 B`), `GET /api/v1/users/42` is 736 vs 736 B (`+0 B`), and `POST /api/v1/users + 3 MW` is 1,200 vs 1,160 B (`+40 B`, well within the 128 B unchanged-control rule).

## 2. Database-backed routes (`c=32`, pool 32, 4 interleaved pairs)

Raw logs: [`db-run01.txt`](db-run01.txt) .. [`db-run04-rev.txt`](db-run04-rev.txt)

| Scenario | Pre-M25 RPS | M25 RPS | Throughput (range) | Pre-M25 P99 (ms) | M25 P99 (ms) | P99 Ratio (range) | Pre-M25 B/req | M25 B/req | Alloc Delta¹ | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `DB 1 (GET /api/v1/posts/{slug} hit)` | 61,512 | 60,734 | **98.5%** (96.4–100.9%) | 1.27 | 1.27 | **1.020×** (0.977–1.041×) | 15,876 | 16,222 | **+346 B** (+2.2%) | 0 |
| `DB 2 (GET /api/v1/posts/{slug} miss 404)` | 62,180 | 62,908 | **102.9%** (97.0–112.5%) | 1.27 | 1.24 | **0.953×** (0.899–1.048×) | 15,023 | 15,536 | **+424 B** (+2.8%) | 0 |
| `DB 3 (POST /api/v1/posts draft create)` | 2,764 | 2,856 | **105.7%** (91.9–106.5%) | 17.23 | 17.39 | **1.018×** (0.914–1.170×) | 27,636² | 27,846² | **+210 B²** (+0.8%) | 0 |

² In `DB 3`, each individual pair had a Gen2 collection on one side; comparing the Gen2-free sides across runs (M25 run 1: `27,846 B`; pre-M25 runs 2–3: `27,591` and `27,681 B`, median `27,636 B`) gives `+210 B` (`+0.8%`).

## Verdict

**Kept.** Laravel's default M25 global middleware stack (`ValidatePathEncoding`, `TrustProxies`, `HandleCors`, maintenance check, `ValidatePostSize`, `TrimStrings`, `ConvertEmptyStringsToNull`) passes every comparison rule against pre-M25 (`0ae9795`): 96.3–99.6% throughput on 300k–450k RPS in-memory routes (P99 1.003–1.060×, +0 B on GETs and +40 B on JSON POST + 3 MW) and 98.5–105.7% on DB routes (P99 0.953–1.020×, +210–424 B / +0.8–2.8%), with zero errors.
