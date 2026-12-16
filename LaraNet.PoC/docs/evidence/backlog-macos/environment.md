# Benchmark backlog on macOS: machine and setup

Every result under `docs/evidence/m1[2-8]-bench/macos/` (and the `macos` sections of M13–M18) comes from this machine.
They are **not comparable in absolute terms** with the Linux results for M9–M11 (i9-14900HX, NixOS); only the paired
ratios against a reference measured in the same run are.

- **Machine:** Apple M1 Pro, 8 performance and 2 efficiency cores, 16 GB, macOS 27.2.1, on AC power, kept awake with
  `caffeinate -dimsu` for every run.
- **.NET:** SDK 10.0.405, runtime 10.0.16, Release builds. Hosts that are web apps (PoC.App) run Server GC; the
  BenchmarkDotNet projects run workstation GC (their csproj), as on Linux.
- **No pinning.** macOS cannot pin threads to cores (`taskset` does not exist; the `scripts/bench-platform.sh` helper
  makes the backlog scripts run unpinned there). Instead the server and the load generator were the only busy
  processes: no builds, tests or other benchmarks ran during a measurement. The desktop (WindowServer, the IDE) stayed
  up; each run waited for a 1-minute load average of at most 4 (10 cores), and each milestone's folder records the load
  and the top CPU users before it started.
- **Native services (Homebrew, not Docker):**
  - PostgreSQL 17.12 (`brew services`, 127.0.0.1:5432, databases `laranet_test` and a temporary
    `laranet_bench_backlog`);
  - Redis 8.12.2 (`brew services`, 127.0.0.1:6379; the benchmarks use database 11 and keys prefixed `bench-backlog:`);
  - Mailpit 1.35.1 on the Linux setup's ports (SMTP 127.0.0.1:19390, API 127.0.0.1:19391), started as
    `mailpit --smtp 127.0.0.1:19390 --listen 127.0.0.1:19391`, because the Homebrew service uses the default ports;
  - PHP 8.6.0 with the `ev` extension (from `pecl`), Composer 2.11.4, for Reverb and the PHP hashing baseline. The
    Linux runs used PHP 8.4 from nix without `ev`.
  - Node 26.14.0 (the pinned toolchain is Node 22) for `npm ci` in `src/PoC.App`.
- **Setup check:** `dotnet test tests/LaraNet.Tests -c Release`: 3,658 of 3,665 passed. The 7 failures needed
  `node_modules` in `src/PoC.App` (`npm ci`); after it, all 7 passed. In that rerun of the 6 classes (75 tests),
  `ReviewFixesM12Tests.MAJ3_two_hundred_concurrent_opens_admit_exactly_max_connections` failed once with a broken pipe
  on connect (it passed in the full run); macOS's listen backlog (`kern.ipc.somaxconn` 128) is the likely cause.
