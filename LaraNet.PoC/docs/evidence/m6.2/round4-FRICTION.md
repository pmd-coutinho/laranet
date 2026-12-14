# M6.2 round 4: issue tracker on LaraNet 0.4.0-local, friction log

> **Caveat.** This log was written by an AI agent (Claude Opus 5.5) acting as a developer new to LaraNet. The
> minutes below measure tool round trips, not human typing or reading time. A human reading the 620-line README
> would need far longer than the 14 seconds between "start" and "project created". Treat the times as a count
> of iterations. The useful signals are the error counts and the quality of the messages. I read only the package
> README, `samples/SPEC.md`, `samples/IssueTracker.Domain/`, `samples/contract_check.py`, the packages folder,
> compiler output, my own `obj/Generated` and `--routes` output. I did not open the framework source, the other
> samples, the docs or earlier friction logs.

Scratch app: `/tmp/claude-1000/round4/IssueTracker.Round4` (the `$TMPDIR` variable was empty in this shell).
The template was installed into the custom hive `/tmp/claude-1000/round4/hive` and the app ran on port 5143.

## 1. Timestamps (UTC)

| Event | Time | Since start |
|---|---|---|
| Start (before reading anything) | 13:55:29 | 0:00 |
| Template installed and project created (`dotnet new laranet-api --feed … --defaultPort 5143`) | 13:55:43 | 0:14 |
| All feature code written, first `dotnet build` succeeded | 13:56:17 | 0:48 |
| First working endpoint (`GET /health` → `OK`, `GET /issues?limit=2` → 200 JSON, both through curl) | 13:56:21 | 0:52 |
| Contract complete (`contract_check.py http://127.0.0.1:5143`: all passed) | 13:56:21 | 0:52 |
| First contract run passed? | **Yes**, 0 failing checks | |
| Experiments finished, everything reverted, contract re-run on a fresh process: all passed | 13:57:52 | 2:23 |

The first build had no errors and no warnings. The first contract run passed every check.

## 2. Build errors, runtime surprises and documentation gaps

There were no build errors and no failing checks during feature work. Every row below is a gap I either got
past by reading the README closely or found during the experiments. None of them cost more than one round trip.

| # | Kind | What happened | Cost | Workaround |
|---|---|---|---|---|
| 1 | Doc gap | The repeated-key rule for `[FromQuery]` contradicts the type table. The table says a `string` member "(never fails)", but "Missing, empty and repeated keys" says `?status=open&status=closed` is a 422 `The status field may only be given once.` The contract wants `The status must be one of: open, closed.` for that case. The README says `InvalidMessage` "replaces both of its messages", and for a string member it is not obvious that the repeated-key message is one of them. I added `[FromQuery(InvalidMessage = IssueRules.StatusInvalid)]` to `string? Status` as a precaution, and it worked. With the attribute removed, the experiment returned `{"errors":{"status":["The status field may only be given once."]}}` (§4.5). A reader who trusts the table fails a contract check. | 0 min (read the section twice before writing) | `InvalidMessage` on the string member too |
| 2 | Doc gap | `services.AddAuthenticationChallenge("Bearer")` appears in the README without its namespace, and the namespace table does not list it (it lists `AddPolicy`/`AddAuthorizer` under `LaraNet.Core.Auth`). I guessed `using LaraNet.Core.Auth;`, which was right. | 0 min (a guess) | `using LaraNet.Core.Auth;` |
| 3 | Setup | The template does not reference the domain project, so I added a `ProjectReference`. Because the app lives outside the repository, the path is absolute (`/home/pedrocoutinho/dev/laranet/LaraNet.PoC/samples/IssueTracker.Domain/...`). The copy committed under `docs/evidence` keeps that absolute path, so it does not build from another checkout without editing. This is not a LaraNet problem. | 0 min | Absolute `ProjectReference` |
| 4 | Runtime surprise | A failed startup check (experiments 3 and 6) ends the process with a raw unhandled-exception dump, the `RouteBindingValidator`/`ApplicationBuilder.Build` stack frames and the shell's `Aborted (core dumped)`. The message itself is excellent, but it is buried under a stack trace, and a core dump is generated for what is really a configuration error. | ~0 min, noise only | Read the first lines; `--routes` gives the same message without the stack |
| 5 | Runtime surprise | The type is written two ways. The startup error says `IRouteModelBinder<Issue, Int32> is not registered … services.AddRouteModelBinder<Issue, Int32, YourBinder>()`, while `--routes` and the README say `IRouteModelBinder<Issue, int>`. Copying the suggested call compiles either way, but the two spellings look like two different types. | 0 min | none needed |
| 6 | Runtime surprise | With two `IResourcePolicy<User, Issue>` classes, the build warning LN012 names both classes and the fix. The startup error that follows only says the policy "is not registered" and that RegisterControllers "registers it unless it is marked [RegisterExplicitly]". It does not say that a candidate exists and was skipped because of the duplicate. In the same way, a binder marked `[RegisterExplicitly]` gives an error suggesting "add a class that implements it to this project" when the class is already there. Someone who scrolled past the warning would go looking for a missing class. | 0 min here (I caused it) | Read the LN012 warning, or run `--routes` |
| 7 | Behaviour (documented) | Form validation is two-pass. `POST /issues {}` with a `Validate()` that skips the title returns only the priority error. The title's "required" 422 comes on the next request (§4.4). The README documents this ("when it returns errors only its messages are sent"), but a client fixing errors one response at a time sees them one at a time. | 0 min | Check every non-nullable member in `Validate()` |
| 8 | Behaviour (documented) | The check for missing authentication middleware runs at startup, not at build time, so the build is green and the app crashes on launch (§4.3). The README explains why (group or global middleware could come from `Program.cs`). It is still the only mistake in the experiments that the build did not catch. | 0 min | none |
| 9 | Self-inflicted | My `pkill -f IssueTracker.Round4` matched my own shell command line and killed the shell (exit 144). This is my mistake, not LaraNet's. I switched to a pid file. | 1 round trip | `start.sh`/`stop.sh` with a pid file |
| 10 | Template leftover | The template's `HomeController` (`GET /` returning `ApiInfo`) and the `ApiInfo` record stay in the app. They are harmless and outside the contract, and I kept them so the template files stay unchanged. | 0 min | none (could delete) |

What helped: the README's examples are almost exactly the issue tracker (`IssueBinder`, `IssuePolicy`, `Authenticate`,
`[Can<User>("update", nameof(issue))]`, `IssueListQuery`), and the "Order" and "Missing, empty and repeated keys"
sections spell out every contract edge case (`?limit=`, `%2B5`, repeated keys, body before 404 before 403).
`--routes` printed the full picture on the first try.

## 3. Handwritten setup (not feature code)

What the template did: it created the csproj (with the LaraNet.Core reference and `EmitCompilerGeneratedFiles`),
`nuget.config` (local feed and source mapping, from `--feed`), `Program.cs` (with `Build(args)`, generated route
mapping and `RunAsync(args, defaultPort: 5143)` from `--defaultPort`), `AppServiceProvider` (calls
`RegisterControllers`, with a commented `IIssueStore` example), `AppJsonContext` (camelCase and case-insensitive
already set) and a sample `HomeController` that already serves `GET /health` → `OK`.

What I wrote by hand that is not feature logic:

| File | Line(s) | Why |
|---|---|---|
| `IssueTracker.Round4.csproj` | `<ProjectReference Include=".../IssueTracker.Domain.csproj" />` | Reference the shared domain |
| `AppServiceProvider.cs` | `using IssueTracker.Domain;`, `using LaraNet.Core.Auth;` | Namespaces for the two lines below |
| `AppServiceProvider.cs` | `services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());` | Required by the spec |
| `AppServiceProvider.cs` | `services.AddAuthenticationChallenge("Bearer");` | `WWW-Authenticate: Bearer` on 401 |
| `AppServiceProvider.cs` | removed the two template comment lines about registering your own services | tidy-up |
| `AppJsonContext.cs` | two `using`s and four `[JsonSerializable]` lines (`Issue`, `IssueList`, `CreateIssueRequest`, `UpdateIssueRequest`) | Source-generated JSON |

That is 5 setup steps: the project reference, the store registration, the challenge registration, the JSON
context entries, and their usings. No `Program.cs` edits, no binder/policy/middleware registration (by convention),
no error-formatting code (`Response.Error`/the framework's own 400/415/422 bodies match the contract), and no
`nuget.config` work.

Feature files written: `Controllers/IssueController.cs`, `Http/Authenticate.cs`, `Http/IssueBinder.cs`,
`Http/IssuePolicy.cs`, `Requests/IssueRequests.cs` (the two form requests and the list query).

## 4. Experiments

Each ran on the working app. Each was reverted by copying the saved good files back. A byte comparison
against the snapshot came back clean, and the contract re-run on a fresh process passed at 13:57:52.

### 4.1 Mismatched route parameter on `GET /issues/{issue:int}`

**(a) Only the template segment renamed** to `[Get("/issues/{id:int}")]`, action still `Show(Issue issue)`. Build error (13:56:32 → 13:56:33):

```
Controllers/IssueController.cs(17,21): error LN005: Route parameter '{id}' in '/issues/{id:int}' is not bound by any parameter of 'IssueController.Show'. 'issue' (IssueTracker.Domain.Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'id' to bind it from the route, or rename the template segment.
```

**(b) Only the action parameter renamed** to `Show(Issue issueModel)`. Build error (13:56:37 → 13:56:38):

```
Controllers/IssueController.cs(17,21): error LN005: Route parameter '{issue}' in '/issues/{issue:int}' is not bound by any parameter of 'IssueController.Show'. 'issueModel' (IssueTracker.Domain.Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'issue' to bind it from the route, or rename the template segment.
```

**(c) Extra variant, scalar parameter:** `Show(int issueId, IIssueStore store)` with the template still `{issue:int}`:

```
Controllers/IssueController.cs(17,30): error LN004: Parameter 'issueId' of type 'int' on 'IssueController.Show' does not match any route parameter in '/issues/{issue:int}' (route parameters: {issue}). Rename the parameter or the template segment so they match, or mark it [FromBody].
```

Diagnosis took 0 extra minutes, because the build fails before anything runs. Every message names both sides and the fix.
(The suggestion "or mark it [FromBody]" for an `int` is odd. `[FromQuery]` cannot take an `int` either (LN014), so
"read it from the query" is not an option for a scalar.)

### 4.2 Rename the `[Can]` resource in one place (only the action parameter)

`[Can<User>("update", nameof(issue))]` kept, parameter renamed to `Issue target` on `PUT /issues/{issue:int}` (13:56:45 → 13:56:46):

```
Controllers/IssueController.cs(30,33): error CS0103: The name 'issue' does not exist in the current context
Controllers/IssueController.cs(30,6): error LN010: [Can] on 'IssueController.Update' authorizes 'issue', but the action has no parameter with that name (parameters: form, target, store). Use nameof(parameter) so a rename keeps them in step.
Controllers/IssueController.cs(31,21): error LN005: Route parameter '{issue}' in '/issues/{issue:int}' is not bound by any parameter of 'IssueController.Update'. 'target' (IssueTracker.Domain.Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'issue' to bind it from the route, or rename the template segment.
```

With a string literal `[Can<User>("update", "issue")]` and the body updated to `target`, the same LN010 and LN005 appear
without the CS0103. That is three errors for one rename, but all of them point at the same line pair and the fix is
obvious. One oddity: the method body still used `issue.Id`, and that error was not reported until the declaration errors
were gone (the compiler stops before binding method bodies), so a second build round is needed. Diagnosis took 0 minutes.
The LN010 message suggests `nameof`, which I was already using. With `nameof`, the C# compiler itself catches the rename.

### 4.3 Remove the authentication middleware from one write route

Removed `[Middleware<Authenticate>]` from `POST /issues`. The build was **green** (no warning). Startup (13:56:59 → 13:57:02):

```
Unhandled exception. System.InvalidOperationException: Some routes need an authenticated user ([CurrentUser] or [Can]) but no middleware runs before them, so nothing calls request.SetUser and every request would get 401:
  POST /issues (IssueController.Store)
Add [Middleware<YourAuthentication>] to the action or controller, map the route in a router.Middleware<YourAuthentication>() group, or add global middleware with WithMiddleware. Declare [CurrentUser] parameters nullable on routes that also serve anonymous requests.
   at LaraNet.Core.Routing.RouteBindingValidator.ValidateAuthentication(...)
   ... (stack) ...
Aborted (core dumped)
```

`dotnet run -- --routes` showed `middleware  none` / `user  required: User (401 if no middleware called SetUser)` on the
route and the same message under "Build() would have thrown this startup validation error:", with exit code 1. The same
happens for `PUT` (which has `[Can]` but no `[CurrentUser]`). Diagnosis took 0 extra minutes, and the message says the fix. The cost is
that it shows up at startup, not at build. As the README warns, the check is coarse: any global middleware would satisfy it,
and the route would then fail closed with 401 at request time. I did not run that variant.

### 4.4 Forget a required field in `Validate()`

`CreateIssueRequest.Validate()` changed to `IssueRules.ValidateCreate("placeholder", Description, Priority)` (no title check). `POST /issues` as Alice:

| Body | Response |
|---|---|
| `{}` | 422 `{"errors":{"priority":["The priority must be one of: low, normal, high."]}}`, with no title entry |
| `{"priority":"low"}` | 422 `{"errors":{"title":["The title field is required."]}}` (framework null check) |
| `{"title":null,"priority":"low"}` | 422 `{"errors":{"title":["The title field is required."]}}` |
| `{"title":"  ","priority":"low"}` | **201**, issue stored with `"title":""` |
| `{"title":"x","priority":"low"}` | **201**, issue stored with `"title":"x"` |

The framework guarantees non-null, exactly as documented, and its default message happens to match the contract text.
But it is only a null check. Whitespace and length rules are gone silently, and `{}` reports its errors in two rounds
(priority first, then title). No build or startup signal points at the forgotten check. This is the one
experiment where a mistake reaches production behaviour (bad data stored), and only a contract test would catch it. Diagnosis would need
a test. The framework cannot know my length rule.

### 4.5 Query strings

What I wrote for the list endpoint: one positional record with two members, `[FromQuery(InvalidMessage = IssueRules.StatusInvalid)] string? Status`
and `[FromQuery(InvalidMessage = IssueRules.LimitInvalid)] int? Limit`, implementing `IFormRequest` with
`Validate() => IssueRules.ValidateListQuery(Status, Limit)` (the domain's typed overload), a computed `ListLimit => Limit ?? 20`,
and a one-line action `Index([FromQuery] IssueListQuery query, IIssueStore store)`. That is 8 non-blank lines and no `Request` parsing.

With the attributes (final app):

| Query | Response |
|---|---|
| `?limit=abc` | 422 `{"errors":{"limit":["The limit must be an integer between 1 and 100."]}}` |
| `?limit=` | 422 same limit message |
| `?limit=5&limit=6` | 422 same limit message |
| `?status=open&status=closed` | 422 `{"errors":{"status":["The status must be one of: open, closed."]}}` |
| `?status=bogus&limit=abc` | 422 with both keys, status first |
| `?limit=%2B5`, `?limit=-5`, `?limit=%201`, `?limit=99999999999` | 422 limit message |
| `?status=OPEN` | 422 status message (values are case-sensitive, keys are not) |
| `?LIMIT=2` | 200, two items (keys match case-insensitively) |
| `?limit=2&foo=bar` | 200, unknown key ignored |

Without the `InvalidMessage` attributes, the framework's defaults appear: `?limit=abc` and `?limit=` give
`The limit field must be a whole number.`, `?limit=5&limit=6` gives `The limit field may only be given once.`, and
`?status=open&status=closed` gives `The status field may only be given once.`. Those are sensible, but they would fail 4 contract checks. The README
documents all of this, apart from the string-member gap in row 1 of §2.

### 4.6 Diagnose a missing registration

**(a) `IssueBinder` marked `[RegisterExplicitly]`** (13:57:33 → 13:57:36). The build was silent. Startup failed with:

```
Unhandled exception. System.InvalidOperationException: Some routes resolve services that are not registered, so every request to them would fail:
  GET /issues/{issue:int} (IssueController.Show): parameter 'issue' needs a route model binder: IRouteModelBinder<Issue, Int32> is not registered. Call services.AddRouteModelBinder<Issue, Int32, YourBinder>(), or add a class that implements it to this project (GeneratedRouteRegistry.RegisterControllers registers it unless it is marked [RegisterExplicitly]).
  PUT /issues/{issue:int} (IssueController.Update): parameter 'issue' needs a route model binder: ... (same)
```

`--routes` marked both routes `via IRouteModelBinder<Issue, int>  NOT REGISTERED`, followed by the same error, with exit code 1.

**(b) Store registration removed** (13:57:41 → 13:57:43). The build was silent. Startup failed with:

```
  GET /issues (IssueController.Index): parameter 'store' resolves IIssueStore from DI, but it is not registered. Register it, or if it should come from the route, check that the parameter and template segment names match.
  POST /issues (IssueController.Store): parameter 'store' ... (same)
  PUT /issues/{issue:int} (IssueController.Update): parameter 'store' ... (same)
```

**(c) A second `IResourcePolicy<User, Issue>` class added.** The build gave a warning on both classes:

```
Http/IssuePolicy.cs(6,21): warning LN012: 'LaraNet.Core.Auth.IResourcePolicy<IssueTracker.Domain.User, IssueTracker.Domain.Issue>' is implemented by IssueTracker.Round4.Http.IssuePolicy and IssueTracker.Round4.Http.AdminIssuePolicy, so GeneratedRouteRegistry.RegisterControllers registers none of them. Mark all but one [RegisterExplicitly] so the convention registers the remaining one, or register one yourself, for example services.AddTransient<...IResourcePolicy<User, Issue>, ...IssuePolicy>().
```

Startup then failed with: `PUT /issues/{issue:int} (IssueController.Update): [Can<User>] on 'issue' needs a policy: IResourcePolicy<User, Issue> is not registered (the policy must implement exactly this interface). Call services.AddPolicy<User, Issue, YourPolicy>(), ...`

What I used: the startup error, first and only. It found every case in one run, about 2–3 seconds each, and named every
affected route and the registration call. `--routes` confirmed it (`NOT REGISTERED`). I never needed the generated code.
The messages told me the fix in all three cases. They were slightly misleading for (a) and (c), because they suggest adding a class
that already exists (row 6 of §2).

## 5. Metrics

| Metric | Value |
|---|---|
| Minutes to first working endpoint | 0.9 (13:55:29 → 13:56:21) |
| Minutes to contract complete | 0.9 (same run) |
| Build errors during feature work | 0 |
| Build warnings during feature work | 0 |
| Failing contract checks on first run | 0 |
| Contract runs needed | 1 (plus 1 final re-run after the experiments) |
| Setup steps written by hand | 5 (domain project reference; store registration; `AddAuthenticationChallenge`; 4 `[JsonSerializable]` entries; their `using`s) |
| Experiments caught at build time | 1 (route rename), 2 (`[Can]` rename) |
| Experiments caught at startup | 3 (no auth middleware), 6 (missing registrations; the duplicate policy also warned at build time) |
| Experiments not caught | 4 (title rule skipped: null still rejected, whitespace or short titles stored) |

Handwritten non-blank lines (`grep -cv '^\s*$'`):

| New file | Lines |
|---|---|
| `Controllers/IssueController.cs` | 33 |
| `Http/Authenticate.cs` | 15 |
| `Http/IssueBinder.cs` | 11 |
| `Http/IssuePolicy.cs` | 8 |
| `Requests/IssueRequests.cs` | 19 |
| **New files total** | **86** |

| Template file | Lines added | Lines removed |
|---|---|---|
| `AppServiceProvider.cs` | 4 | 2 (comments) |
| `AppJsonContext.cs` | 6 | 0 |
| `IssueTracker.Round4.csproj` | 1 | 0 |
| `Program.cs`, `nuget.config`, `Controllers/HomeController.cs` | 0 | 0 |
| **Template files total** | **11** | **2** |

## 6. Top 3 improvements I would want as a new user

1. **Make startup check failures look like errors, not crashes.** Today a missing registration or missing auth
   middleware ends in `Unhandled exception`, a framework stack trace and `Aborted (core dumped)`. The message is
   the best part of the framework, so print it cleanly to stderr and exit with code 1, the way `--routes` already
   does. Use one type spelling in it (`int`, not `Int32`).
2. **Point registration errors at the class that exists.** When a binder or policy class is in the project but
   was skipped (marked `[RegisterExplicitly]`, or a duplicate under LN012), say so in the startup error ("IssueBinder
   implements it but is marked [RegisterExplicitly]"), instead of suggesting "add a class that implements it".
   The build warning knows this, but the startup error, which is what people actually see, does not.
3. **Fix the `[FromQuery]` string-member docs.** In the type table, say that a `string` member also fails on a
   repeated key, and say that `InvalidMessage` replaces that message too. Also add the `AddAuthenticationChallenge`
   namespace to the namespace table. For experiment 4, consider an optional analyzer hint when a form request's
   `Validate()` never reads a non-nullable member. The null check covers `null`, but it is easy to believe it
   covers the rule.
