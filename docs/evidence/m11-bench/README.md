# M11 benchmark evidence: the JSON API before and after Inertia

[Decision](../../decisions/2026-12-15-m11-inertia.md#2026-12-16--benchmarks) · [summary](summary.md) · [Inertia page costs](inertia-summary.md)

Run on 2026-12-16 UTC. The question comes from the [M11 keep rule](../../../ROADMAP.md#m11--full-inertia-v3-support): are the JSON API's benchmarks unchanged by M11? This run also measures what an Inertia page costs, as an extra.

## Revisions compared

- **Base:** `2de32b6`, the last revision on `main` before M11 (M14 localization).
- **Candidate:** `cdeac1f`, the M11 commit.

The run compares these two builds of `src/PoC.App` directly, not `main` against `2de32b6`. Later milestones change the same workloads:
- M16 queues the publish notification inside the transaction, so on `main` the publish issues 6 SQL commands instead of 5. The first attempt failed the exact SQL check for that reason: [`aborted/data-run01-main-publish-6-commands.txt`](aborted/data-run01-main-publish-6-commands.txt).
- `main`'s PoC.App also runs an in-process queue worker that polls the jobs table once a second: [`aborted/data-run01-exact-sql-check.txt`](aborted/data-run01-exact-sql-check.txt).

Comparing against `main` would measure M16 as well as M11. One early in-memory run against `main` is kept in [`aborted/`](aborted/inmemory-run01-main-vs-2de32b6.txt) for reference. It is not used.

Each revision was checked out with `git worktree add --detach` and built with `dotnet build -c Release`. The load runner is the one from this commit (`d91d5ed` plus the benchmark changes). It is the same for both builds.

On the API path, the code is identical between the two builds. From `git diff 2de32b6 cdeac1f -- src`:
- `RouteEndpoint` builds the same pipeline for non-web routes; only web routes get the `Precognition` check.
- The generator adds the precognition check only to web form dispatchers.
- The kernel's change is on the HTML 404 path for web GETs, which the API does not reach.

## Machine and protocol

- Intel Core i9-14900HX (32 logical CPUs), 31 GB, NixOS, Linux 7.3.7-zen1. .NET SDK 10.0.404, runtime 10.0.15, Release, Server GC.
- **Pinning:** the hosts run under `taskset -c 0-7,10-15` and the load runner under `taskset -c 16-31`. CPUs 8 and 9 (one failing core) are not used. The pinning was checked with `taskset -cp` on the running processes, and each log header records it.
- PostgreSQL 17.12 in the existing `laranet-pg` container, not modified. Each run creates a fresh schema per host, migrates it and seeds it, and reseeds before each scenario.
- [`scripts/run-backlog-ab.sh`](../../../scripts/bench/run-backlog-ab.sh) ran 12 interleaved runs per set. Odd runs start with the candidate; even runs (`-rev`) start with the base.
- Each scenario has a 5 s warmup and 10 s of load. Workers: 64 for `inmemory`; 32 with a pool of 32 for `data`; 16 with a pool of 32 for `policy`. These are the M9 and M10 settings.
- **Load gate:** the script waits until the 1-minute load average is at most 4 before every run. M9 and M10 used 2. This machine is also the owner's desktop: a browser, an IDE and an antivirus scan keep 2 to 3 cores busy, so a load of 2 was never reached. The starting loads were 3.34–4.00 (see the summary's run table).
- No builds, tests or other benchmarks ran during the runs. No `dotnet` test host was running, apart from the IDE's language server.
- SQL per request was checked as exact for every database scenario, and it matched in every run.

## Results

See [summary.md](summary.md) for every column. These are the medians of the 12 paired ratios (candidate/base):

| Workload | Throughput | P99 | B/request delta |
|---|---:|---:|---:|
| `GET /health` | 107.4% | 0.951× | +0 |
| `GET /api/v1/users/42` | 98.2% | 1.016× | +0 |
| `POST /api/v1/users` + 3 middleware | 100.3% | 0.988× | +0 |
| Published lookup, hit (200) | 98.0% | 1.036× | +2 |
| Published lookup, miss (404) | 91.9% | 1.177× | -2 |
| Posts page with author, 20 | 93.8% | 1.133× | -20 |
| Publish with event, in a transaction | 104.1% | 0.992× | +0 |
| Owner draft edit (200) | 101.0% | 1.016× | +6 |
| Other author denied (403) | 97.8% | 1.027× | +1 |
| Anonymous denied (401) | 97.8% | 0.962× | +0 |
| Missing post (404) | 94.3% | 1.056× | +0 |

**Order bias in the two P99 misses.** On this machine, the host that runs first in a run is faster, so forward and reverse runs disagree:

| Workload | Throughput, forward / reverse | P99, forward / reverse | Geometric mean of the two P99 medians |
|---|---:|---:|---:|
| Published lookup, miss | 129.4% / 83.0% | 0.762× / 1.243× | 0.973× |
| Posts page with author | 113.0% / 83.2% | 0.858× / 1.251× | 1.036× |

The bias is symmetric, and there is no code change on these paths. So the overall median shows how the ordering happened to balance, not a difference between the builds. Allocations per request are the same within noise.

## Inertia page responses

[`inertia-summary.md`](inertia-summary.md) comes from [`benchmarks/summarize_absolute.py`](../../../benchmarks/summarize_absolute.py). The `--suite inertia` workloads (in [`InertiaWorkloads.cs`](../../../benchmarks/LaraNet.LoadRunner/InertiaWorkloads.cs)) are:
- **First visit:** the HTML root view with the page object, `GET /inertia/posts`.
- **Inertia visit:** the same URL with `X-Inertia: true` and the current `X-Inertia-Version`.
- **Partial reload:** `X-Inertia-Partial-Component: Posts/Index` and `X-Inertia-Partial-Data: drafts`.
- **Blade list:** the M10 Blade post list of 10 posts, for reference.

Ada is signed in with the cookie session store, and 32 workers send the requests. Each response is checked for its status, its content, and its length within 16 bytes, because the page's stats prop carries a timestamp.

Both hosts run the same `cdeac1f` build (an A/A run). That shows the noise, and there is no ratio to report. Six runs were made, alternating which host starts. The Vite manifest that the root view reads came from `npm ci && npx vite build` in `src/PoC.App`, run in `nix shell nixpkgs#nodejs_22`. Its output is git-ignored.

These are the medians over 6 runs and both hosts:

| Workload | Req/s | P50 ms | P99 ms | B/request | SQL/request |
|---|---:|---:|---:|---:|---:|
| Inertia first visit (HTML) | 13,608 | 2.25 | 4.41 | 151,402 | 4 |
| Inertia visit (JSON) | 14,580 | 2.11 | 4.03 | 89,317 | 4 |
| Partial reload (`drafts` only) | 24,484 | 1.21 | 2.78 | 48,768 | 2 |
| Blade post list, 10 posts (reference) | 23,382 | 1.27 | 3.02 | 68,907 | 2 |

A full visit's 4 commands load the published page, the authors and the stats. The drafts are a deferred prop, so they come in a second request. The partial reload asks only for the drafts, and the filter is applied before any other prop runs its query, as the protocol requires. It costs about the same as the 10-post Blade list. The M11 keep rule sets no target for page responses, so these numbers are a baseline, not a verdict.

The A/A ratios for the two full visits range from 56% to 232%. In these runs the first host to run was faster, so a single run is not meaningful for these workloads. The medians are 103.6% and 106.5%.

## Files

- `inmemory-runNN*.txt`, `data-runNN*.txt`, `policy-runNN*.txt`: the A/B logs, with a header line giving the start time, the revisions, the load and the pinning.
- `inertia-runNN*.txt`: the Inertia A/A logs.
- `summary.md`: generated by `python3 benchmarks/summarize_backlog.py docs/evidence/m11-bench M11 inmemory,data,policy`.
- `inertia-summary.md`: generated by `python3 benchmarks/summarize_absolute.py docs/evidence/m11-bench inertia`.
- `aborted/`: the first attempts against `main`, described above.
