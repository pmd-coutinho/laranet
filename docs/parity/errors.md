# M24 · Error handling: parity with Laravel 12

This table maps Laravel 12's error handling (`Illuminate\Foundation\Exceptions\Handler`, `ReportableHandler`,
`Configuration\Exceptions` behind `withExceptions`, the `abort`, `abort_if`, `abort_unless`, `report`, `report_if`,
`report_unless` and `rescue` helpers, the `errors::` views, the debug page, and Blade's `e()`) to LaraNet. The
reference is `laravel/framework` v12.77.0 ([`conformance/m24-laravel`](../../conformance/m24-laravel)) and the
[errors documentation](https://laravel.com/docs/12.x/errors). The decision record is
[2026-12-18-m24-http-gates-crypt-errors.md](../decisions/2026-12-18-m24-http-gates-crypt-errors.md); the guide is
[Errors](../guide/errors.md).

Status words: **Same**, **Different**, **Extension** and **Left out**, as in the [storage table](storage.md). Test names
are `Class.Method` in `tests/LaraNet.Tests/Errors/`. The code is `LaraNet.Core.Exceptions`; the kernel and the web
group's `RenderWebErrors` both hand exceptions to it. Every exception in the PHP recording has a mirrored case
(`ErrorConformanceM24Tests.Every_recorded_exception_is_mirrored`).

## Configuration (`withExceptions`)

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `->withExceptions(function (Exceptions $e) { ... })` | `Application.Configure().WithExceptions(e => ...)`, or `services.AddExceptionHandling(e => ...)` | Same | `ExceptionHandlerM24Tests.Report_callbacks_run_and_can_stop_logging` |
| `report(fn (X $e) => ...)`, `reportable`, `->stop()`, a callback returning `false` | `Report<X>(Action<X>)` (returns a handler with `Stop()`), `Report<X>(Func<X, bool>)` | Same | Matched with `is X`, not closure reflection. `ExceptionHandlerM24Tests.Report_callbacks_run_and_can_stop_logging` |
| `render(fn (X $e, Request $r) => ...)`, `renderable` | `Render<X>(Func<X, Request, Response?>)` | Same | A null answer falls through. `ExceptionHandlerM24Tests.Render_and_respond_callbacks` |
| `respond(fn ($response, $e, $request) => ...)` | `Respond(Func<Response, Exception, Request, Response>)` | Same | `ExceptionHandlerM24Tests.Render_and_respond_callbacks` |
| `dontReport`, `dontReportWhen`, `stopIgnoring`, `dontReportDuplicates` | `DontReport<X>()`, `DontReportWhen`, `StopIgnoring<X>()`, `DontReportDuplicates()` | Same | The internal list is Laravel's (`AuthorizationException`, `HttpException`, `ModelNotFoundException`, `ValidationException`, ...). `ExceptionHandlerM24Tests.Dont_report_and_stop_ignoring`, `ExceptionHandlerM24Tests.Dont_report_duplicates`, `ExceptionHandlerM24Tests.Http_exceptions_are_not_reported` |
| `throttle(fn (X $e) => Limit::perMinute(1) or Lottery::odds(1, 100))` | `Throttle<X>(Func<X, ExceptionThrottle?>)` with `ExceptionThrottle.PerMinute(...)`, `ExceptionThrottle.Odds(1, 100)` | Different | `PerSecond`, `PerMinute`, `PerMinutes`, `PerHour`, `PerDay`, `By(key)` as Laravel's `Limit`. Laravel counts in the cache (shared by every server); LaraNet counts in the handler's memory, keyed `illuminate:foundation:exceptions:{type}` or the `By` key, so each process has its own window. `ExceptionHandlerM24Tests.Throttle_limits_reports` |
| `context(fn () => [...])`, an exception's `context()` | `Context(Func<Exception, IReadOnlyDictionary<string, object?>>)`, `IExceptionContext.Context()` | Same | Written as a log scope. `ExceptionHandlerM24Tests.Level_context_and_map` |
| `level(X::class, LogLevel::CRITICAL)` | `Level<X>(LogLevel.Critical)` | Same | `ExceptionHandlerM24Tests.Level_context_and_map` |
| `map(X::class, fn ($e) => new Y)` | `Map<X>(Func<X, Exception>)` | Same | `ExceptionHandlerM24Tests.Level_context_and_map` |
| `shouldRenderJsonWhen(fn ($request, $e) => ...)` | `ShouldRenderJsonWhen(Func<Request, Exception, bool>)` | Same | `ExceptionHandlerM24Tests.Should_render_json_when` |
| `dontFlash`, `truncateRequestExceptionsAt`, `dontTruncateRequestExceptions` | — / `RequestException.TruncateAt` (null for no truncation) | Left out / Same | Old input is flashed by M9's session rules. The HTTP client's `RequestException` message truncates the body at 120 characters by default, as Laravel. `HttpConformanceM24Tests.Request_exception_messages_use_guzzles_summary` |
| An exception's own `report()` and `render($request)` | `IReportableException.Report()`, `IRenderableException.Render(Request)` | Same | `ExceptionHandlerM24Tests.Self_reporting_exceptions_skip_the_log`, `ExceptionHandlerM24Tests.Render_and_respond_callbacks` |

## Rendering

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| JSON for an API request, without debug: `{"message": "Server Error"}` (500), or the HTTP exception's message, pretty-printed with unescaped slashes | The same body and status from the kernel (every non-web route) and from the web group when the request expects JSON; the 500 also carries `X-Correlation-Id` | Same | The kernel's old 500 body was `{"error":"Internal Server Error"}`. `ErrorConformanceM24Tests.Json_without_debug_matches_laravel`, `ExceptionHandlerM24Tests.The_kernel_renders_laravels_server_error_and_reports_with_a_correlation_id` |
| JSON with `APP_DEBUG`: `message`, `exception`, `file`, `line`, `trace` | The same keys; `exception` is the CLR type name, `trace` the .NET frames (`file`, `line`, `function`, `class`; no `type`, which is PHP's `->`/`::`). Secret values are scrubbed | Different | Only where the debug page may render (below). `ErrorConformanceM24Tests.Json_with_debug_has_laravels_keys`, `DebugPageM24Tests.The_json_scrubs_secrets` |
| `abort($code, $message, $headers)`, `abort_if`, `abort_unless`; `abort(404)` is a `NotFoundHttpException` | `ErrorHelpers.Abort`, `AbortIf`, `AbortUnless` (`using static LaraNet.Core.Exceptions.ErrorHelpers;`), throwing `HttpException` or `NotFoundHttpException` | Same | Codes, messages and headers recorded from Laravel. `ErrorConformanceM24Tests.Abort_throws_what_laravel_throws` |
| `abort($response)` | `Abort(Response)` throws `HttpResponseException` | Same | `ExceptionHandlerM24Tests.Abort_with_a_response_and_conditions` |
| `report($e)`, `report('message')`, `report_if`, `report_unless` | `Report`, `ReportIf`, `ReportUnless`, and `request.Report(e)` | Same | The static helpers use the handler of the application whose request, server or console command is running (an `AsyncLocal` the kernel and `Application.RunAsync` set); outside any application's flow, the application built last. `request.Report(e)` uses the request's own. `ExceptionHandlerM24Tests.Report_callbacks_run_and_can_stop_logging`, `ExceptionHandlerM24Tests.Rescue_returns_the_fallback_and_reports`, `ReviewFixesM24ErrorTests.The_static_report_helper_uses_the_handler_of_the_running_application` |
| `rescue($callback, $rescue, $report)` | `Rescue(...)` and `RescueAsync(...)` | Same | `ExceptionHandlerM24Tests.Rescue_returns_the_fallback_and_reports` |
| `ModelNotFoundException` → 404, `AuthorizationException` → 403 or its status, `TokenMismatchException` → 419, `ValidationException` → 422 | The same (M23 added the first) | Same, except the 422 body | The 422 body is LaraNet's validation shape from M5, not Laravel's `{"message", "errors"}`. `ErrorConformanceM24Tests.Json_without_debug_matches_laravel`, `ExceptionHandlerM24Tests.Validation_exceptions_render_422` |
| `HttpResponseException` | The same: its response is returned | Same | `ExceptionHandlerM24Tests.Abort_with_a_response_and_conditions` |
| HTML: the view `errors::{status}`, then `errors::{4xx\|5xx}` | A compiled view `Views/errors/{status}.blade.html`, then `errors/4xx` or `errors/5xx`, whose model is `ErrorPage` | Different | The views are registered per process: they are compiled into the assembly and registered when it loads, so two applications sharing an assembly share them. A per-application page set is an `IHtmlErrorPages` registered in that application's services. `ExceptionHandlerM24Tests.Per_status_error_views_replace_the_default_page` |
| Laravel's default error views | M9's default pages | Different | LaraNet's own markup |
| Browser requests to an API route get HTML | The kernel answers JSON for every non-web route | Different | M9's split: the web group renders pages |

## The debug page

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| Rendered whenever `APP_DEBUG` is true, in any environment | Rendered only when `app.debug` is true **and** the environment is `local`, `development`, `dev`, `testing` or `test`; in production a startup warning says debug is ignored | Different | Stricter. `DebugPageM24Tests.Debug_needs_app_debug_and_a_development_environment`, `DebugPageM24Tests.Production_never_shows_the_page`, `ErrorConformanceM24Tests.Debug_is_ignored_outside_development_environments` |
| Shows request headers and body as they are | Masks `Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`, `X-CSRF-TOKEN`, `X-XSRF-TOKEN` and any header whose name contains `token`, `secret`, `key`, `password`, `auth`, `session`, `signature` or `credential`; the body is not shown | Different | Stricter. `DebugPageM24Tests.The_page_escapes_everything_and_hides_secrets`, `DebugPageM24Tests.Secret_header_names` |
| Whoops' `debug_hide` / `debug_blacklist` hid `APP_KEY`, `DB_PASSWORD` and similar from the environment listing | No environment or configuration listing at all. These values are replaced with `********` wherever they appear in the message or trace, in HTML and JSON: every environment variable named like a secret (`KEY`, `SECRET`, `PASSWORD`, `TOKEN`, `PASS`, `CREDENTIAL`, `DSN`, `CONNECTION`, `AUTH`, `PRIVATE`, `SALT`); every configuration key named like one and every `ConnectionStrings` value, in `ConfigRepository` (`config/*.json`, `.env`), `AppConfig` and a registered `IConfiguration` (so `appsettings.Development.json` is covered); and every user-secrets value | Different | Stricter. `DebugPageM24Tests.The_page_escapes_everything_and_hides_secrets`, `DebugPageM24Tests.The_json_scrubs_secrets`, `DebugPageM24Tests.Secret_variable_names`, `ReviewFixesM24ErrorTests.A_secret_only_in_appsettings_development_is_masked`, `ReviewFixesM24ErrorTests.A_secret_only_in_user_secrets_is_masked`; under Native AOT, `tests/aot/LaraNet.HttpClient.AotProof` |
| An HTTP exception (`abort(404)`) in debug, with no `errors::404` view: Ignition's page | Its status page (M9's default or `errors/404`), never the debug page | Different | Stricter: the debug page is for unexpected failures. `DebugPageM24Tests.Http_exceptions_keep_their_page_in_debug` |
| Escaped with Blade's `e()` | Every value HTML-encoded with `e()`'s rules | Same | `DebugPageM24Tests.The_page_escapes_everything_and_hides_secrets` |

## Blade's `e()`

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `e()`: `htmlspecialchars(..., ENT_QUOTES \| ENT_SUBSTITUTE, 'UTF-8', true)`; `'` becomes `&#039;` | `{{ }}`, `e()` and every encoded attribute: `&amp;`, `&lt;`, `&gt;`, `&quot;`, `&#039;` (it was `&#39;` before M24) | Same | A corpus of 400 strings recorded from PHP. `ErrorConformanceM24Tests.E_matches_laravel_over_the_corpus` |
| Invalid UTF-8 becomes U+FFFD (`ENT_SUBSTITUTE`) | A lone surrogate becomes U+FFFD | Same | .NET strings cannot hold invalid UTF-8; their nearest case is checked. `ErrorConformanceM24Tests.E_substitutes_lone_surrogates_as_ent_substitute_does` |
