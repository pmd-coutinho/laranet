# M6 issue tracker: HTTP contract

Two applications implement this contract: `IssueTracker.LaraNet` (built from the local LaraNet packages) and `IssueTracker.MinimalApi` (ASP.NET Core Minimal API). Both use `IssueTracker.Domain` for the store, the demo users and the validation rules. Only the HTTP layer differs.

`contract_check.py` is the executable version of this document. An application is complete when `python3 contract_check.py http://127.0.0.1:5080` passes against a freshly started process.

## Running

- `dotnet run -c Release -- --port 5080` starts the application on `http://127.0.0.1:5080`. `--port` is the only argument. The default port is 5080.
- Register `InMemoryIssueStore.CreateSeeded()` as the singleton `IIssueStore`. It holds 200 issues: odd ids belong to Alice (id 1), even ids to Bob (id 2).
- Authentication is a static bearer token (`DemoUsers.FromAuthorizationHeader`). `Bearer alice-token` is Alice and `Bearer bob-token` is Bob.
- Serialize JSON with camelCase property names. Use the domain records (`Issue`, `IssueList`, `ErrorResponse`) for response bodies.

## Endpoints

| Route | Auth | Success |
|---|---|---|
| `GET /health` | none | 200 `text/plain` body `OK` |
| `GET /issues?status=&limit=` | none | 200 `{"items":[Issue, ...]}`, newest first |
| `GET /issues/{id}` | none | 200 `Issue` |
| `POST /issues` | bearer | 201 `Issue`, header `Location: /issues/{id}` |
| `PUT /issues/{id}` | bearer, owner only | 200 updated `Issue` |

`{id}` is an integer. A non-integer id returns 404 (any body).

### `GET /issues`

`status` is optional (`open` or `closed`). `limit` is optional, an integer from 1 to 100, default 20. Validate both with `IssueRules.ValidateListQuery`. Invalid values return 422 with the errors it returns. Both keys take a single value. Repeated keys are invalid even if one entry is empty. A supplied limit must contain only decimal digits. Signs, whitespace, NUL and an empty value are invalid. Return domain validation errors first, then binding errors in declaration order (`status`, `limit`). For example, a repeated `status` with `limit=0` reports `limit` first because it parsed successfully and failed range validation.

### `POST /issues`

Body: `{"title": string, "description": string?, "priority": "low"|"normal"|"high"}`. Validate with `IssueRules.ValidateCreate`. The owner is the authenticated user. `description` may be omitted and is then stored as an empty string.

### `PUT /issues/{id}`

Body: `{"title", "description"?, "priority", "status": "open"|"closed"}`. This is a full replacement, validated with `IssueRules.ValidateUpdate`. Only the owner may update (`IssueRules.CanUpdate`).

## Errors

All error bodies are JSON. Messages are fixed (see `IssueMessages` and `IssueRules`).

| Case | Status | Body |
|---|---|---|
| Missing or unknown bearer token on POST/PUT | 401 | `{"error":"Authentication required."}` plus `WWW-Authenticate: Bearer` |
| Content type is not JSON (`application/json`, with or without a charset) | 415 | `{"error":"Expected a JSON content type."}` |
| Empty body, malformed JSON, trailing data, `null` or a field of the wrong JSON type | 400 | `{"error":"Invalid JSON request payload."}` |
| Validation failure (body or list query) | 422 | `{"errors":{"field":["message"]}}` |
| Issue does not exist | 404 | `{"error":"Issue not found."}` |
| Authenticated user is not the owner (PUT) | 403 | `{"error":"Only the issue owner can update it."}` |

Checks run in this order: authentication, then the body (415, 400, 422), then existence (404), then ownership (403). A rejected request must not change the store.

## Outside the contract

`contract_check.py` covers the behavior above. The two applications are known to differ where this file is silent; none of these paths is exercised by the benchmark:

- **Bind address.** LaraNet's `RunAsync` listens on all interfaces; the Minimal API app listens on `127.0.0.1`. The benchmark connects over loopback to both.
- **Unknown method on a known path** (for example `DELETE /issues/1`): LaraNet answers 404, ASP.NET Core routing answers 405.
- **Path case.** LaraNet matches literal segments case-sensitively (`/Issues` is 404); ASP.NET Core matches case-insensitively.
- **Body property names.** Both accept `"Title"` as well as `"title"` (the LaraNet app sets `PropertyNameCaseInsensitive`). Non-UTF-8 request bodies are not specified.

## Experiment protocol (M6)

Each application is built by a developer who did not write LaraNet.

- **LaraNet developer.** Follow only the package README (`LaraNet.PoC/src/LaraNet.Core/README.md`, also inside the `.nupkg`), this file and `IssueTracker.Domain`. Compiler output and the files the generator writes into your own `obj/` folder are fair game. Do not read LaraNet's source, tests, benchmarks or docs.
- **Minimal API developer.** Use this file, `IssueTracker.Domain` and your knowledge of ASP.NET Core. Do not read any LaraNet code, including `benchmarks/MinimalApi.Baseline`.

Both developers keep `FRICTION.md` in their application folder:

1. Timestamps (`date -u +%H:%M:%S`) for start, first working endpoint (`GET /health` and `GET /issues` return 200 through curl), and contract complete.
2. Every build error, runtime surprise or documentation gap, with the minutes it cost and the workaround.
3. Handwritten setup: every step that is not feature code (project file edits, registrations, `Program.cs` wiring, JSON metadata, error formatting).
4. **The mismatched route parameter.** After the contract passes, rename the route parameter in exactly one place so the route template and the handler disagree (for example the template says `{issueId}` and the handler parameter is still `id`). Build and run. Record what happened (build error, startup error, wrong status at runtime, silent misbehavior), the exact message and how long the diagnosis took. Then revert.
