# M14 benchmark evidence (macOS): translated pages and lookups

[Decision](../../../decisions/2026-12-15-m14-localization.md#2026-12-16--benchmarks-macos) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC. Load runner and harness from `875b747` (`main` after R1) plus this commit's runner change.

**These numbers come from an Apple M1 Pro** (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16,
Release; Server GC for the hosts, workstation GC for BenchmarkDotNet), with native Homebrew PostgreSQL 17.12. They
are not comparable in absolute terms with the Linux results for M9–M11; only the paired ratios are. macOS cannot pin
threads: everything ran unpinned, as the only busy processes. `LC_ALL=en_US.UTF-8` for every run.

## 1. A translated page against the same page untranslated (HTTP)

- **Base (untranslated):** `457a2de`, M13, the last revision before M14. **Candidate (translated):** `2de32b6`, the M14
  commit. As for M11, the two builds are compared directly, so later milestones do not mix in. Each was built with
  `dotnet build -c Release` in a detached worktree.
- [`scripts/bench/run-backlog-suite.sh`](../../../../scripts/bench/run-backlog-suite.sh) with `SUITE=pages
  LAST_RUN=3 LARANET_BENCH_CACHE_STORE=null`: the M10 Blade pages, signed in with the cookie session store,
  32 workers, a pool of 32, 5 s warmup and 10 s of load, 3 interleaved runs (run 2 reversed), load gate 4 (starting
  loads 3.70–3.82).
- **Cache store `null` on both builds.** Both builds cache the published list in process (M13), and the runner reseeds
  the database between scenarios behind the app's back, so the first attempt served the previous scenario's cached
  list and failed the encoded page's content check ([`aborted/`](aborted/)). The runner now passes
  `LARANET_BENCH_CACHE_STORE` to the hosts as `LARANET_CACHE_STORE`; with `null` both builds query on every request.
- The pages are rendered in English (the fallback locale), so the candidate runs every lookup. Its pages are 330–385 B
  larger than the base's (the M14 layout adds the locale switcher and the post count line), so the HTML is not byte
  identical; the 404 page is.

Medians over 3 runs ([`summary.md`](summary.md)):

| Page | Throughput translated/untranslated | P99 ratio | B/request untranslated → translated |
|---|---:|---:|---:|
| Post list, 10 posts | 98.0% | 1.011× | 62,464 → 64,553 (+2,215) |
| Post list, 100 posts | 95.2% | 1.011× | 62,409 → 72,526 (+10,256, +16%) |
| Encoding-heavy list, 100 posts | 95.2% | **1.159×** | 76,059 → 98,357 (**+22,437, +29%**) |
| Edit form | 99.9% | 0.971× | 30,971 → 31,197 (+227) |
| Edit form with errors and old input | 97.8% | 1.019× | 35,005 → 35,229 (+228) |
| Home page | 97.1% | 1.012× | 15,224 → 15,776 (+552) |
| 404 page | 98.7% | 1.049× | 27,532 → 27,528 (−4) |
| Form cycle (GET + PUT + redirect GET) | 97.8% | 1.035× | 114,560 → 115,162 (+354) |

SQL per request is identical. Every throughput median is at least 95%.

**Misses.**
- The encoding-heavy list's P99 is 1.159× (range 1.063–1.168×), over the 1.10× target.
- Allocation grows with the number of rows: +10 KB on the 100-post list and +22 KB on the encoding-heavy one, well
  over the "10% or 512 B per request" profiling threshold.

**Likely cause.** The list renders each row with `@lang('messages.posts.by', ("title", ...), ("author", ...))`, where
the base wrote `{{ post.Title }} by {{ post.Author }}` straight to the output. Each row now allocates the placeholder
tuple array, the replaced line as a new string, and (for the encoded titles) the escaped values before they are
substituted, which is about 100 B per row, and more when the values need escaping. A plain lookup allocates nothing
(below). A fix would substitute placeholders straight into the view's output buffer.

## 2. LaraNet's lookup against `IStringLocalizer` over `.resx` (BenchmarkDotNet)

`benchmarks/LaraNet.Backlog.Benchmarks --filter '*TranslationBenchmarks*'` (3 warmup, 10 iterations,
`[MemoryDiagnoser]`; [`bdn/results/`](bdn/results/), [`bdn-translation-console.txt`](bdn-translation-console.txt)).
Same lines in both: the publishing app's `lang` files and `Resources/Messages*.resx`. The `.resx` plural is the
hand-written choice an `IStringLocalizer` app writes. A first run started at load 8.5 (builds finishing) and was
discarded; this one started at 3.75 and gave the same numbers within 3%.

| Lookup | Locale | LaraNet | IStringLocalizer | LaraNet / resx |
|---|---|---:|---:|---:|
| Plain line | en | 27.2 ns (0 B) | 60.4 ns (136 B) | 0.45× |
| | pt | 34.1 ns (0 B) | 60.6 ns (136 B) | 0.56× |
| Two placeholders | en | 171.0 ns (64 B) | 120.5 ns (224 B) | **1.42×** |
| | pt | 173.6 ns (64 B) | 118.9 ns (224 B) | **1.46×** |
| Plural (`trans_choice`, 12) | en | 379.1 ns (936 B) | 102.6 ns (256 B) | **3.70×** |
| | pt | 412.6 ns (928 B) | 101.2 ns (248 B) | **4.08×** |

A plain line is faster than `.resx` and allocates nothing. Placeholders cost 1.4× (Laravel's `:name`, `:Name` and
`:NAME` forms are matched by scanning; `string.Format` is one pass), with less allocation. A plural costs about 4×
and 930 B: Laravel's `MessageSelector` splits the line into its segments and parses the `{n}`/`[a,b]` ranges on every
call, where the `.resx` app picks one of two keys. Caching the parsed segments per line would remove most of it.

## Files

- `pages-run01.txt`, `pages-run02-rev.txt`, `pages-run03.txt`, `summary.md`: the HTTP runs.
- `aborted/`: the two attempts that hit the cached list (exit 134 before any measurement).
- `bdn/results/`, `bdn-translation-console.txt`: the lookup benchmark.
