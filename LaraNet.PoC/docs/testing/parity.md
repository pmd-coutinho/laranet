# Testing helpers: Laravel parity

This table maps Laravel 12's feature-test API ([HTTP tests](https://laravel.com/docs/12.x/http-tests),
[database testing](https://laravel.com/docs/12.x/database-testing), [factories](https://laravel.com/docs/12.x/eloquent-factories),
[seeding](https://laravel.com/docs/12.x/seeding) and [mocking time](https://laravel.com/docs/12.x/mocking#interacting-with-time))
to M19 phase 1. A "Yes" is backed by a test in [tests/LaraNet.Tests/Testing](../../tests/LaraNet.Tests/Testing/). The
design is in the [decision record](../decisions/2026-12-15-m19-testing.md).

**Status:** phase 1 is implemented. The fakes (`Event`, `Queue`, `Bus`, `Mail`, `Notification`) are on hold, by the
owner's decision; they would follow M16 and M18.

## Making requests

| Laravel | LaraNet | Parity | Notes |
|---|---|---|---|
| `get`, `post`, `put`, `patch`, `delete`, `options` | `GetAsync`, `PostAsync`, `PutAsync`, `PatchAsync`, `DeleteAsync`, `OptionsAsync`, plus `HeadAsync` | Yes | In process, through the app's kernel, routes and middleware. [InProcessParityM19Tests](../../tests/LaraNet.Tests/Testing/InProcessParityM19Tests.cs) sends 22 requests both ways and gets byte-identical answers from raw Kestrel and the ASP.NET Core host, after the normalizations listed below. A second theory replays the test client's own requests to Kestrel |
| `getJson`, `postJson`, `putJson`, `patchJson`, `deleteJson`, `optionsJson`, `json` | `GetJsonAsync` ... `OptionsJsonAsync`, `JsonAsync` | Yes | Body is a `JsonNode`, or a typed value with a `JsonTypeInfo` (Native AOT). The `object` overload uses reflection and is marked for trimming |
| `call` | `CallAsync`, `SendAsync(HttpRequestMessage)` | Yes | |
| File uploads (`UploadedFile::fake()`) | `PostMultipartAsync` with `TestFile.Create` and `TestFile.FromText` | Partial | No fake images with dimensions, and no `Storage::fake()` |
| `withHeaders`, `withHeader`, `withoutHeader`, `withToken`, `withoutToken`, `withBasicAuth` | Same names | Yes | |
| `from` | `From(url)` | Yes | Sets `Referer`, which M9's `back()` reads |
| `withCookie(s)`, `withUnencryptedCookie(s)` | Same names, plus `WithoutCookies` | Yes | Cookies persist between requests and expire on the test clock, which Laravel's test client does not do |
| `withSession` | `WithSession` | Yes | Writes through the app's session store |
| `actingAs`, `be` | `ActingAs(user, id)`, `Be` | Partial (M9 session login) | Signs in through M9's session login, which `AuthenticateSession` reads. Like Laravel, it lasts until the app logs out, even after the session expires. A guard other than `web` throws. M17's guards (its `SessionGuard` session key, token guards and `Sanctum::actingAs`) landed after M19 phase 1 and are not driven yet; a driver for them plugs in through `IActingAsDriver` |
| `withoutMiddleware()`, `withoutMiddleware(X::class)`, `withMiddleware` | `WithoutMiddleware()`, `WithoutMiddleware<T>()`, `WithMiddleware` | Yes | Only this test's requests skip the middleware, so parallel tests are unaffected. `WithoutMiddleware<T>()` also skips a source-generated controller's `[Middleware<T>]`. A middleware added with a hand-written factory has no type and is skipped only by `WithoutMiddleware()`. The skip seam is internal and is set only by the in-process client, so a production request cannot reach it ([KestrelRulesM19Tests](../../tests/LaraNet.Tests/Testing/KestrelRulesM19Tests.cs)) |
| CSRF in tests | Automatic token | Different | Laravel skips `VerifyCsrfToken` when running unit tests. LaraNet sends the session's token instead, so the real check runs. `WithoutAutomaticCsrfToken()` tests the 419 response |
| `followingRedirects` | `FollowingRedirects` | Yes | 303 becomes `GET`; 307 and 308 keep the method and body. After 10 hops the request fails with the chain of locations, where Laravel would loop forever |
| Inertia request headers | `WithInertia(version)`, `WithoutInertia` | LaraNet addition | inertia-laravel tests set the headers by hand |
| `withoutExceptionHandling` | — | No | The kernel turns exceptions into 500 responses. Use the response body, or the app's log |
| `withServerVariables`, `withCredentials`, `flushHeaders`, `withoutVite` | — | No | Not needed by the PoC |
| `dump`, `dumpHeaders`, `dumpSession` | `Dump`, `DumpHeaders`, `DumpSession` | Yes | Write to `Options.DumpWriter` (default: console). No `dd` |

**In-process versus Kestrel.** The in-process transport sets the same request features as Kestrel: protocol, scheme,
host, trace identifier in Kestrel's format, connection addresses, and body size limits. The parity test normalizes
only what differs between two runs of the same server: the `Date` and `Server` headers, `x-response-time-us`, the
connection part of `x-correlation-id`, the random id and CSRF token of a new session, and the `expires` attribute of
a cookie. Two cases cannot run in process: a request on a socket with no `Content-Length` and a chunked body over the
limit, and anything that reads Kestrel's connection object.

The in-process path also refuses what Kestrel 10 refuses, with Kestrel's own messages. A test must not pass in process
and fail in production. [KestrelRulesM19Tests](../../tests/LaraNet.Tests/Testing/KestrelRulesM19Tests.cs) runs each
case on Kestrel and in process and compares the answers:
- synchronous reads, writes and flushes of the body (`AllowSynchronousIO` is false);
- response header names and values that are not visible ASCII, such as `é` or a control character;
- changing the status or the headers after the response started;
- writing more bytes than `Content-Length` says;
- a body, a `Content-Length` or a `Transfer-Encoding` on a 204, 205 or 304;
- an exception that escapes the app: Kestrel's empty 500, with the exception on `TestResponse.Exception` and in the
  failure message;
- an empty response header name;
- request headers that Kestrel answers with 400, and the way it decodes and trims accepted ones;
- `.` and `..` segments in the path, plain or percent-encoded;
- requests Kestrel refuses before the application runs: a request line over 8 KB (414), header lines over 32 KB or
  more than 100 headers (431), and a target with `#`, a space or non-ASCII text (400). The test client's own headers,
  such as cookies, count.

The test client sends the target that `HttpClient` or a browser sends for a URL: the fragment is dropped, and spaces
and non-ASCII text are percent-encoded. So `GetAsync("/search?q=a b#top")` gives the app `q = "a b"`, as Laravel's test
client does.

Where Kestrel would close the connection without an answer, for example when the app throws after the response
started, the in-process client throws with an explanation. That is stricter than a partial answer, never more lenient.
One small difference remains: bytes written with `Advance` before the response starts are not counted in the "too
many bytes" message.

## Response assertions

| Laravel | LaraNet | Parity |
|---|---|---|
| `assertStatus`, `assertOk`, `assertCreated`, `assertAccepted`, `assertNoContent`, `assertMovedPermanently`, `assertFound`, `assertNotModified`, `assertTemporaryRedirect`, `assertPermanentRedirect`, `assertBadRequest`, `assertUnauthorized`, `assertPaymentRequired`, `assertForbidden`, `assertNotFound`, `assertMethodNotAllowed`, `assertNotAcceptable`, `assertRequestTimeout`, `assertConflict`, `assertGone`, `assertUnsupportedMediaType`, `assertUnprocessable`, `assertTooManyRequests`, `assertInternalServerError`, `assertServiceUnavailable`, `assertSuccessful`, `assertClientError`, `assertServerError` | Same names | Yes |
| `assertRedirect`, `assertRedirectContains`, `assertRedirectToRoute`, `assertLocation` | Same names | Yes |
| `assertRedirectBack`, `assertRedirectToSignedRoute` | — | No |
| `assertHeader`, `assertHeaderMissing` | Same names | Yes |
| `assertContent`, `assertSee`, `assertSeeInOrder`, `assertSeeText`, `assertSeeTextInOrder`, `assertDontSee`, `assertDontSeeText` | Same names | Yes. LaraNet escapes `'` as `&#39;` where Laravel's `e()` gives `&#039;`; the assertions use LaraNet's own escaping, so tests see no difference |
| `assertCookie`, `assertPlainCookie`, `assertCookieExpired`, `assertCookieNotExpired`, `assertCookieMissing` | Same names | Yes |
| `assertDownload`, `assertStreamed`, `assertStreamedContent` | — | No |

## JSON

| Laravel | LaraNet | Parity |
|---|---|---|
| `assertJson` (subset), `assertExactJson`, `assertJsonPath`, `assertJsonMissingPath`, `assertJsonCount`, `assertJsonFragment`, `assertJsonMissing`, `assertJsonMissingExact`, `assertJsonStructure`, `assertJsonIsArray`, `assertJsonIsObject` | Same names | Yes. A structure is JSON: `["meta", {"data": {"*": ["id"]}}]`. See the comparison rules below |
| `assertExactJsonStructure` | — | No |
| Fluent JSON: `has`, `hasAll`, `hasAny`, `missing`, `missingAll`, `where`, `whereNot`, `whereAll`, `whereType`, `whereAllType`, `whereNull`, `whereContains`, `count`, `first`, `each`, `etc`, `dump` | `AssertableJson` with the same names | Yes. `has(key, fn)` scopes into the key; `has(key, n, fn)` counts, then scopes into the first item. `whereType` uses PHP's type names (`integer`, `double`, `string`, `boolean`, `array`, `null`). As in Laravel, every scope (the root, an object, a list, the scope of `first`, `each` and `has` with a callback) fails on a property the test did not check, unless `etc()` is called, and a scope into a scalar fails with "Property [x] is not scopeable.". `count(key, n)` does not mark the key as checked |
| `assertJsonValidationErrors`, `assertJsonValidationErrorFor`, `assertJsonMissingValidationErrors`, `assertInvalid`, `assertValid` | Same names | Yes. `assertInvalid` and `assertValid` read the JSON errors or the session errors, as Laravel's do |
| `assertOnlyJsonValidationErrors`, `assertOnlyInvalid` | — | No |

**How JSON values compare.** LaraNet follows what PHP sees after `json_decode`. Every assertion except the subset
form of `assertJson` is strict:
- **Types count.** `"1"` is not `1`, `true` is not `1`, and `null` is not `""`.
- **Numbers follow PHP's int and float.** `json_decode` turns `1` into an int and `1.0` or `1e0` into a float, and
  `assertSame` tells them apart, so `1` is not `1.0` in `assertExactJson`, `assertJsonPath`, `assertJsonFragment`,
  `assertJsonMissing` and the fluent `where`. `1.0` and `1.00` are the same float. A number too large for a 64-bit
  int is a float, as in PHP.
- **`assertJson` (subset)** is loose by default, as Laravel's is: `1` equals `1.0`, and `"1"` equals `1`. With
  `strict: true` it uses the strict rules above. LaraNet does not copy PHP's other loose rules, such as `true == "x"`.
- **`assertExactJson`** compares objects without regard to key order, and `{}` equals `[]`. An object whose keys are
  `"0"` to `"n-1"` equals a list, as Laravel's canonical encoding makes them.
- **`assertJsonPath`** is strict, and the order of an object's keys counts. It fails when the path does not exist,
  where Laravel compares the missing value as `null`. This is a deliberate difference: a typo in a path should fail.
- **`assertJsonFragment` and `assertJsonMissing`** check each pair on its own, anywhere in the document, as Laravel's
  text search does. `assertJsonMissing` with several pairs fails when any one of them is present.
  `assertJsonMissingExact` fails only when all the pairs are present.

## Session

| Laravel | LaraNet | Parity |
|---|---|---|
| `assertSessionHas`, `assertSessionHasAll`, `assertSessionMissing`, `assertSessionHasErrors`, `assertSessionHasNoErrors`, `assertSessionDoesntHaveErrors`, `assertSessionHasInput` | Same names | Yes. The session is read from the app's store after the response, so it works with the cookie, PostgreSQL and cache stores. When the response saved no session, for example on an API route, the assertions read the session the test client carries, as Laravel reads the test's session store |
| `assertSessionHasErrorsIn` (named error bags) | — | No. M9's sessions have one error bag |

## Views (M10) and Inertia (M11)

| Laravel | LaraNet | Parity |
|---|---|---|
| `assertViewIs` | `AssertViewIs("pages.home")` | Yes. The Blade generator now emits each view's dotted name |
| `assertViewHas`, `assertViewHasAll`, `assertViewMissing`, `viewData` | Same names, plus `AssertViewHas<TModel>(predicate)` and `ViewModel<TModel>()` | Yes. A LaraNet view has one typed model, so a key is a property path on it. `AssertViewMissing` fails when the property exists, even with a null value, as Laravel's `Arr::has` does. Property names are matched without regard to case, because C# and Blade names differ in case. The by-key forms use reflection and are marked for trimming; the typed forms work under Native AOT |
| `$this->view(...)`, `$this->blade(...)` | — | No. Render a view directly with `ViewRenderer.RenderToString` |
| inertia-laravel `assertInertia`, `component`, `url`, `version`, `has`, `where`, `etc`, ... | `AssertInertia(page => ...)` with the fluent JSON methods plus `Component`, `Url`, `Version`, `WhereFlash`, `HasDeferred` | Yes. Works on first visits (the page in the root view) and on `X-Inertia` visits. As inertia-laravel's `AssertableInertia` does, it fails with "Not a valid Inertia response" on a non-2xx status, and on a response with no page or with a page that lacks `component`, `props`, `url` or `version`. `AssertInertia(status, ...)` checks a page sent with another status, such as a 409 or 419 |
| inertia-laravel `reloadOnly`, `reloadExcept`, `loadDeferredProps` | `ReloadOnlyAsync`, `ReloadExceptAsync`, `LoadDeferredPropsAsync` | Yes |
| inertia-laravel's check that the component file exists | — | No. M11's typed pages already fail the build when a page is missing a component |
| Unchecked props in `assertInertia` | Same rule | Yes. As in inertia-laravel, the page's top-level props need no `etc()`; nested scopes the test opens do |

## Database

| Laravel | LaraNet | Parity |
|---|---|---|
| `RefreshDatabase` | `RefreshDatabase` (one PostgreSQL schema per test class, truncated and seeded before each test) | Different. Laravel wraps each test in a transaction. LaraNet empties the tables instead, because the app opens its own connections and transactions. Each test class gets its own schema, so classes run in parallel |
| `DatabaseTruncation`, `$seed`, `$seeder` | `TruncateAsync`, `RefreshDatabaseOptions.Seed` | Yes |
| `DatabaseMigrations` | `RefreshDatabaseOptions.Migrate` (once per schema) | Partial. Migrations run once per schema, not before every test |
| `assertDatabaseHas`, `assertDatabaseMissing`, `assertDatabaseCount`, `assertDatabaseEmpty` | Same names | Yes. Tables and columns by name |
| `assertModelExists`, `assertModelMissing`, `assertSoftDeleted`, `assertNotSoftDeleted` | — | No. EF Core has no model identity or soft deletes that a helper could assume |

## Factories and seeders

| Laravel | LaraNet | Parity |
|---|---|---|
| `definition` | `Definition(model, FactoryContext)` | Yes |
| `Model::factory()` | Generated `XFactory.New()` | Yes. Source-generated from the EF Core model |
| `state`, named states | `State(...)`, methods that return `State(...)` | Yes |
| `sequence` | `Sequence(a, b, ...)`, `Sequence((model, s) => ...)` | Yes. As in Laravel, a sequence keeps counting across the whole `Make` or `CreateAsync` call, nested `Has` batches included, and `Sequence.Count` is the number of items in the sequence. A sequence restarts for each call, where a Laravel `Sequence` object kept in a variable would go on counting |
| `count`, `times` | `Count`, `Times` | Yes |
| `make`, `create`, `raw` | `Make`, `CreateAsync(db)` / `CreateAsync(services)`, `Raw` | Partial. `Make` ignores `Has`, as Laravel does. It builds `For` parents in memory and saves nothing, which is a deliberate difference: Laravel's `make()` creates the parents in the database (unless `withoutParents()` is used), and `Make` here needs no database |
| `for`, `forUser` magic | `For{Navigation}()`, `For{Navigation}(factory)`, `For{Navigation}(model)` | Yes. Generated per reference navigation. As in Laravel, `For(factory)` with `Count(n)` creates one parent that all n models share. `For` inside `Configure` works like a factory-valued attribute in a Laravel definition: one parent per model. `CreateAsync` creates a parent after the states run, and only when no state set the navigation or its key, so a state that sets the parent leaves no unused row. A key left at its default value counts as unset, so a state that sets it to that value is not seen. A later `For` replaces an earlier one for the same navigation |
| `has`, `hasPosts` magic | `Has{Navigation}(count)`, `Has{Navigation}(count, state)`, `Has{Navigation}(factory)` | Yes. Generated per collection navigation |
| `recycle` | `Recycle(models)` | Yes. Uses the models in turn; Laravel picks one at random |
| `afterMaking`, `afterCreating`, `configure` | `AfterMaking`, `AfterCreating`, `Configure` | Yes |
| `hasAttached` (many-to-many pivots) | — | No |
| `fake()` (Faker) | `FactoryContext.Fake` | Partial. A small built-in set: names, words, sentences, paragraphs, unique e-mail addresses and slugs, numbers, dates. No locales. `FakeData.Seed(n)` is Faker's `seed(n)`: the same seed gives the same data, and `FakeData.CurrentSeed` reports it. Assertion messages do not print the seed |
| Seeders, `call`, `callOnce`, `db:seed` | `Seeder`, `CallAsync`, `CallOnceAsync`, `Seeder.RunAsync<T>(services)` | Partial. No command-line `db:seed` |
| Diagnostics | LN260–LN268 | LaraNet addition. Laravel finds factory mistakes at run time |

## Time

| Laravel | LaraNet | Parity |
|---|---|---|
| `travelTo`, `travel(5)->days()`, `travel(...)->...()`, `travelBack`, `freezeTime`, `freezeSecond`, `travelTo($t, fn)` | `TravelTo`, `Travel(5).Days()`, `Travel(TimeSpan)`, `TravelBack`, `FreezeTime`, `FreezeSecond`, `TravelTo(t, callback)` | Yes. Replaces the app's `TimeProvider`; code that reads `DateTime.UtcNow` directly does not see it, as code that bypasses Carbon does not in Laravel |

## Fakes (later phases)

| Laravel | Status |
|---|---|
| `Event::fake`, `Queue::fake`, `Bus::fake` | After M16 |
| `Mail::fake`, `Notification::fake` | After M18 |
| `Http::fake`, `Storage::fake`, `Cache` spies | Not planned in M19 |

## Adoption

The adoption tests rewrite 35 existing PoC tests with the helpers. The rewrites are in
[tests/LaraNet.Tests/Testing/Adoption](../../tests/LaraNet.Tests/Testing/Adoption/), next to the originals.
[adoption-mapping.md](../evidence/m19-review/adoption-mapping.md) maps every original assertion to its rewrite. Each
rewrite asserts the same things or more, except for four deliberate differences listed there: the `HttpContext`
reuse check, the chunked upload, a warm-up visit before a partial reload, and a race gate. Lines are non-blank,
non-comment lines from the test's signature to its end, without shared helpers. The Inertia pages tests also lost a
55-line HTTP client helper, which is not counted. The new `RenderedTokenForms` helper (68 lines), which posts the
token a page rendered, is not counted either.

| Area | Tests | Lines before | Lines after | Change |
|---|---|---|---|---|
| JSON API (M1, M4, source-generated controllers, query binding, kernel) | 6 | 171 | 75 | −56% |
| Blade and sessions (M9 browser tests, M14 localization) | 11 | 402 | 248 | −38% |
| Draft pages on PostgreSQL (M9) | 2 | 136 | 83 | −39% |
| Inertia protocol (M11) | 14 | 175 | 117 | −33% |
| Inertia pages with Vue (M11) | 2 | 75 | 39 | −48% |
| **Total** | **35** | **959** | **562** | **−41%** |

The first count, 512 lines (−47%), was taken before the review. It was lower because some rewrites had dropped
assertions (review finding 8). Restoring them added 50 lines.

The largest savings came from the cookie jar, the automatic CSRF token, session reads, and fluent JSON and Inertia
assertions, which replace hand-written `HttpClient` setup, token scraping and `JsonDocument` navigation. The smallest
came from tests that were already one assertion per line: the CSRF bypass test (59 to 53 lines) sends malformed
requests that no helper shortens. The automatic CSRF token saves the most when a test does not need to prove which
token the page rendered. The form tests here do need that, so they post the page's token.

**What became harder, or was not adopted:**

- **Socket-level cases.** The oversized-upload test's chunked request with no `Content-Length` checks Kestrel's
  connection handling, which has no in-process equivalent. It stays on a socket.
- **Kestrel's `HttpContext` reuse.** A test that shows Kestrel reuses `HttpContext` objects across requests on one
  connection cannot run in process.
- **DOM-driven browser tests.** `BrowserContractM10Tests` fills and submits forms found in the HTML. That is Laravel
  Dusk's job, not the HTTP test helpers'.
- **Shared static counters.** The query-binding `Invalid` theory counts controller calls in a static field shared with
  the original test, so running both at once would race. The rewrite of `Valid` and `Combined` is kept; `Invalid` was
  left as is.
- **Private nested test types.** The middleware ordering tests use private middleware types inside the original test
  class. They would have to be copied.
- **Dual-host theories.** Tests that ran once on raw Kestrel and once on the ASP.NET Core host run once, in process.
  The parity test covers the hosts instead.
- **Fluent assertions hide the shape.** A failing fluent JSON chain reports the path and the JSON, but a reader has to
  know Laravel's `has`/`etc` rules to read the test.
