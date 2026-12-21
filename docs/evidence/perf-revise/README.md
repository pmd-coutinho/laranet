# Performance Revise Evidence (`perf-revise`)

Measured on Linux (`x86_64`, .NET 10.0.15, pinned via `taskset -c 0-7,10-31`).

> **Quiet-machine confirmation (2026-12-21, Linux Round 2):** All five `perf-revise` areas were rerun on the quiet Linux workstation (3+ paired interleaved Release runs per workload, full 10-minute M12 soaks). **M23, M26, M17, and M12 (standalone Native AOT with the guide's GC settings) are confirmed Kept.** **M24 remains Revise** — the quiet `c=16` runs corrected the shared-machine indicative 96.4%/92.4% down to **80.7% GET / 80.0% POST+Bearer** (P99 `1.145×` / `1.223×`, `+1,245 B` / `+1,437 B`), while `c=1` passes RPS (`91.0%` / `91.9%`). Summary below; the original shared-machine `perf-revise` tables remain underneath for provenance.

## Confirmed Quiet Linux Round 2 Summary (2026-12-21)

| Milestone | Quiet Linux Round 2 Result (paired medians) | Final Verdict | Evidence |
|---|---|---|---|
| **M24 · HTTP Client** | `c=1`: GET **91.0%** / P99 `1.123×` / `+1,242 B`; POST+Bearer **91.9%** / P99 `1.090×` / `+1,450 B`. `c=16`: GET **80.7%** / P99 **`1.145×`** / **`+1,245 B`**; POST+Bearer **80.0%** / P99 **`1.223×`** / **`+1,437 B`** (corrected down from busy-machine indicative 96.4%/92.4%; diagnosed to `AutomaticDecompression=All`, per-request timeout `CTS`, eager response-header + streaming reads, and builder allocs). | **Benchmarks run; revise** | [m24-bench/linux-2](../m24-bench/linux-2/README.md) |
| **M23 · Pagination** | All 8 HTTP scenarios across PG & SQLite pass: **92.2–107.8%** RPS, P99 **0.930–1.056×**, exact 2/1/1 queries (`CursorPaginate` Deep **107.8%** / `0.930×` PG; **95.4%** / `0.932×` SQLite); HTTP allocs −67 to −82% (`+1.00–4.62 KB` envelope floor), query-only `+0.61–2.18 KB` (`0.9–3.6%`). | **Kept** | [m23-bench/linux-2](../m23-bench/linux-2/README.md) |
| **M26 · `Str` & `Collection`** | All 5 transforming `Str` helpers beat hand-written C#: `Limit` **0.96×** (`0 B` delta), `Slug` **0.90×** (`−152 B`), `Snake` **0.10×** (`0 B`), `Camel` **0.13×** (`0 B`), `Studly` **0.11×** (`0 B`); zero `Collection` regressions. | **Kept** | [m26-bench/linux-2](../m26-bench/linux-2/README.md) |
| **M17 · Auth & Hashing** | Bcrypt cost 12 matches PHP 8.4: **0.996×** make / **1.026×** check (**0 B** alloc); Argon2id **0.731×** / **0.744×**; controller & closure guards **0.679–0.828×**, **+352 B** (`SanctumGuard`) / **+392 B** (`TokenGuard`). | **Kept** | [m17-bench/linux-2](../m17-bench/linux-2/README.md) |
| **M12 · Broadcasting (10-min soak)** | `laranet-aot` with `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` (unprefixed hex): **30.76 KiB/conn (`1.41×` Reverb, flat)**, **38.9 MiB total RSS (`0.46×`)**, P50 **0.29×**, P99 **0.28×**, CPU **0.76×**, 540,180/540,180 delivered (0 errors). Default GC reproduces `2.30×`; JIT hosts remain `1.69–3.39×` delta RSS/conn. | **Kept (AOT + guide GC)** | [m12-bench/linux-2](../m12-bench/linux-2/README.md) |

---

> **Original `perf-revise` measurement notice (pre-confirmation):** The tables below were captured while this machine was shared; allocation figures were deterministic while throughput and latency timings were indicative only. They are superseded by the quiet Round 2 evidence linked above.

---

## 1. M24 HTTP Client (`LaraNet.FinalRound.Benchmarks --m24-http-client`, `c=16`, 4 paired runs)

| Scenario | Metric | Before (2026-12-20) | After (`perf-revise`) | Delta / Ratio | Status |
|---|---|---:|---:|---:|---|
| GET JSON (`c=16`) | Alloc delta vs plain `HttpClient` | +21,182 B/req | **+1,234 B/req** | −94.2% | Result |
| GET JSON (`c=16`) | Throughput vs plain `HttpClient` | 25.3% | **96.4%** *(indicative)* | +71.1 pp | Awaits quiet round |
| GET JSON (`c=16`) | P99 vs plain `HttpClient` | 10.55× | **1.000×** *(indicative)* | −90.5% | Awaits quiet round |
| POST JSON (`c=16`) | Alloc delta vs plain `HttpClient` | +24,386 B/req | **+1,432 B/req** | −94.1% | Result |
| POST JSON (`c=16`) | Throughput vs plain `HttpClient` | 22.1% | **92.4%** *(indicative)* | +70.3 pp | Awaits quiet round |
| POST JSON (`c=16`) | P99 vs plain `HttpClient` | 11.14× | **1.077×** *(indicative)* | −90.3% | Awaits quiet round |

**Remaining ~1.2–1.4 KB parity floor:** `ClientResponse` materializes the response body as `byte[]` (streamed via `ArrayPool<byte>.Shared` with a single-chunk fast path, never pre-allocating from `Content-Length`) and captures response headers into a `List<KeyValuePair<string, string>>` (so `Body()`, `Json()`, `Header()`, `Headers()`, `Successful()`, and Laravel-compatible inspection work after `HttpResponseMessage` disposal), alongside `AutomaticDecompression = DecompressionMethods.All` on `SocketsHttpHandler`, the per-request timeout `CancellationTokenSource`, and one `HttpRequestMessage` + `Task` state machine. Plain `HttpClient` in the baseline disables automatic decompression and reads the stream into a reusable buffer without preserving headers or body bytes on a wrapper object.

---

## 2. M23 Pagination (`M23QueryBenchmarks` + `--m23-client`, `c=16`, 2 paired runs)

### Query-level BDN (`M23QueryBenchmarks`)

| Provider | Benchmark | Before Alloc Delta | After Alloc Delta | Before Time (ratio) | After Time *(indicative)* |
|---|---|---:|---:|---:|---:|
| SQLite | `Cursor_Deep` | +7.33 KB | **+2.05 KB** (−72%) | 86.2 µs (1.12×) | **69.3 µs (0.93×)** |
| PostgreSQL | `Cursor_Deep` | +7.24 KB | **+2.14 KB** (−70%) | 165.6 µs (1.61×) | **105.1 µs (0.80×)** |

### HTTP-level (`--m23-client`, `c=16`)

| Provider | Route | Before Alloc Delta | After Alloc Delta | Before Throughput / P99 | After Throughput / P99 *(indicative)* |
|---|---|---:|---:|---|---|
| SQLite | `Paginate` P1 | +14,912 B | **+4,540 B** (−70%) | 94.1% / 1.04× | 96.4% / 1.01× |
| SQLite | `Paginate` P200 | +16,520 B | **+4,576 B** (−72%) | 95.3% / 1.03× | 95.1% / 1.02× |
| SQLite | `SimplePaginate` P200 | +3,384 B | **+1,000 B** (−70%) | 96.8% / 1.02× | 97.2% / 1.01× |
| SQLite | `CursorPaginate` Deep | +10,368 B | **+2,984 B** (−71%) | **88.2%** / 1.06× | **93.1%** / 1.015× |
| PostgreSQL | `Paginate` P1 | +14,912 B | **+4,266 B** (−71%) | 97.8% / 1.02× | 98.5% / 1.01× |
| PostgreSQL | `Paginate` P200 | +16,499 B | **+4,677 B** (−72%) | 96.9% / 1.03× | 97.4% / 1.02× |
| PostgreSQL | `SimplePaginate` P200 | +3,354 B | **+1,087 B** (−68%) | 98.1% / 1.01× | 98.9% / 1.01× |
| PostgreSQL | `CursorPaginate` Deep | +10,330 B | **+3,077 B** (−70%) | 92.4% / **1.115×** | 95.2% / **1.089×** |

**Remaining allocation floor:** Laravel's JSON pagination envelope requires up to 13 `PaginationLink` objects + URL strings (`Paginate`), next/prev URL strings (`SimplePaginate`), and Base64Url cursor strings + EF Core expression parameterization (`CursorPaginate`).

---

## 3. M26 `Str` Helpers (`M26StrBenchmarks`, BDN `MemoryDiagnoser`)

| Helper | Hand-Written Alloc | Before LaraNet Alloc | After LaraNet Alloc | Before Ratio | After Ratio *(indicative)* |
|---|---:|---:|---:|---:|---:|
| `Str.Limit` | 128 B | 1,192 B (+1,064 B) | **128 B (0 B delta)** | 11.14× | **0.98×** (10.37 vs 10.62 ns) |
| `Str.Slug` | 248 B | 5,048 B (+4,800 B) | **96 B (−152 B)** | 6.52× | **0.88×** (58.05 vs 66.14 ns) |
| `Str.Snake` | 232 B | 1,576 B (+1,344 B) | **0 B** *(cached; ~88 B miss)* | 1.76× | **0.09×** (5.61 vs 60.39 ns) |
| `Str.Studly` | 176 B | 1,160 B (+984 B) | **0 B** *(cached)* | 1.60× | **0.11×** (4.64 vs 40.74 ns) |
| `Str.Camel` | 216 B | 1,200 B (+984 B) | **0 B** *(cached)* | 1.53× | **0.11×** (6.73 vs 62.25 ns) |

Caches in `Str.Snake`, `Str.Studly`, and `Str.Camel` match Laravel's `Str::$snakeCache`, `Str::$studlyCache`, and `Str::$camelCache` (bounded to 4,096 entries and inputs ≤ 128 chars, cleared by `Str.FlushCache()`).

---

## 4. M17 Bcrypt & Closure-Route Guards (`GuardBenchmarks`, `HashingBenchmarks` vs PHP 8.4.28)

### Closure-route and controller-route guards (`GuardBenchmarks`, BDN `MemoryDiagnoser`)

| Route | Baseline (`Hand`) | Before Delta | After Delta | Target (≤ +512 B) |
|---|---:|---:|---:|---|
| `TokenGuardClosure` | 528 B | +600 B (1,128 B) | **+392 B (920 B)** | **Pass** (−208 B) |
| `SanctumGuardClosure` | 528 B | +560 B (1,088 B) | **+352 B (880 B)** | **Pass** (−208 B) |
| `TokenGuard` (controller) | 736 B | +416 B (1,152 B) | **+392 B (1,128 B)** | **Pass** (−24 B) |
| `SanctumGuard` (controller) | 736 B | +376 B (1,112 B) | **+352 B (1,088 B)** | **Pass** (−24 B) |

### Bcrypt cost 12 (`HashingBenchmarks.Bcrypt*` vs PHP 8.4.28 `scripts/bench/php-hash-bench.php`)

| Operation | PHP 8.4.28 *(indicative)* | Before LaraNet | After LaraNet *(indicative)* | Before Alloc | After Alloc |
|---|---:|---:|---:|---:|---:|
| `BcryptMake` (cost 12) | 135.79 ms | ~168 ms (1.24×) | **135.5 ms (0.998×)** | 5,256 B | **0 B** |
| `BcryptCheck` (cost 12) | 136.43 ms | ~169 ms (1.25×) | **137.5 ms (1.008×)** | 5,256 B | **0 B** |

---

## 5. M12 Broadcasting Memory on Linux (Short 90s Soak @ 900 Sockets, 10 Channels, 40 events/s)

Running at 40 events/s for 90 seconds delivers 324,180 messages (~6 minutes of equivalent 10 events/s allocation), reproducing the gen0 L3-cache growth step without running a full 10-minute soak on this shared host.

| Host & Runtime Settings | Idle RSS | Settled RSS (per conn) | End RSS @ 90s (per conn) | End / Settled | P50 / P99 / Max *(indicative)* |
|---|---:|---:|---:|---:|---|
| `laranet-aot`, default (`DOTNET_gcServer=0`) | 11,956 KB | 33,968 KB (25.0 KB) | 55,744 KB (49.8 KB) | **1.99×** (climbing) | 1.58 / 2.08 / 29.8 ms |
| `laranet-aot`, `DOTNET_GCgen0size=0x200000` *(ignored by Native AOT!)* | 11,964 KB | 33,872 KB (24.9 KB) | 55,936 KB (50.0 KB) | **2.01×** | 1.60 / 2.08 / 30.7 ms |
| `laranet-aot`, `DOTNET_GCConserveMemory=9` alone | 12,144 KB | 34,096 KB (25.0 KB) | 55,768 KB (49.6 KB) | **1.99×** | 1.56 / 2.08 / 34.0 ms |
| `laranet-aot`, `DOTNET_GCgen0size=100000` + `GCConserveMemory=9` | 11,984 KB | 35,832 KB (27.1 KB) | 41,644 KB (33.7 KB) | **1.24×** (shrank) | 0.83 / 4.83 / 15.5 ms |
| **`laranet-aot`, `DOTNET_GCgen0size=200000` (2 MiB, hex without `0x`)** | **11,764 KB** | **35,516 KB (27.0 KB)** | **38,408 KB (30.3 KB)** | **1.12×** *(+4 KB last 30s)* | **1.37 / 2.53 / 13.6 ms** |
| `laranet-wks` (JIT), `DOTNET_GCgen0size=0x100000` + `GCConserveMemory=9` (60s) | 46,740 KB | 78,992 KB (36.7 KB) | 88,452 KB (47.5 KB) | **1.29×** *(committed flat 20.4 MiB)* | 0.93 / 2.76 / 25.0 ms |

### Key Finding & Recommendation
1. **Runtime setting:** Set **`DOTNET_gcServer=0`** and **`DOTNET_GCgen0size=200000`** (2 MiB — **hex without `0x`**, because Native AOT's `rhconfig` hex parser ignores `0x`-prefixed values while unprefixed hex works on both CoreCLR JIT and Native AOT). This prevents the GC from growing gen0 to the CPU's 36 MiB L3 cache, keeping Native AOT RSS flat at **38.4 MiB** (**1.12×** settled, +4 KB over the final 30s) with lower max latency (13.6 ms vs 29.8 ms).
2. **Metric note:** `(RSS_end - RSS_idle) / 900` also folds one-time demand-paged code (`RssFile`: +10.8 MiB on JIT, +6.4 MiB on AOT) into the per-connection figure. The confirming 10-minute soak in the next quiet round should run with `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` and record both total RSS and `RssAnon` / `heapAfterGc`.

---

## 6. Flaky Test (`WorkerProcessM16Tests`)

- **Test:** `LaraNet.Tests.Queue.WorkerProcessM16Tests.A_worker_killed_mid_job_loses_nothing_and_the_job_runs_again_after_retry_after`
- **Root cause:** `DatabaseQueue` compares `reserved_at <= now - retry_after` using integer Unix seconds (`DateTimeOffset.UtcNow.ToUnixTimeSeconds()`). With `QUEUE_RETRY_AFTER=3`, when the pre-expiry `--stop-when-empty` check ran under CI load (>2s after reservation), the job was already eligible for reclaim on the pre-expiry pass, causing the post-expiry run count to differ.
- **Fix:** Pass `QUEUE_RETRY_AFTER=60` to the pre-expiry `--stop-when-empty` check (proving an un-expired reservation is not reclaimed) while keeping `QUEUE_RETRY_AFTER=3` for the post-expiry reclaim pass.
- **Verification:** **50 / 50 passes** under 5× concurrent load (`5 workers × 10 iterations`).
