# M15 benchmark evidence (macOS): validation cost per request

[Decision](../../../decisions/2026-12-15-m15-validation.md#2026-12-16--benchmarks-macos) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC with the harness and load runner of `236ef55` (`main` after R1).

**These numbers come from an Apple M1 Pro** (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16,
Release; workstation GC for BenchmarkDotNet, Server GC for the hosts), with native Homebrew PostgreSQL 17.12. They
are not comparable in absolute terms with the Linux results for M9–M11; only the ratios are. macOS cannot pin
threads: everything ran unpinned, as the only busy processes. `LC_ALL=en_US.UTF-8` for every run.

## 1. One request validated four ways (BenchmarkDotNet)

`benchmarks/LaraNet.Backlog.Benchmarks --filter '*ValidationBenchmarks*'` (3 warmup, 10 iterations,
`[MemoryDiagnoser]`; [`bdn/results/`](bdn/results/), [`bdn-validation-console.txt`](bdn-validation-console.txt)).
The issue tracker's `CreateIssueRequest` (`required|string|between:3,120`, `nullable|string|max:2000`,
`required|in:low,normal,high`, title trimmed first, the sample's messages), validated by LaraNet's rules
(`FormValidation.Run`), by the hand-written `IssueRules.ValidateCreate` it replaced, by FluentValidation 12 and by
DataAnnotations with the same rules and messages. Each returns the errors by field, or null. Load at start: 3.63.

| Input | Hand-written | LaraNet rules | FluentValidation | DataAnnotations |
|---|---:|---:|---:|---:|
| Passing | 2.2 ns, 0 B | **2,555 ns, 7,568 B** | 139 ns, 600 B | 818 ns, 1,840 B |
| Failing (blank title, bad priority) | 43 ns, 280 B | **11,659 ns, 21,408 B** | 596 ns, 2,384 B | 908 ns, 2,544 B |

LaraNet's rules take about 18× FluentValidation's time and 3× DataAnnotations' on a passing request, and allocate
12.6× and 4.1× as much. The review measured 6,744 B for a passing request on Linux; here it is 7,568 B (the
benchmark's copy of the request also builds its message dictionary). A failing request costs 11.7 µs and 21 KB, mostly
building the messages.

## 2. The publishing API before and after M15 (HTTP)

- **Base:** `6babbfb` (M17 phase 1, the last revision before M15). **Candidate:** `bd4aee7`, the M15 commit, where the
  publishing app's `UpdateDraftRequest` moved from a hand-written `Validate()` to rules. Built in detached worktrees.
- [`scripts/bench/run-backlog-ab.sh`](../../../../scripts/bench/run-backlog-ab.sh) with `SETS=policy LAST_RUN=3`:
  the M4 policy routes, 16 workers, a pool of 32, 5 s warmup, 10 s of load, 3 interleaved runs (run 2 reversed),
  load gate 4 (starting loads 3.45–3.88). SQL per request was exact in every run.

Medians over 3 runs ([`summary.md`](summary.md)):

| Workload (PUT a draft) | Throughput | P99 ratio | B/request base → M15 |
|---|---:|---:|---:|
| Owner edits the draft (200) | 96.7% | **1.137×** (1.033–1.139×) | 30,086 → 36,369 (**+6,283**) |
| Another author (403) | 96.6% | 1.091× | 14,826 → 21,077 (**+6,251**) |
| Anonymous (401) | 99.3% | 1.054× | 538 → 538 (+0) |
| Missing post (404) | 96.8% | **1.103×** | 14,217 → 20,468 (**+6,251**) |

The form is validated before the post is loaded and the policy runs, so the 403 and 404 pay for it too. The 401
stops in the middleware, before the form.

## Result and likely cause

Throughput stays above 96%, but every validated request allocates about 6.25 KB more, far over the 512 B threshold,
and two P99 medians are over 1.10×. In the microbenchmark, LaraNet's rules are 18× FluentValidation's time.

Likely causes, as the review's n1 listed them: each run builds its data structures again. That includes the
`RuleTable` snapshot, a `ValidationArray` clone of the input, the `List`s in `Explode` for wildcard expansion (none
here), parsed rule objects, and a `MessageBag` with its dictionaries even when nothing fails. The rules are
known at build time (the generator already checks them), so a generated, per-type validator with the parsed rules
cached would avoid most of it. A failing request also formats every message through the M14 translator
(placeholders, `:attribute` lookups).

## Files

- `bdn/results/`, `bdn-validation-console.txt`: the microbenchmark.
- `policy-run01.txt`, `policy-run02-rev.txt`, `policy-run03.txt`, `summary.md`: the HTTP runs.
