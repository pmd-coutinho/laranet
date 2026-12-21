# Round 3 Machine Check (2026-12-21)

- **Date:** 2026-12-21
- **Revision:** `4498d3d` (`main`, after `perf-revise-2`: M24 HTTP client `68fa856`, M28 Telescope & Pulse `f0a3453`, and Telescope secret-masking fix `4498d3d`)
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, 31 GiB swap, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance`, .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), RID `linux-x64`. Identical to [`../environment.md`](../environment.md) and [`../baseline-2/README.md`](../baseline-2/README.md).
- **Pre-run snapshot:** [`pre-run-load.txt`](pre-run-load.txt) (`loadavg: 3.65 2.33 2.69`, no competing LaraNet `dotnet` processes).
- **Pinning:** server on P-cores `0-7,10-15` (`LARANET_BENCH_SERVER_CPUS=0-7,10-15`); load runner on E-cores `16-31`.
- **Protocol:** 1 paired Release run each of `inmemory` (c=64), `db` (c=32, pool=32), and `policy` (c=16, pool=32) against `MinimalApi.Baseline` (`3s` warmup + `8s` load), temporary database `laranet_bench_baseline3` (dropped after the run).

## Results vs Round 2 (`df779ac`, 2026-12-21)

| Suite | Scenario | Round 3 Req/s (Lara / Minimal) | Round 3 Ratio | Round 2 Ratio | Round 3 P99 (ms) | Round 3 B/req (Lara / Minimal) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|
| `inmemory` (c=64) | `GET /health` | 459,901 / 463,604 | **99.2%** | 98.1% (441.4k / 450.2k) | 1.02 / 0.95 (**1.076×**) | 408 / 992 (−584 B) | 0 |
| | `GET /api/v1/users/42` | 452,572 / 456,334 | **99.2%** | 96.5% (441.6k / 457.5k) | 1.02 / 1.03 (**0.997×**) | 736 / 712 (+24 B) | 0 |
| | `POST /api/v1/users + 3 MW` | 316,894 / 309,532 | **102.4%** | 92.8% (302.1k / 325.4k) | 1.59 / 1.54 (**1.032×**) | 1,200 / 1,800 (−600 B) | 0 |
| `db` (c=32, pool=32) | `DB 1 (GET post hit)` | 60,764 / 63,158 | **96.2%** | 100.9% (63.3k / 62.7k) | 1.31 / 1.22 (**1.080×**) | 16,425 / 15,619 (+805 B) | 0 |
| | `DB 2 (GET post miss 404)` | 67,367 / 66,902 | **100.7%** | 99.2% (66.6k / 67.1k) | 1.15 / 1.15 (**0.998×**) | 15,637 / 15,735 (−98 B) | 0 |
| | `DB 3 (POST draft create)` | 2,544 / 2,573 | **98.9%** | 81.8%¹ (2,306 / 2,818) | 19.26 / 19.07 (**1.010×**) | 27,715 / 20,703 (+7,012 B) | 0 |
| `policy` (c=16, pool=32) | `M4 1 (owner draft edit 200)` | 1,521 / 1,513 | **100.6%** | 103.2% (1,541 / 1,493) | 18.88 / 18.34 (**1.030×**) | 31,243 / 30,459 (+784 B) | 0 |
| | `M4 2 (other author denied 403)` | 50,748 / 52,031 | **97.5%** | 98.1% (51.1k / 52.1k) | 0.84 / 0.81 (**1.047×**) | 15,594 / 15,028 (+566 B) | 0 |
| | `M4 3 (anonymous denied 401)` | 256,972 / 231,265 | **111.1%** | 110.8% (258.8k / 233.6k) | 0.40 / 0.44 (**0.899×**) | 0 / 0² | 0 |
| | `M4 4 (missing post 404)` | 53,304 / 53,492 | **99.6%** | 99.8% (53.5k / 53.6k) | 0.84 / 0.82 (**1.028×**) | 14,955 / 14,701 (+254 B) | 0 |

¹ Round 2's single-run `DB 3` had PostgreSQL WAL fsync variance (`cmd=12.77 ms` vs `10.42 ms`); Round 3 matched Round 1's `99.5%` (`cmd=11.50 ms` vs `11.43 ms`).
² Gen2 collection during the 8 s window clamped the GC snapshot to `0 B/req`, as in Rounds 1 and 2.

## Conclusion

The hardware, OS, kernel, .NET SDK/runtime, frequency governor, and absolute throughput/latency/allocation baselines match Round 2 (`baseline-2`) and Round 1 (`baseline`) cleanly, with slightly lower pre-run load (`3.65` vs `5.40`) and slightly higher in-memory absolute RPS (`~460k` vs `~441k`). Subsequent Round 3 numbers for M24 and M28 are directly comparable with Round 2.
