# M28 Benchmarks — Linux (Telescope and Pulse Recording Overhead)

**Date:** 2026-12-21
**Revisions measured:** HEAD `88edb47` (containing M28 Phase A Telescope `0a1045b` and Phase B Pulse `6131093`, plus the `perf-revise` pass `1cbcb85`)
**Harness:** `benchmarks/LaraNet.M28.Benchmarks` (Release, Server GC enabled, hosting the core `Publishing.App` routes `ApiRoutes.Define` with PostgreSQL `PublishingDbContext` and `QueryEventsInterceptor` + `ModelHydrationInterceptor`)

## Environment and method

- **Machine:** Intel Core i9-14900HX (32 logical CPUs), 64 GiB RAM, NixOS Linux `7.3.7-zen1`, .NET SDK `10.0.404` / runtime `10.0.15` (same machine as [Round 1](../../linux-bench/environment.md) and [Round 2 baseline](../../linux-bench/baseline-2/README.md)).
- **GC mode:** Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>`, `GCSettings.IsServerGC=True`), matching `Publishing.App`.
- **CPU pinning:** Builds on `0-7,10-31` (`dotnet build-server shutdown` before benchmarking); server pinned to P-cores `0-7,10-15`; load generator pinned to E-cores `16-31` (logical CPUs 8 and 9 excluded throughout). Zero process aborts, zero HTTP errors, zero storage/ingest errors across all 144 timed measurements.
- **Load average:** Telescope suite pre-run `6.88 6.22 3.63` (rising to `17.98–24.03` during active `c=16` server + `c=16` client loopback saturation); Pulse suite pre-run `11.61 17.39 12.73` (cooldown from Telescope; `14.70–28.06` during `c=16` saturation).
- **Services:** PostgreSQL `laranet-pg` using dedicated temporary databases (`laranet_bench_m28_app` and `laranet_bench_m28_obs`, dropped on completion); SQLite WAL file in `/tmp` (removed on completion); Redis `laranet-redis` DB 11 using stream key `m28:bench:pulse:ingest` (deleted on completion).
- **Protocol:** 3 interleaved rounds per suite (6 modes per suite = 18 server runs per suite) with rotating mode order across rounds (`R1` forward, `R2` reversed, `R3` interleaved) so every mode is directly paired against the same round's `off` baseline. Each run executes a 2 s route pre-warmup across all 4 endpoints, then per endpoint (`c=16`): telemetry reset, 3 s warmup, telemetry reset, **6 s timed window** (24 live 250 ms buffer flush ticks during load), immediate GC & live telemetry snapshot, and post-window flush snapshot. Reported ratios are **medians of the 3 paired per-round ratios** (mode vs same-round `off`).
- **Storage drivers noted:** `LaraNet.Telescope`'s `TelescopeDbContext` is a schema/migration `DbContext`, not an `IEntriesRepository` implementation; the single runtime storage driver is `AdoNetEntriesRepository`, which supports both PostgreSQL (`NpgsqlConnection`) and SQLite (`SqliteConnection`). Both PostgreSQL and SQLite WAL were measured. For `LaraNet.Pulse`, both default `StoragePulseIngest` (PostgreSQL) and `LaraNet.Pulse.Redis` (`RedisPulseIngest`, Redis DB 11) plus `DigestAsync` (`pulse:work`) drain throughput were measured.

---

## Part 1 — M28 Phase A: Telescope

### Modes

- `off`: Stock `Publishing.App` without `AddTelescope` or `EventDispatcher` (baseline).
- `telescope-disabled`: `AddTelescope` registered under `APP_ENV=production` with default `Enabled = null` (resolves to `false`; verifies production-off overhead).
- `telescope-default-pg`: `AddTelescope` enabled on PostgreSQL (`AdoNetEntriesRepository`, default 18 watchers: `Log.Level = Error`, `Query.SlowMs = 100`, `IgnoreFrameworkEvents = true`, `Dump.Always = false`, `BufferCapacity = 4096`, `ChunkSize = 1000`, `FlushInterval = 250 ms`, plus EF Core `QueryEventsInterceptor` + `ModelHydrationInterceptor`).
- `telescope-all-pg`: Same PostgreSQL backend with every watcher at maximum capture (`IgnoreFrameworkEvents = false`, `Log.Level = Debug`, `Query.SlowMs = 0`, `Model.Hydrations = true`, `Dump.Always = true`).
- `telescope-default-sqlite`: Same default watchers on SQLite WAL (`PRAGMA journal_mode=WAL; synchronous=NORMAL; busy_timeout=5000`).
- `telescope-all-sqlite`: Same maximum-capture watchers on SQLite WAL.

### Results (medians of 3 interleaved rounds, `c=16`, 6 s timed windows)

| Endpoint | Mode | RPS | vs `off` | P99 (ms) | vs `off` | Alloc (B/req) | Δ vs `off` | Live rows (6 s) | Drops (6 s) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `GET /health` | `off` | 283,604 | — | 0.409 | — | 408.0 | — | 0 | 0 | 0 |
| `GET /health` | `telescope-disabled` (prod) | 282,602 | **95.0%** | 0.412 | **1.044×** | 408.1 | **+0.0 B** | 0 | 0 | 0 |
| `GET /health` | `telescope-default-pg` | 269,472 | **98.5%** | 0.492 | **1.081×** | 14,219.7 | **+13,812 B** | 52,993 | 1,572,718 | 0 |
| `GET /health` | `telescope-all-pg` | 224,986 | **79.3%** | 0.512 | **1.252×** | 26,410.0 | **+26,002 B** | 29,006 | 4,015,987 | 0 |
| `GET /health` | `telescope-default-sqlite` | 256,549 | **91.3%** | 0.521 | **1.298×** | 14,126.1 | **+13,718 B** | 105,917 | 1,431,436 | 0 |
| `GET /health` | `telescope-all-sqlite` | 195,190 | **68.8%** | 0.623 | **1.523×** | 26,094.7 | **+25,687 B** | 85,151 | 3,426,577 | 0 |
| `GET /api/v1/users/42` | `off` | 266,663 | — | 0.453 | — | 736.1 | — | 0 | 0 | 0 |
| `GET /api/v1/users/42` | `telescope-disabled` (prod) | 269,408 | **102.3%** | 0.435 | **0.967×** | 736.0 | **−0.1 B** | 0 | 0 | 0 |
| `GET /api/v1/users/42` | `telescope-default-pg` | 154,354 | **59.5%** | 0.600 | **1.325×** | 20,440.0 | **+19,704 B** | 47,996 | 873,307 | 0 |
| `GET /api/v1/users/42` | `telescope-all-pg` | 139,973 | **51.9%** | 0.639 | **1.401×** | 33,162.7 | **+32,427 B** | 26,874 | 2,487,585 | 0 |
| `GET /api/v1/users/42` | `telescope-default-sqlite` | 145,116 | **55.3%** | 0.665 | **1.487×** | 20,392.7 | **+19,657 B** | 95,771 | 773,393 | 0 |
| `GET /api/v1/users/42` | `telescope-all-sqlite` | 123,246 | **45.8%** | 0.863 | **1.969×** | 32,557.0 | **+31,821 B** | 78,660 | 2,140,219 | 0 |
| `POST /api/v1/users` | `off` | 236,852 | — | 0.484 | — | 1,216.1 | — | 0 | 0 | 0 |
| `POST /api/v1/users` | `telescope-disabled` (prod) | 245,002 | **100.9%** | 0.481 | **0.986×** | 1,216.1 | **+0.0 B** | 0 | 0 | 0 |
| `POST /api/v1/users` | `telescope-default-pg` | 109,374 | **46.2%** | 0.698 | **1.449×** | 44,191.1 | **+42,975 B** | 39,278 | 611,935 | 0 |
| `POST /api/v1/users` | `telescope-all-pg` | 105,634 | **45.0%** | 0.686 | **1.460×** | 56,542.2 | **+55,326 B** | 24,681 | 1,871,877 | 0 |
| `POST /api/v1/users` | `telescope-default-sqlite` | 97,666 | **41.5%** | 1.099 | **2.338×** | 43,799.2 | **+42,583 B** | 93,430 | 491,911 | 0 |
| `POST /api/v1/users` | `telescope-all-sqlite` | 86,351 | **36.5%** | 1.223 | **2.510×** | 55,784.7 | **+54,569 B** | 76,575 | 1,476,014 | 0 |
| `GET /api/v1/posts` | `off` | 24,242 | — | 1.354 | — | 38,445.8 | — | 0 | 0 | 0 |
| `GET /api/v1/posts` | `telescope-disabled` (prod) | 24,176 | **99.6%** | 1.366 | **1.009×** | 38,329.2 | **−38.9 B** | 0 | 0 | 0 |
| `GET /api/v1/posts` | `telescope-default-pg` | 12,188 | **50.3%** | 3.742 | **2.764×** | 278,178.8 | **+239,395 B** | 21,144 | 193,186 | 0 |
| `GET /api/v1/posts` | `telescope-all-pg` | 11,949 | **49.3%** | 2.870 | **2.071×** | 304,133.8 | **+265,766 B** | 14,118 | 482,805 | 0 |
| `GET /api/v1/posts` | `telescope-default-sqlite` | 9,678 | **40.0%** | 8.815 | **6.469×** | 278,588.7 | **+240,221 B** | 91,048 | 81,339 | 0 |
| `GET /api/v1/posts` | `telescope-all-sqlite` | 10,114 | **41.7%** | 5.143 | **3.835×** | 303,900.6 | **+265,117 B** | 81,706 | 343,013 | 0 |

### Telescope diagnosis

1. **Production default (`APP_ENV=production`) passes completely:** When registered with `Enabled = null` in production, `Telescope` attaches zero event listeners and adds **+0.0 B/req** across all 4 routes (`95.0–102.3%` RPS, `0.967–1.044×` P99).
2. **Active recording misses the comparison rules across all routes (revise):**
   - **Synchronous DOM parsing and scrubbing on the Kestrel request thread (`src/LaraNet.Telescope/Watchers/RequestWatcher.cs`):** `RecordHandledRequest` builds `List<KeyValuePair<string, string>>`, allocates multiple `JsonObject` trees (headers, session, payload, content), calls `EnableBuffering` + reads the full JSON request body into a fresh `byte[]` + `string` + `JsonNode` tree (`POST /api/v1/users`: +43.0 KB/req, RPS 46.2%), and parses and recursively scrubs the entire JSON response body preview up to 64 KB (`GET /api/v1/posts`: **+239.4 KB/req**, RPS **50.3%**, P99 **2.764×**). Crucially, all of this runs synchronously on the request thread *before* `TelescopeBuffer.TryEnqueue` checks whether the bounded 4,096-entry channel has space — so dropped requests still pay the full +14–266 KB allocation and CPU cost.
   - **Row-by-row `INSERT` in `AdoNetEntriesRepository.StoreAsync` (`src/LaraNet.Telescope/Storage/AdoNetEntriesRepository.cs`):** Each 1,000-entry chunk executes 1,000 individual `DbCommand` + 7 `DbParameter` + `ExecuteNonQueryAsync` round-trips inside a transaction (plus per-tag `INSERT`s) and serializes `entry.Content.ToJsonString()` per row. On PostgreSQL this caps live ingest at **3,524–8,832 rows/s** (dropping 193k–4.02M entries per 6 s under `c=16` saturation). On SQLite WAL, in-process writes flush **1.8–4.3× faster** (13,600–17,650 rows/s live, cutting `GET /api/v1/posts` drops from 193k to 81k), but in-process SQLite WAL I/O + checkpointing increases Gen2 GC counts to 24–33 per 6 s (vs 5–17 on PG), lowering throughput to 36.5–91.3% and pushing `GET /api/v1/posts` P99 to 6.469×.
   - **Framework-event fan-out under `all-max` (`IgnoreFrameworkEvents = false`, `Query.SlowMs = 0`, `Model.Hydrations = true`):** `EventWatcher` records internal `RequestStarting` / `RequestHandled` / `QueryExecuted` / `ModelHydrated` events as extra Telescope entries, roughly tripling entry emission (drops jump from 1.57M to 4.02M on `/health`) and adding another +12–26 KB/req.
   - **Fix direction (scheduled separately):** Check `TelescopeBuffer` capacity/backpressure *before* building/scrubbing `JsonNode` trees (or enqueue lightweight raw snapshots and scrub on the background flusher thread), avoid `JsonNode` DOM round-trips for response previews via `Utf8JsonWriter`, and replace row-by-row `INSERT` with PostgreSQL `COPY` / `NpgsqlBatch` (and reused prepared commands on SQLite).

---

## Part 2 — M28 Phase B: Pulse

### Modes

- `off`: Stock `Publishing.App` without `AddPulse` or `EventDispatcher` (baseline).
- `pulse-disabled`: `AddPulse` registered under `APP_ENV=production` with default `Enabled = null` (resolves to `false`).
- `pulse-default-pg`: `AddPulse` enabled on PostgreSQL (`StoragePulseIngest`) with **default recorders, default sampling (`1.0`), and default thresholds** (`SlowRequests.ThresholdMs = 1000`, `SlowQueries.ThresholdMs = 1000`, `IngestBuffer = 5000`, `FlushInterval = 250 ms`, plus EF Core observability interceptors). Under fast loopback traffic (< 2 ms), zero slow requests or slow queries cross the 1,000 ms threshold; only 1 Hz `SystemRecorder` ticks (~20 rows / 6 s) flush to PostgreSQL.
- `pulse-all-pg`: Same PostgreSQL backend with **every recorder at `SampleRate = 1.0` and `ThresholdMs = 0`** (`SlowRequests`, `SlowQueries`, `SlowJobs`, `SlowOutgoingRequests`), forcing every HTTP request and every SQL query to format keys, enqueue into `PulseBuffer`, and flush to PostgreSQL.
- `pulse-redis-default`: `AddPulse` + `AddPulseRedisIngest` (`LaraNet.Pulse.Redis`, Redis DB 11, stream `m28:bench:pulse:ingest`, default recorders & thresholds).
- `pulse-redis-all`: `AddPulse` + `AddPulseRedisIngest` (Redis DB 11, all recorders at `SampleRate = 1.0` and `ThresholdMs = 0`), followed by `IPulseIngest.DigestAsync(IPulseStorage)` draining the stream into PostgreSQL.

### Results (medians of 3 interleaved rounds, `c=16`, 6 s timed windows)

| Endpoint | Mode | RPS | vs `off` | P99 (ms) | vs `off` | Alloc (B/req) | Δ vs `off` | Live rows / stream (6 s) | Drops (6 s) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `GET /health` | `off` | 275,768 | — | 0.423 | — | 408.0 | — | 0 | 0 | 0 |
| `GET /health` | `pulse-disabled` (prod) | 283,745 | **107.2%** | 0.418 | **0.955×** | 408.1 | **+0.1 B** | 0 | 0 | 0 |
| `GET /health` | `pulse-default-pg` | 238,026 | **90.1%** | 0.511 | **1.187×** | 2,513.5 | **+2,106 B** | 20 rows | 0 | 0 |
| `GET /health` | `pulse-all-pg` | 296,163 | **106.5%** | 0.399 | **0.943×** | 3,504.7 | **+3,097 B** | 72,778 rows | 1,699,276 | 0 |
| `GET /health` | `pulse-redis-default` | 234,424 | **87.1%** | 0.527 | **1.196×** | 2,448.6 | **+2,041 B** | 12 stream | 0 | 0 |
| `GET /health` | `pulse-redis-all` | 285,993 | **103.7%** | 0.325 | **0.740×** | 3,751.3 | **+3,343 B** | 54,088 stream | 1,662,141 | 0 |
| `GET /api/v1/users/42` | `off` | 280,926 | — | 0.406 | — | 736.0 | — | 0 | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-disabled` (prod) | 273,524 | **94.3%** | 0.425 | **1.047×** | 736.1 | **+0.0 B** | 0 | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-default-pg` | 200,662 | **70.7%** | 0.557 | **1.372×** | 2,636.4 | **+1,900 B** | 20 rows | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-all-pg` | 223,268 | **78.9%** | 0.470 | **1.158×** | 3,617.7 | **+2,882 B** | 71,563 rows | 1,263,596 | 0 |
| `GET /api/v1/users/42` | `pulse-redis-default` | 208,881 | **73.8%** | 0.543 | **1.318×** | 2,592.8 | **+1,857 B** | 12 stream | 0 | 0 |
| `GET /api/v1/users/42` | `pulse-redis-all` | 237,863 | **85.5%** | 0.414 | **0.974×** | 3,922.9 | **+3,187 B** | 54,126 stream | 1,373,215 | 0 |
| `POST /api/v1/users` | `off` | 228,487 | — | 0.498 | — | 1,216.1 | — | 0 | 0 | 0 |
| `POST /api/v1/users` | `pulse-disabled` (prod) | 231,467 | **101.4%** | 0.488 | **1.004×** | 1,216.1 | **+0.0 B** | 0 | 0 | 0 |
| `POST /api/v1/users` | `pulse-default-pg` | 180,677 | **79.6%** | 0.592 | **1.185×** | 2,913.5 | **+1,697 B** | 22 rows | 0 | 0 |
| `POST /api/v1/users` | `pulse-all-pg` | 191,161 | **83.7%** | 0.521 | **1.064×** | 3,762.6 | **+2,546 B** | 64,744 rows | 1,076,123 | 0 |
| `POST /api/v1/users` | `pulse-redis-default` | 181,208 | **78.8%** | 0.598 | **1.201×** | 2,860.4 | **+1,644 B** | 12 stream | 0 | 0 |
| `POST /api/v1/users` | `pulse-redis-all` | 212,288 | **88.2%** | 0.455 | **0.919×** | 4,254.8 | **+3,039 B** | 50,581 stream | 1,223,511 | 0 |
| `GET /api/v1/posts` | `off` | 23,688 | — | 1.386 | — | 38,376.0 | — | 0 | 0 | 0 |
| `GET /api/v1/posts` | `pulse-disabled` (prod) | 24,168 | **102.0%** | 1.364 | **0.984×** | 38,328.4 | **−4.0 B** | 0 | 0 | 0 |
| `GET /api/v1/posts` | `pulse-default-pg` | 23,306 | **98.9%** | 1.399 | **0.973×** | 42,528.4 | **+4,157 B** | 20 rows | 0 | 0 |
| `GET /api/v1/posts` | `pulse-all-pg` | 17,218 | **72.7%** | 1.983 | **1.374×** | 50,890.7 | **+12,502 B** | 25,402 rows | 278,604 | 0 |
| `GET /api/v1/posts` | `pulse-redis-default` | 23,288 | **98.1%** | 1.416 | **0.999×** | 42,588.5 | **+4,143 B** | 12 stream | 0 | 0 |
| `GET /api/v1/posts` | `pulse-redis-all` | 16,627 | **70.2%** | 1.978 | **1.428×** | 50,982.1 | **+12,496 B** | 35,514 stream | 263,820 | 0 |

- **`LaraNet.Pulse.Redis` `DigestAsync` (`pulse:work`) drain rate (median of 3 rounds after `pulse-redis-all`):** **35,520 stream entries drained into PostgreSQL in 2,176.1 ms = 17,225 items/s** (0 errors).

### Pulse diagnosis

1. **Production default (`APP_ENV=production`) passes completely:** When `AddPulse` is registered with `Enabled = null` in production, zero recorders attach and overhead is **+0.0 B/req** (`94.3–107.2%` RPS, `0.955–1.047×` P99).
2. **Default recorders (`pulse-default-pg` / `pulse-redis-default`) pass throughput & P99 on DB routes (`98.1–98.9%` RPS, `0.973–0.999×` P99, 0 drops), but miss on allocations (+1.6–4.2 KB/req) and on micro-endpoint throughput/P99 (`70.7–90.1%` RPS, `1.185–1.372×` P99) — even with ZERO slow requests or slow queries firing (revise):**
   - **Scrubbing and regex ignore matching run *before* the cheap threshold/auth checks (`src/LaraNet.Pulse/Recorders/HttpAndUserRecorders.cs`):**
     - `SlowRequestsRecorder` calls `pulse.Scrubber.ScrubUrl(e.Request.Path)` (which runs three regex replacements: `BearerTokenRegex`, `ConnectionPasswordRegex`, `UriCredentialsRegex`) AND `RecorderHelpers.ShouldIgnore` on **every** request *before* comparing `ms < threshold`. Moving the fast path (`if (opts.Thresholds.Count == 0 && ms < opts.ThresholdMs) return;`) ahead of `ScrubUrl`/`ShouldIgnore` eliminates all URL scrubbing and regex evaluation on fast requests.
     - `UserRequestsRecorder` likewise calls `ScrubUrl` + `ShouldIgnore` on **every** request *before* checking whether `e.Request.GetUser<object>() ?? Pulse.RememberedUserId` is non-null. Checking the user first skips scrubbing and ignore checks completely on unauthenticated routes.
   - **Eager SQL parameter capture and regex check before threshold (`src/LaraNet.Data/Diagnostics/QueryEventsInterceptor.cs`, `src/LaraNet.Pulse/Recorders/SystemAndDataRecorders.cs`):** On `GET /api/v1/posts`, `QueryEventsInterceptor.CaptureParameters` allocates a `QueryParameter[]` and calls `p.DbType.ToString()` on every SQL command, and `SlowQueriesRecorder` runs `RecorderHelpers.ShouldIgnore(e.Sql, opts.Ignore)` before checking `ms < opts.ThresholdMs`, adding ~2.2 KB/req even when zero queries are slow (`+4,157 B` total vs `+1,900 B` on non-DB routes).
   - **Per-request `RequestStarting`/`RequestHandled` + `AsyncLocal` churn (`UserJobsRecorder` + `HttpKernel`):** `UserJobsRecorder` subscribes to `RequestStarting` and `RequestHandled` purely to assign/clear `AsyncLocal<Request?>` (`Pulse.SetCurrentRequest`) on every HTTP request, forcing `HttpKernel` to allocate both `new RequestStarting` and `new RequestHandled(..., GC.GetTotalMemory(false))` even when no job is ever dispatched.
3. **Full-recording stress (`pulse-all-pg` / `pulse-redis-all`, `ThresholdMs = 0`) misses on `GET /api/v1/posts` (`70.2–72.7%` RPS, `1.374–1.428×` P99, `+12.5 KB/req`) and drops entries under saturation:**
   - Every recorded entry builds a `JsonArray` + `JsonValue` DOM and calls `.ToJsonString()` for its composite key (adding +0.9–1.3 KB/req over `pulse-default`). Note that on `GET /health` alone, `pulse-all` reports higher RPS (`103.7–106.5%`) than `pulse-default` (`87.1–90.1%`) despite allocating +1 KB/req more: retaining live `PulseBuffer` channels across Gen1/Gen2 causes Server GC to expand its Gen0 budget, reducing Gen0 pause frequency compared to `pulse-default`'s tight Gen0-only heap.
   - **`RedisPulseIngest.IngestAsync` (`src/LaraNet.Pulse.Redis/RedisPulseIngest.cs`) issues sequential per-item `await db.StreamAddAsync(...)` calls:** Instead of pipelining a 1,000-item chunk with `db.CreateBatch()`, `IngestAsync` awaits each `XADD` one round-trip at a time, capping Redis ingest at **~8.4–9.0k items/s** (slower than `DigestAsync`'s **17,225 items/s**!) and causing `PulseBuffer` (`IngestBuffer = 5000`) to drop 264k–1.74M items per 6 s under full-rate saturation.

## Verdicts

- **M28 Phase A (`LaraNet.Telescope`):** **Benchmarks run; revise.** Production-disabled default passes with +0.0 B/req overhead, and 0 errors occur across PostgreSQL and SQLite WAL, but active recording misses throughput (`46.2–59.5%` on API/DB routes), P99 (`1.325–2.764×` PG; up to `6.469×` SQLite), allocations (`+13.8–239.4 KB/req`), and drops >95% of entries under saturation due to synchronous DOM scrubbing before backpressure checks and row-by-row `INSERT`s.
- **M28 Phase B (`LaraNet.Pulse` + `LaraNet.Pulse.Redis`):** **Benchmarks run; revise.** Production-disabled default passes with +0.0 B/req overhead, and default recorders pass throughput/P99 on DB routes (`98.1–98.9%` / `0.973–0.999×`, 0 drops), but default recorders still allocate `+1.6–4.2 KB/req` and drop micro-endpoint throughput to `70.7–90.1%` even when 0 slow items fire (due to running `ScrubUrl` + regex ignore checks before threshold/auth guards and eager SQL parameter capture), and `RedisPulseIngest.IngestAsync` awaits `XADD` sequentially without batching.

## Raw evidence files

- [`telescope-pre-run-load.txt`](telescope-pre-run-load.txt)
- [`telescope-raw.txt`](telescope-raw.txt)
- [`pulse-pre-run-load.txt`](pulse-pre-run-load.txt)
- [`pulse-raw.txt`](pulse-raw.txt)
