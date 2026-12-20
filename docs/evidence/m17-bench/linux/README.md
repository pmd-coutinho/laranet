# M17 benchmark evidence (Linux): guards (scoped controller & closure routes) and hashing vs PHP 8.4

[Decision](../../../decisions/2026-12-15-m17-auth.md#2026-12-20--benchmarks-linux) · [machine and setup](../../linux-bench/environment.md)

Run on 2026-12-20 UTC on `0614d9b` (`main`, no change under `src/`).

- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404`, runtime `10.0.15`, Release, Workstation GC.
- **PHP reference:** PHP `8.4.28` CLI (`nix shell nixpkgs#php84`, NTS, `crypt_blowfish` + `libargon2`), running `scripts/bench/php-hash-bench.php 20` on the same machine and cores.
- **Pinning:** every BenchmarkDotNet run, PHP hashing run, and diagnostic pinned to P-cores `0-7,10-15`.
- **Quiet machine:** load before run `4.33 / 7.53 / 7.41` cooling down from M13 (`3.39 → 2.53` across the guard and hashing runs; [`pre-run-load.txt`](pre-run-load.txt)); zero aborted benchmarks across all 6 BenchmarkDotNet runs.

## 1. Guards on an API request, in process (BenchmarkDotNet, 3 runs)

`benchmarks/LaraNet.Backlog.Benchmarks` (`--filter '*GuardBenchmarks*'`, 3 warmup, 10 iterations, `[MemoryDiagnoser]`), 3 runs ([`guards-run01.txt`](guards-run01.txt), [`guards-run02.txt`](guards-run02.txt), [`guards-run03.txt`](guards-run03.txt)). Reports both scoped controller routes (how generated dispatchers and the publishing app serve every route) and closure routes over singletons (no other scoped service in the request scope).

### Scoped controller routes (median of 3 paired runs)

| Route | Run 1 | Run 2 | Run 3 | Median mean | Ratio vs hand-written | Allocated | Delta vs hand-written |
|---|---:|---:|---:|---:|---:|---:|---:|
| `NoAuth` | 221.2 ns | 248.1 ns | 230.6 ns | 230.6 ns | — | 736 B | — |
| `HandWrittenBearer` (ref) | 1,185.0 ns | 1,203.5 ns | 1,209.8 ns | 1,203.5 ns | 1.000× | 736 B | baseline |
| **`TokenGuard`** | 851.5 ns | 844.2 ns | 874.1 ns | **851.5 ns** | **0.719×** (0.701–0.723×) | **1,152 B** | **+416 B** |
| **`SanctumGuard`** | 983.6 ns | 999.2 ns | 996.1 ns | **996.1 ns** | **0.830×** (0.823–0.830×) | **1,112 B** | **+376 B** |

Both guards **pass** on scoped controller routes: faster than the hand-written HMAC check (`0.72×` and `0.83×`, ≤ 1.10×) and within the 512 B allocation budget (`+416 B` and `+376 B`). Note that on Linux x64 the hand-written check calls OpenSSL HMAC (~720 ns), making both guards faster in absolute time as well as after P5's vectorized `FixedTime.AreEqual` and sync fast-path cuts.

### Closure routes (no other scoped service; median of 3 paired runs)

| Route | Run 1 | Run 2 | Run 3 | Median mean | Ratio vs hand-written | Allocated | Delta vs hand-written |
|---|---:|---:|---:|---:|---:|---:|---:|
| `HandWrittenBearerClosure` (ref) | 1,147.6 ns | 1,201.7 ns | 1,154.8 ns | 1,154.8 ns | 1.000× | 528 B | baseline |
| **`TokenGuardClosure`** | 781.0 ns | 804.8 ns | 795.8 ns | **795.8 ns** | **0.681×** (0.670–0.689×) | **1,128 B** | **+600 B** *(miss: +88 B over 512 B)* |
| **`SanctumGuardClosure`** | 936.4 ns | 966.0 ns | 970.6 ns | **966.0 ns** | **0.816×** (0.804–0.840×) | **1,088 B** | **+560 B** *(miss: +48 B over 512 B)* |

**Cause (closure routes):** `Auth()` eagerly resolves `GuardCurrentPasswordVerifier` from the request scope so `current_password` validation works outside form requests and in constructor-injected services. When a closure route resolves no other scoped service, that first scoped resolution allocates the DI scope's resolved-service table (`Entry[]` 144 B + `int[]` 40 B = **184 B**), pushing closure routes to `+600 B` and `+560 B` (vs `+416 B` and `+376 B` on controller routes, which already resolved the controller).

## 2. Hashing at Laravel's defaults vs PHP 8.4 (3 interleaved pairs)

3 interleaved pairs pinned to `0-7,10-15`: pair 1 LaraNet → PHP, pair 2 PHP → LaraNet, pair 3 LaraNet → PHP.
- LaraNet: `benchmarks/LaraNet.Backlog.Benchmarks --filter '*HashingBenchmarks*'` (`hashing-run0{1,2,3}.txt`, `hashing-run0{1,2,3}/results/`). Argon2id automatically selects `Argon2.Kernel.Vector128Native` (`Sse2Ops`) after passing its RFC 9106 known-answer test.
- PHP 8.4.28: `nix shell nixpkgs#php84 -c php scripts/bench/php-hash-bench.php 20` (`php-hash-run0{1,2,3}.txt`, 20 iterations after warmup, median per run).

| Work | Pair 1 (LN / PHP = ratio) | Pair 2 (LN / PHP = ratio) | Pair 3 (LN / PHP = ratio) | Median ratio | LaraNet alloc | Rule (≤ 1.10×) |
|---|---:|---:|---:|---:|---:|---|
| **argon2id 65536/4/1, make** | 78.88 / 104.81 ms = 0.753× | 78.56 / 104.28 ms = 0.753× | 79.13 / 105.95 ms = 0.747× | **0.753×** | 15.8 KB | **Pass** (24.7% faster) |
| **argon2id 65536/4/1, check** | 77.88 / 103.27 ms = 0.754× | 77.58 / 103.05 ms = 0.753× | 77.79 / 105.57 ms = 0.737× | **0.753×** | 16.4 KB | **Pass** (24.7% faster) |
| **bcrypt cost 12, make** | 165.69 / 132.54 ms = 1.250× | 165.75 / 133.02 ms = 1.246× | 165.01 / 133.67 ms = 1.234× | **1.246×** | 5.4 KB | **Miss** |
| **bcrypt cost 12, check** | 165.57 / 133.54 ms = 1.240× | 165.51 / 134.57 ms = 1.230× | 165.52 / 133.61 ms = 1.239× | **1.239×** | 5.4 KB | **Miss** |

### Diagnosis of the bcrypt cost 12 miss (`1.24–1.25×` PHP 8.4)

`src/LaraNet.Core/Hashing/Bcrypt.cs` (`Encrypt` / `F`) runs a non-unrolled 16-round `for` loop over two separate heap `uint[]` arrays (`p` of length 18, `s` of length 1024), performing 4 bounds-checked S-box lookups and 2 bounds-checked `p` loads per pair of rounds across ~68.3 million `F()` evaluations per cost-12 hash. PHP 8.4's C `crypt_blowfish` (`BF_ENCRYPT` / `BF_ROUND`) uses a single contiguous `BF_ctx` struct (`S` + `P` on one base register), fully unrolls all 16 rounds with zero bounds checks, and overlaps `target ^= P[i]` with S-box loads.

Factor-isolation microbenchmark (`benchmarks/LaraNet.FinalRound.Benchmarks --m17-bcrypt-diag`, pinned to `0-7,10-15`, 10 timed iterations after 2 warmup; [`bcrypt-diag.txt`](bcrypt-diag.txt)):

| Variant (cost 12, 4,096 key-schedule iterations) | Median | Delta vs current | Ratio vs PHP 8.4 (`133.0 ms`) |
|---|---:|---:|---:|
| 1. LaraNet `Bcrypt.Hash` (current) | 170.44 ms | baseline | 1.28× |
| 2. Rolled `uint[]` loop (reproduces `Bcrypt.cs`) | 169.55 ms | −0.89 ms | 1.27× |
| 3. Rolled `ref uint` / `Unsafe.Add` (no bounds checks) | 163.07 ms | −7.37 ms | 1.23× |
| 4. Unrolled 16 rounds + `ref uint` / `Unsafe.Add` (`BF_ENCRYPT` style) | 148.45 ms | −21.99 ms | 1.12× |
| 5. Unrolled 16 rounds + `stackalloc` + `ref uint` | 150.07 ms | −20.37 ms | 1.13× |
| 6. Contiguous single-base `ctx` (`S`+`P`) + `(byte)` casts + early `P`-XOR (`crypt_blowfish` schedule) | **137.24 ms** | **−33.20 ms** | **1.03×** |

Unrolling the 16 rounds on a single-base contiguous `S`+`P` buffer with `Unsafe.Add` and `BF_ROUND` scheduling accounts for the entire ~33 ms gap (`170.4 → 137.2 ms`, `1.03×` PHP 8.4). Because `Bcrypt.cs` is in-house crypto, implementing this optimization is a separate task requiring second review and full `CryptoCorpusM17Tests` verification.

## Verdict: **Benchmarks run; revise**

- **Passes on Linux:**
  - Scoped controller routes: `TokenGuard` **0.719×** time / **+416 B**, `SanctumGuard` **0.830×** time / **+376 B**.
  - Argon2id 65536/4/1 (SSE2 `Vector128Native` kernel): **0.753×** PHP 8.4 (make & check, **24.7% faster** than libargon2), 15.8–16.4 KB allocated.
- **Misses on Linux (revise items):**
  - **Bcrypt cost 12:** **1.246×** (make) / **1.239×** (check) PHP 8.4 on Linux x64 (diagnosed: rolled bounds-checked `uint[]` loop + separate `p`/`s` arrays + late `P`-XOR).
  - **Closure-route guards (no other scoped service):** `+600 B` (`TokenGuardClosure`) and `+560 B` (`SanctumGuardClosure`) over `+512 B` (diagnosed: 184 B DI scope table created on first scoped resolution for `GuardCurrentPasswordVerifier`).

## Files

- [`pre-run-load.txt`](pre-run-load.txt): quiet-machine check before runs.
- `guards-run0{1,2,3}.txt`, `guards-run0{1,2,3}/`: 3 BenchmarkDotNet runs of `GuardBenchmarks` (0 aborts).
- `hashing-run0{1,2,3}.txt`, `hashing-run0{1,2,3}/`, `php-hash-run0{1,2,3}.txt`: 3 interleaved pairs of `HashingBenchmarks` vs PHP 8.4.28 (0 aborts).
- [`bcrypt-diag.txt`](bcrypt-diag.txt): factor-isolation diagnostic for bcrypt cost 12 (`M17BcryptDiag.cs`).
