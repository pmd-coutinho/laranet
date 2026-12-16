# LaraNet feasibility roadmap

**Next — finish the Laravel gaps in flight ([M15–M19](#m15--validation-rules-with-laravel-parity)): M18 mail and notifications, then M17 phase 2 and M19's mail fakes. The benchmark backlog was cut short so implementation can resume: the M11 benchmarks are done (kept), M12's are partly done, and the rest (M12's remainder, M13–M18) is deferred to one batch before the [M8 pilot](#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting). Then [reorganize the repository and its documentation](#r1--repository-layout-and-documentation) (R1) while no worker is in flight. After that: [file storage](#m20--file-storage-with-laravel-parity) (M20), [routing and API resources](#m21--routing-controllers-and-api-resources) (M21), [Artisan, configuration and scheduling](#m22--artisan-configuration-and-task-scheduling) (M22), [database developer experience](#m23--database-developer-experience-on-ef-core) (M23), [HTTP client, gates, encryption and error handling](#m24--http-client-gates-encryption-and-error-handling) (M24), [the request layer](#m25--finish-the-request-layer) (M25), [helpers](#m26--helpers-str-arr-collections-and-friends) (M26), and [a starter kit with a usability test](#m27--starter-kit-and-the-feels-at-home-test) (M27).** The [M8 pilot](#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting) waits until after M27, so it runs on the full stack. After M8 come Laravel's [first-party packages](#m28m33--first-party-packages), in the owner's order: Telescope and Pulse, Pennant, Scout, Passport, Horizon, Socialite. Browser support is in [M9–M12](#m9--browser-foundations): M9 and M10 are kept, full Inertia v3 with Vue (M11) is kept, and broadcasting with Inertia live props (M12) is implemented, with its benchmarks partly run. [Caching](#m13--caching-with-laravel-parity) (M13) and [localization](#m14--localization-with-laravel-parity) (M14) are implemented with Laravel parity. Benchmarks for M13 and M14 are deferred to the batch before the M8 pilot. The [parity report](docs/parity/overview.md) rates every Laravel area against LaraNet and ranks the biggest gaps. It can proceed alongside the pilot, which covers only the JSON API. M7 chose raw Kestrel, with the ASP.NET Core hosting adapter kept as an opt-in alternative ([decision](docs/decisions/2026-12-14-m7-pilot.md)). Build one small publishing API and evolve it through the milestones. A developer creates a draft, edits it, publishes it and sends one notification. Each step should leave a working application and enough evidence to decide what to keep.

## Where we are

The [M1 retest](docs/decisions/2026-12-13-m1-persistent-posts.md#retest-results) passed all 27 paired comparisons. Median throughput ranged from 97.5% to 104.5% of Minimal API. The highest median P99 ratio was 1.06×. Post lookup hits added 155–209 B/request across the three load levels, while misses and creates allocated less. Keep the [original in-memory controls](BENCHMARK_REPORT.md#62-phase-2-sustained-load-benchmark-phase-1-vs-phase-2-vs-minimal-api) separate from the database comparisons.

The [M2 JSON follow-up](docs/decisions/2026-12-13-m2-form-requests.md#json-allocation-follow-up) restored user creation to 1,112 B/request and reduced the truncated JSON case from 4,416 to 272 B/request. All measured rejections executed zero SQL commands. Valid drafts added 265–283 B/request over Minimal API. Track the 16-worker draft P99 (1.091× against a 1.10× target) and Gen2 collections under sustained load.

The [M3 balanced retest](docs/decisions/2026-12-13-m3-data-access.md#independent-review-and-balanced-retest) supports keeping the optional EF Core helpers. Across eight database workloads, median throughput was 98.6–100.95% of direct EF and the highest median P99 ratio was 1.038×. Publishing at 16 workers added 522 B/request (1.2%), triggering an isolated allocation check. Keep direct EF Core as the default. The [three-way M3 comparison](docs/decisions/2026-12-13-m3-data-access.md#comparison-with-minimal-api) added Minimal API as the reference. Direct EF passed all eight scenarios. The helpers passed seven, with 32-worker publish P99 at 1.143× Minimal API. All median allocation deltas were below 512 B/request. A [longer, interleaved retest](docs/decisions/2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers) put the helper's median publish P99 at 1.030× Minimal API on btrfs and 1.001× on tmpfs, with throughput above 95% and allocations below 512 B/request. The earlier miss was an order effect. The transaction helper is now an acceptable option for publishing. Direct EF remains the default. On btrfs, publish P99 mostly measures commit latency.

The [M4 access-policy evaluation](docs/decisions/2026-12-14-m4-access-policies.md) passed all 72 Release tests (including 120-request interleaved keep-alive isolation checks with async yields, exceptions, and deterministic mid-flight cancellations) and all 11 paired Release workloads against Minimal API. Median throughput ranged from 97.22% to 104.31%, median P99 ratios were 0.861×–1.038×, and LaraNet allocated 237.5–494.5 B/request less than Minimal API on policy routes with zero unexpected errors, zero pool waits, zero Gen2 on DB runs, and unchanged in-memory controls (`360 / 688 / 1,112 B/req`).

The [original M5 publish-and-notify evaluation](docs/decisions/2026-12-14-m5-publish-notify.md) passed its HTTP checks but most deliveries finished after traffic stopped. The [review retest](docs/evidence/m5-review/summary.md) covered the edit/publish race, cancellation and lease recovery. All 95 Release tests passed. Median additional drain time fell from 28.4 to 2.9 seconds at 16 workers and from 36.1 to 9.0 seconds at 32 workers. All measured publishes drained without duplicate deliveries. The first four 32-worker pairs missed the publish P99 target at 1.103×. The six-pair median was 1.019×. The [backlog follow-up](docs/evidence/m5-backlog/summary.md) reduced the median outstanding count to 14 across three eight-second runs at 32 workers. In a 30-second run, 35 of 211,492 events remained at cutoff and drained in 98 ms. Recheck tail latency and backlog in M7 with a realistic receiver.

The [M6 second application](docs/decisions/2026-12-14-m6-second-application.md) was built from local packages by developers who followed only the README, with no framework edits. In round 1 a mismatched route parameter built and started, then failed at runtime. It now stops at build (LN004/LN005) or at startup with the fix in the message. The `laranet-api` template and the 0.2 API cut handwritten setup from 7 steps to 4. Time to a passing contract went from 1.8 to 1.5 minutes; the Minimal API twin took 5.1. An adversarial review found three major issues (generated types shadowing across assemblies, a stale package cache, LN005 false positives), all fixed. Across six pairs, the issue tracker's median throughput was 106–133% of Minimal API, with the highest median P99 at 1.073×. A trimmed publish passes the contract. A [Native AOT publish](docs/decisions/2026-12-14-native-aot.md) of the issue tracker also passes it with zero warnings and starts in 16 ms. The publishing app needs an EF Core compiled model first. M6.1 starts with injecting the current user and a policy helper.

The [M6.1 developer-experience changes](docs/decisions/2026-12-14-m6.1-developer-experience.md) are kept:

- `[CurrentUser]` injects the authenticated user and fails closed with 401.
- `[Can<User>("update", nameof(issue))]` declares a resource policy and reuses cached denial responses.
- `RegisterControllers` registers binders and policies by convention, and explicit registrations override it.

The changes remove each write action's user lookup and policy mapping in both applications. The publishing API's draft edit shrank from 43 to 20 lines, and the issue tracker's registrations from 3 to 1. A fresh developer on 0.3 passed the contract in 1.0 minute, with no build errors. An adversarial review found 3 major issues, including a `[Can]` with a null ability that silently skipped authorization, all fixed. A route that needs a user but runs no middleware now fails at startup.

Benchmarks: the issue tracker's median throughput was 111.7–141.7% of Minimal API and the policy routes' 99.3–104.8%, with the highest median P99 at 1.033×. SQL per request was unchanged, and denials allocate 176 B/request less. After round 3, the 401 is defined once (`AddAuthenticationChallenge`, `request.Unauthenticated()`), and validated form fields are declared non-nullable. Typed query-string binding remains open.

The [M6.2 changes](docs/decisions/2026-12-14-m6.2-developer-experience.md) are kept:

- `[FromQuery]` binds a typed, validated query object, so no action parses `Request` for its query string.
- A non-nullable member of an `IFormRequest` body or query object is never `null` in the action. A missing one is a 422 that names the field, in the same response as `Validate()`'s errors.
- `dotnet run -- --routes` lists each route's middleware, user check, `[Can]` checks, binders and services, with the registered class and lifetime. A failed startup check prints a clean error, names any class the convention skipped, and exits with code 1.

A fresh developer on 0.4 passed the contract on the first run in 0.9 minutes, with no build errors, and wrote the list endpoint without parsing `Request`. An adversarial review found 2 major issues (ways around the null guarantee); all 18 findings and the verification pass's 8 follow-ups are fixed. Benchmarks: the issue tracker's median throughput was 110.3–130.1% of Minimal API and the policy routes' 97.1–105.1%, with the highest median P99 at 1.056×. Form paths allocate exactly what they did in M6.1, after a +328 B/request regression on invalid creates, found in the first run, was fixed. SQL per request is unchanged.

The [M6.2 correction pass](docs/decisions/2026-12-14-m62-correction.md) restricted query binding to public setters, checked required values after validation, fixed JSON override handling and made packaging portable. Six issue pairs and six policy pairs passed. Strict query binding is now **supported** for its documented scalar contract, after a [second strict consumer](docs/decisions/2026-12-14-query-binding-second-consumer.md) passed. The publishing API keeps its lenient parsing.

The [M7 pilot decision](docs/decisions/2026-12-14-m7-pilot.md) compared raw Kestrel, an ASP.NET Core adapter running the same kernel and controllers, and Minimal API. In the 90-second paired retest both LaraNet hosts passed. The highest median P99 ratios were 0.962× for raw (publish) and 1.079× for the adapter (rejected drafts), with throughput at parity at about 694 requests/s. Raw Kestrel passed a 30-minute endurance and restart run on the M1 Pro. The adapter passed one on a Linux machine next to a raw control on the same machine. That machine's database held both to about a fifth of the offered rate. Neither host showed retained-memory or connection growth, and each recovered its interrupted delivery once after restart. The adapter costs about 0.8–1.1 KB/request and 0.3–0.4 MB of retained heap more than raw. In return the Generic Host owns signals, worker lifecycle, logging and configuration. The pilot uses raw Kestrel, the only host with a complete full-rate endurance run, and LaraNet keeps owning that lifecycle work. The adapter stays available with `--aspnet-host`.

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
| M8 · Pilot run | Does owning hosting stay cheap with real traffic and a real provider? | On hold until after M27, so it runs on the full stack (owner decision, 15 December 2026). Thresholds to agree ([plan](#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting)) |
| M9 · Browser foundations | Can LaraNet serve a browser safely: forms, sessions, CSRF, redirects, cookie login? | Kept: publishing API unchanged within the comparison rules, no extra allocation on API routes after a fix ([decision](docs/decisions/2026-12-14-m9-browser-foundations.md#2026-12-15--benchmarks)) |
| M10 · Blade-style views | Is a source-generated Blade dialect worth it compared with Razor? | Kept: the same pages meet the comparison rules against Razor Pages, build errors point at the template, and the dev loop matches Razor's ([decision](docs/decisions/2026-12-14-m10-blade-views.md#2026-12-15--benchmark-against-razor-pages)) |
| M11 · Inertia v3 | Can LaraNet pass the full Inertia v3 protocol with Vue? | Kept: the JSON API's benchmarks are unchanged ([decision](docs/decisions/2026-12-15-m11-inertia.md), [benchmarks](docs/evidence/m11-bench/README.md)) |
| M12 · Broadcasting and live props | Can LaraNet broadcast like Laravel (Reverb protocol, Echo clients) and push Inertia live props? | Benchmarks run; revise: memory per connection is 1.5–1.7× Reverb settled and 2.4× under broadcast (and keeps rising with Server GC: uncollected gen0, not a leak), while P50/P99 latency is 0.44×/0.58× Reverb's (macOS, 10-minute soak). The JSON API has 2 paired runs (Linux) ([decision](docs/decisions/2026-12-15-m12-broadcasting.md#2026-12-16--benchmarks-macos), [benchmarks](docs/evidence/m12-bench/macos/README.md), [protocol](docs/broadcasting/protocol.md), [parity table](docs/broadcasting/parity.md)) |
| M13 · Caching | Can LaraNet match Laravel's cache API, stores, locks and rate limiting? | Implemented, benchmarks deferred to a batch before the M8 pilot ([decision](docs/decisions/2026-12-15-m13-cache.md), [parity table](docs/cache/parity.md)) |
| M14 · Localization | Can LaraNet match Laravel's translations, pluralization and locale formatting? | Implemented, benchmarks deferred to a batch before the M8 pilot ([decision](docs/decisions/2026-12-15-m14-localization.md), [parity table](docs/localization/parity.md)) |
| M15 · Validation rules | Can LaraNet run Laravel's validation rules, checked at build time? | Implemented, benchmarks deferred to a batch before the M8 pilot ([decision](docs/decisions/2026-12-15-m15-validation.md), [parity table](docs/validation/parity.md)) |
| M16 · Queues, jobs and events | Can LaraNet offer Laravel's durable queues, jobs, batches and events? | Implemented, benchmarks deferred to a batch before the M8 pilot ([decision](docs/decisions/2026-12-15-m16-queues.md), [parity table](docs/queue/parity.md)) |
| M17 · Authentication | Can LaraNet match Laravel's guards, hashing, remember-me and API tokens? | Implemented (phases 1 and 2), benchmarks deferred to a batch before the M8 pilot. Phase 2 (password reset, email verification, Breeze-style pages) reviewed and fixed ([decision](docs/decisions/2026-12-15-m17-auth.md), [parity table](docs/auth/parity.md)) |
| M18 · Mail and notifications | Can LaraNet send Laravel-style mail and notifications? | Implemented, benchmarks deferred to a batch before the M8 pilot ([decision](docs/decisions/2026-12-15-m18-mail.md), [parity table](docs/mail/parity.md)) |
| M19 · Testing helpers and factories | Can app tests read like Laravel feature tests? | Phase 1, phase 2a (Event/Queue/Bus fakes) and phase 2b (Mail/Notification fakes) implemented; no benchmarks: its plan has no benchmark item, as test helpers do not run in production ([decision](docs/decisions/2026-12-15-m19-testing.md), [plan](#m19--testing-helpers-and-factories)) |
| R1 · Repository layout and documentation | Is the repository laid out and documented like a framework someone else could pick up? | Planned, before M20 ([plan](#r1--repository-layout-and-documentation)) |
| M20 · File storage | Can LaraNet match Laravel's `Storage` disks (local, public, S3), uploads, URLs and fakes? | Planned, after R1 ([plan](#m20--file-storage-with-laravel-parity)) |
| M21 · Routing, controllers and API resources | Does LaraNet route like Laravel: resource routes, 405/HEAD/OPTIONS, fallback, API Resources? | Planned, after M20 ([plan](#m21--routing-controllers-and-api-resources)) |
| M22 · Artisan, configuration and scheduling | Can LaraNet match Laravel's `.env` and config, the Artisan console and the task scheduler? | Planned, after M21 ([plan](#m22--artisan-configuration-and-task-scheduling)) |
| M23 · Database developer experience | Can EF Core apps get Laravel's pagination, soft deletes, `findOrFail` and migration commands? | Planned, after M22 ([plan](#m23--database-developer-experience-on-ef-core)) |
| M24 · HTTP client, gates, encryption, errors | Can LaraNet match Laravel's `Http` client and fake, Gates, `Crypt` and exception handler? | Planned, after M23 ([plan](#m24--http-client-gates-encryption-and-error-handling)) |
| M25 · Request layer | Do middleware, sessions, CORS, Vite HMR and logging context behave like Laravel's? | Planned, after M24 ([plan](#m25--finish-the-request-layer)) |
| M26 · Helpers | Can Laravel code that leans on `Str`, `Arr`, `Collection`, `Pipeline` and `Process` port naturally? | Planned, after M25 ([plan](#m26--helpers-str-arr-collections-and-friends)) |
| M27 · Starter kit and usability test | Can a Laravel developer start a LaraNet app and build a feature without getting stuck? | Planned, after M26 ([plan](#m27--starter-kit-and-the-feels-at-home-test)) |
| M28–M33 · First-party packages | Can LaraNet offer Telescope, Pulse, Pennant, Scout, Passport, Horizon and Socialite? | Sketched, after M8 ([plan](#m28m33--first-party-packages)) |

Update each status with a link to a [decision record](#decision-record) when the evidence is in. M3 is optional. M4 onward can use plain EF Core even if the data API experiment stops.

## M0 · Establish a repeatable HTTP baseline

- [x] Keep the existing health, user read and three-middleware create scenarios unchanged as controls. Run the [Release tests and HTTP comparison](README.md#run-benchmarks) three times. Save the raw tables and identify the revision, machine, SDK, GC mode, worker count and durations.
- [x] Record the median and range for each scenario. Alternate host order with `--reverse-order` before interpreting a small lead as significant.

**Pass** when response checks pass, every run has zero unexpected errors and the controls meet the [comparison rules](#comparison-rules). If results change direction with run order, report parity or uncertainty. Investigate noise before optimizing further.

## M1 · Persist posts with real async I/O

Start with PostgreSQL and EF Core as the proposed reference stack. Keep database dependencies in the sample or a shared benchmark project. Keep the existing in-memory scenarios available.

- [x] Add a migration, a repeatable seed and a unique slug. Give both hosts the same schema, provider, indexes, connection limits, data-access code and JSON contract.
- [x] Use the [same post binder](src/PoC.App/App/Services/PostRouteModelBinder.cs) with an in-memory or PostgreSQL store. Add a matching Minimal API lookup. A hit returns 200 and a miss returns 404.
- [x] Add a draft creation endpoint. Verify 201, read the post back in a fresh scope and test two simultaneous creates for one slug. Expect one row, one success and one conflict.
- [x] Extend the [runner](benchmarks/LaraNet.LoadRunner/Program.cs) with separate database scenarios. Generate unique write inputs, reset data between hosts and test below and near connection-pool capacity. Cancel an in-flight lookup and check that later requests can acquire connections.
- [x] Repeat the paired runs with corrected queue timing. Record DB 1 allocation deltas, DB 2 P99 at 16 and 32 workers and all three saturation results.

**Pass** when both hosts produce the same outcomes, each lookup issues one query, cancellation releases the scope and the matched scenarios meet the comparison rules. If the pool saturates, repeat below saturation and inspect SQL, pool wait and application time separately. A database bottleneck can hide framework overhead.

## M2 · Validate and render errors consistently

- [x] Introduce one typed form request for draft creation. Require a title and valid slug. Centralize field errors and map malformed JSON to 400, invalid fields to 422 and duplicate slugs to 409.
- [x] Exercise the generated dispatcher over HTTP. Test empty, malformed, invalid, valid and conflicting bodies. Confirm an unexpected exception produces a generic 500 and a correlated server log.
- [x] Implement the same validation rules in the baseline. Compare valid and invalid requests separately.

**Pass** when malformed and invalid input never reaches the write path, concurrent conflicts remain correct and controllers contain no repeated parsing or error formatting. If a normal typed validator is enough, keep that simpler API.

## M3 · Decide how much of Eloquent to build

**Default decision — use EF Core directly.** Keep route model binding independent through [IRouteModelBinder](src/LaraNet.Core/Routing/IRouteModelBinder.cs). A controller receiving a bound post already gets part of the Laravel experience without needing a custom ORM.

Try one optional data package against three tasks. Build each task first in ordinary EF Core and then through a small LaraNet API.

| Task | Convenience to test | Evidence to collect |
|---|---|---|
| Find a published post by slug | Reusable query scopes and find-or-fail | One lookup, equivalent SQL, same 404 behavior |
| Page through posts with author names | Projection and pagination helpers | Stable ordering, query count stays constant as page size grows |
| Publish and record an event | Explicit transaction around both writes | Both persist or both roll back under an injected failure |

Start with typed query extensions and scoped dependencies. Leave SQL translation, change tracking, connections, migrations and transactions with the provider. Keep direct access to the underlying query for unusual cases. Avoid a static current database, hidden queries during serialization and a generic repository for every entity.

**Keep the package** if at least two tasks remove repeated application code, all three preserve correctness and query counts, and the adapter passes the comparison rules against direct EF Core within LaraNet. Count handwritten code, files touched and steps to diagnose a broken query. Otherwise retain only the useful helpers.

**Reopen the custom ORM question** only after documenting a recurring limitation in two real features. Reproduce it with direct EF Core, try a targeted SQL implementation, and show why neither meets the requirement. Prototype only the missing capability. Require a separate maintenance decision before owning a query translator, migrations or change tracking. A failed adapter experiment is a valid outcome for M3.

## M4 · Enforce ownership and policies

- [x] Add an authenticated author and a policy for editing drafts. Cover anonymous, owner, other author and missing post. Define which denied cases return 403 or 404.
- [x] Interleave requests from different users over reused connections. Include async suspension, exceptions and cancellation. Check request items, correlation IDs, headers and scoped services.

**Pass** when every permission case matches the contract, denied requests perform zero writes and no state crosses requests. Any isolation failure blocks the pilot. Disable the affected reuse optimization until a regression test passes.

## M5 · Publish and notify

- [x] Save the publication and a pending notification in the same transaction. Process the notification in a separate worker scope with a stable event ID.
- [x] Simulate rollback, worker restart, duplicate delivery and failure after sending but before acknowledgement. Use a test receiver that records event IDs and deduplicates effects.

**Pass** when rolled-back posts never notify, committed notifications survive restart, retries produce one visible effect per event and exhausted retries are inspectable. If existing worker tooling handles the job, keep LaraNet's contribution to conventions and integration.

The reliable delivery M5 proved (leases, retries, failed status, deduplication) lives in the sample app, in `PoC.Data/PublicationNotificationWorker.cs`, as app-specific SQL. LaraNet itself only registers hosted services (`WithWorker<T>()`). It has no job queue or event system yet ([parity report](docs/parity/overview.md)).

## M6 · Build a second application from packages

- [x] Package the core and generator locally. Have a developer follow only the README to create a small issue tracker with listing, creation, validation and an owner-only update.
- [x] Repeat the feature in Minimal API. Record time to first working endpoint, handwritten setup, duplicated route declarations, diagnostic quality and workarounds. Include a deliberately mismatched route parameter.
- [x] Try a minimal project template only after identifying repeated setup. Test a trimmed or Native AOT publish separately before advertising support.

**Pass** when a fresh consumer builds and runs without source edits to the framework, the bad route produces an actionable diagnostic and at least two repeated setup steps disappear without more workarounds. If setup dominates, improve the template or generator before adding CLI commands.

## M6.1 · Simplify everyday endpoint development

Keep the first M6 issue tracker as a baseline. Compare it with the publishing API and pick the two most costly recurring tasks. Try each change separately, starting with the candidates below.

| Priority | Candidate | How to check it |
|---|---|---|
| 1 | Declare each route once and reference controller actions without naming `GeneratedDispatchers`. | Rename a route parameter in one place. Verify that route groups and middleware still apply and that a mismatched parameter produces an actionable build error. |
| 2 | Generate JSON metadata for request and response types so common actions can use `Response.Json(post)`. | Add a shared DTO without editing a local JSON context. Verify the same payload and keep explicit metadata available for custom serialization. |
| 3 | Validate form requests before resolving persistence services regardless of parameter order. | Swap the body and store parameters. Malformed or invalid requests must return the same errors without constructing the store or running SQL. |
| 4 | Let an action declare its resource policy and reuse denial responses. | Exercise anonymous, owner, non-owner and missing-resource cases. Preserve the existing status codes, headers, query counts and zero writes on denial. |

- [x] Repeat the M6 tasks using the revised packages. Compare time to first working endpoint, handwritten setup, files changed and time to diagnose the bad route against the original LaraNet and Minimal API versions.
- [x] If service registration still repeats across both apps, try a convention with explicit overrides. Revisit the M6 template before considering CLI scaffolding.

**Keep a change** when it removes a repeated step in both applications, preserves actionable diagnostics and passes the [comparison rules](#comparison-rules) for affected endpoints. Record any new concepts or harder debugging steps. If M6 finds no recurring friction, document that finding and proceed to M7.

## M6.2 · Typed query strings, guaranteed form fields and visible wiring

M6.1 left typed query-string binding as the one item both developer rounds raised. It also turned the round-3 fix for validated form fields into a documented pattern, not a guarantee. And it moved the user check, the policy call and the registrations out of sight.

- [x] Bind a typed, validated query object with `[FromQuery]`. Keep the issue tracker's contract byte for byte, and add the SPEC's empty, signed and repeated values to the checker.
- [x] Guarantee that a non-nullable member of an `IFormRequest` is never `null` in the action, without changing `Validate()`'s messages.
- [x] List the generated wiring (`--routes`), and make startup errors readable and specific.
- [x] Repeat the M6 task on the revised packages (round 4), review the change adversarially, and benchmark with three policy pairs.

**Keep a change** under the same rules as M6.1.

## M7 · Decide whether to pilot the runtime

- [x] Run a 30-minute mixed workload with reads, writes, validation failures and cancellations. Track P99, Gen2 collections, total GC pause time, live heap after GC, pool waits, errors and worker backlog. Exercise graceful shutdown and restart.
- [x] Run the same application through a small ASP.NET Core hosting adapter if raw hosting has recurring integration costs. Keep application behavior and data access fixed. Record which lifecycle, logging and deployment responsibilities each approach owns.

**Pilot** when the application passes the earlier correctness checks, meets the performance budget, drains its backlog and shows no sustained growth in retained memory or connections after warmup. If a hosted adapter preserves the developer experience and simplifies operations, choose it. If neither approach improves the second application, stop expanding the framework and keep the useful libraries.

## M8 · Run the pilot and measure the cost of owning hosting

M7 chose raw Kestrel for a limited pilot of the publishing API. Its tests ran locally at a fixed rate, with a simulated receiver, for 30 minutes. The pilot checks two things those tests could not. Does LaraNet hold up outside one machine with a real delivery provider? Does owning startup, shutdown, the worker, logging and configuration stay cheap once someone operates it?

- [ ] Run the deferred benchmark batch (M12 remainder, M13–M18) on a quiet machine before the pilot. The harnesses are ready: [`benchmarks/LaraNet.Backlog.Benchmarks`](benchmarks/LaraNet.Backlog.Benchmarks/) (M13 cache, M14 lookups, M15 validation, M16 dispatch and queues against Hangfire, M17 guards and hashing), [`benchmarks/LaraNet.Mail.Benchmarks`](benchmarks/LaraNet.Mail.Benchmarks/) (M18), [`benchmarks/LaraNet.BroadcastSoak`](benchmarks/LaraNet.BroadcastSoak/) with `scripts/run-m12-soak.sh` (M12), the load runner's `cache` suite (M13), `scripts/run-backlog-ab.sh` for per-milestone A/B runs, and `scripts/php-hash-bench.php` (M17). They build but have not been run. See the [M12 evidence](docs/evidence/m12-bench/README.md#to-finish-deferred-batch) for what M12 still needs.
- [ ] Fix the pilot settings before the first run: shutdown deadline, worker poll interval, lease duration, batch size and pool limit. The M7 runs used a 25 ms poll, a 30-second lease and a pool limit of 32. The code defaults to a 250 ms poll. If any setting differs from M7, rerun `scripts/run-m7.sh soak` with the pilot's values first.
- [ ] Agree on the pilot environment, its traffic and who authorizes deployment. Record them in the decision record before deploying.
- [ ] Deliver notifications to a real provider or a staging endpoint in place of the 5 ms simulated receiver. Measure delivery delay from publish to effect, retries, failures and backlog. Include at least one provider outage or timeout.
- [ ] Track per-route P99, errors, live heap after GC, pooled connections, GC pauses and worker backlog for the whole pilot. Include at least one planned deploy and one restart while a delivery is in flight. Confirm the delivery arrives exactly once.
- [ ] Keep a hosting log. For every change or incident involving signals, shutdown, the worker lifecycle, logging, configuration or deployment, record the time spent and whether the ASP.NET Core Generic Host would have provided it.
- [ ] Find the publishing API's capacity on the pilot hardware. Raise the offered rate in steps until P99 or backlog misses the [comparison rules](#comparison-rules). Compare with Minimal API on the same machine.

**Proposed thresholds — agree before the pilot starts.** Run for at least four weeks. Treat hosting work as recurring when the log shows more than one unplanned hosting change in any two-week period.

**Continue on raw Kestrel** when the pilot loses no data, every interrupted delivery arrives exactly once, metrics stay within the comparison rules, memory and connections stay flat, and hosting work does not recur. **Switch to the adapter** when hosting work recurs, or when a defect occurs that the Generic Host would have prevented. First run the full-rate 30-minute adapter endurance test that M7 left open ([decision](docs/decisions/2026-12-14-m7-pilot.md#decision)). **Stop the pilot** on any data loss, duplicate delivery or cross-request leak. Fix it with a regression test before resuming.

Out of scope: the M3 helper publish P99 recheck, since [passed on retest](docs/decisions/2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers). [Strict query binding](docs/decisions/2026-12-14-query-binding-second-consumer.md) is now supported, and [Native AOT](docs/decisions/2026-12-14-native-aot.md) is supported with caveats. The publishing app's EF Core compiled model is still to do.

## M9 · Browser foundations

LaraNet serves only JSON and plain text today. It has no HTML responses, static files, HTML form posts, cookies, sessions, CSRF protection, redirect helpers or cookie login. Server-rendered views (M10) and Inertia (M11) both need these. Build them once, for the publishing app's browser UI. The JSON API keeps its current behavior.

- [x] Split routes into `web` and `api` groups, as Laravel does. Web routes get sessions, CSRF and HTML error pages. API routes keep Bearer authentication and JSON errors, and pay nothing for the web middleware.
- [x] Return HTML responses and HTML error pages (403, 404, 419, 500) on web routes.
- [x] Serve static files with ETag, cache headers and precompressed variants. Read Vite's manifest for production asset URLs, and proxy to the Vite dev server in development.
- [x] Parse `application/x-www-form-urlencoded` and `multipart/form-data`, with streamed, size-limited file uploads. Support `_method` spoofing. Bind `IFormRequest` from form bodies with the same `Validate()` rules as JSON.
- [x] Add signed and encrypted cookies. Try ASP.NET Core Data Protection as a standalone library before writing crypto.
- [x] Add sessions with cookie and PostgreSQL stores, flash data, ID regeneration on login, and idle and absolute timeouts.
- [x] Add CSRF protection. Accept the `_token` field, `X-CSRF-TOKEN`, and `X-XSRF-TOKEN` from an `XSRF-TOKEN` cookie, which Inertia and axios use. Return 419 on mismatch. Set `SameSite` deliberately.
- [x] Add redirects: back, to a named route, and with flash, validation errors and old input. A failed form submission redirects back with its errors.
- [x] Generate URLs from named routes.
- [x] Add cookie login and logout. `[CurrentUser]` and `[Can]` work the same with a session user.
- [x] Add adversarial tests: CSRF bypass attempts, session fixation, cookie tampering, open redirects, and session isolation across concurrent requests in the M4 style.

**Keep** when the security tests pass, the publishing API's contract and benchmarks are unchanged within the [comparison rules](#comparison-rules), and the web pieces allocate nothing on API routes. Raw Kestrel has to build what the ASP.NET Core host gives for free: sessions, antiforgery and static files. Record the effort in the [M8 hosting log](#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting) as evidence for the hosting decision.

**Kept** (15 December 2026). The [benchmarks](docs/decisions/2026-12-14-m9-browser-foundations.md#2026-12-15--benchmarks) ran on one machine, comparing the PoC.App build before M9 (`5e348cb`) with main. They used 12 interleaved paired runs per set: the M3, M4 and M6 workloads.

- **Database workloads:** throughput 99–101% and P99 0.98–1.01× at the median, with the same SQL and zero errors.
- **In-memory routes:** throughput 93–98% and P99 1.00–1.07×. Kernel microbenchmarks put the per-request difference at 1–3 ns.
- **Allocations:** the benchmark found API responses 8 B larger. `Response` had gained a cookie field; it was fixed in a separate commit, after which API routes show +0 B.
- **Web page cycle** (GET form, PUT with CSRF, follow the redirect, render the flash): the cookie store ran 2,390 cycles/s with a P99 of 23 ms and 4 SQL commands per cycle. The PostgreSQL store ran 716 cycles/s with a P99 of 63 ms and 10 SQL commands, because it writes the session on every request.

Next for M9: skip unchanged session writes in the PostgreSQL store.

## M10 · Blade-style server-rendered views

Use a Blade-syntax template dialect compiled to C# by LaraNet's source generator. This keeps rendering reflection-free and checked at build time, like the rest of the framework. Template expressions are C#, not PHP.

**Implemented** (14 December 2026). Phase 1 (on main) built the [dialect specification](docs/views/blade-dialect.md), the generator and the renderer, with a Native AOT proof, revised after an [independent review](docs/evidence/m10-review/phase1-findings.md). Phase 2 added the browser directives on M9 (`@csrf`, `@method`, `@error`, `old()`, `session()`, a build-checked `route()`, `@auth`/`@guest`/`@can`, `@vite`), rendering through M9's web group with `Render(request, model)`, the publishing app's pages and error pages as views, a browser contract test over Kestrel, the developer-loop timings and a fresh-developer run. See the [decision record](docs/decisions/2026-12-14-m10-blade-views.md).

- [x] Write the dialect specification before building it. Cover:
  - output: `{{ }}` HTML-encoded by default, `{!! !!}` raw, `@{{ }}` and `@verbatim` for Vue templates;
  - control flow: `@if`/`@elseif`/`@else`/`@unless`, `@foreach`/`@forelse`/`@empty`/`@for`/`@while` with a `loop` variable, `@isset`;
  - layouts: `@extends`/`@section`/`@yield`/`@parent`, `@include`, `@push`/`@stack`;
  - components: `<x-name>` with slots, `@props` and attribute merging;
  - auth: `@auth`/`@guest`/`@can`;
  - forms: `@csrf`, `@method`, `@error`, `old()`, `route()`;
  - attribute helpers: `@class`, `@checked`, `@selected`, `@disabled`;
  - `@json` and `@vite`.

  List every Blade feature left out.
- [x] Generate one class per template file. Each view declares a typed model. An unknown directive, component, model member or route name fails the build with a diagnostic at the template's file and line. Use `#line` mapping so runtime stack traces point at templates.
- [x] Render straight to the response stream. Use no reflection, and stay clean under trimming and Native AOT.
- [x] Rebuild the publishing app's browser UI with these views: sign in, post list, create draft, edit draft (owner only, 403 otherwise), publish with a flash message, and the error pages. Use M9 for forms, CSRF, validation errors and old input.
- [x] Measure the developer loop. Repeat the M6 fresh-developer task: add a page with a form and a component, following only the README. Record the edit-to-refresh time under `dotnet watch`. Check editor support: Blade highlighting from existing editor extensions, and go-to-definition from template to C# if feasible.
- [x] Benchmark the same pages against ASP.NET Core Razor Pages: throughput, P99 and allocations per page.

**Keep** when the pages pass a browser contract test, escaping and CSRF tests pass, page benchmarks meet the comparison rules against Razor Pages, and a fresh developer adds a page without reading generator internals. **Revise** if build-time errors point at generated C# instead of the template, or if the edit-to-refresh loop is much slower than Razor's.

**Kept** (15 December 2026). The [benchmark](docs/decisions/2026-12-14-m10-blade-views.md#2026-12-15--benchmark-against-razor-pages) compared the publishing app's pages with a [Razor Pages baseline](benchmarks/RazorPages.Baseline/) that renders the same HTML from the same data and SQL. It used 12 interleaved paired runs, 32 workers, and the cookie session store.

- **Throughput and P99 (LaraNet/Razor, median):**
  - post list of 10: 116.8%, P99 0.84×;
  - post list of 100: 108.7%, P99 0.93×;
  - encoding-heavy list: 107.6%, P99 0.91×. This counts as parity, because the result changes direction with run order;
  - edit form: 129.6%, P99 0.76×;
  - edit form with errors and old input: 133.4%, P99 0.74×;
  - home page: 132.6%, P99 0.82×;
  - 404 page: 115.8%, P99 0.83×;
  - form POST → redirect → GET cycle: 101.6%, P99 0.92×, bound by the database.
- **Allocations:** 14–45% less per request on every page. **SQL:** identical. **Errors:** zero.
- **Build errors:** a misspelt member is reported at the template's file and line in both engines. A misspelt component or route name fails Blade's build, whereas Razor fails at run time (a missing partial) or not at all (`Url.Page` returns null).
- **Edit-to-refresh** under `dotnet watch`: template edits take 0.1–0.5 s in both engines; a model shape change restarts in 7.5–8.0 s for Blade and 7.0–7.4 s for Razor.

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
- [x] **Benchmarks and soak.** Run on macOS with a 10-minute soak ([results](docs/evidence/m12-bench/macos/README.md)).
  - A 30-minute soak, as in M7, at a fixed number of open sockets, measuring memory per connection, GC and broadcast latency (P50/P99, from trigger to client).
  - The same scripted load against Reverb, for reference.
  - The JSON API benchmark must be unchanged.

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
- [ ] **Benchmarks.** Compare `get`, `put` and `remember` per store against .NET's `HybridCache` and `IDistributedCache` with the same store. Compare the cached post list with the uncached one. Check that a stampede on one missing key runs the factory once per node.

**Keep** when:
- the parity table has no unexplained gaps;
- every store passes the contract suite;
- locks hold under contention;
- the benchmarks meet the comparison rules against `HybridCache`.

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
- [ ] **Benchmarks.** Compare a translated page with the same page untranslated, and LaraNet's lookup with ASP.NET Core `IStringLocalizer` over `.resx`.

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
- [ ] **Benchmarks.** Compare validation cost per request with the hand-written checks it replaces, and with FluentValidation and DataAnnotations on the same rules. Report allocations too: the M15 review measured 6.7 KB for a passing `CreateIssueRequest`, against 64 B for the check it replaced.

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
- [ ] **Benchmarks.** Measure jobs per second and dispatch-to-start latency per driver, and dispatch cost on the request path, compared with Hangfire on the same PostgreSQL.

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
- [ ] **Benchmarks.** Measure the per-request cost of the session and token guards against the current hand-written login, and the hashing cost against PHP's defaults.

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
- [ ] **Benchmarks.** Measure the cost of rendering a mailable and queueing it on the request path.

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
  - [x] `Event.Fake`, `Queue.Fake` and `Bus.Fake`, with Laravel's assertions and messages, through test-only seams in M16's dispatchers (phase 2a: [parity](docs/testing/parity.md#fakes-phase-2a)).
  - [x] `Mail.Fake` and `Notification.Fake`, with Laravel's assertions and messages and the assertions on a mailable, through test-only seams in M18's mail manager and notification dispatcher (phase 2b: [parity](docs/testing/parity.md#fakes-phase-2b-mail-and-notifications)).
  - [x] Time travel via `TimeProvider` (`TravelTo`, `FreezeTime`).
- [x] **Adoption.** Rewrite a representative set of the PoC's existing tests with the helpers, and record lines saved and anything that became harder.

**Keep** when:
- the helpers cover the Laravel feature-test API that the PoC needs;
- the rewritten tests are clearly shorter;
- the fakes assert what Laravel's fakes assert.

## R1 · Repository layout and documentation

The code lives under a nested `LaraNet.PoC/` folder, the sample app sits beside the framework packages, and the documentation is spread across package READMEs, per-area folders, a long ROADMAP and decision records. Fix that before M20 adds more files (owner decision, 15 December 2026). Run it while no other worker is in flight, because moving every file conflicts with every open worktree. Use `git mv` throughout, so file history survives.

- [ ] **Flatten and split.**
  - Move everything out of `LaraNet.PoC/` to the repository root, and convert the solution to the XML format as `LaraNet.slnx` (`dotnet sln migrate`), deleting the old `.sln`. Every script, doc and CI step uses the `.slnx`. "PoC" disappears from paths and project names.
  - `src/` keeps the framework packages only (`LaraNet.*`).
  - The publishing sample moves to `samples/Publishing/`, renamed from `PoC.App` and `PoC.Data` to `Publishing.App` and `Publishing.Data`, namespaces included. IssueTracker stays in `samples/`.
  - `tests/` holds `LaraNet.Tests`, plus `tests/aot/` for the AOT proofs and `tests/browser/` for the Playwright suites and their hosts.
  - `benchmarks/` and `conformance/` keep their contents.
  - `scripts/` is grouped into `bench/`, `browser/` and `dev/`, with the per-milestone scripts behind one entry point where they share steps.
- [ ] **Documentation.**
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
- [ ] **Repository hygiene.**
  - Stop tracking `artifacts/`: gitignore the packed packages, and move the M7 run into `docs/evidence/m7`.
  - Add `Directory.Build.props` (shared settings), `global.json` (pins the SDK) and `.editorconfig`.
  - Add `docker-compose.yml` for the development services: PostgreSQL, Redis and Mailpit. Use new container names, so it never touches the existing `laranet-pg`.
- [ ] **CI and license.**
  - A GitHub Actions workflow with the PostgreSQL, Redis and Mailpit services: the Release build, the full suite, the AOT proofs and `git diff --check`. Browser suites can run on a schedule.
  - A `LICENSE` file: MIT, as Laravel uses (owner confirmed).
- [ ] **Proof that nothing broke.** From the new paths, all of these pass:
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

## M20 · File storage with Laravel parity

Add Laravel's [file storage](https://laravel.com/docs/12.x/filesystem): the `Storage` facade over named disks. The [parity report](docs/parity/overview.md) rates file storage as None, and M18 had to leave out mail attachments from storage for that reason.

- [ ] **Disks and configuration.**
  - Named disks configured as in Laravel's `config/filesystems.php`, with the `local`, `public` and `s3` drivers.
  - `Storage.Disk(name)` and `Storage.Build(config)` for disks made at runtime, and scoped and read-only disks.
  - The S3 driver works with any S3-compatible service. Tests run against a MinIO container.
  - Use the AWS SDK only if it is AOT-clean; otherwise write a small signature V4 client. Record the choice.
- [ ] **The file API.**
  - `Put`, `Get`, `Json`, `Exists`, `Missing`, `Delete`, `Copy`, `Move`, `Prepend` and `Append`.
  - `Size`, `LastModified`, `MimeType`, `Checksum`, `Files`, `AllFiles`, `Directories`, `AllDirectories`, `MakeDirectory` and `DeleteDirectory`.
  - `PutFile` and `PutFileAs`, with generated unique names as Laravel makes them.
  - `ReadStream` and `WriteStream`, which stream without buffering the whole file.
  - `GetVisibility` and `SetVisibility`: public and private, mapped to file permissions on local disks and ACLs on S3.
- [ ] **URLs and responses.**
  - `Url` for the `public` disk and S3.
  - `TemporaryUrl`: on local disks, a signed URL using M17's signed routes, served by a route as Laravel's `serve` option does; on S3, a presigned URL. Also `TemporaryUploadUrl`.
  - `Download` and `Response`, with range requests, `ETag`/`Last-Modified` and the `Content-Disposition` encoding Laravel uses.
  - The `storage:link` command.
- [ ] **Uploads.**
  - `Store`, `StoreAs`, `StorePublicly` and `StorePubliclyAs` on uploaded files, matching Laravel's `UploadedFile` methods. They plug into M15's file validation (`ValidationFile`).
  - Streamed uploads to S3 without a temporary copy where possible.
  - An uploaded file can be a member of a form request, closing M9's known gap.
- [ ] **Security.**
  - Every path stays inside its disk's root. Test traversal, absolute paths, symlinks, NUL bytes and Unicode normalization.
  - Visibility defaults match Laravel's.
- [ ] **Integration with earlier milestones.**
  - `attachFromStorage`, `attachFromStorageDisk` and `Attachment.FromStorage*` in M18's mail.
  - `Storage.Fake` and `Storage.PersistentFake` in M19, with `AssertExists`, `AssertMissing`, `AssertCount` and `AssertDirectoryEmpty`.
  - The PoC app: store a post's cover image on the `public` disk, served with `Url`, and on S3 in a test.
- [ ] **AOT.** The generator and runtime stay reflection-free. Add an AOT proof that writes, reads and serves a file on the `local` and `s3` drivers.
- [ ] **Benchmarks.** Compare streaming a large download and storing an upload against plain ASP.NET Core (`Results.File` and `IFormFile.CopyToAsync`), plus S3 against the AWS SDK directly.

**Keep** when:
- every public method in the parity table behaves like Laravel's on the local and S3 drivers, backed by tests;
- no path escapes its disk root;
- downloads and uploads stream without buffering whole files, within the [comparison rules](#comparison-rules) against plain ASP.NET Core.

## M21 · Routing, controllers and API resources

Close the [routing](https://laravel.com/docs/12.x/routing), [controller](https://laravel.com/docs/12.x/controllers) and [API resource](https://laravel.com/docs/12.x/eloquent-resources) gaps. These are areas the parity report rates as Partial, and a Laravel developer meets them on the first day. Record Laravel's behaviour under `conformance/m21-laravel/` and test against it, as M11, M14 and M15 did.

- [ ] **Fix the method handling.**
  - A HEAD request to a GET route answers like the GET, without a body. Today it returns 404.
  - A known path with the wrong method returns 405 with Laravel's `Allow` header. Today it returns 404.
  - OPTIONS answers with `Allow`, as Laravel's `RouteCollection` does.
- [ ] **Routes.**
  - Optional parameters (`{id?}`) and `where` constraints: `whereNumber`, `whereAlpha`, `whereAlphaNumeric`, `whereUuid`, `whereUlid`, `whereIn`, and global patterns.
  - `Route.Fallback`, `Route.Redirect`, `Route.PermanentRedirect` and `Route.View`.
  - Model binding: custom keys (`{post:slug}`), scoped bindings, `WithTrashed`, the `Missing` callback, and enum binding.
  - `Can` on routes and groups.
- [ ] **Controllers.**
  - `Route.Resource`, `ApiResource`, `Resources` and `ApiResources`, with `Only`, `Except`, `Names`, `Parameters`, nested and shallow resources, scoped resources, and `Missing`.
  - Singleton resources.
  - Single-action controllers (`Invoke`).
  - Controller middleware, as in Laravel's `HasMiddleware`.
  - The generator reports a resource action the controller lacks, and a route that clashes with another, as diagnostics.
- [ ] **API Resources.**
  - `JsonResource` and `ResourceCollection`, with `When`, `WhenLoaded`, `WhenCounted`, `WhenNotNull`, `MergeWhen`, `Additional`, `With`, and `Wrap`/`WithoutWrapping`.
  - Source-generated and AOT-clean.
  - Paginated collections add Laravel's `meta` and `links` once M23's paginator exists.
- [ ] **Responses.** `Download`, `StreamDownload`, `Stream`, `EventStream` (server-sent events), `NoContent`, and Laravel's JSON options.
- [ ] **Benchmarks.**
  - Route matching with many resource routes, against today's router.
  - `JsonResource` against returning a plain DTO.

**Keep** when:
- the differential against Laravel shows no undocumented differences;
- existing routes stay within the [comparison rules](#comparison-rules) against today's router.

## M22 · Artisan, configuration and task scheduling

Add Laravel's [configuration](https://laravel.com/docs/12.x/configuration), an [Artisan](https://laravel.com/docs/12.x/artisan)-style console and the [task scheduler](https://laravel.com/docs/12.x/scheduling). These areas are rated Minimal or None, and they depend on each other.

- [ ] **Environment and configuration.**
  - `.env` loading with `vlucas/phpdotenv`'s rules: quoting, `${VAR}` interpolation, multiline values, comments, `export`, and real environment variables winning. Also `.env.{APP_ENV}`.
  - A config repository with dot-notation access over nested config files, `config:cache` and `config:clear`, and `App.Environment(...)`.
  - Test against a phpdotenv conformance corpus.
- [ ] **The console.**
  - One Artisan entry point, in the app's own binary and under Native AOT.
  - Laravel's command signature syntax (`{user} {--queue=default}`), parsed by the generator.
  - Output helpers: `Info`, `Error`, `Table`, `Ask`, `Confirm` and progress bars. `Artisan.Call` from code.
  - Built-in commands: `list`, `help`, `about`, `env`, `key:generate`, `down` and `up` (maintenance mode with a secret bypass), `route:list` (replacing `--routes`), and `config:*`.
  - The existing commands under it: `migrate*` and `db:seed` (with M23), `queue:*` (M16), `cache:*` (M13) and `storage:link` (M20).
  - `make:*` generators for controllers, requests, jobs, mail, notifications, policies and tests.
- [ ] **The scheduler.**
  - Commands, queued jobs (M16) and closures, scheduled with cron expressions and Laravel's frequency helpers, including time zones.
  - `WithoutOverlapping` and `OnOneServer` on M13's locks, `RunInBackground`, `EvenInMaintenanceMode`, `Between`, `When` and `Skip`, before and after hooks, and output to a file.
  - The `schedule:run`, `schedule:work`, `schedule:list` and `schedule:test` commands.
  - Next run times match Laravel's (`dragonmantank/cron-expression`) for a corpus of expressions.
  - `OnOneServer` is tested with two real runner processes.
- [ ] **Benchmarks.** Startup time with `.env` and config loading, and the scheduler's overhead per tick.

**Keep** when:
- the dotenv and cron corpora match Laravel;
- a task marked `OnOneServer` never runs twice;
- the console works in the AOT binary.

## M23 · Database developer experience on EF Core

M3 kept EF Core as the ORM, and an Eloquent clone stays out of scope. Add the [Laravel database conveniences](https://laravel.com/docs/12.x/pagination) that EF Core apps miss most.

- [ ] **Pagination.**
  - `Paginate`, `SimplePaginate` and `CursorPaginate` on `IQueryable`.
  - The JSON shape is identical to Laravel's: `current_page`, `data`, `links`, `meta` and the rest.
  - `WithQueryString`, `Appends`, `Fragment` and `OnEachSide`.
  - Laravel's Tailwind and Bootstrap `links()` views, ported to the Blade dialect, with the same HTML.
  - Inertia props and the `meta`/`links` of M21's paginated API resource collections.
  - No more queries than Laravel runs: one count plus one page query.
- [ ] **Model conveniences.**
  - `FindOrFail` and `FirstOrFail`, returning a 404 as Laravel's `ModelNotFoundException` does.
  - Soft deletes through EF global query filters: `WithTrashed`, `OnlyTrashed`, `Restore` and `ForceDelete`, plus `WithTrashed` route binding (M21).
  - Automatic timestamps, and global scopes through query filters.
  - `DB.Transaction` with retry attempts on deadlock, as Laravel's `attempts` argument does.
  - `Prunable` and `MassPrunable` with `model:prune`.
- [ ] **Migrations and seeding through the console (M22).**
  - `migrate`, `migrate:rollback`, `migrate:fresh`, `migrate:status` and `migrate:install`, over EF Core migrations.
  - `db:seed` with M19's seeders.
- [ ] **Benchmarks.** `Paginate` against hand-written `Skip`/`Take` plus `Count`.

**Keep** when:
- the pagination JSON and link HTML match Laravel for a recorded corpus;
- the helpers add no queries beyond Laravel's;
- the helpers stay within the [comparison rules](#comparison-rules) against hand-written EF Core.

## M24 · HTTP client, gates, encryption and error handling

Close four smaller gaps together.

- [ ] **HTTP client.**
  - Laravel's [`Http`](https://laravel.com/docs/12.x/http-client) API: `WithHeaders`, `WithToken`, `AsForm`, `Attach`, `Timeout`, `Retry` (with times, sleep and a when callback), `Throw`, `Pool`, and named clients with a base URL.
  - Response helpers: `Json`, `Successful`, `Failed` and `Collect`.
  - Built on `HttpClient`, AOT-clean.
  - `Http.Fake` with URL patterns and sequences, `AssertSent`, `AssertNothingSent` and `PreventStrayRequests`, in M19's testing helpers.
  - Unblocks `Attachment.FromUrl` in M18's mail.
- [ ] **Authorization gates.**
  - `Gate.Define`, `Allows`, `Denies`, `Check`, `Any`, `None` and `Authorize`, with `Before` and `After` hooks.
  - Abilities that are not tied to a resource, guest users, and `Response.Allow`, `Deny`, `DenyWithStatus` and `DenyAsNotFound`.
  - Gates work through `@can`, the `can` middleware and form request `Authorize`, beside M4's policies.
- [ ] **Encryption.**
  - `Crypt.EncryptString`, `DecryptString`, `Encrypt` and `Decrypt` in Laravel's payload format (AES-256-CBC with an HMAC, or GCM), readable both ways with PHP.
  - Key rotation with `APP_PREVIOUS_KEYS`.
  - Encrypted EF value converters, matching Laravel's `encrypted` casts.
- [ ] **Error handling.**
  - An exception handler registry like Laravel's `withExceptions`: `Report`, `Render`, `DontReport`, `Throttle` and `Context`.
  - The `Abort`, `AbortIf`, `Report` and `Rescue` helpers, and per-status error views (`errors/404`).
  - A debug error page when `APP_DEBUG` is on.
  - Blade's `e()` writes `&#039;` as Laravel does. Today it writes `&#39;`.
- [ ] **Benchmarks.** The HTTP client against plain `HttpClient`, and the gate check cost on a request.

**Keep** when:
- `Crypt` payloads decrypt both ways with PHP;
- the `Http` fake asserts what Laravel's asserts;
- gates and policies give the same answers as Laravel for a shared set of cases.

## M25 · Finish the request layer

Close the small request-layer gaps that Laravel developers meet every day. The parity report rates these areas as High or Partial, with gaps it lists.

- [ ] **Middleware.**
  - Aliases and string parameters (`throttle:60,1`, `can:update,post`), and Laravel's middleware groups and priority.
  - Laravel's built-in middleware: `TrimStrings`, `ConvertEmptyStringsToNull`, `TrustProxies`, `TrustHosts`, `ValidatePostSize`, `SetCacheHeaders`, `HandlePrecognitiveRequests` (M15) and `EnsureFrontendRequestsAreStateful` (M17), each with Laravel's options.
  - CORS configured as in Laravel's `config/cors.php`, compared against Laravel's `HandleCors`.
- [ ] **Sessions.**
  - Redis and file stores beside the cookie and cache stores.
  - Non-string session values, with Laravel's flash and `reflash`/`keep` semantics.
- [ ] **Vite.** Proxy the HMR WebSocket in development, so hot reload works through the LaraNet dev server.
- [ ] **Logging.**
  - `Log.WithContext`, `Log.ShareContext` and Laravel's `Context`, whose data follows a request into queued jobs (M16) and broadcasts (M12).
  - A documented mapping from Laravel's `config/logging.php` channels and stacks to `Microsoft.Extensions.Logging` providers.
- [ ] **Benchmarks.** The cost of the default middleware stack on a request, against today's.

**Keep** when:
- each middleware matches Laravel on a recorded corpus;
- `Context` reaches queued jobs;
- the default stack stays within the [comparison rules](#comparison-rules).

## M26 · Helpers: Str, Arr, collections and friends

The parity report rates collections, helpers and `Str` as Minimal. Laravel code uses them constantly, so ported apps feel foreign without them.

- [ ] **`Str`.** The static methods and the fluent `Str.Of(...)` builder, following Laravel 12's method list:
  - `Slug`, `Snake`, `Camel`, `Studly`, `Title`, `Headline`, `Plural` and `Singular` (shared with M14's pluralizer), `Limit`, `Words`, `Mask`, `Random`, `Uuid`, `Ulid`, `Is`, `Contains`, `Between`, `Before` and `After`, `Replace*`, `Markdown` and more.
  - Test against a conformance corpus recorded from PHP.
- [ ] **`Arr`.** Dot-notation `Get`, `Set`, `Has`, `Forget`, `Dot` and `Undot`, plus `Only`, `Except`, `Pluck`, `Wrap`, `Flatten` and the rest.
- [ ] **`Collection` and `LazyCollection`.**
  - Laravel's method names on top of LINQ: `Map`, `Filter`, `Reduce`, `Pluck`, `KeyBy`, `GroupBy`, `Chunk`, `Sole`, `FirstOrFail`, `Partition`, `Pipe`, `When` and `Unless`, and higher-order messages where C# allows.
  - Document where LINQ is already the better answer.
- [ ] **Newer Laravel helpers:**
  - `Pipeline`;
  - `Process`, with `Process.Fake`;
  - `Concurrency`;
  - `Lottery`;
  - `Sleep`, with `Sleep.Fake`;
  - `Benchmark`;
  - `Number`, completed beside M14's.
- [ ] **AOT.** Everything stays reflection-free.
- [ ] **Benchmarks.** `Collection` against plain LINQ for common chains, and `Str` against hand-written equivalents.

**Keep** when:
- the PHP corpus matches, apart from documented differences;
- `Collection` overhead against LINQ stays within the [comparison rules](#comparison-rules), or is documented with a reason.

## M27 · Starter kit and the "feels at home" test

The roadmap's real question is whether a Laravel developer can be productive in LaraNet. After M15–M26 the features exist; this milestone tests the experience with real people.

- [ ] **Starter kit.**
  - A starter kit that mirrors Laravel 12's Vue starter kit: login, registration, password reset, email verification (M17 phase 2), profile settings and a dashboard, on Inertia (M11) with Vite (M10).
  - Generated by one command, as `laravel new` does, through `dotnet new` or the M22 console.
  - Ships with tests written with M19's helpers.
- [ ] **Getting-started guide.** A guide written for Laravel developers: the concepts that map one to one, the ones that differ (EF Core instead of Eloquent, dependency injection instead of facades, build-time checks), and a "Laravel to LaraNet" cheat sheet.
- [ ] **Usability test.**
  - One or two Laravel developers who have not used LaraNet build a small feature from a written brief: a model, a form with validation, a queued mail and a policy.
  - Record where they got stuck, the time each step took, and the questions they asked. Compare with the same brief in Laravel.
- [ ] **Fix the top friction points** the test finds, or schedule them.

**Keep** when:
- the participants finish the brief without help on framework internals;
- their time is within a margin of Laravel's, agreed before the test;
- the friction list has an owner for every item.

## M28–M33 · First-party packages

Once the foundation (M15–M27) holds and the M8 pilot has run, add Laravel's first-party packages in this order (owner decision, 15 December 2026). Each gets a full plan, with its own parity table, review and benchmarks, when its turn comes. These are sketches.

1. **M28 · Telescope and Pulse.**
   - **Telescope** is a debugging dashboard. It records requests, exceptions, queries (EF Core interceptors), jobs (M16), mail (M18), notifications, cache (M13), events, logs, the scheduler (M22) and HTTP client calls (M24), with tags, filtering and pruning.
   - **Pulse** is a production monitoring dashboard: slow requests, queries and jobs, exceptions, queue throughput, cache hit rates, the busiest users and server load. It samples, and aggregates in Redis or the database.
   - Both are Inertia (M11) dashboards, behind a gate (M24), off by default in production.
   - The benchmark is the recording overhead on the request path.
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
