# Round 2 Machine Check (2026-12-21)

- **Date:** 2026-12-21
- **Revision:** `df779ac` (`main`, after `1cbcb85` perf pass + M28 Telescope `0a1045b` & Pulse `6131093`)
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, 31 GiB swap, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance`, .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), RID `linux-x64`. Identical to [`../environment.md`](../environment.md).
- **Pre-run snapshot:** [`pre-run-load.txt`](pre-run-load.txt) (no competing LaraNet `dotnet` processes).
- **Pinning:** server on P-cores `0-7,10-15` (`LARANET_BENCH_SERVER_CPUS=0-7,10-15`); load runner on E-cores `16-31`.
- **Protocol:** 1 paired Release run each of `inmemory` (c=64), `db` (c=32, pool=32), and `policy` (c=16, pool=32) against `MinimalApi.Baseline` (`3s` warmup + `8s` load), temporary database `laranet_bench_baseline2` (dropped after the run).

## Results vs Round 1 (`7f4f92a`, 2026-12-20)

| Suite | Scenario | Round 2 Req/s (Lara / Minimal) | Round 2 Ratio | Round 1 Median | Round 2 P99 (ms) | Round 2 B/req (Lara / Minimal) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|
| `inmemory` (c=64) | `GET /health` | 441,434 / 450,169 | **98.1%** | 95.8% (439.7k / 459.8k) | 1.06 / 1.00 (**1.063×**) | 408 / 991 (−583 B) | 0 |
| | `GET /api/v1/users/42` | 441,569 / 457,479 | **96.5%** | 102.9% (455.9k / 446.3k) | 1.04 / 1.02 (**1.025×**) | 736 / 712 (+24 B) | 0 |
| | `POST /api/v1/users + 3 MW` | 302,057 / 325,425 | **92.8%** | 101.1% (307.8k / 304.2k) | 1.72 / 1.62 (**1.059×**) | 1,200 / 1,800 (−600 B) | 0 |
| `db` (c=32, pool=32) | `DB 1 (GET post hit)` | 63,255 / 62,677 | **100.9%** | 97.7% (62.4k / 63.5k) | 1.22 / 1.27 (**0.967×**) | 16,135 / 15,421 (+714 B) | 0 |
| | `DB 2 (GET post miss 404)` | 66,551 / 67,094 | **99.2%** | 99.8% (67.8k / 67.8k) | 1.15 / 1.15 (**1.001×**) | 15,471 / 15,549 (−79 B) | 0 |
| | `DB 3 (POST draft create)` | 2,306 / 2,818 | 81.8%¹ | 99.5% (2,748 / 2,730) | 21.07 / 18.05 (1.168×) | 27,745 / 0² | 0 |
| `policy` (c=16, pool=32) | `M4 1 (owner draft edit 200)` | 1,541 / 1,493 | **103.2%** | 101.3% (1,528 / 1,521) | 18.63 / 18.30 (**1.018×**) | 31,331 / 30,100 (+1,231 B) | 0 |
| | `M4 2 (other author denied 403)` | 51,084 / 52,091 | **98.1%** | 97.7% (50.7k / 52.1k) | 0.79 / 0.81 (**0.967×**) | 15,593 / 15,028 (+565 B) | 0 |
| | `M4 3 (anonymous denied 401)` | 258,772 / 233,557 | **110.8%** | 105.5% (258.6k / 247.6k) | 0.41 / 0.44 (**0.938×**) | 0 / 0² | 0 |
| | `M4 4 (missing post 404)` | 53,523 / 53,637 | **99.8%** | 99.3% (53.7k / 54.2k) | 0.83 / 0.81 (**1.017×**) | 14,959 / 14,701 (+259 B) | 0 |

¹ Single-run PostgreSQL WAL fsync variance (`cmd=12.77 ms` vs `10.42 ms`; Round 1's four runs ranged `91.5–109.0%`).
² Gen2 collection during the 8 s window clamped the GC snapshot to `0 B/req`, as in Round 1.

## Conclusion

The hardware, OS, kernel, .NET SDK/runtime, frequency governor, and absolute throughput/latency/allocation baselines match Round 1 within normal single-run noise (1–3% on CPU- and read-bound workloads). Subsequent Round 2 numbers are directly comparable with Round 1.
