# FRICTION log: IssueTracker.LaraNet

> This log was written against LaraNet 0.1.0-local (the code as built is in `docs/evidence/m6/laranet-v0.1-app/`). The app in this folder was later migrated to 0.2.0-local, which removed `Errors.cs`, the hand-written `--port` parsing and the binder null checks; see `docs/decisions/2026-12-14-m6-second-application.md`.

Developer: first-time LaraNet user. Sources allowed: `LaraNet.Core/README.md`, `samples/SPEC.md`, `IssueTracker.Domain`, `contract_check.py`, compiler output, my own `obj/`, and the package contents.

## Timestamps (UTC)

- Start: 10:54:19 (read SPEC.md, README, domain, contract_check.py until ~10:54:30)
- First working endpoint (`GET /health` and `GET /issues` 200 via curl): 10:56:01 (1m42s after start; first run, no runtime surprises)
- Contract complete: 10:56:09 (1m50s after start; the very first contract run passed all checks)

## Log

Format: `[time] (minutes) kind: what happened. Workaround.`

- [10:54] (0) note: README reading is quick and mostly well organised. Things I noticed up front, before writing code:
  - The README never says how to read a query string value (`GET /issues?status=&limit=`). `Request.Header(...)` is shown, `Request.Create` "accepts ... query values", but there is no `request.Query(...)` example. Doc gap, to be resolved by trying/inspecting the API.
  - Route model binding returns a plain-text `Not Found` on a miss, but the contract wants `{"error":"Issue not found."}`. The README does say `Issue? issue` lets me handle the miss myself, so that is the path.
  - `Response.Unauthorized()` is plain text; the contract wants a JSON body plus `WWW-Authenticate: Bearer`, so I will build that response by hand.
  - `RunAsync(port:)` binds `http://localhost:{port}`; the contract checker uses `127.0.0.1`. Hopefully localhost includes IPv4 loopback.
  - No mention of how to get a command line argument (`--port`) into the app; plain `args` parsing in `Program.cs` it is.
- [10:55] (1) setup: `dotnet new console` + `dotnet add package LaraNet.Core --version 0.1.0-local` + `dotnet add reference` worked first time against the pre-configured `samples/nuget.config`. Added the two `EmitCompilerGeneratedFiles` properties from the README so I can see generator output.
- [10:55] (1) build error / doc gap: `CS0246 The type or namespace name 'IResourcePolicy<,>' could not be found`, same for `IRouteModelBinder<,>` and `PolicyResult`. The README code samples for route model binding, middleware, policies and form requests show no `using` lines; only the minimal app shows `LaraNet.Core.Hosting`, `LaraNet.Core.Http`, `LaraNet.Core.Routing`. Workaround: wrote a 15-line reflection dumper (scratchpad console app, `Assembly.LoadFrom` on the restored `LaraNet.Core.dll`, `GetExportedTypes()`) to find `LaraNet.Core.Auth` (policies, `SetUser`/`TryGetUser`, `AddPolicy`) and `LaraNet.Core.Routing` (`IRouteModelBinder`, `AddRouteModelBinder`, `FromBody`, `Middleware<T>`). The package ships no XML doc file, so IDE hover would not have helped either.
- [10:55] (1) build error: `CS1061 'Request' does not contain a definition for 'SetUser'` - it is an extension method in `LaraNet.Core.Auth`, not on `Request`. The README snippet `request.SetUser(user)` reads like an instance method. Same root cause as above (missing namespaces in the README).
- [10:55] (0) doc gap: README shows `PolicyResult.Allow()/Deny()` but not how to read the result. I guessed `.Allowed`; reflection says `IsAllowed`, `Reason`, `StatusCode`. The query-string API `request.Query("name")` does exist (also found via reflection); README never mentions it.
- [10:56] (0) note: first `dotnet run` worked; `GET /health`, `GET /issues`, `GET /issues/7` returned the right bodies. `RunAsync` prints `LaraNet PoC running on http://localhost:5080` and the checker on `127.0.0.1` reaches it fine.
- [10:56] (0) note: the first contract run passed every check (fresh process). The README's form-request table (415/400/422 bodies) matches the SPEC's error table byte for byte, the attribute middleware ran before body parsing, and declaring `[FromBody]` before `Issue? issue` gave the SPEC's 422-before-404 order for free. I only had to hand-build three JSON errors (401 with `WWW-Authenticate`, 404 `Issue not found.`, 403) because the framework's `Unauthorized()/NotFound()/Forbidden()` helpers are plain text.
- [10:56] (0) surprise (minor): `GET /issues/abc` returns `404` with plain-text body `404 Not Found` from the router (route constraint `{issue:int}` does not match). The SPEC allows any body here, but every other error in this API is JSON and there is no documented hook to customise the router's 404 body.
- [10:56] (0) surprise (minor): the generated dispatcher for `Show` would have returned a frozen plain-text `Not Found` (`MissingModel`) for a non-nullable `Issue issue`; nullable `Issue?` is the only way to get the contract's JSON 404. Works, but it pushes a null check into every action that uses binding. A per-binder "on missing" response would remove that.
- [10:56] (1) self-inflicted: `pkill -f "IssueTracker.LaraNet"` killed my own shell (the command line contained the path). Not a framework issue; switched to a pid-file start/stop script.
- [10:57] (0) idiom note: there is no binding for "the authenticated user" as an action parameter, so `Store` and `Update` take a `Request` only to call `request.TryGetUser<User>(out var user)` and then use `user!` (the middleware guarantees it). Reflection shows an undocumented `request.GetUser<TUser>()` extension too. A `[CurrentUser] User user` parameter would read better.
- [10:57] (0) idiom note: chose attribute routes + `GeneratedRouteRegistry.MapRoutes` (README's default path, one place per route) over explicit mapping; `[Middleware<Authenticate>]` on the two write actions instead of a global middleware (GET routes are anonymous) or a router group (would force explicit mapping and manual DI registration). Policy injected as `IResourcePolicy<User, Issue>` rather than `IAuthorizer` because the README lists it first and it needs no extra registration.
- [10:57] (1) harness, not framework: one `nohup dotnet run` start via my helper script left an empty log and refused connections; a foreground `timeout 20 dotnet run` and the next helper start both worked. Could not reproduce, did not investigate further.

## Mismatched route parameter experiment (SPEC step 4)

Started 10:56:57. All variants built with **zero errors and zero warnings** (no LN00x diagnostic). Each was reverted, and the contract was re-run against a fresh process afterwards: all checks passed (last confirmation 10:59:31).

### Variant A: rename the attribute template only (`[Put("/issues/{issueId:int}")]`, handler still `Issue? issue`)

- Build: `Build succeeded.` No warning. The generator silently changed the dispatcher from route model binding to DI resolution: `var p2 = services.GetRequiredService<global::IssueTracker.Domain.Issue>();` (the README's "anything else comes from DI" rule).
- Startup: normal, no error.
- Runtime, valid PUT `/issues/7` as Alice: `500` `{"error":"Internal Server Error"}` with `X-Correlation-Id: 0HNQPQ4I63VHG:00000001`.
- Runtime, invalid body: still `422` with the right errors (the body is checked before the broken parameter), so half the endpoint keeps "working", which makes the break easy to miss in a quick manual test.
- Server log (stderr):
  ```
  Unhandled request failure 0HNQPQ4I63VHG:00000001 System.InvalidOperationException: No service for type 'IssueTracker.Domain.Issue' has been registered.
     at Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService(IServiceProvider provider, Type serviceType)
     at Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService[T](IServiceProvider provider)
     at LaraNet.Generated.GeneratedDispatchers.IssueController_Update(IServiceProvider services, Request request) in .../obj/Generated/LaraNet.Generators/LaraNet.Generators.RouteDispatcherGenerator/GeneratedRouteRegistry.g.cs:line 75
     at LaraNet.Core.Http.HttpKernel.ProcessHttpAsync(DefaultHttpContext context, ObjectPool`1 requestPool)
  ```
- Contract: 7 checks failed (`PUT missing issue -> 404`, `PUT by non-owner -> 403`, `PUT by owner -> 200`, ... `bob updates his own issue 8`).
- Diagnosis: about 1 minute, but only because I had already read the generated dispatcher and knew the binding rules. The message is misleading for a new user: it says "register `Issue` in DI", not "your route template has no `{issue}`". The natural first fix attempts would be `services.AddScoped<Issue>()` or re-checking `AddRouteModelBinder`. The stack frame points into the generated file, which only exists on disk because I had turned on `EmitCompilerGeneratedFiles`.

### Variant B: IDE-style rename of the handler parameter only (`Issue? issueId`, template still `{issue:int}`)

- Build: succeeded, no warning (generated: `GetRequiredService<global::IssueTracker.Domain.Issue>()`).
- Runtime: `500 {"error":"Internal Server Error"}`; log: `System.InvalidOperationException: No service for type 'IssueTracker.Domain.Issue' has been registered.` Same as A.
- (A plain rename of only the parameter declaration failed with `CS0103 The name 'issue' does not exist in the current context`, but that is ordinary C#, not a route check; any IDE rename avoids it.)

### Variant C: the explicit-map refactor (most plausible real-world variant)

Scenario: I move from `GeneratedRouteRegistry.MapRoutes` to explicit mapping so I can apply `Authenticate` by group, as the README shows, and type the PUT template as `secured.Put("/issues/{id:int}", GeneratedDispatchers.IssueController_Update)` while the attribute still says `{issue:int}`. The README warns about this in one sentence ("Keep the parameter names in the explicit template and the attribute identical"), but nothing enforces it.

- Build: succeeded, no warning. Startup: normal, no error.
- Runtime, valid PUT `/issues/7` and `/issues/8`: `500 {"error":"Internal Server Error"}` with `X-Correlation-Id`. Invalid body: still `422`. Store unchanged.
- Server log:
  ```
  Unhandled request failure 0HNQPQ50UNPC1:00000001 System.InvalidOperationException: Route parameter 'issue' is missing or not a valid Int32.
     at LaraNet.Core.Routing.RouteValues.GetInt(String key)
     at LaraNet.Generated.GeneratedDispatchers.IssueController_Update(IServiceProvider services, Request request) in .../GeneratedRouteRegistry.g.cs:line 75
     at LaraNet.Core.Http.HttpKernel.ProcessHttpAsync(DefaultHttpContext context, ObjectPool`1 requestPool)
  ```
- Diagnosis: under a minute. This message names the missing parameter, so it is far better than A/B, but it is still a runtime 500 on every valid request, not a build or startup error. The explicit template is just a string passed to `router.Put`, and the dispatcher's required names are known at build time, so this could be a startup check.
- Sanity check: the same explicit map with `{issue:int}` passed the full contract, then I restored the attribute-only `Program.cs`.

### Variant D: SPEC's own example with a primitive (`[Get("/issues/{issueId:int}")] Show(int id, IIssueStore store)`)

- Build: succeeded, no warning. Generated `var p0 = services.GetRequiredService<int>();`
- Runtime: `GET /issues/7` gives `500 {"error":"Internal Server Error"}`; log: `System.InvalidOperationException: No service for type 'System.Int32' has been registered.`
- The generator happily emits a DI lookup for `int`, which can never be right. LN003 only checks a matching name's type against its constraint, not a name that matches nothing.

Experiment finished 10:59:31 (about 2.5 minutes for all four variants including reverts and contract re-runs).

## Handwritten setup (not feature code)

1. `dotnet new console`, `dotnet add package LaraNet.Core --version 0.1.0-local`, `dotnet add reference ../IssueTracker.Domain/...` (the `nuget.config` was already provided by the experiment; normally that would be step 0).
2. Project file: 2 added properties (`EmitCompilerGeneratedFiles`, `CompilerGeneratedFilesOutputPath`), only to be able to see what the generator did. Optional, but I needed it to diagnose anything.
3. `Program.cs`: hand-parsing `--port` from `args` (6 lines), `Application.Configure().WithProviders(...).WithRoutes(r => r.Map(GeneratedRouteRegistry.MapRoutes)).Build()`, `RunAsync(port:)`.
4. `AppServiceProvider.cs`: `GeneratedRouteRegistry.RegisterControllers`, `AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded())`, `AddRouteModelBinder<Issue, int, IssueBinder>()`, `AddPolicy<User, Issue, IssuePolicy>()`, empty `Boot` override (kept because the README sample has it; the README does not say whether it is required).
5. `AppJsonContext.cs`: `JsonSerializerContext` with camelCase and 6 `[JsonSerializable]` entries (Issue, IssueList, ErrorResponse, ValidationErrors, both request records). Has to live in this project for the generator to find it.
6. `Errors.cs`: hand-built JSON error responses (401 + `WWW-Authenticate: Bearer`, 404, 403, 422 for the list query) because the framework's helpers are plain text.
7. Finding namespaces (`LaraNet.Core.Auth`, `LaraNet.Core.Routing`) via reflection over the package DLL, because the README snippets omit `using` lines.

## Metrics

- Start 10:54:19. First working endpoint 10:56:01. Contract complete 10:56:09.
- **Minutes to first working endpoint: 1.7 (1m42s).** **Minutes to contract complete: 1.8 (1m50s), first contract run passed.** Caveat: these are the times of an AI agent that writes files in one shot; a human would take longer in absolute terms. The relative signal is that there was only one blocking problem (namespaces, about 1 minute with a reflection tool; in an IDE the "add using" quick fix would likely have found them instantly) and zero runtime surprises against the contract.
- Total minutes logged against friction items: ~4 (1 setup, 1 namespaces, 1 `SetUser` namespace, 1 self-inflicted pkill), plus ~1 for the harness start glitch.
- Handwritten files: 10 (plus FRICTION.md). Non-blank lines (`grep -cv '^\s*$'`):

  | File | Lines | Kind |
  |---|---|---|
  | IssueTracker.LaraNet.csproj | 16 | setup (scaffolded by `dotnet new` + package/reference + 2 props) |
  | Program.cs | 14 | setup |
  | AppServiceProvider.cs | 19 | setup |
  | AppJsonContext.cs | 11 | setup (JSON metadata) |
  | Errors.cs | 15 | setup (error formatting) |
  | Controllers.cs | 48 | feature |
  | Requests.cs | 13 | feature (form requests) |
  | Authenticate.cs | 16 | feature (middleware) |
  | IssueBinder.cs | 8 | feature (route model binding) |
  | IssuePolicy.cs | 8 | feature (policy) |
  | **Total** | **168** (152 C#, 16 csproj) | |

- Places each route is declared: **1** for every route (`GET /health`, `GET /issues`, `GET /issues/{issue:int}`, `POST /issues`, `PUT /issues/{issue:int}`), in the controller attribute. Middleware for POST/PUT is declared once each as `[Middleware<Authenticate>]` next to the route. If I had used explicit mapping (variant C), every route would be declared in 2 places (attribute + `router.X(...)`), and the two can silently disagree.
- Setup steps: see "Handwritten setup" above (7 items; items 1-6 are code/config, item 7 is the namespace hunt).
- Mismatched route parameter: **no build error, no startup error, runtime 500 on valid requests only** in all four variants; 422 validation still worked, so the endpoint looked half-alive. Diagnosis ~1 minute each with generated files emitted; variants A/B/D produce a misleading DI message (`No service for type 'IssueTracker.Domain.Issue' has been registered.` / `'System.Int32'`), variant C names the missing parameter (`Route parameter 'issue' is missing or not a valid Int32.`).

### Top 3 improvements for a new user

1. **Catch route-parameter name mismatches at build/startup.** The generator should warn (ideally error) when a template parameter (`{issueId}`) is not consumed by any action parameter, and when an action parameter of a primitive type or of a type with a registered-looking binder shape falls back to `GetRequiredService<T>()` (`int`, `Issue`). For explicit mapping, `router.Put(template, dispatcher)` should validate at map time that the template supplies the route names the dispatcher reads (the generator knows them) and throw at startup. Today all four variants compile cleanly and fail as 500s at request time, three of them (A, B, D) with a message that points at DI instead of routing.
2. **Make the README copy-pasteable.** Add `using` lines (or a namespace table) to every snippet: `LaraNet.Core.Auth` for `SetUser`/`TryGetUser`/`IResourcePolicy`/`PolicyResult`/`AddPolicy`, `LaraNet.Core.Routing` for `IRouteModelBinder`/`AddRouteModelBinder`/`FromBody`/`Middleware<T>`. Document the APIs that every real app needs but the README omits: `request.Query(name)`, `PolicyResult.IsAllowed/Reason/StatusCode`, `request.GetUser<T>()`, how to pass a port from the command line. Ship an XML doc file in the package so IDE hovers work.
3. **Let apps shape the framework's own error responses.** `Response.Unauthorized()/Forbidden()/NotFound()` are plain text, the route-model-binding miss is a frozen plain-text `Not Found`, and the router's own 404 is plain text with no documented hook. Every JSON API will re-implement these (I wrote `Errors.cs` and a nullable `Issue?` + null check in every bound action). A JSON variant of the helpers (with `WWW-Authenticate` for 401), a per-binder "not found" response, and a binding for the authenticated user (`[CurrentUser] User user`) would remove most of the remaining boilerplate.
