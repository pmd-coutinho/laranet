# FRICTION.md: IssueTracker.MinimalApi

Developer: Minimal API reference implementation (ASP.NET Core, .NET SDK 10.0.404, no third-party packages).

## Timestamps (UTC)

- Start: 10:54:38 (read SPEC.md, domain and contract_check.py first)

## Design decisions (decided up front, before writing code)

- **401**: a small `AuthenticationHandler` for the static bearer tokens plus `RequireAuthorization()` on POST/PUT.
  The authorization middleware runs before the endpoint, which gives "auth before body" for free. The 401 JSON body
  and `WWW-Authenticate: Bearer` are written in an overridden `HandleChallengeAsync`.
  Trade-off: more ceremony than an endpoint filter, but a filter cannot work here: Minimal API binds (and rejects) the
  `[FromBody]` parameter *before* endpoint filters run, so a filter would answer 400/415 to anonymous callers.
- **415/400**: keep typed `[FromBody]` DTO parameters, set `RouteHandlerOptions.ThrowOnBadRequest = true` (default is
  only true in Development) and translate `BadHttpRequestException` to the contract bodies in an `IExceptionHandler`.
  Trade-off: exceptions as control flow for bad input (slower on the error path) and a single global mapping
  (any 400 thrown by binding becomes "Invalid JSON request payload."), versus reading the body by hand in every
  handler (more code, loses typed parameters and OpenAPI metadata). Default behaviour is an empty 400/415 body.
- **422/404/403**: plain handler code with `TypedResults` (`UnprocessableEntity(new ValidationErrors(...))`,
  `NotFound(new ErrorResponse(...))`, `Json(..., statusCode: 403)`), in the contract order.
- **Non-integer id**: `{id:int}` route constraint, so routing returns 404.
- **JSON**: `JsonSerializerContext` (Web defaults = camelCase) inserted at the front of `ConfigureHttpJsonOptions`'
  resolver chain.
- **Port**: `--port` is read through the command-line configuration provider (`builder.Configuration["port"]`) and
  passed to `UseUrls`. No launchSettings.json so `dotnet run` cannot override it.

## Friction log

1. **Startup exception: `UseExceptionHandler()` without `AddProblemDetails()`** (1 min). Registering an
   `IExceptionHandler` with `AddExceptionHandler<T>()` is not enough; the parameterless `app.UseExceptionHandler()`
   throws at startup: `InvalidOperationException: An error occurred when configuring the exception handler middleware.
   Either the 'ExceptionHandlingPath' or the 'ExceptionHandler' property must be set in 'UseExceptionHandler()'. ...
   or configure to generate a 'ProblemDetails' response in 'service.AddProblemDetails()'.` The message names the fix.
   Workaround: `builder.Services.AddProblemDetails()` (an extra registration that exists only to satisfy this check).
2. **415 comes from routing, not binding, and skips authorization** (3 min). First contract run: 2 failures,
   `POST/PUT text/plain -> 415` with an empty body. `ThrowOnBadRequest` did not help because the request never reached
   the handler. Debug logging (`Logging__LogLevel__Default=Debug`) showed `Request matched endpoint '415 HTTP Unsupported
   Media Type'`: the `[FromBody]` parameter adds `IAcceptsMetadata` (application/json) and the routing
   `AcceptsMatcherPolicy` selects a synthetic 415 endpoint. That endpoint has no authorization metadata, so an
   *anonymous* text/plain POST also got 415 instead of 401 (verified with curl; contract_check does not cover this
   case, SPEC's check order does). Workaround: per-endpoint `.WithMetadata(new AcceptsMetadata([]))` (wrapped in a
   small `CheckContentTypeAfterAuth()` extension) so routing ignores the content type and body binding (after auth)
   throws `BadHttpRequestException` with status 415, which `JsonBodyExceptionHandler` maps. Trade-off: relies on knowing
   the matcher policy reads the *last* `IAcceptsMetadata`; OpenAPI would lose the request content type (not used here).
3. **Defaults for bad bodies are empty responses** (0 min, known in advance). In Production, bad JSON / missing body
   returns an empty 400, wrong content type an empty 415; `BadHttpRequestException` is only thrown in Development
   unless `RouteHandlerOptions.ThrowOnBadRequest = true`. All five 400 cases (malformed, empty, `null`, wrong type,
   trailing data) passed on the first run once it was on.
4. **Minor surprise: error-path headers** (0 min). Responses written through the exception handler carry
   `Cache-Control: no-cache,no-store`, `Pragma: no-cache`, `Expires: -1`. Harmless for the contract.
5. **Environment, not framework: shared scratch directory** (1 min). My helper script used `server.log`/`server.pid`
   in a scratch folder that the parallel developer's tooling also used; one restart read the other app's pid/log.
   Moved my files to a private subfolder and only kill by the 5081 listener.

Timestamps continued:

- First working endpoint (`GET /health` and `GET /issues` 200 via curl): 10:57:06 (after friction item 1)
- Contract complete (all checks pass on a fresh process): 10:59:44 (after friction item 2)
- The code compiled on the first `dotnet build` (0 build errors, 0 warnings).

## Mismatched route parameter experiment (11:00:03 to 11:01:00)

Change: `issues.MapPut("/{id:int}", Update)` became `issues.MapPut("/{issueId:int}", Update)`; the handler still
declares `int id`. Nothing else changed.

- **Build**: succeeded, `0 Warning(s)`, `0 Error(s)` (also with `--no-incremental`). No ASP0xxx analyzer diagnostic
  (the handler is a method group).
- **Startup**: no exception, nothing logged.
- **Runtime**: Minimal API silently re-infers `int id` as a *query string* parameter (it is no longer a route value).
  - `PUT /issues/8` (Bob, valid JSON body) -> `400 {"error":"Invalid JSON request payload."}`. The body is misleading:
    the request JSON is fine. Binding threw `BadHttpRequestException` (400) with the message
    `Required parameter "int id" was not provided from query string.`, and my global `JsonBodyExceptionHandler` maps
    every binding 400 to the contract's JSON message. Without `ThrowOnBadRequest` it would be an empty 400.
  - `PUT /issues/8?id=8` -> `200`, issue 8 updated (works by accident).
  - `PUT /issues/8?id=7` -> `403 {"error":"Only the issue owner can update it."}`: the URL path id is ignored and the
    query string decides which issue is checked/updated. Silent misbehaviour.
  - A request with an invalid body would still get 422, because the handler validates before using `id`.
- **Logs**: nothing at Warning. Even at `Logging__LogLevel__Default=Debug` the only clue is the endpoint display name
  `HTTP: PUT /issues/{issueId:int} => Update` and `Request finished ... 400`; the exception is not logged because the
  `IExceptionHandler` handled it (.NET 10 suppresses diagnostics for handled exceptions). I had to add a temporary
  `Console.Error.WriteLine(badRequest.Message)` in the handler to see the real reason.
- **Diagnosis time**: about 1 minute, but only because I expected the query-string fallback before running it. Someone
  who did not know RDF's inference rules would be chasing a "JSON" error that does not exist; the real message is
  only visible if the exception handler logs it.
- **Revert**: template restored to `{id:int}`; rebuild (0 warnings) and fresh contract run: all checks passed (11:01:00).
  Also re-verified by hand: anonymous `PUT text/plain` -> 401, authenticated `PUT` without content type -> 415.

## Metrics

- Start 10:54:38, first working endpoint 10:57:06, contract complete 10:59:44.
- **Minutes to first working endpoint**: 2.5 (10:54:38 -> 10:57:06).
- **Minutes to contract complete**: 5.1 (10:54:38 -> 10:59:44). Two contract runs (first: 2 failures, both 415 bodies).
- **Handwritten files**: 6 (161 non-blank lines, `grep -cv '^\s*$'`)
  - `IssueTracker.MinimalApi.csproj`: 11
  - `Program.cs`: 24
  - `AppJsonContext.cs` (request DTOs + `JsonSerializerContext`): 14
  - `DemoBearerHandler.cs` (authentication handler, 401 body, principal -> `User`): 34
  - `JsonBodyExceptionHandler.cs` (400/415 bodies): 20
  - `IssueEndpoints.cs` (route group, 4 routes, handlers, `CheckContentTypeAfterAuth`): 58
  - (plus this FRICTION.md, not counted)
- **Places each route is declared**: 1 per route (the `Map*` call in `IssueEndpoints.MapIssues`, with the `/issues`
  prefix in one `MapGroup`). Per-route policies (`RequireAuthorization()`, `CheckContentTypeAfterAuth()`) chain on the
  same line. The `{id}` parameter name lives in 2 places for `GET`/`PUT /issues/{id}` (template + handler parameter),
  and they are not cross-checked at build or startup (see experiment). The `/issues/{id}` path is also hand-built for
  the `Location` header in `Create`.
- **Handwritten setup steps** (not feature code):
  1. Project file: Web SDK, net10.0, ProjectReference to the domain.
  2. `--port`: `builder.Configuration.GetValue("port", 5080)` + `builder.WebHost.UseUrls(...)`.
  3. Quiet logging: `builder.Logging.SetMinimumLevel(LogLevel.Warning)`.
  4. Source-generated JSON: `JsonSerializerContext` with Web defaults and 6 `[JsonSerializable]` types, inserted at the
     front of `ConfigureHttpJsonOptions(...).SerializerOptions.TypeInfoResolverChain`.
  5. Request DTO records for POST/PUT bodies (nullable properties so the domain validator, not the binder, reports
     missing fields).
  6. `RouteHandlerOptions.ThrowOnBadRequest = true` so binding failures throw in Production too.
  7. `IExceptionHandler` mapping `BadHttpRequestException` to the 415/400 bodies, plus `AddExceptionHandler<T>()`,
     `AddProblemDetails()` (required by the middleware) and `app.UseExceptionHandler()`.
  8. `AcceptsMetadata([])` override on POST/PUT so routing does not short-circuit to an empty 415 before authorization.
  9. Authentication handler for the demo bearer tokens: `HandleAuthenticateAsync` (claims), `HandleChallengeAsync`
     (401 body + `WWW-Authenticate: Bearer`), and a claims -> domain `User` mapping.
  10. `AddAuthentication(...).AddScheme<...>()`, `AddAuthorization()`, `UseAuthentication()`, `UseAuthorization()`,
      `.RequireAuthorization()` on POST/PUT.
  11. `AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded())`.
  12. Route group `MapGroup("/issues")` in a `MapIssues` extension method.
  13. `{id:int}` route constraint so non-integer ids 404 in routing.
