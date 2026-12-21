# M24 HTTP Client Benchmarks — Linux Round 3 (After the Second Performance Pass)

- **Date:** 2026-12-21
- **Revisions compared:** `d1d14c4` (includes `perf-revise-2` HTTP client commit `68fa856`) vs Round 2 Linux `df779ac` ([`../linux-2/README.md`](../linux-2/README.md)), Round 1 Linux `7f4f92a` ([`../linux/README.md`](../linux/README.md)), and shared-host `perf-revise-2` indicative run ([`../../perf-revise-2/m24/README.md`](../../perf-revise-2/m24/README.md))
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance` (confirmed identical to Round 2 in [`../../linux-bench/baseline-3/README.md`](../../linux-bench/baseline-3/README.md))
- **Toolchain & GC:** .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), Release build, Workstation GC (`<ServerGarbageCollection>false</ServerGarbageCollection>` in `LaraNet.FinalRound.Benchmarks.csproj`, identical to Rounds 1 and 2)
- **Pinning:** `M24Server` (`--m24-server 18240`) on P-cores `0-7,10-15`; load client (`--m24-http-client` and `--m24-http-diag`) on E-cores `16-31`
- **Pre-run snapshot:** [`pre-run-load.txt`](pre-run-load.txt) (`loadavg: 5.46 9.54 6.36`, `1/5393` runnable, no competing LaraNet `dotnet` processes; `4.82` before `c=16`)
- **Protocol:** 6 interleaved pairs (alternating forward / reversed) at `c=1` and `c=16`, `2s` warmup + `5s` timed window per leg, GET JSON (`/echo`) and POST JSON + Bearer token (`/echo`), measured against both:
  1. **Plain `HttpClient` (default settings — Round 2's comparison):** shared `SocketsHttpHandler` (`PooledConnectionLifetime = 2m`, `MaxConnectionsPerServer = max(64, 2*c)`, `AutomaticDecompression = None`).
  2. **Plain `HttpClient` + `AutomaticDecompression = DecompressionMethods.All` (like-for-like decompression baseline):** same `SocketsHttpHandler` with `AutomaticDecompression = All`, matching LaraNet's Laravel/Guzzle default of advertising `Accept-Encoding: gzip, deflate, br` and automatically decompressing responses.
- **Raw outputs:** [`http-client-c1-pairs.txt`](http-client-c1-pairs.txt), [`http-client-c16-pairs.txt`](http-client-c16-pairs.txt), [`http-client-diag.txt`](http-client-diag.txt)

## Results vs Plain `HttpClient` Default Settings (Round 2's Comparison, Median of 6 Interleaved Pairs)

| Concurrency | Scenario | Plain RPS | LaraNet RPS | Throughput | Plain P99 (ms) | LaraNet P99 (ms) | P99 Ratio | Plain B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `c=1` | GET JSON (`/echo`) | 41,082 | 39,705 | **96.3%** | 0.037 | 0.039 | **1.067×** | 2,716 | 2,901 | **+185 B** | 0 |
| `c=1` | POST JSON + Bearer (`/echo`) | 34,932 | 34,863 | **99.3%** | 0.044 | 0.046 | **1.042×** | 3,760 | 4,128 | **+368 B** | 0 |
| `c=16` | GET JSON (`/echo`) | 285,035 | 277,382 | **96.1%** | 0.363 | 0.375 | **1.032×** | 2,719 | 2,904 | **+185 B** | 0 |
| `c=16` | POST JSON + Bearer (`/echo`) | 236,513 | 213,003 | **90.4%** | 0.424 | 0.454 | **1.069×** | 3,764 | 4,135 | **+371 B** | 0 |

## Results vs Plain `HttpClient` + `AutomaticDecompression.All` (Like-for-Like Decompression, Median of 6 Interleaved Pairs)

| Concurrency | Scenario | Plain+Decomp RPS | LaraNet RPS | Throughput | Plain+Decomp P99 (ms) | LaraNet P99 (ms) | P99 Ratio | Plain+Decomp B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `c=1` | GET JSON (`/echo`) | 37,761 | 39,748 | **105.4%** | 0.041 | 0.039 | **0.944×** | 3,454 | 2,901 | **−553 B** | 0 |
| `c=1` | POST JSON + Bearer (`/echo`) | 32,749 | 34,678 | **105.9%** | 0.047 | 0.045 | **0.942×** | 4,257 | 4,128 | **−129 B** | 0 |
| `c=16` | GET JSON (`/echo`) | 248,491 | 278,285 | **111.9%** | 0.401 | 0.371 | **0.925×** | 3,459 | 2,904 | **−555 B** | 0 |
| `c=16` | POST JSON + Bearer (`/echo`) | 211,509 | 218,882 | **105.3%** | 0.458 | 0.448 | **0.981×** | 4,263 | 4,134 | **−128 B** | 0 |

## Before and After vs Round 2 (`df779ac`, vs Plain Default)

| Concurrency & Scenario | Metric | Round 1 (`7f4f92a`) | Round 2 (`df779ac`) | Round 3 Quiet (`d1d14c4`) | Change vs Round 2 |
|---|---|---:|---:|---:|---:|
| `c=1` GET JSON | Throughput | — | 91.0% | **96.3%** | +5.3 pp |
| `c=1` GET JSON | P99 Ratio | — | 1.123× | **1.067×** | −5.0% |
| `c=1` GET JSON | Alloc Delta | — | +1,242 B | **+185 B** | −85.1% |
| `c=1` POST + Bearer | Throughput | — | 91.9% | **99.3%** | +7.4 pp |
| `c=1` POST + Bearer | P99 Ratio | — | 1.090× | **1.042×** | −4.4% |
| `c=1` POST + Bearer | Alloc Delta | — | +1,450 B | **+368 B** | −74.6% |
| `c=16` GET JSON | Throughput | 25.3% | 80.7% | **96.1%** | +15.4 pp |
| `c=16` GET JSON | P99 Ratio | 10.552× | 1.145× | **1.032×** | −9.9% |
| `c=16` GET JSON | Alloc Delta | +21,182 B | +1,245 B | **+185 B** | −85.1% |
| `c=16` POST + Bearer | Throughput | 22.1% | 80.0% | **90.4%** | +10.4 pp |
| `c=16` POST + Bearer | P99 Ratio | 11.144× | 1.223× | **1.069×** | −12.6% |
| `c=16` POST + Bearer | Alloc Delta | +24,386 B | +1,437 B | **+371 B** | −74.2% |

## Factor Isolation Confirmation (`c=16`, [`http-client-diag.txt`](http-client-diag.txt))

| Case | RPS | Delta vs Plain | P99 (ms) | Client B/req | Delta B/req |
|---|---:|---:|---:|---:|---:|
| Plain GET (`c=16`) | 292,511 | — | 0.356 | 2,715 | — |
| Plain + `AutomaticDecompression.All` (`c=16`) | 271,828 | −7.1% | 0.372 | 3,148 | +433 B |
| Plain + `LinkedCTS.CancelAfter(30s)` (`c=16`) | 277,382 | −5.2% | 0.370 | 3,028 | +313 B |
| LaraNet GET `Timeout(0)` (`c=16`) | 285,276 | −2.5% | 0.368 | 3,067 | +352 B |
| LaraNet GET default (`c=16`) | 285,866 | −2.3% | 0.361 | 2,899 | +184 B |

Notice that `LaraNet GET default` (`285.9k` RPS / `2,899 B/req`) now matches or exceeds `LaraNet GET Timeout(0)` (`285.3k` RPS / `3,067 B/req`, which goes through the fluent builder path rather than `HttpFactory.GetAsync`) and outperforms `Plain + AutomaticDecompression.All` (`271.8k` RPS / `3,148 B/req`) on throughput, P99, and allocations.

## Which Comparison the Verdict Uses and Verdict

- **Comparison basis:** The verdict uses **plain `HttpClient` with default settings** (Round 2's comparison) as the primary gate because it is the stricter bar — an ASP.NET Core developer using `HttpClient` out of the box does not opt into `AutomaticDecompression.All` unless needed — while also reporting **plain `HttpClient` + `AutomaticDecompression.All`** as the like-for-like decompression comparison since LaraNet advertises `Accept-Encoding: gzip, deflate, br` and decompresses responses by default as Laravel/Guzzle does.
- **Verdict:** **Kept.** Every scenario at both `c=1` and `c=16` passes all three comparison rules (throughput ≥ 90%, P99 ≤ 1.10×, allocations ≤ +512 B/req, 0 errors) even against the stricter default `HttpClient` baseline (`90.4–99.3%` throughput, `1.032–1.069×` P99, `+185 to +371 B/req`), and beats like-for-like `HttpClient` + `AutomaticDecompression.All` outright (`105.3–111.9%` throughput, `0.925–0.981×` P99, `−128 to −555 B/req`). Gate checks remain **Kept** (+0 B/req from Round 1; unchanged).
