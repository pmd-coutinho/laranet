# M9 · Browser foundations

**2026-12-15 · Kept** after the [benchmarks](#2026-12-15--benchmarks): the publishing API is unchanged within the comparison rules, and API routes allocate nothing extra once a regression the benchmark found was fixed (`Response` had grown by 8 B).

**2026-12-14 · Implemented, benchmarks pending.** LaraNet can serve a browser on raw Kestrel: HTML pages and error pages, forms and uploads, encrypted cookies, sessions in a cookie or PostgreSQL, CSRF protection, redirects with flash data and old input, named routes, cookie login, static files and Vite assets. The security tests pass on raw Kestrel and through the ASP.NET Core adapter, including the regression tests for an independent review's findings ([Review](#review)). An allocation test shows that API routes allocate nothing extra when an app also has web routes. The load benchmarks that the [M9 keep rule](../history/milestones-m0-m10.md#m9--browser-foundations) needs have not been run; they will run with the other benchmarks on a quiet machine.

## What we built

The [M9 plan](../history/milestones-m0-m10.md#m9--browser-foundations) asked whether LaraNet can serve a browser safely. The code is in [LaraNet.Core/Web](../../src/LaraNet.Core/Web/) and [LaraNet.Data/Sessions](../../src/LaraNet.Data/Sessions/), and the usage guide is [Browser routes](../guide/browser.md#browser-routes).

| Roadmap item | What exists |
|---|---|
| `web` and `api` groups | `router.Web()` runs `RenderWebErrors`, `StartSession`, `VerifyCsrfToken` and `AuthenticateSession`. Every other route is an API route; `router.Api()` makes that explicit. `Build()` reports web routes without `AddWeb()` |
| HTML responses and error pages | `Response.Html`, `Html.Encode`, `IHtmlErrorPages` with 401, 403, 404, 405, 409, 413, 419, 422, 429 and 500 pages. An HTML 404 for unmatched browser requests when the app has web routes |
| Static files and Vite | `StaticFileHandler`: strong ETag, `Last-Modified`, 304, immutable caching for `/build/assets/`, `.br`/`.gz` variants. `Vite.Tags` from the manifest or the dev server (`public/hot`); `ViteDevProxy` for Vite's paths, loopback peers and hosts only, path forwarded still encoded |
| Forms, uploads, `_method` | Form bodies are read with ASP.NET Core's `FormFeature` under per-request limits (413 when exceeded). The generator binds `[FromBody] IFormRequest` from form fields with the query binders, then runs `Validate()`, in a separate `__WebForm` dispatcher that only web routes use. `_method` reaches PUT, PATCH and DELETE web routes |
| Signed and encrypted cookies | `CookieProtector` on standalone Data Protection, one purpose per cookie name, and a separate purpose tree for signing |
| Sessions | `Session` with flash aging, `Regenerate`, `Invalidate`; `CookieSessionStore` (trims old input that does not fit), `PostgresSessionStore`, `InMemorySessionStore` (server stores never re-create a revoked session); idle and absolute timeouts |
| CSRF | `_token`, `X-CSRF-TOKEN`, `X-XSRF-TOKEN` from the encrypted `XSRF-TOKEN` cookie; 419; fixed-time comparison |
| Redirects | `Redirect.To`, `Away`, `Route`, `Back`, `Intended`; `.With`, `.WithErrors`, `.WithInputAsync`. A 422 on a web form becomes a redirect back with errors and old input |
| Named routes | `.Name("posts.edit")`, `UrlGenerator.Route(...)`; duplicate names fail `Build()` |
| Cookie login | `request.Login(user, id)` and `request.Logout()`; `ISessionUserProvider` feeds `[CurrentUser]` and `[Can<TUser>]` unchanged. A 401 on a web page redirects to the `login` route and back afterwards |

The publishing app gained [web routes](../../samples/Publishing/Publishing.App/Routes/WebRoutes.cs): sign in, sign out, an upload form and, with PostgreSQL, draft pages that list, create, edit (owner only, through the M4 `DraftEditPolicy`) and publish posts (through the M5 `PostPublication`). The pages are plain HTML strings until M10. A migration adds the `laranet_sessions` table. The API routes, their responses and the route listing are unchanged.

## Key decisions

- **ASP.NET Core pieces reused as libraries.** Data Protection (cookie encryption, `EphemeralDataProtectionProvider` or file-system keys), `FormFeature`/`FormOptions`/`FormReader` (urlencoded and multipart parsing, streamed uploads that spill to temporary files over 64 KiB), `IHttpMaxRequestBodySizeFeature`, `SetCookieHeaderValue`, `FileExtensionContentTypeProvider`, `HttpResponse.SendFileAsync`, `HtmlEncoder` and `HttpClient` all work on raw Kestrel without MVC or the Generic Host. Core still builds with no trim or AOT warnings.
- **ASP.NET Core pieces not used.** The session, antiforgery and cookie authentication middleware need the ASP.NET Core pipeline and `HttpContext` features LaraNet does not set up, and they do not follow Laravel's semantics (flash data, `XSRF-TOKEN`, 419). `StaticFileMiddleware` does not serve precompressed variants and needs `IWebHostEnvironment`. MVC's `IsLocalUrl` would bring in MVC; LaraNet's check is stricter (no backslashes or control characters). The PostgreSQL store uses plain SQL on `DbDataSource` instead of an EF Core context, so a page view costs one select and one update (an insert for a new or regenerated ID).
- **Form binding only on web routes, in its own dispatcher.** For an action whose `[FromBody]` form request the query binders can handle (a concrete record or class), the generator emits a second dispatcher, `{Controller}_{Action}__WebForm`, that also reads form bodies. A generated module initializer registers each pair with `WebFormDispatchers`. A `RouteEndpoint` created inside `router.Web()` swaps in the twin; every other route keeps the dispatcher it was given. API routes therefore run the pre-M9 code and still answer a form body with 415. Mapping a lambda that calls a dispatcher, rather than the dispatcher itself, gets no twin. The generator cannot see which group a route is mapped in, because routes are mapped by code at startup; the swap at map time is how the choice reaches it. The twin pairing uses delegates, not reflection by name, so it is trim- and AOT-safe.
- **`_method` only reaches web routes, from form POSTs.** A spoofed method never turns a POST into an API PUT. Kernel requests without a raw HTTP body (tests through `Request.Create`) are not spoofed. `X-HTTP-Method-Override` is not supported.
- **CSRF reads the form before checking.** A form that is too large returns 413, not 419. A `_token` inside a JSON body is not read; JSON clients send a header.
- **`SameSite=Lax`, `HttpOnly`, `Secure` on HTTPS.** Lax stops cross-site POSTs carrying the session cookie and keeps top-level links working. `Secure` follows the request by default, so local HTTP works.
- **Persistent session cookie that expires with the idle timeout**, renewed on each web response. Laravel's default is the same.
- **Absolute timeout added.** Laravel has only the idle timeout. Twelve hours by default, checked with no tolerance. The idle check accepts a last-activity time up to five minutes in the future (clock skew between instances); anything later ends the session.
- **`Redirect.Back` is stricter than Laravel.** It uses the `Referer` only when it has the request's own scheme, host and port, then the last page shown in this session, so a hostile `Referer` cannot redirect off-site. Stored URLs keep the browser's percent-encoding, and every `Location` is encoded to ASCII.
- **Forwarded headers only from configured proxies.** `WebOptions.TrustedProxies` lists networks whose `X-Forwarded-Proto` and `X-Forwarded-Host` (rightmost value) are believed. With it, a request through a TLS-terminating proxy counts as HTTPS for `Secure` cookies and the `Referer` check. It is empty by default, so nobody's forwarded headers are believed until the deployment says which proxy to trust. `SecureCookies = Always` remains for forcing `Secure`.
- **Logout revokes for good on server stores.** A server store inserts only a new or regenerated ID and otherwise updates the existing row (`UPDATE … WHERE id`, never an upsert). A request that loaded the session before a logout finds the row gone. It saves nothing and sends no session or `XSRF-TOKEN` cookie, so neither a copied cookie nor a slow second tab can bring the session back.
- **The cookie store trims instead of failing.** A session over 2,800 bytes loses old input first, largest field first, then the previous and intended URLs, then the flashed errors, with a logged warning. It throws only when the application's own values do not fit.
- **HTML 404 for unmatched requests only for browsers.** Only `GET` or `HEAD` requests that accept `text/html` get it, and only when the app has web routes. API clients keep the plain-text 404.
- **Cookie store is the default**, as Laravel's file driver would be impractical without a shared disk. The sample uses the PostgreSQL store whenever it has a connection string, because only a server store can revoke sessions.
- **Session ID check before the database.** IDs are 32 random bytes; a cookie that does not decrypt, or decrypts to anything but a 43-character base64url string, is never sent to the store.

## Security test coverage

86 new tests (424 in the suite): 56 unit tests in [BrowserM9UnitTests.cs](../../tests/LaraNet.Tests/BrowserM9UnitTests.cs), 24 over real sockets in [BrowserM9Tests.cs](../../tests/LaraNet.Tests/BrowserM9Tests.cs) (three tests run on both hosts), 5 on PostgreSQL in [BrowserM9DatabaseTests.cs](../../tests/LaraNet.Tests/BrowserM9DatabaseTests.cs) and 1 allocation test in [AllocationTests.cs](../../tests/LaraNet.Tests/AllocationTests.cs). 25 of them came with the review fixes.

| Attack or property | How it is tested |
|---|---|
| CSRF bypass (raw Kestrel and adapter) | No token, empty, altered or case-folded token, the attacker's own valid token, repeated `_token` fields, `X-XSRF-TOKEN` carrying the plain token, the attacker's cookie, another cookie's ciphertext or a value from other keys, a cross-site post without the victim's cookies, `_method` on a tokenless post, and a `_token` inside a JSON body. All return 419 (JSON 419 for JSON clients) and the action does not run. Each accepted token form, and `GET`, pass |
| Session fixation | A planted pre-login cookie gets a new session ID at login. On PostgreSQL the planted ID is deleted, so the attacker's copy becomes a fresh anonymous session. A forged but correctly encrypted ID is never adopted, and a malformed one never reaches SQL |
| Cookie tampering | Every single-character change, values encrypted for another cookie name, values from another key ring, and a signed cookie with a swapped value read as missing. Over HTTP, a tampered session cookie and forged session payloads (plain, base64 or encrypted with other keys) start a new anonymous session |
| Logout | The CSRF token changes. On PostgreSQL a copied signed-in cookie no longer authenticates. On the in-memory and PostgreSQL stores, a copied cookie's request and the user's second tab, both in flight during the logout, do not re-create the session and send no `Set-Cookie`. The cookie store's limit is documented |
| Open redirects | `//evil`, `/\evil`, `https://evil`, `javascript:`, encoded and control-character variants, and hostile `Referer` headers for `Redirect.Back` and `Intended`. Non-ASCII and encoded paths (`%C3%A9`, `%3F`, `%23`) come back encoded, and a decoded URL left in an old session still redirects. Forwarded headers count only from a configured proxy |
| Oversized uploads (both hosts) | A file over the per-file limit, a body over the request limit, and a chunked body with no `Content-Length` return 413; the session still works afterwards. A valid upload streams through and its SHA-256 matches |
| Session isolation | Four signed-in users and two anonymous clients interleave 25 requests each over two shared keep-alive connections, with async suspension in the action. No user, session ID or counter crosses requests. The same run, with 20 requests each, passes on the PostgreSQL store |
| Timeouts | Idle and absolute timeouts end the session with a controllable clock |
| Error pages | 403, 404, 409, 419 and 500 as HTML on web routes (the session cookie survives the error page), JSON for `expectsJson` requests, no exception text on the 500 page, API errors and the API 404 unchanged, no `Set-Cookie` on API responses |
| Static files and the Vite proxy | Path traversal (`..`, encoded, backslashes, NUL, hidden files), ETag/304, precompressed variants and `Vary`, immutable caching for hashed assets. The proxy refuses `%3F` and `%23` in the path, forwards other escapes encoded, and ignores requests for a non-loopback `Host` or from a non-loopback peer |
| Form bodies | Content types that only start like a form type, and a multipart body without a boundary, get 415 or 400, never 500, on a web action and on a path where the kernel reads `_method`. A failed form with a 3,000-character field on the cookie store redirects back with its errors |
| API pays nothing | API GET, JSON POST and form POST allocate the same in an app with and without web routes (128 B, the request scope). A counting session store sees no calls for API requests. An API route keeps the JSON-only dispatcher; the same action in a web route gets the `__WebForm` twin |

## Hosting-cost log

The ASP.NET Core host gives sessions, antiforgery, static files, cookie authentication and form limits as middleware; on raw Kestrel LaraNet had to build them. This milestone was built in one working session by an agent, so the effort below is measured in code rather than hours.

| Area | Built for raw Kestrel | Lines | What the ASP.NET Core host provides |
|---|---|---:|---|
| Sessions and stores | `Session`, cookie, in-memory and PostgreSQL stores, `StartSession` | ≈ 700 | `AddSession`/`UseSession` (distributed cache, no flash data or ID regeneration API) |
| Antiforgery | `VerifyCsrfToken`, XSRF cookie | ≈ 70 | `AddAntiforgery` (different token format; no `XSRF-TOKEN` cookie by default) |
| Static files | `StaticFileHandler` | ≈ 160 | `UseStaticFiles` (no precompressed variants without extra work; `MapStaticAssets` in .NET 9+ adds them at build time) |
| Cookie login | `SessionAuth`, `AuthenticateSession` | ≈ 50 | Cookie authentication handler |
| Form limits | `FormBinding` setting `MaxRequestBodySize` and `FormOptions` per request | ≈ 160 | `FormOptions` through DI and `[RequestSizeLimit]` |
| Error pages | `RenderWebErrors`, `DefaultHtmlErrorPages` | ≈ 110 | `UseStatusCodePages`, `UseExceptionHandler` |

About 2,150 lines of framework code in total, plus about 1,900 lines of tests, after the review fixes. Most of the work is the Laravel semantics (flash aging, redirect-back, old input, 419, `XSRF-TOKEN`) that the ASP.NET Core middleware would not have given either. What only the host would have given is the form limits wiring and the static file handler. No hosting incident occurred. Both hosts passed the same browser tests, and a manual run of the publishing app with `--aspnet-host` behaved the same.

## Generated code compared with 5e348cb

Both trees were built with `-p:EmitCompilerGeneratedFiles=true`, and `GeneratedRouteRegistry.g.cs` was compared for the publishing app and the test project.

- **Publishing app (`PoC.App`).** No line of the 5e348cb output was removed or changed. All API dispatchers, including `PostController_Store` and `DirectPublishingController_UpdateDraft`, are byte-identical. The diff only adds code: the new web controllers' dispatchers, five `__WebForm` twins (for the two API actions above and for `SessionController_Store`, `DraftPageController_Store` and `DraftPageController_Update`), and the `GeneratedWebFormDispatchers` module initializer. The API routes map the unchanged dispatchers, so the twins of the two API actions are never used by them.
- **Test project.** The new code and the twins are added in the same way. The only changed lines are the indices in `FormRequiredMembers` field names (`F0_…` became `F1_…`, and so on). The generator numbers those fields across the whole compilation, and the new `SignupController` test action comes first. With the indices normalized, no line of the 5e348cb output was removed or changed. An application that adds no new form-request action keeps its field names.

The first review found that `PostController_Store` and `DirectPublishingController_UpdateDraft` had gained an `IsWebForm` branch. That was true of the reviewed diff; the twin dispatchers replaced it.

## Bug found on the way

`Response.Utf8` returned 500 on live Kestrel: writing the bytes with `BuffersExtensions.Write` on the response `PipeWriter` threw. It had only been used in in-memory tests. It now uses `BodyWriter.WriteAsync`, and the browser tests cover it over a real socket.

## Known gaps

- **The PostgreSQL session store writes on every request**, even when nothing in the session changed, so a page view costs one synchronous commit more than with the cookie store ([benchmarks](#2026-12-15--benchmarks)).
- **Cookie store cannot revoke.** A copied cookie works until its idle or absolute timeout, and a request in flight during logout sends its stale cookie back to the same browser. Use the PostgreSQL store when logout must end the session everywhere.
- **Cookie store and large forms.** Old input that does not fit in 2,800 bytes is dropped, so a long field is not refilled after a failed submission. Use a server store for such forms.
- **Concurrent requests in one session** write last-wins, as in Laravel without session locking.
- **`IFormFile` cannot be a property of an `IFormRequest`.** Read uploads with `FormBinding.ReadAsync`.
- **Static files:** no Range requests and no directory index files. Vite's HMR WebSocket is not proxied; the browser connects to the dev server directly.
- **No rate limiting on login**, and the sample signs in with a shared demo password. Production apps need password hashes and throttling.
- **`--routes` does not show route names or the web/api group.**
- **Data Protection keys at rest.** With `KeysDirectory`, keys are stored unencrypted on Linux; the README says to restrict the directory or register a provider that protects keys.
- **Error pages are minimal** until M10 provides views.

## Review

An independent adversarial review of the uncommitted diff found 0 critical, 3 major, 3 minor and 4 nit findings: [findings report](../evidence/m9-review/findings.md). Every finding, and the one new finding from the verification pass, is fixed. Each fix has a regression test that fails without it. The tests were checked by reverting the fix, except where noted. A second pass verified all ten fixes (PASS, in the report's Verification section) and found one new minor issue, N1, fixed below.

| # | Finding | Fix | Regression test |
|---|---|---|---|
| 1 (major) | A request in flight during logout re-created the deleted session | `ISessionStore.SaveAsync` takes `exists`. Server stores update only an existing session (PostgreSQL `UPDATE … WHERE id`, in-memory `TryUpdate`) and insert only a new or regenerated ID. A revoked session returns null, and `StartSession` then sends no session or `XSRF-TOKEN` cookie | `LogoutRace_AnInFlightRequestNeverRecreatesTheSession_InMemoryStore`, `…_PostgresStore`, `InMemorySessionStore_NeverRecreatesASessionDestroyedAfterItWasLoaded`, `PostgresSessionStore_ExpiresAndPrunesOnItsOwnClock` (update of a missing row) |
| 2 (major) | A non-ASCII path stored as `url.intended` or `_previous.url` made the redirect a 500, persistently with the cookie store | Stored URLs are the request's raw target (still percent-encoded). `Response.Redirect` percent-encodes non-ASCII characters, controls and spaces in every `Location`, so an old decoded value redirects too | `NonAsciiAndEscapedPaths_AreStoredEncoded_AndRedirectBackSafely`, `RedirectLocations_AreAlwaysValidHeaderValues` |
| 3 (major) | On the cookie store, a failed form with a long field overflowed the cookie: a 500, and the input was lost | `CookieSessionStore` trims: old input largest-first (errors kept), then the previous and intended URLs, then the errors, with a warning. The limit is documented | `CookieStore_FailedFormWithALongField_RedirectsBackWithErrors_NotA500`, `CookieSessionStore_TrimsOldInputThatDoesNotFit_KeepingErrorsAndShortFields` |
| 4 (minor) | A content type that only starts like a form type gave a 500 | Exact media-type match (followed by nothing, `;` or whitespace). The form reader's `InvalidOperationException` and `IOException` become 400 in `FormBinding` and in the kernel's `_method` read | `LookalikeFormContentTypes_Get4xx_NotA500` (3 cases) |
| 5 (minor) | The Vite proxy forwarded the decoded path | Forwards `Path.ToUriComponent()`, refuses a decoded `?` or `#` with 400, and proxies only requests for loopback hosts (`ViteOptions.ProxyAllowedHosts`). A stray `public/hot` file is documented | `ViteDevProxy_ForwardsViteRequestsToTheDevServer` (extended) |
| 6 (minor) | Behind a TLS-terminating proxy, `Redirect.Back` ignored the `Referer` | `WebOptions.TrustedProxies` (off by default) believes `X-Forwarded-Proto`/`-Host` from listed networks, for the `Referer` check and `Secure` cookies | `TrustedProxy_ForwardedHttpsCounts_OnlyWhenTheProxyIsConfigured` (trusted and untrusted) |
| 7 (nit) | API dispatchers gained an `IsWebForm` branch | Separate `__WebForm` twin dispatchers, used only by web routes; generated output compared above | `FormBinding_IsGeneratedOnlyIntoTheWebTwin_ApiRoutesKeepThePreM9Dispatcher` (does not compile without the fix) |
| 8 (nit) | `Sign(name)` shared a purpose with `Encrypt(name + ".signed")` | Signing uses its own purpose tree (`LaraNet.Cookies.v1.Signing`). Signed cookies issued before this change no longer verify | `SignedCookies_UseTheirOwnPurpose_NotAnotherCookiesEncryptionPurpose` |
| 9 (nit) | `KeysDirectory` keys are stored unencrypted | Documented in the Core README (file permissions, or a provider that protects keys) | Documentation only |
| 10 (nit) | This record misstated the clock-skew tolerance | Reworded under [Key decisions](#key-decisions) to match the code | Documentation only |
| N1 (minor, verification pass) | The Vite proxy checked only the `Host` header, so a machine on the network sending `Host: localhost` was proxied | The proxy also requires a loopback peer address (IPv4-mapped included). `ViteOptions.ProxyAllowRemoteClients` opts out for a deliberate setup such as a dev container; `ProxyAllowedHosts` is documented as not an access control | `ViteDevProxy_ServesOnlyLoopbackPeers_EvenWithHostLocalhost` (7 cases) |

## 2026-12-15 · Benchmarks

Evidence: [README](../evidence/m9-bench/README.md) (machine, protocol, reproduction), [summary](../evidence/m9-bench/summary.md), the 48 run logs, the [pre-fix runs](../evidence/m9-bench/pre-fix-cc13728/summary.md) and the [kernel microbenchmarks](../evidence/m9-bench/kernel-microbench/).

**Pass criteria, set before the run:** the [M9 keep rule](../history/milestones-m0-m10.md#m9--browser-foundations). The publishing API's contract and benchmarks must be unchanged within the [comparison rules](../../ROADMAP.md#comparison-rules): median paired throughput at least 90%, median paired P99 at most 1.10×, the same SQL, and zero errors. Allocations must be within the rules, and the web pieces must allocate nothing on API routes.

**Method.** The M1 Pro results cannot be compared, so the same PoC.App ran as two builds on this machine (i9-14900HX, PostgreSQL 17 in `laranet-pg`, not modified):

- `5e348cb`, main before M9.
- `7a510c8`, which is main (`cc13728`, M9 + M10 + the M3 retest) plus the fix below.

The existing load runner gained `--baseline-build` to drive two builds, and `--suite web` for the page cycle. It ran the M3 and M6 workloads, the M4 policy set and the web cycle with:

- 12 runs per set, interleaved, alternately starting with either host;
- a fresh schema and seed per host and run;
- 5 s of warmup and 10 s of measurement per scenario;
- a 1-minute load average of at most 2 at every start (1.62–1.99).

All 48 runs completed with zero errors; none were dropped.

### Regression found and fixed

Every dynamically built API response allocated 8 B more than before M9. M9 had given `Response` a field for `Set-Cookie` values, and every response paid for it. The 6 [pre-fix runs](../evidence/m9-bench/pre-fix-cc13728/summary.md) on `cc13728` show user read at 688 → 696 B/request. A separate commit (`7a510c8`) stores cookies in the existing overflow header array under a marker key, so `Response` has exactly its pre-M9 fields. The regression test `Response_HasNoFieldBeyondItsPreM9Layout` fails without the fix. With the fix, the in-memory routes show +0 B in all 12 runs.

### Publishing API: current build / base build

Median over 12 paired runs, with the range in brackets. SQL per request is identical on every route.

| Workload | Throughput | P99 ratio | B/request (base → current, median delta) | SQL/request | Errors |
|---|---:|---:|---:|---:|---:|
| `GET /health` (64 workers) | 93.2% (64.7–121.9%) | 1.066× (0.823–1.487×) | 360 → 360 (+0) | — | 0 |
| `GET /api/v1/users/42` | 95.9% (69.3–114.3%) | 1.016× (0.855–1.429×) | 688 → 688 (+0) | — | 0 |
| `POST /api/v1/users` + 3 middlewares | 98.4% (87.7–118.2%) | 1.003× (0.825–1.127×) | 1,112 → 1,112 (+0) | — | 0 |
| M3 published lookup hit (32 workers) | 100.6% (99.0–101.6%) | 0.999× (0.979–1.036×) | 14,681 → 14,688 (−12) | 1 | 0 |
| M3 published lookup miss 404 | 99.0% (97.8–104.3%) | 0.994× (0.947–1.038×) | 13,856 → 13,837 (−2) | 1 | 0 |
| M3 posts page with author | 100.0% (97.8–101.9%) | 1.002× (0.973–1.033×) | 37,654 → 37,760 (+90) | 2 | 0 |
| M3 publish + event transaction | 99.1% (92.5–112.8%) | 0.980× (0.899–1.057×) | 63,627 → 63,635 (+8)¹ | 5 | 0 |
| M4 owner edit (16 workers) | 100.8% (90.2–119.6%) | 0.979× (0.850–1.103×) | 29,746 → 29,806 (+14) | 2 | 0 |
| M4 other author 403 | 99.8% (97.8–101.0%) | 1.007× (0.946–1.079×) | 14,679 → 14,658 (−4) | 1 | 0 |
| M4 anonymous 401 | 100.0% (95.0–110.0%) | 1.003× (0.911–1.035×) | 0 → 0 | 0 | 0 |
| M4 missing post 404 | 100.0% (99.5–100.6%) | 0.998× (0.966–1.055×) | 14,074 → 14,053 (−2) | 1 | 0 |

¹ Nine runs. In 3 runs the base build reported 0 B/request during a Gen2 collection, a snapshot artifact that both builds share ([README](../evidence/m9-bench/README.md#measurement-artifact)).

**The database workloads** are within ±1% throughput and ±2% P99 at the median. The forward and reversed medians agree, and allocation deltas are under 0.3%.

**The in-memory routes** pass the thresholds, but they are noisy. At 330–370k requests/s, the runner and the host share 32 CPUs, and single runs range from 65% to 122%. Health returns a cached frozen response, and its only new per-request work is the kernel's `_hasWebRoutes && POST` check. The [kernel microbenchmarks](../evidence/m9-bench/kernel-microbench/) price the M9/M10 path at +1–3 ns per request, with equal allocations (health 65–67 ns against 67–68 ns). We therefore read the health median of 93% as runner contention rather than a framework cost. A 64-worker HTTP run on this machine cannot resolve a few nanoseconds.

### A web page view on both session stores

One cycle on `7a510c8`, with 32 signed-in browsers, each with its own draft:

1. GET the M10 edit form.
2. PUT it through POST + `_method`, with the session's CSRF token and cookies.
3. Follow the 302 and render the `Draft saved.` flash.

Every cycle checks the flash, that the flash is gone on the next GET, and the saved title. Medians over 12 interleaved runs, with the range in brackets:

| Session store | Cycles/s | HTTP requests/s | Cycle P99 | HTTP request P99 | B/HTTP request | SQL/cycle | SQL/HTTP request |
|---|---:|---:|---:|---:|---:|---:|---:|
| Cookie | 2,390 (2,345–2,572) | 7,172 | 23.0 ms (21.1–24.5) | 15.9 ms (15.1–16.2) | 37,864 | 4.00 | 1.33 |
| PostgreSQL | 716 (689–756) | 2,146 | 63.1 ms (57.1–68.8) | 29.6 ms (26.7–32.2) | 40,054 | 10.03 | 3.34 |

Paired per run, the PostgreSQL store runs at 30.0% (27.8–31.7%) of the cookie store's throughput, with a P99 of 2.78× (2.41–2.91×) and +6.6 KB per cycle.

- **SQL per cycle.** The page work is 4 commands: the edit binding, then the update binding and `UPDATE`, then the edit binding. The PostgreSQL store adds one load and one save per request. The extra 0.03 is the 1-in-100 prune.
- **Where the time goes.** Every save is a synchronous commit, and on this btrfs volume the commit's WAL flush dominates; the [M3 retest](2026-12-13-m3-data-access.md#2026-12-15--retest-of-helper-publishing-at-32-workers) found the same for publishing. The two GETs change nothing in the session, yet they still write it.
- **Allocations.** The PostgreSQL store allocates about 2.2 KB more per HTTP request than the cookie store, for its two extra commands. The cookie store's encryption and decryption cost less than that.

The M9 keep rule sets no target for web pages. These numbers are the baseline for M10's Razor Pages comparison and for M11.

### Decision

**Keep M9.** The security tests pass. The publishing API's contract, SQL and benchmarks are unchanged within the comparison rules, and API routes allocate nothing extra after `7a510c8`.

- **What would change it:** a controlled rerun that puts an in-memory route's median below 90%, or a kernel microbenchmark that shows a real per-request cost.
- **Next smallest experiment:** make the PostgreSQL store skip the write when the session is unchanged and its expiry refresh is not yet due, then rerun `--suite web`. Two of the three requests per cycle would then issue no session write.

## Next

M10 is on main. Its Razor Pages comparison can reuse `--suite web` for the page cycle. See the next smallest experiment above for the PostgreSQL session store.
