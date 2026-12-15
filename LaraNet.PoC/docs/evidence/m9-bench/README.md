# M9 benchmark evidence

[Decision](../../decisions/2026-12-14-m9-browser-foundations.md#2026-12-15--benchmarks) · [summary](summary.md) · [pre-fix summary](pre-fix-cc13728/summary.md)

Run on 2026-12-15 UTC, with the rest of the machine idle and every other worker stopped. Two questions:

1. **Publishing API regression.** Is the JSON API unchanged within the [comparison rules](../../../ROADMAP.md#comparison-rules) now that M9 (and M10) are on main? The same PoC.App is compared as two builds: `5e348cb` (main before M9) and current main. Earlier results came from an M1 Pro, so both builds run here.
2. **A web page view on both session stores.** What does one browser form cycle through the M10 pages cost with the cookie store and with the PostgreSQL store?

## Machine and settings

- Intel Core i9-14900HX (32 logical CPUs), NixOS, Linux 7.3.7-zen1, .NET 10 Release, Server GC. Runner and hosts share the machine.
- PostgreSQL 17.12 in the existing `laranet-pg` container (btrfs volume, `fsync=on`, `synchronous_commit=on`), not modified. The runner creates a fresh schema per host and run, applies the migrations and seeds it, and reseeds before each measured scenario as in M3/M4.
- 5 s warmup and 10 s measurement per scenario and host. Workloads and worker counts from M3/M6:
  - `inmemory`: health, user read, user create with 3 middlewares; 64 workers, no database.
  - `data`: the M3 workloads (published lookup hit and miss, posts page, publish with event in a transaction) through the Data Package (`--data-mode helper`); 32 workers, pool 32.
  - `policy`: the M4 workloads (owner edit, other author 403, anonymous 401, missing post 404); 16 workers, pool 32.
  - `web`: the M9 page cycle below; 32 workers, pool 32.
- 12 runs per set, interleaved: run *n* of each set, then run *n*+1. Odd runs start with the current build (or the PostgreSQL store), even runs (`-rev`) start with the base build (or the cookie store). Each log starts with the UTC time, revisions and the 1/5/15-minute load average. The script waits until the 1-minute load is at most 2 before every run; the starts ranged 1.62–1.99.
- No builds or tests ran during a sequence. Every run is kept; none failed.

## Builds

- **Base:** `5e348cb`, built in Release in a detached worktree in the session scratchpad. That commit's files were not changed.
- **Current:** `7a510c8`, which is `cc13728` (main) plus one fix found by this benchmark (below). The runner is from the same tree and drives both builds.
- **Pre-fix:** `cc13728` itself, 6 `inmemory` runs in [`pre-fix-cc13728/`](pre-fix-cc13728/) that document the regression.

## The regression found and fixed

The smoke run, then the 6 pre-fix runs, showed every dynamically built API response 8 B larger than before M9 (user read 688 → 696 B/request, user create 1,112 → 1,120). M9 had added a `string[]? _cookies` field to `Response`. The M9 keep rule says the web pieces allocate nothing on API routes, so this was fixed in a separate commit: cookies now share the overflow header array under a marker key, and `Response` has exactly its pre-M9 fields. `Response_HasNoFieldBeyondItsPreM9Layout` fails without the fix, and `Cookies_ShareTheOverflowHeaders_WithoutClobberingOrBeingClobbered` covers the behavior. After the fix, the delta is +0 B on all three in-memory routes in all 12 runs.

## Kernel microbenchmarks

[`kernel-microbench/`](kernel-microbench/): the existing `HttpKernelBenchmarks` (unchanged between the commits), BenchmarkDotNet in-process, in the order base, current, current, base. Health 65.4/66.7 ns (base) against 67.3/68.4 ns (current); user read 150.4/152.9 against 152.2/154.0 ns. That is +1–3 ns per request. Allocations are equal, except +16 B in the POST benchmark, which allocates its `Request` with `Request.Create` inside the measured call. `Request` gained two fields; real requests are pooled, and the HTTP POST shows +0 B.

## The web page cycle

`--suite web` (`benchmarks/LaraNet.LoadRunner/WebBrowser.cs`). Each worker is one browser, signed in through `/login` before the warmup, with its own seeded draft and its own cookies. One cycle is the full round trip:

1. `GET /posts/{slug}/edit`: the M10 edit page. Read the session's `_token` and check that no flash is shown.
2. `POST /posts/{slug}` with `_method=PUT`, `_token`, title and body, and the cookies → 302 to the edit page.
3. Follow the redirect: the page must show `Draft saved.` and the new title.

Before any load, each host also checks: two full cycles with a database readback of the title, 419 without a token, 403 on another author's draft, and an anonymous redirect to `/login`. Throughput, P99, B and SQL in the table are per cycle (3 HTTP requests). The log's `web:` line gives the per-HTTP-request latency, and [summary.md](summary.md) gives the per-request figures.

## Reproduce

```bash
git worktree add --detach /path/to/scratch/base-5e348cb 5e348cb
(cd /path/to/scratch/base-5e348cb/LaraNet.PoC && dotnet build src/PoC.App/PoC.App.csproj -c Release)
dotnet build LaraNet.PoC.sln -c Release
BASE_DLL=/path/to/scratch/base-5e348cb/LaraNet.PoC/src/PoC.App/bin/Release/net10.0/PoC.App.dll scripts/run-m9-bench.sh
python3 benchmarks/summarize_m9_bench.py docs/evidence/m9-bench > docs/evidence/m9-bench/summary.md
```

## Measurement artifact

In 3 `data` runs (01, 07, 08-rev), the base build's publish scenario reported 0 B/request, each time in a window with a Gen2 collection: the GC snapshot went backwards and the runner clamps it to 0. Both builds use the same snapshot code. The summary leaves those pairs out of the B/request columns only.
