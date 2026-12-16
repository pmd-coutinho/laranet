# M16 benchmark evidence (macOS): queue throughput, latency and dispatch cost against Hangfire

[Decision](../../../decisions/2026-12-15-m16-queues.md#2026-12-16--benchmarks-macos) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC on `2e422b3` (`main` after R1 and the M15 macOS run).

**These numbers come from an Apple M1 Pro** (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16,
Release, workstation GC), with native Homebrew PostgreSQL 17.12 and Redis 8.12.2 on loopback. They are not comparable
in absolute terms with the Linux results for M9–M11; only ratios measured here are. macOS cannot pin threads: the
harness ran unpinned, as the only busy process besides PostgreSQL and Redis. `LC_ALL=en_US.UTF-8`.

## Setup

- [`scripts/bench/run-m16-queue.sh`](../../../../scripts/bench/run-m16-queue.sh) runs the queue harness
  (`LaraNet.Backlog.Benchmarks queue ...`) 3 times per driver, rotating which driver goes first, with the load gate 4
  before each run. Dispatcher and workers are in one process, as the publishing app runs its worker.
  - **Throughput:** 5,000 jobs queued with no worker running, then 8 workers drain them.
  - **Latency:** 100 jobs per second for 20 s with 8 workers running; time from just before the dispatch to the
    start of the job's `Handle`.
- Drivers: LaraNet `database` (PostgreSQL, `FOR UPDATE SKIP LOCKED`), LaraNet `redis`, and Hangfire 1.8.17 with
  Hangfire.PostgreSql 1.20.12 on the same PostgreSQL. LaraNet workers poll every second (`Sleep = 1`, the publishing
  app's setting) and a dispatch in the same process wakes them at once. Hangfire polls every second
  (`QueuePollInterval = 1 s`; its default is 15 s). Hangfire has no Redis storage here.
- **Dispatch cost on the request path:** BenchmarkDotNet `--filter '*DispatchBenchmarks*'` (3 warmup, 10 iterations,
  `[MemoryDiagnoser]`): one `Bus.Dispatch(job)` per call on each connection, against `BackgroundJobClient.Enqueue`.

Raw output: [`queue-throughput.txt`](queue-throughput.txt), [`queue-latency.txt`](queue-latency.txt),
[`bdn-dispatch-console.txt`](bdn-dispatch-console.txt), [`bdn/results/`](bdn/results/).

## Results

Medians over 3 runs (range):

| Driver | Dispatched per s | Drained per s | Latency P50 | P90 | P99 | Max |
|---|---:|---:|---:|---:|---:|---:|
| LaraNet database | 4,744 (4,539–4,864) | 5,466 (4,112–6,087) | 4.35 ms | 8.34 ms | 12.52 ms | 65 ms |
| LaraNet redis | 8,713 (8,187–8,827) | 10,202 (10,061–10,438) | 2.23 ms | 5.21 ms | 9.45 ms | 49 ms |
| Hangfire (PostgreSQL) | 1,053 (1,006–1,054) | 1,236 (1,192–1,268) | 3.62 ms | 4.79 ms | 10.55 ms | 108 ms |

Every job dispatched in the latency runs started (2,000–2,001 per run, none lost).

Dispatch on the request path, one call:

| Dispatch | Mean | Allocated | vs Hangfire |
|---|---:|---:|---:|
| LaraNet database | 164.4 µs | 6.1 KB | 0.20× |
| LaraNet redis | 87.1 µs | 9.4 KB | 0.11× |
| LaraNet sync (runs the job inline) | 2.3 µs | 3.6 KB | 0.003× |
| Hangfire `Enqueue` (PostgreSQL) | 821.4 µs | 29.8 KB | 1.00× |

## Reading

- **Request-path cost (the keep criterion):** a database dispatch takes 0.20× Hangfire's time and allocates 0.20× as
  much, on the same PostgreSQL. It is one `INSERT ... RETURNING` round trip. The redis dispatch is cheaper still.
- **Jobs per second:** the database driver dispatches 4.5× and drains 4.4× as many jobs per second as Hangfire on the
  same database. Redis doubles that again.
- **Dispatch-to-start latency:** the database driver's P50 and P99 are 1.20× and 1.19× Hangfire's, and its P90 is
  1.74×. Its maximum is lower (65 against 108 ms). The cause was not profiled. Taking a job is one
  statement (`UPDATE ... WHERE id = (SELECT ... FOR UPDATE SKIP LOCKED) RETURNING`), so the likely difference is in
  how a woken worker gets to the database: the in-process signal wakes a worker, which then needs a pooled connection.
  No keep criterion sets a latency target, and the redis driver is faster than Hangfire at P50 and P99.
