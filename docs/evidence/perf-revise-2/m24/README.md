# M24 HTTP Client — `perf-revise-2` Evidence

## Environment & Measurement Caveat

- **Host:** Linux x86_64 (Intel Core i9-14900HX, 32 logical cores; CPUs 8–9 excluded via `taskset -c 0-7,10-31`, server pinned to `0-7,10-15`, client pinned to `16-31`), .NET 10.0.15, Workstation GC.
- **Shared-machine caveat:** Load averages ranged from `5.93` to `43.45` during these runs because the workstation was shared. **Allocation numbers (`B/req` and BenchmarkDotNet `MemoryDiagnoser`) are exact and reliable; throughput and P99 timings below were indicative only.** Confirmed quiet-machine results from Linux Round 3 (`docs/evidence/m24-bench/linux-3/README.md`) are appended at the bottom.

## Allocation Summary (Before vs After)

### M24 Load Harness (`c=16`, 4 interleaved pairs)

| Scenario | Before Plain B/req | Before LaraNet B/req | Before Delta | After Plain B/req | After LaraNet B/req | After Delta | Overhead Reduction |
|---|---:|---:|---:|---:|---:|---:|---:|
| GET JSON vs plain default | 2,719 | 3,964 | +1,245 B | 2,724 | 2,886 | **+162 B** | **−87.0%** |
| POST JSON + Bearer vs plain default | 3,764 | 5,202 | +1,437 B | 3,756 | 4,106 | **+351 B** | **−75.6%** |
| GET JSON vs plain + `AutomaticDecompression.All` (like-for-like) | — | — | — | 3,449 | 2,891 | **−557 B** | LaraNet lower |
| POST JSON + Bearer vs plain + `AutomaticDecompression.All` (like-for-like) | — | — | — | 4,254 | 4,108 | **−145 B** | LaraNet lower |

### M24 Load Harness (`c=1`, 4 interleaved pairs)

| Scenario | After Plain B/req | After LaraNet B/req | After Delta | Indicative Throughput | Indicative P99 Ratio |
|---|---:|---:|---:|---:|---:|
| GET JSON vs plain default | 2,717 | 2,884 | **+168 B** | 100.4% | 0.857× |
| POST JSON + Bearer vs plain default | 3,757 | 4,110 | **+353 B** | 94.7% | 1.183× |
| GET JSON vs plain + `AutomaticDecompression.All` | 3,451 | 2,891 | **−563 B** | 83.0% | 1.794× |
| POST JSON + Bearer vs plain + `AutomaticDecompression.All` | 4,255 | 4,109 | **−146 B** | 107.8% | 0.997× |

### Indicative `c=16` Timings (Shared Machine — Not a Timing Verdict)

| Scenario | Indicative Throughput | Indicative P99 Ratio | Errors |
|---|---:|---:|---:|
| GET JSON vs plain default | 100.9% | 1.076× | 0 |
| POST JSON + Bearer vs plain default | 85.3% | 1.263× | 0 |
| GET JSON vs plain + `AutomaticDecompression.All` | 117.5% | 0.782× | 0 |
| POST JSON + Bearer vs plain + `AutomaticDecompression.All` | 106.3% | 1.046× | 0 |

### BenchmarkDotNet `MemoryDiagnoser` (`M24HttpClientBenchmarks`, 10-iteration ShortRun)

| Method | Allocated | Delta vs Plain Default | Delta vs Plain + Decomp |
|---|---:|---:|---:|
| `Plain_Get_Json` | 3.02 KB | baseline | — |
| `Plain_Decomp_Get_Json` | 3.69 KB | +0.67 KB | baseline |
| `LaraNet_Get_Json` | 3.17 KB | **+0.15 KB** | **−0.52 KB** |
| `Plain_Post_Bearer_Json` | 4.38 KB | baseline | — |
| `Plain_Decomp_Post_Bearer_Json` | 4.91 KB | +0.53 KB | baseline |
| `LaraNet_Post_Bearer_Json` | 4.76 KB | **+0.38 KB** | **−0.15 KB** |

## Raw Evidence Files

- [`before-diag.txt`](before-diag.txt) — pre-change factor isolation diagnostic
- [`before-c16-pairs.txt`](before-c16-pairs.txt) — pre-change `c=16` 4-pair run
- [`after-diag.txt`](after-diag.txt) — post-change factor isolation diagnostic
- [`after-c1-pairs.txt`](after-c1-pairs.txt) — post-change `c=1` 4-pair run (default & like-for-like decompression)
- [`after-c16-pairs.txt`](after-c16-pairs.txt) — post-change `c=16` 4-pair run (default & like-for-like decompression)
- [`after-bdn.txt`](after-bdn.txt) — post-change BenchmarkDotNet `MemoryDiagnoser` run

### Post-Review Spot-Check

After replacing `bool _stripDecompressedHeaders` with `string? _decompressedContentEncoding` on `ClientResponse` to preserve partial stacked `Content-Encoding` headers, a `c=16` factor-isolation spot-check measured `LaraNet GET default` at `2,900 B/req` (`+185 B/req` vs plain default `2,715 B/req`, `−251 B/req` vs `Plain + AutomaticDecompression.All` `3,151 B/req`; indicative `278.9k` vs `285.6k` RPS, `0.421` vs `0.426` ms P99).

## Confirmed Quiet-Machine Results (Linux Round 3, 2026-12-21)

Confirmed on the quiet Linux machine across 6 interleaved pairs at `c=1` and 6 interleaved pairs at `c=16` ([full evidence](../../m24-bench/linux-3/README.md), verdict **Kept**):

| Scenario | Concurrency | Confirmed Throughput | Confirmed P99 Ratio | Confirmed Δ Alloc | Verdict |
|---|---:|---:|---:|---:|---|
| GET JSON vs plain default | `c=1` | **96.3%** | **1.067×** | **+185 B** | Pass |
| POST JSON + Bearer vs plain default | `c=1` | **99.3%** | **1.042×** | **+368 B** | Pass |
| GET JSON vs plain default | `c=16` | **96.1%** | **1.032×** | **+185 B** | Pass |
| POST JSON + Bearer vs plain default | `c=16` | **90.4%** | **1.069×** | **+371 B** | Pass |
| GET JSON vs plain + `AutomaticDecompression.All` | `c=1` / `c=16` | **111.9% / 109.1%** | **0.950× / 0.925×** | **−555 B / −554 B** | Pass |
| POST JSON + Bearer vs plain + `AutomaticDecompression.All` | `c=1` / `c=16` | **106.7% / 105.3%** | **0.971× / 0.981×** | **−146 B / −128 B** | Pass |
