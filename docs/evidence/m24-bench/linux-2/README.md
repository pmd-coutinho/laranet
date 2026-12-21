# M24 HTTP Client Benchmarks — Linux Round 2 (After Performance Pass)

- **Date:** 2026-12-21
- **Revisions compared:** `df779ac` (includes `perf-revise` `1cbcb85`) vs Round 1 Linux `7f4f92a` ([`../linux/README.md`](../linux/README.md)) and `perf-revise` shared-host indicative run ([`../../perf-revise/README.md`](../../perf-revise/README.md))
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical CPUs; failing CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, governor `powersave` / EPP `balance_performance`
- **Toolchain & GC:** .NET SDK `10.0.404` (`2ab2854867`), runtime `10.0.15` (`8e0f8ed231`), Release build, Workstation GC (`<ServerGarbageCollection>false</ServerGarbageCollection>` in `LaraNet.FinalRound.Benchmarks.csproj`, identical to Round 1)
- **Pinning:** `M24Server` (`--m24-server 18240`) on P-cores `0-7,10-15`; load client (`--m24-http-client` and `--m24-http-diag`) on E-cores `16-31`
- **Pre-run snapshot:** [`pre-run-load.txt`](pre-run-load.txt) (`loadavg: 2.70 7.92 6.76`, no competing LaraNet `dotnet` processes)
- **Protocol:** 6 interleaved pairs (alternating forward / reversed) at `c=1` and `c=16`, `2s` warmup + `5s` timed window per leg, GET JSON (`/echo`) and POST JSON + Bearer token (`/echo`) against plain `HttpClient` on a shared `SocketsHttpHandler` (`PooledConnectionLifetime = 2m`, `AllowAutoRedirect = false`, `UseCookies = false`)
- **Raw outputs:** [`http-client-c1-pairs.txt`](http-client-c1-pairs.txt), [`http-client-c16-pairs.txt`](http-client-c16-pairs.txt), [`http-client-diag.txt`](http-client-diag.txt)

## Results (Median of 6 Interleaved Paired Ratios)

| Concurrency | Scenario | Plain RPS | LaraNet RPS | Throughput | Plain P99 (ms) | LaraNet P99 (ms) | P99 Ratio | Plain B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `c=1` | GET JSON (`/echo`) | 40,923 | 37,252 | **91.0%** | 0.037 | 0.042 | **1.123×** | 2,716 | 3,958 | +1,242 B | 0 |
| `c=1` | POST JSON + Bearer (`/echo`) | 34,996 | 32,123 | **91.9%** | 0.044 | 0.048 | **1.090×** | 3,760 | 5,210 | +1,450 B | 0 |
| `c=16` | GET JSON (`/echo`) | 291,686 | 235,806 | **80.7%** | 0.359 | 0.410 | **1.145×** | 2,719 | 3,964 | +1,245 B | 0 |
| `c=16` | POST JSON + Bearer (`/echo`) | 239,220 | 188,923 | **80.0%** | 0.418 | 0.512 | **1.223×** | 3,764 | 5,201 | +1,437 B | 0 |

## Before and After (`c=16` vs Round 1 `7f4f92a`)

| Scenario (`c=16`) | Metric | Round 1 (`7f4f92a`) | Shared-host `perf-revise` (indicative) | Round 2 Quiet (`df779ac`) | Change vs Round 1 |
|---|---|---:|---:|---:|---:|
| GET JSON | Throughput | 25.3% (73.4k / 293.0k) | 96.4% | **80.7%** (235.8k / 291.7k) | +55.4 pp (3.21× RPS) |
| GET JSON | P99 Ratio | 10.552× (3.73 / 0.35 ms) | 1.000× | **1.145×** (0.410 / 0.359 ms) | −89% P99 |
| GET JSON | Alloc Delta | +21,182 B/req | +1,234 B/req | **+1,245 B/req** | −94.1% |
| POST JSON + Bearer | Throughput | 22.1% (51.7k / 235.8k) | 92.4% | **80.0%** (188.9k / 239.2k) | +57.9 pp (3.65× RPS) |
| POST JSON + Bearer | P99 Ratio | 11.144× (4.70 / 0.42 ms) | 1.077× | **1.223×** (0.512 / 0.418 ms) | −89% P99 |
| POST JSON + Bearer | Alloc Delta | +24,386 B/req | +1,432 B/req | **+1,437 B/req** | −94.1% |

## Factor Isolation Diagnosis (`c=16`, [`http-client-diag.txt`](http-client-diag.txt))

| Case | RPS | Delta vs Plain | P99 (ms) | Client B/req | Delta B/req |
|---|---:|---:|---:|---:|---:|
| Plain GET (`c=16`) | 286,655 | — | 0.367 | 2,715 | — |
| Plain + `AutomaticDecompression.All` (`c=16`) | 262,217 | −8.5% | 0.383 | 3,149 | +434 B |
| Plain + `LinkedCTS.CancelAfter(30s)` (`c=16`) | 275,225 | −4.0% | 0.373 | 3,028 | +313 B |
| LaraNet GET `Timeout(0)` (no `CancelAfter`, `c=16`) | 242,405 | −15.4% | 0.413 | 3,710 | +995 B |
| LaraNet GET default (`c=16`) | 226,000 | −21.2% | 0.419 | 3,960 | +1,245 B |

The quiet run matches Round 1's plain `HttpClient` baseline (`291.7k` vs `293.0k` RPS GET; `239.2k` vs `235.8k` RPS POST), whereas the shared-host `perf-revise` run had compressed the baseline under contention and overstated the ratio. On a quiet machine, the `perf-revise` pass eliminates 94% of per-request allocation overhead and delivers a 3.2–3.7× throughput gain, passing throughput at `c=1` (`91.0%` GET, `91.9%` POST+Bearer), but **`c=16` still misses** the ≥ 90% throughput (`80.7%` / `80.0%`), ≤ 1.10× P99 (`1.145×` / `1.223×`), and ≤ +512 B/req (`+1,245 B` / `+1,437 B`) comparison rules.

The remaining gap breaks down cleanly into four causes in `src/LaraNet.Core/Http/Client/`:

1. **`AutomaticDecompression = DecompressionMethods.All`** (`HttpFactory.cs`): costs **−8.5% RPS and +434 B/req** even on uncompressed responses because `SocketsHttpHandler` injects `Accept-Encoding` and wraps decompression handling per request.
2. **Per-request `CancellationTokenSource(timeoutDuration)` + timer registration** (`PendingRequest.SendTransportCoreAsync`): costs **~5–6% RPS and +250–313 B/req** (`LaraNet GET Timeout(0)` climbs from `226.0k` to `242.4k` RPS and drops from `3,960` to `3,710 B/req`) due to `TimerQueue` lock contention across 16 concurrent callers.
3. **Eager response materialization & nested async streaming** (`PendingRequest.SendTransportCoreAsync` + `ReadBodyStreamingAsync` + `HeaderNames.ReadList`): accounts for the remaining **~6.9% RPS and +561 B/req** on GET — eagerly copying every response header into a `List<KeyValuePair<string, string>>` via `HeaderNames.ReadList(reply)`, allocating `ClientRequest` + `ClientResponse`, running nested async state machines (`SendTransportCoreAsync` → `ReadBodyStreamingAsync` → `ReadAsStreamAsync`), and renting/returning 16 KB `ArrayPool` chunks with a two-`ReadAsync` EOF probe on every small response.
4. **POST + Bearer builder overhead** (`+192 B/req` above GET): `HttpFactory.WithToken` allocates `PendingRequest`, a 4-slot header `List`, `"Bearer " + token`, and a `RemoveAll` predicate closure in `SetHeader`, then mutates headers again in `PrepareSync` to append `Content-Type: application/json`.

## Verdict

**Benchmarks run; revise (HTTP client).** Gate checks remain **Kept** (0 B/req from Round 1; unchanged). The HTTP client improved 3.2–3.7× in throughput and cut allocation overhead by 94% (`+21.2 KB → +1.25 KB` GET, `+24.4 KB → +1.44 KB` POST), passing `c=1` throughput (`91.0%` / `91.9%`), but misses all three comparison rules at `c=16` (`80.7%` / `80.0%` throughput, `1.145×` / `1.223×` P99, `+1,245 B` / `+1,437 B/req`).
