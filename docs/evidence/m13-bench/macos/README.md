# M13 benchmark evidence (macOS): cache operations, the cached post list, stampede

[Decision](../../../decisions/2026-12-15-m13-cache.md#2026-12-16--benchmarks-macos) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC on `a607993` (`main` with the M12 macOS run; no change under `src/` since `55875b5`).

**These numbers come from an Apple M1 Pro** (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16,
Release), with native Homebrew PostgreSQL 17.12 and Redis 8.12.2 on loopback. They are not comparable in absolute
terms with the Linux results for M9–M11; only ratios measured in the same run are. macOS cannot pin threads: the
benchmark processes ran unpinned, as the only busy processes (load before: [`pre-run.txt`](pre-run.txt)). All runs
used `LC_ALL=en_US.UTF-8` (this Mac's region would otherwise format numbers as `pt`).

## 1. `get`, `put` and `remember` per store (BenchmarkDotNet)

`benchmarks/LaraNet.Backlog.Benchmarks` (`--filter '*Cache*Benchmarks*'`), one job: 3 warmup and 10 measured
iterations, 1 launch, workstation GC, `[MemoryDiagnoser]`. Full table: [`bdn/results/`](bdn/results/), console:
[`bdn-cache-console.txt`](bdn-cache-console.txt). The value is a 4-field record serialized with source-generated
`System.Text.Json` by every implementation. "Hybrid L2" is `HybridCache` with `DisableLocalCache` on the same
`IDistributedCache`, the like-for-like reference for a shared store; "Hybrid" is its default (L1 memory first).

Mean time per call (allocated bytes):

| Store | Operation | LaraNet | Hybrid L2 | Hybrid (L1) | IDistributedCache | LaraNet / Hybrid L2 |
|---|---|---:|---:|---:|---:|---:|
| array / memory | get (hit) | 356 ns (304 B) | 841 ns (896 B) | 544 ns (432 B) | 354 ns (504 B) | 0.42× |
| | put | 218 ns (152 B) | 272 ns (720 B) | 1,043 ns (1,048 B) | 189 ns (352 B) | 0.80× |
| | remember, hit | 364 ns (304 B) | — | — | — | — |
| | remember, miss | 620 ns (728 B) | 926 ns (1,040 B) | 2,006 ns (1,400 B) | 284 ns (656 B) | 0.67× |
| redis | get (hit) | 74.1 µs (1,152 B) | 77.4 µs (2,264 B) | 0.56 µs (432 B) | 74.7 µs (1,504 B) | 0.96× |
| | put | 73.8 µs (776 B) | 77.9 µs (2,424 B) | 80.2 µs (2,753 B) | 76.8 µs (1,581 B) | 0.95× |
| | remember, hit | 75.9 µs (1,232 B) | — | — | — | — |
| | remember, miss | **265.8 µs** (3,801 B) | 159.9 µs (4,416 B) | 162.8 µs (4,776 B) | 212.9 µs (3,049 B) | **1.66×** |
| database (PostgreSQL) | get (hit) | 87.2 µs (4,848 B) | 191.5 µs (7,978 B) | 0.55 µs (432 B) | 187.4 µs (7,180 B) | 0.46× |
| | put | 158.2 µs (5,394 B) | 173.7 µs (7,353 B) | 174.0 µs (7,680 B) | 167.3 µs (6,321 B) | 0.91× |
| | remember, hit | 89.4 µs (4,928 B) | — | — | — | — |
| | remember, miss | **487.2 µs** (16,611 B) | 339.9 µs (13,957 B) | 338.7 µs (14,229 B) | 535.4 µs (15,394 B) | **1.43×** |
| file | get / put | 20.6 / 211.2 µs | — | — | — | (.NET has no file `IDistributedCache`) |
| | remember, hit / miss | 20.6 / 292.8 µs | — | — | — | |

"Remember, miss" forgets the key and then calls `remember`/`GetOrCreate`, so it includes one delete. The PostgreSQL
`IDistributedCache` is `Community.Microsoft.Extensions.Caching.PostgreSql`, on the same database. The file store's
`Distributed*`/`Hybrid*` rows are NA (no reference exists), as expected.

**Result.** Against `HybridCache` on the same store, LaraNet is as fast or faster on every get, put and remember hit,
and allocates less on every one of them. A **remember miss misses the target** on the shared stores: 1.66× Hybrid
L2's time on Redis and 1.43× on PostgreSQL.

**Likely cause.** A miss is single-flight (review finding 4): the leader reads the store a second time before running
the factory, in case a previous leader stored the value after this caller missed
(`CacheRepository.SingleFlightAsync`'s `recheck`). That is one more round trip than `GetOrCreateAsync`, which does not
re-read. In memory the recheck is free, which is why the array store is still faster than HybridCache. Possible fix
(separate task): skip the recheck when the flight was created by this caller and no earlier flight for the key ended
since its own read.

## 2. Stampede on one missing key

`LaraNet.Backlog.Benchmarks stampede 20 64` ([`stampede.txt`](stampede.txt)): 64 callers per node call
`remember` on one missing key at once, the factory takes 50 ms, 20 trials. Several nodes are separate service
providers sharing the store.

| Store | Nodes | LaraNet factory runs per trial | HybridCache | Time to all values, LaraNet / Hybrid |
|---|---:|---|---|---:|
| array | 1 | 1 in every trial | 1 | 52.7 / 52.2 ms |
| file | 2 | 2 (one per node) | — | 57.0 ms |
| database | 2 | 2 (one per node) | 2 | 86.7 / 57.2 ms |
| redis | 2 | 2 (one per node) | 2 | 59.7 / 56.1 ms |

The factory runs once per node in all 140 trials, as the roadmap requires. On PostgreSQL the waiters get the value
about 30 ms later than with HybridCache: the leader's recheck read and the store write happen before the waiters are
released.

## 3. The cached post list against the uncached one (HTTP)

[`scripts/bench/run-backlog-suite.sh`](../../../../scripts/bench/run-backlog-suite.sh) with `SUITE=cache LAST_RUN=3`: the
PoC.App Release build with `LARANET_CACHE_STORE=null` (every request queries) against `array`, signed in with the
cookie session store, 32 workers, a pool of 32, 5 s warmup and 10 s of load, 3 interleaved runs (run 2 reversed).
The pages were checked identical. Summary: [`summary.md`](summary.md) (`python3 benchmarks/summarize_backlog.py
docs/evidence/m13-bench/macos "M13 (macOS)" cache`).

| Page | Throughput cached/uncached | P99 ratio | B/request uncached → cached | SQL/request |
|---|---:|---:|---:|---:|
| Post list, 10 posts | 112.8% (111.3–113.1%) | 1.016× | 73,245 → 69,300 | 2.07 → 2.00 |
| Post list, 100 posts | 111.6% (107.4–113.3%) | 0.985× | 81,167 → 77,260 | 2.06 → 2.00 |

Caching the list gives 11–13% more throughput and about 3.9 KB less per request, with an unchanged P99. These pages
spend most of their time rendering and in the session, so the gain is modest.

## Files

- `bdn/results/`, `bdn-cache-console.txt`: the BenchmarkDotNet run (8 min 23 s, 52 cases).
- `stampede.txt`: the stampede harness output.
- `cache-run01.txt`, `cache-run02-rev.txt`, `cache-run03.txt`, `summary.md`: the HTTP runs.
