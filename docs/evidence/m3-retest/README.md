# M3 retest evidence: helper publishing at 32 workers

[Protocol](PROTOCOL.md) · [decision](../../decisions/2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers)

Each medium has 12 logs, `publish-c32-runNN-rR[-rev].txt`, each with three hosts. Each log starts with the UTC start time, revision and load average, and ends with a `COMPARISON_JSON` line that includes the tail-correlation fields. The `summary.md` files are generated from the logs:

```bash
python3 benchmarks/summarize_m3_retest.py docs/evidence/m3-retest/btrfs "btrfs (laranet-pg)"
python3 benchmarks/summarize_m3_retest.py docs/evidence/m3-retest/tmpfs "tmpfs (laranet-pg-ram)"
```

| Set | Database | Runs (UTC) | Summary |
|---|---|---|---|
| **btrfs (laranet-pg)** | Existing `laranet-pg` container, btrfs volume, port 5432 | 2026-12-14 22:21–23:19 | [btrfs/summary.md](btrfs/summary.md) |
| **tmpfs (laranet-pg-ram)** | Throwaway `laranet-pg-ram` container, data directory on tmpfs, port 5433 | 2026-12-14 23:22 – 2026-12-15 00:26 | [tmpfs/summary.md](tmpfs/summary.md) |

All 24 runs passed the host preflights. Every one had zero errors, zero timeouts and zero pool waits, exactly 5 commands per publish, and an event for every measured publish. No run was discarded. A smoke run (3 s + 5 s, on `laranet-pg`) checked the trace path before the sequence. It is not part of the results.

## Machine

Intel Core i9-14900HX (32 logical CPUs), NixOS, Linux 7.3.7-zen1, .NET 10 Release, Server GC. Both databases ran PostgreSQL 17.12 from the same `postgres:17` image (`sha256:97fb5337…`) with `fsync=on`, `synchronous_commit=on`, `wal_sync_method=fdatasync`, `shared_buffers=128MB` and `max_connections=300`. Only the storage medium differed. `max_connections=300` matches `laranet-pg`'s own command line. The 1-minute load average was 1.61–1.99 at the start of every run.

## tmpfs container

The owner approved the container below after the btrfs set met the disk-bound test. It was created just before the first tmpfs run (23:22Z) and removed with `docker rm -f laranet-pg-ram` at 2026-12-15T00:26Z. `laranet-pg` and its volume were not touched.

```bash
docker run -d --name laranet-pg-ram --tmpfs /var/lib/postgresql/data:rw,size=8g \
  -p 127.0.0.1:5433:5432 -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_USER=pedrocoutinho \
  -e POSTGRES_DB=laranet_test postgres:17 -c max_connections=300
M3_RETEST_MEDIUM=tmpfs LARANET_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=5433;Database=laranet_test" \
  scripts/run-m3-retest.sh
```

The runner creates a fresh schema per host, applies the migrations and seeds it, as on `laranet-pg`.

## Raw traces

Per-request timelines, per-command durations and commit-probe samples (1.6 GB) were written to `BenchmarkDotNet.Artifacts/m3-retest-traces/<medium>/<run>/` and are not committed. The tail-correlation numbers in each log are computed from them.
