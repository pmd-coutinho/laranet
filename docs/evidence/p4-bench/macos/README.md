# P4 · Benchmark round for M12, M13, M15 and M17 (macOS)

**Date:** 2026-12-17
**Candidate:** `1966a80` (`main` with every P4 commit: `6354c76` M13, `c586f83` M15, `1ada31d` M17, `90cf730`, `1e5d4e1` M12, `1966a80` CI only)
**Base (paired HTTP runs):** `87d4303` (immediately before P4); `6babbfb` (the last revision before M15) for one context run

These results are **not comparable in absolute terms** with the Linux results or with earlier rounds. Only the
paired ratios compare: candidate against base in the same interleaved run, and LaraNet against a reference (Reverb,
`HybridCache`, FluentValidation, the hand-written checks, PHP) measured on this machine today.

## Machine and setup

- **Machine:** Apple M1 Pro, 10 cores (8 performance, 2 efficiency), 16 GB RAM, macOS 27.2.1 (Build `26B131`),
  `arm64`. On AC power, kept awake with `caffeinate -dimsu` for the whole round.
- **Toolchain:** the official .NET SDK 10.0.405 in `~/.dotnet`, **runtime 10.0.16**, Release builds. The bases were
  built in detached worktrees. The AOT host was published with Native AOT (`osx-arm64`) from
  `tests/aot/LaraNet.Broadcasting.AotProof`, using the same SDK.
- **GC mode:** concurrent Workstation GC for BenchmarkDotNet. Server GC for the `Publishing.App` hosts (`pages` and
  `policy`). For the M12 soak, each target's mode is given in its row.
- **Services (Homebrew):** PostgreSQL 17.12 (temporary `laranet_test` and `laranet_bench_backlog`), Redis 8.12.2
  (database 11), PHP 8.6.0 with `ev`, Laravel Reverb 1.15.0 (`composer.lock` of `conformance/laravel-reverb`).
  `LC_ALL=en_US.UTF-8`.
- **No core pinning** (macOS cannot pin). One workload ran at a time. Each started at a 1-minute load average of 4
  or less. The load average and the top processes before each workload are in [`pre-soak-load.txt`](pre-soak-load.txt),
  [`pre-m13-load.txt`](pre-m13-load.txt), [`pre-m15-load.txt`](pre-m15-load.txt) and
  [`pre-m17-load.txt`](pre-m17-load.txt). Spotlight indexing held the load near 10 before the soak, so the soak
  waited for it to finish.
- **Harnesses:** unchanged. No change under `src/`, `benchmarks/` or `scripts/bench/`.

## 1. M12 broadcasting: 10-minute soak against Reverb

[`scripts/bench/run-m12-soak.sh`](../../../../scripts/bench/run-m12-soak.sh) with
`TARGETS="reverb laranet-wks laranet-aot laranet" SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10 MAX_LOAD=4`, one target
after another, starting loads 3.94, 1.21, 1.23 and 1.58 ([`m12-soak/`](m12-soak/)). `laranet-aot` is the P4
recommended configuration: Native AOT with Workstation GC (`AOT_HOST`, the AOT proof's `serve` mode, app 1001).

| Server | Idle RSS | Settled RSS / conn | Broadcast RSS / conn (min 1 → 10) | Delivered | P50 | P90 | P99 | P99.9 | Server CPU |
|---|---:|---:|---|---:|---:|---:|---:|---:|---:|
| Reverb 1.15.0 (`ExtEvLoop`) | 53.8 MB | 22.3 KB | 22.8 → 22.8 KB, flat | 540,720 / 540,720 | 9.70 ms | 12.04 ms | 21.37 ms | 31.42 ms | 48.2 s |
| **LaraNet, Native AOT, Workstation GC** | 13.6 MB | 20.6 KB | 26.2 → 31.4 KB; 30.8 → 31.4 from min 2 (flat) | 540,540 / 540,540 | 4.73 ms | 6.70 ms | 14.61 ms | 21.37 ms | 35.5 s |
| LaraNet, JIT, Workstation GC | 58.8 MB | 29.7 KB | 40.1 → 46.9 KB, slowly rising (42.8 → 44.4 over min 2–9, then 46.9) | 540,720 / 540,720 | 4.72 ms | 6.33 ms | 13.05 ms | 21.60 ms | 41.6 s |
| LaraNet, JIT, Server GC | 60.4 MB | 28.4 KB | 41.4 → 83.5 KB, rising about 4.7 KB a minute | 540,630 / 540,630 | 4.56 ms | 6.31 ms | 12.80 ms | 22.52 ms | 42.0 s |

KB = 1,024 B. RSS per connection is (RSS − idle RSS) / 900. No socket closed, and no trigger failed.

Ratios against Reverb:

| Server | Settled | Broadcast, min 1 | Broadcast, min 10 | P50 | P90 | P99 | P99.9 | CPU |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **Native AOT, Workstation GC** | **0.93×** | 1.15× | **1.38×** | **0.49×** | 0.56× | **0.68×** | 0.68× | 0.74× |
| JIT, Workstation GC | 1.33× | 1.76× | **2.06×** | 0.49× | 0.53× | 0.61× | 0.69× | 0.86× |
| JIT, Server GC | 1.27× | 1.82× | **3.67×** | 0.47× | 0.52× | 0.60× | 0.72× | 0.87× |

- **Recommended configuration (Native AOT, Workstation GC): passes.** Memory per connection under broadcast is 1.38×
  Reverb's, within 1.5×. It is flat after the first-broadcast jump: 26.2 KB at minute 1, 30.8 at minute 2, then
  30.8–31.4 KB through minute 10, a 2% drift. Settled, it is 0.93× Reverb. Latency is 0.49× Reverb at P50 and 0.68×
  at P99, and it uses 0.74× Reverb's CPU.
- **JIT with Workstation GC: fails.** It holds 2.06× Reverb under broadcast (down from P1's 2.18×). It is not quite
  flat either: 40.1 → 46.9 KB.
- **JIT with Server GC: fails.** It reaches 3.67× and is still rising at minute 10 (P1: 4.76×). This is the gen0
  budget effect that the P4 record describes.
- Latency is better than Reverb's in all three LaraNet configurations.

## 2. M13 cache: `get`, `put`, `remember` against `HybridCache`, and the stampede

`benchmarks/LaraNet.Backlog.Benchmarks --filter '*Cache*Benchmarks*'` (3 warmup, 10 iterations, 1 launch,
`[MemoryDiagnoser]`; [`m13/bdn/results/`](m13/bdn/results/), [`m13/bdn-cache-console.txt`](m13/bdn-cache-console.txt)).
"Hybrid L2" is `HybridCache` with `DisableLocalCache`, the like-for-like reference on a shared store.

| Store | Operation | LaraNet | Hybrid L2 | LaraNet / Hybrid L2 (time) | Last round (M13 macOS) |
|---|---|---:|---:|---:|---:|
| array | get (hit) | 337 ns, 304 B | 788 ns, 896 B | 0.43× | 0.42× |
| | put | 260 ns, 152 B | 256 ns, 720 B | 1.02× | 0.80× |
| | remember, miss | 684 ns, 544 B | 864 ns, 1,040 B | 0.79× | 0.67× |
| redis | get (hit) | 69.1 µs, 1,152 B | 71.9 µs, 2,264 B | 0.96× | 0.96× |
| | put | 69.1 µs, 776 B | 73.1 µs, 2,424 B | 0.94× | 0.95× |
| | remember, hit | 69.4 µs, 1,240 B | — | — | — |
| | **remember, miss** | **186.8 µs, 3,073 B** | 151.7 µs, 4,418 B | **1.23×** | 1.66× |
| database (PostgreSQL) | get (hit) | 81.8 µs, 3,768 B | 182.9 µs, 7,978 B | 0.45× | 0.46× |
| | put | 158.2 µs, 3,947 B | 171.0 µs, 7,353 B | 0.93× | 0.91× |
| | remember, hit | 83.9 µs, 3,856 B | — | — | — |
| | **remember, miss** | **390.9 µs, 10,830 B** | 318.0 µs, 13,962 B | **1.23×** | 1.43× |

`IDistributedCache` doing the same three steps (remove, get, set) takes 192.4 µs on Redis (LaraNet: 0.97× of it)
and 496.4 µs on PostgreSQL (0.79×). LaraNet allocates less than Hybrid L2 on every row.

**Stampede** (`stampede 20 64`, [`m13/stampede.txt`](m13/stampede.txt)): the factory ran **once per node in every
trial** (array 1, file 2, database 2, redis 2; 0 trials over). Time to all values, LaraNet / HybridCache: array 53.0 /
53.5 ms, database 66.0 / 59.8 ms (was 86.7 / 57.2), redis 59.6 / 57.7 ms.

- **Result:** the miss went from 1.66× to **1.23×** on Redis, and from 1.43× to **1.23×** on PostgreSQL. The
  decision record forecast 1.2–1.25×. It is still over the 1.10× time rule. Allocations are within budget: below
  Hybrid L2's on every row.
- The gap left is the store write that LaraNet awaits before returning, as Laravel does. `HybridCache` writes L2 in
  the background. That makes three round trips (forget, get, write) against two (remove, get). Hits and puts stay
  within the rule: 0.43–1.02×.

## 3. M15 validation

### BenchmarkDotNet (`ValidationBenchmarks`, `CreateIssueRequest`)

[`m15/bdn/results/`](m15/bdn/results/), [`m15/bdn-validation-console.txt`](m15/bdn-validation-console.txt).

| Input | Hand-written | LaraNet rules | FluentValidation | DataAnnotations | LaraNet / Fluent | LaraNet / DataAnnotations |
|---|---:|---:|---:|---:|---:|---:|
| Passing | 2.2 ns, 0 B | **325 ns, 304 B** | 133 ns, 600 B | 773 ns, 1,840 B | 2.43× time, 0.51× alloc | 0.42× time, 0.17× alloc |
| Failing | 40 ns, 280 B | **605 ns, 1,752 B** | 574 ns, 2,384 B | 877 ns, 2,544 B | 1.05× time, 0.73× alloc | 0.69× time, 0.69× alloc |

After P1 (macOS), these were 561 ns / 1,720 B passing and 7,117 ns / 12,296 B failing.

### LoadRunner `policy`, `87d4303` → `1966a80` (the P4 delta)

[`scripts/bench/run-backlog-ab.sh`](../../../../scripts/bench/run-backlog-ab.sh) with `SETS=policy LAST_RUN=3 MAX_LOAD=4`
(16 workers, pool 32, 5 s warmup, 10 s load, run 2 reversed; starting loads 1.77–3.68). Summary:
[`m15/policy/summary.md`](m15/policy/summary.md).

| Scenario | Throughput | P99 ratio | B/req `87d4303` → `1966a80` | P4 delta | SQL/req |
|---|---:|---:|---:|---:|---:|
| M4 1 (owner draft edit 200) | 100.0% (99.7–103.3%) | 0.960× (0.957–1.066×) | 33,713 → 30,656 | **−3,057 B** | 2.00 / 2.00 |
| M4 2 (other author denied 403) | 100.8% (100.2–101.8%) | 1.050× (0.939–1.056×) | 18,243 → 15,305 | **−2,938 B** | 1.00 / 1.00 |
| M4 3 (anonymous denied 401) | 99.7% (99.4–100.3%) | 1.040× (0.971–1.061×) | 515 → 515 | 0 B | 0 / 0 |
| M4 4 (missing post 404) | 101.3% (101.3–104.5%) | 0.971× (0.864–0.971×) | 17,635 → 14,699 | **−2,941 B** | 1.00 / 1.00 |

**Gap left over hand-written validation**, chained the way the P1 round did it. M15's own delta against the
hand-written `Validate()` (`6babbfb` → `bd4aee7`) was +6,283 / +6,251 / +6,251 B. P1 cut 3,074 / 3,029 / 3,021 B,
which left the "~+3.2 KB":

| Scenario | M15 delta | − P1 cut | = after P1 | − P4 cut | = **left now** |
|---|---:|---:|---:|---:|---:|
| Owner edit 200 | +6,283 | −3,074 | +3,209 | −3,057 | **+152 B** |
| Other author 403 | +6,251 | −3,029 | +3,222 | −2,938 | **+284 B** |
| Missing post 404 | +6,251 | −3,021 | +3,230 | −2,941 | **+289 B** |

That is within 512 B on every validated route, in line with the Linux harness's +320 B. The chain assumes that P2
and P3 (between `c1ccb00` and `87d4303`) did not change validation's bytes. They touched resources and hosting, not
validation. Throughput (99.7–101.3%) and P99 (0.960–1.050×) are within the rules against `87d4303`.

### Context: `6babbfb` (before M15) → `1966a80`

See [`m15/policy-vs-6babbfb/`](m15/policy-vs-6babbfb/). Summary: [`m15/policy-vs-6babbfb/summary.md`](m15/policy-vs-6babbfb/summary.md). This is
the same protocol, 3 pairs, starting loads 3.37–3.42. `main` has many changes since `6babbfb` that are not
validation, so this comparison is for context only.

| Scenario | Throughput | P99 ratio (fwd / rev median) | B/req `6babbfb` → `1966a80` | SQL/req |
|---|---:|---:|---:|---:|
| M4 1 (owner draft edit 200) | 97.9% (96.6–98.6%) | 1.062× (1.080× / 1.008×) | 30,213 → 30,777 (+569) | 2.00 / 2.00 |
| M4 2 (other author denied 403) | 97.9% (97.7–99.0%) | 1.124× (1.126× / 0.973×) | 14,821 → 15,313 (+492) | 1.00 / 1.00 |
| M4 3 (anonymous denied 401, no validation) | 98.6% (97.8–99.4%) | 1.066× (1.092× / 0.968×) | 539 → 515 (−24) | 0 / 0 |
| M4 4 (missing post 404) | 98.8% (98.1–99.0%) | 1.017× (1.039× / 1.009×) | 14,213 → 14,705 (+492) | 1.00 / 1.00 |

- **Bytes.** The direct gap (+492 to +569 B) is larger than the chained one (+152 to +289 B). The difference matches
  the non-validation drift between the rounds. P1's `c1ccb00` allocated 33,379 / 18,069 / 17,467 B on these routes.
  Today's `87d4303` allocates 33,713 / 18,243 / 17,635 B: +334, +174 and +168 B from P2 and P3 (`JsonResource` and
  hosting) before any P4 change.
- **P99.** The 403's P99 of 1.124× comes from the forward runs. The reversed run gives 0.973×. The 401, which runs no
  validation, moved as well (98.6%, 1.066×). So the order and the unrelated changes dominate these P99s.
- **Verdict basis.** This run is not used for the verdict. It is the only direct HTTP comparison with the pre-M15
  hand-written `Validate()`, so it is recorded here in full.

## 4. M17 auth

### Guards (`GuardBenchmarks`)

[`m17/bdn-guard/results/`](m17/bdn-guard/results/), [`m17/bdn-guard-console.txt`](m17/bdn-guard-console.txt).

| Route | Mean | Allocated | vs hand-written | After P1 (macOS) |
|---|---:|---:|---:|---:|
| No authentication | 106.3 ns | 520 B | | |
| Hand-written bearer check | 632.3 ns | 520 B | 1.00× | |
| Token guard | **575.3 ns** | 1,144 B | **0.91×, +624 B** | 0.94×, +760 B |
| Sanctum guard | **867.2 ns** | 1,160 B | **1.37×, +640 B** | 1.45×, +768 B |

### Hashing against PHP (same machine)

[`m17/bdn-hashing/results/`](m17/bdn-hashing/results/), [`m17/php-hash.txt`](m17/php-hash.txt)
(`php scripts/bench/php-hash-bench.php 20`, PHP 8.6.0, medians).

| Work | LaraNet mean | PHP median | LaraNet / PHP | LaraNet allocated | Last round |
|---|---:|---:|---:|---:|---:|
| bcrypt cost 12, make | 256.1 ms | 232.95 ms | 1.10× | 5.65 KB | 1.10× |
| bcrypt cost 12, check | 256.3 ms | 232.93 ms | 1.10× | 11.66 KB | 1.10× |
| argon2id 65536 KiB / 4 / 1, make | 224.9 ms | 139.94 ms | **1.61×** | 16.0 KB (was 64 MB) | 1.62× |
| argon2id 65536 KiB / 4 / 1, check | 224.2 ms | 140.25 ms | **1.60×** | 16.5 KB (was 64 MB) | 1.65× |

The pool removed argon2id's 64 MB allocation per hash. The time ratio stays at about 1.6× PHP's (libargon2 with
SIMD), because `FillBlock` was not changed.

### LoadRunner `pages`, `87d4303` → `1966a80`

[`scripts/bench/run-backlog-suite.sh`](../../../../scripts/bench/run-backlog-suite.sh) with `SUITE=pages LAST_RUN=3
LARANET_BENCH_CACHE_STORE=null MAX_LOAD=4` (32 workers, pool 32, 5 s warmup, 10 s load, run 2 reversed; starting
loads 2.29–3.58). Summary: [`m17/pages/summary.md`](m17/pages/summary.md).

| Scenario | Throughput | P99 ratio | B/req `87d4303` → `1966a80` | P4 delta | SQL/req (both) |
|---|---:|---:|---:|---:|---:|
| M10 1 (post list, 10 posts) | 100.6% | 1.011× | 70,365 → 70,121 | −181 B | 2.07 |
| M10 2 (post list, 100 posts) | 100.7% | 1.004× | 70,309 → 70,004 | −164 B | 2.07 |
| M10 3 (encoding-heavy list, 100 posts) | 100.0% | 1.019× | 83,973 → 83,643 | −255 B | 2.06 |
| M10 4 (edit form) | 99.9% | 0.976× | 37,325 → 37,237 | −88 B | 2.00 |
| M10 5 (edit form, errors + old input) | 100.9% | 0.995× | 40,908 → 40,822 | −86 B | 2.00 |
| M10 6 (home page) | 100.6% | 0.944× | 23,002 → 22,912 | −89 B | 1.00 |
| M10 7 (404 page, missing draft) | 100.7% | 0.985× | 33,803 → 33,715 | −88 B | 2.00 |
| M10 8 (form cycle: GET + PUT + redirect GET) | 99.7% | 0.954× | 137,585 → 134,385 | −3,200 B | 7.00 |

- P4 saves about 86–90 B on every signed-in page: the guard restore with one async step. The form cycle's −3.2 KB is
  mostly its validated `PUT`, which is M15's cut, not M17's.
- **Not like for like with M9.** The home page runs **1 SQL query** per request on both builds. That is the
  publishing app's authors lookup (`AuthorAccounts`, as Laravel's `retrieveById` does), and M9's base ran none
  ("Home page (no SQL)" in the M17 round). Laravel's session keys add about 1.1 KB per request on top of M9's
  `_auth_id`. This round therefore gives no measured gap against M9's hand-written login. The P1 "~3 KB" figure,
  minus the ~89 B cut here, would be about 2.9 KB. That is an extrapolation across that change in SQL and session
  content, not a measurement. The P4 record's split of the gap (Linux harness) is ~1,144 B of session payload and
  ~216 B of guard state.

### M17 result

Still **revise**:
- **Sanctum guard time:** 1.37× the hand-written check, over 1.10×.
- **Guard allocation:** +624 B (token) and +640 B (Sanctum) over the hand-written check, over 512 B.
- **Argon2id:** 1.61× PHP's time.
- Throughput and P99 on the pages are within the rules (99.7–100.9%, 0.944–1.019×). The token guard is faster than
  the hand-written check, and bcrypt is 1.10× PHP.

## Verdicts

| Milestone | Keep criterion | Result | Verdict |
|---|---|---|---|
| M12 | Memory and latency within 1.5× Reverb, flat over the soak | Native AOT + Workstation GC: 1.38× memory under broadcast (flat), 0.93× settled, P99 0.68×. JIT Workstation GC 2.06×, Server GC 3.67× (rising) | **Kept for the recommended configuration (Native AOT, Workstation GC)**; JIT hosts miss |
| M13 | Time ≤1.10× `HybridCache`, allocations within budget | Miss 1.23× on Redis and PostgreSQL; everything else 0.43–1.02×; allocations below Hybrid L2's; stampede once per node | **Revise** |
| M15 | Throughput ≥90%, P99 ≤1.10×, within 512 B per request of the hand-written checks | +152 to +289 B left (chained); throughput 99.7–101.3%, P99 0.96–1.05× against `87d4303` | **Kept** (by the chained byte gap and the paired `87d4303` runs; see the context caveat in section 3) |
| M17 | Per-request auth cost within the rules | Sanctum 1.37× time; guards +624/+640 B; argon2id 1.61× PHP; pages within throughput and P99 | **Revise** |

## Files

- `m12-soak/`: each target's client output (`*-soak.txt`, `*-soak.jsonl`) and server log, plus the script console.
- `m13/`: BenchmarkDotNet results and console, and the stampede output.
- `m15/`: BenchmarkDotNet; `policy/` (3 pairs against `87d4303`) and `policy-vs-6babbfb/` (context pairs).
- `m17/`: guard and hashing BenchmarkDotNet results, PHP hashing, and `pages/` (3 pairs against `87d4303`).
- `pre-*-load.txt`: the load average and top processes before each workload.
