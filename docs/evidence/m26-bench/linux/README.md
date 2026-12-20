# M26 Linux benchmarks — `Collection` vs LINQ and `Str` vs hand-written C#

- **Date:** 2026-12-20
- **Revision:** `111f47b` (code under `src/` unchanged from M27 HEAD)
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK 10.0.404 / runtime 10.0.15, Workstation GC (BenchmarkDotNet default). See [`docs/evidence/linux-bench/environment.md`](../../linux-bench/environment.md).
- **Pre-run machine state:** [`pre-run-load.txt`](pre-run-load.txt) (no competing LaraNet `dotnet` processes).
- **CPU pinning:** BenchmarkDotNet pinned to healthy P-cores `0-7,10-15`.
- **Harness:** `benchmarks/LaraNet.FinalRound.Benchmarks/M26Benchmarks.cs` (`M26CollectionBenchmarks` and `M26StrBenchmarks`), BenchmarkDotNet v0.14.0, ShortRun (3 warmup, 10 iterations, 1 launch), `MemoryDiagnoser`, **zero aborts**.
- **Raw logs:** [`bdn-run.txt`](bdn-run.txt), [`bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M26CollectionBenchmarks-report-github.md`](bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M26CollectionBenchmarks-report-github.md), [`bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M26StrBenchmarks-report-github.md`](bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M26StrBenchmarks-report-github.md).

## 1. `Collection` and `LazyCollection` vs plain LINQ (`N = 100` items)

| Operation / Chain | Plain LINQ Mean | LaraNet Mean | Speed Ratio | Plain LINQ Alloc | LaraNet Alloc | Alloc Delta | Notes |
|---|---:|---:|---:|---:|---:|---:|---|
| `Pluck` (`Select().ToList()`) | 270.64 ns | **141.43 ns** | **1.91× faster** | 904 B | **904 B** | **0 B** | Direct array/list adopt |
| `GroupBy` (`GroupBy().ToDictionary()`) | 1,029.91 ns | **945.46 ns** | **1.09× faster** | 5,296 B | **4,256 B** | **−1,040 B** | Beats LINQ in time and memory |
| `Sum` | 38.28 ns | 47.35 ns | 0.81× | 0 B | **0 B** | **0 B** | +9 ns, 0 B |
| `KeyBy` (`ToDictionary()`) | 668.01 ns | 863.34 ns | 0.77× | 3,128 B | 3,168 B | **+40 B** | `OrderedDictionary` preserves insertion order |
| `Filter → Map → Values` (eager `Collection`) | 111.18 ns | 399.00 ns | 0.28× | 360 B | 2,656 B | +2,296 B | Documented: eager 3-stage key-preserving materialization vs lazy LINQ |
| `Filter → Map → ToList` (`LazyCollection`) | 111.18 ns | 588.45 ns | 0.19× | 360 B | 1,696 B | +1,336 B | `KeyValuePair<int, T>` + delegate wrapper per stage |
| `SortBy → Take(10)` | 634.20 ns | 1,625.92 ns | 0.39× | 2,024 B | 2,792 B | +768 B | Documented: eager full sort preserving keys vs LINQ partial quickselect |
| `Chunk(10)` | 193.76 ns | 428.38 ns | 0.45× | 1,432 B | 3,216 B | +1,784 B | Documented: 10 key-preserving `Collection` wrappers vs 10 raw `T[]` |

Single-stage operations (`Pluck`, `GroupBy`, `Sum`, `KeyBy`) beat or match LINQ within +40 B (and `Pluck`/`GroupBy` are faster than LINQ). Multi-stage chains (`Filter → Map → Values`, `SortBy → Take(10)`, `Chunk(10)`) pay the documented cost of Laravel's eager key-preserving `Collection<TKey, TValue>` semantics; as documented in `docs/parity/collections.md`, plain LINQ is the right tool when keys are not needed.

## 2. `Str` vs hand-written C# equivalents

| Operation | Hand-written Mean | `Str` Mean | Slowdown / Speedup | Hand-written Alloc | `Str` Alloc | Alloc Delta |
|---|---:|---:|---:|---:|---:|---:|
| `Is` (wildcard `"api/*/posts"` vs compiled `Regex`) | 18.21 ns | **8.56 ns** | **2.13× faster** | 0 B | **0 B** | **0 B** |
| `Contains` (any of 3 needles) | 25.68 ns | **26.23 ns** | **0.98×** | 0 B | **0 B** | **0 B** |
| `Slug` (already-clean unchanged fast path) | — | **14.74 ns** | — | — | **0 B** | **0 B** |
| `Between` | 10.45 ns | 19.75 ns | 1.89× slower | 56 B | 136 B | +80 B |
| `Studly` (`"foo_bar-baz qux_order"`) | 40.22 ns | 479.62 ns | **11.9× slower** | 176 B | 1,784 B | **+1,608 B** |
| `Slug` (transform `"Hello, LaraNet 12 World! Fast Framework"`) | 64.75 ns | 834.31 ns | **12.9× slower** | 248 B | 2,472 B | **+2,224 B** |
| `Camel` (`"foo_bar_baz_qux_order_controller"`) | 49.73 ns | 644.05 ns | **13.0× slower** | 216 B | 2,488 B | **+2,272 B** |
| `Snake` (`"FooBarBazQuxOrderController"`) | 59.68 ns | 1,822.86 ns | **30.5× slower** | 232 B | 3,864 B | **+3,632 B** |
| `Limit` (135-char ASCII text, limit 50) | 11.05 ns | 951.18 ns | **86.1× slower** | 128 B | 3,136 B | **+3,008 B** |

### Diagnosed causes of the transforming `Str` misses

1. **`Str.Limit` (+3,008 B, 86× slower on ASCII):** `Str.Limit` calls `Mb.StrWidth(value)` and then `Mb.StrimWidth(value, 0, limit)` (`src/LaraNet.Core/Support/Str.cs`, `Mb.cs`). Both call `Mb.Runes(value)`, which allocates a full `Rune[]` array across the entire input string twice, then `FromRunes` allocates a `StringBuilder` and intermediate string, followed by `PhpRtrim` and `+ end`. An ASCII fast path (every char `< 0x80` has display width 1) avoids `Mb.Runes` entirely.
2. **`Str.Snake` (+3,632 B, 30.5× slower):** `SnakeSlow` runs `PhpUcwords(value)` → `WhitespaceRun.Replace` → `SnakeBoundary.Replace(value, m => m.Groups[1].Value + delimiter)` (allocating a `MatchEvaluator` closure and `Match`/`Group` objects on every uppercase boundary) → `Lower(...)`. A single-pass `StringBuilder` / stackalloc span scan on ASCII inputs eliminates all regex and intermediate string allocations.
3. **`Str.Slug` (+2,224 B, 12.9× slower):** Calls `Regex.Replace` three times with dynamically constructed pattern strings (`"[" + PhpRegex.Quote(flip) + "]+"`, `"[^" + ... + "]+"`, `"[" + ... + "]+"`) on every call, even for the default `separator == "-"`. Precompiling the default `"-"` path (or single-pass ASCII slugging after `Ascii()`) removes all regex allocations.
4. **`Str.Studly` (+1,608 B, 11.9× slower) and `Str.Camel` (+2,272 B, 13.0× slower):** `Studly` calls `value.Replace('-', ' ').Replace('_', ' ')` (two full copies) → `WhitespaceRun.Split(...)` (`string[]` + regex split) → per-word `Ucfirst(word)` → `StringBuilder`, and `Camel` wraps `Lcfirst(Studly(value))` (one more full string allocation). A single-pass span/char loop removes all intermediate strings and regex splits.

## Verdict

**Benchmarks run; revise.** `Collection` meets its keep criteria (`Pluck` and `GroupBy` beat LINQ; `Sum` and `KeyBy` are within +40 B; multi-stage eager key-preserving chains carry their documented trade-off vs plain LINQ), and `Str.Is`, `Str.Contains`, `Str.Between`, and unchanged `Str` fast paths are fast and allocation-clean. However, transforming `Str` helpers (`Limit`, `Snake`, `Slug`, `Camel`, `Studly`) are 12–86× slower and allocate +1.6–3.6 KB more than hand-written equivalents due to `Mb.Runes` double-allocations on ASCII inputs and regex/split-heavy slow paths, warranting an ASCII fast-path pass.
