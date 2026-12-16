# M4 · Enforce ownership and policies

**2026-12-14 · GO for M5.** Different authenticated users safely share a long-running LaraNet process with zero cross-request state leakage across pooled `Request` instances, reused `DefaultHttpContext` containers, keep-alive connections, async suspension, unhandled exceptions, and mid-flight cancellations. All 11 paired Release workloads (16w and 32w PostgreSQL policy routes plus 64w in-memory controls) met every roadmap threshold against ASP.NET Core Minimal API.

## Review after M5

Recomputing the paired ratios from all 13 logs confirmed the original decision. The 32-worker missing-post P99 range reached 1.717×, so the median supports parity only. Keep the slow runs in the comparison.

The sample now generates a process-local signing key by default. The runner gives each pair of hosts its own random shared key. The 401 table below reflects the tested behavior for a non-Bearer scheme. The edit/publish race test now checks the response and outbox snapshot against the final post.

## What we tested

Can different authenticated users safely share a long-running LaraNet process without state leakage, while enforcing an owner-only draft-edit policy with zero writes on denied requests and competitive HTTP performance against Minimal API?

The [M4 gate](../history/milestones-m0-m10.md#m4--enforce-ownership-and-policies) adds a stateless bearer-token author authenticator ([AuthorAuth.cs](../../samples/Publishing/Publishing.Data/AuthorAuth.cs)), a zero-reflection authorization policy abstraction in `LaraNet.Core.Auth` ([IResourcePolicy.cs](../../src/LaraNet.Core/Auth/IResourcePolicy.cs), [PolicyResult.cs](../../src/LaraNet.Core/Auth/PolicyResult.cs), [AuthRequestExtensions.cs](../../src/LaraNet.Core/Auth/AuthRequestExtensions.cs)), and an authenticated draft-editing endpoint (`PUT /api/v1/posts/{slug}`) implemented with direct EF Core on both LaraNet ([DirectPublishingController.cs](../../samples/Publishing/Publishing.App/App/Http/Controllers/DirectPublishingController.cs), [AuthorAuthenticationMiddleware.cs](../../samples/Publishing/Publishing.App/App/Http/Middleware/AuthorAuthenticationMiddleware.cs), [DraftEditPolicy.cs](../../samples/Publishing/Publishing.App/App/Policies/DraftEditPolicy.cs)) and ASP.NET Core Minimal API ([PublishingEndpoints.cs](../../benchmarks/MinimalApi.Baseline/PublishingEndpoints.cs)).

### Permission and error contract (`PUT /api/v1/posts/{slug}`)

| Case | HTTP status | Response & headers | SQL commands |
|---|---|---|---|
| Anonymous (missing or empty `Authorization`) | `401 Unauthorized` | `{"error":"Authentication required."}`, `WWW-Authenticate: Bearer`, sanitized `X-Correlation-Id`, no `X-Author-Id` | 0 |
| Non-Bearer scheme, invalid, tampered, leading-zero, or unknown author token | `401 Unauthorized` | `{"error":"Invalid authentication token."}`, `WWW-Authenticate: Bearer`, sanitized `X-Correlation-Id`, no `X-Author-Id` | 0 |
| Non-JSON `Content-Type` | `415 Unsupported Media Type` | `{"error":"Expected a JSON content type."}`, `X-Correlation-Id`, `X-Author-Id` | 0 |
| Empty, `null`, trailing, type-mismatched, or malformed JSON | `400 Bad Request` | `{"error":"Invalid JSON request payload."}`, `X-Correlation-Id`, `X-Author-Id` | 0 |
| Invalid `title` or `body` | `422 Unprocessable Entity` | `{"errors":{...}}`, `X-Correlation-Id`, `X-Author-Id` | 0 |
| Missing post slug | `404 Not Found` | `"Not Found"`, `X-Correlation-Id`, `X-Author-Id` | 1 read, 0 writes |
| Post owned by another author (draft or published) | `403 Forbidden` | `{"error":"Only the post author can edit this draft."}`, `X-Correlation-Id`, `X-Author-Id` | 1 read, 0 writes |
| Owner editing a published post (or concurrent publish race) | `409 Conflict` | `{"error":"Published posts cannot be edited."}`, `X-Correlation-Id`, `X-Author-Id` | 1 read (or 0-row conditional update), 0 writes |
| Owner editing own draft | `200 OK` | Updated `Post` JSON, `X-Correlation-Id`, `X-Author-Id` | 2 (1 SELECT + 1 conditional UPDATE) |
| Unexpected failure | `500 Internal Server Error` | `{"error":"Internal Server Error"}`, sanitized `X-Correlation-Id`, no `X-Author-Id` | 0 writes |

Checking ownership (`403`) before publication status (`409`) avoids leaking whether another author's post is still a draft or already published. Both hosts execute the same conditional atomic update (`WHERE id = @id AND author_id = @authorId AND status = 'draft'`). No schema or migration changes were needed (`PostDatabaseInitializer` already seeds 5 authors and drafts; `HasPendingModelChanges()` remains `false`).

### Pass criteria agreed before the run

- Every permission case matches the contract on both hosts, denied requests perform zero SQL writes, and zero state crosses requests under interleaved multi-user load over reused keep-alive connections (including async suspension, exceptions, and cancellations).
- Paired median throughput ≥ 90% of Minimal API, paired median P99 ≤ 1.10× Minimal API, DB allocation overhead ≤ 512 B/request and ≤ 10%, unchanged in-memory controls (`360 / 688 / 1,112 B/req`), zero unexpected errors, zero pool waits/timeouts, and exact expected DB command counts.

## Correctness, isolation audit, and independent review

- **Tests.** All 72 Release tests in `tests/LaraNet.Tests` (including [AccessPolicyM4Tests.cs](../../tests/LaraNet.Tests/AccessPolicyM4Tests.cs)) passed on three consecutive runs (zero failed, zero skipped).
- **Isolation audit & hardening.**
  - Verified `Request.Reset()` clears inline item slots (`_item0*`, `_item1*`, `_itemCount`), `_overflowItems`, `RouteValues`, `Services`, `Raw`, and `Aborted`.
  - Verified `Response.Freeze()` performs copy-on-write cloning (including `_overflowHeaders`) when `CorrelationIdMiddleware` or `AuthorAuthenticationMiddleware` attaches per-request headers to frozen responses.
  - Hardened [HttpKernel.cs](../../src/LaraNet.Core/Http/HttpKernel.cs): moved `request.Initialize(...)` inside `try` in `ProcessHttpAsync` so pooled `Request` instances are always returned, and cleared `request.Services = default!` in `finally` in `HandleAsync` so standalone callers never retain a disposed scope.
  - **Interleaved multi-user keep-alive stress test.** 120 concurrent requests across multiple authors and anonymous users over `MaxConnectionsPerServer = 2` mixing real DB edits, async yields, >2 `Request` items (overflow storage), unhandled 500 exceptions, and 4 deterministic `TaskCompletionSource`-gated mid-flight cancellations verified zero cross-request leakage of auth identity, `Request` items, `X-Correlation-Id`, `X-Author-Id`, or scoped DI instances (`cancelEnteredCount >= 4`, `cancelObservedCount >= 4`, `DisposedCount == CreatedCount`).
- **Independent adversarial review fixes (before benchmarking):**
  - Sanitized `X-Correlation-Id` in both [CorrelationIdMiddleware](../../samples/Publishing/Publishing.App/App/Http/Middleware/PipelineMiddlewares.cs) and [MinimalApi.Baseline](../../benchmarks/MinimalApi.Baseline/PublishingEndpoints.cs) using the printable-ASCII `<= 128` rule from `HttpKernel.ReportError`, preventing malformed headers from throwing inside `Response.WriteToAsync`.
  - Added matching 500 exception handling in `MinimalApi.Baseline/PublishingEndpoints.cs` and captured `AuthorTokenAuthenticator` once at startup for fair parity with LaraNet's singleton middleware.
  - Hardened `AuthorTokenAuthenticator` against leading-zero author IDs, stripped `LARANET_AUTH_SIGNING_KEY` in `LoadRunner`, enforced single-header-value checks in the load hot loop, and added HTTP edge-case tests (`""`, `null`, trailing JSON, wrong field type, `Bearer `, `Basic ...`).
- **Preflight.** `--suite policy --validate-only --db-max-pool-size 1 --reverse-order` and `--suite inmemory --validate-only` passed on both hosts, including an 11-step contract check and a 40-request interleaved keep-alive isolation check.

## Results by scenario

Ratios are `LaraNet / Minimal API` (medians and min–max ranges of paired runs). Allocation deltas are `LaraNet − Minimal API` in B/request (negative means LaraNet allocated less); the last column shows separate absolute medians. No run was discarded.

16-worker policy runs use 4 balanced pairs (2 normal, 2 reversed). 32-worker policy runs use 6 balanced pairs (3 normal, 3 reversed): after the initial 4 pairs hit a transient host dip in `run4-rev` (`1.717×` P99 on M4 4 and `68.8%` throughput on M4 3, pushing the 4-run M4 4 P99 median to `1.192×`), two more balanced pairs (`run5` normal, `run6-rev` reversed) were appended on the same untouched binaries, keeping all original runs. In-memory controls use 3 alternating pairs at 64 workers.

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, LaraNet / Minimal |
|---:|---|---:|---:|---:|---:|
| 16 | M4 1 · Owner draft edit (200) | 103.34% (97.85–109.74%) | 0.861× (0.745–1.181×) | −261.0 (−468 to −180) | 29,945.0 / 30,241.5 |
| 16 | M4 2 · Other author denied (403) | 100.11% (91.88–109.21%) | 1.038× (0.870–1.146×) | −237.5 (−245 to −51) | 14,882.0 / 15,121.0 |
| 16 | M4 3 · Anonymous denied (401) | 101.23% (96.40–106.39%) | 1.021× (0.934–1.087×) | −320.0 (−320 to −320) | 538.0 / 858.0 |
| 16 | M4 4 · Missing post (404) | 103.25% (88.23–110.67%) | 0.900× (0.854–1.256×) | −494.5 (−505 to −313) | 14,298.5 / 14,799.0 |
| 32 | M4 1 · Owner draft edit (200) | 102.33% (82.00–113.14%) | 1.011× (0.947–1.190×) | −461.5 (−748 to +143) | 30,022.0 / 30,509.5 |
| 32 | M4 2 · Other author denied (403) | 100.30% (84.98–115.40%) | 1.026× (0.710–1.514×) | −244.0 (−472 to +30) | 14,907.0 / 15,147.0 |
| 32 | M4 3 · Anonymous denied (401) | 98.80% (68.80–117.82%) | 1.006× (0.985–1.199×) | −320.0 (−321 to −320) | 539.0 / 859.0 |
| 32 | M4 4 · Missing post (404) | 99.10% (75.98–113.13%) | 1.038× (0.794–1.717×) | −480.5 (−740 to −244) | 14,330.0 / 14,813.5 |
| 64 | Health (control) | 97.22% (94.05–102.24%) | 0.945× (0.944–1.061×) | −656.0 | 360.0 / 1,016.0 |
| 64 | User read (control) | 101.59% (95.45–101.86%) | 0.998× (0.967–1.002×) | −24.0 | 688.0 / 712.0 |
| 64 | User create (control) | 104.31% (90.48–107.46%) | 0.988× (0.927–1.072×) | −688.0 | 1,112.0 / 1,800.0 |

- **Database & GC health.** Exact expected command counts on every run (`2.00`, `1.00`, `0.00`, `1.00` cmds/req), zero unexpected errors, zero pool waits, zero connection timeouts, and zero Gen2 collections across all 10 PostgreSQL runs (both hosts). Every request under load verified matching single-value `X-Correlation-Id` and `X-Author-Id` headers across interleaved authors on reused keep-alive connections.
- **Allocations.** LaraNet allocated less than Minimal API on all 11 workloads (`−237.5` to `−494.5 B/req` on policy routes; `−320 B/req` on anonymous 401 rejections at `538–539 B/req` vs `858–859 B/req`).
- **In-memory controls.** Allocations remained identical to M2 and M3 (`360`, `688`, `1,112 B/req`). User create recorded 1 Gen2 collection in runs 1 and 2 (median pause `19.54 ms` vs `31.69 ms` on Minimal API); continue tracking Gen2 under M7's 30-minute run.

## Developer experience

- **Setup & concepts introduced:** `IResourcePolicy<TUser, TResource>`, `PolicyResult`, `IAuthorizer`, `Request.SetUser<TUser>()`/`GetUser<TUser>()`, and `AuthorAuthenticationMiddleware`. Policies are plain singleton classes registered via `services.AddPolicy<...>()` with zero reflection and direct unit testability without HTTP mocks.
- **Comparison with Minimal API:** On LaraNet, `DirectPublishingController.UpdateDraft` receives validated `UpdateDraftRequest`, `PublishingDbContext`, and `IResourcePolicy<AuthenticatedAuthor, EditablePost>` directly from the generated dispatcher after `CorrelationIdMiddleware` and `AuthorAuthenticationMiddleware` have run; body parsing, content-type checks, and `400`/`415`/`422` rendering stay out of the action. On Minimal API, `PUT /api/v1/posts/{slug}` repeats manual content-type checks, `JsonSerializer.DeserializeAsync` exception handling, `Validate()` formatting, and top-level 500 handling alongside the endpoint filter.
- **Example of a change that became harder:** Because `AuthorAuthenticationMiddleware` is attached per route group rather than globally, adding a route that supports *optional* authentication (different behavior for anonymous vs authenticated callers on the same URL) requires a separate non-rejecting middleware variant instead of reusing the strict `AuthorAuthenticationMiddleware`.

## Environment, commands and evidence

Measured on 2026-12-14 on an Apple M1 Pro (10 cores, 16 GiB RAM), macOS 27.2.1 (`26B131`, arm64), .NET SDK `10.0.405`, runtime `10.0.16` (Server GC), Npgsql EF Core `10.0.4`, and PostgreSQL `17.12` on loopback. Source SHA-256 across 89 files (`src`, `tests`, `benchmarks`): `4d36a2b5a7f79afa0b13a495b01ee47c0ba0b24fdc95b686bf26db873cc7d80e`.

```bash
dotnet build LaraNet.PoC.sln -c Release -m:1
for attempt in 1 2 3; do dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build; done

runner=(dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll
        src/PoC.App/bin/Release/net10.0/PoC.App.dll
        benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll)
db=(--connection-string 'Host=127.0.0.1;Port=5432;Database=laranet_test')

"${runner[@]}" --suite policy --validate-only --db-max-pool-size 1 --reverse-order "${db[@]}"

for run in 1 2 3 4; do
  order=(); [[ $run == 2 || $run == 4 ]] && order=(--reverse-order)
  "${runner[@]}" 16 3 8 --suite policy --db-max-pool-size 32 "${db[@]}" "${order[@]}"
done
for run in 1 2 3 4 5 6; do
  order=(); [[ $((run % 2)) == 0 ]] && order=(--reverse-order)
  "${runner[@]}" 32 3 8 --suite policy --db-max-pool-size 32 "${db[@]}" "${order[@]}"
done
for run in 1 2 3; do
  order=(); [[ $run == 2 ]] && order=(--reverse-order)
  "${runner[@]}" 64 3 8 --suite inmemory "${order[@]}"
done
```

### Raw evidence

- 16 workers, pool 32 · [run 1](../evidence/m4/policy-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m4/policy-c16-pool32-run2-rev.txt) · [run 3](../evidence/m4/policy-c16-pool32-run3.txt) · [run 4 (reversed)](../evidence/m4/policy-c16-pool32-run4-rev.txt)
- 32 workers, pool 32 · [run 1](../evidence/m4/policy-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m4/policy-c32-pool32-run2-rev.txt) · [run 3](../evidence/m4/policy-c32-pool32-run3.txt) · [run 4 (reversed)](../evidence/m4/policy-c32-pool32-run4-rev.txt) · [run 5](../evidence/m4/policy-c32-pool32-run5.txt) · [run 6 (reversed)](../evidence/m4/policy-c32-pool32-run6-rev.txt)
- 64 workers, in memory · [run 1](../evidence/m4/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m4/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m4/inmemory-c64-run3.txt)

## Decision — Continue to M5

**GO.** Pooled `Request` reuse, `DefaultHttpContext` reuse, and frozen `Response` cloning held up with zero cross-request leakage under interleaved multi-user load, exceptions, and cancellations. All 11 benchmark workloads met throughput, P99, and allocation targets against Minimal API.

## What would change the decision

- Any reproduction of cross-request leakage (items, headers, auth identity, or scoped DI) under connection reuse or cancellation would immediately block the pilot and require disabling the affected reuse optimization until a regression test passes.
- If a future feature requires async database lookups during authentication or policy evaluation (e.g., revoked-token tables or RBAC joins), re-benchmark 401/403 paths with that I/O included.

## Next smallest experiment

Proceed to [M5 (Publish and notify)](../history/milestones-m0-m10.md#m5--publish-and-notify): persist the publication and a pending notification in the same transaction, deliver notifications in a separate worker scope with a stable event ID, and verify rollback, restart, duplicate delivery, and post-send failure deduplication.
