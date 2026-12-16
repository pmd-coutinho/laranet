# Testing

Laravel-style feature tests for LaraNet apps. The package sends requests into the app in process, through the app's
real kernel, routes and middleware, with no socket. It provides fluent assertions for responses, JSON, sessions, Blade
views and Inertia pages. It also provides `ActingAs` (with `Sanctum.ActingAs`), `WithoutMiddleware`, time travel, the
`Event`, `Queue`, `Bus`, `Mail` and `Notification` fakes, and a fresh PostgreSQL schema per test class. Model factories and seeders are in [LaraNet.Data](database.md#factories).

The package does not need a particular test framework. A failed assertion throws `AssertionFailedException`, which
xunit, NUnit, MSTest and TUnit all report as a failure. The [parity table](../parity/testing.md) maps Laravel's
testing API to the `LaraNet.Testing` package.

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
- `ActingAs(user, guard)` is Laravel's `actingAs`. In an app with `services.AddAuth(...)` it sets the user on M17's
  guard (session, token, Sanctum or custom) and makes that guard the default, writing nothing to the session. An
  undefined guard throws when `ActingAs` is called. It lasts until the app signs the user out of that guard or signs
  someone else in. `Sanctum.ActingAs(app, user, ["posts:read"])` acts as the user on the `sanctum` guard with a token
  that has those abilities (`*` for all), which `TokenCan` and the `abilities` middleware see.
- An app without `AddAuth` signs users in with M9's `request.Login(user, id)` and has no guard. There `ActingAs(user,
  id: "1")` stores the ID in the session as that login does, and only the `web` guard exists. The driver is behind
  `IActingAsDriver` (`TestApplicationOptions.ActingAsDriver`), which picks one of the two by default.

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
Laravel wraps each test in a transaction instead; the [decision record](../decisions/2026-12-15-m19-testing.md)
explains why LaraNet does not. Rows that a migration inserts are removed by a refresh, so insert them again in `Seed`.

## Fakes

`Event.Fake(app)`, `Queue.Fake(app)` and `Bus.Fake(app)` (in `LaraNet.Testing.Fakes`) are Laravel's fakes, with its
assertions and failure messages. Each fakes one application, so parallel tests are unaffected. Disposing the fake
restores the application, and so does disposing the `TestApplication` it was made from, even one made with
`TestApplication.For` on a shared application: a bare `Event.Fake(app);` ends with its test, as in Laravel. A fake is
one slot per application, so tests that fake on a shared application must not run in parallel: faking while another
`TestApplication`'s fake of the same kind is live on that application throws (the check and the install are one atomic
step, so two tests faking at once cannot both win). Keep such tests in one xUnit collection,
or give each its own application.

```csharp
using var events = Event.Fake(app);
using var queue = Queue.Fake(app);

(await app.PostAsync("/orders")).AssertCreated();

events.AssertDispatched<OrderPlaced>(e => e.Total == 42);
queue.AssertPushedOn<SendInvoice>("billing", job => job.OrderId == 7);
queue.AssertCount(1);
```

- `Event.Fake(app, typeof(OrderPlaced))` fakes only that event; `Event.FakeExcept`, `.Except(...)`, `Event.FakeFor`
  and `Event.FakeExceptFor` are Laravel's. `AssertDispatched`, `AssertDispatchedTimes`, `AssertNotDispatched`,
  `AssertNothingDispatched` and `AssertListening<TEvent, TListener>()`. An after-commit event is recorded when its
  transaction commits, and not at all if it rolls back, as in Laravel. A `FakeFilter.When(e => ...)` predicate gets
  the event object, where Laravel's closure gets the name and payload.
- `Queue.Fake` stands in for every queue connection: `AssertPushed`, `AssertPushedOn`, `AssertPushedWithChain`,
  `AssertPushedWithoutChain`, `AssertNotPushed`, `AssertNothingPushed` and `AssertCount`; `PushedRaw`, `RawPushes`
  and `ListenersPushed<TListener>`. Jobs that are not faked go to their real connection.
- `Bus.Fake` records `Dispatch`, `DispatchSync`, `DispatchAfterResponse`, chains and batches: `AssertDispatched`,
  `AssertDispatchedSync`, `AssertDispatchedAfterResponse`, `AssertChained` (classes, jobs and `Func<Job, bool>`
  entries, mixed), `AssertNothingChained`, `AssertNothingPlaced`, `AssertBatched` (a callback, or the jobs),
  `AssertNothingBatched`, `AssertBatchCount`, `DispatchedBatches`, and `HasJobs(...)`, `HasThenCallbacks()` and the
  like on a recorded `PendingBatch`.

The fakes reach M16's dispatchers through internal seams in LaraNet.Core. In a trimmed or Native AOT app the seams are
removed unless the app sets `<RuntimeHostConfigurationOption Include="LaraNet.Testing.Hooks" Value="true" Trim="true" />`,
as a test program published with Native AOT must.

### Mail and notifications

`Mail.Fake(app)` and `Notification.Fake(app)` fake M18's mail manager and notification dispatcher, with Laravel's
assertions and messages. They follow the same rules as the other fakes: one application each, disposed with the
`TestApplication`, and refused while another `TestApplication`'s fake of the same kind is live on a shared
application. LaraNet.Testing references LaraNet.Mail for them.

The names clash with the `LaraNet.Mail` namespace and the `LaraNet.Notifications.Notification` class, so alias them,
and put the aliases inside your namespace, or a namespace such as `MyApp.Tests.Mail` wins over them:

```csharp
namespace MyApp.Tests;

using Mail = LaraNet.Testing.Fakes.Mail;
using Notification = LaraNet.Testing.Fakes.Notification;

var mail = Mail.Fake(app);
var notifications = Notification.Fake(app);

(await app.PostAsync("/orders/7/ship")).AssertOk();

mail.AssertQueued<OrderShipped>(m => m.HasTo("ana@example.com"));
mail.AssertSent<Receipt>("ana@example.com");
mail.AssertOutgoingCount(2);
mail.Queued<OrderShipped>()[0].AssertHasSubject("Order #7 shipped").AssertSeeInHtml(app, "Ana & Bob");

notifications.AssertSentTo<OrderShippedNotice>(ana, (notice, channels) => channels.Contains("mail"));
notifications.AssertSentOnDemand<OrderShippedNotice>(1);
notifications.AssertCount(2);
```

- `Mail.Fake` records every mailable sent or queued through any mailer of the application, and sends nothing:
  `AssertSent` (a callback, a count, or addresses), `AssertSentTimes`, `AssertNotSent`, `AssertNothingSent`,
  `AssertQueued`, `AssertQueuedTimes`, `AssertNotQueued`, `AssertNothingQueued`, `AssertNotOutgoing`,
  `AssertNothingOutgoing`, `AssertSentCount`, `AssertQueuedCount` and `AssertOutgoingCount`; `Sent<T>` and
  `Queued<T>` to inspect. A subclass of the asked mailable counts, as Laravel's `instanceof`. As in Laravel, `RawAsync`,
  a view sent with `SendAsync`, and a notification's mail channel (after its `ToMail` runs) are dropped, while
  `HtmlAsync` and `PlainAsync` are sent by the real mailer, as Laravel's `MailFake` forwards `html` and `plain`. Laravel 12's
  `Mail::fake()` takes no list of mailables, so neither does `Mail.Fake`.
- On a mailable (`using LaraNet.Testing.Fakes;`): `AssertFrom`, `AssertTo`, `AssertHasCc`, `AssertHasBcc`,
  `AssertHasReplyTo`, `AssertHasSubject`, `AssertHasTag`, `AssertHasMetadata`, `AssertHasAttachment`,
  `AssertHasAttachedData`, and the body assertions `AssertSeeInHtml`, `AssertDontSeeInHtml`, `AssertSeeInOrderInHtml`,
  `AssertSeeInText`, `AssertDontSeeInText` and `AssertSeeInOrderInText`, which take the app (or its services) to
  render with. Each prepares the mailable first, as Laravel's `renderForAssertions`.
- `Notification.Fake` records notifications per notifiable (its class and `NotifiableKey`) by exact class, with the
  channels and the locale: `AssertSentTo` (a callback with the notification, channels, notifiable and locale, or a
  count; one notifiable or several), `AssertSentToTimes`, `AssertNotSentTo`, `AssertNothingSent`,
  `AssertNothingSentTo`, `AssertSentOnDemand`, `AssertSentOnDemandTimes`, `AssertSentTimes` and `AssertCount`;
  `Sent<T>(notifiable)` and `SentNotifications()` to inspect. Every callback may take one to four of the notification,
  channels, notifiable and locale. Queued and after-commit notifications are recorded at
  once, as in Laravel. `fake.Locale("es")` is Laravel's `Notification::locale` under the fake.

## Coming later

`Http::fake`, `Storage::fake` and cache spies are not planned in M19.

## Testing without a server or the testing package

`await app.Kernel.HandleAsync(Request.Create("GET", "/hello/ada"), CancellationToken.None)` runs the full pipeline in memory and returns the `Response`. `Request.Create` accepts a body, headers and query values. To test routes that need a user, authenticate through middleware as in production, for example a test middleware that calls `request.SetUser` from a header. A route with no middleware at all fails the [startup check](routing.md#build-and-startup-diagnostics), even if the test sets the user on the `Request` before calling `HandleAsync`.

`GeneratedRouteRegistry` is internal to your application, so a separate test project cannot call it. Put the configuration in a public method of your application and call that from both `Program.cs` and the tests:

```csharp
using LaraNet.Core.Hosting;
using LaraNet.Generated;

public static class App
{
    public static ApplicationBuilder Configure() => Application.Configure()
        .WithProviders(providers => providers.Add(new AppServiceProvider()))
        .WithRoutes(routes => routes.Map(GeneratedRouteRegistry.MapRoutes));
}
```

Alternatively, add `<InternalsVisibleTo Include="MyApi.Tests" />` to the application's project file.
