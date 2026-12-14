# FRICTION.md: IssueTracker.Round2 (LaraNet 0.2.0-local)

Developer: an AI agent, using only `LaraNet.Core/README.md`, `samples/SPEC.md`, `IssueTracker.Domain`,
`contract_check.py`, compiler output and this project's `obj/Generated`. App folder: `IssueTracker.Round2/`, port 5082.

Caveat on timings: the developer is an AI agent, so wall-clock minutes measure how many tool round trips were
needed, not human typing speed. Compare them with other agent rounds, not with human rounds.

## Timestamps (UTC)

| Event | Time |
|---|---|
| Start (folder created; README, SPEC, domain, contract read next) | 11:10:25 |
| Template installed + project created + template build OK | 11:10:50 |
| Full feature code written, first build | 11:11:44 (0 errors, 0 warnings) |
| First working endpoint (`GET /health` 200 `OK`, `GET /issues` 200 via curl) | 11:11:49 |
| Contract complete (first contract run: all checks passed) | 11:11:52 |
| Mismatched-route experiments start | 11:12:18 |
| Experiments reverted, contract passes again | 11:13:14 |

## Build errors, surprises, doc gaps

Feature work had **zero** build errors and **zero** failing contract checks on the first run. Everything
below is ergonomics, doc gaps, or things that came up during the experiments.

1. **Explicit mapping silently drops `[Middleware<T>]` attribute middleware (safety issue).** Found during
   experiment (c). With `router.Post("/issues", GeneratedDispatchers.IssuesController_Store)` and no
   `.Middleware<AuthenticateBearer>()` group, the build passes, startup passes, and an anonymous POST reaches the
   action. In my code the action crashes (`GetUser<User>()!` gives `NullReferenceException`, so the client gets 500
   `{"error":"Internal Server Error"}`). Code that handled a null user more gently would have been a **silent
   authentication bypass**. The README says explicit mapping lets you "apply middleware by group" but never says
   the action's own `[Middleware<T>]` attributes stop applying. Diagnosis: about 1 min, by reading
   `obj/Generated/.../GeneratedRouteRegistry.g.cs`, where the middleware is passed in `MapRoutes`
   (`router.Map("POST", "/issues", ..., static sp => sp.GetRequiredService<AuthenticateBearer>())`) and not in the
   dispatcher. Workaround: wrap the routes in `router.Middleware<AuthenticateBearer>().Group(...)`. Wanted: either
   the dispatcher keeps its attribute middleware, or the startup validator warns or fails when it is dropped
   (it already checks route parameter names).
2. **`IRouter` has no `Group(...)`.** `router.Group(secured => ...)` gives `error CS1061: 'IRouter' does not contain
   a definition for 'Group'`. A group exists only after `.Prefix(...)` or `.Middleware<T>()`. The README examples
   are consistent with this, so it is a discoverability issue, not a doc error. Cost under 1 min. It also
   produced a **misleading test**: the build failed, the old binary in `bin/` still ran, and my first "no
   middleware" probe returned 401 from the stale build. That one is my process error (I didn't stop on a failed
   build), not LaraNet's.
3. **Validated form fields stay nullable.** After `IFormRequest.Validate()` passes, `form.Title`, `form.Priority`
   and `form.Status` are still `string?`, so the action needs `form.Title!` and similar. Cost 0 min, but it adds
   noise to every write action. The README shows the nullable record pattern and offers no alternative.
4. **No way to inject the authenticated user.** Actions that need the user have to take `Request` and call
   `request.GetUser<User>()!`. The README shows nothing like a `[CurrentUser] User user` parameter. Cost 0 min.
5. **No typed query-string binding.** The README documents only `request.Query("x")`, with no form-request
   equivalent for query strings. `GET /issues` reads `status` and `limit` by hand and calls `IssueRules`
   itself. Cost 0 min. Doc gap: the README doesn't say whether a query object can be bound.
6. **Policy plumbing is manual.** I inject `IResourcePolicy<User, Issue>`, pass a string ability (`"update"`), and
   map the denial with `Response.Error(decision.Reason ?? "Forbidden", decision.StatusCode)`. That is 3 lines of
   boilerplate per guarded action, and the ability name is an untyped string. Cost 0 min.
7. **Undocumented ordering: does attribute middleware run before body parsing?** The contract needs authentication
   before 415/400/422. The README doesn't say where `[Middleware<T>]` sits relative to the dispatcher's body
   checks. I assumed it wraps the dispatcher, and the contract confirmed it (anonymous malformed POST gets 401).
   Cost 0 min, but it was a guess.
8. **Stale-package risk.** The README warns that NuGet caches `0.2.0-local` by version. I spent about 1 min
   comparing `~/.nuget/packages/laranet.core/0.2.0-local/.nupkg.metadata` `contentHash` against the artifact's
   SHA-512. They matched. The template can't detect a stale cache, and a rebuilt package with the same version
   would silently use the old generator.
9. **Side effect outside the working folder (not LaraNet-specific).** The required `ProjectReference` to
   `IssueTracker.Domain` makes MSBuild rewrite `IssueTracker.Domain/bin` and `obj`. Those folders already
   existed. This is normal MSBuild behaviour.

Things that worked as documented on the first try: the template with `--feed` and `--defaultPort`, form requests
(415/400/422 with the exact contract bodies), source-generated JSON pickup of domain types listed on the local
context, `Response.Error`/`ValidationFailed` shapes, route model binding with a custom `NotFoundResponse`,
`[FromBody]` before the model to get 422 before 404, `{issue:int}` turning `/issues/abc` into 404 before
middleware, and `AddPolicy`.

## Mismatched route parameter experiment

Baseline: `[Put("/issues/{issue:int}")] Update([FromBody] UpdateIssueRequest form, Issue issue, Request request, IResourcePolicy<User, Issue> policy)`.

**(a) Template only** (`{issue:int}` renamed to `{issueId:int}`; handler keeps `Issue issue`). **Build error**, ~2 s
build, 0 min to diagnose:

```
Controllers/IssuesController.cs(39,21): error LN005: Route parameter '{issueId}' in '/issues/{issueId:int}' is not bound by any parameter of 'IssuesController.Update'. 'issue' (IssueTracker.Domain.Issue) would be resolved from DI instead. Rename the parameter to 'issueId' to bind it from the route, or rename the template segment.
```

**(b) Handler only** (`Issue issue` renamed to `Issue issueModel`; template keeps `{issue:int}`). **Build error**,
0 min to diagnose:

```
Controllers/IssuesController.cs(39,21): error LN005: Route parameter '{issue}' in '/issues/{issue:int}' is not bound by any parameter of 'IssuesController.Update'. 'issueModel' (IssueTracker.Domain.Issue) would be resolved from DI instead. Rename the parameter to 'issue' to bind it from the route, or rename the template segment.
```

**(c) Explicit map disagrees with the attribute** (Program.cs maps every route explicitly; PUT is
`secured.Put("/issues/{issueId:int}", GeneratedDispatchers.IssuesController_Update)` while the attribute says
`{issue:int}`). **Build succeeds; startup fails** inside `.Build()` (process exit 134, unhandled exception), 0 min
to diagnose:

```
Unhandled exception. System.InvalidOperationException: Route 'PUT /issues/{issueId:int}' cannot bind 'issue' for IssuesController.Update: it declares {issueId}. The action reads '{issue}' (its attribute template is '/issues/{issue:int}'). Rename the route parameter to '{issue}', or rename it in the action's attribute and parameter as well.
   at LaraNet.Core.Routing.RouteBindingValidator.Validate(String method, String template, RouteHandler handler)
   at LaraNet.Core.Routing.RadixRouter.Map(...)
   ...
   at Program.<Main>$(String[] args) in .../Program.cs:line 7
```

With the template fixed back to `{issue:int}`, the explicit map passed the full contract. Follow-up from (c):
leaving out the `.Middleware<AuthenticateBearer>()` group compiles and starts cleanly but drops authentication
(friction item 1). The parameter-name mismatch is caught. The dropped middleware is not.

Reverted (Program.cs and IssuesController.cs restored from copies). The fresh process passed the contract again
("All contract checks passed.") at 11:13:14.

## Handwritten setup (not feature code)

1. `IssueTracker.Round2.csproj`: one `<ProjectReference>` line for `IssueTracker.Domain` (absolute path).
2. `AppJsonContext.cs`: 5 `[JsonSerializable]` lines (`Issue`, `IssueList`, `ErrorResponse`, `CreateIssueRequest`,
   `UpdateIssueRequest`) plus 2 `using`s.
3. `AppServiceProvider.cs`: 3 registrations (`IIssueStore` seeded singleton, `AddRouteModelBinder<Issue,int,IssueBinder>`,
   `AddPolicy<User,Issue,IssuePolicy>`) plus 3 `using`s. The template's commented examples covered these almost exactly.
4. Template flag `--defaultPort 5082` so plain `dotnet run` uses the right port. (`--feed` is part of the documented command.)

No `Program.cs` edits, no error formatting code (framework 400/415/422 bodies and `Response.Error` already match
the contract), no `nuget.config`, and no JSON options wiring.

### Setup the template already did

- `.csproj` with `LaraNet.Core` package reference, net10.0, nullable, implicit usings, and
  `EmitCompilerGeneratedFiles`/`CompilerGeneratedFilesOutputPath` (generated code readable in `obj/Generated`).
- `nuget.config` with `<clear/>` and source mapping so `LaraNet.*` comes only from the local folder.
- `Program.cs`: `Application.Configure().WithProviders(...).WithRoutes(MapRoutes).Build()` and `RunAsync(args, defaultPort)`
  with `--port` handling.
- `AppServiceProvider` with `GeneratedRouteRegistry.RegisterControllers(services)` and commented examples of the exact
  store, binder and policy registrations this app needed.
- `AppJsonContext` with camelCase naming.
- `HomeController` with `GET /health` returning `OK` (exactly the contract) and `GET /` (extra, kept, harmless).

## Metrics

- **Minutes to first working endpoint:** 1.4 (11:10:25 to 11:11:49)
- **Minutes to contract complete:** 1.5 (11:10:25 to 11:11:52). First contract run passed; 0 build errors during feature work.
- **Handwritten files (non-blank lines, `grep -cv '^\s*$'`):**
  - `Controllers/IssuesController.cs`: 44 (new)
  - `Http/AuthenticateBearer.cs`: 20 (new)
  - `Requests/IssueRequests.cs`: 13 (new)
  - `Http/IssueBinder.cs`: 12 (new)
  - `Http/IssuePolicy.cs`: 8 (new)
  - `AppServiceProvider.cs`: 18 total (template file; 6 lines handwritten: 3 usings + 3 registrations)
  - `AppJsonContext.cs`: 17 total (template file; 7 lines handwritten: 2 usings + 5 attributes)
  - `IssueTracker.Round2.csproj`: 15 total (template file; 1 line handwritten)
  - Untouched template files: `Program.cs` (9), `Controllers/HomeController.cs` (11), `nuget.config`
  - New handwritten total: 97 lines in 5 files, plus 14 lines edited into 3 template files.
- **Places each route is declared:** 1 place for every route (its attribute). No `Program.cs` mapping.
  `GET /issues/{issue}` and `PUT /issues/{issue}` also repeat the parameter name as the action parameter `Issue issue`.
  The generator checks this (LN005) at build time.
- **Setup steps:** I wrote 4 (ProjectReference; 5 JSON context entries; 3 DI registrations; `--defaultPort` flag).
  The template wrote 6 (csproj with generated-file output, nuget.config with source mapping, Program.cs wiring,
  service provider with controller registration, camelCase JSON context, `/health` controller).
- **Top 3 remaining improvements:**
  1. Explicitly mapped routes should keep (or at least warn about) the action's `[Middleware<T>]` attributes. Today
     the auth middleware drops silently with no build or startup diagnostic, which can become an auth bypass.
     The README should state the current behaviour plainly.
  2. Inject the authenticated user (for example a `User user` parameter fed from `SetUser`, returning 401 when absent)
     and offer a policy helper that turns a denial into a `Response`. This removes `GetUser<User>()!` and the
     3-line policy boilerplate.
  3. Typed query-string binding with validation (a query form request), and non-nullable access to validated form
     fields, so actions don't need `!` after validation and don't parse query strings by hand.
