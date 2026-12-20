# M24 Linux benchmarks — HTTP client, gates, and encryption

- **Date:** 2026-12-20
- **Revision:** `689be0e` (code under `src/` unchanged from M27 HEAD)
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK 10.0.404 / runtime 10.0.15, Server GC (`gcServer=true`, default). See [`docs/evidence/linux-bench/environment.md`](../../linux-bench/environment.md).
- **Pre-run machine state:** [`pre-run-load.txt`](pre-run-load.txt) (load avg `1.19, 1.07, 1.15`, no competing `dotnet` processes).
- **CPU pinning:** Kestrel server pinned to P-cores `0-7,10-15`; load/client driver pinned to E-cores `16-31`; BenchmarkDotNet pinned to `0-7,10-15`.
- **Harness:** `benchmarks/LaraNet.FinalRound.Benchmarks/M24Benchmarks.cs` (`--m24-server`, `--m24-http-client`, `--m24-http-diag`, `--m24-gate-client`, and BenchmarkDotNet `M24GateAndCryptBenchmarks`).

## 1. Gate check on a request (`c=32`, 6 interleaved pairs)

Matched routes on the same Kestrel server (`0-7,10-15`), driven by a pooled HTTP/1.1 client (`16-31`, 32 concurrent workers, 2s warmup + 5s measurement per side, forward/reversed alternating across 6 pairs). A static middleware places the authenticated `M24BenchUser` in `request.Items`; baselines perform the equivalent inline `if (user is null || ...)` check, while candidates call `req.Gate().Allows(...)` or attach `.Can("edit-article")` route middleware. Server allocations are measured per run via `/_bench/gc` (`GC.GetTotalAllocatedBytes(precise: true)`).

Raw log: [`gate-http-pairs.txt`](gate-http-pairs.txt)

| Scenario | Baseline RPS | LaraNet RPS | Throughput | Baseline P99 (ms) | LaraNet P99 (ms) | P99 Ratio | Baseline B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Gate.Allows("edit-article")` | 395,525 | 394,293 | **99.5%** | 0.490 | 0.492 | **1.015×** | 352 | 352 | **0 B** | 0 |
| `Gate.Allows("update", resource)` | 404,068 | 394,231 | **97.7%** | 0.488 | 0.495 | **1.016×** | 352 | 352 | **0 B** | 0 |
| `can:edit-article` middleware | 388,265 | 384,746 | **98.4%** | 0.493 | 0.502 | **1.008×** | 352 | 352 | **0 B** | 0 |

All three gate paths pass every comparison rule comfortably (≥ 97.7% throughput, ≤ 1.016× P99, **+0 B/req**).

## 2. HTTP client vs plain `HttpClient` (`c=16`, 6 interleaved pairs)

Both clients run on `16-31` against the same loopback Kestrel `/echo` endpoint (`0-7,10-15`, 16 concurrent workers, 2s warmup + 5s measurement per side, 6 alternating pairs). Both send/receive the same source-generated JSON payload (`M24EchoPayload`, `M24JsonContext.Default.M24EchoPayload`) and verify status + deserialized body. Client-side allocations are measured with `GC.GetTotalAllocatedBytes(precise: true)` across each timed window.

Raw log: [`http-client-pairs.txt`](http-client-pairs.txt)

| Scenario | Plain `HttpClient` RPS | LaraNet `Http` RPS | Throughput | Plain P99 (ms) | LaraNet P99 (ms) | P99 Ratio | Plain B/req | LaraNet B/req | Alloc Delta | Errors |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `GET JSON (/echo)` | 293,004 | 73,412 | **25.3%** | 0.355 | 3.732 | **10.552×** | 2,719 | 23,901 | **+21,182 B** | 0 |
| `POST JSON + Bearer (/echo)` | 235,777 | 51,651 | **22.1%** | 0.417 | 4.678 | **11.144×** | 3,764 | 28,150 | **+24,386 B** | 0 |

### Diagnosed cause of the HTTP client miss

Factor isolation against the same `/echo` endpoint ([`http-client-diag.txt`](http-client-diag.txt)):

| Case | RPS | P50 (ms) | P99 (ms) | Client B/req | Gen0 (3s) |
|---|---:|---:|---:|---:|---:|
| Plain `HttpClient` GET (`c=1`) | 36,327 | 0.024 | 0.052 | 2,715 | 15 |
| LaraNet `Http` GET (`c=1`) | 29,816 | 0.031 | 0.052 | 23,903 | 117 |
| **Plain `HttpClient` GET (`c=16`)** | **303,986** | **0.037** | **0.346** | **2,714** | **135** |
| Plain + `AutomaticDecompression.All` (`c=16`) | 281,900 | 0.039 | 0.370 | 3,147 (+433 B) | 144 |
| Plain + `LinkedCTS.CancelAfter(30s)` (`c=16`) | 292,355 | 0.038 | 0.361 | 3,027 (+313 B) | 143 |
| **Plain + `ReadBodyAsync` 16 KB buffer loop (`c=16`)** | **99,342** | **0.087** | **2.492** | **19,354 (+16,640 B)** | **391** |
| Plain + `LinkedCTS` + 16 KB buffer loop (`c=16`) | 98,016 | 0.084 | 2.585 | 19,666 (+16,952 B) | 385 |
| LaraNet `Http` GET `Timeout(0)` (`c=16`) | 72,000 | 0.113 | 3.911 | 23,800 (+21,086 B) | 284 |
| **LaraNet `Http` GET default (`c=16`)** | **70,683** | **0.115** | **4.016** | **23,897 (+21,183 B)** | **280** |

Root causes in `src/LaraNet.Core/Http/Client/`:

1. **Per-request 16 KB buffer in `PendingRequest.ReadBodyAsync` (~78.5% of the GET allocation delta and most of the throughput/P99 collapse).** `ReadBodyAsync` allocates `var chunk = new byte[16 * 1024];` plus a `new MemoryStream()` and `buffer.ToArray()` on every request — even when `Content-Length` is known and small (77 bytes here). Adding that loop alone to plain `HttpClient` drops `c=16` throughput from 303,986 to 99,342 RPS (**32.7%**), spikes P99 **7.2×** (0.346 → 2.492 ms), and adds **+16,640 B/req**, triggering ~3× more Gen0 pauses (1.75 GB/s allocation rate across 16 workers). Renting the read buffer from `ArrayPool<byte>.Shared` (or fast-pathing known `Content-Length <= MaxResponseSize` via `ReadAsByteArrayAsync`) removes this immediately.
2. **Eager per-request allocations in `PendingRequest` / `PrepareAsync` / `AttemptAsync` / `TransportAsync` (~4.2 KB/req on GET).** Every `HttpFactory.GetAsync` allocates a `PendingRequest` with 8 eagerly instantiated collections (including two `Dictionary` instances), copies headers three times (`PrepareAsync`, `AttemptAsync`, `TransportAsync`), allocates a `Prepared` record, an empty `PhpArray`, a `ClientRequest`, `HeaderNames.Read` + `ClientResponse`, `AutomaticDecompression.All` (+433 B/req), and 4 async state machines. Lazy-initializing optional collections on `PendingRequest` and avoiding redundant header/attribute copies when no callbacks/middleware/fakes are active removes most of this.
3. **Double DOM conversion on `POST JSON` (+3,204 B/req over GET).** `PendingRequest.PostAsync<T>` calls `JsonSerializer.SerializeToNode(value, typeInfo)` → `Response.EncodePhpJson` → `Encoding.UTF8.GetBytes` and also materializes `ClientData.ToPhp(node)` (`PhpArray`) for `ClientRequest.Data()` even when no fake/middleware inspects it. Serializing directly with `JsonSerializer.SerializeToUtf8Bytes` and parsing `Data()` lazily eliminates the double DOM walk.

## 3. Microbenchmarks — Gate and Crypt (BenchmarkDotNet)

Pinned to `0-7,10-15`, ShortRun (3 warmup, 10 iterations, 1 launch), `MemoryDiagnoser`, zero aborts. Raw logs: [`bdn-run.txt`](bdn-run.txt), [`bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M24GateAndCryptBenchmarks-report-github.md`](bdn-artifacts/results/LaraNet.FinalRound.Benchmarks.M24GateAndCryptBenchmarks-report-github.md).

| Method | Mean | Gen0 | Allocated |
|---|---:|---:|---:|
| `HandWritten_Ability` | 0.21 ns | — | 0 B |
| `Gate_Inspect_Ability` | 25.73 ns | — | **0 B** |
| `Gate_Inspect_Resource` | 40.20 ns | — | **0 B** |
| `Raw_AesGcm_Encrypt` (64 B payload, context) | 1,315 ns | 0.0153 | 320 B |
| `Crypt_Encrypt_Aes256Gcm` (Laravel envelope) | 1,560 ns | 0.0916 | 1,752 B |
| `Crypt_Decrypt_Aes256Gcm` (Laravel envelope) | 2,346 ns | 0.1297 | 2,448 B |
| `Crypt_Encrypt_Aes256Cbc` (Laravel envelope + HMAC) | 2,514 ns | 0.1488 | 2,808 B |
| `Crypt_Decrypt_Aes256Cbc` (Laravel envelope + HMAC) | 3,514 ns | 0.1869 | 3,584 B |

## Verdict

**Benchmarks run; revise.** Gate checks pass every comparison rule (97.7–99.5% throughput, 1.008–1.016× P99, +0 B/req; 25.7–40.2 ns / 0 B in microbenchmarks), and `Crypt` adds ~245 ns over raw `AesGcm` for Laravel's base64/JSON envelope. The HTTP client fails throughput (22.1–25.3%), P99 (10.55–11.14×), and allocations (+21.2–24.4 KB/req) under concurrency, primarily due to `PendingRequest.ReadBodyAsync` allocating `new byte[16 * 1024]` per request, plus eager `PendingRequest` collections, redundant header copies, and `JsonNode`+`PhpArray` round-tripping on JSON POSTs.
