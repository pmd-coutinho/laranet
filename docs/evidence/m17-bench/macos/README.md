# M17 benchmark evidence (macOS): guard cost per request and hashing against PHP

[Decision](../../../decisions/2026-12-15-m17-auth.md#2026-12-16--benchmarks-macos) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC with the harness and load runner of `47c12e9` (`main` after the M16 macOS run).

**These numbers come from an Apple M1 Pro** (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16,
Release; workstation GC for BenchmarkDotNet, Server GC for the hosts), with native Homebrew PostgreSQL 17.12 and
PHP 8.6.0 (Homebrew; argon2 from libargon2, provider "standard"). They are not comparable in absolute terms with the
Linux results for M9–M11; only the ratios measured here are. macOS cannot pin threads: everything ran unpinned, as the
only busy processes. `LC_ALL=en_US.UTF-8` for every run.

## 1. Hashing at Laravel's defaults, against PHP (same machine)

LaraNet: `benchmarks/LaraNet.Backlog.Benchmarks --filter '*HashingBenchmarks*'` (3 warmup, 10 iterations,
`[MemoryDiagnoser]`; [`bdn-hashing-console.txt`](bdn-hashing-console.txt), [`bdn/results-hashing/`](bdn/results-hashing/)).
PHP: [`scripts/bench/php-hash-bench.php`](../../../../scripts/bench/php-hash-bench.php) `20`: `password_hash` and
`password_verify`, 20 timed calls each after one warm-up, median ([`php-hash.txt`](php-hash.txt)).

| Work | LaraNet mean | PHP median | LaraNet / PHP | LaraNet allocated |
|---|---:|---:|---:|---:|
| bcrypt cost 12, make | 261.3 ms | 238.0 ms | 1.10× | 5.5 KB |
| bcrypt cost 12, check | 261.3 ms | 237.8 ms | 1.10× | 5.5 KB |
| argon2id 65536 KiB / 4 / 1, make | 257.0 ms | 158.7 ms | **1.62×** | 64 MB |
| argon2id 65536 KiB / 4 / 1, check | 257.2 ms | 156.2 ms | **1.65×** | 64 MB |

Both produce PHP's formats (`$2y$12$`, `$argon2id$v=19$m=65536,t=4,p=1`); the cross-verification is in the M17
conformance corpus, not here.

## 2. Guards on an API request, in process (BenchmarkDotNet)

`--filter '*GuardBenchmarks*'` ([`bdn-guard-console.txt`](bdn-guard-console.txt), [`bdn/results/`](bdn/results/)). One
request through the whole kernel (no socket); each route answers with the user's name. The hand-written bearer check
is the publishing app's `AuthorTokenAuthenticator` (an HMAC token) run as its middleware does. The token guard reads a
SHA-256-hashed `api_token` from an in-memory provider; Sanctum, a personal access token in the in-memory store.

The harness needed two fixes to run, both in `benchmarks/` (`AuthBenchmarks.cs`): it set no `APP_KEY`, which
`Application.Build` requires outside a local environment, and it left the default guard as `web` and Sanctum's
stateful guards as `["web"]` with no session guard registered ("guard [web] is not defined"). The default guard is
now `api` and `Sanctum.Guards` is empty, so Sanctum checks the bearer token only.

| Route | Mean | Allocated | vs hand-written |
|---|---:|---:|---:|
| No authentication | 106.2 ns | 480 B | |
| Hand-written bearer check | 652.2 ns | 480 B | 1.00× |
| Token guard (`Requires.Auth("api")`) | 875.8 ns | 2,456 B | 1.34×, +1,976 B |
| Sanctum guard (`Requires.Auth("sanctum")`) | 1,172.3 ns | 2,688 B | 1.80×, +2,208 B |

The token guard adds 0.22 µs per request over the hand-written check, and Sanctum 0.52 µs. Both are far below a
request's database time (0.5–2 ms in section 3).

## 3. The publishing app's pages before and after the session guard (HTTP)

- **Candidate:** `6babbfb`, the M17 phase 1 commit, where the publishing app's sign-in moved from M9's hand-written
  `ISessionUserProvider` (`AddSessionUsers<SessionAuthors>`) to `AddAuth(...).SessionGuard("web")` with a bcrypt
  user provider. **Base:** `7dbf0c8`, the last revision before M12. Built in detached worktrees.
- [`scripts/bench/run-backlog-suite.sh`](../../../../scripts/bench/run-backlog-suite.sh) with `SUITE=pages LAST_RUN=3
  LARANET_BENCH_CACHE_STORE=null`: the M10 page workloads, 5 s warmup, 10 s of load, 3 interleaved runs (run 2
  reversed), load gate 4 (1-minute loads 2.65–3.70). Every response check passed and SQL per request was equal in
  every run.
- The range `7dbf0c8..6babbfb` also holds M12 (broadcasting and its two fixes). To attribute the allocations, one
  extra forward run compared `6babbfb` with its parent `2d22374` (M12 done, no M17):
  [`attribution/pages-run01.txt`](attribution/pages-run01.txt). It is one run, for attribution only.

Medians over 3 runs ([`summary.md`](summary.md)):

| Workload | Throughput | P99 ratio | B/request base → M17 | Attribution run vs `2d22374` |
|---|---:|---:|---:|---:|
| Post list, 10 posts | 99.0% | 1.018× | 64,613 → 68,569 (+3,944) | +4,072 |
| Post list, 100 posts | 97.5% | 1.006× | 72,626 → 76,595 (+3,864) | +4,009 |
| Encoding-heavy list, 100 posts | 98.3% | 0.957× | 98,352 → 102,359 (+3,944) | +4,026 |
| Edit form | 97.8% | 1.024× | 31,255 → 35,211 (+3,997) | +3,989 |
| Edit form, errors and old input | 97.6% | 1.043× | 35,288 → 38,795 (+3,545) | +3,543 |
| Home page (no SQL) | 95.8% | 1.075× | 15,776 → 19,768 (**+3,992**) | **+3,992** |
| 404 page, missing draft | 98.0% | 1.024× | 27,613 → 31,685 (+4,086) | +4,109 |
| Form cycle (GET + PUT + redirect GET) | 97.7% | 0.989× | 115,191 → 127,193 (+12,187) | +12,338 |

The base for the attribution run (`2d22374`) allocates the same as `7dbf0c8` on every page, within 140 B, so M12
adds nothing here and the extra bytes are M17's.

## Result and likely cause

- **Hashing:** bcrypt is within 10% of PHP. Argon2id takes 1.62× PHP's time and allocates its full 64 MiB block on
  every call. Likely causes: the port follows the reference `ref.c`, a scalar compression loop. libargon2's `opt`
  build uses SIMD on this CPU. The memory block is a new array per call, not a pooled one, so each hash is a 64 MB
  large-object allocation (500 gen2 collections per 1,000 calls in the run). Laravel's default driver is bcrypt, so
  the default path is not affected.
- **Guards:** the token and Sanctum guards cost 1.34× and 1.80× the hand-written check's time, and allocate about 2 KB
  more. In absolute terms that is under 0.6 µs per request.
- **Pages:** throughput stays at 95.8–99.0% and P99 at 0.96–1.08×, within the thresholds. Every request now
  allocates a flat ~4 KB more (+12 KB on the three-request form cycle), well over the 512 B line. It is the same on
  the home page, which runs no SQL, so the cost is per request, not per query. Not profiled. Likely cause: for every request the web
  group now builds an `AuthManager` (`src/LaraNet.Core/Auth/AuthManager.cs`, with its guard and provider
  dictionaries), a `SessionGuard`, and a new `SessionAuthors` provider (the provider factory runs once per
  `AuthManager`, so once per request), then restores the user through `RetrieveByIdAsync`. M9's
  `ISessionUserProvider` was a singleton lookup. Sharing stateless providers across requests and creating the
  per-request state lazily would avoid most of it.

## Files

- `bdn-hashing-console.txt`, `bdn/results-hashing/`, `php-hash.txt`: hashing.
- `bdn-guard-console.txt`, `bdn/results/`, `bdn/*.md|csv`: the guard microbenchmark.
- `pages-run01.txt`, `pages-run02-rev.txt`, `pages-run03.txt`, `summary.md`, `suite.log`, `pre-run.txt`: the HTTP
  runs. `attribution/`: the single run against `2d22374`.
