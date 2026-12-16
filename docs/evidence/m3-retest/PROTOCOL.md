# M3 retest protocol: helper publishing at 32 workers

Written 2026-12-14, before any measurement. A pause on 2026-12-14 stopped work before any run. The measurements ran on 2026-12-14 and 2026-12-15 at `da5d68a` plus these harness changes, with the rest of the machine idle. Results: [README](README.md).

Changes made at run time: the script waits until the 1-minute load average is at most 2 before each run, and it labels output by storage medium (`M3_RETEST_MEDIUM`). The disk-bound test triggered, so the full sequence was repeated on the separate tmpfs instance the owner approved. See the [README](README.md).

## Question

The [M3 comparison](../../decisions/2026-12-13-m3-data-access.md#comparison-with-minimal-api) found helper publish P99 at 1.143× Minimal API at 32 workers. Forward runs scored 1.29–1.39× and reversed runs 0.85–1.00×, so host order dominated. Does the transaction helper meet median paired P99 ≤1.10× Minimal API with throughput ≥90%, zero errors and matching events? Does publish P99 on this machine measure the host or the disk?

## Machine and fixed settings

- Intel i9-14900HX (32 logical CPUs), NixOS, Linux 7.3.7-zen1, .NET 10 Release, Server GC.
- PostgreSQL 17.12 in Docker (`laranet-pg`), btrfs volume, `fsync=on`, `synchronous_commit=on`, `wal_sync_method=fdatasync`, `shared_buffers=128MB`. Do not change it.
- Compare only runs from this protocol on this machine. Do not compare with the M1 Pro numbers.
- Same workload, SQL, routes and response shape as M3: `M3 3 (publish + event tx 200)`, one fresh seeded draft per request, 5 measured commands per request, events verified after each window.
- 32 workers, pool limit 32.

## Protocol

- **Window.** 10 s warmup and 30 s measurement per host, compared with 3 s and 8 s in M3. The runner reseeds drafts after warmup, as before. 30 s needs about 750,000 seeded drafts per host, which the runner sizes automatically.
- **Publish only.** `--only-publish` drops the three read scenarios. Each host process now reaches publishing after 10 s of publish warmup instead of after the read scenarios. This applies equally to all three hosts.
- **Runs.** 12 runs of all three hosts, run by [`scripts/run-m3-retest.sh`](../../../scripts/bench/run-m3-retest.sh). Order: r0, r0-rev, r1, r1-rev, r2, r2-rev, repeated once. Forward and reversed runs alternate, so time and order are no longer confounded. Each host takes each position four times. Each pair of hosts runs in each relative order six times.
- **Keep every run.** A run that fails validation is kept and reported, then repeated at the end of the sequence under the next free number. No favorable selection.
- **Quiet machine.** Nothing else CPU- or disk-heavy runs. Each log records the 1/5/15-minute load average at start and UTC start and end times.

## Correlating slow requests with database timings

Npgsql's `db.client.operation.duration` metric reports each command but not `COMMIT` sent through `DbTransaction` (checked with a probe on 2026-12-14). Commit latency, which includes the WAL flush to disk, needs separate capture. With `--trace-dir`, each host run records:

1. **Request timeline (runner).** Start timestamp and latency of every measured request.
2. **Command trace (host).** Completion timestamp and duration of every Npgsql command, written into arrays preallocated at startup (`LARANET_DB_COMMAND_TRACE`). Recording does not allocate. The runner discards warmup commands and fetches the trace after the GC and DB snapshots, outside the measured window. All three hosts carry the same instrumentation.
3. **Commit probe (runner).** One autocommit `INSERT` into a logged table every 20 ms on a separate unpooled connection. Each sample includes the WAL flush. The 50 commits/s are the same for all hosts.

Timestamps use `Stopwatch` (CLOCK_MONOTONIC), comparable between processes. For each host run the runner reports:

- Command P50/P99/P99.9/max and commit-probe P50/P99/max.
- For slow requests (≥ the run's P99) against a sample of all requests: the share in which one command contained in the request's interval took at least half its latency, the median longest contained command and the median longest overlapping commit probe.
- Spearman correlation across 250 ms bins between request P99 and command P99, and between request P99 and the slowest commit probe.

Raw traces go to `BenchmarkDotNet.Artifacts/m3-retest-traces/` (ignored, about 20 MB per host run). The logs keep the summaries.

## Interpretation

- **Verdict.** For each run compute helper/Minimal and direct/Minimal ratios of throughput, P99 and B/request. Report the median and range over 12 runs, and separately over forward and reversed runs. Recommend the helper only if the median helper/Minimal P99 ≤1.10×, throughput ≥90%, errors are zero and every publish has its event.
- **Disk-bound test.** Publish is disk-bound here if slow requests overlap slow commits or commands much more often than typical requests do, and if request P99 follows command or probe latency across bins (ρ ≳ 0.5). If so, the P99 ratio measures disk variance more than host cost. Then call the result inconclusive and propose a setup instead of forcing a verdict. Options: a tmpfs or non-btrfs data volume for a throwaway cluster, `synchronous_commit=off` on a separate instance, or the M1 Pro. Each needs the owner's approval because the instructions forbid changing this database.
- **Order effect.** If forward and reversed medians still diverge by more than the target margin, report that too.

## Harness changes (uncommitted)

- `src/PoC.Data/DbDiagnosticsTracker.cs`: optional command-duration trace and `FlushCommandTrace()`, off unless `LARANET_DB_COMMAND_TRACE` is set.
- `src/PoC.App/Routes/ApiRoutes.cs` and `benchmarks/MinimalApi.Baseline/Program.cs`: `GET /_diagnostics/db/trace` on both hosts. It returns `disabled` when the trace is off.
- `benchmarks/LaraNet.LoadRunner/Program.cs`: `--only-publish`, `--trace-dir`, request timeline capture, an optional `Tail` field in each result and two flags in `COMPARISON_JSON`.
- `benchmarks/LaraNet.LoadRunner/TailCorrelation.cs`: analysis and commit probe.
- `scripts/run-m3-retest.sh`: the 12-run sequence.

- `benchmarks/summarize_m3_retest.py`: per-run ratios, medians and ranges, order effect and database timing summary.
