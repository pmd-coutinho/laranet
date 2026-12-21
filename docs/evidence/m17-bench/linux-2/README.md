# M17 benchmark evidence (Linux, Round 2 — after the performance pass): guards and hashing vs PHP 8.4

[Decision](../../../decisions/2026-12-15-m17-auth.md#2026-12-21--benchmarks-linux-after-the-performance-pass) · [Round 1 evidence](../linux/README.md) · [machine and setup](../../linux-bench/environment.md)

Run on 2026-12-21 UTC on `906db42` (including performance pass `1cbcb85`) vs Round 1 (`0614d9b`, 2026-12-20).

- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404`, runtime `10.0.15`, Release, Workstation GC.
- **PHP reference:** PHP `8.4.28` CLI (`nix shell nixpkgs#php84`, NTS, `crypt_blowfish` + `libargon2`), running `scripts/bench/php-hash-bench.php 20` on the same machine and cores.
- **Pinning:** every BenchmarkDotNet run and PHP hashing run pinned to P-cores `0-7,10-15`.
- **Quiet machine:** load before run `1.67 / 2.24 / 3.73`, no LaraNet `.NET` processes running ([`pre-run-load.txt`](pre-run-load.txt)); post-run load `3.04 / 2.96 / 3.48`; zero aborted benchmarks across all 6 BenchmarkDotNet runs.

## 1. Guards on an API request, in process (BenchmarkDotNet, 3 runs)

`benchmarks/LaraNet.Backlog.Benchmarks` (`--filter '*GuardBenchmarks*'`, 3 warmup, 10 iterations, `[MemoryDiagnoser]`), 3 independent runs ([`guards-run01.txt`](guards-run01.txt), [`guards-run02.txt`](guards-run02.txt), [`guards-run03.txt`](guards-run03.txt)).

### Scoped controller routes (median of 3 paired runs)

| Route | Run 1 | Run 2 | Run 3 | Median mean | Ratio vs hand-written | Allocated | Delta vs hand-written | Round 1 delta |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `NoAuth` | 233.5 ns | 239.7 ns | 239.5 ns | 239.5 ns | — | 736 B | — | — |
| `HandWrittenBearer` (ref) | 1,197.4 ns | 1,224.9 ns | 1,230.8 ns | 1,224.9 ns | 1.000× | 736 B | baseline | baseline |
| **`TokenGuard`** | 847.2 ns | 850.3 ns | 859.1 ns | **850.3 ns** | **0.698×** (0.694–0.708×) | **1,128 B** | **+392 B** | +416 B (−24 B) |
| **`SanctumGuard`** | 1,011.2 ns | 1,014.1 ns | 998.1 ns | **1,011.2 ns** | **0.828×** (0.811–0.844×) | **1,088 B** | **+352 B** | +376 B (−24 B) |

### Closure routes (no other scoped service; median of 3 paired runs)

| Route | Run 1 | Run 2 | Run 3 | Median mean | Ratio vs hand-written | Allocated | Delta vs hand-written | Round 1 delta |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `HandWrittenBearerClosure` (ref) | 1,155.3 ns | 1,166.2 ns | 1,185.7 ns | 1,166.2 ns | 1.000× | 528 B | baseline | baseline |
| **`TokenGuardClosure`** | 780.9 ns | 791.9 ns | 807.1 ns | **791.9 ns** | **0.679×** (0.676–0.681×) | **920 B** | **+392 B** | +600 B (−208 B) |
| **`SanctumGuardClosure`** | 933.3 ns | 924.7 ns | 938.4 ns | **933.3 ns** | **0.793×** (0.791–0.808×) | **880 B** | **+352 B** | +560 B (−208 B) |

Both scoped controller routes and closure routes now pass the latency rule (`0.679–0.828×`, ≤ 1.10×) and the allocation rule (**+352 B to +392 B**, well within `+512 B`). Replacing eager scoped `GuardCurrentPasswordVerifier` resolution with the zero-allocation `ActiveAuthTable` removed the 184 B DI scope table + 24 B verifier on closure routes (`−208 B`) and −24 B on controller routes.

## 2. Hashing at Laravel's defaults vs PHP 8.4 (3 interleaved pairs)

3 interleaved pairs pinned to `0-7,10-15`: pair 1 LaraNet → PHP, pair 2 PHP → LaraNet, pair 3 LaraNet → PHP.
- LaraNet: `benchmarks/LaraNet.Backlog.Benchmarks --filter '*HashingBenchmarks*'` (`hashing-run0{1,2,3}.txt`, `hashing-run0{1,2,3}/results/`).
- PHP 8.4.28: `nix shell nixpkgs#php84 -c php scripts/bench/php-hash-bench.php 20` (`php-hash-run0{1,2,3}.txt`, 20 iterations after warmup, median per run).

| Work | Pair 1 (LN / PHP = ratio) | Pair 2 (LN / PHP = ratio) | Pair 3 (LN / PHP = ratio) | Median ratio | Round 1 ratio | LaraNet alloc | Rule (≤ 1.10×) |
|---|---:|---:|---:|---:|---:|---:|---|
| **bcrypt cost 12, make** | 133.98 / 134.62 ms = 0.995× | 134.61 / 135.18 ms = 0.996× | 135.77 / 131.47 ms = 1.033× | **0.996×** | 1.246× | **0 B** (was 5.4 KB) | **Pass** |
| **bcrypt cost 12, check** | 134.02 / 133.56 ms = 1.003× | 135.86 / 132.43 ms = 1.026× | 135.86 / 131.87 ms = 1.030× | **1.026×** | 1.239× | **0 B** (was 5.4 KB) | **Pass** |
| **argon2id 65536/4/1, make** | 76.58 / 105.73 ms = 0.724× | 78.35 / 106.07 ms = 0.739× | 76.49 / 104.70 ms = 0.731× | **0.731×** | 0.753× | 15.8 KB | **Pass** (26.9% faster) |
| **argon2id 65536/4/1, check** | 79.41 / 104.72 ms = 0.758× | 78.21 / 105.64 ms = 0.740× | 78.35 / 105.27 ms = 0.744× | **0.744×** | 0.753× | 16.3 KB | **Pass** (25.6% faster) |

## Verdict: **Kept**

Every M17 keep criterion passes on a quiet Linux machine after the performance pass:
- **Bcrypt cost 12 vs PHP 8.4:** **0.996×** make (`134.6` vs `135.2 ms`) and **1.026×** check (`135.9` vs `132.4 ms`), down from `1.246×` / `1.239×`, with **0 B** heap allocation (down from 5.4 KB).
- **Argon2id 65536/4/1 vs PHP 8.4:** **0.731×** make and **0.744×** check (25.6–26.9% faster than libargon2), no regression from Round 1 (`0.753×`).
- **API guards (controller & closure routes):** **0.679–0.828×** latency and **+352 B to +392 B** allocations (≤ 1.10×, ≤ +512 B) on both scoped controller routes and closure routes.

## Files

- [`pre-run-load.txt`](pre-run-load.txt): quiet-machine check before runs.
- `guards-run0{1,2,3}.txt`, `guards-run0{1,2,3}/`: 3 BenchmarkDotNet runs of `GuardBenchmarks` (0 aborts).
- `hashing-run0{1,2,3}.txt`, `hashing-run0{1,2,3}/`, `php-hash-run0{1,2,3}.txt`: 3 interleaved pairs of `HashingBenchmarks` vs PHP 8.4.28 (0 aborts).
