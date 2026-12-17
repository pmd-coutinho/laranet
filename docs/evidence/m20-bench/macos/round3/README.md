# M20 · File storage: macOS round 3 (S3 multipart rerun, upload allocation profile, Native AOT)

**Date:** 2026-12-17
**Revision:** `4575586` (after `b035464` concurrent S3 multipart uploads and `6268b3d` macOS test/AOT fixes)

These results are **not comparable in absolute terms** with Linux results; only the paired ratios against a reference measured in the same interleaved run are comparable.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`), `arm64`, on AC power, kept awake with `caffeinate -dimsu` for every run.
- **Toolchain:** Official .NET SDK 10.0.405 (runtime 10.0.16, installed in `~/.dotnet`), Release builds; Apple Command Line Tools `26.6.0.0.1781586589`.
- **GC mode:** Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>`) for the benchmark hosts and S3 harness (`benchmarks/LaraNet.Storage.Benchmarks`).
- **No core pinning:** macOS does not support thread-to-core pinning (`taskset` is unavailable). Only the benchmark server and load generator were active during measurements; pre-run load averages and top CPU users are recorded in [`pre-s3-load.txt`](pre-s3-load.txt) and [`pre-http-load.txt`](pre-http-load.txt).
- **Native services (Homebrew):** PostgreSQL 17.12 (`127.0.0.1:5432`, `laranet_test`), Redis 8.12.2 (`127.0.0.1:6379`), Mailpit (`127.0.0.1:19390` SMTP, `127.0.0.1:19391` API), MinIO `RELEASE.2025-10-15T17-29-55Z` (`127.0.0.1:19700` API, `127.0.0.1:19701` console, credentials `minioadmin`/`minioadmin`, scratch data directory).

## 1. Native AOT on macOS (`osx-arm64`)

Run before any benchmarks via `scripts/dev/aot-proofs.sh` with `~/.dotnet/dotnet` (official .NET 10.0.405 SDK). Full log: [`aot-proofs.log`](aot-proofs.log).

- **Result:** **12 of 12 AOT proofs published with 0 trim/AOT warnings and passed** (`Auth`, `Broadcasting`, `Cache`, `Cache.Redis`, `Inertia`, `Mail`, `Queue`, `Routing`, `Storage`, `Testing`, `Validation`, `Views`).
- `LaraNet.Storage.AotProof` passed all local (APFS) and S3 (MinIO) checks, closing the macOS Native AOT revise item.

## 2. S3 uploads rerun after `b035464` (3 paired, interleaved Release runs)

Harness: [`benchmarks/LaraNet.Storage.Benchmarks`](../../../../../benchmarks/LaraNet.Storage.Benchmarks/Program.cs) `--bench-s3 --runs 3`. Raw log and JSON: [`s3-bench.log`](s3-bench.log), [`s3-results.json`](s3-results.json).

`S3Disk` uses Laravel's 16 MiB multipart threshold (`>= 16 MiB`), 5 MiB part size, concurrency 3, and a 64 MiB pooled byte budget. `awssdk` is direct `AmazonS3Client.PutObjectAsync` / `GetObjectAsync`; `awsxfer` is `TransferUtility` with the same 16 MiB threshold, 5 MiB part size, and concurrency 3.

| Workload | Reference | Throughput ratio (median, range) | P50 ratio | P99 ratio | Alloc delta / op | Verdict |
|---|---|---|---:|---:|---:|---|
| `s3-put-1m` (c=4, 1 MiB, control) | Direct `PutObjectAsync` | **101.2%** (94.2–101.9%) | 1.00× | 0.96× | +0.8 KB | Pass |
| `s3-get-1m` (c=4, 1 MiB, control) | Direct `GetObjectAsync` | **101.1%** (99.1–101.7%) | 1.00× | 0.97× | +0.3 KB | Pass |
| `s3-get-16m` (12 ops, 16 MiB) | Direct `GetObjectAsync` | **101.6%** (101.4–101.8%) | 0.97× | 0.96× | +1.4 KB | Pass |
| `s3-put-16m` (12 ops, 16 MiB) | Direct `PutObjectAsync` | **183.4%** (182.7–185.1%) | 0.54× | 0.56× | +826.9 KB | Pass |
| `s3-put-16m` (12 ops, 16 MiB) | `TransferUtility` (like-for-like) | **223.3%** (220.5–226.1%) | 0.45× | 0.45× | −205.7 KB | Pass |
| `s3-put-64m` (12 ops, 64 MiB) | Direct `PutObjectAsync` | **201.1%** (199.4–202.7%) | 0.50× | 0.50× | +3,021.9 KB | Pass |
| `s3-put-64m` (12 ops, 64 MiB) | `TransferUtility` (like-for-like) | **247.5%** (247.1–248.7%) | 0.41× | 0.38× | −820.7 KB | Pass |

- **S3 streaming scaling (1 MB → 1 GB):** RSS stayed flat at 316.4–316.8 MiB across 1 MB, 16 MB, 128 MB and 1 GB. A 1 GB `s3-put-stream` completed in 1,204 ms (80.65 MiB transient allocs); a 1 GB `s3-get-stream` completed in 444 ms (0.65 MiB allocs).
- **Verdict:** S3 uploads pass all targets against both direct `PutObjectAsync` (up from 83.9% / P99 1.14× before `b035464`) and `TransferUtility` (like-for-like multipart, allocating 206–821 KB less per op).

## 3. HTTP rerun (`upload-local-4m`) and allocation profile

Harness: `benchmarks/LaraNet.Storage.Benchmarks --bench-http --runs 3` (3 paired, interleaved Release runs). Raw log and JSON: [`http-bench.log`](http-bench.log), [`http-results.json`](http-results.json).

| Workload | Reference | Throughput ratio (median, range) | P50 ratio | P99 ratio | Alloc delta / op | Peak RSS (LaraNet / Ref) | Verdict |
|---|---|---|---:|---:|---:|---|---|
| `download-local-16m` (c=8, 16 MiB) | ASP.NET Core `Results.File` | **130.7%** (130.3–131.1%) | 0.77× | 0.74× | +66.6 KB | 161.8 / 172.9 MiB | Pass |
| `download-public-16m` (c=8, 16 MiB) | ASP.NET Core `Results.File` | **119.7%** (119.1–122.0%) | 0.84× | 0.79× | +62.3 KB | 163.2 / 173.7 MiB | Pass |
| `upload-local-4m` (c=4, 4 MiB) | ASP.NET Core `IFormFile.CopyToAsync` | **93.4%** (90.5–93.4%) | 1.09× | 1.02× | **+503.3 KB** | 180.4 / 187.8 MiB | **Revise** (alloc) |

### Allocation profile of `upload-local-4m`

Captured with `dotnet-trace collect --providers Microsoft-Windows-DotNETRuntime:0x1:5` (GCAllocationTick verbose) on both servers at c=4 (320 × 4 MiB uploads). Full `dotnet-trace report topN` output in [`upload-alloc-profile.txt`](upload-alloc-profile.txt).

- **LaraNet (`ServerBootstrap.RunAsync`):** 603.7 KB/op at c=4 (145.1 KB/op at c=1).
- **ASP.NET Core (`WebApplication.CreateSlimBuilder()`):** 105.9 KB/op at c=4 (88.1–88.6 KB/op in benchmark).
- **Top allocating frames on LaraNet (inclusive / exclusive):**
  1. `GC.AllocateUninitializedArray` (57.96% exclusive) via `SocketConnection+<DoReceive>d__27.MoveNext` → `Pipe.AllocateWriteHeadSynchronized` → `Pipe.RentMemory` → `SharedArrayPool<byte>.Rent` (**52.85% inclusive**), plus `Pipe.CreateSegmentUnsynchronized` (2.52%) and array pool resize (8.45%). On ASP.NET Core this path is **0%** of allocations.
  2. `FileBufferingReadStream+<ReadAsync>d__39.MoveNext` → `StreamHelperExtensions+<DrainAsync>d__3.MoveNext` → `AsyncTaskMethodBuilder<int>.GetStateMachineBox` (**34.97% inclusive**, 25.04% exclusive). This is ASP.NET Core's `FormFeature` temp-file spill (> 64 KB) and appears on both servers (~82 KB/op on ASP.NET Core).
- **Root cause:** `src/LaraNet.Core/Hosting/ServerBootstrap.cs:33-35` constructs `SocketTransportFactory(Options.Create(new SocketTransportOptions()), NullLoggerFactory.Instance)` without Kestrel's `PinnedBlockMemoryPool` (`IMemoryPoolFactory<byte>`). Without it, Kestrel's socket receive pipe falls back to `MemoryPool<byte>.Shared` (`SharedArrayPool<byte>`), whose per-core 4 KB bucket overflows when 4 concurrent 4 MiB uploads hold up to 1 MiB of pipe segments each (`MaxReadBufferSize`), forcing `GC.AllocateUninitializedArray` on ~100–125 × 4 KB segments per upload. ASP.NET Core's `CreateSlimBuilder()` registers Kestrel's `PinnedBlockMemoryPool` factory, which pools pinned 4 KB slabs without hitting `SharedArrayPool<byte>`'s bucket cap.
- **Suggested fix (not applied in this round):** Pass a `PinnedBlockMemoryPool`-backed `IMemoryPoolFactory<byte>` (or configure `SocketTransportOptions.CreateBoundMemoryPool` matching `UseKestrelCore`'s `DefaultMemoryPoolFactory`) when constructing `SocketTransportFactory` in `src/LaraNet.Core/Hosting/ServerBootstrap.cs`.
