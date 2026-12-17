# M20 · File storage: macOS containment check and benchmarks

**Date:** 2026-12-17  
**Revision:** `fed4170`

These results are **not comparable in absolute terms** with Linux results; only the paired ratios against a reference measured in the same interleaved run are comparable.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`), `arm64`, on AC power, kept awake with `caffeinate -dimsu` for every run.
- **Toolchain:** .NET SDK 10.0.405 (runtime 10.0.16, Homebrew `dotnet@10`), Release builds; Apple Command Line Tools `26.6.0.0.1781586589` (macOS SDK 26.5).
- **GC mode:** Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>`) for the benchmark hosts and S3 harness, matching `Publishing.App` and `MinimalApi.Baseline`.
- **No core pinning:** macOS does not support thread-to-core pinning (`taskset` is unavailable). Only the benchmark server and load generator were active during measurements; pre-run load averages and top CPU users are recorded in [`pre-http-load.txt`](pre-http-load.txt) and [`pre-s3-load.txt`](pre-s3-load.txt).
- **Native services (Homebrew):**
  - PostgreSQL 17.12 (`127.0.0.1:5432`, `laranet_test`);
  - Redis 8.12.2 (`127.0.0.1:6379`);
  - Mailpit 1.35.1 (`127.0.0.1:19390` SMTP, `127.0.0.1:19391` API);
  - MinIO `RELEASE.2025-10-15T17-29-55Z` (`127.0.0.1:19700` API, `127.0.0.1:19701` console, credentials `minioadmin`/`minioadmin`, scratch data directory);
  - Node v26.14.0 (`npm ci` in `samples/Publishing/Publishing.App`).

## Part A · macOS containment check

- **Release build (`LaraNet.slnx`):** 0 warnings, 0 errors.
- **Storage tests (`FullyQualifiedName~Storage`, MinIO included):** 321 of 323 passed.
  - **2 failures (macOS-specific test setup, not `SecureRoot`):** `LaraNet.Tests.Storage.StorageVerificationM20Tests.N3_TreeDeeperThanAnyKey_IsSkippedByListings(walk: True)` and `(walk: False)` threw `System.IO.PathTooLongException` at `tests/LaraNet.Tests/Storage/StorageVerificationM20Tests.cs:344` in `Directory.CreateDirectory(deepDir)`. The test passes a single ~1,270-byte absolute path (`root` + 600 × `/a`), which exceeds macOS's `PATH_MAX` of 1,024 bytes (Linux is 4,096). `SecureRoot` itself handles 1,023-byte relative keys on macOS via relative `openat`/`mkdirat` handles (proven by `N3_OverlongKeys_FailCleanly_AndExistenceChecksAnswerFalse` passing). **Suggested fix:** create and clean up the deep directory step-by-step using relative handles (or `SecureRoot`) instead of a single `Directory.CreateDirectory` / `Directory.Delete` string.
- **Full suite (`dotnet test LaraNet.slnx -c Release --no-build`):** 4,006 of 4,009 passed, 3 failed, 0 skipped (3m 22s).
  - 2 failures: the `N3_TreeDeeperThanAnyKey_IsSkippedByListings` pair above.
  - 1 failure (macOS-specific): `LaraNet.Tests.Broadcasting.ReviewFixesM12Tests.MAJ3_two_hundred_concurrent_opens_admit_exactly_max_connections` failed with `Connection reset by peer` under 200 concurrent opens; macOS `kern.ipc.somaxconn` is 128 (previously noted in `docs/evidence/backlog-macos/environment.md`).
  - 0 failures shared with Linux CI.
- **APFS scratch checks (25/25 passed):**
  - Confirmed `SecureRoot.IsNative == true` and `Native.Openat2Usable == false` (Darwin component walk active).
  - Internal and external symlinks to files and directories refused with `StoragePathTraversalException` on read, write, delete, stat and `SetVisibility`; `AllFilesAsync` skips symlinks.
  - Case-insensitive APFS: `Hello.txt` / `HELLO.TXT` / `hello.txt` reach the same file, consistent with D16 in `docs/parity/storage.md`.
  - Normalization-insensitive APFS: NFC (`caf\u00E9.txt`) and NFD (`cafe\u0301.txt`) reach the same file, consistent with D14 in `docs/parity/storage.md`.
  - `/tmp` vs `/private/tmp` and `/var/tmp` vs `/private/var/tmp` as disk roots work identically; `storage:link` agrees across the alias paths by device/inode (`Created=false, TargetMismatch=false`) and `storage:unlink` removes the link cleanly.
  - `O_NOFOLLOW` refused symlinks on the final component and at directory walk depths 1, 2 and 3.
  - Signed temporary URL served end-to-end over live Kestrel on macOS: GET 200 with `nosniff`, sandbox CSP and `no-store`; single range 206; tampered signature 403; unsigned fallthrough 404.
- **Native AOT (`osx-arm64`):**
  - `tests/aot/LaraNet.Storage.AotProof` and `tests/aot/LaraNet.Validation.AotProof` both completed IL trimming and ILC native code generation with **0 trim/AOT warnings**.
  - Both failed at the final `clang` link step due to the host Homebrew `dotnet@10` bottle: (1) `-lssl -lcrypto -lbrotli*` require `LIBRARY_PATH="/opt/homebrew/opt/openssl@3/lib:/opt/homebrew/opt/brotli/lib"`; (2) `libSystem.Native.a` in the Homebrew `dotnet@10` 10.0.16 macOS 27 bottle references `_pipe2`, which is absent in the installed Command Line Tools macOS 26.5 SDK.
  - By inspection, `tests/aot/LaraNet.Storage.AotProof/Program.cs:114-117` also asserts NFC and NFD are two distinct files on local disk, which will need a macOS/APFS guard (consistent with D14) once linked against a matching SDK.

## Part B · Benchmarks (3 paired, interleaved Release runs)

Harness: [`benchmarks/LaraNet.Storage.Benchmarks`](../../../../benchmarks/LaraNet.Storage.Benchmarks/Program.cs). Raw logs: [`http-bench.log`](http-bench.log), [`http-results.json`](http-results.json), [`s3-bench.log`](s3-bench.log), [`s3-results.json`](s3-results.json).

### Paired throughput, latency, allocations and peak RSS

| Workload | Reference | Throughput ratio (median, range) | P50 ratio | P99 ratio | Alloc delta / op | Peak RSS (LaraNet / Ref) | Verdict |
|---|---|---|---:|---:|---:|---|---|
| `download-local-16m` (c=8, 16 MiB) | ASP.NET Core `Results.File` | **122.1%** (99.3–122.9%) | 0.82× | 0.90× | +70.9 KB | 160.7 / 173.4 MiB | Pass |
| `download-public-16m` (c=8, 16 MiB) | ASP.NET Core `Results.File` | **115.1%** (99.4–122.9%) | 0.88× | 0.86× | +68.3 KB | 161.9 / 174.3 MiB | Pass |
| `upload-local-4m` (c=4, 4 MiB) | ASP.NET Core `IFormFile.CopyToAsync` | **91.1%** (90.7–91.5%) | 1.10× | 1.05× | +464.9 KB | 178.9 / 187.6 MiB | Pass |
| `s3-put-1m` (c=4, 1 MiB) | Direct `AmazonS3Client.PutObjectAsync` | **101.9%** (94.3–103.1%) | 0.98× | 0.96× | +0.9 KB | 174.1 / 179.2 MiB | Pass |
| `s3-get-1m` (c=4, 1 MiB) | Direct `AmazonS3Client.GetObjectAsync` | **99.7%** (99.4–100.4%) | 1.00× | 1.02× | +0.3 KB | 173.3 / 162.9 MiB | Pass |
| `s3-put-16m` (12 ops, 16 MiB) | Direct `AmazonS3Client.PutObjectAsync` | **83.9%** (80.6–84.1%) | 1.23× | 1.14× | +820.9 KB | 183.3 / 172.7 MiB | Note¹ |
| `s3-get-16m` (12 ops, 16 MiB) | Direct `AmazonS3Client.GetObjectAsync` | **98.2%** (97.6–100.6%) | 1.00× | 1.07× | +0.6 KB | 183.3 / 172.7 MiB | Pass |

¹ `s3-put-16m`: `S3Disk` intentionally switches to sequential 5 MiB multipart upload above 5 MiB (6 HTTP round trips: `InitiateMultipartUpload` + 4 × `UploadPart` + `CompleteMultipartUpload`) to keep memory bounded for arbitrary-size streams, whereas direct `AmazonS3Client.PutObjectAsync` sent all 16 MiB in 1 request. Raising the single-part threshold or pipelining parts would close this gap if desired.

### Streaming memory scaling (1 MB to 1 GB)

| Path | 1 MB alloc / peak RSS | 16 MB alloc / peak RSS | 128 MB alloc / peak RSS | 1 GB alloc / peak RSS |
|---|---|---|---|---|
| LaraNet `download-local` | 0.04 MiB / 72.0 MiB | 0.23 MiB / 72.4 MiB | 1.64 MiB / 75.3 MiB | 12.91 MiB / 90.4 MiB |
| ASP.NET Core `download-local` | 0.03 MiB / 85.6 MiB | 0.16 MiB / 85.8 MiB | 0.89 MiB / 87.0 MiB | 4.59 MiB / 94.0 MiB |
| LaraNet `download-public` | 0.07 MiB / 72.2 MiB | 0.28 MiB / 72.7 MiB | 1.64 MiB / 77.0 MiB | 12.89 MiB / 106.4 MiB |
| ASP.NET Core `download-public` | 0.02 MiB / 85.6 MiB | 0.14 MiB / 86.0 MiB | 0.84 MiB / 87.8 MiB | 5.77 MiB / 102.3 MiB |
| LaraNet `upload-http` (1 MB, 16 MB) | 1.31 MiB / 111.3 MiB | 0.29 MiB / 111.7 MiB | —² | —² |
| LaraNet `disk-put-stream` | 0.07 MiB / 184.8 MiB | 0.09 MiB / 184.8 MiB | 0.28 MiB / 184.8 MiB | 1.81 MiB / 184.9 MiB |
| LaraNet `s3-put-stream` | 0.31 MiB / 188.5 MiB | 1.56 MiB / 188.5 MiB | 10.27 MiB / 188.6 MiB | 88.55 MiB / 193.1 MiB |
| LaraNet `s3-get-stream` | 0.03 MiB / 188.5 MiB | 0.04 MiB / 188.5 MiB | 0.12 MiB / 188.6 MiB | 0.67 MiB / 193.1 MiB |

² Raw Kestrel's default `MaxRequestBodySize` is 30,000,000 bytes (~28.6 MiB); `FormBinding` only lowers it when `WebOptions.MaxRequestBodyBytes` is smaller, so HTTP upload scaling was measured at 1 MB and 16 MB while `LocalDisk.PutAsync(stream)` was measured up to 1 GB. Nothing buffers a whole file on any path.
