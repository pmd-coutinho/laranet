# M5 review retest

See the [backlog follow-up](../m5-backlog/summary.md) for the later query and batch-size changes.

The [original M5 runs](../../decisions/2026-12-14-m5-publish-notify.md) measured HTTP responses while most deliveries finished later. This retest separates the two. Both hosts now use the same transaction-safe snapshot, indexed lookup of pending work and batch acknowledgement. Each delivery still gets its own DI scope.

**Continue to M6.** All 1,161,863 measured publishes across both hosts drained with zero duplicate deliveries, HTTP errors or connection timeouts. The final check matched each notification to a published post and event. All 95 Release tests passed. The policy, notify, three-host comparison, validation and in-memory preflights passed with the database pool capped at one.

LaraNet’s median additional drain time fell from 28.408 to 2.926 seconds at 16 workers and from 36.074 to 9.012 seconds at 32 workers. The original timer started after HTTP diagnostics and latency sorting. The new timer includes those steps. At 32 workers, a median 37,339 events still awaited the receiver after just eight seconds of traffic. Check sustained delivery and backlog growth before the M7 pilot. The test receiver retains event IDs and payloads in process memory.

## Delivery

The receiver counts unique effects just after HTTP load stops. The backlog here counts commits whose effect has yet to reach the receiver. Database acknowledgements may still be in flight. Drain time runs from the last HTTP response until the runner verifies that every notification is delivered. It includes diagnostics and polling. The last column divides the publish count by the full elapsed time from HTTP load start through drain.

Medians appear first, with ranges in parentheses.

| Workers | Host | Effects at cutoff (%) | Remaining events | Drain (s) | Delivered/s including drain |
|---:|---|---:|---:|---:|---:|
| 16 | LaraNet | 76.54 (74.96 to 76.68) | 12,764 (12,513 to 13,683) | 2.926 (2.871 to 3.180) | 4,930 (4,887 to 5,030) |
| 16 | Minimal API | 72.98 (70.51 to 76.32) | 14,821 (12,727 to 16,226) | 3.069 (2.837 to 4.020) | 4,924 (4,532 to 5,076) |
| 32 | LaraNet | 38.24 (35.29 to 82.41) | 37,339 (10,542 to 39,199) | 9.012 (0.764 to 12.683) | 3,668 (2,928 to 6,835) |
| 32 | Minimal API | 35.41 (31.39 to 39.75) | 39,830 (36,064 to 42,940) | 13.303 (11.635 to 14.881) | 2,896 (2,735 to 3,048) |

## HTTP

Each ratio uses a matched pair, with Minimal API as the reference. Allocation deltas are LaraNet minus Minimal API. Allocation and SQL measurements cover the HTTP window and include concurrent worker activity. The inspect workload reads a separate seeded dataset.

| Workers | Endpoint | Throughput (%) | P99 ratio | Extra B/request | Median req/s, LaraNet / Minimal |
|---:|---|---:|---:|---:|---:|
| 16 | Inspect | 100.28 (99.68 to 101.06) | 1.000 (0.969 to 1.048) | 189.0 (-15.0 to 242.0) | 26,508.5 / 26,528.0 |
| 16 | Publish | 99.19 (98.44 to 100.60) | 1.047 (0.994 to 1.116) | 332.5 (-119.0 to 486.0) | 6,792.5 / 6,842.5 |
| 32 | Inspect | 102.02 (98.59 to 103.66) | 0.980 (0.916 to 1.008) | 236.0 (-27.0 to 505.0) | 28,434.5 / 27,792.0 |
| 32 | Publish | 98.88 (95.74 to 101.23) | 1.019 (0.754 to 1.223) | 276.5 (-61.0 to 866.0) | 7,553.0 / 7,640.5 |

### Interpreting the 32-worker results

Publish P99 reached a median 1.103× in the first four pairs, just over the 1.10× target. Three pairs exceeded it. Two additional pairs in opposite orders returned 0.937× and 0.818×. The combined median meets the target, but the result is sensitive to individual runs. The first four pairs had similar GC pauses and queue times on both hosts. There is no clear cause for the P99 spread in these data.

Individual publish allocation deltas reached +532 and +866 B/request in runs 4 and 6. In run 6 LaraNet’s receiver processed 82.41% of events within the HTTP window versus 31.39% for Minimal API, so the two allocation snapshots include substantially different amounts of background work. The median delta is below both allocation thresholds. Profile the worker separately from HTTP under sustained load before attributing the difference to the framework.

## Reproduction

2026-12-14, working tree based on `37bcf80`. Release build on Apple M1 Pro, .NET SDK 10.0.405, runtime 10.0.16 and PostgreSQL 17.12 on loopback. The [M5 commands](../../decisions/2026-12-14-m5-publish-notify.md#environment-commands-and-evidence) apply. Run the notify suite at 32 then 16 workers with a pool of 32, three seconds of warmup and eight seconds of load. Even-numbered runs reverse host order. All four pairs at 16 workers and six pairs at 32 workers are included. Runs 5 and 6 at 32 workers were added after reviewing the first four, using the same binaries. The retest used the direct EF path. The original in-memory and policy measurements remain separate.

- 16 workers · [Run 1](notify-c16-pool32-run1.txt) · [Run 2 reversed](notify-c16-pool32-run2-rev.txt) · [Run 3](notify-c16-pool32-run3.txt) · [Run 4 reversed](notify-c16-pool32-run4-rev.txt)
- 32 workers · [Run 1](notify-c32-pool32-run1.txt) · [Run 2 reversed](notify-c32-pool32-run2-rev.txt) · [Run 3](notify-c32-pool32-run3.txt) · [Run 4 reversed](notify-c32-pool32-run4-rev.txt) · [Run 5](notify-c32-pool32-run5.txt) · [Run 6 reversed](notify-c32-pool32-run6-rev.txt)

### Measured binary SHA-256

```text
22b72c9faa2ac0b8f83f17c423de7e021348185b42676cc767b1b7372ca8fc90  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll
166af74204871793438c9b8b3ddaedcdfcd44eafc5c4ed3c15fec9bbc2ef196e  benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll
1d106396d3c33b8bc5eebf59cd4f2d2fe669c40c9017e92b530b5f40c42732ab  src/PoC.App/bin/Release/net10.0/PoC.App.dll
4a54d9e1df9c2e679e653a1b010997909a8711f22a25b19f31fa52aa07eadca7  src/PoC.App/bin/Release/net10.0/PoC.Data.dll
5af16b0f5f5ff56ff6ea52715b9e46eb838afef8d040f4190749b4ee6315639a  src/PoC.App/bin/Release/net10.0/LaraNet.Core.dll
```
