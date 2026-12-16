# M5 notification backlog follow-up

**2026-12-14 · The sample worker kept up at 32 HTTP workers.** With a batch ceiling of 128, LaraNet had a median 14 outstanding notifications at cutoff across three eight-second runs. The 30-second check ended with 35 outstanding after 211,492 publishes. All 737,482 measured publishes in the four final pairs drained with zero duplicate deliveries, HTTP errors or connection timeouts. All 97 Release tests passed, including stale success and failure after lease replacement. Both hosts passed the one-connection preflight.

| Run | LaraNet publishes | LaraNet remaining | LaraNet drain | Minimal API remaining | Minimal API drain |
|---|---:|---:|---:|---:|---:|
| [8 s, run 1](notify-c32-8s-run1.txt) | 54,641 | 2 | 70 ms | 3 | 66 ms |
| [8 s, run 2 reversed](notify-c32-8s-run2-rev.txt) | 55,631 | 32 | 66 ms | 44 | 75 ms |
| [8 s, run 3](notify-c32-8s-run3.txt) | 52,921 | 14 | 73 ms | 109 | 68 ms |
| [30 s, reversed](notify-c32-30s-run4-rev.txt) | 211,492 | 35 | 98 ms | 115 | 127 ms |

LaraNet sustained 7,049 publishes/s in the longer run, with P99 of 17.53 ms against 17.12 ms on Minimal API. This single longer run checks accumulation. It does not establish a performance lead or replace the M7 mixed workload. The receiver is local and retains effects in memory. An external receiver may require a smaller batch or a longer lease.

## Diagnosis

The [previous retest](../m5-review/summary.md) showed a median 37,339 outstanding receiver effects after eight seconds of 32-worker traffic. All of them eventually arrived. To separate the SQL cost from HTTP and connection contention, a temporary probe inserted 150 pending notifications every 20 ms into an isolated PostgreSQL schema. It used the real hosted worker and sample receiver. At 7,500 inserts/s the backlog grew from zero at second three to 6,708 by second eight in one run and 4,140 in another.

In the [original query plans](before-plan.txt), a claim for 32 items scanned 55,384 index entries, filtered to 4,126 visible candidates and sorted those candidates before taking the first 32. The acknowledgement plan scanned 54,728 entries for the processing status. These counts include obsolete index entries from recent status changes. Increasing the batch ceiling alone allowed the probe to keep up briefly but left the expensive scans in place.

## Changes

- The [worker](../../../samples/Publishing/Publishing.Data/PublicationNotificationWorker.cs) uses a PostgreSQL batch with `SET LOCAL enable_bitmapscan = off` for the claim. This lets the existing ordered index supply due rows up to the batch limit. The setting ends with the batch transaction. HTTP queries and database configuration are unchanged.
- Completion matches the batch deadline as well as status, row ID and attempt. The existing status/deadline index can select that lease directly. A stale completion cannot overwrite a replacement lease with the same attempt number.
- With those changes and the original ceiling of 32, the isolated worker finished a 20-second run with no backlog. Under HTTP contention [4,989 events remained](ordered-claim-32.txt), down from [21,351](before.txt). Both diagnostic logs stop at the failed check. Raising the ceiling lets one worker amortize the claim and completion round trips under load. It never waits for a batch to fill.

## Reproduction

Run from `LaraNet.PoC` on a test database. The test uses Release, .NET SDK 10.0.405, PostgreSQL 17.12 on loopback and an Apple M1 Pro. The pool and HTTP concurrency both stay at 32. The original review used three seconds of warmup. These focused comparisons use one second on both sides of the change.

```bash
dotnet build LaraNet.PoC.sln -c Release -m:1
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  32 1 8 --suite notify --db-max-pool-size 32 --max-notify-backlog 1024 \
  --connection-string "${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
```

The optional limit is a regression check for this machine and in-memory test receiver. It counts HTTP publishes minus new unique effects at the first receiver snapshot after load. The runner still waits for database acknowledgement and checks every post and event before evaluating the limit. Reverse the second pair with `--reverse-order`. For the longer run use `32 1 30` and reverse order.
