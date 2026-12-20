# M13 benchmark evidence (Linux): cache operations, stampede, cached post list

[Decision](../../../decisions/2026-12-15-m13-cache.md#2026-12-20--benchmarks-linux) · [machine and setup](../../linux-bench/environment.md)

Run on 2026-12-20 UTC on `6574141` (`main`, no change under `src/`).

- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404`, runtime `10.0.15`, Release.
- **Services:** `laranet-redis` (Redis 7.4.12 on `127.0.0.1:6379`, database 11 — flushed before and after), `laranet-pg` (PostgreSQL 17.12, temporary database `laranet_bench_m13` — created for this run and dropped after).
- **GC & pinning:** BenchmarkDotNet & stampede ran under Workstation GC pinned to P-cores `0-7,10-15`; HTTP `Publishing.App` ran under Server GC pinned to `0-7,10-15` with `LaraNet.LoadRunner` pinned to E-cores `16-31`.
- **Quiet machine:** load before run `1.77 / 3.48 / 8.38` ([`pre-run-load.txt`](pre-run-load.txt)); zero aborted benchmarks or errors.

## 1. `get`, `put` and `remember` per store (BenchmarkDotNet)

`benchmarks/LaraNet.Backlog.Benchmarks` (`--filter '*Cache*Benchmarks*'`, 3 warmup, 10 measured iterations, 1 launch, `[MemoryDiagnoser]`). Full results: [`bdn-artifacts/results/`](bdn-artifacts/results/), console: [`bdn-cache-console.txt`](bdn-cache-console.txt).

Per the owner's decision (2026-12-18):
- `get`, `put`, and `remember` hit are judged against `HybridCache` L2 (`DisableLocalCache`, same store).
- `remember` miss on shared stores is judged against `IDistributedCache` doing the same forget + get + compute + awaited set (`DistributedRememberMiss`), because Laravel's `remember` awaits the store write. `HybridCache` L2 (which writes L2 in the background) is shown as context.

Mean time per call (allocated bytes):

| Store | Operation | LaraNet | Reference (`HybridCache` L2, or `IDistributedCache` for miss) | Context (`HybridCache` L2 / L1) | Judged ratio | Alloc delta vs ref |
|---|---|---:|---:|---:|---:|---:|
| array / memory | get (hit) | 314.0 ns (304 B) | 805.6 ns (896 B) | L1: 516.5 ns (432 B) | **0.39×** | **-592 B** |
| | put | 216.9 ns (152 B) | 197.7 ns (720 B) | L1: 665.9 ns (1,048 B) | **1.097×** | **-568 B** |
| | remember, hit | 332.2 ns (304 B) | 805.6 ns (896 B) | L1: 516.5 ns (432 B) | **0.41×** | **-592 B** |
| | remember, miss | 557.2 ns (544 B) | 890.5 ns (1,040 B) *(`HybridCache` L2)* | `IDistributedCache`: 249.2 ns (656 B); L1: 1,485.4 ns (1,400 B) | **0.63×** | **-496 B** |
| redis (DB 11) | get (hit) | 47.68 µs (1,152 B) | 51.26 µs (2,264 B) | `IDist`: 49.37 µs (1,504 B); L1: 0.51 µs (432 B) | **0.93×** | **-1,112 B** |
| | put | 49.21 µs (776 B) | 56.62 µs (2,424 B) | `IDist`: 54.16 µs (1,584 B); L1: 56.71 µs (2,752 B) | **0.87×** | **-1,648 B** |
| | remember, hit | 47.47 µs (1,240 B) | 51.26 µs (2,264 B) | L1: 0.51 µs (432 B) | **0.93×** | **-1,024 B** |
| | **remember, miss** | **138.30 µs (3,073 B)** | **145.21 µs (3,048 B)** *(`IDistributedCache`)* | `HybridCache` L2: 120.92 µs (4,408 B), **1.14×**; L1: 122.90 µs (4,768 B) | **0.95×** | **+25 B** |
| database (PostgreSQL) | get (hit) | 43.76 µs (3,734 B) | 116.85 µs (7,957 B) | `IDist`: 101.86 µs (7,183 B); L1: 0.50 µs (432 B) | **0.37×** | **-4,223 B** |
| | put | 6.032 ms (3,945 B) | 6.324 ms (7,296 B) | `IDist`: 6.372 ms (6,320 B); L1: 6.023 ms (7,652 B) | **0.95×** | **-3,351 B** |
| | remember, hit | 44.35 µs (3,856 B) | 116.85 µs (7,957 B) | L1: 0.50 µs (432 B) | **0.38×** | **-4,101 B** |
| | **remember, miss** | **12.670 ms (10,754 B)** | **13.373 ms (15,305 B)** *(`IDistributedCache`)* | `HybridCache` L2: 5.967 ms (15,846 B), **2.12×**; L1: 5.779 ms (16,110 B) | **0.95×** | **-4,551 B** |
| file | get / put | 4.21 µs (2,048 B) / 29.85 µs (6,560 B) | — | — (.NET has no file `IDistributedCache`) | — | — |
| | remember, hit / miss | 4.17 µs (2,136 B) / 39.67 µs (10,968 B) | — | — | — | — |

Notes:
- On Redis, `LaraNetRememberMiss` is **0.952×** `DistributedRememberMiss` (4.8% faster) and allocates `+25 B` (well within the 512 B budget); against `HybridCache` L2 (background write, 2 awaited round trips vs 3), it is `1.144×` with `-1,335 B` allocated.
- On PostgreSQL (`laranet-pg` default `synchronous_commit = on`, ~6 ms/fsync), `LaraNetRememberMiss` (2 awaited commits: `DELETE` + upsert) is **0.947×** `DistributedRememberMiss` (2 awaited commits, plus the package's extra sliding-expiry `UPDATE` on read) and allocates `-4,551 B`. Against `HybridCache` L2 (which awaits only the `DELETE` commit and runs the upsert in the background, 1 fsync vs 2), it is `2.123×` with `-5,092 B` allocated.
- On array, `LaraNetRememberMiss` (`557.2 ns`, `544 B`) is **0.626×** `HybridCache` L2 (`890.5 ns`, `1,040 B`, `-496 B`). Bare `MemoryDistributedCache` (`249.2 ns`, `656 B`) has no single-flight table or store/prefix scoping and allocates `112 B` more.

## 2. Stampede on one missing key

`LaraNet.Backlog.Benchmarks stampede 20 64` ([`stampede.txt`](stampede.txt)): 64 callers per node, 1–2 separate service-provider nodes sharing the store, 50 ms factory, 20 trials per store.

| Store | Nodes | LaraNet factory runs/trial (min/med/max) | Trials > 1/node | HybridCache | Time to all values, LaraNet / Hybrid (ms) |
|---|---:|---|---:|---|---:|
| array | 1 | 1/1/1 | **0** | 1/1/1 (0) | 51.3 / 51.6 |
| file | 2 | 2/2/2 | **0** | — | 52.8 / — |
| database | 2 | 2/2/2 | **0** | 2/2/2 (0) | 69.9 / 55.0 |
| redis | 2 | 2/2/2 | **0** | 2/2/2 (0) | 54.5 / 53.0 |

The factory ran exactly once per node in all 140 trials.

## 3. Cached post list vs uncached post list (HTTP)

`scripts/bench/run-backlog-suite.sh` with `SUITE=cache`, `LAST_RUN=4` (4 interleaved pairs: runs 1 & 3 cached-first, runs 2 & 4 uncached-first), `WORKERS=32`, `WARMUP=5s`, `DURATION=10s`, DB pool 32, server `0-7,10-15`, runner `16-31`. Normalized HTML was identical on every run; zero errors. Summary: [`summary.md`](summary.md).

| Page | Throughput cached / uncached | P99 ratio | B/req uncached → cached (delta) | SQL/req |
|---|---:|---:|---:|---:|
| Post list, 10 posts | **127.1%** (122.3–131.1%) | **0.807×** (0.780–0.853×) | 69,586 → 66,168 (**-3,398 B**) | 2.05 → 2.00 |
| Post list, 100 posts | **127.4%** (126.2–129.4%) | **0.810×** (0.781–0.826×) | 69,349 → 65,940 (**-3,372 B**) | 2.05 → 2.00 |

## Verdict: **Kept**

Every M13 keep criterion passes on Linux:
- `get`, `put`, and `remember` hit meet ≤ 1.10× `HybridCache` L2 on every store (`0.37–1.097×`) while allocating less on every row (`-568 B` to `-4,223 B`).
- `remember` miss meets ≤ 1.10× and ≤ +512 B against write-awaiting `IDistributedCache` on both shared stores: **0.95× / +25 B** on Redis and **0.95× / -4,551 B** on PostgreSQL (`HybridCache` L2 context: `1.14×` on Redis and `2.12×` on PostgreSQL due to its background L2 write).
- Stampede runs the factory once per node in all 140 trials (0 overruns).
- Cached post lists deliver **127.1–127.4%** throughput, **0.807–0.810×** P99, and **-3.4 KB/req** against uncached.

## Files

- [`pre-run-load.txt`](pre-run-load.txt): quiet-machine check before BenchmarkDotNet.
- [`bdn-cache-console.txt`](bdn-cache-console.txt), [`bdn-artifacts/`](bdn-artifacts/): BenchmarkDotNet run (52 cases, 0 aborts).
- [`stampede.txt`](stampede.txt): stampede harness output (140 trials).
- `cache-run01.txt`, `cache-run02-rev.txt`, `cache-run03.txt`, `cache-run04-rev.txt`, [`summary.md`](summary.md): 4 interleaved HTTP runs and summary.
