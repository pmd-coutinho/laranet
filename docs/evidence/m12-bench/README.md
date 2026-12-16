# M12 benchmark evidence (partial): the JSON API, and soak smoke tests

[Decision](../../decisions/2026-12-15-m12-broadcasting.md#2026-12-16--benchmarks-partial) · [summary](summary.md)

Run on 2026-12-16 UTC. **This run is partial.** The coordinator cut the benchmark backlog short so that implementation can resume. The rest is deferred to one batch before the M8 pilot.

What was not run:
- the 30-minute soak;
- the Reverb comparison at soak length;
- runs 3 to 6 of the JSON API A/B.

The harness for all of them is committed and works.

## The JSON API, before and after M12

- **Base:** `7dbf0c8`, the last revision before M12. **Candidate:** `2d22374`, M12 with its send-queue fix.
- As for M11, the two builds are compared directly, not `main`, because later milestones (M16) change the same workloads. See the [M11 evidence](../m11-bench/README.md#revisions-compared).
- **Machine:** i9-14900HX, NixOS, Linux 7.3.7-zen1, .NET SDK 10.0.404 (runtime 10.0.15), Release, Server GC, PostgreSQL 17.12 in `laranet-pg`.
- **Pinning:** hosts on CPUs 0-7,10-15 and the load runner on 16-31. CPUs 8 and 9 are not used.
- **Protocol:** [`scripts/run-backlog-ab.sh`](../../../scripts/bench/run-backlog-ab.sh), 5 s warmup and 10 s of load per scenario. Workers: 64 (`inmemory`), 32 with a pool of 32 (`data`), 16 with a pool of 32 (`policy`).
- **Load gate:** the 1-minute load average had to be at most 4 before each run, as for M11. Starting loads were 1.32–3.70.
- **Runs:** 2 paired runs per set, one forward and one reverse. This is below the comparison rules' minimum of three: the run was stopped when the backlog was cut. SQL per request was exact in every run.

Medians of the paired ratios (candidate/base). With two runs, the median is the mean of one forward and one reverse run.

| Workload | Throughput | P99 | B/request, base / candidate |
|---|---:|---:|---:|
| `GET /health` | 96.5% | 1.074× | 360 / 360 |
| `GET /api/v1/users/42` | 100.6% | 0.998× | 680 / 688 |
| `POST /api/v1/users` + 3 middleware | 98.6% | 1.007× | 1,098 / 1,096 |
| Published lookup, hit | 99.9% | 1.018× | 14,699 / 14,700 |
| Published lookup, miss (404) | 102.1% | 1.054× | 13,873 / 13,887 |
| Posts page with author, 20 | 124.2% | 0.623× | 37,796 / 37,801 |
| Publish with event | 100.2% | 0.888× | — (GC snapshot broken in a window with a Gen2 collection) |
| Owner draft edit | 102.4% | 0.950× | 30,062 / 30,184 |
| Other author denied (403) | 99.4% | 1.034× | 14,777 / 14,797 |
| Anonymous denied (401) | 94.0% | 1.058× | 0 / 0 |
| Missing post (404) | 112.8% | 0.900× | 14,172 / 14,190 |

Every median meets the throughput (≥90%) and P99 (≤1.10×) targets, and allocations differ by at most 122 B/request on database workloads (8 B on the user read). The spread between forward and reverse runs is large, as it was for M11. Two runs are consistent with an unchanged JSON API, but they are not enough to call it.

## Soak smoke tests (not the soak)

The soak harness is [`benchmarks/LaraNet.BroadcastSoak`](../../../benchmarks/LaraNet.BroadcastSoak/) with [`scripts/run-m12-soak.sh`](../../../scripts/bench/run-m12-soak.sh):
- **LaraNet:** the `host` mode runs LaraNet's standalone `BroadcastServerHost` with the differential's app 1001.
- **Reverb:** Laravel Reverb 1.15.0 from `conformance/laravel-reverb`, run with `php artisan reverb:start`. PHP 8.4.28 and Composer came from a temporary `nix shell`.
- **Client:** the `soak` mode is a scripted Pusher client that does the same thing against both servers:
  - it opens the sockets and subscribes them across 10 channels;
  - it triggers 10 events per second through the signed HTTP API;
  - it records the latency from trigger to each client, and the server's RSS from `/proc/<pid>/status`.
- **Pinning:** the server on CPUs 0-7,10-15 and the client on 16-31.

Before the full run, both servers were checked with 1-minute runs on `55875b5` (`main` plus the M11 benchmark commit). The files are in [`smoke-soak/`](smoke-soak/). The numbers are smoke checks only.

| Run | Sockets | GC | Idle RSS | RSS per connection, settled | RSS per connection after 1 min | P50 | P99 | Delivered |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| LaraNet (`m12-smoke2-laranet-wks`) | 900 | workstation | 43 MB | 45.4 KB | 68.1 KB | 1.09 ms | 1.72 ms | 54,090 / 54,090 |
| Reverb (`m12-smoke2-reverb`) | 900 | — | 65 MB | 21.9 KB | 22.4 KB | 1.96 ms | 6.54 ms | 54,090 / 54,090 |
| LaraNet (`m12-smoke-laranet`) | 100 | workstation | 48 MB | 175 KB | 312 KB | 0.79 ms | 1.27 ms | 6,010 / 6,010 |
| Reverb (`m12-smoke-reverb`) | 100 | — | 70 MB | 37.5 KB | 41.8 KB | 1.19 ms | 1.75 ms | 6,010 / 6,010 |

Notes:
- Reverb has no `ev` or `uv` extension in nixpkgs' PHP 8.4 build, so it uses ReactPHP's `stream_select` loop. That loop is limited to 1024 file descriptors, which is why the soak was planned at 900 sockets for both servers.
- In the first Reverb smoke run, Reverb's restart check failed on the skeleton's missing sqlite file (see `m12-smoke-reverb-server.log`). The script now starts Reverb with `CACHE_STORE=array`, `APP_ENV=production` and `APP_DEBUG=false`, and the 900-socket run logged no error.
- The first LaraNet run did not set the GC mode, so it ran with workstation GC, the console default. The script's `laranet` target now sets `DOTNET_gcServer=1`, and `laranet-wks` sets workstation GC. Neither has been run at length.

### Memory per connection: what is known so far

The keep rule asks for memory within 1.5× of Reverb and flat over the soak. After one minute at 900 sockets, LaraNet used about 2× Reverb's RSS per connection when settled (45.4 KB against 21.9 KB). LaraNet's RSS also grew during the minute of broadcasting (to 68 KB per connection), while Reverb's stayed flat. Investigation stopped there, at the coordinator's request:
- **Not a delivery backlog.** Every event reached every socket, and no socket closed.
- **Growth partly attributed.** The 900-socket runs had no GC counters. In the 100-socket LaraNet run, `dotnet-counters` recorded no collection of any generation over the minute, while RSS grew by 13 MB (`m12-smoke-laranet-counters.csv`). So at least part of the growth is Gen0 allocation not yet collected, not retained memory. A heap dump (`dotnet-gcdump`) at a fixed point, or a 30-minute run, would show how much is retained. Neither was taken.
- **Settled cost not yet attributed.** The settled cost per connection (before any broadcast) has not been split into Kestrel's per-connection pipes and buffers, the WebSocket state and the server's subscription objects.
- **Result.** The 1.5× target is likely missed on settled memory. Whether memory stays flat is unknown.

## Files

- `inmemory-run01.txt`, `inmemory-run02-rev.txt`, `data-…`, `policy-…`: the A/B logs. Each header line gives the start time, the revisions, the load and the pinning.
- `summary.md`: generated by `python3 benchmarks/summarize_backlog.py docs/evidence/m12-bench M12`.
- `smoke-soak/`: the four 1-minute soak smoke runs (the client's JSONL and text output, the server logs, and the `dotnet-counters` CSV of the first LaraNet run).

## To finish (deferred batch)

1. The JSON API A/B to at least 3 runs per set (12 as for M11 if it stays noisy): run `LAST_RUN=12 FIRST_RUN=3` with the same two builds.
2. The soak: `TARGETS="laranet reverb laranet-wks" SOCKETS=900 MINUTES=30 DOTNET_COUNTERS=<path> nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c scripts/run-m12-soak.sh`.
3. A heap dump of the LaraNet host at 900 settled sockets, to attribute the per-connection memory.
