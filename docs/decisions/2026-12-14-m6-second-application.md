# M6 · Build a second application from packages

**2026-12-14 · Passed. Continue to M6.1.** Two developers who had never used LaraNet built the issue tracker from the local packages and the README alone. They made no framework source edits. In the first round a mismatched route parameter built and started cleanly, then failed at runtime with misleading messages. In the second round the build or startup now stops all four variants with a message that names the fix. With the `laranet-api` template and the 0.2 API, a developer writes 4 setup steps instead of 7. An adversarial review found three major issues, and all three are fixed. The issue tracker built from packages matched or beat Minimal API in all six scenarios: median paired throughput was 106–133% and the highest median P99 ratio was 1.073×. The in-memory and policy controls also passed.

Base revision `df7bffd` plus the working-tree changes described here (packages `0.2.0-local`).

## What we tested

Can a developer outside this repository build a small application from packed LaraNet packages, following only the package README? How does it compare with the same feature in Minimal API?

The feature is an issue tracker: list with filters, show, create with validation, and an owner-only update. Bearer tokens identify two demo users. The [HTTP contract](../../samples/SPEC.md) fixes every status code and error body, and the order of the checks (authentication, then body 415/400/422, then 404, then 403). [`contract_check.py`](../../samples/contract_check.py) is the executable version. Both applications share [`IssueTracker.Domain`](../../samples/IssueTracker.Domain): models, validation rules, demo users and a thread-safe in-memory store seeded with 200 issues. So the comparison measures the framework, not the business code.

Each application was built by a fresh subagent with a fixed reading list. The LaraNet developer read only the package README, the spec and the domain project. The Minimal API developer read the spec, the domain project and used their own knowledge of ASP.NET Core. Each kept a `FRICTION.md` with timestamps, every build error and surprise, the handwritten setup and the mismatched-route experiment. The developers are AI agents, so minutes count tool round trips. Compare them with other agent rounds, not with human timings.

### Pass criteria (from the roadmap, agreed before the run)

- A fresh consumer builds and runs the application without source edits to the framework.
- The bad route produces an actionable diagnostic.
- At least two repeated setup steps disappear without more workarounds.
- Try a template only after identifying repeated setup. Test a trimmed or Native AOT publish before advertising support.
- Benchmarks: the [comparison rules](../../ROADMAP.md#comparison-rules) (median paired throughput ≥ 90%, median paired P99 ≤ 1.10×) for the issue tracker, plus unchanged in-memory and policy controls.

## Packaging

[`scripts/pack-local.sh`](../../scripts/dev/pack-local.sh) packs three packages into `artifacts/packages`:

- `LaraNet.Core`, with the source generator in `analyzers/dotnet/cs`, the README, and `buildTransitive` props that turn on Server GC.
- `LaraNet.Data`, which depends on Core so the generator flows to its consumers.
- `LaraNet.Templates`.

[`samples/nuget.config`](../../samples/nuget.config) clears every source, takes `LaraNet.*` only from the local folder, and restores into `samples/.packages`, so the samples cannot pick up the source tree. NuGet caches by id and version. The pack script therefore deletes the cached copies of the version it packs, both in `samples/.packages` and in `~/.nuget/packages`.

## Round 1: LaraNet 0.1 vs Minimal API

| Measure | LaraNet 0.1 | Minimal API |
|---|---|---|
| Time to first working endpoint | 1.7 min | 2.5 min |
| Time to contract complete | 1.8 min, first contract run | 5.1 min, second contract run |
| Files, non-blank lines | 10, 168 | 6, 161 |
| Places each route is declared | 1 (its attribute) | 1 (`MapGet`/`MapPost`/…) |
| Setup steps written by hand | 7 | 13 |
| Mismatched route parameter | Builds and starts. Fails per request with a 500 | Builds and starts. Silently binds `id` from the query string |

**LaraNet 0.1 friction** ([log](../evidence/m6/laranet-v0.1-FRICTION.md), [code](../evidence/m6/laranet-v0.1-app/), [README it followed](../evidence/m6/README-v0.1.md)):

- README snippets had no `using` lines.
- `Request.Query`, `GetUser` and the `PolicyResult` members were not documented.
- The error helpers returned plain text, so the developer wrote `Errors.cs` for the JSON error bodies.
- `--port` parsing was hand-written in `Program.cs`.
- A binder that returned null produced a plain-text 404. The contract's JSON 404 forced nullable models and a null check in every action.

**Minimal API friction** ([log](../evidence/m6/minimalapi-FRICTION.md), [code](../../samples/IssueTracker.MinimalApi)):

- `UseExceptionHandler()` throws at startup without `AddProblemDetails()`.
- Routing answers 415 before authorization runs. The fix is `.Accepts…`-style metadata with an empty list, plus an `IExceptionHandler` for malformed JSON.

### The mismatched route parameter, round 1

The LaraNet developer tried four variants: (A) rename only the template, (B) rename only the handler, (C) rename an explicit map, and (D) a scalar `int id`. All four built with 0 errors and started. A, B and D failed every request with a 500 and a misleading DI message, for example `No service for type 'IssueTracker.Domain.Issue' has been registered`. C failed with `Route parameter 'issue' is missing or not a valid Int32`.

In Minimal API the renamed `int id` silently became a query-string parameter. `PUT /issues/8` returned a misleading 400. `PUT /issues/8?id=7` checked ownership against issue 7 and updated it.

## Changes for 0.2

Each change comes from a friction item above.

| Friction | Change |
|---|---|
| Mismatched route parameter builds and fails per request | Build errors `LN004` (a scalar matches no route parameter), `LN005` (a route value is unbound while a parameter with a route model binder would come from DI) and `LN006` (duplicate dispatcher). Warning `LN007` (a route value nothing reads). Error `LN008` (route attributes that bind differently). Startup checks for explicit maps (`[RouteValueBinding]` on each dispatcher, checked by `RadixRouter.Map`) and for missing service registrations (`[RequiresService]`, checked by `ApplicationBuilder.Build`). An unparseable route value now returns 404 instead of 500 |
| Plain-text errors and `Errors.cs` | `Response.Error(message, status)` and `Response.ValidationFailed(errors)` |
| Nullable models and null checks for a JSON 404 | `IRouteModelBinder.NotFoundResponse` |
| Hand-written `--port` parsing | `app.RunAsync(args, defaultPort)` and `Application.ParsePort` |
| README gaps | Namespace table, `using` lines in every snippet, the Request API, `PolicyResult`, a diagnostics table, and a section on route groups |
| Repeated setup | `dotnet new laranet-api` template (`--feed`, `--defaultPort`, `--laranetVersion`) |

After the changes the LaraNet sample shrank from 10 files and 168 lines to 9 files and 157 lines. Two of those lines are the benchmark diagnostics route, which the Minimal API app also has.

## Round 2: a fresh developer on 0.2 with the template

[Log](../evidence/m6/round2-FRICTION.md), [code](../evidence/m6/round2-app/).

| Measure | LaraNet 0.1 | LaraNet 0.2 + template | Minimal API |
|---|---|---|---|
| Time to first working endpoint | 1.7 min | 1.4 min | 2.5 min |
| Time to contract complete | 1.8 min | 1.5 min, first run, 0 build errors | 5.1 min |
| Code the developer wrote | 168 lines in 10 files | 97 new lines in 5 files, plus 14 lines in 3 template files | 161 lines in 6 files |
| Setup steps written by hand | 7 | 4 (one project reference, JSON context entries, 3 registrations, the port flag) | 13 |

**Setup compared with round 1.** These are the round-1 developer's seven steps. No new workarounds were added.

Four steps are gone:

- **Project file properties for the generated code.** The template sets them.
- **`Program.cs` wiring and `--port` parsing.** The template writes the wiring, and `RunAsync(args, defaultPort)` handles the port.
- **`Errors.cs`.** `Response.Error` and `Response.ValidationFailed` produce the contract's JSON bodies.
- **The namespace hunt.** The README has a namespace table and `using` lines.

Three steps are smaller:

- **Project creation.** `dotnet new laranet-api` replaces `dotnet new console` plus `dotnet add package`. The domain project reference remains.
- **Service registrations.** The template registers the controllers, and its commented examples matched the 3 registrations the app needed.
- **JSON context.** The template creates the camelCase context, so only the `[JsonSerializable]` entries remain.

The template also writes the `nuget.config` with source mapping when given `--feed`. In round 1 the experiment provided that file. Outside setup, the binder's `NotFoundResponse` removed the nullable models and the null checks from the actions.

The roadmap asked for at least two steps to disappear.

**The mismatched route parameter, round 2.** The template-only and handler-only renames failed the build with LN005, naming the parameter and the fix. The explicit-map rename failed at startup inside `Build()`:

```
error LN005: Route parameter '{issueId}' in '/issues/{issueId:int}' is not bound by any parameter of 'IssuesController.Update'. 'issue' (IssueTracker.Domain.Issue) would be resolved from DI instead. Rename the parameter to 'issueId' to bind it from the route, or rename the template segment.

System.InvalidOperationException: Route 'PUT /issues/{issueId:int}' cannot bind 'issue' for IssuesController.Update: it declares {issueId}. The action reads '{issue}' (its attribute template is '/issues/{issue:int}'). Rename the route parameter to '{issue}', or rename it in the action's attribute and parameter as well.
```

I also replayed the round-1 developer's four variants against 0.2. A, B and D now fail the build (LN005, LN005, LN004). C fails at startup with the message above. The LN005 text has since gained "has a route model binder", after the review below.

**A safety issue found in round 2.** If a route was mapped explicitly, the action's `[Middleware<T>]` attributes were dropped. That route then ran without authentication. Attribute middleware now runs inside the generated dispatcher, so it applies however the route is mapped. A test covers this (`ExplicitMapKeepsTheActionsAttributeMiddleware`).

**What the round-2 developer still wants:** inject the current user instead of `request.GetUser<User>()!`, a policy helper that turns a denial into a response, typed query-string binding, and non-nullable access to validated form fields. These go to M6.1.

## Adversarial review

A separate subagent reviewed the whole M6 change set: generator, startup checks, packaging, samples and runner. Every finding was either fixed or written down as a known limitation:

| Severity | Finding | Resolution |
|---|---|---|
| Major | `GeneratedDispatchers`/`GeneratedRouteRegistry` were public and emitted even with no routes. A test project's empty registry hid the application's, so `MapRoutes` mapped 0 routes | Both are `internal`, and a project with no routes emits nothing. The README shows how a test project reaches the routes (a public configuration method, or `InternalsVisibleTo`). Tests: `GeneratedTypesAreInternal`, `ProjectWithoutRoutesEmitsNoRegistry` |
| Major | The pack script never cleared cached packages, so samples could silently run an old generator | The script deletes cached copies of the packed version in `samples/.packages` and `~/.nuget/packages`. The analyzer DLL hash in the cache was checked against the build output |
| Major | LN005 false positives: `ByHand(Request request, AppDb db)` reading `{slug}` itself, and a `{tenant}` read by middleware, both failed the build | LN005 now needs a DI parameter whose type has an `IRouteModelBinder<,>` in the compilation. Other unread route values get warning LN007, and only when the action takes no `Request`. Tests cover both false positives |
| Minor | One dispatcher per method. Several route attributes with different binding shapes silently shared the first one | New error LN008, with tests for both the rejected and the accepted case |
| Minor | Interface-typed route models escaped LN005 | Covered by the binder-based rule. Test `InterfaceTypedModelWithABinderIsCaughtToo` |
| Minor | A missing DI registration only failed on the first request | New startup check: `Build()` lists every route whose controller, DI parameter, binder or attribute middleware is not registered, with the call to fix it. It immediately found three test setups that mapped every route but registered only some services |
| Minor | Sample parity: LaraNet JSON was case-sensitive, Minimal API is not | `PropertyNameCaseInsensitive = true` in the sample and the template. The README explains it |
| Minor | Bind address, 405 vs 404 and path case differ | Measured and listed in [SPEC.md, Outside the contract](../../samples/SPEC.md#outside-the-contract). The benchmark exercises none of them |
| Minor | The runner comment about seeded state was wrong, and creates grow the store | Comment corrected. The growth is identical on both hosts, which run the scenarios in the same order |
| Minor | The middleware wrapper resolves from `request.Services`, not the `services` argument | Documented in the generator. The kernel always passes `request.Services` |
| Nit | The pack script's version check matched any symbol's `defaultValue` | It now reads the `laranetVersion` symbol only |
| Nit | The incremental model kept a `Location`, which holds the syntax tree | Replaced with a value `LocationInfo` |
| Nit | LaraNet.Data had no README | Added and packed |
| Nit | The template package layout is `content/content/...` | Kept. It installs and works. |

## Trimming and Native AOT

The first trimmed self-contained publish of the LaraNet sample built cleanly but failed 14 contract checks. The trimmer had removed `IssueBinder`'s constructor, so every bound route returned 500. Core is now `IsTrimmable` with the trim and AOT analyzers on:

- `[DynamicallyAccessedMembers(PublicConstructors)]` on the generic registration methods (`AddRouteModelBinder`, `AddPolicy`, `WithWorker`, `Use<T>`).
- `RequiresUnreferencedCode`/`RequiresDynamicCode` on the reflection JSON overloads.

After the fixes the trimmed publish (30 MB) builds with no trim warnings and passes the full contract. Native AOT was not tested: the machine has no native toolchain (clang/gcc). The README says so.

## Correctness checks

- Tests: all 116 passed in Release, up from 97. Debug skips the allocation test. The 18 new tests cover LN004–LN008, both review false positives, interface models, internal and empty generation, the startup route check, the startup service check, 404 for unparseable route values, and attribute middleware on explicit maps.
- `contract_check.py` passes against both samples built from the repacked packages, and against the trimmed publish.
- The template project builds against the packages and serves `/health` and `/`. It rejects `--port=abc` with a clear error, and writes no `nuget.config` without `--feed`.
- The runner's preflight passes for the `issues`, `inmemory` and `policy` suites. It checks every scenario's status and body, and that `/_diagnostics/gc` reports the child process and Server GC.

## Benchmarks

`scripts/run-m6-benchmarks.sh` runs every suite with 3 s of warmup and 8 s of load per scenario. Each host runs in its own process, one at a time, and half the pairs start with Minimal API (`-rev`). [`summarize_pairs.py`](../../benchmarks/summarize_pairs.py) takes the median of the per-pair ratios. Raw output: [`docs/evidence/m6/`](../evidence/m6/).

### Issue tracker, 64 workers, 6 pairs (3 reversed)

Both hosts are the samples above, run from their Release builds with an in-memory store seeded with 200 issues. Reads are anonymous. Writes authenticate with a bearer token.

| Scenario | Throughput, LaraNet / Minimal API (median, range) | P99 ratio (median, range) | B/request, LaraNet / Minimal API | Errors |
|---|---:|---:|---:|---:|
| List issues, 200 | 124.7% (92.3–192.1%) | 0.910× (0.569–1.267×) | 1,107 / 3,800 | 0 |
| Show issue, 200 | 107.3% (75.5–122.6%) | 1.073× (0.905–1.401×) | 583 / 2,991 | 0 |
| Invalid create, 422 | 120.1% (87.0–139.1%) | 0.948× (0.820–1.221×) | 1,176 / 6,848 | 0 |
| Non-owner update, 403 | 112.9% (108.6–126.6%) | 1.004× (0.920–1.078×) | 1,071 / 6,639 | 0 |
| Owner update, 200 | 106.1% (46.7–126.8%) | 1.056× (0.930–2.442×) | 1,135 / 6,671 | 0 |
| Create issue, 201 | 133.4% (107.9–147.9%) | 0.855× (0.735–1.130×) | 1,242 / 6,630 | 0 |

Every median meets the comparison rules. The ranges are wide because of a strong order effect on this laptop CPU. In the first pair, where LaraNet ran first, show issue measured 75.5%. In the reversed second pair it measured 117.5%. The balanced 3 + 3 design cancels this, so read the medians, not single runs.

One run was disturbed. In `issues-c64-run4-rev.txt`, LaraNet's owner update measured 46.7% with a P99 of 2.44×. Its allocation counter read 0 B/request, which cannot be right, and it recorded a Gen2 collection. Both hosts also recorded unusual Gen1 and Gen2 counts in the create scenario that followed. It is kept in the medians.

LaraNet allocates 2.4–5.7 KB less per request. Most of the difference is on authenticated writes, where ASP.NET Core authentication builds a claims principal per request. The LaraNet sample's middleware looks up a static user.

### Controls

In-memory PoC routes (`--suite inmemory`), 64 workers, 6 pairs (3 reversed):

| Scenario | Throughput (median, range) | P99 ratio (median, range) | B/request, LaraNet / Minimal API |
|---|---:|---:|---:|
| `GET /health` | 103.3% (67.8–128.1%) | 0.952× (0.834–1.387×) | 360 / 960 |
| `GET /api/v1/users/42` | 99.4% (74.6–173.0%) | 0.968× (0.667–1.186×) | 661 / 712 |
| `POST /api/v1/users` + 3 middleware | 109.1% (79.0–130.0%) | 0.928× (0.809–1.251×) | 1,112 / 1,800 |

The script first ran three pairs. Their health and user-read medians were 93.4% and 92.6%, passing but below M4's 97.2% and 101.6%. None of the M6 changes run on those requests. The startup checks run once, and the dispatchers for these routes differ only in using `TryGet` for route values. Three more pairs brought the medians to the table above. The allocations are unchanged from M4 (360 / 688 / 1,112). User read varied 637–688 B/request between runs and has a median of 661.

M4 PostgreSQL policy routes (`--suite policy`), 16 workers, pool 32, 2 pairs (1 reversed):

| Scenario | Throughput (median, range) | P99 ratio (median, range) | B/request delta |
|---|---:|---:|---:|
| Owner draft edit, 200 | 103.2% (101.0–105.4%) | 1.006× (0.999–1.012×) | −140 |
| Other author denied, 403 | 100.3% (97.4–103.2%) | 1.056× (0.995–1.117×) | −134 |
| Anonymous denied, 401 | 101.3% (100.4–102.3%) | 0.970× (0.876–1.063×) | 0 |
| Missing post, 404 | 105.8% (101.6–110.1%) | 1.002× (0.982–1.023×) | −389 |

The policy routes use explicit maps and string route model binding. They now pass through both new startup checks, and their performance is unchanged. There were zero errors in every suite.

## Environment

Linux 7.3 (zen kernel), Intel Core i9-14900HX, 32 logical cores, .NET SDK 10.0.404, Release builds, Server GC on both hosts. PostgreSQL 17.12 in Docker (`max_connections=300`) for the policy suite. Load generator and both hosts on the same machine over loopback. One host runs at a time. The machine was not isolated: a desktop session with a browser and an IDE ran throughout, which adds to the run-to-run spread.

## Decision

**Continue.** All three pass criteria hold: no framework edits were needed, every bad-route variant now stops at build or startup with the fix in the message, four setup steps disappeared and three got smaller.

**What would change the decision:**

- A developer who is new to .NET, not an agent, taking much longer or getting stuck on the template or the diagnostics.
- A false positive from LN005 or the startup service check in a real application.
- A Native AOT publish that needs framework changes we have not anticipated.

**Next smallest experiment (M6.1):**

1. Inject the authenticated user into actions.
2. A policy helper that turns a denial into a response.

These are the round-2 developer's top asks and they repeat in every write action. Measure each one separately against this round's numbers.
