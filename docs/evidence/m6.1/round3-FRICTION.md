# FRICTION.md: IssueTracker.Round3 (M6.1 round 3, LaraNet developer)

Caveat: the developer is an AI agent. Minutes measure tool round trips, not human typing or reading speed. A human
would take noticeably longer to read the README and write the ~100 lines, but the *number* of failed attempts and
the diagnosis paths below should transfer.

Inputs used: the package README (`src/LaraNet.Core/README.md`), `samples/SPEC.md`, `samples/IssueTracker.Domain/`,
`samples/contract_check.py`, compiler output and this project's `obj/Generated`. Nothing else in the repository.

## 1. Timestamps (UTC, `date -u +%H:%M:%S`)

| Event | Time | Elapsed |
|---|---|---|
| Start (before reading anything) | 12:18:38 | 0:00 |
| Template installed (custom hive) + project created | 12:18:50 | 0:12 |
| First working endpoint (`GET /health` 200 `OK`, `GET /issues` 200 via curl) | 12:19:31 | 0:53 |
| Contract complete: `contract_check.py http://127.0.0.1:5083` all passed | 12:19:35 | 0:57 |
| Was it the first contract run? | **Yes**: first build succeeded with 0 errors / 0 warnings, first contract run passed with 0 failures | |
| Experiments 4-6 done, all reverted, contract passes again on a fresh process | 12:21:15 | 2:37 |

Commands used:

```bash
dotnet new install .../artifacts/packages/LaraNet.Templates.0.3.0-local.nupkg --debug:custom-hive <round3>/hive
dotnet new laranet-api -n IssueTracker.Round3 --feed /home/pedrocoutinho/dev/laranet/LaraNet.PoC/artifacts/packages \
    --defaultPort 5083 --debug:custom-hive <round3>/hive
```

## 2. Build errors, runtime surprises, documentation gaps

Feature work produced **no** build errors and **no** failing contract checks. Everything below is either a
documentation inconsistency noticed while reading, or a surprise from the experiments.

| # | Kind | What happened | Cost | Workaround |
|---|---|---|---|---|
| F1 | Doc gap (template vs README) | The template's `AppServiceProvider.cs` comment says "Register your services, route model binders and policies here" and shows `services.AddRouteModelBinder<Issue, int, IssueBinder>()` / `services.AddPolicy<User, Issue, IssuePolicy>()`. The README says binders and policies are registered **by convention** by `RegisterControllers` ("No registration needed"). A new user cannot tell which is current. | ~0 min (I trusted the README and checked `obj/Generated/.../GeneratedRouteRegistry.g.cs`: it does `TryAddSingleton<IResourcePolicy<User,Issue>, IssuePolicy>` and `TryAddScoped<IRouteModelBinder<Issue,int>, IssueBinder>`) | Deleted the stale comment; registered only the store and `IAuthorizationResponses`. |
| F2 | Doc gap (minor) | "Start a project" gives repo-relative paths and tells you to run `scripts/pack-local.sh` first. The packages were already built, and the template needs an absolute `--feed` path (README says so via the placeholder). Fine, but a reader starting from the `.nupkg` has no repo. | 0 min | Used the absolute artifacts path. |
| F3 | Design friction | The 401 with `WWW-Authenticate: Bearer` has to be produced in two places: my `Authenticate` middleware (the normal path) and an `IAuthorizationResponses` registration (the dispatcher's own 401 for `[CurrentUser]`/`[Can]` when no user is set). The contract passes with only the middleware; the second registration only matters if middleware is missing (see experiment 6). The README explains both, but nothing says "if your middleware rejects, its response must match the framework's". | 0 min | Shared one frozen `Response` between the middleware and `BearerResponses`. |
| F4 | Ergonomics | `IFormRequest.Validate()` does not narrow nullability, so the action needs `form.Title!`, `form.Priority!`, `form.Status!` after validation passed. | 0 min | Null-forgiving operators. |
| F5 | Cosmetic | Startup log says `LaraNet PoC running on http://localhost:5083` although `RunAsync` binds all interfaces (SPEC "Outside the contract" confirms). | 0 min | None needed. |
| F6 | Experiment surprise (exp. 5) | Renaming only the action parameter of a `[Can]` action reports CS0103 + LN010 but **not** LN005 for the now-unbound `{issue}` route segment. After fixing `[Can]` (`nameof(item)`) the next build reports LN005. A two-step fix for one rename. | ~0.5 min | Rename the template segment too, or revert. |
| F7 | Experiment surprise (exp. 6) | Removing `[Middleware<Authenticate>]` from a write route gives **no** build warning and **no** startup error. At runtime it fails closed (401, store unchanged), but it also returns 401 `Authentication required.` to a request carrying a **valid** token, which would be confusing to diagnose ("I did send a token"). | ~0.5 min to understand (README paragraph under "The current user" predicts it exactly) | Re-add the attribute. |

Worked as documented on the first try:

- Template install into a custom hive, `--feed` (wrote `nuget.config` with package source mapping), `--defaultPort 5083`
  (plain `dotnet run` listened on 5083).
- Absolute-path `ProjectReference` to `IssueTracker.Domain`; listing domain types on my own `AppJsonContext`.
- `Response.Json` with source-gen metadata (camelCase), `Response.Error`, `Response.ValidationFailed` (exact
  `{"errors":{...}}` shape), `.WithHeader("Location", ...)`, `.Freeze()`.
- `IFormRequest` validation via `IssueRules.ValidateCreate/ValidateUpdate`; 415/400/422 bodies matched the contract
  byte for byte, including `null`, wrong type and trailing data.
- `{issue:int}` constraint gave 404 for `/issues/abc`; route model binder with custom `NotFoundResponse` gave the
  contract's 404 body.
- `[Can<User>("update", nameof(issue))]` + convention-registered `IssuePolicy`; check order auth -> body -> 404 -> 403
  was exactly the contract's order with `[FromBody]` declared first.
- `[CurrentUser] User user` on POST.
- Generated code readable in `obj/Generated/LaraNet.Generators/.../GeneratedRouteRegistry.g.cs`.
- `kill $(cat pidfile)` on the `dotnet run` pid also stopped the child app process.

## 3. Handwritten setup (not feature code)

Written by hand:

1. `IssueTracker.Round3.csproj`: one `ProjectReference` line to the domain project.
2. `AppServiceProvider.cs`: `services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded())`.
3. `AppServiceProvider.cs`: `services.AddSingleton<IAuthorizationResponses, BearerResponses>()` (optional for the
   contract; makes the framework's own 401 carry `WWW-Authenticate`).
4. `AppJsonContext.cs`: 5 `[JsonSerializable]` lines (`Issue`, `IssueList`, `ErrorResponse`, `CreateIssueRequest`,
   `UpdateIssueRequest`) plus 2 usings. (`ErrorResponse` turned out unnecessary since `Response.Error` writes the
   same shape.)
5. Error formatting: a frozen 401 response with `WWW-Authenticate: Bearer` shared by the middleware and
   `BearerResponses`; a frozen 404 on the binder (`NotFoundResponse`). 422/415/400 needed no code.
6. Auth wiring: `Authenticate` middleware (`DemoUsers.FromAuthorizationHeader` -> `request.SetUser`) and
   `[Middleware<Authenticate>]` on the two write actions.

Not needed: no edits to `Program.cs`, no route table, no binder or policy registration, no JSON error class, no
middleware registration (`[Middleware<T>]` types are registered by `RegisterControllers`).

What the template did for me: project file with `LaraNet.Core 0.3.0-local` and the `EmitCompilerGeneratedFiles`
properties; `nuget.config` with source mapping for `LaraNet.*`; `Program.cs` wired to `AppServiceProvider` and
`GeneratedRouteRegistry.MapRoutes` with `defaultPort: 5083`; `AppServiceProvider` calling `RegisterControllers`;
`AppJsonContext` with camelCase + `PropertyNameCaseInsensitive`; a `HomeController` with `GET /health` returning
`OK` (exactly the contract's health endpoint) and `GET /` (kept; outside the contract).

## 4. Mismatched route parameter (SPEC item 4)

Both on `GET /issues/{issue:int}` -> `Show(Issue issue)`. Each reverted (file diffed identical to the saved original).

**(a) Template segment only** (`{issue:int}` -> `{issueId:int}`), 12:19:48. Build error, the app never ran:

```
Controllers/IssuesController.cs(21,21): error LN005: Route parameter '{issueId}' in '/issues/{issueId:int}' is not bound by any parameter of 'IssuesController.Show'. 'issue' (IssueTracker.Domain.Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'issueId' to bind it from the route, or rename the template segment.
```

Diagnosis: under 1 minute; the message names the segment, the action, the parameter and both fixes.

**(b) Handler parameter only** (`Issue issue` -> `Issue item`), 12:19:57. Build error:

```
Controllers/IssuesController.cs(21,21): error LN005: Route parameter '{issue}' in '/issues/{issue:int}' is not bound by any parameter of 'IssuesController.Show'. 'item' (IssueTracker.Domain.Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'issue' to bind it from the route, or rename the template segment.
```

Diagnosis: under 1 minute. After reverting both: build ok, contract passed (12:20:10).

## 5. Policy resource parameter renamed in one place (`PUT /issues/{issue:int}`, `[Can<User>("update", nameof(issue))]`)

**(a) Action parameter only** (`Issue issue` -> `Issue item`, body updated to `item.Id`), 12:20:10. Build error:

```
Controllers/IssuesController.cs(34,33): error CS0103: The name 'issue' does not exist in the current context
Controllers/IssuesController.cs(34,6): error LN010: [Can] on 'IssuesController.Update' authorizes 'issue', but the action has no parameter with that name (parameters: form, item, store). Use nameof(parameter) so a rename keeps them in step.
```

No LN005 for the unbound `{issue}` segment in the same build (F6). Fixing only `[Can]` to `nameof(item)` (12:21:09)
then gives:

```
Controllers/IssuesController.cs(35,21): error LN005: Route parameter '{issue}' in '/issues/{issue:int}' is not bound by any parameter of 'IssuesController.Update'. 'item' (IssueTracker.Domain.Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'issue' to bind it from the route, or rename the template segment.
```

**(b) Template and action parameter renamed together, `[Can]` left alone** (12:20:18): the same CS0103 + LN010 pair
(parameters: form, item, store).

**(c) `[Can]` written as a string literal with a typo** (`"issues"`): build error

```
Controllers/IssuesController.cs(34,6): error LN010: [Can] on 'IssuesController.Update' authorizes 'issues', but the action has no parameter with that name (parameters: form, issue, store). Use nameof(parameter) so a rename keeps them in step.
```

Renaming the parameter inside `IssuePolicy.Authorize(User user, Issue issue, ...)` is not a binding name and has no
effect, so it was not tested. All variants: build-time, under 1 minute to diagnose, reverted.

## 6. Authentication middleware removed from one write route

**(a) `POST /issues`** (removed `[Middleware<Authenticate>]`; the action keeps `[CurrentUser] User user`), 12:20:29.
Build ok, no warning; startup ok, no error. Runtime:

```
anonymous, valid JSON      -> 401  WWW-Authenticate: Bearer  {"error":"Authentication required."}
anonymous, malformed "{"   -> 401  WWW-Authenticate: Bearer  {"error":"Authentication required."}
Bearer alice-token, valid  -> 401  WWW-Authenticate: Bearer  {"error":"Authentication required."}
```

Store unchanged: top id 200 before and after. The action did not run. (The `WWW-Authenticate` header is there only
because I registered `BearerResponses`.)

**(b) `PUT /issues/{issue:int}`** (removed `[Middleware<Authenticate>]`; the action has `[Can]` but no
`[CurrentUser]`), 12:20:38. Build ok, no warning; startup ok. Anonymous and Alice (the owner of issue 7) both got
`401 {"error":"Authentication required."}` with `WWW-Authenticate: Bearer`. Issue 7 was byte-identical before and
after. The action did not run.

Verdict: fails closed, as the README says, but silently at build/startup, and a valid token gets the same
"Authentication required." message (F7). A write route that takes neither `[CurrentUser]` nor `[Can]` would not be
protected by this; my app has none.

After all reverts: fresh process, `All contract checks passed.` at 12:21:15.

## Metrics

| Metric | Value |
|---|---|
| Minutes to first working endpoint | 0.9 (12:18:38 -> 12:19:31) |
| Minutes to contract complete | 1.0 (12:18:38 -> 12:19:35) |
| Build errors during feature work | 0 |
| Failing contract checks on first run | 0 (first run passed) |
| Setup steps written by hand | 6 (section 3); 5 if the optional `IAuthorizationResponses` registration is dropped |

Handwritten lines (non-blank, `grep -cv '^\s*$'`):

| File | Kind | Lines |
|---|---|---|
| `Controllers/IssuesController.cs` | new | 37 |
| `Http/Authenticate.cs` (middleware + `BearerResponses`) | new | 25 |
| `Http/IssueBinder.cs` (binder + policy) | new | 17 |
| `Http/IssueRequests.cs` (two form requests) | new | 11 |
| **New files total** | | **90** |
| `AppJsonContext.cs` | template, lines added | 7 |
| `AppServiceProvider.cs` | template, lines added (4 comment lines removed) | 5 |
| `IssueTracker.Round3.csproj` | template, lines added | 1 |
| `Program.cs`, `HomeController.cs`, `nuget.config` | template, unchanged | 0 |
| **Added to template files** | | **13** |

Places each route is declared: **1** for every route (the attribute on the action; `MapRoutes` maps them all).
`GET /health` came from the template's `HomeController`. Route parameter names are still written twice (template
segment + action parameter), and for `PUT` a third time in `[Can(nameof(issue))]`, but the compiler keeps them in step.

Top 3 improvements I would want as a new user:

1. A build warning (or `Build()` check) when an action with `[CurrentUser]` (non-nullable) or `[Can]` has no
   authentication middleware anywhere (attribute, group or global), and a distinct log line when a request reaches
   such a dispatcher with no user set, so "valid token, still 401" is diagnosable (F7).
2. Report LN005 alongside LN010 when one rename breaks both, so a rename is fixed in one pass (F6).
3. Bring the template's `AppServiceProvider` comment in line with registration by convention, and let a middleware
   reuse the configured `IAuthorizationResponses.Unauthenticated` response (e.g. a helper on `Request`) so the 401
   is defined once (F1, F3).
