# M28 on Linux after lazy request memory · 2026-12-21

**Pulse still needs revision.** The three previously slow User and Create cases clear 90%, but the default Health tail exceeds 1.10× on both backends. **Telescope stays kept for production-disabled use.** Active development capture still costs throughput, increases tail latency on Posts and drops telemetry under saturation.

All 272 main HTTP measurements (152 Pulse and 120 Telescope) and 18 diagnostic HTTP measurements completed with zero unexpected HTTP statuses, transport errors, storage or ingest errors and no aborts. These load checks validate status codes. They do not independently verify every payload or telemetry field.

## Method

The [machine check](../../linux-bench/baseline-4/README.md) matches [Round 3](../linux-2/README.md). The earlier M28 run used `ce3f640`. The current HTTP measurements used the unmodified Release harness at `ba4ccdf`, which defers the heap reading until a listener asks for `RequestHandled.MemoryBytes`. The benchmark-only diagnostics below used a separate build, leaving the measured HTTP binary unchanged.

- Intel Core i9-14900HX, 24 physical cores, 32 logical CPUs, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404`, runtime `10.0.15`. Every M28 server reported Server GC. Tooling used CPUs `0-7,10-31`, servers and in-process probes `0-7,10-15`, load clients `16-31`. CPUs 8–9 were always excluded.
- Suites ran serially. [Pulse](pulse-pre-run-load.txt) started at 2.92 and resumed at 2.97 for two extra pairs. [Telescope](telescope-pre-run-load.txt) started at 2.92 and resumed at 2.97. Each suite waited for a one-minute load below 3. Within a suite, the previous loopback load remains in the average. Each new server start had a fresh check for competing builds, tests and benchmarks.
- Each suite used freshly created PostgreSQL databases `laranet_bench_m28_r4_app` and `laranet_bench_m28_r4_obs`. We seeded the publishing database once per suite and dropped both afterward. Each SQLite server used a fresh temporary WAL database with `synchronous=NORMAL`. Redis DB 11 was initially empty. We deleted only `m28:bench:pulse:ingest` and verified DB 11 was empty afterward.
- [The harness](../../../../benchmarks/LaraNet.M28.Benchmarks/Program.cs) hosts the publishing API directly on Kestrel. `off` omits both packages. `disabled` registers the package in production with its default settings. Active modes enable the package and both EF Core interceptors. The application uses PostgreSQL in every mode. Backend names refer to telemetry storage.
- Each fresh server received 500 ms of pre-warmup per route, then a status check, reset, 3 s warmup, reset and 6 s timed load per route at **16 concurrent workers**. The client read GC counters and live telemetry, then forced a flush. Drops are telemetry items per timed window. Live database rates use the pre-flush row count divided by six. The configured flush interval was 250 ms and batches held up to 1,000 items.
- The first three rounds used Round 3's forward, reverse and interleaved orders. Pulse ran five complete rounds because the original misses were narrow. After the first three showed substantial Health variance, we scheduled two further rounds of `off`, `disabled` and both default backends in opposite orders. Telescope ran five full rounds because its first two pairs straddled 90% on multiple active routes. For example, default SQLite User ranged from 83.0% to 99.9%. All measured pairs count. The raw `ROUND` lines record the exact order.
- Ratios and allocation differences are **medians of per-round comparisons to the same suite's matching `off` route**. Absolute values are separate medians. In particular, the ratio of two displayed medians need not equal the median ratio. Only rounds with the mode under test contribute to its ratio. The raw `RESULT` fields give round and mode, route, req/s, P50/P95/P99 in ms, B/request, Gen0/1/2 counts, HTTP errors, drops, backend errors, live rows, flushed rows and final stream length.

**Route key.** Health is `GET /health`, User is `GET /api/v1/users/42`, Create is `POST /api/v1/users` and Posts is `GET /api/v1/posts?page=1&pageSize=20`. The expected status was 201 for Create and 200 otherwise.

**Miss key.** R means throughput below 90%, P means P99 above 1.10×, and A flags excess allocation. As in Round 3, Pulse uses 512 B extra on non-DB routes and 10% on Posts. The [comparison rules](../../../../ROADMAP.md#comparison-rules) also flag unchanged user controls above 128 B, Health at 1,024 B and database increases above 512 B for investigation. The tables apply those control limits to Telescope, with 10% for Posts. The keep decisions concern both production-disabled packages and Pulse's active defaults. Other modes characterize opt-in stress or development capture. A missing performance target remains a miss in those modes.

## Pulse

**Benchmarks run, revise the default health check tail.** The three previous throughput misses cleared 90% in both the first five and the full seven pairs. User rose from 88.4% to 96.1% on PostgreSQL. Create rose from 87.4% to 98.5% on PostgreSQL and from 89.1% to 93.5% on Redis. All eight default throughput medians now reach 90.1–101.8%. **Health P99 misses twice**, from 1.033× to 1.149× on PostgreSQL and from 0.993× to 1.103× on Redis. Six other tails pass at 0.982–1.066×. No default buffer drops occurred.

[Pulse results](pulse-raw.txt) cover 152 timed windows. Sample rates were 1.0, with 1,000 ms slow-request and slow-query thresholds by default. The `all` modes set every slow threshold to zero. Both backends used a 5,000-item buffer. This workload has fast anonymous requests, so the defaults mostly measure the fixed event and interceptor costs plus periodic server metrics.

| Route | Mode | R4 req/s | R3 → R4 throughput | R4 P99 ms | R3 → R4 P99 | R4 B/req | R4 Δ B/req | R4 rows/s¹ | R4 drops | Miss |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Health | off | 284,262 | — | 0.414 | — | 408.0 | — | 0.0 | 0 | — |
| Health | disabled | 282,521 | 101.4% → 99.1% | 0.418 | 1.017 → 1.017× | 408.1 | +0.1 | 0.0 | 0 | — |
| Health | default-pg | 256,176 | 98.3% → 90.1% | 0.473 | 1.033 → 1.149× | 528.2 | +120.2 | 3.3 | 0 | P |
| Health | all-pg | 292,568 | 103.9% → 102.4% | 0.401 | 0.853 → 0.948× | 1,737.2 | +1,329.2 | 13,498.2 | 1,666,633 | A |
| Health | redis-default | 265,787 | 99.7% → 92.9% | 0.466 | 0.993 → 1.103× | 528.2 | +120.2 | 2.0 | 0 | P |
| Health | redis-all | 267,512 | 94.6% → 95.2% | 0.324 | 0.764 → 0.779× | 1,978.8 | +1,570.8 | 117,034.0 | 934,766 | A |
| User | off | 274,964 | — | 0.432 | — | 736.0 | — | 0.0 | 0 | — |
| User | disabled | 277,475 | 98.3% → 101.1% | 0.418 | 1.037 → 0.984× | 736.1 | +0.1 | 0.0 | 0 | — |
| User | default-pg | 261,244 | 88.4% → 96.1% | 0.430 | 1.088 → 0.982× | 856.2 | +120.2 | 3.3 | 0 | — |
| User | all-pg | 234,442 | 82.6% → 83.7% | 0.444 | 1.114 → 1.030× | 2,017.5 | +1,281.4 | 12,482.2 | 1,325,824 | R, A |
| User | redis-default | 269,832 | 90.5% → 96.0% | 0.417 | 1.097 → 1.000× | 856.1 | +120.1 | 2.0 | 0 | — |
| User | redis-all | 220,986 | 84.9% → 80.5% | 0.402 | 0.877 → 0.918× | 2,347.6 | +1,611.6 | 107,975.0 | 669,778 | R, A |
| Create | off | 237,558 | — | 0.498 | — | 1,216.1 | — | 0.0 | 0 | — |
| Create | disabled | 237,650 | 95.7% → 101.2% | 0.489 | 0.985 → 1.000× | 1,216.1 | +0.0 | 0.0 | 0 | — |
| Create | default-pg | 225,916 | 87.4% → 98.5% | 0.507 | 1.088 → 1.028× | 1,336.3 | +120.2 | 3.3 | 0 | — |
| Create | all-pg | 203,165 | 82.4% → 88.1% | 0.483 | 1.010 → 0.958× | 2,366.6 | +1,150.6 | 11,505.0 | 1,144,196 | R, A |
| Create | redis-default | 220,472 | 89.1% → 93.5% | 0.530 | 1.089 → 1.066× | 1,336.1 | +120.1 | 2.0 | 0 | — |
| Create | redis-all | 191,821 | 76.3% → 80.7% | 0.457 | 0.930 → 0.932× | 2,748.3 | +1,532.3 | 109,557.2 | 492,246 | R, A |
| Posts | off | 23,350 | — | 1.405 | — | 38,337.8 | — | 0.0 | 0 | — |
| Posts | disabled | 24,014 | 99.6% → 100.3% | 1.376 | 0.956 → 1.001× | 38,473.5 | +57.6 | 0.0 | 0 | — |
| Posts | default-pg | 23,645 | 97.6% → 101.8% | 1.405 | 1.024 → 0.988× | 40,532.3 | +2,199.9 | 3.3 | 0 | — |
| Posts | all-pg | 18,114 | 72.5% → 78.3% | 1.902 | 1.480 → 1.314× | 47,396.9 | +9,035.4 | 4,534.5 | 292,790 | R, P, A |
| Posts | redis-default | 23,627 | 92.5% → 99.8% | 1.401 | 1.050 → 0.993× | 40,573.6 | +2,230.6 | 2.0 | 0 | — |
| Posts | redis-all | 16,431 | 75.0% → 71.1% | 1.998 | 1.307 → 1.377× | 50,557.4 | +12,219.6 | 49,316.7 | 0 | R, P, A |

¹ PostgreSQL counts live entries plus aggregate rows divided by six. Multiple samples can update one aggregate. Redis uses the stream's cumulative `entries-added` immediately after each flushed result, divided by six. This measures accepted entries per second of offered traffic, including any final drain, unlike the capped `streamLen`. The two backends count different units.

### Paired default results in round order

| Route | Mode | Paired req/s ratios | Paired P99 ratios |
|---|---|---|---|
| GET /health | default-pg | 86.1% / 86.4% / 94.0% / 96.7% / 88.6% / 103.4% / 90.1% | 1.198 / 1.185 / 1.165 / 1.039 / 1.149 / 1.010 / 1.143 |
| GET /health | redis-default | 89.7% / 87.3% / 95.9% / 92.9% / 87.4% / 103.0% / 100.6% | 1.103 / 1.164 / 1.078 / 1.134 / 1.182 / 1.022 / 1.027 |
| GET /api/v1/users/42 | default-pg | 96.4% / 89.7% / 106.7% / 91.5% / 96.1% / 89.2% / 97.9% | 0.975 / 1.108 / 0.889 / 1.066 / 0.982 / 1.074 / 0.963 |
| GET /api/v1/users/42 | redis-default | 93.6% / 94.9% / 106.6% / 96.2% / 96.0% / 90.0% / 99.7% | 1.007 / 1.000 / 0.853 / 1.002 / 0.989 / 1.089 / 0.940 |
| POST /api/v1/users | default-pg | 103.2% / 98.5% / 94.1% / 92.1% / 99.6% / 98.8% / 87.0% | 0.984 / 1.002 / 1.060 / 1.028 / 1.040 / 0.940 / 1.172 |
| POST /api/v1/users | redis-default | 94.5% / 94.4% / 92.7% / 93.5% / 92.8% / 92.8% / 96.4% | 1.084 / 1.063 / 1.048 / 1.060 / 1.106 / 1.066 / 1.096 |
| GET /api/v1/posts | default-pg | 97.0% / 101.8% / 98.9% / 106.0% / 102.0% / 96.7% / 104.3% | 1.026 / 0.972 / 1.019 / 0.951 / 0.988 / 1.072 / 0.917 |
| GET /api/v1/posts | redis-default | 97.2% / 100.9% / 90.2% / 99.8% / 102.2% / 98.1% / 103.9% | 1.049 / 0.993 / 1.109 / 1.009 / 0.966 / 0.974 / 0.952 |

Health is the first timed route. Its off baseline varied from 249,304 to 307,897 req/s. In the first five pairs, Health reached 88.6% / 89.7% throughput and 1.165× / 1.134× P99 (PostgreSQL / Redis). Two more pairs brought throughput just over the line. Tail latency still exceeded 1.10× in five of seven PostgreSQL pairs and four of seven Redis pairs. The Redis median is 0.428 / 0.388 ms. Rounding the ratio to two decimal places would obscure that miss. Only one of the fourteen default Health windows had a Gen2 collection.

The unchanged non-DB allocation cost is about 120 B/request. Posts adds 2,200 / 2,231 B (5.7% / 5.8%, previously 5.7% / 5.4%). This exceeds the ROADMAP's 512 B investigation trigger. The [previous allocation breakdown](../../perf-revise-2/m28/README.md) attributes about 2 KB to enabling EF Core interceptors. The percentage is within the 10% DB criterion. One disabled Posts reading fell to 33,995.7 B during a Gen2 window. All seven pairs are retained.

### Full sampling and retention

With every threshold at zero, even a fast guest request requires URL scrubbing, matching, a composite key and an entry. Posts also executes a count and a page query. Both become slow-query entries. PostgreSQL's live output for Posts rose from 4,369 to 4,535 rows/s. Its buffer still dropped a median 292,790 items in six seconds, up from 278,844. The added work and the background drain explain why the full-sampling modes miss the allocation target everywhere, also lose throughput on User, Create and Posts and miss P99 on Posts. These are stress results, outside the production-default gate.

Redis accepted 49.3k–117.0k entries per second of offered traffic. On Posts it dropped zero items at the in-process buffer in every round, as in Round 3. **Zero buffer drops does not mean zero telemetry loss.** With no concurrent digest during load, approximate `MAXLEN 200000` trimmed older entries. Median Posts additions were 295,900 versus about 200,000 retained. After load, `DigestAsync` drained a median 200,025 items at 18,249 items/s (range 17,725–18,554, Round 3 median 18,304). A single consumer at this measured rate could not keep up indefinitely.

## Telescope

**Kept for its production-disabled default.** Registering Telescope in production reached 98.6–108.8% throughput with 0.936–1.027× P99, at most 0.1 B extra per non-DB request, no recorded entries and zero drops. As in Round 3, active capture is for local debugging. It misses several targets and loses entries under saturation.

[The 120 timed windows](telescope-raw.txt) cover default watchers and every watcher on PostgreSQL and SQLite WAL. The maximum setting includes framework events and debug logs, enables hydration tracking and dumps, and sets `Query.SlowMs` to zero. The buffer holds 4,096 entries.

| Route | Mode | R4 req/s | R3 → R4 throughput | R4 P99 ms | R3 → R4 P99 | R4 B/req | R4 Δ B/req | R4 live rows/s | R4 drops | Miss |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Health | off | 266,741 | — | 0.446 | — | 408.0 | — | 0.0 | 0 | — |
| Health | disabled | 293,935 | 96.9% → 108.8% | 0.409 | 1.007 → 0.954× | 408.1 | +0.1 | 0.0 | 0 | — |
| Health | default-pg | 280,437 | 104.2% → 105.8% | 0.420 | 0.919 → 0.956× | 1,282.3 | +874.3 | 34,834.7 | 1,486,177 | — |
| Health | all-pg | 287,687 | 98.6% → 107.6% | 0.413 | 1.002 → 0.913× | 1,411.7 | +1,003.7 | 23,168.8 | 5,012,681 | — |
| Health | default-sqlite | 296,890 | 103.2% → 113.6% | 0.411 | 0.995 → 0.922× | 953.0 | +545.0 | 20,165.2 | 1,655,838 | — |
| Health | all-sqlite | 306,769 | 104.3% → 118.3% | 0.367 | 0.946 → 0.823× | 683.9 | +275.9 | 16,512.5 | 5,418,883 | — |
| User | off | 272,689 | — | 0.427 | — | 736.0 | — | 0.0 | 0 | — |
| User | disabled | 275,691 | 101.1% → 98.7% | 0.427 | 0.942 → 1.000× | 736.1 | +0.1 | 0.0 | 0 | — |
| User | default-pg | 246,001 | 85.7% → 90.2% | 0.454 | 1.088 → 1.064× | 1,872.1 | +1,136.0 | 33,335.8 | 1,266,082 | A |
| User | all-pg | 240,558 | 84.8% → 88.2% | 0.444 | 1.079 → 1.009× | 1,863.3 | +1,127.3 | 23,335.0 | 4,192,523 | R, A |
| User | default-sqlite | 264,309 | 91.2% → 98.5% | 0.427 | 0.998 → 0.971× | 1,386.5 | +650.5 | 18,917.0 | 1,468,732 | A |
| User | all-sqlite | 267,186 | 87.0% → 97.1% | 0.408 | 1.040 → 0.956× | 1,474.6 | +738.6 | 16,220.5 | 4,708,660 | A |
| Create | off | 239,948 | — | 0.484 | — | 1,216.1 | — | 0.0 | 0 | — |
| Create | disabled | 237,468 | 102.6% → 98.6% | 0.489 | 0.988 → 1.027× | 1,216.1 | +0.0 | 0.0 | 0 | — |
| Create | default-pg | 211,400 | 88.0% → 86.8% | 0.505 | 1.022 → 1.021× | 2,363.2 | +1,147.2 | 25,169.0 | 1,134,129 | R, A |
| Create | all-pg | 205,679 | 85.7% → 84.4% | 0.511 | 1.029 → 1.068× | 2,595.6 | +1,379.6 | 21,835.2 | 3,561,940 | R, A |
| Create | default-sqlite | 224,168 | 97.8% → 93.4% | 0.469 | 0.912 → 0.960× | 2,119.8 | +903.8 | 16,918.7 | 1,241,943 | A |
| Create | all-sqlite | 225,584 | 93.8% → 91.9% | 0.467 | 0.976 → 0.959× | 182.6† | −1,033.4† | 15,343.0 | 3,964,734 | A? |
| Posts | off | 22,390 | — | 1.501 | — | 38,332.9 | — | 0.0 | 0 | — |
| Posts | disabled | 24,129 | 99.9% → 104.9% | 1.327 | 1.048 → 0.936× | 38,467.6 | -0.8 | 0.0 | 0 | — |
| Posts | default-pg | 20,922 | 89.7% → 89.5% | 2.292 | 1.492 → 1.531× | 47,132.6 | +8,580.2 | 10,501.0 | 314,072 | R, P, A |
| Posts | all-pg | 19,878 | 87.8% → 88.8% | 2.161 | 1.584 → 1.483× | 47,954.7 | +8,924.8 | 11,833.8 | 755,809 | R, P, A |
| Posts | default-sqlite | 18,698 | 86.9% → 82.8% | 2.362 | 1.599 → 1.570× | 46,838.1 | +8,485.8 | 10,168.8 | 271,278 | R, P, A |
| Posts | all-sqlite | 19,661 | 83.8% → 85.2% | 2.220 | 1.704 → 1.479× | 53,474.0 | +14,444.1 | 11,668.3 | 751,193 | R, P, A |

† **Allocation uncertainty.** The table preserves medians of the original process-wide `GC.GetTotalAllocatedBytes(precise: true)` deltas. Three of the 120 windows returned impossible negative values, all with 9–23 Gen2 collections. Dropping only those negative samples changes Create all-pg from +1,380 to +1,423 B, Posts all-pg from +8,925 to +14,953 B and Create all-sqlite from −1,033 to −988 B. Four of five Create all-sqlite readings fell below the cost of the same request with recording off. The remaining pair measured +805 B. **A? is inconclusive, not a pass.** Positive readings can also be noisy. Treat full-capture allocation magnitudes as estimates, especially the apparent change from +34.4 KB to +8.5 KB for default SQLite Posts. No allocation fix of that size is established here.

### What active recording costs

- Default User improved from 85.7% to 90.2% on PostgreSQL and 91.2% to 98.5% on SQLite. Create still misses on PostgreSQL (86.8% default, 84.4% all), as does User with every PostgreSQL watcher (88.2%). All non-DB tails are within 1.10×. User and Create exceed the unchanged-control allocation threshold wherever the measurement is interpretable.
- Every active Posts mode misses throughput, tail and allocation targets. Default PostgreSQL / SQLite capture reaches 89.5% / 82.8% with 1.531× / 1.570× P99. The corresponding live rates are 10,501 / 10,169 rows/s, down from 11,834 / 10,503. Active Posts triggers 18–29 Gen2 collections per window, versus none with Telescope disabled. The two SQL queries add bindings and query snapshots to the request snapshot. All watchers additionally record framework events.
- Default PostgreSQL flushes 10.5–34.8k rows/s and SQLite 10.2–20.2k. On Health, even the faster default PostgreSQL writer persists about one row for every eight incoming requests. Drops count entries, so a single request can generate several. Apparent speedups under overflow do not describe the cost of successfully recording every request.
- Laravel's Telescope is a development tool. A faithful capture must retain request and response data, copy selected headers and bodies, collect SQL parameters, scrub secrets and write the resulting entries. Skipping the heap read on rejected requests cannot eliminate that cost. Some overhead is still avoidable. The drop path still constructs events, checks filters and touches shared counters. The query interceptor also builds parameter arrays before the watcher can reject a full queue. A follow-up could measure an earlier capacity check without reducing the detail retained for accepted entries.

## Diagnostics

The diagnostic measurements below are separate from the M28 medians. [Load and competing-process checks](diagnostics-pre-run-load.txt) preceded both runs. The diagnostics used the same Release framework assemblies and a separate build of the benchmark harness.

### Kernel and recording costs

The [dispatch probe](../../../../benchmarks/LaraNet.M28.Benchmarks/DispatchProbe.cs) runs with `taskset -c 0-7,10-15 dotnet LaraNet.M28.Benchmarks.dll probe`. [Raw probe data](probe-raw.txt) include five alternating rounds on one synchronous caller with Server GC. The kernel uses the existing cached-response health scenario, 65,536 warmup calls and 262,144 timed calls per mode. Dispatch uses 2,048 warmup and 4,096 timed operations. It times each operation with a stopwatch and reads per-thread allocated bytes across the loop. The short dispatch timings include timer overhead and occasional pauses. The first two kernel rounds show warmup variation. Allocation counts are much more stable.

| Probe | Mode | ns/op | P99 ns | B/op | Cost ratio | P99 ratio | Drops |
|---|---|---:|---:|---:|---:|---:|---:|
| health-kernel | off | 118.8 | 421 | 128.0 | — | — | 0 |
| health-kernel | disabled | 123.5 | 479 | 128.0 | 1.05× | 1.07× | 0 |
| health-kernel | empty-listener | 179.8 | 490 | 248.0 | 1.56× | 1.24× | 0 |
| dispatch | reuse-event | 46.1 | 49 | 56.0 | — | — | 0 |
| health-kernel | default | 213.6 | 600 | 248.0 | 1.80× | 1.35× | 0 |
| get | pulse-default | 64.5 | 387 | 120.0 | — | — | 0 |
| get | pulse-all | 504.5 | 909 | 392.0 | 7.85× | 2.74× | 0 |
| get | telescope-full | 387.8 | 600 | 344.0 | — | — | 4,096 |
| get | telescope-open | 1,167.6 | 2,047 | 1,376.0 | 4.33× | 3.73× | 0 |
| get | telescope-all-full | 263.0 | 549 | 344.0 | 1.13× | 1.20× | 12,288 |
| get | telescope-all-open | 5,477.4 | 8,864 | 6,432.5 | 21.88× | 15.21× | 0 |
| post | pulse-default | 64.9 | 339 | 120.0 | — | — | 0 |
| post | pulse-all | 1,239.0 | 882 | 384.0 | 10.76× | 2.77× | 0 |
| post | telescope-full | 221.8 | 511 | 336.0 | — | — | 4,096 |
| post | telescope-open | 1,258.2 | 2,279 | 1,544.0 | 5.40× | 3.99× | 0 |
| post | telescope-all-full | 248.1 | 539 | 336.0 | 1.16× | 1.09× | 12,288 |
| post | telescope-all-open | 5,301.9 | 7,142 | 6,600.5 | 22.25× | 14.11× | 0 |
| posts | pulse-default | 127.3 | 442 | 344.0 | — | — | 0 |
| posts | pulse-all | 5,640.4 | 7,587 | 1,624.0 | 52.50× | 17.17× | 0 |
| posts | telescope-full | 934.2 | 898 | 728.0 | — | — | 12,288 |
| posts | telescope-open | 1,929.9 | 3,843 | 2,584.0 | 3.43× | 3.43× | 0 |
| posts | telescope-all-full | 848.9 | 926 | 728.0 | 1.20× | 1.17× | 28,672 |
| posts | telescope-all-open | 10,717.1 | 18,990 | 12,841.3 | 18.84× | 16.61× | 0 |

Cost is elapsed ns/op relative to the same round's off kernel, default Pulse dispatch or full-buffer default Telescope dispatch. P99 uses the same references. Here `full` means the one-slot queue is already full and `open` means it has room for every entry. No worker drains these queues. The synthetic events cover an anonymous GET, JSON POST and a GET with two query events. They omit actual SQL, serialization by the background writer and network I/O.

- **Pulse Health.** The cached kernel takes 118.8 ns off, 123.5 ns disabled, 179.8 ns with one empty `RequestHandled` listener and 213.6 ns with default recorders. The empty listener already incurs the full +120 B, before URL processing, SQL or ingest. Reusing an existing event isolates 56 B in dispatch, leaving 64 B for `RequestHandled`. [DispatchCoreAsync](../../../../src/LaraNet.Core/Events/EventDispatcher.cs) captures the event and dispatch arguments for its deferred callback. Moving the closure into a cold helper is a candidate for a controlled retest. The [kernel](../../../../src/LaraNet.Core/Http/HttpKernel.cs) also times every handled request with listeners. Lazy memory removes the heap read, leaving these fixed costs on the cheapest handler.
- **Pulse full sampling.** For a fast request plus two queries, lowering thresholds to zero moves the producer from 344 to 1,624 B/op, with 52.5× the paired time. Even with storage removed, scrubbing, key formatting and recording all three events are expensive. This isolates a cost shared by both backends. Background database writes and Redis serialization add to it in HTTP.
- **Telescope.** The default JSON POST costs 336 B on a full queue and 1,544 B with space. With two query events the cost rises from 728 B to 2,584 B, or 12,841 B with all watchers accepting framework events. The probe drops exactly three entries per Posts operation at default and seven with all watchers when full. This explains why high drop counts and deceptively low per-request allocation figures can coexist. It also exposes a residual cost before enqueueing. These producer-only numbers cannot replace an invalid process-wide HTTP reading.

### First-window and GC check

[Three interleaved diagnostic rounds](diagnostics-raw.txt) added `listener-only` as a no-op handler control and ran `load --health-profile` with the original warmup, workers and duration. Each client repeated the Health warmup and timed window immediately on the same connection pool and server. These independent controls do not enter the seven-pair Pulse verdict.

| Window | Mode | req/s | vs off | P99 ms | vs off | B/req | Gen0 | GC pause ms |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| GET /health | off | 265,847 | 100.0% | 0.447 | 1.000× | 408.1 | 256 | 97.9 |
| GET /health | listener-only | 287,951 | 106.4% | 0.415 | 0.921× | 528.0 | 356 | 138.2 |
| GET /health | pulse-default-pg | 275,898 | 101.2% | 0.437 | 1.005× | 528.2 | 342 | 130.7 |
| GET /health repeat | off | 300,708 | 100.0% | 0.385 | 1.000× | 408.0 | 196 | 91.4 |
| GET /health repeat | listener-only | 299,611 | 99.9% | 0.386 | 1.003× | 528.0 | 218 | 124.0 |
| GET /health repeat | pulse-default-pg | 282,992 | 93.8% | 0.402 | 1.044× | 528.2 | 207 | 110.1 |

The control reproduces the extra allocation and increases the median cumulative server GC pause from 97.9 to 138.2 ms in the first window. Default Pulse reaches 130.7 ms. However, the extra GC time alone does not predict P99. **This small diagnostic run did not reproduce the original tail miss.** Even off, first-window P99 ranged from 0.407 to 0.458 ms, then tightened to 0.375–0.389 ms on repeat. All three default runs also had lower absolute tails on repeat. The evidence isolates fixed listener costs and higher GC time alongside substantial first-window variation. It cannot attribute the exact HTTP gap to one instruction, storage or a stable regression from lazy memory. The two measured misses stand. Next, isolate the 56 B dispatch allocation and compare first and repeated windows again on both backends.
