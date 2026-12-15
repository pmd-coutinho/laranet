# LaraNet.Testing

Laravel-style feature tests for LaraNet apps. The package sends requests into the app in process, through the app's
real kernel, routes and middleware, with no socket. It provides fluent assertions for responses, JSON, sessions, Blade
views and Inertia pages. It also provides `ActingAs`, `WithoutMiddleware`, time travel and a fresh PostgreSQL schema
per test class. Model factories and seeders are in [LaraNet.Data](../LaraNet.Data/README.md#factories).

The package does not need a particular test framework. A failed assertion throws `AssertionFailedException`, which
xunit, NUnit, MSTest and TUnit all report as a failure. The [parity table](../../docs/testing/parity.md) maps Laravel's
testing API to this package.

## A feature test

```csharp
await using var app = TestApplication.Create(Application.Configure()
    .WithServices(services => services.AddWeb())
    .WithRoutes(routes => routes.Map(MyRoutes.Map)));

(await app.GetJsonAsync("/api/v1/users/1"))
    .AssertOk()
    .AssertJson(json => json.Where("id", 1).WhereType("email", "string").Etc());

(await app.PostAsync("/login", [new("email", "ada@example.com"), new("password", "wrong")]))
    .AssertRedirect("/login")
    .AssertSessionHasErrors("email")
    .AssertSessionHasInput("email", "ada@example.com");
```

`TestApplication.Create(builder)` builds the app and swaps its `TimeProvider` for a test clock.
`TestApplication.For(application)` wraps an app that is already built. Time travel then works only if the app's
`TimeProvider` is a `TestClock`.

## In process, with Kestrel's rules

The in-process path refuses what Kestrel refuses, with Kestrel's messages, so a test cannot pass in process and fail
in production. Synchronous body reads, writes and flushes throw, as `AllowSynchronousIO=false` makes them on Kestrel.
Response headers must be visible ASCII. The status and headers are read-only once the response started. A body larger
than `Content-Length`, or a body on a 204, 205 or 304, throws. An exception that escapes the app gives Kestrel's empty
500, and `TestResponse.Exception` holds the exception, which the failure message also shows. Request headers that
Kestrel answers with 400 throw, and so do requests over Kestrel's limits: a request line over 8 KB (414), header lines
over 32 KB or more than 100 headers (431). Paths lose their `.` and `..` segments as on Kestrel. A URL is sent as
`HttpClient` sends it: no fragment, spaces and non-ASCII text percent-encoded. Where Kestrel would close
the connection without an answer, the client throws with an explanation.
[KestrelRulesM19Tests](../../tests/LaraNet.Tests/Testing/KestrelRulesM19Tests.cs) runs each case both ways.

## Requests

- `GetAsync`, `PostAsync`, `PutAsync`, `PatchAsync`, `DeleteAsync`, `OptionsAsync` and `HeadAsync` send form data.
  The `...JsonAsync` versions send a JSON body with `Accept: application/json`, like Laravel's `getJson` and `postJson`.
  `PostMultipartAsync` uploads files (`TestFile.Create`, `TestFile.FromText`). `CallAsync` and `SendAsync` take any
  method or `HttpRequestMessage`.
- `WithHeader(s)`, `WithToken`, `WithBasicAuth`, `From(url)` (sets `Referer`), `WithInertia(version)` and
  `WithoutInertia()`.
- Cookies are kept between requests the way a browser keeps them: encrypted the way the app encrypts them, and
  expired by `Max-Age` or `Expires` on the test clock. Use `WithCookie`, `WithUnencryptedCookie`, `WithoutCookies` and
  `WithSession(values)` to set them.
- CSRF: every unsafe request carries the session's token, so forms pass `VerifyCsrfToken`. Laravel skips the check in
  tests instead. `WithoutAutomaticCsrfToken()` sends no token, which tests the 419 response.
- `FollowingRedirects()` follows 301, 302, 303 (as `GET`), 307 and 308 (same method and body). It fails after 10
  hops and shows the chain.
- `WithoutMiddleware()` skips all middleware. `WithoutMiddleware<T>()` skips only `T`, also where a generated
  controller declares it with `[Middleware<T>]`. Only this test's requests are affected. The filter travels in an
  internal request item that only this client sets; nothing in a request from the network can set it.
- `ActingAs(user, id)` signs the user in through the session, as M9's login does. Like Laravel's `actingAs`, it lasts
  until the app logs the user out, even when the session expires. The driver is behind `IActingAsDriver`. M17's guards
  are not driven yet: a driver for them is a follow-up.

## Assertions

`TestResponse` has Laravel's status helpers (`AssertOk`, `AssertCreated`, `AssertNotFound`, `AssertUnprocessable`,
and so on), `AssertRedirect`, `AssertRedirectToRoute`, `AssertHeader`, `AssertCookie`, `AssertSee`/`AssertDontSee` (and
the `Text` and `InOrder` forms), and `AssertContent`. For JSON it has `AssertJson` (subset, or fluent with
`AssertableJson`), `AssertExactJson`, `AssertJsonPath`, `AssertJsonCount`, `AssertJsonFragment`, `AssertJsonMissing`,
`AssertJsonMissingExact`, `AssertJsonStructure`, `AssertJsonValidationErrors` and `AssertInvalid`/`AssertValid`.
JSON values compare as PHP's `json_decode` sees them: `"1"` is not `1`, and the int `1` is not the float `1.0`,
except in the loose subset form of `AssertJson`. Fluent JSON applies Laravel's rules in every scope: a property the
test did not check fails unless `Etc()` is called, and a scalar cannot be scoped into. For sessions it has
`AssertSessionHas`, `AssertSessionHasErrors` and `AssertSessionHasInput`. For views it has `AssertViewIs` and
`AssertViewHas<TModel>(predicate)`; the by-name forms use reflection and are marked for trimming. For Inertia pages it
has `AssertInertia(page => page.Component("Posts/Index").Has("posts", 3).Etc())`, which fails on a non-2xx status or
a response that is not an Inertia page, as inertia-laravel's does; `AssertInertia(409, ...)` checks another status.
It also has `ReloadOnlyAsync`, `ReloadExceptAsync` and `LoadDeferredPropsAsync`.

Every assertion family has a probe in
[AssertionProbesM19Tests](../../tests/LaraNet.Tests/Testing/AssertionProbesM19Tests.cs) that must fail with an exact
message, so a lenient assertion shows up as a failing test.

## Time

`TravelTo(moment)`, `Travel(5).Days()`, `Travel(TimeSpan)`, `TravelBack()`, `FreezeTime()` and `FreezeSecond()` move
the app's `TimeProvider`. Session and cookie lifetimes follow the clock.

## Database

```csharp
await using var db = await RefreshDatabase.CreateAsync(new RefreshDatabaseOptions
{
    ConnectionString = "Host=127.0.0.1;Database=laranet_test",
    Provider = NpgsqlFactory.Instance,
    Migrate = (cs, ct) => MigrateAsync(cs, ct),
    Seed = (cs, ct) => SeedAsync(cs, ct),
});
await db.RefreshAsync();                 // before each test: empty every table, then seed again
await db.AssertDatabaseHas("posts", ("slug", "hello"), ("status", "draft"));
```

Each `RefreshDatabase` creates its own schema, so test classes can run in parallel. It drops the schema when disposed. A run that is killed leaves its schema behind; a later `CreateAsync` with the same prefix drops it once no test holds its advisory lock and its heartbeat, renewed by each `RefreshAsync`, is over an hour old (`OrphanAfter`). Schemas that other code creates with the same prefix are never dropped.
Laravel wraps each test in a transaction instead; the [decision record](../../docs/decisions/2026-12-15-m19-testing.md)
explains why LaraNet does not. Rows that a migration inserts are removed by a refresh, so insert them again in `Seed`.

## Coming later

`Event.Fake`, `Queue.Fake` and `Bus.Fake` will follow M16. `Mail.Fake` and `Notification.Fake` will follow M18. They
will plug in as services that a test swaps through `TestApplication.Services`, with assertions that throw
`AssertionFailedException` like the rest.
