# M19 phase 1 review: findings

**2026-12-15 · Independent adversarial review** of the uncommitted M19 phase 1 work (testing helpers, factories,
seeders, `RefreshDatabase`, adoption rewrites) in the `m19-testing` worktree, on top of `main` at `cc74679`.

**Counts:** 0 critical, 8 major, 11 minor, 2 nits.

**Method.**
- I read every new and changed file.
- I compared semantics with `laravel/framework` 12.x source, fetched from GitHub on 2026-12-15:
  - `Testing/Fluent/AssertableJson.php`, `Concerns/Has.php` and `Concerns/Interaction.php`;
  - `Testing/AssertableJsonString.php` and `Testing/TestResponse.php`;
  - `Database/Eloquent/Factories/Factory.php`, `BelongsToRelationship.php` and `Sequence.php`.
- I wrote two throwaway probes outside the repository:
  - an HTTP probe: an app plus `TestApplication`, also served on raw Kestrel on port 19455 and compared over a socket;
  - a database probe: EF Core and factories on a `RefreshDatabase` schema in `laranet-pg`. The schema was dropped
    afterwards, and no `laranet_test_%` schema is left.
- Every dotnet command ran under `taskset -c 0-7,10-31`.

Verdicts:
- **CONFIRMED** means a probe or test run reproduced the finding, or the code path has only one possible outcome and
  the Laravel source is quoted.
- **PLAUSIBLE** means the scenario follows from the code but was not executed.

---

## Major

### 1. `AssertInertia` passes on a response that crashed after `Inertia.Render`, such as a 500 error page

- **Where:** `src/LaraNet.Testing/TestResponse.Views.cs:125-135` (`InertiaPage()`). On a first visit, the page comes
  from `InertiaRequestState.Get(Request)`. That is the page object the action produced, not what the response
  carries. Neither `InertiaPage()` nor `AssertInertia` checks that the response is the Inertia view.
- **Reproduction** (HTTP probe, `I2`/`I3`): a web route runs `await Inertia.Render(request, page)` and then throws.
  The kernel answers 500 with the HTML error page. Then
  `(await app.GetAsync("/throws-after-render")).AssertInertia(p => p.Component("Dashboard"))` **passes**. The same
  happens when the root view itself throws while rendering.
- **Expected:** fail. inertia-laravel's `AssertableInertia::fromTestResponse` reads the view data of the response
  (`$response->assertViewHas('page')`) and otherwise calls `PHPUnit::fail('Not a valid Inertia response.')`. An
  exception response is not that view. Laravel tests often write `->assertInertia(...)` without `assertOk()`, so this
  hides crashes in root views and in middleware that runs after the action.
- **Fix:** read the page only when the response is the Inertia root view. Record the root view through the existing
  view recorder, and take the page from that template's `InertiaRootModel`. Otherwise fail with "Not a valid Inertia
  response (status N)". At least fail when `StatusCode >= 400` and there is no `X-Inertia` JSON.
- **Verdict:** CONFIRMED.

### 2. Fluent JSON skips Laravel's checks in list scopes and on scalars

- **Where:** `src/LaraNet.Testing/Json/AssertableJson.cs`:
  - `Interacted()` (line 230): `if (_etc || _node is not JsonObject obj) return;`
  - `Scope(...)` (lines 246-252): no check that the value can be scoped.
- **Reproduction** (HTTP probe), with the response `{"items":["a","b"],"name":"Ada","data":[1,2]}`:
  - F1: `AssertJson(j => j.Has("items", items => items.Where("0", "a")).Etc())` passes, although `items.1` is never
    checked.
  - F2: `AssertJson(j => j.Has("name", s => s.Missing("x")).Etc())` passes, although it scopes into a string.
  - F12: `AssertJson(j => j.Has("data", 2, d => { }).Etc())` passes, although `first` scopes into the number `1`.
- **Expected:** all three fail in Laravel.
  - `scope()` runs `PHPUnit::assertIsArray($props, 'Property [%s] is not scopeable.')`, then `$scope->interacted()`.
  - `interacted()` compares `array_keys($this->prop())` with the interacted keys, and a PHP list has keys 0..n-1.
  - Only the *root* skips the check for lists (`TestResponse::assertJson` calls `interacted()` only when
    `Arr::isAssoc`).
- **Impact:**
  - The decision record (line 126) says "Fluent JSON follows Laravel's rules exactly", and `parity.md` line 58 says
    "Yes". Neither is accurate.
  - A test that checks only the first item of a nested list silently accepts any extra items.
- **Fix:**
  - In `Scope`, fail with `Property [{path}] is not scopeable.` unless the node is a `JsonObject` or `JsonArray`.
  - In `Interacted`, treat a `JsonArray` like an object whose keys are `"0".."n-1"`.
  - Keep the root exception in `TestResponse.AssertJson`, which already applies only to objects.
- **Verdict:** CONFIRMED.

### 3. `AssertJsonMissing` with several keys passes when one of the keys leaks

- **Where:**
  - `src/LaraNet.Testing/TestResponse.Json.cs:97` (`AssertJsonMissing`);
  - `src/LaraNet.Testing/Json/JsonPath.cs:215-226` (`ContainsFragment`), which needs *one object* that holds *every*
    pair.
- **Reproduction** (HTTP probe F8): the response is `{"id":1,"password":"secret"}`.
  `AssertJsonMissing(new JsonObject { ["id"] = 2, ["password"] = "secret" })` **passes**.
- **Expected:** Laravel fails. `AssertableJsonString::assertMissing` loops over the pairs:
  `foreach (Arr::sortRecursive($data) as $key => $value) { ... PHPUnit::assertFalse(Str::contains($actual, $unexpected), 'Found unexpected JSON fragment: ...') }`.
  Each pair fails on its own, wherever it appears. `assertJsonMissing(['password' => ..., 'token' => ...])` is the
  usual "no secret leaked" check, so this hides exactly the leaks it is meant to catch.
- **Fix:** fail if *any* pair (key and value) occurs anywhere in the document. Keep the current "all pairs in one
  object" logic for a separate `AssertJsonMissingExact`, which is also listed as missing.
- **Verdict:** CONFIRMED.

### 4. `AssertExactJson` ignores JSON types

- **Where:** `src/LaraNet.Testing/TestResponse.Json.cs:38-44` calls `JsonCompare.Equal(expected, actual, strict: false)`.
- **Reproduction** (HTTP probe F7): the response is `{"id":1,"password":"secret"}`.
  `AssertExactJson("""{"id":"1","password":"secret"}""")` **passes**.
- **Expected:** Laravel fails. `assertExact` compares `json_encode` of both sides
  (`PHPUnit::assertEquals(json_encode($expected, ...), json_encode($actual, ...))`), and `"1"` and `1` encode
  differently. An API that starts returning IDs as strings, or numbers as strings, passes the "exact" assertion. Four
  adoption rewrites rely on `AssertExactJson`, for example `ApiAdoptionM19Tests.cs:46,48,144`.
- **Fix:** compare with `strict: true`. Keep object key order irrelevant, as `reorderAssocKeys` does.
- **Verdict:** CONFIRMED.

### 5. Code that passes in process can fail with a 500 on Kestrel: synchronous body I/O and non-ASCII header values

- **Where:** `src/LaraNet.Testing/Http/InProcessTransport.cs`:
  - `SizeLimitedStream.Read(Span<byte>)` (line 172) and `StartingStream.Write(ReadOnlySpan<byte>)` (line 342)
    allow synchronous I/O;
  - no `IHttpBodyControlFeature` is set;
  - `WireHeaders()` (line 311) does not validate values.
- **Reproduction** (HTTP probe, the same app in process and on raw Kestrel):

  | Request | Kestrel | In process |
  |---|---|---|
  | `POST /sync-read`, an action that runs `new StreamReader(request.Raw.Body).ReadToEnd()` | `500 {"error":"Internal Server Error"}`: synchronous I/O is disallowed | `200 read:hello` |
  | `GET /non-ascii-header`: `Response.Text("hi").WithHeader("X-Name", "José")` | `500`, empty body: Kestrel rejects non-ASCII header values | `200 hi` |

- **Expected:** the decision record says the transport uses "a `DefaultHttpContext` whose features match Kestrel's",
  so these should behave the same. The 22-request parity test cannot see either case, because none of its routes does
  synchronous I/O or sets such a header.
- **Fix:**
  - Set `IHttpBodyControlFeature { AllowSynchronousIO = false }`. Make the synchronous `Read`/`Write` overloads throw
    `InvalidOperationException("Synchronous operations are disallowed. Call ReadAsync or set AllowSynchronousIO to true instead.")`
    while it is false.
  - Validate response header names and values as Kestrel does: ASCII, no control characters, unless the app sets a
    header encoding.
  - Add both cases to `InProcessParityM19Tests`.
- **Verdict:** CONFIRMED.

### 6. `For{Navigation}(factory)` makes one parent per model; Laravel's `for()` shares one parent

- **Where:**
  - `src/LaraNet.Data/Factories/Factory.cs:308-313`: `CreateMany` calls `_parents[p].CreateAsync` once per model.
  - `ParentFromFactory.Make`/`CreateAsync` (lines 374-377).
- **Reproduction:**
  - Database probe D1: `PostFactory.New().ForAuthor(AuthorFactory.New()).Count(3).CreateAsync(db)` gives **3**
    distinct authors and 3 author rows.
  - The worker's own `DatabaseM19Tests.cs:190-194` asserts this behaviour: "For with a factory: one new parent per
    model".
- **Expected:** one author. In `BelongsToRelationship::resolver`, the result is cached on the relationship:
  `if (! $this->resolved) { $instance = ... $this->factory->create(); return $this->resolved = ...; } return $this->resolved;`.
  The Laravel docs' example is `Post::factory()->count(3)->for(User::factory()->state(['name' => 'Jessica Archer']))->create()`,
  which gives three posts by one user. Only a *definition* attribute (`'user_id' => User::factory()`) makes one
  parent per model. LaraNet uses one mechanism (`For`, also from `Configure()`) for both, so `for()` gets the
  definition semantics.
- **Impact:** a Laravel test ported as is creates N parents. It breaks on any assertion that counts parents, or that
  expects the children to share one. `parity.md:101` says "Yes".
- **Fix:** give `ParentFromFactory` a per-`FactoryRun` cache when the relation was added by an explicit
  `For{Navigation}(...)`. Keep per-model parents for the `Configure()`/definition default, for example with a flag on
  `For` or a separate `ForEach{Navigation}`. Document the difference either way.
- **Verdict:** CONFIRMED.

### 7. `WithoutMiddleware<T>()` does not skip a controller's `[Middleware<T>]`

- **Where:**
  - `src/LaraNet.Generators/RouteDispatcherGenerator.cs:1075` emits `static sp => sp.GetRequiredService<T>()`
    factories for attribute middleware.
  - `src/LaraNet.Core/Http/TestingHooks.cs:26` names a middleware through `MiddlewareFactory.TypeOf`, which knows only
    `MiddlewareFactory.For<T>()` factories. Attribute middleware therefore has type `null`.
- **Reproduction** (HTTP probe M1): a generated controller action has `[Middleware<Gate>]`, and `Gate` answers 401.
  `(await app.WithoutMiddleware<Gate>().GetAsync("/gated")).AssertOk()` fails with
  "Expected response status code [200] but received 401." `WithoutMiddleware()` (all middleware) does skip it (M2).
- **Expected:** Laravel's `withoutMiddleware(X::class)` skips X wherever it is registered, including controller
  middleware. `parity.md:25` claims "Yes", and lists only "a hand-written factory" as untyped. A source-generated
  controller's attribute is not hand-written.
- **Fix:** have the generator emit `global::LaraNet.Core.Http.MiddlewareFactory.For<T>()`. That method is internal,
  so expose an `[EditorBrowsable(Never)]` public wrapper, as `MiddlewareChain` is exposed. Add a test with a
  generated controller.
- **Verdict:** CONFIRMED.

### 8. The adoption rewrites do not all "assert the same things"

The decision record (line 8) and `parity.md` claim equivalence. I spot-checked 14 of the 35 rewrites against their
originals (list under "Checked and sound"). Five lost or weakened assertions:

| Rewrite | Original | What was lost |
|---|---|---|
| `InertiaAdoptionM19Tests.cs:135` `DeferredProps_...` | `InertiaProtocolM11Tests.cs:496-500` | Original: `Assert.Equal(["errors","appName","plain"], Keys(first["props"]))`, plus exact group lists `["d1","d3"]` and `["d2"]`. Rewrite: `Has(...)` and `HasDeferred(...)` at the top level, which (as in inertia-laravel) has no interaction check. A deferred prop sent eagerly on the first visit, which is the property under test, now passes. |
| `InertiaAdoptionM19Tests.cs:38-49` `FirstVisit_...` | `InertiaProtocolM11Tests.cs:369-376` (`PageFromHtml(html)`) | The original parsed the page from the HTML `<script>`. The rewrite reads it from the request state (finding 1), so the embedded page's keys and values are no longer checked; only the escaping substrings are. |
| `BladeAdoptionM19Tests.cs:58,73` `LoginLogout_...` | `BrowserM9Tests.cs:100-161` with `Browser` (`BrowserTestSupport.cs:110-134`) | The original scraped `_token` from the rendered page and posted it as the form field, so it proved that the page renders the current token. The rewrite reads `Session.Data["_token"]` from the store and posts through the automatic `X-CSRF-TOKEN`. A login page that renders a stale or missing token now passes. |
| `BladeAdoptionM19Tests.cs:354` `TheLanguageSwitch...` | `LocalizationRuntimeM14Tests.cs:326-330` | The original asserted `302` before following. `FollowingRedirects()` accepts a 200 as well. |
| `BladeAdoptionM19Tests.cs:370` | `LocalizationRuntimeM14Tests.cs:356-357` | Exact message equality became `AssertJsonValidationErrors`, which checks that the message *contains* the text. |

- **Fix:**
  - Deferred: add `.Missing("d1").Missing("d2").Missing("d3")`, or assert the prop keys, and assert the exact
    `deferredProps` arrays.
  - FirstVisit: parse the page from the HTML (or apply finding 1's fix).
  - LoginLogout: take the token from the page (`<input name="_token" value=...>`) for the login and logout posts.
  - Add `AssertFound()` before following, and an exact `AssertJsonPath("errors.locale.0", ...)`.
  - Change "assert the same things" to list the deliberate differences.
- **Verdict:** CONFIRMED by reading both versions of each test.

---

## Minor

### 9. `Count(key, n)` marks the key as checked; Laravel's does not

- **Where:** `AssertableJson.cs:112`.
- **Reproduction** (HTTP probe F3): `AssertJson(j => j.Count("data", 2).Has("items").Has("name"))` passes on
  `{"items":...,"name":...,"data":[1,2]}`.
- **Expected:** Laravel's `Has::count($key, $length)` only runs `PHPUnit::assertCount(...)` and never calls
  `interactsWith`, so `data` stays unchecked and the root check fails.
- **Fix:** remove `Interact(key)` from `Count(string, int)`. `Has(key, n)` already marks the key.
- **Verdict:** CONFIRMED.

### 10. `AssertJsonFragment` matches `"1"` with `1`

- **Where:** `JsonPath.cs:219` uses `Equal(..., strict: false)`.
- **Reproduction** (probe F9): `AssertJsonFragment({"id":"1"})` passes on `{"id":1}`.
- **Expected:** Laravel searches the `json_encode`d text for `"id":"1"`, so it fails. Laravel also matches each pair
  on its own, anywhere in the document, which is looser than "one object has every pair". Neither direction is
  documented.
- **Fix:** compare strictly, and document the "one object" rule, or follow Laravel's pair-by-pair search.
- **Verdict:** CONFIRMED.

### 11. Session assertions pass without checking when the response saved no session

- **Where:** `TestResponse.Session.cs:59-63` (`AssertSessionMissing`), and the `?? new()` in
  `AssertSessionHasNoErrors` and `AssertSessionDoesntHaveErrors`.
- **Reproduction** (probe S1): `WithSession`/`Put("k","v")` on a web route, then
  `(await app.GetAsync("/health")).AssertSessionMissing("k")` on an API route **passes**, although the session store
  still holds `k`.
- **Expected:** Laravel asserts against `$this->app['session.store']`, the test's session, so it fails.
- **Fix:** when the response set no session cookie, fall back to the session the cookie jar carries
  (`Sessions.CurrentAsync`). Or fail with "the response saved no session", as `RequireSession()` already does for
  `AssertSessionHas`.
- **Verdict:** CONFIRMED.

### 12. `AssertViewMissing` passes when the member exists and is null

- **Where:** `TestResponse.Views.cs:89-91`.
- **Reproduction** (probe V2): the model `ProfileModel(Name, Bio: null)`, then `AssertViewMissing("Bio")` passes.
- **Expected:** Laravel's `assertViewMissing` runs `PHPUnit::assertFalse(Arr::has($this->original->gatherData(), $key))`,
  so a key whose value is null fails.
- **Fix:** document "or is null" as a deliberate difference, since typed models always have the property. Or rename
  it so that it says what it checks.
- **Verdict:** CONFIRMED.

### 13. Factories create `For` parents before states run, so a state that sets the parent leaves an orphan row

- **Where:** `Factory.cs:308-321`. All parents are created, then `Build` runs the definition, the parents and then
  the states.
- **Reproduction** (database probe D2):
  - `PostFactory` has `Configure() => ForAuthor()`.
  - Then `PostFactory.New().State(p => { p.Author = ada; p.AuthorId = ada.Id; }).CreateAsync(db)` leaves **2**
    author rows: ada and an unused one.
- **Expected:** one row. In Laravel, `expandAttributes` resolves factory-valued attributes *after* the states are
  merged (`getRawAttributes` reduces the states over the definition, then `expandAttributes`). An overridden
  `author_id` never calls `create()`.
- **Fix:** create each parent lazily inside `Build`, after the states, and only when the navigation still points at
  the factory's placeholder. Or document "override parents with `For{Navigation}(model)`, not with a state".
- **Verdict:** CONFIRMED.

### 14. Sequences restart for each `Has` batch, and `Sequence.Count` means something else than in Laravel

- **Where:** `Factory.cs:152,339`. The index is `FactoryContext.Index` within one `CreateMany` call.
- **Reproduction** (database probe D3):
  `AuthorFactory.New().HasPosts(PostFactory.New().Sequence(a, b).Count(3)).Count(2)` gives the titles
  `a,b,a,a,b,a`.
- **Expected:** Laravel's `Sequence` object is shared and keeps counting (`$this->index = $this->index + 1`), so the
  titles are `a,b,a,b,a,b`. Laravel's `$sequence->count` is the number of sequence items
  (`$this->count = count($sequence)`); LaraNet's `Sequence.Count` is the batch size.
- **Fix:** keep a counter per `Sequence(...)` call, for each `FactoryRun`. Name the batch size separately, or
  document both differences in `parity.md:98`.
- **Verdict:** CONFIRMED.

### 15. Factory data cannot be made deterministic

- **Where:** `FactoryContext.cs:83,86,94,102` use `Random.Shared`. `Unique()` is a process-wide counter, so its
  values depend on which tests ran first and in parallel.
- **Scenario:** a test that snapshots generated data, or a failure that needs to be replayed, cannot be reproduced.
  There is no seed API.
- **Expected:** Laravel/Faker offers `fake()->seed(1234)` (and `$this->faker->seed()`).
- **Fix:** add `FakeData.Seed(int)` with a per-test, `AsyncLocal` `Random`, and print the seed in failure messages.
  The parity table should state that runs cannot be reproduced.
- **Verdict:** CONFIRMED by reading the code.

### 16. `RefreshDatabase` leaves schemas behind when a run aborts; standalone sequences are not reset

- **Where:**
  - `RefreshDatabase.cs:154-164`: the drop happens only in `DisposeAsync`, and nothing sweeps old
    `laranet_test_*` schemas.
  - `RefreshDatabase.cs:136`: `RESTART IDENTITY`.
- **Reproduction:**
  - Leak: kill the test host while a class fixture is alive (`kill -9`, a `--blame-hang` timeout, or a crash on this
    machine's failing CPU core). The `laranet_test_<guid>` schema and all its tables stay in `laranet-pg`, and no
    later run removes them. After the runs in this review, 0 such schemas remain, so a clean run cleans up.
  - Sequences (database probe D4): with `HasSequence<long>("ticket_numbers")`, `nextval` gives `1`, then `2` after
    `TruncateAsync()`. Identity columns do restart (a new author gets id 1). PostgreSQL documents `RESTART IDENTITY`
    as restarting only "sequences owned by columns of the truncated table(s)".
- **Fix:**
  - In `CreateAsync`, drop schemas with the same prefix that are older than a few hours. Store the creation time in
    `COMMENT ON SCHEMA`, or hold a session advisory lock per schema and sweep the unlocked ones.
  - In `TruncateAsync`, also `ALTER SEQUENCE ... RESTART` every sequence in the schema (`pg_sequences`).
- **Verdict:** CONFIRMED. The leak follows from the code; the sequence was reproduced.

### 17. In process, `..` segments in a path are not normalized

- **Where:** `InProcessTransport.cs:49` (`DecodePath`) decodes percent escapes only.
- **Reproduction** (HTTP probe): `GET /api/../health` answers Kestrel `200 OK` and in-process `404`. Kestrel removes
  dot segments.
- **Expected:** the same answer both ways. Path-traversal tests in process therefore see a different path than
  production does.
- **Fix:** apply Kestrel's dot-segment removal (`PathNormalizer`) before decoding, and add the case to the parity
  test.
- **Verdict:** CONFIRMED.

### 18. The parity test covers the transport, not the test client, and leaves out the risky cases

- **Where:** `InProcessParityM19Tests.cs:98` calls `InProcessTransport.SendAsync(..., static _ => { }, default)`
  directly.
- **What is not compared:**
  - What `TestApplication` adds: the default `Accept` and `User-Agent`, the cookie header it builds, the automatic
    CSRF header, and the request items for the view recorder, the middleware filter and `ActingAs`.
  - An unhandled-exception 500.
  - Synchronous I/O, header validation, dot segments, a 204 with a body, and `Content-Length` mismatches.
- **Strictness:** the comparison itself is strict. Headers are compared as a sorted multiset, and bodies byte for
  byte, except the two responses whose session ID and token are replaced. The case list covers cookies, redirects,
  errors, sessions, CSRF, an upload and Inertia, as claimed. The kernel entry point also differs: in process it is
  `HttpKernel.HandleAsync`, a new `Request`; Kestrel uses `ProcessHttpAsync`, with a pooled `Request.Initialize`.
  Bugs from reused requests can show only on Kestrel. This is documented as "HttpContext reuse", and the original
  `/context` check that covered it was dropped from the rewrite.
- **Fix:** add the cases from findings 5 and 17. Run at least a few cases through `TestApplication.CallAsync` against
  the same app.
- **Verdict:** CONFIRMED.

### 19. Two factory claims in the docs do not match Laravel

- **Where:** decision record line 119 and `parity.md:100` say that `Make` builds `For` parents in memory without
  saving them, "as Laravel does".
- **Expected:**
  - Laravel's `make()` *creates* belongs-to parents. In `expandAttributes`, a factory-valued attribute becomes
    `$attribute->recycle($this->recycle)->create()->getKey()`, and `BelongsToRelationship::resolver` calls
    `$this->factory->create()`. This applies unless `withoutParents()` is used, or
    `dontExpandRelationshipsByDefault()` is set (`$expandRelationships`, `Factory.php:95,580`).
  - `parity.md:101` (`for` "Yes") is covered by finding 6.
- **Fix:** describe LaraNet's in-memory `Make` as a deliberate difference.
- **Verdict:** CONFIRMED.

---

## Nits

### 20. Cookie-expiry assertions use the machine clock; the cookie jar uses the test clock

- **Where:** `TestResponse.cs:385-386` (`Expired` uses `DateTimeOffset.UtcNow`). `TestApplication.ApplySetCookies`
  and `ExpireCookies` use the `TestClock`.
- **Scenario:** the app sets a cookie with only `Expires`, computed from `TimeProvider`, after `TravelTo(2030)`.
  `AssertCookieExpired` and `AssertCookieNotExpired` then judge it against 2026, while the jar judges it against
  2030. LaraNet's own `Cookies.Build` writes `Expires` from the machine clock (`Cookies.cs:140`) but also sets
  `Max-Age`, so the built-in cookies are unaffected.
- **Fix:** use `_app` clock's `GetUtcNow()` in `Expired`.
- **Verdict:** CONFIRMED by reading the code.

### 21. `FollowingRedirects` silently stops after 10 hops

- **Where:** `TestApplication.cs:509`.
- **Reproduction** (probe R1): `/loop` redirects to itself. `FollowingRedirects().GetAsync("/loop")` returns the 11th
  302, with no message.
- **Expected:** Laravel loops forever, so this behaviour is better. But a test that calls `AssertOk()` sees only
  "received 302".
- **Fix:** fail with "Stopped following redirects after 10 hops: /loop → /loop …".
- **Verdict:** CONFIRMED.

---

## Pre-existing differences the worker reported

These were confirmed by the HTTP probe, in process and on Kestrel:
- `HEAD /health` on a GET-only route answers 404 on both. Laravel answers 200, because Symfony's router matches HEAD
  on GET routes.
- `DELETE /health` answers `404 Not Found` with no `Allow` header. Laravel answers 405 with `Allow`.
- `{{ "O'Neil & <Co>" }}` renders as `O&#39;Neil &amp; &lt;Co&gt;`. Laravel's `e()` writes `&#039;`.
  `AssertSee("O'Neil & <Co>")` passes because it uses LaraNet's encoder. `AssertSee("O&#039;Neil", escape: false)`,
  copied from a Laravel test, fails. That is expected, and it is documented in `parity.md:48`.

---

## Checked and sound

**Status and redirects:**
- All status helpers, and their failure messages: `Expected response status code [200] but received 404.`, plus the
  validation errors or the body of a 5xx.
- `IsRedirect` includes 201, as Symfony's does.
- `AssertLocation` treats `http://localhost/x` and `/x` as the same and trims a trailing slash, as `url()->to()` does.

**JSON:**
- Root-level fluent JSON fails on an unchecked key (F4), passes with `Etc()` (F5), and `Where` is type-strict (F6).
- `AssertJsonPath` fails on a missing path (F10).
- `Each` checks each item's scope (F11).
- `Has(key, n, fn)` matches Laravel's count, then `first`, then `etc`.
- `AssertJson(subset)` with `strict`, and the JSON validation helpers. `AssertInvalid` and `AssertValid` choose JSON
  or session errors.

**Views and escaping:**
- `AssertSee`, `AssertDontSee`, `AssertSeeText` and the in-order forms encode the needle as Blade does.
- `AssertViewIs` works, and the generator escapes `ViewName` correctly (`BladeEmitter.cs`). Components get no name.

**Middleware and hooks:**
- The skip seam cannot be reached in production. `TestingHooks.Active` is an internal static, set only by
  `TestApplication`. Even when it is set, a middleware is skipped only for a request that carries the filter item,
  and only the in-process client sets that item. Kestrel requests in the same test process are unaffected.
- `WithoutMiddleware` applies to the test's later requests until `WithMiddleware`, as in Laravel. `WithoutMiddleware()`
  skips global, group, route and attribute middleware (probe M2).
- The `WebViews` hook only records the view.

**CSRF and `ActingAs`:**
- The automatic CSRF token is a reasonable choice: stricter than Laravel, which turns the check off. The real
  `VerifyCsrfToken` runs. A form that already carries `_token`, or a request with an `X-CSRF-TOKEN` or `X-XSRF-TOKEN`
  header, keeps its own token, so the 419 tests stay meaningful. Its blind spot, a page that renders the wrong token,
  is Laravel's too. It matters here only because it weakened an adoption test (finding 8).
- `ActingAs`/`IActingAsDriver`:
  - The user is signed in once through the session, and set on every request.
  - Acting ends on a logout or on another login.
  - An unsupported guard throws rather than being ignored.
  - The seam is clean for M17.

**Time:**
- `TestClock`: travel, freeze, freeze to the second, months and years; the callback form restores the previous
  frozen moment.
- The session's idle and absolute timeouts and the cookie jar both use the test clock, so `Travel(3).Hours()` really
  ends a session.

**Database:**
- `RefreshDatabase` isolation: one schema per instance, with a random name. `Search Path` points the app at it. The
  admin connection is not pooled. The first `RefreshAsync` does nothing, and later ones truncate and seed.
- Identity columns restart. Parallel classes cannot see each other's rows, because each class has its own schema.
- Laravel uses a transaction per test. Truncating instead is justified, because LaraNet apps open their own pooled
  connections and transactions, and committed data becomes visible to the ADO.NET assertions.
- The database assertions quote identifiers and use `IS NULL` for null values.

**Factories:**
- States run in Laravel's order: definition, then `For` parents, then states. The builders are immutable.
- `Recycle` uses the given models in turn.
- `Has` and nested `Has` work, and `Make` ignores `Has`.
- `AfterMaking` and `AfterCreating` callbacks work, and so do seeders with `CallAsync` and `CallOnceAsync`.

**Generator (LN260–LN268):**
- A model with `required` members gets LN262.
- Owned types have no `DbSet`, so they get no `For` or `Has` methods.
- Foreign keys are set only when the parent's key is not the default, so keys that the database generates work.
  Strongly typed keys with value converters work when the foreign key and the key have the same type.
- The models of owned types are filled in the definition.
- A narrower limitation, not a defect: a `DbContext` in another assembly than the entities gives LN264. This is
  documented as "in the model's assembly".

**Adoption rewrites checked against their originals:**
- 14 rewrites checked. The 9 that are equivalent, or stronger:
  - `SourceGeneratedControllersWorkEndToEnd`: the dropped `/context` check is documented;
  - `CreateDraftReturns201ReadsBackInFreshScope...`;
  - `InMemoryHostDoesNotExposeDraftEditEndpoint`;
  - `KernelCatchesUnhandledExceptionsAndReturns500`;
  - `SessionFixation_APlantedCookie...`;
  - `PostgresSessions_LogoutAndLoginRevokeOldIds...`;
  - `InertiaVisit_AnswersJsonWithXInertiaAndVary`;
  - `ErrorBag_NestsTheErrorsUnderTheBag`;
  - `FailedValidation_RedirectsBackWith303...`.
- `StaleVersion_OnGet...` keeps its assertions, but posts through the automatic `X-CSRF-TOKEN` rather than the
  `X-XSRF-TOKEN` cookie header. That path stays covered by the CSRF test.
- The other four are in finding 8.

**Test runs:**
- `taskset -c 0-7,10-31 dotnet test tests/LaraNet.Tests -c Release --filter FullyQualifiedName~LaraNet.Tests.Testing`:
  92 passed, 0 failed, no aborted test host.
- `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release`: 2693 passed, 0 failed, 0 skipped, no aborted test
  host. This matches the decision record's total. Afterwards, 0 `laranet_test_%` schemas remain in `laranet-pg`.

## Verification 1

**2026-12-15.** I re-checked the fixes on the uncommitted diff over `2d22374`.

**Verdict: PASS.**
- All 21 findings are fixed, and each fix has a test that fails without it.
- No new critical or major findings: 1 new minor and 3 nits, listed below.

### Reproductions re-run

**HTTP probe** (outside the repository, against the fixed tree):
- F1–F12, S1, V2, I1 and I3 now fail with Laravel's messages:
  - "is not scopeable";
  - "Unexpected properties were found in scope [items]";
  - "Not a valid Inertia response: the status is 500, not 2xx";
  - and the others.
- F12 (`Has("data", 2, …)` on `[1,2]`) now fails with "Property [data.0] is not scopeable.". This is what Laravel does too: `first()` scopes into a scalar.
- R1 fails with "Stopped following redirects after 10 hops".
- M1 and M2 (`WithoutMiddleware` on a generated controller's `[Middleware<Gate>]`) pass.
- In process, the K cases now match Kestrel:
  - synchronous read gives 500;
  - a non-ASCII header gives 500;
  - `..` is normalized.
- E3 and E4 (`&#39;` against Laravel's `&#039;`) are the pre-existing difference already listed.

**Database probe** (its own prefix, `laranet_test_review_`):
- D1: `ForAuthor(factory).Count(3)` gives 1 author.
- D2: a state that sets the parent leaves 1 author row.
- D3: the sequence gives `a,b,a,b,a,b`.
- D4: a standalone sequence restarts at 1 after a truncate.

### Mutation checks

Each mutation was applied alone, in a copy of the tree outside the repository. Then I rebuilt and ran the 263 M19 tests. The baseline in the copy was 263/263 passing.

| # | Mutation | Caught by |
|---|---|---|
| M1 | No `Interacted()` in nested scopes (fluent JSON scope check) | 6 probes (F1, "First scope unchecked", "Each item unchecked", "Etc only covers its own scope", …) |
| M2 | No "is not scopeable" check | 3 probes (F2, F12, "Each scope") |
| M3 | `AssertExactJson` with `strict: false` | 2 probes (F7, "int for float") |
| M4 | `AssertJsonMissing` back to all pairs | probe F8 |
| M5 | int = float under strict comparison | 2 probes ("AssertExactJson int for float", "Where int for float") |
| M6 | Strict mode allows `"1"` = `1` (fragments, `Where`, paths) | 6 probes and `JsonAssertions_PassAndFail` |
| M7 | `Count(key, n)` marks the key | probe F3 |
| M8 | Synchronous read allowed in process | `InProcess_RefusesWhatKestrelRefuses` (both hosts) |
| M9 | Generator back to `sp => sp.GetRequiredService<T>()` | `WithoutMiddleware_SkipsAGeneratedControllersAttributeMiddleware_OnlyForTheTestClient` |
| M10 | `For(factory)` not shared | `Create_SavesTheModelAndItsParents` |
| M11 | Sweep ignores the owner mark | `CreateAsync_DropsOrphanedSchemas_ButNotLiveOrForeignOnes` |
| M12 | No standalone sequence restart | `Truncate_RestartsStandaloneSequences` |

M1 to M7 are leniency bugs seeded into the assertions; each made at least one self-test fail. A first pass at M9 to M11 gave cumulative results: restoring a file kept its old timestamp, so MSBuild kept the mutated binaries. I rebuilt cleanly and re-ran each one alone; the table shows those results.

### #5, the transport: remaining differences

I sent 23 more cases both to Kestrel (raw socket) and to the test client.

**These match:**
- `%2F`, `%FF` and `%zz` in the path;
- UTF-8 escapes;
- an invalid escape in the query;
- `+` and `%20`;
- absolute-form targets;
- status 99 and 1000;
- a LaraNet `Content-Length` header that is wrong;
- `Transfer-Encoding` on a LaraNet response;
- non-ASCII cookie values (both encode);
- `Connection` headers;
- `Content-Type` on a 204;
- `Content-Length` on a 304;
- HEAD;
- the remote IP (127.0.0.1) and the host.

**Too few bytes for `Content-Length`:** Kestrel sends a 500 (nothing written) or a cut-off response. The test client throws, which is stricter, as documented.

**New findings:**
- **N1 (minor): the test client accepts requests that Kestrel refuses.**
  - Header fields over 32 KB: Kestrel answers 431, the test client 200.
  - A request target over 8 KB: Kestrel answers 414, the test client 200.
  - A `#fragment` or a raw space in the target: Kestrel answers 400, the test client 200.
  - So a test can pass where production refuses. Example: a long GET query string built by a form or a redirect, or large cookies.
  - "Kestrel's rules in process" does not list these.
  - Fix:
    - enforce `MaxRequestHeadersTotalSize`, `MaxRequestLineSize` and `MaxRequestHeaderCount`, failing the way an invalid header does;
    - or refuse or strip the fragment and raw spaces;
    - or at least document them.
- **N2 (nit):** setting a response header with an empty name is allowed in process. Kestrel throws "Header name cannot be a null or empty string."
- **N3 (nit):** when the app sets `Content-Length: 10` on the raw response, writes 3 bytes and returns a LaraNet response, the test fails (good). But the message blames "StatusCode cannot be set because the response has already started" (`HandleAsync` applies the returned response). The real cause is the short body, and Kestrel's path ignores the returned response there.

### #7, the skip seam

**Production cannot reach it:**
- `TestingHooks` is `internal`, and `InternalsVisibleTo` names only LaraNet.Testing and LaraNet.Tests.
- `Active` is set only in `TestApplication`'s constructors (lines 90 and 106).
- The filter is read only from a request item.
- No header, cookie or query value becomes an item. The Kestrel test confirms this: a socket request with a header named after the key still gets the 401.

**Native AOT:**
- The production AOT binaries (Views, Inertia) do not contain the `laranet.testing.*` keys (`strings -el`); the Testing proof's binary does. So the seam is in no production binary.
- The only public addition is `MiddlewareChain.Factory<T>()`, which resolves the same as `sp.GetRequiredService<T>()`.

**Remaining point:** inside a test process (after a `TestApplication` exists), app code could set the item with the literal key and skip middleware. This needs deliberate code naming an internal string, so it is not a finding.

### #16, the sweep

The sweep only drops schemas that pass all of these:
- the schema has the given prefix;
- it carries the `laranet.testing.RefreshDatabase` comment;
- it is not the instance's own schema;
- `pg_try_advisory_lock` succeeds on it.

**Why live and foreign schemas are safe:**
- The lock is taken before `CREATE SCHEMA` and held on a dedicated, unpooled connection for the instance's lifetime, so a live instance's schema is never droppable.
- Schemas created by other code have no comment and are never candidates. During my runs, other sessions' unmarked `laranet_test_*` schemas stayed untouched.
- Advisory locks are scoped to one database.
- The keys are 64-bit (`hashtextextended`).

**Nit N4:** if the lock connection drops while the suite is alive (a PostgreSQL restart, a network cut, or an `idle_session_timeout`), the lock is released and another run could sweep a live schema. On laranet-pg, `idle_session_timeout` is 0, so this needs an outage. The impact is a failed test run, not lost data outside test schemas.

**Read-only check:** I dropped and modified nothing in laranet-pg. After the full run, 0 marked schemas remain.

### #8, adoption: the 4 deliberate differences

All four are acceptable. In each case the original test stays in the suite unchanged and still covers the behaviour on Kestrel.
- `/context` (Kestrel's pooled `HttpContext`) and the chunked upload with no length (413) are properties of the socket host.
- The warm-up visit before a partial reload is what a client does. The lazy counter is read after the warm-up, so it still measures the reload alone.
- The race uses `Task.WhenAll` instead of a gate. In process, the two requests may not truly overlap, so the rewrite proves the 201/409 outcome but not the concurrency. The original, which keeps the gate, still covers that.

### Runs

- **Build:** `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release`: 0 warnings, 0 errors.
- **Full suite:** `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release`: **2865 passed**, 0 failed, 0 skipped, no aborted test host. No Redis cache failures this run.
- **M19 tests:** 263/263 in the scratch copy.
- **AOT proofs:** each was published with `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib --command dotnet publish … -r linux-x64 -p:TrimmerSingleWarn=false` and then run. Each had 0 warning or error lines and exit 0:
  - Testing;
  - Views;
  - Inertia;
  - Cache;
  - Cache.Redis;
  - Broadcasting.
