# LaraNet feasibility roadmap

**Next — work through M28 is benchmarked (quiet Linux Round 3 on 2026-12-21 confirmed `perf-revise-2`, keeping M24 HTTP client and M28 Phase A Telescope, and leaving one narrow revise item on M28 Phase B Pulse where 3 of 8 default micro-endpoint throughput cells sit at 87.4–89.1% due to unconditional `GC.GetTotalMemory(false)` in `HttpKernel`), and [M29 · Pennant](#m28m33--first-party-packages) waits for the owner's go (while the [M8 live pilot](#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting) — rehearsed on 2026-12-20, [decision](docs/decisions/2026-12-20-m8-pilot.md), live 4-week run pending owner environment, authorization and provider account — and M27's usability test also wait on the owner).** After M28, continue Laravel's [first-party packages](#m28m33--first-party-packages) (M28–M33) in the owner's order: Telescope and Pulse, Pennant, Scout, Passport, Horizon, Socialite. Where things stand: M0–M7, M9 and M10 are finished ([history](docs/history/milestones-m0-m10.md)); full Inertia v3 with Vue (M11) is kept; broadcasting (M12) and the Laravel-parity milestones M13–M27 plus M28 (Telescope and Pulse) are implemented. Earlier macOS rounds ran on 2026-12-16 ([machine and setup](docs/evidence/backlog-macos/environment.md)) and 2026-12-17 after P1–P4 ([evidence](docs/evidence/p4-bench/macos/README.md)), keeping M14, M15, M16, M18, M20 and M21 (and M12 `laranet-aot` on macOS). The 2026-12-20 Linux round measured M22–M26 and reran M12, M13 and M17 on Linux ([environment](docs/evidence/linux-bench/environment.md)), the 2026-12-21 quiet Linux Round 2 confirmed `perf-revise` on M12, M17, M23 and M26 and measured M28 ([baseline](docs/evidence/linux-bench/baseline-2/README.md), [M12](docs/evidence/m12-bench/linux-2/README.md), [M17](docs/evidence/m17-bench/linux-2/README.md), [M23](docs/evidence/m23-bench/linux-2/README.md), [M24](docs/evidence/m24-bench/linux-2/README.md), [M26](docs/evidence/m26-bench/linux-2/README.md), [M28](docs/evidence/m28-bench/linux/README.md)), and the 2026-12-21 quiet Linux Round 3 confirmed `perf-revise-2` on M24 and M28 ([baseline](docs/evidence/linux-bench/baseline-3/README.md), [M24](docs/evidence/m24-bench/linux-3/README.md), [M28](docs/evidence/m28-bench/linux-2/README.md)). The [repository reorganization](#r1--repository-layout-and-documentation) (R1) is done. The [parity report](docs/parity/overview.md) rates every Laravel area against LaraNet and ranks the biggest gaps. M7 chose raw Kestrel, with the ASP.NET Core hosting adapter kept as an opt-in alternative ([decision](docs/decisions/2026-12-14-m7-pilot.md)). Build one small publishing API and evolve it through the milestones. A developer creates a draft, edits it, publishes it and sends one notification. Each step should leave a working application and enough evidence to decide what to keep.

## Where we are

The table gives each milestone's decision and status. The results of M0–M10 are summarized, with their plans, in [the milestone history](docs/history/milestones-m0-m10.md). The plans of M11–M19 move there too once the benchmark batch before the M8 pilot lands.

| Milestone | What we decide | Status |
|---|---|---|
| M0 · HTTP baseline | Is the comparison repeatable? | Passed ([M2 control runs](docs/decisions/2026-12-13-m2-form-requests.md#results-after-the-changes)) |
| M1 · Persistent posts | Does the kernel hold up across real async I/O? | Passed on retest ([decision](docs/decisions/2026-12-13-m1-persistent-posts.md)) |
| M2 · Form requests | Can we make invalid requests predictable and easy to handle? | Passed ([decision](docs/decisions/2026-12-13-m2-form-requests.md)) |
| M3 · Data access | Is an Eloquent-style API worth maintaining? | GO for direct EF and optional helpers, including publishing after the retest ([decision](docs/decisions/2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers)) |
| M4 · Access policies | Can different users safely share a long-running process? | Passed ([decision](docs/decisions/2026-12-14-m4-access-policies.md)) |
| M5 · Publishing | Can a background worker deliver an effect reliably? | Passed for M6 (an app-level outbox, not a framework queue). Track backlog and P99 ([retest](docs/evidence/m5-review/summary.md)) |
| M6 · Second application | Can someone use LaraNet outside this repository? | Passed ([decision](docs/decisions/2026-12-14-m6-second-application.md)) |
| M6.1 · Developer experience | Which repeated steps can we remove from both applications? | Kept current user, declared policies and registration by convention ([decision](docs/decisions/2026-12-14-m6.1-developer-experience.md)) |
| M6.2 · Query strings, form fields, route listing | Can we remove the last repeated step and make the generated wiring visible? | Kept `[FromQuery]`, guaranteed form fields and `--routes` ([decision](docs/decisions/2026-12-14-m6.2-developer-experience.md)) |
| M7 · Pilot | Is owning the HTTP runtime worth the ongoing cost? | Limited pilot on raw Kestrel. ASP.NET Core adapter kept as an opt-in alternative ([decision](docs/decisions/2026-12-14-m7-pilot.md)) |
| M8 · Pilot run | Does owning hosting stay cheap with real traffic and a real provider? | Rehearsed (2 h dress rehearsal + capacity search passed); live 4-week run pending owner ([decision](docs/decisions/2026-12-20-m8-pilot.md), [plan](#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting)) |
| M9 · Browser foundations | Can LaraNet serve a browser safely: forms, sessions, CSRF, redirects, cookie login? | Kept: publishing API unchanged within the comparison rules, no extra allocation on API routes after a fix ([decision](docs/decisions/2026-12-14-m9-browser-foundations.md#2026-12-15--benchmarks)) |
| M10 · Blade-style views | Is a source-generated Blade dialect worth it compared with Razor? | Kept: the same pages meet the comparison rules against Razor Pages, build errors point at the template, and the dev loop matches Razor's ([decision](docs/decisions/2026-12-14-m10-blade-views.md#2026-12-15--benchmark-against-razor-pages)) |
| M11 · Inertia v3 | Can LaraNet pass the full Inertia v3 protocol with Vue? | Kept: the JSON API's benchmarks are unchanged ([decision](docs/decisions/2026-12-15-m11-inertia.md), [benchmarks](docs/evidence/m11-bench/README.md)) |
| M12 · Broadcasting and live props | Can LaraNet broadcast like Laravel (Reverb protocol, Echo clients) and push Inertia live props? | **Kept (standalone Native AOT with the guide's recommended GC settings)** — on Linux after the performance pass (2026-12-21, `3ae2a94`, 10-minute soak, `SOCKETS=900 CHANNELS=10 RATE=10`, against Reverb 1.15.0 on PHP 8.4), `laranet-aot` with `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` (unprefixed hex, per `docs/guide/broadcasting.md`) drops from 50.34 → **30.76 KiB/conn (`1.41×` Reverb, ≤ 1.5×, flat 29.3→30.8 KiB/conn)** and **38.9 MiB total RSS (`0.46×` Reverb's 84.1 MiB)**, with P50 **1.735 ms (0.29×)**, P99 **2.221 ms (0.28×)**, CPU **25.46 s (0.76×)**, and 100% delivery (540,180/540,180, 0 errors), matching macOS P4 (`1.38×`). Caveats kept visible: default GC on 36 MiB-L3 Linux still reaches `2.30×` (`50.34 KiB/conn`), and JIT hosts remain above `1.5×` delta RSS/conn even with guide GC settings (`laranet-r2r` `1.69×` flat / `0.97×` total RSS at 81.4 MiB, `laranet-wks` `2.64×`, Server GC `laranet` with `GCHeapHardLimit=0x5000000` `3.39×`) ([Linux Round 2 benchmarks](docs/decisions/2026-12-15-m12-broadcasting.md#2026-12-21--benchmarks-linux-after-the-performance-pass), [Linux Round 2 evidence](docs/evidence/m12-bench/linux-2/README.md), [Round 1 evidence](docs/evidence/m12-bench/linux/README.md), [P4 macOS evidence](docs/evidence/p4-bench/macos/README.md#1-m12-broadcasting-10-minute-soak-against-reverb), [protocol](docs/guide/broadcasting-protocol.md), [parity table](docs/parity/broadcasting.md)) |
| M13 · Caching | Can LaraNet match Laravel's cache API, stores, locks and rate limiting? | Kept. On Linux, `get`, `put` and `remember` hit are 0.37–1.097× `HybridCache` L2 with lower allocations on every store; under the owner's 2026-12-18 rule (`remember` miss judged against write-awaiting `IDistributedCache`), a miss is 0.95× on Redis (+25 B) and 0.95× on PostgreSQL (-4,551 B) (context vs background-writing `HybridCache` L2: 1.14× on Redis and 2.12× on PostgreSQL due to 2 vs 1 fsync commits); stampede runs the factory once per node in all 140 trials; cached post lists reach 127.1–127.4% throughput, 0.807–0.810× P99 and -3.4 KB/req ([Linux benchmarks](docs/decisions/2026-12-15-m13-cache.md#2026-12-20--benchmarks-linux), [Linux evidence](docs/evidence/m13-bench/linux/README.md), [owner's decision](docs/decisions/2026-12-15-m13-cache.md#2026-12-18--the-miss-reference-is-a-reference-that-awaits-its-write), [parity table](docs/parity/cache.md)) |
| M14 · Localization | Can LaraNet match Laravel's translations, pluralization and locale formatting? | Kept: after P1, plural lookups take 0.81–0.83× `IStringLocalizer`'s time (56–64 B vs 248–256 B), plain lookups 0.42–0.54× (0 B), and the 100-post list regressions are eliminated (−10.8 KB and −23.1 KB/req; throughput 102.2–102.4%, P99 0.978–0.990×) (macOS) ([decision](docs/decisions/2026-12-15-m14-localization.md#2026-12-16--benchmarks-macos), [P1 rerun](docs/evidence/p1-bench/macos/README.md), [parity table](docs/parity/localization.md)) |
| M15 · Validation rules | Can LaraNet run Laravel's validation rules, checked at build time? | Kept (P4 macOS rerun, 2026-12-17): validated routes allocate +152 to +289 B per request over the hand-written `Validate()`, chained from M15's +6.25 KB minus the P1 and P4 cuts. The P4 pairs against `87d4303` cut 2.94–3.06 KB per request at 99.7–101.3% throughput and P99 0.960–1.050×. Passing `CreateIssueRequest` takes 325 ns / 304 B (2.43× FluentValidation's time, 0.51× its allocation); failing takes 605 ns / 1,752 B (1.05× Fluent). A context run against the pre-M15 `6babbfb`, which includes unrelated changes, gives +492 to +569 B and P99 up to 1.124× (forward runs only) ([P4 benchmarks](docs/decisions/2026-12-15-m15-validation.md#2026-12-17--p4-benchmarks-macos), [evidence](docs/evidence/p4-bench/macos/README.md#3-m15-validation), [parity table](docs/parity/validation.md)) |
| M16 · Queues, jobs and events | Can LaraNet offer Laravel's durable queues, jobs, batches and events? | Kept: a dispatch on the request path costs 0.20× Hangfire's time and allocation on the same PostgreSQL, and the database queue moves 4.5× Hangfire's jobs per second (redis 8.3×); dispatch-to-start latency is 1.2× Hangfire's on the database driver (macOS) ([decision](docs/decisions/2026-12-15-m16-queues.md#2026-12-16--benchmarks-macos), [benchmarks](docs/evidence/m16-bench/macos/README.md), [parity table](docs/parity/queue.md)) |
| M17 · Authentication | Can LaraNet match Laravel's guards, hashing, remember-me and API tokens? | **Kept** — on Linux after the performance pass (2026-12-21, `1cbcb85`), bcrypt cost 12 matches PHP 8.4 at **0.996×** make / **1.026×** check (134.6–135.9 ms vs 132.4–135.2 ms, **0 B** alloc, down from 1.24–1.25× / 5.4 KB), Argon2id remains 25.6–26.9% faster than PHP 8.4 (**0.731×** make / **0.744×** check, no regression), and both scoped controller and closure guard routes pass (**0.679–0.828×** time, **+352 B** `SanctumGuard` / **+392 B** `TokenGuard`, ≤ +512 B) ([Linux benchmarks](docs/decisions/2026-12-15-m17-auth.md#2026-12-21--benchmarks-linux-after-the-performance-pass), [Linux evidence](docs/evidence/m17-bench/linux-2/README.md), [Round 1 evidence](docs/evidence/m17-bench/linux/README.md), [parity table](docs/parity/auth.md)) |
| M18 · Mail and notifications | Can LaraNet send Laravel-style mail and notifications? | Kept: queueing a mailable on the request path costs 0.18 ms (database) and 0.09 ms (redis), about a plain job dispatch; rendering one Markdown mail takes 0.31 ms and 694 KB, in the worker (CSS inlining uncached) (macOS) ([decision](docs/decisions/2026-12-15-m18-mail.md#2026-12-16--benchmarks-macos), [benchmarks](docs/evidence/m18-bench/macos/README.md), [parity table](docs/parity/mail.md)) |
| M19 · Testing helpers and factories | Can app tests read like Laravel feature tests? | Phase 1, phase 2a (Event/Queue/Bus fakes) and phase 2b (Mail/Notification fakes) implemented; no benchmarks: its plan has no benchmark item, as test helpers do not run in production ([decision](docs/decisions/2026-12-15-m19-testing.md), [plan](#m19--testing-helpers-and-factories)) |
| R1 · Repository layout and documentation | Is the repository laid out and documented like a framework someone else could pick up? | Done ([plan and results](#r1--repository-layout-and-documentation)) |
| P1 · Performance fixes from the benchmark batch | Do the M12, M14, M15, M17 and M18 allocation fixes bring each area back within target? | Done: reviewed, fixed and rerun on macOS (2026-12-17, `c364ca8` → `c1ccb00`). M14 is now Kept (plural 0.81–0.83× `.resx`, 100-post lists −10.8/−23.1 KB/req); M18 mail render 2.06× faster (304 → 148 µs, −46% allocs); M15, M17 and M12 improved markedly but remain revise ([decision](docs/decisions/2026-12-16-p1-performance.md), [benchmarks](docs/evidence/p1-bench/macos/README.md)) |
| M20 · File storage | Can LaraNet match Laravel's `Storage` disks (local, public, S3), uploads, URLs and fakes? | Kept: macOS APFS containment holds, 1 MB–1 GB streaming is bounded in RSS, S3 multipart uploads pass (`s3-put-16m` 183.4% / P99 0.56× vs `PutObjectAsync`, 223.3% / P99 0.45× vs `TransferUtility`; `s3-put-64m` 201.1% / P99 0.50× vs `PutObjectAsync`, 247.5% / P99 0.38× vs `TransferUtility`; `s3-put-1m` control 101.2% / P99 0.96×), all 12 macOS Native AOT proofs pass (0 warnings), `upload-local-4m` passes at 93.7% throughput, P99 1.07× and +14.8 KB/op (down from +503.3 KB/op), and after `4d97009` 16 MiB downloads converged onto `Results.File` at 106.5% local / 96.5% public with P99 0.83–0.84× (down from 117.7% / 112.7% on `01babac` due to 4 KiB `PinnedBlockMemoryPool` blocks increasing `sendmsg` scatter-gather work, still passing all targets), with zero regressions on the 7-route transport control (98.0–101.0%, P99 0.961–1.092×, −24 to −314 B/req) ([decision](docs/decisions/2026-12-16-m20-storage.md), [round 3](docs/evidence/m20-bench/macos/round3/README.md), [P2 rerun](docs/evidence/p2-bench/macos/README.md), [P3 check](docs/evidence/p3-bench/macos/README.md), [parity table](docs/parity/storage.md)) |
| M21 · Routing, controllers and API resources | Does LaraNet route like Laravel: resource routes, 405/HEAD/OPTIONS, fallback, API Resources? | Kept: existing routes pass all targets against `c1ccb00` (98.2–100.0% throughput, P99 0.960–1.060×, +0 B in-memory; 350-route BDN 1.01–1.05×, 0 B), and after `a1e9098` all `JsonResource` HTTP pairs pass against a plain source-generated DTO: single **99.6%** / P99 **1.01×** (+168 B/req), conditional **99.5%** / P99 **1.02×** (+480 B/req), and 100-item `ResourceCollection` **98.1%** / P99 **1.07×** (+14.3 KB/req, BDN **1.02×** down from 1.41×) (macOS) ([decision](docs/decisions/2026-12-17-m21-routing.md#2026-12-17--p3-rerun-macos-jsonresource-after-a1e9098), [benchmarks](docs/evidence/m21-bench/macos/README.md), [P3 rerun](docs/evidence/p3-bench/macos/README.md), [parity table](docs/parity/routing.md)) |
| M22 · Artisan, configuration and scheduling | Can LaraNet match Laravel's `.env` and config, the Artisan console and the task scheduler? | Kept (Linux, 2026-12-20): cold `.env` (44 keys, interpolation) + 3 config files adds +8.20 ms (+5.63 ms with `config:cache`; warm +24.55 µs / +41.8 KB vs +74.97 µs / +135.5 KB uncached, beating `ConfigurationBuilder` JSON+Env at 26.08 µs / 89.6 KB); hot `ConfigRepository.String` reads take 4.80 ns / 0 B (5.2× faster than `IConfiguration`); `schedule:run` takes 9.42 µs for 10 tasks and 129.34 µs for 100 tasks (0.0002% of a 1-minute tick). The dotenv, cron and scheduler corpora match Laravel (~180,000 differential fuzz cases), `OnOneServer` ran once per minute across two real processes on Redis and PostgreSQL, and the console passes its Native AOT proof through the binary's own `Main` ([decision](docs/decisions/2026-12-17-m22-console.md#2026-12-20--benchmarks-linux), [benchmarks](docs/evidence/m22-bench/linux/README.md), [plan](#m22--artisan-configuration-and-task-scheduling), [parity table](docs/parity/console.md)) |
| M23 · Database developer experience | Can EF Core apps get Laravel's pagination, soft deletes, `findOrFail` and migration commands? | **Kept** (Linux Round 2, 2026-12-21, after `perf-revise`, [evidence](docs/evidence/m23-bench/linux-2/README.md)): all 8 paired HTTP workloads across PostgreSQL and SQLite pass throughput (**92.2–107.8%**) and P99 (**0.930–1.056×**) with exact query counts (2 / 1 / 1), including `CursorPaginate` Deep (**107.8%** / P99 **0.930×** on PG; **95.4%** / P99 **0.932×** on SQLite; query-only 1.013× SQLite / 1.086× median PG); allocations dropped 67–82% over HTTP (`Paginate` +4.39–4.62 KB, `SimplePaginate` +1.00–1.09 KB, `CursorPaginate` +2.98–3.08 KB) and query-only overhead is 0.9–3.6% (+0.61–2.18 KB), with the profiled HTTP delta attributable to Laravel's 14-field JSON envelope (`links[]` + URLs) vs the compact manual DTO ([decision](docs/decisions/2026-12-18-m23-database.md#2026-12-21--benchmarks-linux-after-the-performance-pass), [Round 1](docs/evidence/m23-bench/linux/README.md), [plan](#m23--database-developer-experience-on-ef-core), [parity table](docs/parity/database.md)) |
| M24 · HTTP client, gates, encryption, errors | Can LaraNet match Laravel's `Http` client and fake, Gates, `Crypt` and exception handler? | **Kept** (Linux Round 3, 2026-12-21, after `perf-revise-2` `68fa856`, [evidence](docs/evidence/m24-bench/linux-3/README.md)): gate checks remain kept (**+0 B/req**, 97.7–99.5% throughput, P99 1.008–1.016×); the HTTP client now passes every comparison rule at both `c=1` and `c=16` even against the stricter default plain `HttpClient` (`c=1`: GET **96.3%** / P99 **1.067×** / **+185 B**, POST+Bearer **99.3%** / P99 **1.042×** / **+368 B**; `c=16`: GET **96.1%** / P99 **1.032×** / **+185 B**, POST+Bearer **90.4%** / P99 **1.069×** / **+371 B**, 0 errors) and beats like-for-like plain `HttpClient` + `AutomaticDecompression.All` outright (`105.3–111.9%` throughput, P99 `0.925–0.981×`, `−128 to −555 B/req`); conformance, security defaults, and Native AOT proof pass ([decision](docs/decisions/2026-12-18-m24-http-gates-crypt-errors.md#2026-12-21--benchmarks-linux-after-the-second-performance-pass), [Round 2](docs/evidence/m24-bench/linux-2/README.md), [Round 1](docs/evidence/m24-bench/linux/README.md), [plan](#m24--http-client-gates-encryption-and-error-handling), parity tables for the [HTTP client](docs/parity/http-client.md), [authorization](docs/parity/authorization.md), [encryption](docs/parity/encryption.md) and [errors](docs/parity/errors.md)) |
| M25 · Request layer | Do middleware, sessions, CORS, Vite HMR and logging context behave like Laravel's? | **Kept** (Linux benchmarks 2026-12-20, [evidence](docs/evidence/m25-bench/linux/README.md)): against pre-M25 (`0ae9795`), the default global stack runs at **96.3–99.6%** throughput on 300k–450k RPS in-memory routes (`GET /health` +0 B, `GET /api/v1/users/42` +0 B Gen2-free, `POST /api/v1/users + 3 MW` +40 B; P99 1.003–1.060×) and **98.5–105.7%** on DB routes (P99 0.953–1.020×, +210–424 B / +0.8–2.8%); Laravel 12 conformance, file/Redis sessions, Vite HMR dev proxy, `Context` propagation, and Native AOT proof pass ([decision](docs/decisions/2026-12-18-m25-request-layer.md), [plan](#m25--finish-the-request-layer), parity tables for [middleware](docs/parity/middleware.md), [sessions](docs/parity/session.md) and [logging](docs/parity/logging.md)) |
| M26 · Helpers | Can Laravel code that leans on `Str`, `Arr`, `Collection`, `Pipeline` and `Process` port naturally? | **Kept** (Linux Round 2, 2026-12-21, after `perf-revise`, 3 BDN runs, [evidence](docs/evidence/m26-bench/linux-2/README.md)): all five previously missing transforming `Str` helpers now beat hand-written C# (`Limit` **10.10 ns / 128 B** = 0.96× / 0 B delta, 94× faster than Round 1; `Slug` **58.03 ns / 96 B** = 0.90× / −152 B, 14.4× faster; `Snake` **5.77 ns / 0 B**, `Camel` **6.14 ns / 0 B**, `Studly` **4.51 ns / 0 B** via bounded case cache + single-pass ASCII fast paths), `Str.Is` (2.09× faster, 0 B), `Str.Contains` (0.97×, 0 B), and unchanged fast paths (0 B) hold, and `Collection` has zero regressions (`Pluck` 1.78× faster / 0 B, `GroupBy` 1.11× faster / −1,040 B, `Sum` 0 B, `KeyBy` +40 B; multi-stage eager key-preserving chains carry their documented trade-off); Laravel 12.77.0 conformance and Native AOT proof pass ([decision](docs/decisions/2026-12-19-m26-helpers.md#2026-12-21--benchmarks-linux-after-the-performance-pass), [Round 1](docs/evidence/m26-bench/linux/README.md), [plan](#m26--helpers-str-arr-collections-and-friends), parity tables for [helpers](docs/parity/helpers.md) and [collections](docs/parity/collections.md)) |
| M27 · Starter kit and usability test | Can a Laravel developer start a LaraNet app and build a feature without getting stuck? | Implemented and reviewed, usability test pending; no benchmarks: its plan has no benchmark item, as a starter kit template is judged by the usability test and its underlying runtime pieces are measured by M11, M17 and M22–M26 ([decision](docs/decisions/2026-12-19-m27-starter-kit.md), [plan](#m27--starter-kit-and-the-feels-at-home-test), [parity table](docs/parity/starter-kit.md), [usability kit](docs/usability/README.md)) |
| M28–M33 · First-party packages | Can LaraNet offer Telescope, Pulse, Pennant, Scout, Passport, Horizon and Socialite? | **M28 Benchmarks run; revise — Telescope Kept, Pulse narrow revise** (Linux Round 3, 2026-12-21, after `perf-revise-2` `f0a3453` + `4498d3d`, [evidence](docs/evidence/m28-bench/linux-2/README.md)): both packages keep zero production-off overhead (`95.7–102.6%` RPS, `0.942–1.048×` P99, **+0.1 B/req**, 0 errors). **Telescope (Kept):** active recording cut allocations **94–98%** (`+557–1,327 B/req` micro-endpoints, `+8.4 KB/req` PG DB), raised live PG flush **3.4–4.0×** (`11.8–33.5k rows/s`), brought micro-endpoint throughput to **85.7–104.2%** PG / **91.2–103.2%** SQLite WAL with P99 **0.912–1.088×**, and lifted `GET /api/v1/posts` to **89.7%** PG / **86.9%** SQLite WAL with P99 **1.492× / 1.599×** (down from 2.764× / 6.469×); remaining active overhead is predominantly inherent to full-capture local debugging. **Pulse (revise):** default recorders now pass every allocation gate (**+120 B/req** non-DB, **+5.4–5.7%** DB), every P99 gate (**0.993–1.097×**), `GET /health` (**98.3–99.7%**), `GET /api/v1/posts` (**92.5–97.6%**), `GET /api/v1/users/42` Redis (**90.5%**), and pipelined Redis ingest (**0** drops on `GET /api/v1/posts`, down from 263,820; `DigestAsync` **18,304 items/s**), but 3 of 8 default micro-endpoint throughput cells miss `90%` by `0.9–2.6 pp` (`GET /api/v1/users/42` PG **88.4%**, `POST /api/v1/users` PG **87.4%** / Redis **89.1%**) due to `HttpKernel.ProcessHttpAsync` unconditionally calling `GC.GetTotalMemory(false)` on every request with `RequestHandled` listeners (4.7× slower dispatch / 79% of `RequestHandled` CPU cost under 16-thread Server GC, even though Pulse never reads `MemoryBytes`); M29–M33 sketched ([Telescope decision](docs/decisions/2026-12-20-m28-telescope.md#2026-12-21--benchmarks-linux-after-the-second-performance-pass), [Pulse decision](docs/decisions/2026-12-20-m28-pulse.md#2026-12-21--benchmarks-linux-after-the-second-performance-pass), [Round 2](docs/evidence/m28-bench/linux/README.md), [Telescope parity](docs/parity/telescope.md), [Pulse parity](docs/parity/pulse.md), [plan](#m28m33--first-party-packages)) |

Update each status with a link to a [decision record](#decision-record) when the evidence is in. M3 is optional. M4 onward can use plain EF Core even if the data API experiment stops.

## M8 · Run the pilot and measure the cost of owning hosting

M7 chose raw Kestrel for a limited pilot of the publishing API. Its tests ran locally at a fixed rate, with a simulated receiver, for 30 minutes. The pilot checks two things those tests could not. Does LaraNet hold up outside one machine with a real delivery provider? Does owning startup, shutdown, the worker, logging and configuration stay cheap once someone operates it?

- [x] Run the deferred benchmark batch (M12 remainder, M13–M18) on a quiet machine before the pilot. It ran on macOS (Apple M1 Pro) on 2026-12-16 with native Homebrew services ([machine and setup](docs/evidence/backlog-macos/environment.md)); the results and verdicts are in each milestone's status row and evidence: [M12](docs/evidence/m12-bench/macos/README.md), [M13](docs/evidence/m13-bench/macos/README.md), [M14](docs/evidence/m14-bench/macos/README.md), [M15](docs/evidence/m15-bench/macos/README.md), [M16](docs/evidence/m16-bench/macos/README.md), [M17](docs/evidence/m17-bench/macos/README.md), [M18](docs/evidence/m18-bench/macos/README.md). The numbers are not comparable in absolute terms with the Linux M9–M11 results; only the paired ratios are. Still open from M12: a third paired JSON API run (2 so far, on Linux).
- [x] Fix the pilot settings before the first run: shutdown deadline, worker poll interval, lease duration, batch size and pool limit. Set in `Publishing.App` (`30 s` shutdown, `25 ms` poll, `30 s` lease, `20 s` worker timeout, `5 s` retry backoff base, `BatchSize=1` via `DatabaseQueue`, pool limit `32`) and rerun with `scripts/bench/run-m7.sh soak` ([evidence](docs/evidence/m8-pilot/m7-soak/soak-raw.jsonl), [decision](docs/decisions/2026-12-20-m8-pilot.md)).
- [ ] Agree on the pilot environment, its traffic and who authorizes deployment. Proposed values and handover steps recorded in the [decision record](docs/decisions/2026-12-20-m8-pilot.md) ("to agree"); waiting on owner.
- [ ] Deliver notifications to a real provider or a staging endpoint in place of the 5 ms simulated receiver. Rehearsed for 2 hours over SMTP with private Mailpit and loopback fault proxy (60 s outage + 45 s timeout, 14,385/14,385 delivered); live provider run pending owner.
- [ ] Track per-route P99, errors, live heap after GC, pooled connections, GC pauses and worker backlog for the whole pilot. Rehearsed for 2 hours with loopback `/_diagnostics/metrics`, planned deploy, mid-delivery restart, and 14,385/14,385 exact reconciliation ([evidence](docs/evidence/m8-pilot/rehearsal/)); 4-week live run pending owner.
- [ ] Keep a hosting log. Template created and populated with preparation and dress-rehearsal entries ([hosting log](docs/pilot/hosting-log.md)); live 4-week entries pending owner.
- [x] Find the publishing API's capacity on the pilot hardware. Raise the offered rate in steps until P99 or backlog misses the [comparison rules](#comparison-rules). Compare with Minimal API on the same machine (worker backlog knee crossed between 20 and 40 publishes/s at `4,000 req/s` with `MAIL_MAILER=array`; HTTP P99 stayed under 10 ms for both servers up to `12,000 req/s`; worker stacks are not like-for-like: `DatabaseQueue` `BatchSize=1` vs Minimal API `BatchSize=16`; [capacity results](docs/evidence/m8-pilot/capacity/capacity-results.csv), [decision](docs/decisions/2026-12-20-m8-pilot.md)).

**Proposed thresholds — agree before the pilot starts.** Run for at least four weeks. Treat hosting work as recurring when the log shows more than one unplanned hosting change in any two-week period.

**Continue on raw Kestrel** when the pilot loses no data, every interrupted delivery arrives exactly once, metrics stay within the comparison rules, memory and connections stay flat, and hosting work does not recur. **Switch to the adapter** when hosting work recurs, or when a defect occurs that the Generic Host would have prevented. First run the full-rate 30-minute adapter endurance test that M7 left open ([decision](docs/decisions/2026-12-14-m7-pilot.md#decision)). **Stop the pilot** on any data loss, duplicate delivery or cross-request leak. Fix it with a regression test before resuming.

Out of scope: the M3 helper publish P99 recheck, since [passed on retest](docs/decisions/2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers). [Strict query binding](docs/decisions/2026-12-14-query-binding-second-consumer.md) is now supported, and [Native AOT](docs/decisions/2026-12-14-native-aot.md) is supported with caveats. The publishing app's EF Core compiled model is still to do.

## M11 · Full Inertia v3 support

Implement a server-side adapter for the [Inertia v3 protocol](https://laravel.com/inertia/docs/v3/core-concepts/the-protocol), following the [adapter guide](https://laravel.com/inertia/docs/v3/building-an-adapter). Build the publishing app's pages again as Vue 3 pages with `@inertiajs/vue3` and Vite. Pin the client version. v3 differs from v2 in ways an older adapter gets wrong:
- the initial page sits in a `<script data-page type="application/json">` element;
- `encryptHistory` and `clearHistory` are sent only when true;
- prop types and `only`/`except` work on nested dot paths;
- `lazy` became `optional`.

- [x] **Responses.** The first visit renders an M10 root view with `@inertia` and `@inertiaHead`, and embeds the page object in the script element with `<` and `/` escaped. Requests with `X-Inertia` get JSON with `X-Inertia: true`. Every response has `Vary: X-Inertia`. Both paths build the page object from one code path. Error pages render through Inertia.
- [x] **Page object.** Send `component`, `props`, `url` and `version`, plus each optional field when it applies: `encryptHistory`, `clearHistory`, `preserveFragment`, `preserveBigIntegers`, `mergeProps`, `prependProps`, `deepMergeProps`, `matchPropsOn`, `scrollProps`, `deferredProps`, `rescuedProps`, `onceProps`, `sharedProps` and `flash`. Encode empty `errors` as `{}`.
- [x] **Asset versioning and redirects.**
  - A GET with a version mismatch gets 409 with `X-Inertia-Location`, and the flash data is kept.
  - A 302 after PUT, PATCH, DELETE or QUERY becomes 303, including early-returned responses.
  - `Inertia.Location` gets 409 with `X-Inertia-Location` (an external redirect for the client).
  - Redirects to a URL with a fragment get 409 with `X-Inertia-Redirect`.
  - Prefetch requests (`Purpose: prefetch`) get their redirects unchanged.
- [x] **Partial reloads.** Read `X-Inertia-Partial-Component`, `-Partial-Data`, `-Partial-Except` and `X-Inertia-Reset`, all with dot paths. A different component means a full visit. Resolve props lazily, applying the filters before any prop runs its query.
- [x] **Prop types.** Support:
  - shared props;
  - always props;
  - optional props;
  - deferred props, with groups and rescue;
  - merge, deep-merge and prepend props, with `matchPropsOn`;
  - once props, with expiry and `X-Inertia-Except-Once-Props`;
  - scroll props for infinite scroll, with reset and merge intent.

  Generate TypeScript types for each page's props from the C# page model, so a Vue page fails to type-check when a prop changes.
- [x] **Forms.**
  - Validation errors and error bags (`X-Inertia-Error-Bag`) arrive through the session and the M9 redirect-back flow.
  - Flash data uses the `flash` field.
  - Support Precognition (`Precognition`, `Precognition-Validate-Only`, 204 on success, 422 on failure) by reusing `IFormRequest.Validate()`.
  - CSRF uses the M9 `XSRF-TOKEN` cookie.
- [x] **History encryption.** Support per-response and global `encryptHistory`. A `clearHistory` set before a redirect must survive it.
- [x] **Server-side rendering.**
  - Post the page object to the Node SSR process at `POST /render` and inject `head` and `body`.
  - On an error or timeout, fall back to client rendering and log it.
  - Check the process's `/health`.
  - In development, use the Vite plugin's `/__inertia_ssr`.
- [x] **Conformance evidence.**
  - Add one test per header and page-object field in the protocol.
  - Run a differential test: send the same scripted requests to a minimal Laravel app using the official adapter, and diff the status, headers and page objects. Document every intended difference.
  - Add browser tests with the official Vue client (Playwright) covering navigation, forms and validation, deferred and once props, infinite scroll, prefetch, polling, history encryption and SSR hydration.

Status: kept ([decision](docs/decisions/2026-12-15-m11-inertia.md), [benchmarks](docs/evidence/m11-bench/README.md)). The review's 12 findings are fixed. The differential test shows no undocumented differences in 106 steps, the browser suite passes 9 of 9 with and without SSR, and a Native AOT proof serves Inertia pages. On 2026-12-16 the JSON API's benchmarks against `2de32b6` were unchanged: every throughput median was at least 90%, allocations did not change, and the two P99 misses came from run order.

**Keep** when every protocol item has a passing test, the differential test shows only documented differences, the browser suite passes with and without SSR, and the JSON API's benchmarks are unchanged. Live props are out of scope here (M12).

## M12 · Broadcasting and Inertia live props

Add Laravel-style [broadcasting](https://laravel.com/docs/12.x/broadcasting) and Inertia v3 live props. Speak the Pusher channels protocol that Laravel Reverb implements, so the official clients (`laravel-echo` with `pusher-js`, and `@laravel/echo-vue`) work unchanged. Do not invent a protocol. Starts once M11 is on `main`. Uses M13's Redis for fan-out when that has landed.

- [x] **Protocol spec first.** Write down the subset of the Pusher protocol (version 7) that Reverb serves, as the contract:
  - the websocket path `/app/{key}`;
  - `pusher:connection_established` with `socket_id` and `activity_timeout`;
  - `pusher:subscribe`/`unsubscribe`, `pusher_internal:subscription_succeeded`;
  - `pusher:ping`/`pong`;
  - `pusher:error` codes 4000–4299, with their close semantics;
  - client events (`client-*`) on private and presence channels;
  - presence `member_added`/`member_removed`;
  - `private-encrypted-` channels;
  - the HTTP API for triggering events (`POST /apps/{id}/events` and `/batch_events`, signed with `auth_key`, `auth_timestamp`, `auth_version`, `body_md5` and `auth_signature`), and channel queries.

  List what is left out and why.
- [x] **Websocket server on raw Kestrel.** Run it in-process with the app, or as a standalone host like `reverb:start`. Cover:
  - app keys and allowed origins;
  - an activity timeout with ping/pong;
  - limits on message size and connections;
  - per-connection send queues with backpressure: a slow client is disconnected, never allowed to grow memory without bound.
- [x] **Channel authorization.**
  - `POST /broadcasting/auth`, protected by the M9 session and CSRF, returns the HMAC `auth`. For presence channels it also returns `channel_data`.
  - Channel rules work like `routes/channels.php`: `Broadcast.Channel("posts.{post}", (user, post) => ...)` with route-model binding and M4 policies, source-generated like the rest of routing.
- [x] **Broadcasting API (Laravel parity).** Write a parity table first.
  - `ShouldBroadcast` and `ShouldBroadcastNow` events, with `broadcastOn`, `broadcastAs`, `broadcastWith`, `broadcastWhen` and `broadcastQueue`.
  - `Broadcast.On(...)` anonymous events, and `toOthers()` driven by `X-Socket-Id`.
  - Broadcasting notifications and model broadcasting where it fits.
  - Queued broadcasts go through the M5 background worker.
  - Broadcasters: the in-process server, the Pusher HTTP API (so a real Reverb or Pusher can be the server), `log` and `null`.
- [x] **Multiple nodes.**
  - Fan out across several server processes through Redis pub/sub, as Reverb does.
  - PostgreSQL `LISTEN/NOTIFY` is an option for apps without Redis.
  - Presence membership stays correct when a node dies.
- [x] **Inertia live props.**
  - Implement v3's live props as the docs and the reference `inertia-laravel` adapter define them: `liveProps` metadata in the page object, `__inertia.props` payloads, channel and authorization wiring, and skipping the sender with `X-Socket-Id`.
  - In the publishing app, make the post list and a post's page update live when a post is published or edited.
- [x] **Conformance.**
  - Run the official `pusher-js`/Echo client against LaraNet in tests.
  - Do a differential run of a scripted client against Laravel Reverb (pinned version) and against LaraNet. Diff the frames, error codes and HTTP API responses, and document every difference.
  - Add Playwright tests with two browsers: a publish in one browser updates the other, and private and presence channels deny an unauthorized user.
- [x] **Robustness.** Test:
  - reconnects and resubscribes;
  - authorization failures and expired sessions;
  - message ordering per channel;
  - slow consumers;
  - a node restart under load;
  - server shutdown that closes sockets cleanly.
- [x] **Benchmarks and soak.** Run on Linux ([results](docs/evidence/m12-bench/linux/README.md)) and macOS ([results](docs/evidence/m12-bench/macos/README.md)) with a 10-minute soak.
  - A 30-minute soak, as in M7, at a fixed number of open sockets, measuring memory per connection, GC and broadcast latency (P50/P99, from trigger to client).
  - The same scripted load against Reverb, for reference.
  - The JSON API benchmark must be unchanged.
- [x] **P5: the JIT hosts' memory.** On Linux: the send-timeout timer is created only for a pending write, and the guide recommends ReadyToRun with tiered compilation off for a JIT host (Server GC levels off only with a heap hard limit). Rerun on Linux (2026-12-20, 10-minute soak across `reverb`, `laranet-aot`, `laranet-r2r`, `laranet-wks`, `laranet`): `laranet-r2r` eliminates tiered-JIT drift (`-17.7 KiB/conn` vs `laranet-wks`) and flattens after minute 6, though all four LaraNet hosts exceed 1.5× Reverb's delta RSS/conn on the 36 MiB L3 CPU ([Linux results](docs/evidence/m12-bench/linux/README.md), [decision](docs/decisions/2026-12-15-m12-broadcasting.md#2026-12-20--benchmarks-linux)).

**Keep** when:
- the official clients work unchanged;
- the differential run shows only documented differences;
- live props update across browsers;
- memory per connection stays flat over the soak;
- broadcast latency and memory are within 1.5× of Reverb on the same machine.

**Revise** if a slow client can grow server memory, or if authorization can be bypassed.

## M13 · Caching with Laravel parity

Build a cache that behaves like [Laravel's](https://laravel.com/docs/12.x/cache): the same operations, stores, expiry rules, locks and events, with C# names. Where Laravel's PHP semantics cannot carry over, record the difference. Values are typed and serialized with source-generated `System.Text.Json`, so the cache stays reflection-free and AOT-clean. Time comes from `TimeProvider`, so tests can control expiry.

- [x] **API.** Write a parity table first: every public method of Laravel's `Cache` facade and `Repository`, with its LaraNet equivalent or the reason it is left out. Cover:
  - `get` with a default or factory, `has`, `missing`, `put` with a TTL or an absolute time, `add`, `forever`, `forget`, `pull`, `flush`;
  - `increment` and `decrement`, `many` and `putMany`, `remember`, `rememberForever`, `flexible` (stale-while-revalidate), and `Cache::memo()`;
  - `Cache::store(name)`, a configurable key prefix, and the `cache()` helper.
- [x] **Stores.**
  - `array`, `file`, `database` (PostgreSQL `cache` and `cache_locks` tables, with a migration), `redis`, `null` and `failover`, configured as in `config/cache.php`.
  - Run Redis in a separate Docker container. Never touch `laranet-pg`.
  - One contract test suite runs unchanged against every store.
- [x] **Tags.** Support tags on the stores where Laravel 12 still does, and reject them clearly elsewhere.
- [x] **Atomic locks.**
  - `lock(name, seconds)` with `get`, `get(callback)`, `block`, `release`, `forceRelease`, owner tokens and `restoreLock`.
  - Test contention, expiry and release by a non-owner.
- [x] **Events.** Emit `CacheHit`, `CacheMissed`, `KeyWritten`, `KeyWriteFailed`, `KeyForgotten` and `KeyForgetFailed`. They go through a new synchronous dispatcher, because M5 has no framework event system ([decision](docs/decisions/2026-12-15-m13-cache.md)).
  - Done through a new synchronous, in-process dispatcher (`LaraNet.Core.Events`): M5 is a durable outbox, and a row per cache hit would defeat the cache ([decision](docs/decisions/2026-12-15-m13-cache.md#key-decisions)).
- [x] **Built on the cache.**
  - A `RateLimiter` with named limiters and a `throttle` middleware that returns 429 with `Retry-After` and `X-RateLimit-*` headers.
  - A cache-backed session store for M9.
- [x] **Publishing app.** Cache the post list and invalidate it on publish and edit. Show the invalidation in a browser contract test.
- [x] **Benchmarks.** ([Linux results](docs/evidence/m13-bench/linux/README.md), [macOS results](docs/evidence/m13-bench/macos/README.md)) Compare `get`, `put` and `remember` per store against .NET's `HybridCache` and `IDistributedCache` with the same store. Compare the cached post list with the uncached one. Check that a stampede on one missing key runs the factory once per node.

**Keep** when:
- the parity table has no unexplained gaps;
- every store passes the contract suite;
- locks hold under contention;
- the benchmarks meet the comparison rules against `HybridCache`, except a `remember` miss, which is judged against `IDistributedCache` doing the same get-then-set and awaiting the write: Laravel's `remember` returns only after the value is stored, and `HybridCache` writes its L2 in the background (owner's decision, 2026-12-18).

**Revise** if a store needs reflection or per-call allocation that `HybridCache` avoids.

## M14 · Localization with Laravel parity

Translate apps the way [Laravel](https://laravel.com/docs/12.x/localization) does. Use the same file layout, keys, placeholder rules and pluralization. Use JSON files where Laravel uses PHP arrays.

- [x] **Files and lookup.**
  - Groups go in `lang/{locale}/{group}.json` for keys like `messages.welcome`, and string keys go in `lang/{locale}.json`.
  - Support package namespaces (`package::group.key`), a fallback locale, and a missing key that returns the key itself, with a hook for missing keys.
  - Load the files at startup or embed them, AOT-clean.
- [x] **API.**
  - `__()`, `trans()` and `trans_choice()`, with placeholders `:name`, `:Name` and `:NAME`.
  - Pluralization with `apple|apples` and `{0} none|[1,19] some|[20,*] many`, using Laravel's per-locale plural rules.
  - `App.SetLocale`, `CurrentLocale` and `IsLocale`.
  - A per-request locale taken from the session, the user or `Accept-Language`, through middleware.
- [x] **Blade.** Support `@lang`, `@choice`, `{{ __('...') }}` and `trans_choice` in views. The generator checks that each literal key exists in the fallback locale and that its placeholders match, as LN110 does for route names. A missing key fails the build. Other locales get a report of the keys they lack.
- [x] **Validation.**
  - `IFormRequest` messages come from `lang/{locale}/validation.json`, with `attributes` and `custom` sections, as in Laravel.
  - Ship Laravel's English validation messages, the equivalent of `lang:publish`.
  - These are the messages only. LaraNet has no validation rule engine yet: form requests check their rules by hand in `Validate()` ([parity report](docs/parity/overview.md)).
- [x] **Formatting.**
  - Laravel's `Number` helpers (`format`, `currency`, `percentage`, `fileSize`, `forHumans`, `spell` where .NET allows) use the current locale.
  - Dates get a `translatedFormat` and `diffForHumans` equivalent.
- [x] **Inertia.** Share the current locale and its translations with Vue pages, in the style of `laravel-vue-i18n`. This item waits for M11.
- [x] **Publishing app.** Translate every page and validation message into a second locale. A browser contract test switches locale and checks the pages, errors and formatted numbers and dates.
- [x] **Benchmarks.** ([macOS results](docs/evidence/m14-bench/macos/README.md)) Compare a translated page with the same page untranslated, and LaraNet's lookup with ASP.NET Core `IStringLocalizer` over `.resx`.

**Keep** when:
- the parity table has no unexplained gaps;
- Laravel's plural rules pass a test ported from Laravel's own `MessageSelector` tests;
- missing keys fail the build;
- a translated page meets the comparison rules against the untranslated page.

## M15 · Validation rules with Laravel parity

Add Laravel's [validation](https://laravel.com/docs/12.x/validation) rule engine. M14 already ships the messages, but form requests still check every rule by hand in `Validate()`. Rules are parsed and checked at build time, and run without reflection.

- [x] **Parity table first.** List every built-in rule in Laravel 12 (109, and 110 in 13.x) with its LaraNet equivalent or the reason it is left out. Cover the features as well:
  - `bail`, `sometimes`, `nullable`, `exclude_*`, `required_*`;
  - arrays and wildcards (`items.*.name`);
  - `validated()` and `safe()`, `after` hooks, `prepareForValidation`, `stopOnFirstFailure`;
  - error bags, and `Validator.Make` for manual validation;
  - custom rule classes and closures.
- [x] **Syntax.** Accept Laravel's string syntax (`"required|email|max:255"`) and a typed `Rule` builder (`Rule.In`, `Rule.Unique`, `Rule.Exists`, `Rule.Enum`, `Rule.File`, `Rule.Password`, `Rule.Dimensions`).
  - The generator checks rule strings: an unknown rule, a wrong parameter count, a wildcard path that does not match the request type, or a rule that cannot apply to the property's type is a diagnostic, in the LN200 range.
- [x] **Execution.**
  - Size rules (`min`, `max`, `size`, `between`) depend on the type, as in Laravel, including files.
  - `unique` and `exists` run against EF Core/PostgreSQL, with ignore-by-id and extra where clauses.
  - Messages come from M14, so `:attribute`, `:min`, `:values` and custom messages already work.
- [x] **Integration.**
  - `IFormRequest` declares `Rules()`. A hand-written `Validate()` stays as an escape hatch.
  - Precognition reuses the rules, with `Precognition-Validate-Only`.
  - The publishing app and the issue tracker drop their hand-written checks.
- [x] **Conformance.** Record Laravel's `Validator` results (pass or fail, and the messages) over a corpus of rules and inputs with PHP. Commit the recording, as M14 did, and compare without PHP at test time. Port the relevant cases of Laravel's validator tests.
- [x] **Benchmarks.** ([macOS results](docs/evidence/m15-bench/macos/README.md)) Compare validation cost per request with the hand-written checks it replaces, and with FluentValidation and DataAnnotations on the same rules. Report allocations too: the M15 review measured 6.7 KB for a passing `CreateIssueRequest`, against 64 B for the check it replaced.

**Keep** when:
- the parity table has no unexplained gaps;
- the conformance corpus matches Laravel;
- rule mistakes fail the build;
- validation stays within the comparison rules against the hand-written checks.

## M16 · Queues, jobs and events

Add Laravel's [queues](https://laravel.com/docs/12.x/queues) and [events](https://laravel.com/docs/12.x/events) as framework features. Today the M5 outbox is app code, M13 has a small synchronous event dispatcher, and M12 queues broadcasts in memory.

- [x] **Events.**
  - Events and listeners, discovered by the source generator, with subscribers and wildcard listeners.
  - Queued listeners (`ShouldQueue`), and dispatching after commit (`ShouldDispatchAfterCommit`).
  - M13's dispatcher becomes this one.
  - Model events (`creating`, `created`, `updating`, `updated`, `deleting`, `deleted`) through EF Core interceptors, with observers. M12's model broadcasting then becomes automatic.
- [x] **Jobs.**
  - `ShouldQueue` jobs with `Dispatch`, `DispatchSync`, `DispatchAfterResponse`, delay, connection and queue selection.
  - `tries`, `backoff`, `maxExceptions`, `timeout`, `retryUntil`, `failOnTimeout`.
  - Unique jobs (`ShouldBeUnique`, on M13 locks).
  - Job middleware (`WithoutOverlapping`, `RateLimited`, `ThrottlesExceptions`).
  - Payloads are typed, source-generated JSON. Models are serialized by key and re-fetched, as with `SerializesModels`.
- [x] **Connections.**
  - `sync`, `database` (PostgreSQL, `FOR UPDATE SKIP LOCKED`), `redis` and `null`.
  - A `failed_jobs` table, with retry, forget, flush and prune.
  - `afterCommit` dispatch, so a job never runs for a rolled-back transaction, as M5 proved for its outbox.
- [x] **Workers.**
  - A `queue:work` equivalent with `--queue` priorities, `--tries`, `--timeout`, `--sleep`, `--max-jobs`, `--max-time` and `--stop-when-empty`.
  - Graceful shutdown and restart signals, and several worker processes at once.
- [x] **Batches and chains.** `Bus.Batch` with `then`, `catch`, `finally`, cancellation and progress, a `job_batches` table, and `Bus.Chain`.
- [x] **Move existing work onto it.**
  - M5's notification outbox becomes a queued job; its durability tests stay.
  - M12's queued broadcasts become durable, and the startup warning goes.
- [x] **Robustness.** Test:
  - crash and restart mid-job;
  - several workers contending for jobs;
  - timeouts that kill a stuck job;
  - poison jobs that land in `failed_jobs`;
  - at-least-once delivery with idempotent effects.
- [x] **Benchmarks.** ([macOS results](docs/evidence/m16-bench/macos/README.md)) Measure jobs per second and dispatch-to-start latency per driver, and dispatch cost on the request path, compared with Hangfire on the same PostgreSQL.

**Keep** when:
- no job is lost across a crash;
- retries and failed jobs behave like Laravel's;
- M5's and M12's durability tests pass on the new queue;
- the request-path cost of a dispatch meets the comparison rules.

## M17 · Authentication with Laravel parity

Add Laravel's [authentication](https://laravel.com/docs/12.x/authentication): guards, providers, hashing, remember-me and API tokens. Today the publishing app has its own session login and `[CurrentUser]`.

- [x] **Hashing.**
  - `Hash.Make`, `Check` and `NeedsRehash`, with bcrypt and argon2id, in PHP's hash formats. A password hashed by a Laravel app verifies in LaraNet, and the reverse.
  - Test both directions against PHP.
- [x] **Guards and providers.**
  - `Auth.Attempt`, `Login`, `LoginUsingId`, `Logout`, `User`, `Check`, `Id` and `Guard(name)`.
  - The session guard, a token guard, and user providers over EF Core.
  - The `auth` and `guest` middleware with guard parameters, redirecting to the named `login` route.
  - The `Login`, `Logout`, `Failed`, `Attempting` and `Lockout` events (M16).
  - `[CurrentUser]` and M4 policies read the guard's user.
- [x] **Remember-me.** Recaller cookies and remember tokens, with rotation on logout.
- [x] **Throttling and confirmation.**
  - Login throttling with M13's `RateLimiter`.
  - Password confirmation (`password.confirm`).
  - Logging out other devices.
- [x] **API tokens, in the style of Sanctum.**
  - A personal access tokens table, abilities and `tokenCan`, and expiry.
  - SPA cookie authentication for stateful domains.
  - `auth:sanctum`-style middleware.
- [x] **Signed URLs.** `URL.SignedRoute` and `TemporarySignedRoute`, and the `signed` middleware. Email verification needs these.
- [x] **Phase 2, after M18 (mail).** ([decision](docs/decisions/2026-12-15-m17-auth.md#phase-2-password-reset-email-verification-and-the-starter-pages))
  - Password reset: a token table, the broker and throttling.
  - Email verification (`MustVerifyEmail` and the `verified` middleware).
  - Starter pages in Blade and Inertia, in the style of Breeze, for the publishing app.
- [x] **Benchmarks.** ([Linux results](docs/evidence/m17-bench/linux/README.md), [macOS results](docs/evidence/m17-bench/macos/README.md)) Measure the per-request cost of the session and token guards against the current hand-written login, and the hashing cost against PHP's defaults.

**Keep** when:
- Laravel password hashes verify in both directions;
- the guards, remember-me, tokens and signed URLs pass ported Laravel tests;
- the PoC's login moves to the guard with no behaviour change;
- the per-request auth cost meets the comparison rules.

## M18 · Mail and notifications

Add Laravel's [mail](https://laravel.com/docs/12.x/mail) and [notifications](https://laravel.com/docs/12.x/notifications). Starts when M16 (queues) is on `main`.

- [x] **Mailables.**
  - Blade (M10) views as the HTML and text parts, and Markdown mail components.
  - Attachments and inline embeds, `Mail.To(...).Send`, `Queue` and `Later` (M16).
  - Localized mail (M14), and a browser preview of a mailable.
- [x] **Mailers.**
  - `smtp`, `log`, `array`, `failover` and `roundrobin`.
  - Tests send through a Mailpit container and check the received message.
- [x] **Notifications.**
  - `Notifiable` users, `Via` channels, and the `mail`, `database` (a notifications table with read and unread state) and `broadcast` (M12) channels.
  - Queued notifications (M16), on-demand notifications, and localized notifications.
- [x] **Publishing app.** When a post is published, notify the author by mail and in the database, replacing M5's test receiver with a real notification.
- [x] **Independent review.** 7 major, 4 minor and 6 nit findings (SMTP smuggling and header injection, RFC 2231 names, per-read timeouts, dropping the connection after a cancellation, preset notification ids, queued `[email => name]` routes, on-demand broadcast routes) are fixed, each with a test ([review table](docs/decisions/2026-12-15-m18-mail.md#independent-review)).
- [x] **Unblocks M17 phase 2.** Password reset and email verification mails (`ResetPassword`, `VerifyEmail`, built in M17 phase 2).
- [x] **Benchmarks.** ([macOS results](docs/evidence/m18-bench/macos/README.md)) Measure the cost of rendering a mailable and queueing it on the request path.

**Keep** when:
- mailables render the same HTML as the equivalent Laravel mail for a shared template;
- all three notification channels pass browser or Mailpit tests;
- queued mail survives a worker crash.

## M19 · Testing helpers and factories

Add Laravel's [testing](https://laravel.com/docs/12.x/testing) helpers, so that app tests read like Laravel feature tests. Also add [factories](https://laravel.com/docs/12.x/eloquent-factories) and [seeders](https://laravel.com/docs/12.x/seeding).

- [x] **HTTP tests.**
  - `Get`, `Post`, `Json` and so on against the app in process, with no socket, through the real middleware pipeline.
  - Fluent assertions: `AssertStatus`, `AssertOk`, `AssertRedirect`, `AssertJsonPath`, `AssertJson` with fluent JSON, `AssertSee`/`AssertDontSee`, `AssertSessionHas`/`AssertSessionHasErrors`, `AssertViewHas` for M10 view models, and `AssertInertia` for M11 pages.
  - `ActingAs` on M17's guards and `Sanctum.ActingAs` (phase 2a; M9's session login for apps without `AddAuth`), and `WithoutMiddleware`.
- [x] **Database helpers.**
  - `RefreshDatabase` (built as a schema per test class, emptied before each test instead of rolled back: [why](docs/decisions/2026-12-15-m19-testing.md#decisions)), and `AssertDatabaseHas`, `Missing` and `Count`.
  - Model factories: source-generated, with states, sequences, relations and `Has`/`For`.
  - Seeders.
- [x] **Fakes and time.**
  - [x] `Event.Fake`, `Queue.Fake` and `Bus.Fake`, with Laravel's assertions and messages, through test-only seams in M16's dispatchers (phase 2a: [parity](docs/parity/testing.md#fakes-phase-2a)).
  - [x] `Mail.Fake` and `Notification.Fake`, with Laravel's assertions and messages and the assertions on a mailable, through test-only seams in M18's mail manager and notification dispatcher (phase 2b: [parity](docs/parity/testing.md#fakes-phase-2b-mail-and-notifications)).
  - [x] Time travel via `TimeProvider` (`TravelTo`, `FreezeTime`).
- [x] **Adoption.** Rewrite a representative set of the PoC's existing tests with the helpers, and record lines saved and anything that became harder.

**Keep** when:
- the helpers cover the Laravel feature-test API that the PoC needs;
- the rewritten tests are clearly shorter;
- the fakes assert what Laravel's fakes assert.

## R1 · Repository layout and documentation

The code lives under a nested `LaraNet.PoC/` folder, the sample app sits beside the framework packages, and the documentation is spread across package READMEs, per-area folders, a long ROADMAP and decision records. Fix that before M20 adds more files (owner decision, 15 December 2026). Run it while no other worker is in flight, because moving every file conflicts with every open worktree. Use `git mv` throughout, so file history survives.

- [x] **Flatten and split.**
  - Move everything out of `LaraNet.PoC/` to the repository root, and convert the solution to the XML format as `LaraNet.slnx` (`dotnet sln migrate`), deleting the old `.sln`. Every script, doc and CI step uses the `.slnx`. "PoC" disappears from paths and project names.
  - `src/` keeps the framework packages only (`LaraNet.*`).
  - The publishing sample moves to `samples/Publishing/`, renamed from `PoC.App` and `PoC.Data` to `Publishing.App` and `Publishing.Data`, namespaces included. IssueTracker stays in `samples/`.
  - `tests/` holds `LaraNet.Tests`, plus `tests/aot/` for the AOT proofs and `tests/browser/` for the Playwright suites and their hosts.
  - `benchmarks/` and `conformance/` keep their contents.
  - `scripts/` is grouped into `bench/`, `browser/` and `dev/`, with the per-milestone scripts behind one entry point where they share steps.
- [x] **Documentation.**
  - A new root `README`: what LaraNet is, its current status, a quick start, and links to everything below. The current one is stale; it still says there is no job queue.
  - `CONTRIBUTING.md`: building, the test services, running the suites, the AOT proofs and the benchmarks.
  - `docs/guide/`: how to use each feature, organized like Laravel's docs (routing, middleware, requests and validation, views, Inertia, auth, cache, queues, events, mail, notifications, broadcasting, localization, testing). The usage parts of the package READMEs move here.
  - `docs/parity/`: the overview, plus one table per area, moved from `docs/<area>/parity.md`.
  - `docs/decisions/` stays as it is.
  - `docs/evidence/` gets an index.
  - `docs/history/` holds:
    - the finished milestone plans (M0–M19), moved out of the ROADMAP, which keeps the status table and the milestones still ahead;
    - the original plan, converted from `Laravel-Style .NET Framework Architecture & PoC Plan.docx` to Markdown. The `.docx` is then deleted; Git history keeps it (owner confirmed).
  - `BENCHMARK_REPORT.md` moves to `docs/benchmarks/`.
  - Delete the stale `docs/HANDOFF-M62-M7.md`.
  - Fix every link and path the move breaks, and check them with a link checker.
- [x] **Repository hygiene.**
  - Stop tracking `artifacts/`: gitignore the packed packages, and move the M7 run into `docs/evidence/m7`.
  - Add `Directory.Build.props` (shared settings), `global.json` (pins the SDK) and `.editorconfig`.
  - Add `docker-compose.yml` for the development services: PostgreSQL, Redis and Mailpit. Use new container names, so it never touches the existing `laranet-pg`.
- [x] **CI and license.**
  - A GitHub Actions workflow with the PostgreSQL, Redis and Mailpit services: the Release build, the full suite, the AOT proofs and `git diff --check`. Browser suites can run on a schedule.
  - A `LICENSE` file: MIT, as Laravel uses (owner confirmed).
- [x] **Proof that nothing broke.** From the new paths, all of these pass:
  - the full suite;
  - every AOT proof;
  - the M11 and M12 browser suites;
  - the conformance runners;
  - `samples/contract_check.py`;
  - one benchmark script in a short smoke mode;
  - the template check (`check-template.sh`) with locally packed packages.

**Done** when:
- a newcomer can go from the root README to a running sample and a passing test suite using only the docs;
- nothing under the old `LaraNet.PoC/` path remains;
- every link resolves.

**Results** (16 December 2026, reviewed). Everything above is done. Where the work differs from the plan:

- The three processes the xUnit suite starts (`LaraNet.Broadcasting.NodeHost`, `LaraNet.Mail.WorkerHost`, `LaraNet.Queue.WorkerHost`) went to `tests/hosts/`, not `tests/browser/`: no browser suite uses them.
- Only the M0–M10 plans moved to [docs/history](docs/history/milestones-m0-m10.md), and M8 stays here because it has not run. The M11–M19 plans move once the benchmark batch before the M8 pilot lands.
- `scripts/browser/run.sh m11|m12|m17` replaced the three per-suite scripts, and `scripts/bench/run-pairs.sh` (M6: `m6 2`, M6.1: `m6.1 2`, M6.2: `m6.2 3`) replaced the three M6 scripts. New knobs, all defaulting to today's behaviour: `CPU_PIN` and `NODE_CMD` (empty to run unpinned, or with the `node` on `PATH`) and `PG_CONTAINER`/`PG_USER` for the browser runner. The new `scripts/dev/aot-proofs.sh` publishes and runs the AOT proofs.
- The Mailpit tests read `LARANET_TEST_MAILPIT_SMTP_PORT` and `LARANET_TEST_MAILPIT_API_PORT` (defaults 19390 and 19391), so the suite runs against `docker-compose.yml` (PostgreSQL on 55432, Redis on 16379, Mailpit on 19490/19491).
- `artifacts/` was not tracked by then, and the M7 run was already in `docs/evidence/m7`; R1 only adds the ignore rule.
- `Directory.Build.props` holds the package version and the package metadata (MIT, repository URL) and no compiler setting. Every project's effective build properties are unchanged, apart from the new license metadata.

Proof, from the new paths: the Release build has 0 warnings; the full suite passes 3,665 of 3,665 on the existing services and again on the compose services (the 5 tests skipped on `d91d5ed` need Node, which is now on the path); all 10 AOT proofs publish with no warnings and run; the browser suites pass (M11 14 + 14, M12 5 + 5, CSR and SSR; M17 12); the M11, M14, M15, M17 and M18 conformance runners reproduce their recordings unchanged; `samples/contract_check.py` passes against the packed issue tracker; `check-template.sh` passes; and `run-pairs.sh` runs one policy pair with no errors. The broadcasting differential also reproduces its committed `recorded/diff.txt` unchanged, but that recording shows 2 undocumented differences (Reverb answers 4200 where LaraNet answers 4009, on a bad private-channel signature and a rejected origin), so `run.sh` and the `self-test.sh` control exit 1. That predates R1 (the committed recording already shows it) and contradicts the M12 decision's "0 undocumented". It is still open and will be fixed separately.

## P1 · Performance fixes from the benchmark batch

Fix the allocation misses the 2026-12-16 macOS benchmark batch found in M17 (session and token guards), M15 (validation), M14 (localization), M12 (broadcasting) and M18 (mail CSS inlining), without changing behaviour, the conformance corpora, M13's stampede protection or Argon2id. The figures are bytes per operation on one Linux harness, before (`7417487`) and after; the [decision](docs/decisions/2026-12-16-p1-performance.md) has the full table.

**Status (2026-12-16):** implemented and reviewed. An independent review found one blocker (B1: `request.Services` returned the pooled `Request`, breaking keyed services and scope disposal) and three majors (M1–M3); all are fixed, each with a regression test. A recheck found one more major (R1: lazy `Rule.RequiredIf(Func<bool>)` rules evaluated before `PrepareForValidation`), fixed with a test, and a second recheck found it ready to commit. The macOS wall-clock reruns are still pending.

- [x] **M17 auth:** cached guard keys, single-slot guard and provider storage, a guest fast path in `AuthenticateSession`, stack-allocated token hashing, and `AuthOptions.Provider(name, instance)` and `SingletonProvider` (built once from the root provider). Token guard 2,512 → 1,264 B, Sanctum 2,752 → 1,272 B, guest session +1,096 → +0 B over M9, signed-in session +4,256 → +3,272 B over M9.
- [x] **M15 validation:** a compiled rule plan reused only for the exact rules `Rules()` returns (it still runs every time, as Laravel's `rules()` does), lazy message bags and collections, no input clone without `.` or `*` keys, and lazy `request.Validated()`. Passing 7,616 → 1,720 B, failing 19,312 → 3,560 B.
- [x] **M14 localization:** cached plural parsing and colon positions, and `@lang`/`@choice` streamed into `HtmlWriter`. Plural 1,072 → 40 B, 100-row `@lang` 9,552 → 32 B, output byte-identical.
- [x] **M12 broadcasting:** per-connection state trimmed (1,615 → 1,511 B per connection, 392 → 256 B per subscription) and a large text frame encoded in place (two arrays → one). No per-delivery change: the write loop is unchanged. GC guidance for standalone broadcasting hosts recorded.
- [x] **M18 mail rendering:** compiled stylesheets cached by CSS text, properties merged in place, allocation-free selector matching. 838,636 → 453,835 B per render (819 → 443 KB), output byte-identical.
- [x] **Regression tests:** `P1AllocationRegressionTests` (allocation bounds, Release only, run alone) and `P1ReviewRegressionTests` (the behaviour the review found broken in the first version).
- [x] **macOS timing reruns:** rerun the macOS BenchmarkDotNet, LoadRunner and 10-minute BroadcastSoak suites on a quiet Mac. Done on 2026-12-17 ([results](docs/evidence/p1-bench/macos/README.md)).

## M20 · File storage with Laravel parity

Add Laravel's [file storage](https://laravel.com/docs/12.x/filesystem): the `Storage` facade over named disks. Before M20 the [parity report](docs/parity/overview.md) rated file storage as None, and M18 had to leave out mail attachments from storage for that reason.

**Status (2026-12-17):** Benchmarks run; revise. Implemented and reviewed (7 blockers fixed, two fix rounds, 51/51 mutants killed). On 2026-12-17 round 3 on macOS closed S3 multipart uploads (`s3-put-16m` 183.4% / P99 0.56× vs `PutObjectAsync` and 223.3% / P99 0.45× vs `TransferUtility`; `s3-put-64m` 201.1% / P99 0.50× vs `PutObjectAsync` and 247.5% / P99 0.38× vs `TransferUtility`; `s3-put-1m` control 101.2% / P99 0.96×) and macOS Native AOT (12 of 12 proofs published and passed with 0 warnings on the official .NET 10 SDK); only the 4 MiB upload allocation remains (+503.3 KB/op; 93.4%, P99 1.02× — profiled to `ServerBootstrap`'s `SocketTransportFactory` falling back to `SharedArrayPool<byte>` instead of Kestrel's `PinnedBlockMemoryPool`). [Decision record](docs/decisions/2026-12-16-m20-storage.md), [round 3 benchmarks](docs/evidence/m20-bench/macos/round3/README.md).

- [x] **Disks and configuration.**
  - Named disks configured as in Laravel's `config/filesystems.php`, with the `local`, `public` and `s3` drivers.
  - `Storage.Disk(name)` and `Storage.Build(config)` for disks made at runtime, and scoped and read-only disks.
  - The S3 driver works with any S3-compatible service. Tests run against a MinIO container.
  - Use the AWS SDK only if it is AOT-clean; otherwise write a small signature V4 client. Record the choice.
- [x] **The file API.**
  - `Put`, `Get`, `Json`, `Exists`, `Missing`, `Delete`, `Copy`, `Move`, `Prepend` and `Append`.
  - `Size`, `LastModified`, `MimeType`, `Checksum`, `Files`, `AllFiles`, `Directories`, `AllDirectories`, `MakeDirectory` and `DeleteDirectory`.
  - `PutFile` and `PutFileAs`, with generated unique names as Laravel makes them.
  - `ReadStream` and `WriteStream`, which stream without buffering the whole file.
  - `GetVisibility` and `SetVisibility`: public and private, mapped to file permissions on local disks and ACLs on S3.
- [x] **URLs and responses.**
  - `Url` for the `public` disk and S3.
  - `TemporaryUrl`: on local disks, a signed URL using M17's signed routes, served by a route as Laravel's `serve` option does; on S3, a presigned URL. Also `TemporaryUploadUrl`.
  - `Download` and `Response`, with range requests, `ETag`/`Last-Modified` and the `Content-Disposition` encoding Laravel uses.
  - The `storage:link` command.
- [x] **Uploads.**
  - `Store`, `StoreAs`, `StorePublicly` and `StorePubliclyAs` on uploaded files, matching Laravel's `UploadedFile` methods. They plug into M15's file validation (`ValidationFile`).
  - Streamed uploads to S3 without a temporary copy where possible.
  - An uploaded file can be a member of a form request, closing M9's known gap.
- [x] **Security.**
  - Every path stays inside its disk's root. Test traversal, absolute paths, symlinks, NUL bytes and Unicode normalization.
  - Visibility defaults match Laravel's.
- [x] **Integration with earlier milestones.**
  - `attachFromStorage`, `attachFromStorageDisk` and `Attachment.FromStorage*` in M18's mail.
  - `Storage.Fake` and `Storage.PersistentFake` in M19, with `AssertExists`, `AssertMissing`, `AssertCount` and `AssertDirectoryEmpty`.
  - The PoC app: store a post's cover image on the `public` disk, served with `Url`, and on S3 in a test.
- [x] **AOT.** The generator and runtime stay reflection-free. Add an AOT proof that writes, reads and serves a file on the `local` and `s3` drivers.
- [x] **Benchmarks.** Compare streaming a large download and storing an upload against plain ASP.NET Core (`Results.File` and `IFormFile.CopyToAsync`), plus S3 against the AWS SDK directly. Run on macOS on 2026-12-17 ([results](docs/evidence/m20-bench/macos/README.md)).

**Keep** when:
- every public method in the parity table behaves like Laravel's on the local and S3 drivers, backed by tests;
- no path escapes its disk root;
- downloads and uploads stream without buffering whole files, within the [comparison rules](#comparison-rules) against plain ASP.NET Core.

## M21 · Routing, controllers and API resources

Close the [routing](https://laravel.com/docs/12.x/routing), [controller](https://laravel.com/docs/12.x/controllers) and [API resource](https://laravel.com/docs/12.x/eloquent-resources) gaps. These are areas the parity report rates as Partial, and a Laravel developer meets them on the first day. Record Laravel's behaviour under `conformance/m21-laravel/` and test against it, as M11, M14 and M15 did.

- [x] **Fix the method handling.**
  - A HEAD request to a GET route answers like the GET, without a body. Today it returns 404.
  - A known path with the wrong method returns 405 with Laravel's `Allow` header. Today it returns 404.
  - OPTIONS answers with `Allow`, as Laravel's `RouteCollection` does.
- [x] **Routes.**
  - Optional parameters (`{id?}`) and `where` constraints: `whereNumber`, `whereAlpha`, `whereAlphaNumeric`, `whereUuid`, `whereUlid`, `whereIn`, and global patterns.
  - `Route.Fallback`, `Route.Redirect`, `Route.PermanentRedirect` and `Route.View`.
  - Model binding: custom keys (`{post:slug}`), scoped bindings, `WithTrashed`, the `Missing` callback, and enum binding.
  - `Can` on routes and groups.
- [x] **Controllers.**
  - `Route.Resource`, `ApiResource`, `Resources` and `ApiResources`, with `Only`, `Except`, `Names`, `Parameters`, nested and shallow resources, scoped resources, and `Missing`.
  - Singleton resources.
  - Single-action controllers (`Invoke`).
  - Controller middleware, as in Laravel's `HasMiddleware`.
  - The generator reports a resource action the controller lacks, and a route that clashes with another, as diagnostics.
- [x] **API Resources.**
  - `JsonResource` and `ResourceCollection`, with `When`, `WhenLoaded`, `WhenCounted`, `WhenNotNull`, `MergeWhen`, `Additional`, `With`, and `Wrap`/`WithoutWrapping`.
  - AOT-clean runtime JSON trees with source-generated System.Text.Json metadata. Resource-specific serializers are not generated.
  - Paginated collections add Laravel's `meta` and `links` once M23's paginator exists.
- [x] **Responses.** `Download`, `StreamDownload`, `Stream`, `EventStream` (server-sent events), `NoContent`, and Laravel's JSON options.
- [x] **Benchmarks.** Run on macOS on 2026-12-17 ([results](docs/evidence/m21-bench/macos/README.md)).
  - Route matching with 50 resources (350+ routes) and `Publishing.App` existing routes against `c1ccb00`: all pass (BDN 1.01–1.05×, 0 B; HTTP 98.2–100.0%, P99 0.960–1.060×).
  - `JsonResource` against a plain DTO: single/conditional HTTP pass (97.4–98.4%, P99 1.01–1.02×), 100-item collection misses (69.3%, P99 2.43×, +110.7 KB/req).

**Status (2026-12-17):** Benchmarks run; revise. Implemented, reviewed and benchmarked on macOS ([decision record](docs/decisions/2026-12-17-m21-routing.md#benchmarks-macos), [benchmarks](docs/evidence/m21-bench/macos/README.md), [parity table](docs/parity/routing.md)). Existing routes and 350-route matching pass every target; revise `JsonResource` 100-item collection throughput (69.3%) and P99 (2.43×) against a plain DTO.

**Keep** when:
- the differential against Laravel shows no undocumented differences;
- existing routes stay within the [comparison rules](#comparison-rules) against today's router.

## M22 · Artisan, configuration and task scheduling

Add Laravel's [configuration](https://laravel.com/docs/12.x/configuration), an [Artisan](https://laravel.com/docs/12.x/artisan)-style console and the [task scheduler](https://laravel.com/docs/12.x/scheduling). These areas are rated Minimal or None, and they depend on each other.

**Status:** implemented and reviewed: an independent review (7 major, 13 minor and 10 nit findings), a fix round and a recheck (2 more majors, 2 minors and a nit, fixed). Benchmarks are pending in the final benchmark round. The review history is in the [decision record](docs/decisions/2026-12-17-m22-console.md#review).

- [x] **Environment and configuration.**
  - `.env` loading with `vlucas/phpdotenv`'s rules: quoting, `${VAR}` interpolation, multiline values, comments, `export`, and real environment variables winning. Also `.env.{APP_ENV}`.
  - A config repository with dot-notation access over nested config files, `config:cache` and `config:clear`, and `App.Environment(...)`.
  - Test against a phpdotenv conformance corpus.
- [x] **The console.**
  - One Artisan entry point, in the app's own binary and under Native AOT.
  - Laravel's command signature syntax (`{user} {--queue=default}`), parsed by the generator.
  - Output helpers: `Info`, `Error`, `Table`, `Ask`, `Confirm` and progress bars. `Artisan.Call` from code.
  - Built-in commands: `list`, `help`, `about`, `env`, `key:generate`, `down` and `up` (maintenance mode with a secret bypass), `route:list` (replacing `--routes`, which stays as a deprecated alias of `route:list -vv`), and `config:*`.
  - The existing commands under it: `migrate*` and `db:seed` (with M23), `queue:*` (M16), `cache:*` (M13) and `storage:link` (M20).
  - `make:*` generators for controllers, requests, jobs, mail, notifications, policies and tests.
- [x] **The scheduler.**
  - Commands, queued jobs (M16) and closures, scheduled with cron expressions and Laravel's frequency helpers, including time zones.
  - `WithoutOverlapping` and `OnOneServer` on M13's locks, `RunInBackground`, `EvenInMaintenanceMode`, `Between`, `When` and `Skip`, before and after hooks, and output to a file.
  - The `schedule:run`, `schedule:work`, `schedule:list` and `schedule:test` commands.
  - Next run times match Laravel's (`dragonmantank/cron-expression`) for a corpus of expressions.
  - `OnOneServer` is tested with two real runner processes.
- [x] **Benchmarks.** Startup time with `.env` and config loading, and the scheduler's overhead per tick ([Linux](docs/evidence/m22-bench/linux/README.md)).

**Keep** when:
- the dotenv and cron corpora match Laravel;
- a task marked `OnOneServer` never runs twice;
- the console works in the AOT binary.

## M23 · Database developer experience on EF Core

M3 kept EF Core as the ORM, and an Eloquent clone stays out of scope. Add the [Laravel database conveniences](https://laravel.com/docs/12.x/pagination) that EF Core apps miss most.

- [x] **Pagination.**
  - `Paginate`, `SimplePaginate` and `CursorPaginate` on `IQueryable`.
  - The JSON shape is identical to Laravel's: `current_page`, `data`, `links`, `meta` and the rest.
  - `WithQueryString`, `Appends`, `Fragment` and `OnEachSide`.
  - Laravel's Tailwind and Bootstrap `links()` views, ported to the Blade dialect, with the same HTML.
  - Inertia props and the `meta`/`links` of M21's paginated API resource collections.
  - No more queries than Laravel runs: one count plus one page query.
- [x] **Model conveniences.**
  - `FindOrFail` and `FirstOrFail`, returning a 404 as Laravel's `ModelNotFoundException` does.
  - Soft deletes through EF global query filters: `WithTrashed`, `OnlyTrashed`, `Restore` and `ForceDelete`, plus `WithTrashed` route binding (M21).
  - Automatic timestamps, and global scopes through query filters.
  - `DB.Transaction` with retry attempts on deadlock, as Laravel's `attempts` argument does.
  - `Prunable` and `MassPrunable` with `model:prune`.
- [x] **Migrations and seeding through the console (M22).**
  - `migrate`, `migrate:rollback`, `migrate:fresh`, `migrate:status` and `migrate:install`, over EF Core migrations.
  - `db:seed` with M19's seeders.
- [x] **Benchmarks.** `Paginate` against hand-written `Skip`/`Take` plus `Count` ([Linux](docs/evidence/m23-bench/linux/README.md)).

**Review.** An independent review found five majors and several minors; a fix round closed them, and a recheck confirmed the fixes and found two more majors (a retry lost many-to-many changes; a soft delete let EF Core's tracked cascade delete loaded children). A second fix round closed those, each with a test that fails on the tree before it ([decision](docs/decisions/2026-12-18-m23-database.md#review-history)).

**Keep** when:
- the pagination JSON and link HTML match Laravel for a recorded corpus;
- the helpers add no queries beyond Laravel's;
- the helpers stay within the [comparison rules](#comparison-rules) against hand-written EF Core.

## M24 · HTTP client, gates, encryption and error handling

**Status:** benchmarks run; revise (gate checks pass at 97.7–99.5% / +0 B/req; HTTP client misses at 22.1–25.3% / +21.2–24.4 KB/req due to `ReadBodyAsync` 16 KB buffer + eager `PendingRequest` allocations — [Linux evidence](docs/evidence/m24-bench/linux/README.md), [decision](docs/decisions/2026-12-18-m24-http-gates-crypt-errors.md)).

Close four smaller gaps together.

- [x] **HTTP client.**
  - Laravel's [`Http`](https://laravel.com/docs/12.x/http-client) API: `WithHeaders`, `WithToken`, `AsForm`, `Attach`, `Timeout`, `Retry` (with times, sleep and a when callback), `Throw`, `Pool`, and named clients with a base URL.
  - Response helpers: `Json`, `Successful`, `Failed` and `Collect`.
  - Built on `HttpClient`, AOT-clean.
  - `Http.Fake` with URL patterns and sequences, `AssertSent`, `AssertNothingSent` and `PreventStrayRequests`, in M19's testing helpers.
  - Unblocks `Attachment.FromUrl` in M18's mail.
- [x] **Authorization gates.**
  - `Gate.Define`, `Allows`, `Denies`, `Check`, `Any`, `None` and `Authorize`, with `Before` and `After` hooks.
  - Abilities that are not tied to a resource, guest users, and `Response.Allow`, `Deny`, `DenyWithStatus` and `DenyAsNotFound`.
  - Gates work through `@can`, the `can` middleware and form request `Authorize`, beside M4's policies.
- [x] **Encryption.**
  - `Crypt.EncryptString`, `DecryptString`, `Encrypt` and `Decrypt` in Laravel's payload format (AES-256-CBC with an HMAC, or GCM), readable both ways with PHP.
  - Key rotation with `APP_PREVIOUS_KEYS`.
  - Encrypted EF value converters, matching Laravel's `encrypted` casts.
- [x] **Error handling.**
  - An exception handler registry like Laravel's `withExceptions`: `Report`, `Render`, `DontReport`, `Throttle` and `Context`.
  - The `Abort`, `AbortIf`, `Report` and `Rescue` helpers, and per-status error views (`errors/404`).
  - A debug error page when `APP_DEBUG` is on.
  - Blade's `e()` writes `&#039;` as Laravel does. Today it writes `&#39;`.
- [x] **Benchmarks.** The HTTP client against plain `HttpClient`, and the gate check cost on a request ([Linux](docs/evidence/m24-bench/linux/README.md)).

**Keep** when:
- `Crypt` payloads decrypt both ways with PHP;
- the `Http` fake asserts what Laravel's asserts;
- gates and policies give the same answers as Laravel for a shared set of cases.

## M25 · Finish the request layer

Close the small request-layer gaps that Laravel developers meet every day. The parity report rates these areas as High or Partial, with gaps it lists.

**Status:** **Kept** (Linux benchmarks 2026-12-20, [evidence](docs/evidence/m25-bench/linux/README.md); [decision](docs/decisions/2026-12-18-m25-request-layer.md)).

- [x] **Middleware.**
  - Aliases and string parameters (`throttle:60,1`, `can:update,post`, `can:move,post,folder` with every parameter passed as Laravel passes it, at most two), and Laravel's middleware groups and priority; `WithoutMiddleware<T>()` removes named and framework middleware too.
  - Laravel's built-in middleware: `TrimStrings`, `ConvertEmptyStringsToNull`, `TrustProxies` (with `X-Forwarded-Prefix` from a trusted proxy, applied to one request root, never to routing), `TrustHosts`, `ValidatePostSize` (the server's limit, never changed), `SetCacheHeaders`, `HandlePrecognitiveRequests` (M15) and `EnsureFrontendRequestsAreStateful` (M17), each with Laravel's options.
  - CORS configured as in Laravel's `config/cors.php`, compared against Laravel's `HandleCors`, on error responses too.
- [x] **Sessions.**
  - Redis and file stores beside the cookie and cache stores.
  - Non-string session values, with Laravel's flash and `reflash`/`keep` semantics.
- [x] **Vite.** Proxy the HMR WebSocket in development (`local` and `development` only), so hot reload works through the LaraNet dev server.
- [x] **Logging.**
  - `Log.WithContext`, `Log.ShareContext` and Laravel's `Context`, whose data follows a request into queued jobs (M16) and broadcasts (M12).
  - A documented mapping from Laravel's `config/logging.php` channels and stacks to `Microsoft.Extensions.Logging` providers.
- [x] **Benchmarks.** The cost of the default middleware stack on a request, against today's ([Linux](docs/evidence/m25-bench/linux/README.md)).

**Keep** when:
- each middleware matches Laravel on a recorded corpus;
- `Context` reaches queued jobs;
- the default stack stays within the [comparison rules](#comparison-rules).

## M26 · Helpers: Str, Arr, collections and friends

The parity report rates collections, helpers and `Str` as Minimal. Laravel code uses them constantly, so ported apps feel foreign without them.

- [x] **`Str`.** The static methods and the fluent `Str.Of(...)` builder, following Laravel 12's method list:
  - `Slug`, `Snake`, `Camel`, `Studly`, `Title`, `Headline`, `Plural` and `Singular` (shared with M14's pluralizer), `Limit`, `Words`, `Mask`, `Random`, `Uuid`, `Ulid`, `Is`, `Contains`, `Between`, `Before` and `After`, `Replace*`, `Markdown` and more.
  - Test against a conformance corpus recorded from PHP.
- [x] **`Arr`.** Dot-notation `Get`, `Set`, `Has`, `Forget`, `Dot` and `Undot`, plus `Only`, `Except`, `Pluck`, `Wrap`, `Flatten` and the rest.
- [x] **`Collection` and `LazyCollection`.**
  - Laravel's method names on top of LINQ: `Map`, `Filter`, `Reduce`, `Pluck`, `KeyBy`, `GroupBy`, `Chunk`, `Sole`, `FirstOrFail`, `Partition`, `Pipe`, `When` and `Unless`, and higher-order messages where C# allows.
  - Document where LINQ is already the better answer.
- [x] **Newer Laravel helpers:**
  - `Pipeline`;
  - `Process`, with `Process.Fake`;
  - `Concurrency`;
  - `Lottery`;
  - `Sleep`, with `Sleep.Fake`;
  - `Benchmark`;
  - `Number`, completed beside M14's.
- [x] **AOT.** Everything stays reflection-free.
- [x] **Benchmarks.** `Collection` against plain LINQ for common chains, and `Str` against hand-written equivalents ([Linux](docs/evidence/m26-bench/linux/README.md)).

**Keep** when:
- the PHP corpus matches, apart from documented differences;
- `Collection` overhead against LINQ stays within the [comparison rules](#comparison-rules), or is documented with a reason.

## M27 · Starter kit and the "feels at home" test

The roadmap's real question is whether a Laravel developer can be productive in LaraNet. After M15–M26 the features exist; this milestone tests the experience with real people.

- [x] **Starter kit.**
  - A starter kit that mirrors Laravel 12's Vue starter kit: login, registration, password reset, email verification (M17 phase 2), profile settings and a dashboard, on Inertia (M11) with Vite (M10).
  - Generated by one command, as `laravel new` does, through `dotnet new` or the M22 console.
  - Ships with tests written with M19's helpers.
- [x] **Getting-started guide.** A guide written for Laravel developers: the concepts that map one to one, the ones that differ (EF Core instead of Eloquent, dependency injection instead of facades, build-time checks), and a "Laravel to LaraNet" cheat sheet.
- [ ] **Usability test.** *(Kit prepared under `docs/usability/`; owner runs with real participants.)*
  - One or two Laravel developers who have not used LaraNet build a small feature from a written brief: a model, a form with validation, a queued mail and a policy.
  - Record where they got stuck, the time each step took, and the questions they asked. Compare with the same brief in Laravel.
- [x] **Fix the top friction points** found in the self-walkthrough, and schedule the rest with owners in `docs/usability/friction-list.md`.

**Keep** when:
- the participants finish the brief without help on framework internals;
- their time is within a margin of Laravel's, agreed before the test;
- the friction list has an owner for every item.

## M28–M33 · First-party packages

Once the foundation (M15–M27) holds and the M8 pilot has run, add Laravel's first-party packages in this order (owner decision, 15 December 2026). Each gets a full plan, with its own parity table, review and benchmarks, when its turn comes. These are sketches.

1. **M28 · Telescope and Pulse.**
   - **Telescope (Phase A — implemented, recording-overhead benchmark scheduled for the next quiet round):** `LaraNet.Telescope` mirroring `laravel/telescope` `v5.20.0` (18 watchers, PostgreSQL/SQLite storage, bounded off-request-path buffer, pre-storage secret scrubbing, `viewTelescope` gate, 8 Artisan commands, embedded Inertia v3 + Vue 3 dashboard with zero CDN and sandboxed mail preview iframe, Native AOT proof, Playwright XSS suite; [decision](docs/decisions/2026-12-20-m28-telescope.md), [parity table](docs/parity/telescope.md)).
   - **Pulse (Phase B — implemented, recording-overhead benchmark scheduled for the next quiet round):** `LaraNet.Pulse` (+ optional `LaraNet.Pulse.Redis`) mirroring `laravel/pulse` `v1.12.0` (10 recorders, 3-table PostgreSQL/SQLite bucketed storage across 4 periods, optional Redis Stream ingest, bounded off-request-path buffer with drop counter, pre-storage URL/SQL scrubbing, `viewPulse` gate, 6 Artisan commands, embedded Inertia v3 + Vue 3 dashboard with 9 built-in cards + custom cards and zero CDN, Native AOT proof, Playwright XSS suite; [decision](docs/decisions/2026-12-20-m28-pulse.md), [parity table](docs/parity/pulse.md)).
   - Both are Inertia (M11) dashboards, behind a gate (M24), off by default in production.
   - The benchmark is the recording overhead on the request path (scheduled).
2. **M29 · Pennant.** Feature flags: `Feature.Define`, `Active`, `Value`, rich values, scopes (user, team or any type), the database and array drivers, `@feature` in Blade, middleware, eager loading, purging, and `Feature.Fake` in M19's testing helpers.
3. **M30 · Scout.** Full-text search over EF models:
   - `Searchable` models, synced through EF model events (M16), queued indexing, and `Search(...)` with `Where`, `WhereIn` and pagination (M23).
   - The database (PostgreSQL full-text), collection, Meilisearch and Typesense drivers. Algolia only if it is cheap.
4. **M31 · Passport.** A full OAuth2 server on M17's guards:
   - the authorization code flow with PKCE, client credentials, the device code flow, refresh tokens, scopes, token revocation and pruning;
   - personal access clients, the consent screen, and `Passport.ActingAs` in M19;
   - an evaluation of OpenIddict as the engine against a port of `league/oauth2-server`, recorded in the decision record.
5. **M32 · Horizon.** A dashboard and supervisor for M16's Redis queues:
   - supervisors with `balance` (`simple`, `auto`) and min/max processes from config;
   - metrics: throughput, runtime and wait time; tags; failed-job views with retry; silenced jobs; notifications when wait time runs long;
   - `horizon`, `horizon:pause`, `horizon:continue` and `horizon:terminate` commands (M22).
6. **M33 · Socialite.** OAuth login with external providers: Google, GitHub, Microsoft, Apple, GitLab, Facebook, X and LinkedIn. It includes `Redirect`/`User`, scopes, stateless mode, refreshing tokens and a provider extension point. Built on M24's HTTP client, signing in through M17.

## Comparison rules

The original plan allowed a 10–20% throughput gap and less than 1 KB of extra allocation for a simple request. The following are **proposed working thresholds**. Agree on changes before collecting a new run.

| Measure | How to decide |
|---|---|
| Correctness | Require matching payloads, headers and side effects. Count expected 4xx cases separately. Any data loss or cross-request leak blocks progress. |
| Throughput | For each matched workload, take the median of the paired LaraNet/reference ratios. Aim for ≥90%. Investigate 80–90%. Reconsider the design below 80% after a controlled retest. |
| Tail latency | Aim for median paired P99 ≤1.10× the reference at the same load. Inspect individual runs and GC pauses before accepting a noisy result. |
| Allocations | Keep health overhead below 1,024 B/request. For unchanged user controls investigate any increase over the paired baseline above 128 B/request. For database workloads profile if overhead exceeds 10% or 512 B/request. |
| Developer experience | Compare the same feature and tests. Record setup steps removed, new concepts introduced and debugging work. Include one example of a change that became harder. |

Use at least three paired Release runs per workload on the same machine. Compare like-for-like work, including SQL and response shape. Track each endpoint separately. Use the existing kernel microbenchmarks to isolate causes. Use HTTP results for the application decision.

**Continue** when required checks pass. **Revise** when a result misses a target or the evidence is inconclusive. Change one thing and repeat. **Pivot or defer** the feature if the same issue survives a focused retest. Keep the last working implementation available.

## Decision record

Copy this block into a dated Markdown file under `docs/decisions/` for each milestone. Link the raw results and update the status table above.

```markdown
# M_ · Decision title
- Date and revision
- Question and alternative tested
- Pass criteria agreed before the run
- Environment, commands and evidence links
- Results by scenario, including range across runs
- Correctness and failure cases
- Example of developer effort saved or added
- Decision — continue / revise / pivot / defer
- What would change the decision
- Next smallest experiment
```
