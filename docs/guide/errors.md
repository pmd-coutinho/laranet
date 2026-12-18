# Errors

`LaraNet.Core.Exceptions` is Laravel's exception handler: one place that reports (logs) and renders what a request
throws. It has the `withExceptions` registry, the `abort`, `report` and `rescue` helpers, per-status error views, and a
debug page. The [parity table](../parity/errors.md) maps Laravel's API to LaraNet's; the
[M24 decision](../decisions/2026-12-18-m24-http-gates-crypt-errors.md) explains the differences.

## Configuration

```csharp
var app = Application.Configure()
    .WithExceptions(e =>
    {
        e.Report<PaymentFailed>(error => alerts.Send(error.Message)).Stop(); // report, then skip the log
        e.Render<PaymentFailed>((error, request) => Response.Json(new JsonObject { ["error"] = "payment" }, JsonEncodingOptions.Default, 402));
        e.DontReport<OperationCanceledException>();
        e.Throttle<ExternalApiDown>(_ => ExceptionThrottle.PerMinute(1));
        e.Context(_ => new Dictionary<string, object?> { ["release"] = "2026.12" });
        e.Level<SlowQuery>(LogLevel.Warning);
        e.ShouldRenderJsonWhen((request, _) => request.Path.StartsWith("/api", StringComparison.Ordinal));
    })
    .Build(args);
```

Without `Application.Configure`, call `services.AddExceptionHandling(e => ...)`. Callbacks match an exception with
`is`, as Laravel matches a closure's parameter type:

- **Reporting:** a `Report` callback returning `false` stops the report. `StopIgnoring<T>()` reports a type the
  framework leaves out (`AuthorizationException`, `HttpException`, `ModelNotFoundException`, `ValidationException`, …).
  `DontReportDuplicates()` reports each exception instance once.
- **Changing what is reported:** `Map<T>` replaces an exception before it is reported and rendered.
- **Rendering:** `Respond` changes every response the handler renders.
- **Exceptions that handle themselves:** an exception can implement `IReportableException`, `IRenderableException` or
  `IExceptionContext`.

`Throttle` counts in the handler's memory, one window per process. Laravel counts in the cache, shared by every
server.

## Helpers

```csharp
using static LaraNet.Core.Exceptions.ErrorHelpers;

AbortIf(post is null, 404);
AbortUnless(user.IsAdmin, 403, "Admins only.");
Abort(Response.Redirect("/login"));                         // HttpResponseException

Report(new InvalidOperationException("odd state"));        // logged, the request carries on
var rate = Rescue(() => rates.Current(), rescue: 1.0m);    // the fallback, and the error reported
```

The static `Report` helpers use the handler of the application that is running the current code: the one handling the
request, or the one whose server or console command started it. Outside any application's flow (a thread it did not
start) they use the application built last. In a request, `request.Report(e)` uses that request's application.

## What a client sees

- **API routes** answer JSON. A 500 is `{"message": "Server Error"}`, and an HTTP exception gives its status and
  message. This is Laravel's body, pretty-printed. The 500 also carries `X-Correlation-Id`, which matches the log entry.
- **Authorization:** an `AuthorizationException` is a 403 with its message (default `This action is unauthorized.`), or
  the status it was given.
- **Other statuses:** a `ModelNotFoundException` is a 404, and a CSRF failure is a 419.
- **Web routes** render HTML pages, or JSON when the request expects JSON.

### Error views

Add a view named for the status, `Views/errors/404.blade.html`, or for its class, `Views/errors/5xx.blade.html`. Its
model is `ErrorPage`:

```html
@model(LaraNet.Core.Web.ErrorPage)
<h1>{{ Model.StatusCode }} · {{ Model.Title }}</h1>
<p>{{ Model.Message }}</p>
```

Without one, M9's default page is used. Error views are registered per process, when the assembly that holds them
loads, so two applications sharing an assembly share them. For pages that differ per application, register an
`IHtmlErrorPages` in that application's services.

## The debug page

With `APP_DEBUG=true`, an unexpected exception shows a page with its type, message and stack frames, and the request's
headers. JSON requests get Laravel's debug keys: `message`, `exception`, `file`, `line` and `trace`. The debug page is
stricter than Laravel's:

- **Environment:** it is shown only in `local`, `development`, `dev`, `testing` or `test`. In any other environment
  `APP_DEBUG` is ignored, with a warning at startup.
- **Headers:** `Authorization`, `Cookie`, CSRF headers and any header whose name looks secret are masked. The request
  body is never shown.
- **Secrets:** there is no listing of the environment or configuration. These values are replaced with `********`
  wherever they appear: every environment variable whose name looks secret (`*KEY*`, `*SECRET*`, `*PASSWORD*`,
  `*TOKEN*`, …); every configuration key that looks secret and every `ConnectionStrings` value, from `config/*.json`,
  `.env`, `appsettings*.json` and a registered `IConfiguration`; and every value in the application's user secrets.
- **Escaping:** everything is HTML-encoded.
- **HTTP exceptions:** an `abort(404)` keeps its normal page even in debug.

## Escaping

`{{ }}`, `e()` and encoded attributes write `'` as `&#039;`, as PHP's `htmlspecialchars` does. Before M24 it was
`&#39;`.
