# Linux Round 4 machine check · 2026-12-21

**Comparable to [Round 3](../baseline-3/README.md).** At `ba4ccdf` all ten publishing-API pairs reached 95.9–106.0% of Minimal API throughput and 0.958–1.085× its P99. The corresponding ranges at `4498d3d` were 96.2–111.1% and 0.899–1.080×. All six host starts passed response checks, with zero errors across 20 timed windows and no aborts. The check establishes the machine baseline for M28. One pair per scenario cannot establish a performance change.

## Setup

The [machine and toolchain](../environment.md) match Round 3. Intel Core i9-14900HX, 24 physical cores and 32 logical CPUs, 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, `powersave` with `balance_performance`, .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), `linux-x64`. Both HTTP hosts use Server GC.

[Load checks](pre-run-load.txt) started at 2.28 / 2.28 / 3.12. After Release builds with build servers disabled, each suite waited for one-minute load below 3 and a clear check for competing builds, test hosts and benchmarks. Tooling ran on `0-7,10-31`, servers on `0-7,10-15` via `LARANET_BENCH_SERVER_CPUS`, and the runner on `16-31`. CPUs 8 and 9 were excluded throughout.

As in Round 3, `LaraNet.LoadRunner` ran `Publishing.App` first and `MinimalApi.Baseline` second, with 3 s warmup and 8 s measurement per scenario. The [in-memory](inmemory-run01.txt), [database](db-run01.txt) and [policy](policy-run01.txt) suites used 64, 32 and 16 workers respectively. The last two used a pool of 32 and a dedicated PostgreSQL database, `laranet_bench_baseline4`, dropped after the check.

## Results

Pairs show LaraNet / Minimal API. Ratios use the runner's unrounded measurements.

| Scenario | Round 4 req/s | Throughput R3 → R4 | Round 4 P99 ms | P99 R3 → R4 | Round 4 B/req | Round 3 B/req |
|---|---:|---:|---:|---:|---:|---:|
| Scenario 1 (GET /health) | 464,595 / 463,998 | 99.2% → 100.1% | 0.98 / 0.97 | 1.076× → 1.018× | 408 / 992 | 408 / 992 |
| Scenario 2 (GET /api/v1/users/42) | 448,261 / 450,869 | 99.2% → 99.4% | 1.04 / 1.04 | 0.997× → 0.998× | 736 / 712 | 736 / 712 |
| Scenario 3 (POST /api/v1/users + 3 MW) | 319,925 / 308,794 | 102.4% → 103.6% | 1.63 / 1.64 | 1.032× → 0.997× | 930 / 1,800 | 1,200 / 1,800 |
| DB 1 (GET /api/v1/posts/{slug} hit) | 61,053 / 62,205 | 96.2% → 98.1% | 1.30 / 1.24 | 1.080× → 1.046× | 16,357 / 15,495 | 16,425 / 15,619 |
| DB 2 (GET /api/v1/posts/{slug} miss 404) | 67,616 / 67,542 | 100.7% → 100.1% | 1.17 / 1.16 | 0.998× → 1.010× | 15,562 / 15,549 | 15,637 / 15,735 |
| DB 3 (POST /api/v1/posts draft create) | 2,589 / 2,558 | 98.9% → 101.2% | 18.41 / 18.56 | 1.010× → 0.992× | 10,858 / 20,700 | 27,715 / 20,703 |
| M4 1 (owner draft edit 200) | 1,483 / 1,407 | 100.6% → 105.4% | 19.43 / 19.67 | 1.030× → 0.988× | 31,489 / 30,289 | 31,243 / 30,459 |
| M4 2 (other author denied 403) | 50,172 / 52,307 | 97.5% → 95.9% | 0.85 / 0.78 | 1.047× → 1.085× | 15,624 / 15,028 | 15,594 / 15,028 |
| M4 3 (anonymous denied 401) | 262,292 / 247,343 | 111.1% → 106.0% | 0.40 / 0.42 | 0.899× → 0.958× | 0 / 0 | 0 / 0 |
| M4 4 (missing post 404) | 53,671 / 53,958 | 99.6% → 99.5% | 0.82 / 0.81 | 1.028× → 1.020× | 14,986 / 14,702 | 14,955 / 14,701 |

The draft edit spent 9.61 / 10.13 ms per request in SQL, explaining most of the gap in this pair. The read and policy workloads with more than 512 B extra still fall within 6% of the reference, consistent with the [earlier baseline](../environment.md#core-publishing-api-baseline-publishingapp-vs-minimalapibaseline).

Treat the allocation snapshots for POST users and draft creation with caution. Both LaraNet windows included a Gen2 collection and read unusually low against Round 3. The 401 pair again clamped to zero on both hosts during Gen2 collections. These values are raw counter deltas, insufficient evidence of an allocation saving.
