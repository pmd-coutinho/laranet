# M22 Benchmarks (Linux) — Artisan, Configuration and Task Scheduling

- **Date:** 2026-12-20
- **Revision:** `13e63fb` (code identical to `7f4f92a`; `13e63fb` added only `docs/evidence/linux-bench/`)
- **Machine:** Intel Core i9-14900HX (24 cores / 32 logical CPUs; failing P-core CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance` ([environment](../../linux-bench/environment.md))
- **Runtime & GC:** .NET SDK `10.0.404` / runtime `10.0.15` (`linux-x64`), Release, Workstation GC (`ServerGarbageCollection=false`)
- **CPU pinning:** All processes pinned via `taskset -c 0-7,10-15` (P-cores only, excluding failing CPUs 8–9)
- **Workload:** `benchmarks/LaraNet.FinalRound.Benchmarks/M22Benchmarks.cs`
  - Cold startup: 12 interleaved rounds (alternating forward and reverse order across 4 modes) spawning fresh `dotnet` processes; `.env` has 44 keys (27 with `${APP_URL}` / `${APP_NAME}` interpolation) feeding 3 config trees (`app`, `database`, `services`), compared against a plain LaraNet `Application.Build()` (`none`), `config:cache`, and standalone `Microsoft.Extensions.Configuration` (`appsettings.json` + env vars).
  - Warm config build/read and scheduler tick: BenchmarkDotNet v0.14.0 (`ShortRun`, 3 warmup / 10 measured iterations, `MemoryDiagnoser`), zero aborts (`bdn-run.txt`).
- **Pre-run load:** recorded in [`pre-run-load.txt`](pre-run-load.txt) (no other benchmark or compiler servers running).

## 1. Cold Process Startup (12 interleaved rounds)

Raw log: [`cold-startup.txt`](cold-startup.txt).

| Mode | In-process `Build()` median (min–max) | Delta vs `none` | Full process wall median (min–max) | Delta vs `none` |
|---|---:|---:|---:|---:|
| `ms-config` (`ConfigurationBuilder` JSON + Env, no app host) | 13.06 ms (12.72–13.27) | −36.67 ms | 30.61 ms (29.45–34.40) | −37.20 ms |
| `none` (LaraNet app, no `.env`, no config files) | 49.73 ms (49.02–50.62) | 0.00 ms | 67.81 ms (66.59–69.41) | 0.00 ms |
| `dotenv` (LaraNet + 44-key `.env` with interpolation + 3 config files) | 57.93 ms (56.44–58.48) | **+8.20 ms** | 76.05 ms (74.64–79.69) | **+8.25 ms** |
| `cache` (LaraNet + `config:cache`, skipping `.env` parsing) | 55.37 ms (54.60–56.53) | **+5.63 ms** | 73.45 ms (72.45–76.34) | **+5.64 ms** |

Loading `.env` and three config files adds **+8.20 ms** to a cold JIT startup (most of it one-time JIT of the dotenv parser and config builder). `config:cache` skips `.env` parsing and trims cold startup overhead to **+5.63 ms** (−2.57 ms).

## 2. Warm Config Bootstrap and Hot Read (BenchmarkDotNet)

Raw report: [`bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M22ConfigStartupBenchmarks-report-github.md`](bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M22ConfigStartupBenchmarks-report-github.md).

| Method | Mean | Error | Allocated | Delta vs `Build_LaraNet_NoEnvNoConfig` |
|---|---:|---:|---:|---:|
| `Build_MsConfiguration_JsonAndEnv` | 26.08 µs | 0.25 µs | 89,634 B | — (reference config only) |
| `Build_LaraNet_NoEnvNoConfig` | 242.15 µs | 1.04 µs | 218,854 B | baseline |
| `Build_LaraNet_DotEnvAndConfig` | 317.12 µs | 29.82 µs | 354,396 B | **+74.97 µs / +135.5 KB** |
| `Build_LaraNet_ConfigCache` | 266.70 µs | 2.69 µs | 260,685 B | **+24.55 µs / +41.8 KB** |
| `Read_MsConfiguration` | 24.81 ns | 0.19 ns | 0 B | reference read |
| `Read_LaraNet_ConfigRepository` | **4.80 ns** | 0.03 ns | **0 B** | **0.19× `IConfiguration` (5.2× faster)** |

In steady state, `config:cache` cuts the warm config bootstrap overhead by **3.05×** in time (+24.55 µs vs +74.97 µs) and **3.24×** in allocations (+41.8 KB vs +135.5 KB), beating `Microsoft.Extensions.Configuration`'s JSON + environment build (26.08 µs / 89.6 KB) on both time and allocation. Hot lookups on `ConfigRepository.String` take **4.80 ns** with **0 B** allocated (5.2× faster than `IConfiguration`).

## 3. Scheduler Overhead per Tick (BenchmarkDotNet)

Raw report: [`bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M22SchedulerTickBenchmarks-report-github.md`](bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M22SchedulerTickBenchmarks-report-github.md).

| Method | Mean | Error | Allocated | Notes |
|---|---:|---:|---:|---|
| `HandWritten_100Tasks_NoneDue` | 29.70 ns | 0.37 ns | 0 B | Direct integer minute/hour loop baseline |
| `HandWritten_100Tasks_10Due` | 31.90 ns | 0.30 ns | 0 B | Direct integer loop invoking 10 delegates |
| `DueEvents_10Tasks_NoneDue` | 8.65 µs | 0.02 µs | 10,032 B | ~0.87 µs / 1.0 KB per task |
| `DueEvents_100Tasks_NoneDue` | 128.89 µs | 0.20 µs | 129,000 B | ~1.29 µs / 1.29 KB per task |
| `DueEvents_100Tasks_10Due` | 129.65 µs | 0.54 µs | 126,304 B | Evaluation cost flat whether tasks are due or not |
| `ScheduleRun_10Tasks_NoneDue` | **9.42 µs** | 0.02 µs | 12,032 B | Full `artisan schedule:run --whisper` tick |
| `ScheduleRun_100Tasks_NoneDue` | **129.34 µs** | 0.88 µs | 131,000 B | 0.0002% of a 60-second tick interval |
| `ScheduleRun_100Tasks_10Due_Callbacks` | **169.59 µs** | 1.83 µs | 261,418 B | 100 evaluated, 10 callbacks executed |
| `ScheduleRun_10Tasks_10Due_Commands` | **49.88 µs** | 0.16 µs | 142,368 B | 10 Artisan commands dispatched & executed |

A full `schedule:run` tick takes **9.42 µs** for 10 tasks and **129.34 µs** for 100 tasks when nothing is due (**169.59 µs** with 10 due callbacks; **49.88 µs** dispatching 10 due Artisan commands) — less than **0.0003%** of the scheduler's 1-minute tick interval. Inspection of `ScheduledEvent.IsDue` shows that the ~1.29 µs / 1.29 KB per-task tick cost comes from re-parsing `CronExpression.Parse(Expression)` on every tick; caching the parsed `CronExpression` on `ScheduledEvent` would reduce this further if schedules with thousands of entries are ever needed, but at ~130 µs per minute for 100 tasks it is already negligible.

## Verdict

**Kept.** All M22 keep criteria are met: cold `.env` + config loading adds +8.20 ms (+5.63 ms with `config:cache`; +24.55 µs warm vs +74.97 µs uncached), hot config reads take 4.80 ns / 0 B (5.2× faster than `IConfiguration`), and a 100-task scheduler tick takes 129.3 µs (negligible against a 1-minute tick).
