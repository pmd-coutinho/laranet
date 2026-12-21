# M24 · HTTP client, gates, encryption and error handling

**Status** — Implemented and reviewed: an independent review, a fix round and a recheck; benchmarks pending in the
final benchmark round. Decisions 7, 8, 10, 16, 17, 21 and 24 changed in the fix round, and decisions 26–31 are new.

**Review history.**

- **Review:** 1 blocker, 2 majors, 11 minors and 3 nits.
  - **Blocker:** CR/LF in a header value split the request.
  - **Majors:** `Attachment.FromUrl` inherited the global HTTP configuration, and response bodies had no size limit.
- **Fix round:** every finding fixed, with 55 new test cases, each failing on the pre-fix tree except the listed guard
  and coverage tests.
  - **Header validation:** as PSR-7 does (decision 26).
  - **`FromUrl`:** no global configuration, and TLS pinned on.
  - **Response size:** a 64 MiB default after decompression (decision 27).
  - **URL parameters:** they cannot add dot segments (decision 28).
  - **Encrypted columns:** queries that filter, sort or group on them throw (decision 17).
  - **Debug page:** it masks configuration, connection-string and user-secrets values (decision 21).
- **Recheck:** ready to commit, with every variant of the four major fixes refused. Its one new minor finding (the
  guard missed operators on a projected encrypted value, such as `Select(r => r.Secret).Contains(x)`) is fixed before
  the commit.
- **Totals at the commit:** 5,002 tests (0 failed), 15 AOT proofs, and the M11 and M12 browser suites.

Benchmarks (the HTTP client's
overhead, a gate check, `EncryptString`/`DecryptString`) run in the final benchmark round. Until then the only
performance evidence is an allocation test: a warm gate check allocates at most 8 bytes
(`GateM24Tests.A_gate_check_allocates_little`).

**Parity tables:**

- [HTTP client](../parity/http-client.md)
- [authorization](../parity/authorization.md)
- [encryption](../parity/encryption.md)
- [errors](../parity/errors.md)

**Guides:**

- [HTTP client](../guide/http-client.md)
- [gates](../guide/authentication.md#gates-m24)
- [encryption](../guide/encryption.md)
- [errors](../guide/errors.md)

**Conformance.** The Laravel answers come from [a pinned Laravel 12.77.0 app](../../conformance/m24-laravel) with Guzzle
7.19.0 and PHPUnit 11.5 (for the assertion messages) on PHP 8.4. It records:

- Crypt payloads for every cipher, including a serialized subset, previous keys and tampered MAC, IV, value and tag.
- Laravel's verdict on 128 payloads LaraNet wrote (`recorded/laranet.json`).
- 41 gate and policy cases.
- The HTTP fake's patterns, stub values, sequences, stray requests, assertion messages, retry and throw semantics,
  request building and pool order.
- The exception handler's JSON with and without debug, and `abort()`.
- A 400-string corpus for `e()`.

The tests compare LaraNet with the recording without PHP.

## Decisions

1. **The HTTP client lives in Core and is built on one shared `HttpClient`.** `LaraNet.Core.Http.Client` needs only
   `System.Net.Http`, and mail, the testing fakes and later packages build on it.
   - There is one `SocketsHttpHandler` per handler setting: TLS verification, connect timeout and the private-network
     guard. Pooled connections live two minutes, so DNS changes are seen.
   - A `PendingRequest` is a cheap builder; it never makes an `HttpClient`.
   - `HttpClientM24Tests.Handlers_are_reused` counts the handlers.
2. **Named clients instead of macros.** `AddHttp(o => o.Client("github", r => ...))` replaces `Http::macro`, which needs
   `__call`.
   - `Global`, `RequestMiddleware` and `ResponseMiddleware` replace the global options and Guzzle middleware.
   - Middleware are `Func<ClientRequest, ClientRequest>` and `Func<ClientResponse, ClientResponse>`, not Guzzle
     handlers.
3. **No reflection in request data.** Data is a `JsonNode`, a dictionary, a `PhpArray`, a list or a scalar, or a value
   with a source-generated `JsonTypeInfo<T>`.
   - An anonymous object is refused with a message naming the overload.
   - Forms and queries are written by PHP's `http_build_query` rules, so bodies match Laravel's byte for byte.
4. **Laravel's request semantics, as recorded.**
   - **Content-Type:** a request without a body sends no `Content-Type`. Laravel's constructor calls `asJson()` and
     then replaces the options, and Guzzle adds `application/json` only for a JSON body.
   - **`data()`:** `ClientRequest.Data()` reads a form as the given data (or `parse_str`), and JSON as
     `json_decode(..., true)`. A GET without data reads the URL's query string. `withQueryParameters` is not part of
     `data()`.
   - **Reason phrases** are Guzzle's (`Request Time-out`, `Gateway Time-out`), not Symfony's. They are generated from
     Guzzle's table into `GuzzlePhrases`.
   - **`throwIfStatus` and `throwUnlessStatus`** throw whatever the status, even a 200, as Laravel's do.
5. **Retry is Laravel's.** `Retry(times, sleep, when, throwOnFailure)` matches Laravel exactly, with backoff arrays and a
   sleep callback.
   - `when` is a `Func<Exception, PendingRequest, bool>`, so it can change the request.
   - A failed last response throws unless `throwOnFailure` is false.
   - A connection failure is retried and then rethrown.
6. **Pools keep order and keep failures as values.** `PoolAsync` returns results in the order the requests were added,
   by index or name.
   - A connection failure is a value (`results.Exception(key)`). The indexer throws it, because C# has no union type.
7. **Security defaults over Guzzle's.**
   - **Timeouts:** 30 seconds per request and 10 to connect, as Laravel. Zero waits forever.
   - **TLS** is verified. `WithoutVerifying()` is the only switch.
   - **Redirects:** at most 5, over http and https only, with Guzzle's method rules.
   - **Credentials:** `Authorization`, `Proxy-Authorization` and `Cookie` are dropped when a redirect leaves the
     origin. Guzzle drops the first two and `Cookie` comes from its jar; LaraNet also drops `Proxy-Authorization`.
   - **Headers** are validated where they enter, as Guzzle's PSR-7 messages validate them (decision 26).
   - **Response size:** 64 MiB by default, after decompression (decision 27). Guzzle has no limit.
   - **Opt-in guard:** `DenyPrivateNetworks()` refuses loopback, private, link-local, CGNAT, multicast, unspecified,
     IPv4-mapped, IPv4-compatible (`::/96`), IPv4-translated (`::ffff:0:0/96`), NAT64, 6to4 and discard-only
     (`100::/64`) addresses after DNS, at connect time, for every hop. It runs in the `ConnectCallback`, so DNS
     rebinding cannot pass it. A request with this guard uses no proxy: a proxy would connect to the target itself,
     out of the guard's reach.
   - **Handlers:** one per TLS setting and private-network setting, four at most. The connect timeout travels with
     each request to the connect callback, so distinct timeouts no longer create new handlers.
8. **`Attachment.FromUrl` is unblocked with guards.**
   - It goes through the client, so `Http.Fake` sees it.
   - It starts from `WithoutGlobalConfiguration()`: global options and middleware (a token, a header, a
     `WithoutVerifying`) never reach the attachment's host, and TLS verification is pinned on.
   - It is downloaded asynchronously when the mail is sent (`Mailer.DeliverAsync`), never on a blocked thread.
   - It allows only http and https, a 30-second timeout, 5 redirects and at most `MailOptions.MaxUrlAttachmentBytes`
     (10 MiB).
   - Private networks are refused unless `MailOptions.AllowPrivateNetworkAttachments` is set.
   - A failed status fails the mail.
   - Laravel's `fopen` has none of these limits. The difference is documented in the mail and HTTP client tables.
9. **`Http.Fake` evaluates every stub, as Laravel's does.** Laravel maps every stub callback and takes the first
   non-null answer, so a later sequence advances, or throws when it is empty, even when an earlier stub answered.
   LaraNet does the same, and a `FailedConnection` stub throws where it stands.
   - `Http.Fake(app)` without stubs answers everything first, before stubs added later, as `Http::fake()` does.
   - Pattern matching is `Str::is('*' . $pattern)`, so `api.test/*` matches `otherapi.test/x`. This is kept, and
     documented.
   - The assertions fail with Laravel's PHPUnit messages, recorded from PHPUnit 11.5.
10. **One authorization path.** `RouteAuthorization.Authorize` is the single entry point for the generated dispatcher's
    `[Can]`, `IAuthorizer`, the `can` middleware, `@can`, broadcast channels and form requests.
    - `@can` asks the gate when one is registered (`Gate.Inspect`, which runs the policy through the same
      `RouteAuthorization` path), else the built-in `IViewAuthorizer` from `AddViewUser`. An application's own
      `IViewAuthorizer` replaces both: it answers alone, as in M4. Tested by
      `ReviewFixesM24Tests.View_can_goes_through_the_gate_when_the_built_in_authorizer_is_registered` and
      `ReviewFixesM24Tests.A_custom_view_authorizer_replaces_the_gate`.
    - A gate's `Before` hook reaches a generated `[Can]` route end to end:
      `ReviewFixesM24Tests.A_gate_before_hook_reaches_a_generated_can_route`.
    - When a `Gate<TUser>` is registered, it wraps policies with its `Before` and `After` hooks, in Laravel's order:
      `before` (first non-null wins), then the policy (with its own `before`) or the ability, then `after` (fills only
      a null), then the default denial response, which replaces only a plain `false` or no answer.
    - Without a gate, policies answer alone, exactly as in M4.
11. **Guests are opt-in per callback.** Laravel calls a callback with `null` only when its user parameter is nullable.
    C# cannot see that without reflection, so `DefineAllowingGuests`, `BeforeAllowingGuests` and `AfterAllowingGuests`
    are separate methods. Every other callback is skipped for a guest, which is denied.
12. **Gates fail closed.**
    - An undefined ability is denied.
    - An exception in a callback propagates as a 500 and never becomes an allow.
    - A thrown `AuthorizationException` is a denial with its response, as Laravel's `inspect`.
    - Wrong argument types are an `ArgumentException` (Laravel's `TypeError`), not a denial.
13. **`PolicyResult` grows Laravel's `Response`.**
    - **New members:** `Allow(message, code)`, `Denied`, `DenyWithStatus`, `DenyAsNotFound`, `WithStatus`,
      `AsNotFound`, `Code`, `HasStatus`, `Status`, `Message` and `Authorize()`.
    - **Compatibility:** M4's `Deny(reason)` keeps its `Forbidden` default.
    - **`AuthorizationException`:** it has `Response`, `HasResponse`, `WithStatus` and `AsNotFound`. Without a
      response, a status renders with the status text, as Laravel's `prepareException`.
    - **Body shapes:** the route middleware's denial keeps M4's `IAuthorizationResponses` body `{"error": ...}`, so
      existing clients see no change. A thrown `AuthorizationException` renders Laravel's `{"message": ...}`.
14. **A gate check allocates almost nothing.** Abilities are a dictionary of delegates, and results are a struct.
15. **The encrypter writes Laravel's payload and checks it first.**
    - **Format:** `Encrypter` writes `base64(json{iv, value, mac, tag})` for AES-128/256-CBC and GCM.
    - **Checks before decryption:** the CBC MAC is verified with `CryptographicOperations.FixedTimeEquals` before
      decrypting, and the GCM tag is checked by AES-GCM. An unknown cipher, a bad IV length, or a missing or extra tag
      is refused first.
    - **Rotation:** the MAC is computed for every key, and the first match is used after the loop, so timing does not
      reveal which key matched.
    - **No padding oracle:** every failure after the MAC is the same `Could not decrypt the data.`
    - **Lenient value decoding:** the value is decoded with PHP's non-strict base64, as `openssl_decrypt` does. The
      MAC or tag still covers the decoded bytes. Trailing bytes after the JSON are refused, which is stricter than PHP.
    - **Keys:** keys must be `base64:`. A raw key is refused at startup, which is stricter than Laravel.
16. **`serialize` is a safe subset.** `PhpSerializer` reads and writes null, booleans, integers, floats (PHP's
    `serialize_precision`), strings and arrays.
    - It refuses `O:`, `o:`, `C:`, `E:`, `r:`, `R:` and `S:`, so a payload can never build an object of any type.
    - It also refuses malformed input where PHP refuses it.
    - **Bounded:** input over 16 MiB and more than 1,000,000 array entries in all are refused. `PhpArray` indexes its
      keys in a dictionary past 16 entries, so reading many keys is linear.
17. **Encrypted EF Core columns.** `IsEncrypted` and `IsEncryptedJson<T>` (`LaraNet.Data.Encryption`) are value
    converters that store Laravel's `encrypted` and `encrypted:array` or `encrypted:json` payloads. Rows written by
    either framework are read by the other.
    - **Queries:** each payload has a random IV, so the database cannot compare, sort or group an encrypted column by
      value; Laravel's casts cannot either. `EncryptedQueryGuard`, an `IQueryExpressionInterceptor` that
      `AddLaraNetInterceptors` adds (or `AddEncryptedColumnGuard` alone), throws `InvalidOperationException` when a
      query is compiled with an encrypted property in `Where`, `OrderBy`/`ThenBy`, `GroupBy`, a join key, a predicate
      of `Any`/`All`/`Count`/`First`/`Single`/`Last`, `Min`/`Max` or `DistinctBy`. It follows projections: after
      `Select(r => r.Secret)`, or a `new { r.Secret }` or DTO projection, the same lambdas on the projected value or
      member throw, and so do `Contains`, `Distinct`, `Min`, `Max`, `Union`, `Intersect`, `Except` and
      `SequenceEqual` on it. A null check (`== null`), reading a projection, and `Concat` (which compares nothing) are
      allowed.
    - **Limits of the guard:** it runs only on contexts that registered it, and it does not see raw SQL or a value
      passed through a method call or a computed expression before it is compared.
18. **Cookies stay on Data Protection.** Moving cookies and sessions to `APP_KEY` would log every user out and change a
    security boundary, without a Laravel app to share cookies with. It is recorded as a decision in the encryption
    table, not done.
19. **Laravel's exception handler, in one place.** `ExceptionHandler` reports and renders for the kernel (non-web
    routes) and for the web group's `RenderWebErrors`.
    - **Configuration:** it is set up by `WithExceptions` or `AddExceptionHandling` with Laravel's registry.
    - **Matching:** callbacks match with `is`, as Laravel matches the closure's parameter type.
    - **Not reported:** Laravel's internal list (`AuthorizationException`, any `IHttpStatusException` as `HttpException`,
      `HttpResponseException`, `ModelNotFoundException`, `ValidationException`). `StopIgnoring<HttpException>()`
      re-enables every HTTP status exception.
    - **Throttle:** counted in the handler's memory, per process. Laravel uses the cache. A shared count would put a
      cache round trip on every reported exception.
20. **Laravel's JSON for errors.**
    - **500:** `{"message": "Server Error"}`, pretty-printed with unescaped slashes, with `X-Correlation-Id`. It was
      `{"error":"Internal Server Error"}`; this is a breaking change, noted in the README.
    - **HTTP exceptions** give their status and message.
    - **422:** the body stays M5's validation shape.
21. **The debug page is stricter than Laravel's.**
    - **When it shows:** only when `app.debug` is true and the environment is `local`, `development`, `dev`, `testing`
      or `test`. In production `APP_DEBUG` is ignored, with a startup warning.
    - **Headers:** secret-looking headers are masked, and the request body is never shown.
    - **Environment:** there is no environment or configuration listing. These values are replaced with `********`
      wherever they appear: every secret-named environment variable; every secret-named key and every
      `ConnectionStrings` value of `ConfigRepository`, `AppConfig` and a registered `IConfiguration` (so a secret only
      in `appsettings.Development.json` is masked); and every value of the entry assembly's user secrets.
    - **Escaping:** everything is HTML-encoded.
    - **HTTP exceptions:** they keep their status page even in debug. Laravel shows Ignition when no view exists.
    - **Debug JSON:** it has Laravel's keys. The frames have no `type` key, which is PHP's `->` or `::`.
22. **Error views are compiled Blade views.** `Views/errors/{status}.blade.html` and `errors/{N}xx` use
    `@model(LaraNet.Core.Web.ErrorPage)`, are registered by the generator, and are found by `ErrorViews`.
23. **`e()` writes `&#039;`.** Every encoder (`HtmlWriter`, the generated views, `TestResponse.AssertSee`) now writes
    PHP's `&#039;`. Goldens and tests that expected `&#39;` were updated. The 400-string corpus matches
    `htmlspecialchars(ENT_QUOTES | ENT_SUBSTITUTE)`, and lone surrogates become U+FFFD.
24. **The static report helpers use the running application's handler.** The kernel sets the handler of the
    application handling the request in an `AsyncLocal` (only when it differs, so one application allocates nothing),
    and `Application.RunAsync` and console commands set it for their whole flow. `ErrorHelpers.Report` uses it; outside
    any application's flow (a thread it did not start) it falls back to the application built last.
    `request.Report(e)` uses the request's own application. Tested by
    `ReviewFixesM24ErrorTests.The_static_report_helper_uses_the_handler_of_the_running_application`.
25. **Native AOT.** `tests/aot/LaraNet.HttpClient.AotProof` publishes with no warnings and runs in CI. It exercises the
    client against a local Kestrel server (JSON, named clients, forms, redirects, retry, timeout, throw, pool),
    Laravel's CBC and GCM payloads both ways with previous keys and a serialized array, and gates (before hooks,
    guests, policies, `DenyAsNotFound`, `Authorize`). Since the review it also covers a self-signed TLS endpoint
    (refused, then accepted `WithoutVerifying`), `DenyPrivateNetworks` refusing loopback, a gzip body over the size
    limit, a `LaraNet.Testing` fake, and the exception handler's JSON and debug page through the kernel.
26. **Header injection is refused where a header enters.** Guzzle's PSR-7 messages throw on a header name that is not
    an RFC 7230 token and on a value with CR, LF or another control character except tab. LaraNet does the same, with
    `ArgumentException`, in `WithHeader`, `WithHeaders`, `ReplaceHeaders`, `Accept`, `ContentType`, `WithUserAgent`,
    `WithToken`, `WithBasicAuth`, `WithCookies` (names, values and the domain), `Attach` (part names, file names and
    part headers), `ClientRequest.WithHeader` in middleware, and the method of `SendAsync`. Nothing is dropped
    silently. Stricter than Guzzle: a cookie value may not hold `;` (it would add cookie attributes), and a multipart
    name or file name may not hold `"` (it would close the quoted parameter). The error names the header, never the
    value. Tested by `HttpReviewFixesM24Tests`.
27. **A 64 MiB default limit on the response body.** Guzzle reads any size, and PHP's `memory_limit` ends one request.
    A .NET process serves every request, so one compressed response that grows to gigabytes would end them all.
    `HttpClientOptions.MaxResponseSize` is 64 MiB by default, counted after decompression, for chunked and
    `Content-Length` bodies. `MaxResponseSize(bytes)` sets it per request, `WithoutResponseSizeLimit()` removes it per
    request, and `options.WithMaxResponseSize(null)` removes it for the factory. A longer body throws
    `ResponseTooLargeException`. This is a deliberate difference from Guzzle.
28. **A URL parameter never changes the path's structure.** `WithUrlParameters` encodes a `{name}` value of `.` or
    `..`, and a `.` or `..` segment of a `{+name}` value, as `%2E` and `%2E%2E`. A literal path is sent as written, as
    Guzzle sends it: .NET's `Uri` no longer removes dot segments or decodes `%2e`
    (`DangerousDisablePathAndQueryCanonicalization`), and bytes outside RFC 3986 are percent-encoded. The receiving
    server may still decode `%2E%2E` and remove the segment itself; that is its URL handling, which the client cannot
    control.
29. **Form request `Authorize` runs after `PrepareForValidation`.** Laravel's `validateResolved()` runs
    `prepareForValidation()`, then `passesAuthorization()`, then the validator. LaraNet does the same on the compiled
    plan, the dynamic rules path and the hand-written `Validate()` path. The request-less helpers
    (`FormRequest.Validate<T>`, `QueryBinding.Validate`, `ValidateAndMerge` and `CollectErrors`) cannot authorize, so
    they are `[Obsolete]`; the generated dispatchers use the request-taking `LocalizedValidation` methods. One order
    still differs: `Rules()` is called before `Authorize`, because the compiled plan is chosen from the rules.
30. **`PolicyResult` equality leaves out `HasStatus`.** `PolicyResult.Deny("x", 404) == new PolicyResult(false, 404,
    "x")` holds again, as in M4. The outcome, status code, message and code still count.
31. **The error-view registry is per process.** Error views are compiled into the application's assembly and registered
    by a module initializer, so two applications that share an assembly share its views; there is no per-application
    registry to fill. An application that needs other pages registers its own `IHtmlErrorPages`, which is resolved from
    the request's services.

## Differences from Laravel

- **HTTP client:**
  - No Guzzle option arrays, handler middleware, `async()`, digest or NTLM auth, `batch()`, `dump` or `dd`.
  - Named clients replace macros.
  - Pool failures are values behind a throwing indexer.
- **Redirects:** LaraNet also drops `Proxy-Authorization` on a cross-origin redirect. Cookies set with `WithCookies`
  are sent only to their domain, so a redirect to another host drops them.
- **Headers:** cookie values may not hold `;`, and multipart names and file names may not hold `"`.
- **Response size:** 64 MiB by default.
- **`DenyPrivateNetworks`:** no proxy is used.
- **`Attachment.FromUrl`:** it has size, scheme, timeout and network limits, ignores the global configuration, always
  verifies TLS, and uses no proxy unless private networks are allowed.
- **Gates:**
  - Guests need the `AllowingGuests` methods.
  - There is no `Gate::resource`, `'Class@method'` callables, `@canany` or `Rule::can`.
  - The route middleware's denial body is `{"error": ...}`.
  - A form request's `Rules()` is called before `Authorize`.
- **Encryption:**
  - Raw keys are refused.
  - Trailing bytes after the payload JSON are refused.
  - PHP objects in `serialize` are refused.
  - Cookies are not on `APP_KEY`.
  - Queries on encrypted columns throw instead of matching nothing.
  - `unserialize` input and array entries are capped.
- **Errors:**
  - `Throttle` is per process.
  - The debug page is stricter in every way above.
  - The 422 body is M5's.
  - `dontFlash` is left out.
  - Error views are per process.

## Follow-ups

- Fix M24 HTTP client per-request allocations (`PendingRequest.ReadBodyAsync` 16 KB buffer pooling / `Content-Length` fast path, lazy `PendingRequest` collections and single header copy, direct `SerializeToUtf8Bytes` with lazy `ClientRequest.Data()`), then re-benchmark.
- A shared, cache-backed `Throttle` if several servers need one count.
- `@canany` (M10's left-out list) and `Rule::can` (M15).
- `composer audit` reports a Guzzle advisory about proxy headers on CLI application servers. It does not affect the
  conformance recorder, which makes no real network calls. Re-pin when Laravel's lock allows.

## 2026-12-20 — Benchmarks (Linux)

Ran on Linux (Intel Core i9-14900HX, .NET 10.0.15, Server GC, server on `0-7,10-15`, client on `16-31`, 6 interleaved pairs per HTTP scenario + BenchmarkDotNet microbenchmarks). Full evidence and factor isolation: [`docs/evidence/m24-bench/linux/README.md`](../evidence/m24-bench/linux/README.md).

- **Gate check on a request (`c=32`, ~395k RPS):** passes every comparison rule with **+0 B/req** (`Gate.Allows(ability)` 99.5% throughput / P99 1.015×; `Gate.Allows(ability, resource)` 97.7% / P99 1.016×; `can:edit-article` middleware 98.4% / P99 1.008×; microbenchmark 25.7–40.2 ns / 0 B).
- **Crypt (context, 64 B payload):** AES-256-GCM encrypt 1.56 µs / 1,752 B vs raw `AesGcm` 1.32 µs / 320 B; AES-256-CBC encrypt 2.51 µs / 2,808 B, decrypt 3.51 µs / 3,584 B.
- **HTTP client vs plain `HttpClient` (`c=16`):** misses all three comparison rules — GET JSON **25.3%** throughput (73.4k vs 293.0k RPS), P99 **10.552×**, **+21,182 B/req**; POST JSON + Bearer **22.1%** (51.7k vs 235.8k RPS), P99 **11.144×**, **+24,386 B/req**.
- **Diagnosed cause:** factor isolation ([`http-client-diag.txt`](../evidence/m24-bench/linux/http-client-diag.txt)) shows `PendingRequest.ReadBodyAsync` allocating `new byte[16 * 1024]` + `MemoryStream` per request alone cuts plain `HttpClient` from 304k to 99k RPS (32.7%), spikes P99 7.2×, and accounts for +16,640 B/req (78.5% of GET overhead) via Gen0 GC contention. The remaining +4.2 KB/req on GET is `AutomaticDecompression.All`, 8 eagerly allocated collections on `PendingRequest`, triple header copying, and `ClientRequest`/`ClientResponse`/`PhpArray` wrappers; POST adds +3.2 KB/req from `SerializeToNode` → `EncodePhpJson` + `ClientData.ToPhp` double DOM conversion.
- **Verdict:** **Benchmarks run; revise** (gate checks kept; HTTP client needs the `ReadBodyAsync` buffer/allocation fix and a retest).

## `perf-revise` follow-up (HTTP client)

Evidence: [`docs/evidence/perf-revise/README.md`](../evidence/perf-revise/README.md#1-m24-http-client-laranetfinalroundbenchmarks---m24-http-client-c16-2-paired-runs).

- **Changes (`PendingRequest.cs`, `HttpFactory.cs`, `ClientMessages.cs`):** replaced the per-request 16 KB `byte[]` + `MemoryStream` allocation in `ReadBodyAsync` with `ReadBodyStreamingAsync` using `ArrayPool<byte>.Shared` and a single-chunk fast path (never pre-allocating from `Content-Length`, and skipping body reads for `HEAD`/`204`/`304`), lazily initialized all 8 collections on `PendingRequest` with copy-on-write header mutation (`EnsureMutableHeaders`), added a direct `HttpFactory.GetAsync` fast path and single-state-machine `SendDirectAsync`, added direct `JsonSerializer.SerializeToUtf8Bytes` serialization for `PostAsync<T>`/`PutAsync<T>`/`PatchAsync<T>` (preserving `ClientRequest.Data()` even with custom `Content-Type`), eliminated allocations in `UriTemplate.ToRequestUri` when no template tokens are present, cached `HttpClient` slots and `MediaTypeHeaderValue`, and read response headers via `NonValidated` into an owned `List`.
- **Results (`c=16`, 4 interleaved pairs on shared Linux host):**
  - GET alloc delta vs plain `HttpClient`: **+21,182 B → +1,234 B/req** (−94.2%); indicative throughput **25.3% → 96.4%**, P99 **10.55× → 1.000×**.
  - POST alloc delta vs plain `HttpClient`: **+24,386 B → +1,432 B/req** (−94.1%); indicative throughput **22.1% → 92.4%**, P99 **11.14× → 1.077×**.
  - The remaining ~1.2–1.4 KB allocation floor and any residual throughput gap vs plain `HttpClient` come from Laravel's `ClientResponse` contract (materializing `byte[]` body and capturing headers after `HttpResponseMessage` disposal), `AutomaticDecompression = DecompressionMethods.All` on `SocketsHttpHandler`, and the per-request timeout `CancellationTokenSource`.
- **Status:** Fixes landed; confirmed on a quiet machine below (2026-12-21).

## 2026-12-21 — Benchmarks (Linux, after the performance pass)

Reran on a quiet Linux machine (Intel Core i9-14900HX, .NET 10.0.15, Workstation GC matching Round 1, server on `0-7,10-15`, client on `16-31`, 6 interleaved pairs at `c=1` and `c=16`, plus factor isolation). Full evidence: [`docs/evidence/m24-bench/linux-2/README.md`](../evidence/m24-bench/linux-2/README.md).

- **At `c=1` (6 pairs):** GET JSON **91.0%** throughput (37.3k vs 40.9k RPS), P99 **1.123×** (0.042 vs 0.037 ms), **+1,242 B/req**; POST JSON + Bearer **91.9%** (32.1k vs 35.0k RPS), P99 **1.090×** (0.048 vs 0.044 ms), **+1,450 B/req**.
- **At `c=16` (6 pairs):** GET JSON **80.7%** throughput (235.8k vs 291.7k RPS, up from 25.3%), P99 **1.145×** (0.410 vs 0.359 ms, down from 10.55×), **+1,245 B/req** (down from +21,182 B); POST JSON + Bearer **80.0%** (188.9k vs 239.2k RPS, up from 22.1%), P99 **1.223×** (0.512 vs 0.418 ms, down from 11.14×), **+1,437 B/req** (down from +24,386 B).
- **Why the quiet numbers differ from the shared-host `perf-revise` run:** on the quiet machine plain `HttpClient` runs at full speed (`291.7k` / `239.2k` RPS, matching Round 1's `293.0k` / `235.8k`), whereas shared-host contention compressed the baseline and overstated the ratios (`96.4%` / `92.4%`).
- **Diagnosed remaining causes at `c=16`:** (1) `AutomaticDecompression = DecompressionMethods.All` on `SocketsHttpHandler` (`−8.5%` RPS, `+434 B/req` even on uncompressed responses); (2) per-request `CancellationTokenSource(30s)` timer-queue contention (`~−5–6%` RPS, `+250–313 B/req`; `Timeout(0)` reaches `242.4k` RPS / `3,710 B/req`); (3) eager response header list copy (`HeaderNames.ReadList`), `ClientRequest`/`ClientResponse` wrappers, nested streaming async state machines, and `ArrayPool` + two-read EOF check (`~−6.9%` RPS, `+561 B/req`); (4) `WithToken`/`SetHeader` builder + closure overhead on POST (`+192 B/req`).
- **Verdict:** **Benchmarks run; revise** (gate checks remain kept; HTTP client is 3.2–3.7× faster and −94% allocations vs Round 1, passing `c=1` throughput, but still misses ≥ 90% throughput, ≤ 1.10× P99, and ≤ +512 B/req at `c=16`).

## 2026-12-22 — `perf-revise-2` (HTTP client allocations & remaining causes)

Closed all four causes diagnosed in Round 2 while keeping full Laravel parity, security limits, and `Http.Fake`/event semantics. Full evidence: [`docs/evidence/perf-revise-2/m24/README.md`](../evidence/perf-revise-2/m24/README.md).

- **Changes:** (1) replaced `SocketsHttpHandler.AutomaticDecompression = All` with a pre-validated `Accept-Encoding: gzip, deflate, br` header (sending a caller-supplied `Accept-Encoding` verbatim as Guzzle does, a deliberate difference from `SocketsHttpHandler` which appends `gzip, deflate, br`) and lazy response decoding (`gzip`/`x-gzip`, `deflate` zlib+raw auto-detect with `CINFO <= 7`, `br`, stacked/partial encodings matching `SocketsHttpHandler`'s `Content-Encoding` and `Content-Length` stripping, HEAD/204/304/empty/unknown-encoding parity, `MaxResponseSize` enforced on decompressed bytes); (2) added `TimeoutTokenPool` (250 ms coarse-grained shared `CancellationTokenSource` bucket for the default 30 s timeout and a bounded `TryReset()` pool for custom timeouts when `!ct.CanBeCanceled`); (3) made `ClientResponse` headers and simple-GET `ClientRequest` lazy via `Interlocked.CompareExchange`, and inlined safe exact-length reads for uncompressed non-chunked bodies `≤ 16 KiB` (never trusting `Content-Length > 16 KiB`); (4) removed the `RemoveAll` closure in `SetHeader`, stored `WithToken`/`AcceptJson` directly on `PendingRequest` with cached header values, and avoided copying `_headers` in `PrepareSync` for default JSON `Content-Type`.
- **Allocations (verified via M24 harness & BenchmarkDotNet `MemoryDiagnoser`):** GET JSON dropped from `+1,245 B/req` to **`+162 B/req`** vs plain default (`−557 B/req` vs like-for-like plain + `AutomaticDecompression.All`); POST JSON + Bearer dropped from `+1,437 B/req` to **`+351 B/req`** vs plain default (`−145 B/req` vs like-for-like). Both are well within the `≤ +512 B/req` budget (pinned by a Release-mode allocation test).
- **Status:** Allocations closed; indicative shared-machine timings improved (`100.9%` GET vs default, `117.5%` GET / `106.3%` POST + Bearer vs like-for-like at `c=16`); confirmed on a quiet machine below (2026-12-21).

## 2026-12-21 — Benchmarks (Linux, after the second performance pass)

Reran on the quiet Linux machine (Intel Core i9-14900HX, Linux `7.3.7-zen1`, .NET `10.0.404` / `10.0.15`, Workstation GC matching Rounds 1 and 2, server on `0-7,10-15`, client on `16-31`, 6 interleaved pairs at `c=1` and `c=16`, plus factor isolation; baseline verified in [`docs/evidence/linux-bench/baseline-3/README.md`](../evidence/linux-bench/baseline-3/README.md)). Full evidence: [`docs/evidence/m24-bench/linux-3/README.md`](../evidence/m24-bench/linux-3/README.md).

- **Vs plain `HttpClient` (default settings — stricter primary baseline, matching Rounds 1 and 2):**
  - `c=1`: GET JSON **96.3%** throughput (39.7k vs 41.1k RPS), P99 **1.067×** (0.039 vs 0.037 ms), **+185 B/req**; POST JSON + Bearer **99.3%** (34.9k vs 34.9k RPS), P99 **1.042×** (0.046 vs 0.044 ms), **+368 B/req**.
  - `c=16`: GET JSON **96.1%** throughput (277.4k vs 285.0k RPS, up from 80.7%), P99 **1.032×** (0.375 vs 0.363 ms, down from 1.145×), **+185 B/req** (down from +1,245 B); POST JSON + Bearer **90.4%** throughput (213.0k vs 236.5k RPS, up from 80.0%), P99 **1.069×** (0.454 vs 0.424 ms, down from 1.223×), **+371 B/req** (down from +1,437 B).
- **Vs plain `HttpClient` + `AutomaticDecompression.All` (like-for-like decompression baseline):**
  - `c=1`: GET JSON **105.4%** throughput, P99 **0.944×**, **−553 B/req**; POST JSON + Bearer **105.9%** throughput, P99 **0.942×**, **−129 B/req**.
  - `c=16`: GET JSON **111.9%** throughput (278.3k vs 248.5k RPS), P99 **0.925×** (0.371 vs 0.401 ms), **−555 B/req**; POST JSON + Bearer **105.3%** throughput (218.9k vs 211.5k RPS), P99 **0.981×** (0.448 vs 0.458 ms), **−128 B/req**.
- **Comparison basis & verdict:** **Kept.** The verdict uses plain `HttpClient` with default settings as the stricter primary gate (matching Rounds 1 and 2, since default `HttpClient` does not enable decompression), and every scenario at `c=1` and `c=16` passes ≥ 90% throughput, ≤ 1.10× P99, and ≤ +512 B/req with 0 errors — while outright beating like-for-like `HttpClient` + `AutomaticDecompression.All` on throughput, P99, and allocations. Gate checks remain **Kept** (+0 B/req).
