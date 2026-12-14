# LaraNet handoff · M6.2 corrections and M7 pilot

**14 December 2026, 16:34 Lisbon time** · M6.2 corrections are complete. M7 remains open pending the adapter endurance test and final hosting decision.

> **Update, 17:45.** Superseded. The adapter and a raw control completed 30-minute endurance and restart runs on a Linux machine. See the [Linux evidence](evidence/m7/linux/). The [M7 record](decisions/2026-12-14-m7-pilot.md#decision) now holds the decision, a limited pilot on raw Kestrel with the adapter kept as an opt-in alternative. The roadmap and both READMEs are updated. The steps below are complete.

## Stopped run

The adapter run was stopped on request. The [partial evidence](evidence/m7/interrupted-adapter.jsonl) ends at 680 seconds of measured traffic. It has no final delivery verification or shutdown and restart result. The host, load runner and sleep inhibitor exited, and the temporary database schema was removed.

The commands below assume the `LaraNet.PoC` directory.

**Success requires a final `"phase":"pass"` with zero errors.** Check the preceding records for 1,800 measured seconds, a 200 response for the interrupted read, one outstanding delivery at shutdown, clean process exits, successful drain and matching effect counts. A missing final record means the run is incomplete, even if all 180 load samples exist.

```sh
python3 benchmarks/summarize_mixed.py docs/evidence/m7
python3 benchmarks/summarize_mixed.py docs/evidence/m7/retest
python3 benchmarks/summarize_pairs.py docs/evidence/m62-correction/*.txt
```

The summary excludes the interrupted run. A future adapter test needs a fresh 30-minute run. Use a separate output directory to preserve the earlier evidence.

```sh
dotnet build LaraNet.PoC.sln -c Release -m:1
export M7_OUTPUT="$PWD/artifacts/m7-adapter-$(date +%Y%m%d-%H%M%S)"
caffeinate -i /bin/bash scripts/run-m7.sh adapter
python3 benchmarks/summarize_mixed.py "$M7_OUTPUT"
```

## Verified work

| Area | Result |
|---|---|
| Release build and tests | Zero warnings. 280 passed, zero skipped. Both packaged issue-tracker contracts passed 68/68. The symlinked-template smoke test passed. |
| M6.2 corrections | Public query setters only, including hidden base members. Required queries checked after validation. Correct JSON override and hidden-field handling. Strict repeated, empty and NUL query cases. Portable packaging and shared Bash runner. |
| M6.2 performance | Six issue pairs and six policy pairs passed on median throughput and P99. The 401 P99 ratio moved from 1.105× over three pairs to 0.992× with balanced host order. The earlier 404 allocation spike did not recur. |
| Raw Kestrel endurance | 1,800.07 s, 1,248,420 completed HTTP requests, 180 additional intentional cancellations, zero unexpected errors. Five pooled connections throughout, zero waits, 4.080–4.162 MB live after full GC. |
| Raw recovery | 178,320 measured publications. With warmup and the restart probe, 179,056 publications matched one durable effect each. The interrupted delivery retried after 29.59 s. Both processes exited cleanly. |
| Three-host comparison | The original 30-second trials missed rejected-draft P99. All nine 90-second retest runs passed correctness. Highest median P99 ratios were 0.962× raw and 1.079× adapter against Minimal API. Throughput was near parity at the paced rate of about 694 requests/s. |
| Allocation investigation | The adapter used roughly 800 B/request more than raw even without SQL. Health was 144 B above Minimal API. See the [per-route probe](evidence/m7/allocation-probe.txt). |

## Decision still open

The [M7 record](decisions/2026-12-14-m7-pilot.md) contains the original results, retest, allocation investigation and ownership comparison. The adapter runs the same LaraNet kernel and controllers under ASP.NET Core. It simplifies server and worker lifecycle, with two DI containers and additional allocations. Raw Kestrel remains the default. The adapter is opt-in via `--aspnet-host`.

1. Add the adapter endurance and restart results to the M7 record. Compare live heap after full GC, connection trends, GC pauses, endpoint P99, backlog, delivery identity and shutdown behavior against [raw Kestrel](evidence/m7/soak-raw.jsonl).
2. Apply the [M7 pilot criteria](../ROADMAP.md#m7--decide-whether-to-pilot-the-runtime). If the adapter passes and the operational simplification warrants its measured cost, prefer it for a limited pilot. Document any failed gate and retain the working alternative. No deployment has been authorized or performed.
3. Update the [roadmap](../ROADMAP.md), [root README](../../README.md) and [PoC README](../README.md) with the actual decision. Link the [M6.2 correction record](decisions/2026-12-14-m62-correction.md). Keep strict query binding provisional pending a second compatible application. The publishing API intentionally keeps its lenient parsing.
4. Review the final diff and untracked evidence. Run `git diff --check` and the Release suite after any code changes. Keep the two sets of timing results separate.

## Workspace and limits

- Base revision `8b50a24` on `main`. This handoff accompanies the correction pass, M7 harness and benchmark evidence.
- The main entry points are [MixedRun.cs](../benchmarks/LaraNet.LoadRunner/MixedRun.cs), [AspNetHost.cs](../src/PoC.App/AspNetHost.cs), [MixedWorkloadReceiver.cs](../src/PoC.Data/MixedWorkloadReceiver.cs) and [run-m7.sh](../scripts/run-m7.sh).
- Apple M1 Pro, macOS 27.2.1, SDK 10.0.405, PostgreSQL 17.12 on local `laranet_test`. The receiver simulates 5 ms transit and persists effects in PostgreSQL. The endurance runs induce one full collection per minute. The experiment measures local stability at a fixed offered rate. Peak capacity, an external delivery provider and production readiness remain unverified.
