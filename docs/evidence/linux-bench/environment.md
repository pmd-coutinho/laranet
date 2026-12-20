# Final benchmark round on Linux: machine, setup and baseline

**Date:** 2026-12-20
**Revision:** `7f4f92a` (`main`, every milestone through M27 implemented)

Every Linux result in this final round (`docs/evidence/m22-bench/linux/` through `docs/evidence/m26-bench/linux/`, and the Linux reruns of `m12-bench/linux/`, `m13-bench/linux/` and `m17-bench/linux/`) runs on this machine. Earlier macOS results are kept as history and are never mixed into Linux ratios. Every comparison in this round compares LaraNet against its baseline, plain .NET or Laravel/PHP measured on this same machine in this round.

## Machine and toolchain

- **CPU:** Intel Core i9-14900HX (1 socket, 24 physical cores, 32 logical CPUs):
  - P-cores 0–3: logical CPUs `0-7` (5,600 MHz max)
  - P-core 4: logical CPUs `8-9` (**failing core — excluded from every run**)
  - P-cores 5–7: logical CPUs `10-15` (5,600–5,800 MHz max)
  - E-cores 8–23: logical CPUs `16-31` (4,100 MHz max)
  - Microcode `0x137`, L1d 896 KiB, L1i 1.3 MiB, L2 32 MiB, L3 36 MiB.
- **Memory:** 31 GiB RAM (31 GiB swap).
- **OS & Kernel:** NixOS 27.05, Linux `7.3.7-zen1 #1-NixOS ZEN SMP PREEMPT_DYNAMIC x86_64`.
- **CPU frequency governor:** `powersave` with EPP `balance_performance` (`/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor`, `energy_performance_preference`; system configuration was not changed).
- **.NET SDK & runtime:** SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), RID `linux-x64`, Release builds.
- **GC settings:**
  - Web hosts (`Publishing.App`, `MinimalApi.Baseline` and HTTP benchmark servers): Server GC (`ServerGarbageCollection=true` via `LaraNet.Core.props` / `Microsoft.NET.Sdk.Web`).
  - BenchmarkDotNet and console benchmarks: concurrent Workstation GC (project default), unless a target specifies otherwise (for example M12 soak targets).
- **CPU pinning:** logical CPUs 8 and 9 sit on a failing core and crash .NET processes at random. Every `dotnet` build, server, load generator and BenchmarkDotNet process is pinned to healthy CPUs:
  - Client/server HTTP runs and soak runs: server on P-cores `0-7,10-15` (`LARANET_BENCH_SERVER_CPUS=0-7,10-15`), load generator on E-cores `16-31` (`taskset -c 16-31`).
  - Single-process microbenchmarks and BenchmarkDotNet runs: pinned to healthy P-cores `0-7,10-15` (`taskset -c 0-7,10-15`) to avoid both the failing core and P/E heterogeneous core scheduling jitter.
  - Builds and `dotnet` tooling: `taskset -c 0-7,10-31`.

## Services and background processes

- **Benchmark services (Docker containers, not reconfigured or restarted):**
  - PostgreSQL `17.12` (`laranet-pg`, `127.0.0.1:5432`, trust auth, user `pedrocoutinho`). Existing data untouched; each benchmark creates and drops its own database (for example `laranet_bench_baseline`, `laranet_bench_m23`).
  - Redis `7.4.12` (`laranet-redis`, `127.0.0.1:6379`). Benchmarks use database 11 (never 0, 14 or 15) and delete their keys afterward.
  - Mailpit (`laranet-mailpit`, SMTP `127.0.0.1:19390`, API `127.0.0.1:19391`).
  - MinIO (`laranet-minio`, `127.0.0.1:19700`).
- **Other long-running processes on the machine (not ours; left untouched):**
  - The desktop session, an IDE, a browser, a security daemon and unrelated Docker containers, none of them LaraNet builds, tests or benchmarks. Process listings in the evidence are redacted to LaraNet processes.
  - Pre-baseline snapshot: [`baseline/pre-run-load.txt`](baseline/pre-run-load.txt). Before each workload we verified no other LaraNet `dotnet` builds, tests or benchmarks were running, shut down our own MSBuild/Roslyn build server (`dotnet build-server shutdown`), and waited for the 1-minute load average to settle (at most 3.0 before each paired baseline run; 32 logical CPUs).

## Core publishing-API baseline (`Publishing.App` vs `MinimalApi.Baseline`)

To anchor later milestone numbers on this machine, `samples/Publishing/Publishing.App` (revision `7f4f92a`, full M0–M27 stack including M15 validation rules and M25 default global middleware) was compared against `benchmarks/MinimalApi.Baseline` using `benchmarks/LaraNet.LoadRunner`:

- **Protocol:** 4 paired, interleaved Release runs per suite (odd runs LaraNet first, even runs Minimal API first), 3 s warmup and 8 s load per scenario, server pinned to `0-7,10-15`, load runner pinned to `16-31`, temporary database `laranet_bench_baseline` (dropped after the run).
- **Workloads:** `inmemory` (64 workers), `db` (32 workers, pool 32), `policy` (16 workers, pool 32).
- **Raw logs:** [`baseline/`](baseline/) (`inmemory-run01..04-rev.txt`, `db-run01..04-rev.txt`, `policy-run01..04-rev.txt`). Starting 1-minute loads: 2.73–2.99. Zero errors, zero aborted processes.

| Suite | Scenario | Throughput (LaraNet/Minimal) | P99 ratio | Alloc delta B/req | Req/s Lara / Minimal | P99 ms Lara / Minimal | B/req Lara / Minimal | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `inmemory` (c=64) | `GET /health` | **95.8%** (91.7–98.6%) | **1.069×** (1.064–1.106×) | **−580 B** (−608 to −548) | 439,675 / 459,818 | 1.06 / 0.98 | 408 / 988 | 0 |
| | `GET /api/v1/users/42` | **102.9%** (93.5–106.5%) | **0.900×** (0.868–1.101×) | **+4 B** (−153 to +519) | 455,947 / 446,344 | 0.97 / 1.06 | 716 / 712 | 0 |
| | `POST /api/v1/users + 3 MW` | **101.1%** (99.5–103.2%) | **0.971×** (0.930–1.078×) | **−600 B** (−600 to −477) | 307,797 / 304,198 | 1.63 / 1.67 | 1,200 / 1,800 | 0 |
| `db` (c=32, pool=32) | `DB 1 (GET /api/v1/posts/{slug} hit)` | **97.7%** (97.1–103.4%) | **1.007×** (0.917–1.021×) | **+784 B** (+635 to +908) | 62,415 / 63,497 | 1.24 / 1.25 | 16,293 / 15,510 | 0 |
| | `DB 2 (GET /api/v1/posts/{slug} miss 404)` | **99.8%** (98.7–101.9%) | **1.004×** (0.994–1.010×) | **−4 B** (−221 to +67) | 67,828 / 67,790 | 1.14 / 1.13 | 15,596 / 15,599 | 0 |
| | `DB 3 (POST /api/v1/posts draft create)` | **99.5%** (91.5–109.0%) | **1.042×** (0.928–1.094×) | +7,097 B¹ | 2,748 / 2,730 | 17.83 / 18.07 | 27,796 / 20,699¹ | 0 |
| `policy` (c=16, pool=32) | `M4 1 (owner draft edit 200)` | **101.3%** (97.5–105.0%) | **1.011×** (0.979–1.090×) | +1,231 B (+817 to +1,474) | 1,528 / 1,521 | 18.82 / 18.35 | 31,545 / 30,349 | 0 |
| | `M4 2 (other author denied 403)` | **97.7%** (96.5–97.7%) | **1.019×** (1.003–1.045×) | +543 B² | 50,740 / 52,104 | 0.82 / 0.81 | 15,573 / 15,028² | 0 |
| | `M4 3 (anonymous denied 401)` | **105.5%** (98.9–110.7%) | **0.930×** (0.904–1.008×) | n/a³ | 258,566 / 247,632 | 0.40 / 0.42 | n/a³ | 0 |
| | `M4 4 (missing post 404)` | **99.3%** (97.8–100.4%) | **1.031×** (0.996–1.069×) | +262 B (+232 to +6,198) | 53,692 / 54,168 | 0.83 / 0.81 | 14,964 / 14,702 | 0 |

¹ In `DB 3`, three of the four runs had a Gen2 collection during the 8 s window on one or both hosts, which causes the GC snapshot delta to clamp to `0 B/req`; the clean Gen2-free pair (`db-run03`) is `27,796` vs `20,699 B/req` (`+7,097 B`, where LaraNet runs M15 rule validation and M25 global middleware against Minimal API's hand-written endpoint).
² In `M4 2`, one reversed run (`policy-run02-rev`) had a Gen2 collection on LaraNet (`14,478 B`); the three Gen2-free pairs give `+504`, `+543` and `+555 B/req` (median `+543 B`, `+3.6%`).
³ In `M4 3`, all four runs triggered 2–3 Gen2 collections on both hosts during the ~250k req/s window, clamping the GC snapshot to `0 B/req` on both hosts.

### Baseline summary

With the complete M0–M27 stack enabled on Linux:
- **In-memory JSON & health routes:** 95.8–102.9% of Minimal API throughput, P99 0.900–1.069×, allocations −600 to +4 B/req.
- **Database & policy routes:** 97.7–105.5% of Minimal API throughput, P99 0.930–1.042×. Every scenario meets the ROADMAP throughput (≥ 90%) and P99 (≤ 1.10×) comparison rules.
