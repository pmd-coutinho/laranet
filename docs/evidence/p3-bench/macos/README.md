# P3 · Performance rerun: `JsonResource` after `a1e9098` and 16 MiB download drop check (macOS)

**Date:** 2026-12-17
**Revision:** `a1e9098` (after P3 inline `ResourceObject` entries, per-item collection references and encoded property-name cache)
**Download bisect revisions:** `01babac` (`4d97009`'s parent), `4d97009` (raw Kestrel transport pinned block memory pool), and `a1e9098` (current `main`)

These results are **not comparable in absolute terms** with Linux results; only the paired ratios against the reference or baseline measured in the same interleaved run on this machine are comparable.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`), `arm64`, on AC power, kept awake with `caffeinate -dimsu` for every run.
- **Toolchain:** Official .NET SDK 10.0.405 (runtime 10.0.16, `~/.dotnet`), Release builds.
- **GC mode:** Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>` / `DOTNET_gcServer=1`) for all HTTP hosts (`LaraNet.Routing.Benchmarks --resource-server`, `LaraNet.Storage.Benchmarks`); Concurrent Workstation GC for BenchmarkDotNet (`M21JsonResourceBenchmarks`).
- **No core pinning:** macOS does not support thread-to-core pinning (`taskset` is unavailable). Workloads ran one at a time on an idle machine; pre-run load averages and top CPU users are recorded in [`pre-resource-http-load.txt`](pre-resource-http-load.txt), [`pre-bdn-load.txt`](pre-bdn-load.txt), [`pre-download-01babac-load.txt`](pre-download-01babac-load.txt), [`pre-download-4d97009-load.txt`](pre-download-4d97009-load.txt) and [`pre-download-main-load.txt`](pre-download-main-load.txt).

## 1. M21 `JsonResource` after `a1e9098` (vs plain source-generated DTO)

Both paths produce byte-identical JSON payloads (verified before measurement: 123 B single, 9,436 B 100-item collection, 200 B conditional admin).

### BenchmarkDotNet (`M21JsonResourceBenchmarks`, Concurrent Workstation GC)

Raw log and report: [`m21-bdn/bdn.log`](m21-bdn/bdn.log), [`m21-bdn/results/M21JsonResourceBenchmarks-report-github.md`](m21-bdn/results/M21JsonResourceBenchmarks-report-github.md).

| Scenario | Plain DTO | `JsonResource` | P2 (`01babac`) ratio / alloc | After `a1e9098` time ratio | After `a1e9098` alloc delta |
|---|---:|---:|---|---:|---:|
| Single object | 199.3 ns, 224 B | 253.6 ns, 392 B | 1.44×, +280 B | **1.27×** | **+168 B** |
| 100-item collection | 12,271.5 ns, 6,248 B | 12,553.3 ns, 20,512 B | 1.41×, +27,768 B | **1.02×** | **+14,264 B** |
| Conditional (`When` + `MergeWhen`, admin=true) | 282.8 ns, 248 B | 389.1 ns, 728 B | 1.57×, +576 B | **1.38×** | **+480 B** |
| Conditional (`When` + `MergeWhen`, guest=false) | 205.1 ns, 248 B | 262.4 ns, 456 B | 1.43×, +320 B | **1.28×** | **+208 B** |

### HTTP pairs (`--bench-resource-http --runs 3`, Server GC, c=32)

Raw log and JSON: [`m21-resource-http/resource-http.log`](m21-resource-http/resource-http.log), [`m21-resource-http/resource-http-results.json`](m21-resource-http/resource-http-results.json).

| Scenario | P2 (`01babac`) | Throughput (`res`/`dto`, median, range) | P50 ratio (median, range) | P99 ratio (median, range) | Alloc delta B/req | Verdict |
|---|---|---|---:|---:|---:|---|
| `single` | 100.2%, P99 1.02×, +280 B | **99.6%** (99.1–100.2%) | **1.00×** (1.00–1.00×) | **1.01×** (0.99–1.04×) | **+168 B** | **Pass** |
| `conditional-admin` | 100.7%, P99 1.00×, +576 B | **99.5%** (98.8–101.4%) | **1.01×** (0.99–1.02×) | **1.02×** (0.97–1.03×) | **+480 B** | **Pass** |
| `collection-100` | 92.8%, P99 1.14×, +27,768 B | **98.1%** (96.7–98.5%) | **1.01×** (1.00–1.01×) | **1.07×** (1.04–1.08×) | **+14,264 B** | **Pass** |

- `collection-100` now meets every target: throughput rose from **92.8%** to **98.1%** (≥ 90%), P50 dropped from **1.10×** to **1.01×**, P99 dropped from **1.14×** (1.10–1.15×) to **1.07×** (1.04–1.08×, ≤ 1.10× across all 3 pairs), BenchmarkDotNet time dropped from **1.41×** to **1.02×**, and allocations dropped by another 49% from **+27,768 B/req** to **+14,264 B/req** (Gen0/Gen1 per run dropped from 145–151 / 26–28 to 101–104 / 4–5 vs 32–33 / 1 for the plain DTO).
- **Verdict:** **Pass** — M21 now meets every target (**Kept**).

## 2. 16 MiB download drop investigation (`01babac` → `4d97009` → `a1e9098`) and `upload-local-4m` control

Harness: [`benchmarks/LaraNet.Storage.Benchmarks`](../../../../benchmarks/LaraNet.Storage.Benchmarks/Program.cs) `--bench-http --runs 3` (3 paired, interleaved Release runs against ASP.NET Core `Results.File` / `IFormFile.CopyToAsync` on each revision). Raw logs and JSON:
- `01babac` (`4d97009`'s parent): [`m20-download/01babac/http-bench.log`](m20-download/01babac/http-bench.log), [`m20-download/01babac/http-results.json`](m20-download/01babac/http-results.json)
- `4d97009`: [`m20-download/4d97009/http-bench.log`](m20-download/4d97009/http-bench.log), [`m20-download/4d97009/http-results.json`](m20-download/4d97009/http-results.json)
- `a1e9098` (current `main`, also `upload-local-4m` control): [`m20-download/main-a1e9098/http-bench.log`](m20-download/main-a1e9098/http-bench.log), [`m20-download/main-a1e9098/http-results.json`](m20-download/main-a1e9098/http-results.json)

| Workload | Revision | Throughput (median, range) | P50 ratio (median, range) | P99 ratio (median, range) | Alloc delta / op (LaraNet vs Ref) | Peak RSS (LaraNet / Ref) | Verdict |
|---|---|---|---:|---:|---:|---|---|
| `download-local-16m` (c=8, 16 MiB) | `01babac` | **117.7%** (107.3–123.2%) | **0.84×** (0.78–0.95×) | **0.90×** (0.84–0.93×) | +72.9 KB (214.9 vs 141.9 KB) | 163.4 / 174.4 MiB | **Pass** |
| `download-local-16m` (c=8, 16 MiB) | `4d97009` | **102.8%** (96.0–105.9%) | **1.04×** (0.99–1.10×) | **0.86×** (0.79–0.90×) | +79.5 KB (219.8 vs 140.3 KB) | 163.7 / 174.2 MiB | **Pass** |
| `download-local-16m` (c=8, 16 MiB) | `a1e9098` (`main`) | **106.5%** (101.8–108.1%) | **0.98×** (0.94–1.04×) | **0.83×** (0.82–0.89×) | +80.3 KB (219.6 vs 139.6 KB) | 163.7 / 174.3 MiB | **Pass** |
| `download-public-16m` (c=8, 16 MiB) | `01babac` | **112.7%** (100.4–114.6%) | **0.87×** (0.85–1.05×) | **0.90×** (0.87–0.90×) | +70.5 KB (212.1 vs 141.6 KB) | 164.5 / 175.2 MiB | **Pass** |
| `download-public-16m` (c=8, 16 MiB) | `4d97009` | **95.2%** (91.8–98.8%) | **1.10×** (1.06–1.15×) | **0.87×** (0.82–0.89×) | +78.9 KB (218.3 vs 139.1 KB) | 165.1 / 175.3 MiB | **Pass** |
| `download-public-16m` (c=8, 16 MiB) | `a1e9098` (`main`) | **96.5%** (96.2–98.8%) | **1.09×** (1.07–1.10×) | **0.84×** (0.82–0.85×) | +77.7 KB (217.4 vs 140.0 KB) | 165.0 / 175.0 MiB | **Pass** |
| `upload-local-4m` (c=4, 4 MiB, control) | `01babac` | **91.7%** (91.0–93.8%) | **1.09×** (1.07–1.10×) | **1.07×** (1.04–1.09×) | +457.4 KB (545.6 vs 88.3 KB) | 181.2 / 189.3 MiB | — |
| `upload-local-4m` (c=4, 4 MiB, control) | `4d97009` | **93.5%** (93.1–94.5%) | **1.07×** (1.07–1.08×) | **1.15×** (1.03–1.15×) | +14.7 KB (103.0 vs 88.3 KB) | 179.9 / 189.7 MiB | — |
| `upload-local-4m` (c=4, 4 MiB, control) | `a1e9098` (`main`) | **93.7%** (92.2–94.4%) | **1.07×** (1.06–1.08×) | **1.07×** (1.04–1.14×) | +14.8 KB (103.1 vs 88.3 KB) | 180.0 / 189.6 MiB | **Pass** |

### Finding and profile (`dotnet-trace` CPU + GCAllocationTick on `01babac` vs `4d97009`)

- **Real, caused by `4d97009`:** `download-local-16m` dropped from **117.7%** (7,237–8,017 MiB/s) on `01babac` to **102.8%** (6,442–6,957 MiB/s) on `4d97009` and **106.5%** (6,885–7,178 MiB/s) on `main`, and `download-public-16m` dropped from **112.7%** to **95.2%** (`4d97009`) and **96.5%** (`main`). Both still pass all comparison rules (≥ 90% throughput, P99 **0.83–0.84×** ≤ 1.10×), and `upload-local-4m` control on `main` holds at **93.7%**, P99 **1.07×**, **+14.8 KB/op** (vs +457.4 KB/op on `01babac`).
- **Allocation delta clarification:** LaraNet's own per-download allocation rose by **~4.7–6.2 KB/op** (local: 214.9 → 219.6 KB/op; public: 212.1 → 217.4 KB/op), not 14 KB; the rest of the ~14 KB difference against round 3 came from ASP.NET Core's baseline shifting between rounds (~148 → ~140 KB/op).
- **Likely cause (profiled during `--bench-http` `download-local-16m` on `01babac` vs `4d97009`):**
  - **4 KiB `PinnedBlockMemoryPool` blocks + more `sendmsg` scatter-gather work:** `4d97009` switched Kestrel's socket transport from `MemoryPool<byte>.Shared` (`ArrayPool<byte>.Shared` per-thread TLS buckets, unbounded `MaxBufferSize`) to `PinnedBlockMemoryPool` (4 KiB POH-pinned blocks rented/returned through a shared per-`IOQueue` `ConcurrentQueue<MemoryPoolBlock>`). On 64 KiB `StorageResponseBuilder.CopyExactlyAsync` writes, active CPU shifted into `Interop+Sys.SendMessage` (**15.37% → 18.45%**, +3.08%) and `SocketSender.SendAsync` (**15.94% → 18.36%**, +2.42%), with total active CPU rising ~14% (31.9s → 36.4s over 3s) at lower throughput.
  - **Allocations:** ~50–51% of all download allocations come from `SocketPal.SysSend` (multi-segment `IList<ArraySegment<byte>>` scatter-gather marshalling) and ~45% from output-pipe backpressure flush state machines (`TimingPipeFlusher` + `ConcurrentPipeWriter.FlushAsync`), which tick slightly more often under the tighter 4 KiB block pool (+4.7–6.2 KB/op).
  - **Not the heartbeat:** `Heartbeat` accounted for **0.00%** of active CPU in both traces.
  - **Net trade-off:** `4d97009` brought LaraNet onto the same `UseSockets()`/`PinnedBlockMemoryPool` transport ASP.NET Core itself uses, which explains why download throughput converged right onto `Results.File` (~96.5–106.5%, P99 0.83–0.84×) while eliminating 97% of upload allocation overhead. M20 remains **Kept**.
