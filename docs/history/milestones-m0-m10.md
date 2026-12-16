# Finished milestones: M0–M10

These are the plans of the finished milestones M0–M7, M9 and M10, moved out of the [ROADMAP](../../ROADMAP.md) in R1 (December 2026), with the summary of their results that headed the ROADMAP. The text is as it was when each milestone closed; paths in the prose (`PoC.App`, `PoC.Data`, `LaraNet.PoC/`) are the paths of that time, and links point at the files' current places. M8 (the pilot run) has not run yet, so its plan stays in the ROADMAP. The plans of M11–M19 move here once the benchmark batch before the M8 pilot lands.

## Results summary

The [M1 retest](../decisions/2026-12-13-m1-persistent-posts.md#retest-results) passed all 27 paired comparisons. Median throughput ranged from 97.5% to 104.5% of Minimal API. The highest median P99 ratio was 1.06×. Post lookup hits added 155–209 B/request across the three load levels, while misses and creates allocated less. Keep the [original in-memory controls](../benchmarks/report.md#62-phase-2-sustained-load-benchmark-phase-1-vs-phase-2-vs-minimal-api) separate from the database comparisons.

The [M2 JSON follow-up](../decisions/2026-12-13-m2-form-requests.md#json-allocation-follow-up) restored user creation to 1,112 B/request and reduced the truncated JSON case from 4,416 to 272 B/request. All measured rejections executed zero SQL commands. Valid drafts added 265–283 B/request over Minimal API. Track the 16-worker draft P99 (1.091× against a 1.10× target) and Gen2 collections under sustained load.

The [M3 balanced retest](../decisions/2026-12-13-m3-data-access.md#independent-review-and-balanced-retest) supports keeping the optional EF Core helpers. Across eight database workloads, median throughput was 98.6–100.95% of direct EF and the highest median P99 ratio was 1.038×. Publishing at 16 workers added 522 B/request (1.2%), triggering an isolated allocation check. Keep direct EF Core as the default. The [three-way M3 comparison](../decisions/2026-12-13-m3-data-access.md#comparison-with-minimal-api) added Minimal API as the reference. Direct EF passed all eight scenarios. The helpers passed seven, with 32-worker publish P99 at 1.143× Minimal API. All median allocation deltas were below 512 B/request. A [longer, interleaved retest](../decisions/2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers) put the helper's median publish P99 at 1.030× Minimal API on btrfs and 1.001× on tmpfs, with throughput above 95% and allocations below 512 B/request. The earlier miss was an order effect. The transaction helper is now an acceptable option for publishing. Direct EF remains the default. On btrfs, publish P99 mostly measures commit latency.

The [M4 access-policy evaluation](../decisions/2026-12-14-m4-access-policies.md) passed all 72 Release tests (including 120-request interleaved keep-alive isolation checks with async yields, exceptions, and deterministic mid-flight cancellations) and all 11 paired Release workloads against Minimal API. Median throughput ranged from 97.22% to 104.31%, median P99 ratios were 0.861×–1.038×, and LaraNet allocated 237.5–494.5 B/request less than Minimal API on policy routes with zero unexpected errors, zero pool waits, zero Gen2 on DB runs, and unchanged in-memory controls (`360 / 688 / 1,112 B/req`).

The [original M5 publish-and-notify evaluation](../decisions/2026-12-14-m5-publish-notify.md) passed its HTTP checks but most deliveries finished after traffic stopped. The [review retest](../evidence/m5-review/summary.md) covered the edit/publish race, cancellation and lease recovery. All 95 Release tests passed. Median additional drain time fell from 28.4 to 2.9 seconds at 16 workers and from 36.1 to 9.0 seconds at 32 workers. All measured publishes drained without duplicate deliveries. The first four 32-worker pairs missed the publish P99 target at 1.103×. The six-pair median was 1.019×. The [backlog follow-up](../evidence/m5-backlog/summary.md) reduced the median outstanding count to 14 across three eight-second runs at 32 workers. In a 30-second run, 35 of 211,492 events remained at cutoff and drained in 98 ms. Recheck tail latency and backlog in M7 with a realistic receiver.

The [M6 second application](../decisions/2026-12-14-m6-second-application.md) was built from local packages by developers who followed only the README, with no framework edits. In round 1 a mismatched route parameter built and started, then failed at runtime. It now stops at build (LN004/LN005) or at startup with the fix in the message. The `laranet-api` template and the 0.2 API cut handwritten setup from 7 steps to 4. Time to a passing contract went from 1.8 to 1.5 minutes; the Minimal API twin took 5.1. An adversarial review found three major issues (generated types shadowing across assemblies, a stale package cache, LN005 false positives), all fixed. Across six pairs, the issue tracker's median throughput was 106–133% of Minimal API, with the highest median P99 at 1.073×. A trimmed publish passes the contract. A [Native AOT publish](../decisions/2026-12-14-native-aot.md) of the issue tracker also passes it with zero warnings and starts in 16 ms. The publishing app needs an EF Core compiled model first. M6.1 starts with injecting the current user and a policy helper.

The [M6.1 developer-experience changes](../decisions/2026-12-14-m6.1-developer-experience.md) are kept:

- `[CurrentUser]` injects the authenticated user and fails closed with 401.
- `[Can<User>("update", nameof(issue))]` declares a resource policy and reuses cached denial responses.
- `RegisterControllers` registers binders and policies by convention, and explicit registrations override it.

The changes remove each write action's user lookup and policy mapping in both applications. The publishing API's draft edit shrank from 43 to 20 lines, and the issue tracker's registrations from 3 to 1. A fresh developer on 0.3 passed the contract in 1.0 minute, with no build errors. An adversarial review found 3 major issues, including a `[Can]` with a null ability that silently skipped authorization, all fixed. A route that needs a user but runs no middleware now fails at startup.

Benchmarks: the issue tracker's median throughput was 111.7–141.7% of Minimal API and the policy routes' 99.3–104.8%, with the highest median P99 at 1.033×. SQL per request was unchanged, and denials allocate 176 B/request less. After round 3, the 401 is defined once (`AddAuthenticationChallenge`, `request.Unauthenticated()`), and validated form fields are declared non-nullable. Typed query-string binding remains open.

The [M6.2 changes](../decisions/2026-12-14-m6.2-developer-experience.md) are kept:

- `[FromQuery]` binds a typed, validated query object, so no action parses `Request` for its query string.
- A non-nullable member of an `IFormRequest` body or query object is never `null` in the action. A missing one is a 422 that names the field, in the same response as `Validate()`'s errors.
- `dotnet run -- --routes` lists each route's middleware, user check, `[Can]` checks, binders and services, with the registered class and lifetime. A failed startup check prints a clean error, names any class the convention skipped, and exits with code 1.

A fresh developer on 0.4 passed the contract on the first run in 0.9 minutes, with no build errors, and wrote the list endpoint without parsing `Request`. An adversarial review found 2 major issues (ways around the null guarantee); all 18 findings and the verification pass's 8 follow-ups are fixed. Benchmarks: the issue tracker's median throughput was 110.3–130.1% of Minimal API and the policy routes' 97.1–105.1%, with the highest median P99 at 1.056×. Form paths allocate exactly what they did in M6.1, after a +328 B/request regression on invalid creates, found in the first run, was fixed. SQL per request is unchanged.

The [M6.2 correction pass](../decisions/2026-12-14-m62-correction.md) restricted query binding to public setters, checked required values after validation, fixed JSON override handling and made packaging portable. Six issue pairs and six policy pairs passed. Strict query binding is now **supported** for its documented scalar contract, after a [second strict consumer](../decisions/2026-12-14-query-binding-second-consumer.md) passed. The publishing API keeps its lenient parsing.

The [M7 pilot decision](../decisions/2026-12-14-m7-pilot.md) compared raw Kestrel, an ASP.NET Core adapter running the same kernel and controllers, and Minimal API. In the 90-second paired retest both LaraNet hosts passed. The highest median P99 ratios were 0.962× for raw (publish) and 1.079× for the adapter (rejected drafts), with throughput at parity at about 694 requests/s. Raw Kestrel passed a 30-minute endurance and restart run on the M1 Pro. The adapter passed one on a Linux machine next to a raw control on the same machine. That machine's database held both to about a fifth of the offered rate. Neither host showed retained-memory or connection growth, and each recovered its interrupted delivery once after restart. The adapter costs about 0.8–1.1 KB/request and 0.3–0.4 MB of retained heap more than raw. In return the Generic Host owns signals, worker lifecycle, logging and configuration. The pilot uses raw Kestrel, the only host with a complete full-rate endurance run, and LaraNet keeps owning that lifecycle work. The adapter stays available with `--aspnet-host`.

## M0 · Establish a repeatable HTTP baseline

- [x] Keep the existing health, user read and three-middleware create scenarios unchanged as controls. Run the [Release tests and HTTP comparison](../../CONTRIBUTING.md#benchmarks) three times. Save the raw tables and identify the revision, machine, SDK, GC mode, worker count and durations.
- [x] Record the median and range for each scenario. Alternate host order with `--reverse-order` before interpreting a small lead as significant.

**Pass** when response checks pass, every run has zero unexpected errors and the controls meet the [comparison rules](../../ROADMAP.md#comparison-rules). If results change direction with run order, report parity or uncertainty. Investigate noise before optimizing further.

## M1 · Persist posts with real async I/O

Start with PostgreSQL and EF Core as the proposed reference stack. Keep database dependencies in the sample or a shared benchmark project. Keep the existing in-memory scenarios available.

- [x] Add a migration, a repeatable seed and a unique slug. Give both hosts the same schema, provider, indexes, connection limits, data-access code and JSON contract.
- [x] Use the [same post binder](../../samples/Publishing/Publishing.App/App/Services/PostRouteModelBinder.cs) with an in-memory or PostgreSQL store. Add a matching Minimal API lookup. A hit returns 200 and a miss returns 404.
- [x] Add a draft creation endpoint. Verify 201, read the post back in a fresh scope and test two simultaneous creates for one slug. Expect one row, one success and one conflict.
- [x] Extend the [runner](../../benchmarks/LaraNet.LoadRunner/Program.cs) with separate database scenarios. Generate unique write inputs, reset data between hosts and test below and near connection-pool capacity. Cancel an in-flight lookup and check that later requests can acquire connections.
- [x] Repeat the paired runs with corrected queue timing. Record DB 1 allocation deltas, DB 2 P99 at 16 and 32 workers and all three saturation results.

**Pass** when both hosts produce the same outcomes, each lookup issues one query, cancellation releases the scope and the matched scenarios meet the comparison rules. If the pool saturates, repeat below saturation and inspect SQL, pool wait and application time separately. A database bottleneck can hide framework overhead.

## M2 · Validate and render errors consistently

- [x] Introduce one typed form request for draft creation. Require a title and valid slug. Centralize field errors and map malformed JSON to 400, invalid fields to 422 and duplicate slugs to 409.
- [x] Exercise the generated dispatcher over HTTP. Test empty, malformed, invalid, valid and conflicting bodies. Confirm an unexpected exception produces a generic 500 and a correlated server log.
- [x] Implement the same validation rules in the baseline. Compare valid and invalid requests separately.

**Pass** when malformed and invalid input never reaches the write path, concurrent conflicts remain correct and controllers contain no repeated parsing or error formatting. If a normal typed validator is enough, keep that simpler API.

## M3 · Decide how much of Eloquent to build

**Default decision — use EF Core directly.** Keep route model binding independent through [IRouteModelBinder](../../src/LaraNet.Core/Routing/IRouteModelBinder.cs). A controller receiving a bound post already gets part of the Laravel experience without needing a custom ORM.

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

The reliable delivery M5 proved (leases, retries, failed status, deduplication) lives in the sample app, in `PoC.Data/PublicationNotificationWorker.cs`, as app-specific SQL. LaraNet itself only registers hosted services (`WithWorker<T>()`). It has no job queue or event system yet ([parity report](../parity/overview.md)).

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

**Keep a change** when it removes a repeated step in both applications, preserves actionable diagnostics and passes the [comparison rules](../../ROADMAP.md#comparison-rules) for affected endpoints. Record any new concepts or harder debugging steps. If M6 finds no recurring friction, document that finding and proceed to M7.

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

**Keep** when the security tests pass, the publishing API's contract and benchmarks are unchanged within the [comparison rules](../../ROADMAP.md#comparison-rules), and the web pieces allocate nothing on API routes. Raw Kestrel has to build what the ASP.NET Core host gives for free: sessions, antiforgery and static files. Record the effort in the [M8 hosting log](../../ROADMAP.md#m8--run-the-pilot-and-measure-the-cost-of-owning-hosting) as evidence for the hosting decision.

**Kept** (15 December 2026). The [benchmarks](../decisions/2026-12-14-m9-browser-foundations.md#2026-12-15--benchmarks) ran on one machine, comparing the PoC.App build before M9 (`5e348cb`) with main. They used 12 interleaved paired runs per set: the M3, M4 and M6 workloads.

- **Database workloads:** throughput 99–101% and P99 0.98–1.01× at the median, with the same SQL and zero errors.
- **In-memory routes:** throughput 93–98% and P99 1.00–1.07×. Kernel microbenchmarks put the per-request difference at 1–3 ns.
- **Allocations:** the benchmark found API responses 8 B larger. `Response` had gained a cookie field; it was fixed in a separate commit, after which API routes show +0 B.
- **Web page cycle** (GET form, PUT with CSRF, follow the redirect, render the flash): the cookie store ran 2,390 cycles/s with a P99 of 23 ms and 4 SQL commands per cycle. The PostgreSQL store ran 716 cycles/s with a P99 of 63 ms and 10 SQL commands, because it writes the session on every request.

Next for M9: skip unchanged session writes in the PostgreSQL store.

## M10 · Blade-style server-rendered views

Use a Blade-syntax template dialect compiled to C# by LaraNet's source generator. This keeps rendering reflection-free and checked at build time, like the rest of the framework. Template expressions are C#, not PHP.

**Implemented** (14 December 2026). Phase 1 (on main) built the [dialect specification](../guide/blade-dialect.md), the generator and the renderer, with a Native AOT proof, revised after an [independent review](../evidence/m10-review/phase1-findings.md). Phase 2 added the browser directives on M9 (`@csrf`, `@method`, `@error`, `old()`, `session()`, a build-checked `route()`, `@auth`/`@guest`/`@can`, `@vite`), rendering through M9's web group with `Render(request, model)`, the publishing app's pages and error pages as views, a browser contract test over Kestrel, the developer-loop timings and a fresh-developer run. See the [decision record](../decisions/2026-12-14-m10-blade-views.md).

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

**Kept** (15 December 2026). The [benchmark](../decisions/2026-12-14-m10-blade-views.md#2026-12-15--benchmark-against-razor-pages) compared the publishing app's pages with a [Razor Pages baseline](../../benchmarks/RazorPages.Baseline/) that renders the same HTML from the same data and SQL. It used 12 interleaved paired runs, 32 workers, and the cookie session store.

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
