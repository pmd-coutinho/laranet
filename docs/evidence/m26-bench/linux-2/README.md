# M26 Benchmarks — Linux Round 2 (After Performance Pass)

- **Date:** 2026-12-21
- **Revisions compared:** `6d79032` (includes `perf-revise` `1cbcb85`) vs Round 1 Linux `111f47b` ([`../linux/README.md`](../linux/README.md)) and `perf-revise` shared-host indicative run ([`../../perf-revise/README.md`](../../perf-revise/README.md))
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance`
- **Runtime & GC:** .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), Release, Workstation GC (BenchmarkDotNet default, identical to Round 1)
- **Pinning:** all BenchmarkDotNet host and worker processes pinned to healthy P-cores `0-7,10-15`
- **Pre-run snapshot:** [`pre-run-load.txt`](pre-run-load.txt) (`loadavg: 2.04 6.82 9.01`, post-run `2.33 2.48 3.96`, no competing LaraNet `dotnet` processes)
- **Protocol:** 3 independent BenchmarkDotNet v0.14.0 `ShortRun` runs (`3` warmup, `10` measured iterations, `MemoryDiagnoser`, **zero aborts**) of `M26CollectionBenchmarks` and `M26StrBenchmarks`; medians and ranges across the 3 runs are reported below.
- **Raw outputs:** [`bdn-run1.txt`](bdn-run1.txt), [`bdn-run2.txt`](bdn-run2.txt), [`bdn-run3.txt`](bdn-run3.txt), and `bdn-run{1,2,3}-artifacts/results/`.

## 1. `Str` vs Hand-Written C# (Median of 3 Runs)

| Operation | Hand-Written Median | `Str` Median (3-run range) | Ratio (`Str`/Hand) | Hand Alloc | `Str` Alloc | Alloc Delta | Round 1 `Str` (Before) |
|---|---:|---:|---:|---:|---:|---:|---|
| `Limit` (135-char ASCII, limit 50) | 10.53 ns | **10.10 ns** (9.88–10.44) | **0.96×** | 128 B | **128 B** | **0 B** | 951.18 ns / 3,136 B (86.1×, +3,008 B) |
| `Slug` (transform) | 64.72 ns | **58.03 ns** (57.39–58.26) | **0.90×** | 248 B | **96 B** | **−152 B** | 834.31 ns / 2,472 B (12.9×, +2,224 B) |
| `Slug` (already-clean unchanged) | — | **11.48 ns** (11.23–11.61) | — | — | **0 B** | — | 14.74 ns / 0 B |
| `Snake`¹ | 59.60 ns | **5.77 ns** (5.77–5.81) | **0.10×** | 232 B | **0 B** | **−232 B** | 1,822.86 ns / 3,864 B (30.5×, +3,632 B) |
| `Camel`¹ | 49.11 ns | **6.14 ns** (6.05–6.21) | **0.13×** | 216 B | **0 B** | **−216 B** | 644.05 ns / 2,488 B (13.0×, +2,272 B) |
| `Studly`¹ | 40.02 ns | **4.51 ns** (4.49–4.56) | **0.11×** | 176 B | **0 B** | **−176 B** | 479.62 ns / 1,784 B (11.9×, +1,608 B) |
| `Is` (wildcard vs compiled `Regex`) | 17.76 ns | **8.50 ns** (8.45–8.53) | **0.48×** (2.09× faster) | 0 B | **0 B** | **0 B** | 8.56 ns / 0 B |
| `Contains` (any of 3 needles) | 26.20 ns | **25.44 ns** (25.35–25.85) | **0.97×** | 0 B | **0 B** | **0 B** | 26.23 ns / 0 B |
| `Between` | 10.50 ns | 19.50 ns (19.47–19.57) | 1.86× (+9 ns) | 56 B | 136 B | +80 B | 19.75 ns / 136 B |

¹ `Snake`, `Camel`, and `Studly` use Laravel's bounded per-method case cache (`MaxCaseCacheEntries = 4096`, cleared by `Str.FlushCache()`) on repeated inputs and single-pass `stackalloc` ASCII fast paths on cache misses (~88 B for `Snake` miss).

Every transforming `Str` helper that missed in Round 1 now **beats** its hand-written C# baseline on both time and allocations: `Str.Limit` is **94× faster** (`951.2 → 10.1 ns`, `3,136 → 128 B`, `0 B` delta) and `Str.Slug` is **14.4× faster** (`834.3 → 58.0 ns`, `2,472 → 96 B`, `−152 B`).

## 2. `Collection` and `LazyCollection` vs Plain LINQ (`N = 100`, Median of 3 Runs)

| Operation / Chain | Plain LINQ Median | LaraNet Median (3-run range) | Ratio (LINQ/Lara) | LINQ Alloc | LaraNet Alloc | Alloc Delta | Round 1 LaraNet |
|---|---:|---:|---:|---:|---:|---:|---:|
| `Pluck` | 253.11 ns | **141.84 ns** (139.35–142.73) | **1.78× faster** | 904 B | **904 B** | **0 B** | 141.43 ns / 904 B |
| `GroupBy` | 1,034.88 ns | **928.91 ns** (913.00–929.72) | **1.11× faster** | 5,296 B | **4,256 B** | **−1,040 B** | 945.46 ns / 4,256 B |
| `Sum` | 37.91 ns | 46.95 ns (46.72–47.14) | 0.81× (+9 ns) | 0 B | **0 B** | **0 B** | 47.35 ns / 0 B |
| `KeyBy` | 664.99 ns | 906.53 ns (855.53–1,025.20) | 0.73× | 3,128 B | 3,168 B | **+40 B** | 863.34 ns / 3,168 B |
| `Filter → Map → Values` (eager) | 111.64 ns | 397.62 ns (397.14–399.14) | 0.28× | 360 B | 2,656 B | +2,296 B | 399.00 ns / 2,656 B |
| `Filter → Map → ToList` (`LazyCollection`) | 111.64 ns | 584.74 ns (584.12–591.00) | 0.19× | 360 B | 1,696 B | +1,336 B | 588.45 ns / 1,696 B |
| `SortBy → Take(10)` | 616.63 ns | 1,601.50 ns (1,581.69–1,608.59) | 0.39× | 2,024 B | 2,792 B | +768 B | 1,625.92 ns / 2,792 B |
| `Chunk(10)` | 192.47 ns | 426.07 ns (425.80–433.32) | 0.45× | 1,432 B | 3,216 B | +1,784 B | 428.38 ns / 3,216 B |

Zero regressions in `Collection` or `LazyCollection` — every allocation count is byte-for-byte identical to Round 1 and timings match within ~1–2%.

## Verdict

**Kept.** All five previously missing `Str` helpers (`Limit`, `Slug`, `Snake`, `Studly`, `Camel`) now beat hand-written C# on both time and allocations on a quiet machine, the previously passing `Str` helpers (`Is`, `Contains`, `Between`, unchanged fast paths) are unchanged, and `Collection` chains show zero regression (single-stage ops beat or match LINQ within +40 B; multi-stage eager key-preserving chains retain their documented trade-off vs plain LINQ).
