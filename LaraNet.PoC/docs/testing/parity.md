# Testing helpers: Laravel parity

This table maps Laravel 12's feature-test API ([HTTP tests](https://laravel.com/docs/12.x/http-tests),
[database testing](https://laravel.com/docs/12.x/database-testing), [factories](https://laravel.com/docs/12.x/eloquent-factories),
[seeding](https://laravel.com/docs/12.x/seeding) and [mocking time](https://laravel.com/docs/12.x/mocking#interacting-with-time))
to M19 phases 1, 2a and 2b. A "Yes" is backed by a test in [tests/LaraNet.Tests/Testing](../../tests/LaraNet.Tests/Testing/). The
design is in the [decision record](../decisions/2026-12-15-m19-testing.md).

**Status:** phases 1, 2a and 2b are implemented. Phase 2a added the `Event`, `Queue` and `Bus` fakes over M16, and
`ActingAs` on M17's guards with `Sanctum.ActingAs`. Phase 2b added the `Mail` and `Notification` fakes over M18, and
Laravel's assertions on a mailable.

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
| `actingAs($user, $guard)`, `be` | `ActingAs(user, guard)`, `Be` | Yes (with `AddAuth`) | Phase 2a. As Laravel's `actingAs`, it sets the user on the guard (`setUser`) and makes that guard the default (`shouldUse`); nothing is written to the session. A session guard's `Authenticated` is raised once, when `ActingAs` is called, as Laravel's `be()` raises it, so an `Event.Fake` made afterwards records none; the token and Sanctum guards raise nothing, as in Laravel. A custom guard's own events from `SetUser` are not raised (Laravel would raise them once). The user is also on the request, for code that reads it without resolving a guard. Works on M17's session, token, Sanctum and custom guards. An undefined guard throws "Auth guard [x] is not defined." when `ActingAs` is called. It lasts until the app signs the user out of that guard or signs someone else in ([FakesReviewM19Tests](../../tests/LaraNet.Tests/Testing/FakesReviewM19Tests.cs) covers both). Laravel's guard object lives across the test's requests; a LaraNet guard lives for one request, so the test client sets the user on each request's guard ([ActingAsM19Tests](../../tests/LaraNet.Tests/Testing/ActingAsM19Tests.cs)) |
| `actingAs` without `AddAuth` | `ActingAs(user, id: ...)` | LaraNet addition | An app with no `services.AddAuth(...)` signs users in with M9's `request.Login(user, id)` and has no guard, so `ActingAs` keeps M9's session login there: it stores the ID under `_auth_id`. Only the `web` guard exists |
| `Sanctum::actingAs($user, $abilities, $guard)` | `Sanctum.ActingAs(app, user, abilities, guard)` | Yes | Phase 2a. Acts as the user on the `sanctum` guard with a token that can do the listed abilities (`*` for all, none by default, as in Laravel). The token is the user's `CurrentAccessToken` and the request's, so `TokenCan` and the `abilities` and `ability` middleware see it. Laravel's token is a Mockery mock on which `cant()` returns false for every ability; LaraNet's `Cant` is `!Can` |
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

## Fakes (phase 2a)

The fakes plug into M16's real dispatchers through internal seams on the application's `EventDispatcher` and
`QueueManager` singletons, so a fake acts on one application and parallel tests are unaffected. Each is
`IDisposable`; disposing it restores the dispatcher (Laravel's `fakeFor` does the same around a callback). A fake made
from a `TestApplication` is also disposed with that `TestApplication`, even one made with `TestApplication.For` on a
shared application, so a bare `Event.Fake(app);` never outlives its test, as Laravel's fresh application per test
ensures. Nested fakes may be disposed in any order: a disposed fake is never reinstalled. A fake is one slot per
application, so two tests that fake at the same time on one shared application would record each other's events
(Laravel boots an application per test). `Event.Fake(app)`, `Queue.Fake(app)` and `Bus.Fake(app)` therefore throw when
another `TestApplication`'s fake of the same kind is still live on that application. The check and the install happen under one lock, so two tests faking at the same moment cannot both get a live fake: tests that fake on a shared
application must not run in parallel (xUnit runs one class, or one collection, at a time). A fake made from
`IServiceProvider` is not checked. Failure
messages are Laravel 12's, with the class's full .NET name where Laravel prints the PHP class. Every assertion is
tested passing and failing in [FakesM19Tests](../../tests/LaraNet.Tests/Testing/FakesM19Tests.cs) and
[FakesReviewM19Tests](../../tests/LaraNet.Tests/Testing/FakesReviewM19Tests.cs), and each test was checked to fail
when an assertion is made lenient. Static facades are `Event`, `Queue` and `Bus` in
`LaraNet.Testing.Fakes`; inside a namespace that ends in `.Queue`, alias them.

The seams are test-only. They are internal (visible to LaraNet.Testing and the test project only), every read is
behind `TestingHooks.On`, which is false until a test application or a fake switches it on, and in trimmed and Native
AOT output `TestingHooks.Supported` is the constant `false` (an embedded `ILLink.Substitutions.xml` keyed to the
`LaraNet.Testing.Hooks` feature switch), so the trimmer removes the hooks. The Views and Inertia proofs show the seams
are gone from an app's output; the Testing proof turns the switch on and runs the fakes under Native AOT.

### Events

| Laravel | LaraNet | Parity |
|---|---|---|
| `Event::fake()`, `Event::fake([...])`, `Event::fakeExcept([...])`, `Event::fake()->except([...])`, `Event::fakeFor`, `Event::fakeExceptFor` | `Event.Fake(app, ...)`, `Event.FakeExcept`, `.Except(...)`, `Event.FakeFor`, `Event.FakeExceptFor` | Yes. A filter is a type (exact class, as Laravel's `get_class`; a subclass is not faked), an event name, or a predicate. Typed and string events and `until` (which returns null) are faked. A faked `IShouldDispatchAfterCommit` event is recorded through M16's transaction callbacks, as Laravel's `fakeEvent` uses `db.transactions->addCallback`: at the commit, at once outside a transaction, and never after a rollback. M16's model events go through the same dispatcher, but no test fakes them yet. `HasListeners` and `DispatchIfListened` answer yes for a faked event, so an event LaraNet would skip for want of listeners is still recorded, as Laravel's unconditional dispatch records it |
| The filter closure `fn ($eventName, $payload)` | `FakeFilter.When(e => ...)` | Different. The predicate gets the event object (a `StringEvent` for a string event), where Laravel's closure gets the name and the payload, which is `[]` for an object event. Once any predicate filter is set, `HasListeners` answers yes for every event, since a predicate can only be run on an event; Laravel's `EventFake::hasListeners` asks the real dispatcher. Only app code that calls `HasListeners` itself sees this; the fake still records only matching events |
| `assertDispatched($e)`, `assertDispatched($e, fn)`, `assertDispatched($e, $times)`, `assertDispatchedTimes`, `assertDispatchedOnce`, `assertNotDispatched`, `assertNothingDispatched` | Same names, generic on the event type; string events by name with a payload callback | Yes. Messages: "The expected [X] event was not dispatched.", "... was dispatched N times instead of M times." (with "1 time" in the singular, as Laravel's `Str::plural('time', $n)`), "The unexpected [X] event was dispatched.", "N unexpected events were dispatched:\n\n- X dispatched N times\n" |
| `assertListening($event, $listener)` | `AssertListening<TEvent, TListener>()`, `AssertListening(name, type)` | Yes. A closure listener is `Delegate`, as Laravel's is `Closure::class`. "Event [X] does not have the [Y] listener attached to it" |
| `dispatched`, `hasDispatched`, `dispatchedEvents` | `Dispatched<T>`, `HasDispatched<T>`, `DispatchedEvents` | Yes |
| `Event::fake()` callback forms with a first-parameter type (`assertDispatched(fn (E $e) => ...)`) | The generic type argument | Different. C# names the type in the generic argument |

### Queue

| Laravel | LaraNet | Parity |
|---|---|---|
| `Queue::fake()`, `Queue::fake([...])`, `Queue::fakeExcept`, `->except([...])`, `Queue::fakeFor`, `Queue::fakeExceptFor` | Same, on `Queue` | Yes. The fake stands in for every connection; a job not faked goes to its real connection. A filter matches `instanceof`, or is a predicate, as in Laravel |
| `assertPushed($job)`, with a callback `($job, $queue)`, with `$times`, `assertPushedTimes`, `assertPushedOn`, `assertNotPushed`, `assertNothingPushed`, `assertCount` | Same names | Yes. "The expected [X] job was not pushed.", "... was pushed N times instead of M times." ("1 time" in the singular), "The unexpected [X] job was pushed.", "Expected N jobs to be pushed, but found M instead.", "The following jobs were pushed unexpectedly:\n\n- X\n". The queue recorded is the one the job named (null for none), as Laravel records `$queue` |
| `assertPushedWithChain($job, [...])`, `assertPushedWithoutChain` | Same names | Yes. A chain of classes compares class names; a chain of jobs compares their serialized form, as Laravel compares `serialize()`. A job in a chain of classes matches nothing, as in Laravel. "The expected chain can not be empty.", "The expected chain was not pushed." |
| `pushed`, `hasPushed`, `pushedJobs`, `size` | `Pushed<T>`, `HasPushed<T>`, `PushedJobs`, `SizeAsync` on a connection | Yes. Keyed by the exact class, as Laravel keys `$jobs` by `get_class`: `Pushed<Base>` holds no subclass. `size($queue)` counts the recorded jobs on that queue |
| `listenersPushed($listenerClass, $callback)` | `ListenersPushed<TListener>((event, job, queue) => ...)` | Yes. The queued-listener jobs for that listener class. The callback has no `$data` (see below) |
| `push`, `later`, `bulk` | Recorded | Yes. A delayed job is recorded like a pushed one, as in Laravel |
| `pushRaw`, `pushedRaw($callback)`, `rawPushes()` | `PushRawAsync` records; `PushedRaw((payload, queue) => ...)`, `RawPushes()` | Yes. A raw push is recorded whatever the filters and never sent, as in Laravel. `RawPush` holds the delay LaraNet's `PushRawAsync` takes where Laravel's entry holds `$options` |
| `pop`, pending, delayed and reserved sizes under the fake | Read the real connection | Different. Laravel's fake answers these itself; LaraNet's workers keep working jobs that were not faked |
| `assertClosurePushed`, `assertClosureNotPushed`, `serializeAndRestore` | — | No. LaraNet has no queued closures; jobs are recorded as dispatched, not round-tripped through serialization |
| Callback's third argument `$data` | — | No. LaraNet's bus always pushes without data; `PushedJob.Data` is empty |

### Bus

| Laravel | LaraNet | Parity |
|---|---|---|
| `Bus::fake()`, `Bus::fake([...])`, `Bus::fakeExcept`, `->except([...])` | Same, on `Bus` | Yes. A filter is the exact class, or a predicate, as in Laravel. A job not faked is dispatched as usual. A unique job still takes its lock under the fake, as in Laravel |
| `assertDispatched` (dispatched, sync and after-response lists), with a callback, with `$times`, `assertDispatchedTimes`, `assertDispatchedOnce`, `assertNotDispatched`, `assertNothingDispatched` | Same names | Yes. `Dispatch`, `DispatchNow` and `DispatchToQueue` record in the dispatched list. As in Laravel, `assertNothingDispatched` checks only that list. "The expected [X] job was not dispatched.", "... was pushed N times instead of M times." ("1 time" in the singular), "The unexpected [X] job was dispatched.", "The following jobs were dispatched unexpectedly:\n\n- X\n" |
| `assertDispatchedSync`, `assertDispatchedSyncTimes`, `assertNotDispatchedSync` | Same names | Yes. "... was not dispatched synchronously.", "... was synchronously pushed N times instead of M times.", "The unexpected [X] job was dispatched synchronously." |
| `assertDispatchedAfterResponse`, `assertDispatchedAfterResponseTimes`, `assertNotDispatchedAfterResponse` | Same names | Yes. "... was not dispatched after sending the response.", "The unexpected [X] job was dispatched after sending the response." |
| `assertChained([...])`, `assertDispatchedWithoutChain` | `AssertChained(params object[])`, `AssertDispatchedWithoutChain<T>` | Yes. The first entry is a class or a job (compared serialized, without its chain properties, as Laravel's `resetChainPropertiesToDefaults`), looked for in all three lists first, as Laravel's `assertDispatched`. The rest are compared one by one, as Laravel's `assertDispatchedWithChainOfObjects`: a class by its class name, a job by its serialized form, and a `Func<Job, bool>` (Laravel's closure) called with the chained job, so mixed chains work. "The expected chain was not dispatched." |
| `assertChained` with a closure as the first entry, or a closure entry typed by its parameter | — | Different. C# has no first-parameter type to read: a `Func<Job, bool>` entry checks the type itself (`job is MyJob m && ...`), and Laravel's "class does not match" exception is not raised |
| `assertNothingChained()`, `assertNothingPlaced()` | Same names | Yes. As in Laravel, `AssertNothingChained` is `AssertNothingDispatched`, and `AssertNothingPlaced` is `AssertNothingDispatched` then `AssertNothingBatched`, with their messages |
| `assertChained` with a `Bus::chainedBatch` entry | — | No. M16 chains hold no batches |
| `assertBatched(fn)`, `assertBatched([$jobs])`, `assertBatchCount`, `assertNothingBatched`, `dispatchedBatches()` | Same names | Yes. `AssertBatched(params object[])` is Laravel's array form, through `PendingBatch.HasJobs`. Every batch is recorded, faked jobs or not, as in Laravel. "The expected batch was not dispatched.", "Failed asserting that actual size N matches expected size M." (PHPUnit's `assertCount`), "The following batched jobs were dispatched unexpectedly:\n\n- X\n" |
| `PendingBatchFake`: `jobs`, `name`, `hasThenCallbacks`, `hasCatchCallbacks`, `hasFinallyCallbacks`, `hasProgressCallbacks`, `allowsFailures`, `connection`, `queue` | `PendingBatch.Jobs`, `.Name`, `.HasThenCallbacks()` ... `.AllowsFailures()`, `.Options.Connection`, `.Options.Queue` | Yes |
| `PendingBatchFake::hasJobs([...])` | `PendingBatch.HasJobs(params object[])` | Yes. The same count, in order; an entry is a class (exact), a job (serialized) or a `Func<Job, bool>`. A chain inside the batch matches an `object[]` of the same jobs, compared serialized, as Laravel compares the serialized arrays |
| The batch a faked dispatch returns, `Bus::findBatch` | A `Batch` from an in-memory repository, with its jobs counted | Yes |
| `Bus::dispatchFakeBatch`, `$job->withFakeBatch()`, `BatchFake` assertions | — | No |
| `dispatched`, `dispatchedSync`, `dispatchedAfterResponse`, `batched`, `hasDispatched...` | Same names | Yes |

A queued event listener and a queued broadcast are pushed onto the queue in Laravel, not dispatched through the bus,
so `Bus.Fake` lets them through and `Queue.Fake` records them. On the `sync` connection, the queue then runs the
listener through the bus's `dispatchNow`, which `Bus.Fake` records, as Laravel's `CallQueuedHandler` does.

## Fakes (phase 2b): mail and notifications

`Mail.Fake(app)` and `Notification.Fake(app)` follow the phase 2a rules above: an internal seam on the application's
`MailManager` and `NotificationDispatcher` singletons (in LaraNet.Mail, behind the same `TestingHooks.On`, so trimmed
from AOT output), disposal with the `TestApplication`, out-of-order disposal, and the refusal on a shared application.
Laravel swaps the facade; the seam on the manager also catches a mailer or dispatcher that app code resolved before the
fake. Every assertion is tested passing and failing in [MailFakesM19Tests](../../tests/LaraNet.Tests/Testing/MailFakesM19Tests.cs)
and [NotificationFakesM19Tests](../../tests/LaraNet.Tests/Testing/NotificationFakesM19Tests.cs), and each test was
checked to fail when an assertion is made lenient. The names clash with the `LaraNet.Mail` namespace and the
`Notification` class: alias them inside the test's namespace.

### Mail

| Laravel | LaraNet | Parity |
|---|---|---|
| `Mail::fake()` | `Mail.Fake(app)` | Yes. Every mailer of the application records instead of sending or queuing. Laravel 12's `Mail::fake()` takes no list of mailables to fake, so there is no partial mail fake |
| `send`, `sendNow`, `queue`, `later`, `Mail::to(...)->send/queue`, `Mail::mailer('x')->send` | Recorded | Yes. A `ShouldQueue` mailable sent with `send` is recorded as queued; `sendNow` records it as sent. `later` is recorded as queued, with no delay, as in Laravel. A queued after-commit mailable is recorded at once, as Laravel's `queue()` records it |
| `Mail::raw`, `Mail::send($view, ...)` | Dropped | Yes. Laravel's `MailFake` records only mailables; its own `raw` and `send` with a view return without sending |
| `Mail::html`, `Mail::plain` | Sent by the real mailer | Yes. `MailFake` has no `html` or `plain`, so its `__call` hands them to the real mailer, which sends them; LaraNet's `HtmlAsync` and `PlainAsync` send too |
| A notification's mail channel | `ToMail` called, then dropped | Yes. Laravel's channel builds the message (`toMail`, and a mailable is prepared by `Mailable::send`) and hands `MailFake` a view, which it drops. So a `ToMail` that throws still fails the test |
| The mailer a recorded mailable names (`$mail->mailer`) | The mailable's own mailer, else the one it was sent through | Different. Laravel's fake stamps the mailer named by the last `Mail::mailer()` call, which is the default for the first send and null after it; LaraNet stamps the one actually used |
| `$mailable->send($mailer)` under the fake; a `SendQueuedMailable` job a test runs itself | Recorded as sent | Different. Laravel's `Mailable::send` hands the fake a view, which it drops. The fake keeps queued mailables off the queue, so the job only runs when a test pushes it itself |
| `assertSent($m)`, with a callback, with `$times`, with an address or a list of addresses, `assertSentTimes`, `assertNotSent` (callback or addresses), `assertNothingSent`, `assertSentCount` | Same names, generic on the mailable type | Yes. "The expected [X] mailable was not sent." with " Did you mean to use assertQueued() instead?" when something was queued, "... was not sent to address [a].", "... was sent N times instead of M times." ("1 time" in the singular), "The unexpected [X] mailable was sent (to address [a]).", "The following mailables were sent unexpectedly:\n\n- X\n", "The total number of mailables sent was N instead of M." |
| `assertQueued` (callback, `$times`, addresses), `assertQueuedTimes`, `assertNotQueued`, `assertNothingQueued`, `assertQueuedCount` | Same names | Yes, with the queued wording. `AssertQueuedTimes` is public; in Laravel it is protected and reached through `assertQueued($m, $times)` |
| `assertNotOutgoing` (callback, address or addresses), `assertNothingOutgoing`, `assertOutgoingCount` | Same names | Yes. "The total number of outgoing mailables was N instead of M." |
| `sent`, `hasSent`, `queued`, `hasQueued` | `Sent<T>`, `HasSent<T>`, `Queued<T>`, `HasQueued<T>` | Yes. Matched with `instanceof`, as Laravel's `mailablesOf`: a subclass counts |
| `assertSent(fn (OrderShipped $mail) => ...)` (type from the closure) | The generic type argument | Different. C# names the type in the generic argument |
| `hasTo`, `hasCc`, `hasBcc`, `hasReplyTo`, `hasFrom` read the envelope's recipients | The same, on M18's `Mailable` | Yes. M18's `HasTo` and the others now also read `Envelope()`, as Laravel's `hasEnvelopeRecipient`, so a recorded mailable that was never prepared matches. The address comparison ignores case (M18); Laravel's `==` does not |

### Mailable assertions

| Laravel | LaraNet | Parity |
|---|---|---|
| `assertFrom`, `assertTo`, `assertHasTo`, `assertHasCc`, `assertHasBcc`, `assertHasReplyTo` | Same names, extension methods on `Mailable` | Yes. "Email was not from expected address.\nExpected: [a (Name)]\nActual: [b (Name), c]", "Did not see expected recipient in email 'to' recipients. ...", the 'cc', 'bcc' and "Did not see expected address as email 'reply to' recipient." forms; "none" for no recipient |
| `assertHasSubject`, `assertHasTag`, `assertHasMetadata` | Same names | Yes, with Laravel's messages. The tag message lists the prepared tags and then the envelope's, so an envelope tag appears twice, as in Laravel |
| `assertHasAttachment($path, ['as' => ..., 'mime' => ...])`, `assertHasAttachment(Attachment)`, `assertHasAttachedData($data, $name, ['mime' => ...])` | `AssertHasAttachment(path, name, mime)`, `AssertHasAttachment(Attachment)`, `AssertHasAttachedData(bytes or text, name, mime)` | Yes. The options are compared exactly, as Laravel compares them: a file attached with a name is not found without it. "Did not find the expected attachment." |
| `assertHasAttachmentFromStorage`, `assertHasAttachmentFromStorageDisk` | — | No. LaraNet has no storage disks |
| `assertSeeInHtml`, `assertDontSeeInHtml`, `assertSeeInOrderInHtml` (with `$escape`), `assertSeeInText`, `assertDontSeeInText`, `assertSeeInOrderInText` | Same names, taking the app or its services | Yes. Rendered once per mailable, in its locale, with its mailer; HTML-encoded with Blade's `e()` unless `escape: false`. "Did not see expected text [x] within email body.", "Saw unexpected text [x] within email body.", the "text email body" forms. The in-order assertions decode entities on both sides and skip the values PHP's `empty()` is true for (`""` and `"0"`), as Laravel's `SeeInOrder`. A text-only mailable's text stands in for its HTML, as Laravel renders `$view ?: $plain` |
| Rendering through the global container | The app's services, passed in | Different. LaraNet has no global container; the body assertions take the `TestApplication` or an `IServiceProvider` |
| The in-order failure message | `Failed asserting that '<body>' contains "x" in specified order.` | Yes, the constraint's text. PHPUnit adds its own "Failed asserting that" prefix in front of it; LaraNet does not |

### Notifications

| Laravel | LaraNet | Parity |
|---|---|---|
| `Notification::fake()` | `Notification.Fake(app)` | Yes. `send`, `sendNow`, `notify`, `notifyNow` and on-demand `Notification::route(...)->notify(...)` are recorded and nothing is sent or queued. Also the dispatchers that `Locale(...)` returns |
| What is recorded | `SentNotification(Notification, Channels, Notifiable, Locale)` | Yes. As Laravel's `sendNow`: the id is set once if null or empty (PHP's `empty()`, so an empty string is replaced), the channels are the given ones or `Via`, less those `ShouldSend` refuses, and a notifiable left with none is not recorded. Queued and after-commit notifications are recorded at once, without waiting for a commit, as Laravel's `send` calls `sendNow`. The database channel is kept for an on-demand notifiable, as in Laravel's fake |
| Keys | The notifiable's class and `NotifiableKey`, the notification's exact class | Yes. As Laravel's `$notifications[get_class($notifiable)][$key][get_class($notification)]`: a subclass of the asked notification does not count, and every on-demand notifiable shares the empty key |
| The locale: `$notification->locale ?? $fake->locale ?? $notifiable->preferredLocale()` | The notification's, the dispatcher's `Locale(...)`, the fake's `Locale(...)`, the notifiable's preference | Yes. M18's `Locale(...)` returns a dispatcher for that send, where Laravel's `Notification::locale` sets it on the manager for good; the fake records the dispatcher's, and `fake.Locale(...)` is the lasting one |
| `assertSentTo($n, $class)`, with a callback `($notification, $channels, $notifiable, $locale)`, with `$times`, with an array of notifiables | `AssertSentTo<T>(notifiable or notifiables, callback or count)` | Yes. The callback may take one to four arguments, for one notifiable or a list, as PHP passes any closure the four. "The expected [X] notification was not sent." An empty list throws "No notifiable given." (Laravel's `Exception`; LaraNet's `InvalidOperationException`) |
| `assertSentToTimes`, `assertSentOnDemandTimes` | Same names | Yes. "Expected [X] to be sent N times, but was sent M times.", "times" whatever the number, as in Laravel |
| `assertNotSentTo` (callback of one to four arguments, array), `assertNothingSentTo` (array) | Same names | Yes. "The unexpected [X] notification was sent.", "Notifications were sent unexpectedly." |
| `assertSentOnDemand` (callback of one to four arguments, `$times`) | Same name | Yes. The callback gets the `AnonymousNotifiable` with its routes |
| `assertNothingSent` | Same name | Yes. "The following notifications were sent unexpectedly:\n\n- X\n", each class once per notifiable, as Laravel lists the keys |
| `assertSentTimes($class, $n)`, `assertCount($n)` | Same names | Yes. "Expected [X] to be sent N time(s), but was sent M time(s).", "Expected N notifications to be sent, but M were sent." |
| `sent` (callback of one to four arguments), `hasSent`, `sentNotifications` | `Sent<T>`, `HasSent<T>`, `SentNotifications()` | Yes. `SentNotifications()` is a flat list in send order, where Laravel's is the nested array |
| `serializeAndRestore()` | — | No. Notifications are recorded as sent, not round-tripped through the queue payload |
| `Notification::channel($name)` under the fake | The real channel | Different. Laravel's fake returns null |

### Not yet

| Laravel | Status |
|---|---|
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
