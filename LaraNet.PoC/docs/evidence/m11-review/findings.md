# M11 review: findings

15 December 2026. An independent adversarial review of the uncommitted M11 diff (full Inertia v3 support) in the `m11-inertia` worktree, on base `main` at `e445008`. The reference is the vendored `inertiajs/inertia-laravel` 3.8.0 source at `conformance/laravel-inertia/vendor/inertiajs/inertia-laravel/src`.

**Summary: 0 critical, 3 major, 5 minor, 4 nits.**

**How the evidence was gathered.** All probes ran in a scratch copy of the worktree outside the repository: `ReviewProbesM11.cs`, mutated copies of the sources, and a separate browser-suite run. The worktree's source, test and doc files were not changed. Every `dotnet` command ran under `taskset -c 0-7,10-31`.

**Baseline reproduced:**
- Full suite (Debug): 1541 tests, 1537 passed, 4 skipped (the allocation tests skip in Debug), no "aborted".
- M11 classes: 73 of 73 pass.
- `scripts/run-m11-browser.sh` (port 19166): 6 passed with CSR and 6 passed with SSR. The script dropped its schemas afterwards; `pg_namespace` shows no `m11_browser%` schema left.

---

## Major

### MAJ-1 · An Inertia page rendered with an error status is replaced by the error page on Inertia visits (it is kept on first visits)

- **Where:** `src/LaraNet.Core/Web/WebMiddleware.cs:38` and `:57` (`RenderWebErrors`, `IsProtocolResponse`).
- **Verdict:** CONFIRMED.

**Reproduction.** Add a route inside `router.Web().Middleware<M11InertiaMiddleware>()` that calls `Inertia.Render(request, "Posts/Missing", new InertiaProps { { "slug", "abc" } }, 404)`, then request it with `X-Inertia: true`. The probe is `ReviewProbesM11.RenderWithErrorStatus_*`. The probe output:

```
with AddInertiaErrorPages:     404 application/json X-Inertia=true {"component":"Error","props":{...,"status":404},...}   <- slug and the component are gone
422 (no error page mapped):    422 text/html  <h1>422 | Unprocessable Content</h1>
without AddInertiaErrorPages:  404 text/html  <h1>404 | Not Found</h1>                                                         <- the Inertia client shows its HTML modal
first visit (no X-Inertia):    404 text/html  ... {"component":"Posts\/Missing","props":{...,"slug":"abc"}} ...                 <- correct
```

**Actual.** For an Inertia visit:
- `RenderWebErrors` passes through only responses that are below 400, HTML, for a client that expects JSON, or that carry `X-Inertia-Location`, `X-Inertia-Redirect` or `Precognition`.
- An Inertia visit sends `Accept: text/html, application/xhtml+xml`, so `ExpectsJson` is false. The JSON page (with `X-Inertia: true`) is therefore discarded and `pages.Render(status)` answers instead.
- On a first visit the root view is HTML and passes through. The same action therefore shows different pages depending on how it was reached.

**Expected.** Laravel never post-processes an Inertia response. `Response::toResponse` returns `new JsonResponse($page, 200, [Header::INERTIA => 'true'])`, and the status set on it, as in the documented pattern `Inertia::render(...)->toResponse($request)->setStatusCode($status)`, reaches the client unchanged. The exception handler (`handleExceptionsUsing`) applies only to exceptions. The v3 client renders any response that carries `X-Inertia: true` as a page, whatever its status.

**Fix.** In `IsProtocolResponse`, also pass `response.GetHeader("X-Inertia") == "true"`. Add a protocol test and a differential scenario for `Inertia.Render(..., 404)` and `422` on an Inertia visit. Laravel's route would be `Inertia::render(...)->toResponse($request)->setStatusCode(404)`.

---

### MAJ-2 · The PoC app never clears the encrypted history, so encrypting the editor protects nothing after sign-out

- **Where:** `src/PoC.App/App/Http/Controllers/Vue/InertiaControllers.cs:84` (`Destroy`). The comments that claim otherwise are at `:175` and `:208`, and in `resources/js/Pages/Posts/Edit.vue:6`.
- **Verdict:** CONFIRMED (code). The browser behavior follows from the client design described below and was not driven in a browser.

**Reproduction.** `grep -rn "ClearHistory\|clearHistory" src/PoC.App/App src/PoC.App/resources/js` finds only the comments. `Destroy` is `request.Logout(); return Redirect.To("/inertia").InertiaFlash(...)`.

**Actual.** The comments promise protection that the code does not give:
- `Edit` sets `Inertia.EncryptHistory(request)`. Its summary says "the draft is not readable after sign-out".
- `Publish` says "Signing out afterwards clears the encrypted history (see the sign-out link)".
- `Edit.vue` says "Back after sign-out cannot show it".
- No sign-out path calls `Inertia.ClearHistory` (server) or `router.clearHistory()` (client).

The Inertia client keeps the history-encryption key in `sessionStorage` and rotates it only when a page arrives with `clearHistory: true`. After sign-out the key survives, so Back decrypts and shows the previous author's draft on a shared machine. That is the case the feature exists for: the v3 docs pair `encryptHistory` with `Inertia::clearHistory()` on logout.

The browser test checks only that `history.state` does not contain the plaintext (`inertia.spec.ts`, "Encrypted history"). It never signs out and goes Back.

**Expected.** Sign-out calls `Inertia.ClearHistory(request)` before the redirect. The adapter already stores it in the session, so it survives the redirect (differential `history#2-3`).

**Fix.**
1. Add `Inertia.ClearHistory(request);` to `InertiaSessionController.Destroy`.
2. Add a browser step: sign out, press Back, and expect the draft not to render (or `sessionStorage` to hold a new key).
3. Correct the three comments if the behavior stays as it is.

---

### MAJ-3 · The differential test cannot see a field that is present but null; 3 of 4 representation mutations survived it

- **Where:** `tests/LaraNet.Tests/InertiaDifferentialM11Tests.cs:198-209` (`CompareJson`, `theirs[key]` / `ours[key]`).
- **Verdict:** CONFIRMED (mutation runs).

**Reproduction.** Apply each mutation to a scratch copy, then run `InertiaDifferentialM11Tests` together with `InertiaProtocolM11Tests`:

| Mutation | Differential | Protocol tests |
|---|---|---|
| M1: drop `writer.WriteNull("expiresAt")` (`InertiaPage.cs:300`), so `onceProps.*.expiresAt` disappears instead of being `null` | **passes** | **pass** (no test catches it) |
| M3: always write `"flash": null` when there is no flash | **passes** | 1 fails (`FirstVisit_RendersTheRootViewWithThePageInAScriptElement`) |
| M4: `ToScriptJson()` stops escaping `/` | **passes** (by design: it parses the JSON) | 1 fails |
| M2: remove the 303 in `HandleInertiaRequests` only | passes (correctly: `StartSession` also converts) | 1 fails |
| M5: remove both 303 conversions | **fails**: `redirects#1-3`, `validation#1,4,6`: Laravel 303, LaraNet 302 | – |
| M6: `PathMatchesPartialRequest` without `LeadsToOnly` | **fails**: `partial#1 body.props.nested`: Laravel `{"y":2}`, LaraNet (none) | – |

**Actual.** `theirs[key]` returns C# `null` both for a missing key and for a JSON `null`. `JsonNode.DeepEquals(null, null)` is true, so key presence is never compared when one side holds `null`. Key order is compared only over the keys both sides share.

This hides exactly the v3 rule the roadmap calls out, that a field is sent "only when it applies". Laravel's `buildMetadata` drops empty fields with `array_filter`, and `resolveFlashData` returns `[]` when there is no flash. A LaraNet `"flash": null` or `"clearHistory": null` would pass the differential. M5 and M6 confirm that status, headers and prop values are really compared.

**Fix.**
1. In `CompareJson`, compare the key sets first, using `JsonObject.ContainsKey`. Report "key only in Laravel" and "key only in LaraNet" as differences.
2. Add a protocol assertion that `onceProps.*.expiresAt` is present and `null` without an expiry (Laravel: `'expiresAt' => $prop->expiresAt()`).
3. Consider comparing the raw first-visit script bytes as well, since the normalization hides M4.

---

## Minor

### MIN-1 · A malformed but successful SSR answer is a 500, not a client-side fallback

- **Where:** `src/LaraNet.Core/Inertia/InertiaSsr.cs:72-77`.
- **Verdict:** CONFIRMED.

**Reproduction.** Run `ReviewProbesM11.Ssr_MalformedAnswer_FallsBack` against `FakeSsrServer`, with SSR enabled and `EnsureBundleExists = false`. The `null` answer falls back correctly; the other three fail:

| SSR answer | Result |
|---|---|
| `{"head":[1],"body":"…"}` | 500 |
| `{"head":[],"body":5}` | 500 |
| `[1,2]` | 500 |

**Actual.**
- `JsonElement.GetString()` on a number, and `TryGetProperty` on an array, throw `InvalidOperationException`.
- The catch filter only takes `HttpRequestException`, `TaskCanceledException`, `JsonException` and `OperationCanceledException`.
- The page fails with the M9 500 page.

**Expected.** The gateway's contract, in its own XML doc and the roadmap, is that an SSR failure "is logged and the page renders on the client". Laravel's `HttpGateway::dispatch` wraps the whole read in `catch (Exception $e) { … handleSsrFailure(…, 'type' => 'connection'); return null; }`. A buggy or upgraded SSR bundle should not take every first visit down.

**Fix.**
- Check `RootElement.ValueKind == Object`.
- Accept only string elements: skip or fail any other `head` item and any non-string `body`.
- Add `InvalidOperationException` to the fallback filter, with a test for each case.

---

### MIN-2 · Inertia error pages block a thread on SSR, the async root view, or shared props

- **Where:** `src/LaraNet.Core/Inertia/InertiaServiceCollectionExtensions.cs:103`.
- **Verdict:** blocking path CONFIRMED by code. Starvation impact PLAUSIBLE: no load test was run (not allowed).

**Reproduction.** With SSR on, request a first visit that ends in an Inertia error page, for example `GET /inertia/posts/does-not-exist/edit`. `InertiaErrorPages.Render` calls `Inertia.Render(...)`, which awaits `gateway.DispatchAsync` (an HTTP POST with a 5-second timeout). The result is then read with `task.AsTask().GetAwaiter().GetResult()`.

**Actual.** Each such request holds a thread-pool thread for the length of the SSR round trip, up to `Ssr.Timeout`. The same applies to any shared prop that awaits I/O. A flood of 404s or 403s on Inertia routes can starve the pool while the SSR server is slow. `IHtmlErrorPages.Render` is synchronous (M9), so this is a design constraint, but M11 is the first implementation that does network I/O inside it.

**Expected.** Error pages render without blocking. Laravel is synchronous by nature, so it has no equivalent.

**Fix.** Choose one:
- skip SSR for error pages (`Inertia.DisableSsr(request)` before rendering);
- or add an async `IHtmlErrorPages.RenderAsync` and await it in `RenderWebErrors`.

---

### MIN-3 · Gaps between the differential scenarios and the roadmap

- **Where:** `conformance/scenarios.json`, `InertiaDifferentialM11Tests.cs:20-21`.
- **Verdict:** CONFIRMED (reading). The MAJ-1 gap is demonstrated by the probe.

**Actual.** The 70 steps cover the visible protocol well, but miss these roadmap items:
- **An Inertia page rendered with a 4xx or 5xx status.** It would have caught MAJ-1.
- **A 302 to 303 conversion:**
  - for `QUERY`;
  - for a 302 returned by middleware outside the Inertia middleware ("including early-returned responses").
- **Not covered by any scenario:**
  - `preserveBigIntegers`;
  - `ShareOnce` and shared once props;
  - top-level dot-key props (`"auth.user"`, Laravel's `unpackDotProps`);
  - `WithAllErrors`, alone and with an error bag;
  - `Precognition-Validate-Only` with a `*` pattern;
  - a precognitive request on a route with a policy;
  - `Except` and `WithoutSsr`;
  - a lazy-evaluation counter. That one cannot be diffed, but it is covered in `InertiaProtocolM11Tests`, and my counting probe confirmed it: `only=a` runs 0 closures, `only=group.x` runs only the group closure, and a full visit runs neither the deferred nor the optional prop.
- **Headers not compared:**
  - `X-Inertia-Version` on the version 409, which Laravel sets and its `EnsureDeferredCallbacksRun` reads;
  - `Cache-Control`;
  - `Set-Cookie` presence.

**Fix.** Add the scenarios above, starting with a 404 and a 422 `Inertia.Render`. Add `x-inertia-version` to `ComparedHeaders` in both `record-laravel.mjs` and the test, then re-record.

---

### MIN-4 · Gaps in the browser suite against the roadmap list

- **Where:** `tests/browser-m11/specs/inertia.spec.ts`.
- **Verdict:** CONFIRMED (reading). The suite itself passes 6 of 6 in both modes in my run.

The roadmap list is navigation, forms and validation, deferred and once props, infinite scroll, prefetch, polling, history encryption, and SSR hydration, with and without SSR. Coverage:

| Covered | Not covered |
|---|---|
| Navigation without document loads; back and forward | Asset-version change: 409, then a full reload with flash kept |
| Validation errors and kept input | Error bags (`X-Inertia-Error-Bag` from `useForm`) |
| Deferred drafts arrive | Deferred groups, `rescue` |
| Once prop skipped on revisit | Once expiry (`Until`), `Fresh` |
| Infinite scroll appends without repeats | Scroll prepend intent, `X-Inertia-Reset` |
| Prefetch on hover reused | Fragment redirect (409 with `X-Inertia-Redirect`) |
| Polling sends only `stats` | – |
| `history.state` holds no plaintext | **`clearHistory`** (see MAJ-2): sign out, then Back |
| SSR markup and hydration errors on `/inertia` only | SSR plus hydration checks on pages with deferred, scroll or encrypted-history props. The other tests run in SSR mode, but never assert on SSR or hydration. |

**Fix.** Add a clear-history step, a version-mismatch step (rewrite the version, then expect a document reload), and a hydration-error listener shared by every test in SSR mode.

---

### MIN-5 · Docs and the decision record do not match the code in several places

- **Verdict:** CONFIRMED.

1. **419 handling** (`src/LaraNet.Core/README.md:742`). The README says "the 419 of M9's web group become Inertia redirects with the errors in the session". `HandleInertiaRequests.ConvertWebFailuresAsync` converts only 422 and 401. A CSRF failure renders the Vue 419 error page (`AddInertiaErrorPages`), as the decision record and `InertiaPagesM11Tests` say.
2. **`Except` and `WithoutSsr`** (`README.md:766`). The README says they "take component names or `*` patterns". `HttpInertiaSsrGateway.IsEnabled` matches the request path (`request.Path.Trim('/')`), as Laravel's `inExceptArray` does with `$request->is()`.
3. **303 conversion** (decision record, line 13). It says "A 302 after PUT, PATCH, DELETE or QUERY becomes 303, including responses from earlier middleware." The early-return path (`WebMiddleware.cs:97`, `StartSession`) converts only PUT, PATCH and DELETE, which is the same as Laravel's `EnsureGetOnRedirect`. `QUERY` is converted only inside `HandleInertiaRequests`.
4. **Field order** (decision record, line 12). The record lists `…matchPropsOn, scrollProps, deferredProps, rescuedProps, onceProps, …, preserveFragment and flash`. The code (`PageMetadata.Write`, `InertiaPage.Serialize`) writes `…matchPropsOn, deferredProps, rescuedProps, scrollProps, onceProps, preserveBigIntegers, clearHistory, encryptHistory, flash, preserveFragment`. That is Laravel's order, so the code is right and the doc is wrong.
5. **"External redirects get 409 with `X-Inertia-Location`"** (`ROADMAP.md:261`). Only `Inertia.Location` does this, as in Laravel. A plain `Redirect.Away` on an Inertia visit stays a 302 (probe: `away inertia: 302 https://example.com/x`), and the XHR then fails on CORS. Reword the roadmap to "`Inertia.Location` gets 409…".
6. **"All 1541 tests pass"** (decision record). Accurate for the total, but a Debug run skips 4 allocation tests.

**Fix.** Correct the five statements. A sentence on (6) is optional.

---

## Nits

### NIT-1 · The vue-tsc test reports "passed" when it is skipped, and uses whatever `node` is on PATH

- **Where:** `tests/LaraNet.Tests/InertiaPageGeneratorM11Tests.cs:282`, `:341`.
- **Verdict:** CONFIRMED.

`LARANET_SKIP_NODE_TESTS=1` makes the test `return`, so it counts as passed, not skipped. It runs `node` from PATH (v24.22.3 on this machine), while the record pins Node 22. The test is otherwise sound:
- it has a positive control (the committed `.d.ts` equals the generator output and passes);
- it has two negative cases that must fail (a rename, and a removal that must fail `Edit.vue`);
- it has a type change that must still pass.

**Fix.** Use a skippable fact (`Skip.If`) and log the Node version.

---

### NIT-2 · `AddVite` called twice registers two dev proxies with mixed settings

- **Where:** `src/LaraNet.Core/Web/WebServiceCollectionExtensions.cs:82-86`.
- **Verdict:** PLAUSIBLE. No current test depends on it.

`Replace` makes the last `Vite` win; before M11 the first one won. But every call still adds a `ViteDevProxy`, built with that call's `ViteOptions` (allowed hosts, remote clients) and the latest `Vite` (dev-server URL). PoC.App now always calls `AddVite`, so every host that overrides it (`InertiaPagesM11Tests`, `BrowserM9Tests`, `BladeWebDirectivesM10Tests`) runs two proxies. The first proxy uses the provider's options.

Nothing breaks today: the provider uses the strict defaults. But a host that sets a narrower `ProxyAllowedHosts` does not get it, because the first proxy answers first.

**Fix.** Register the proxy once (`TryAddEnumerable`, or a marker) and have it read its options from the `Vite` singleton.

---

### NIT-3 · The SSR response size is unbounded

- **Where:** `src/LaraNet.Core/Inertia/InertiaSsr.cs:64`.
- **Verdict:** CONFIRMED (code).

`ReadAsByteArrayAsync` on a default `HttpClient` buffers up to `int.MaxValue`. The SSR process is trusted and local, and the timeout limits the time it can take. A bug in it that streams a huge body still costs memory on every first visit.

**Fix.** Set `MaxResponseContentBufferSize`, for example a few MB, on the gateway's `HttpClient`, and treat an overflow as a fallback.

---

### NIT-4 · No AOT proof for Inertia

- **Verdict:** evidence gap, not a defect.

The M10 AOT proof does not reference Inertia. The Inertia code paths use no reflection-based serialization:
- `InertiaOptions.JsonOptions` combines the app's source-generated resolver with `InertiaJsonContext`, without a `DefaultJsonTypeInfoResolver` fallback.
- `GetType()` is used only to pick a `JsonTypeInfo`, which throws a clear error when the type is not registered.
- The one `ActivatorUtilities.CreateInstance` (`InertiaServiceCollectionExtensions.cs:67`) gets a `DynamicallyAccessedMembers`-annotated `ImplementationType`.
- Core builds with the trim and AOT analyzers.

The generated `AddInertiaProps` code, the generic `InertiaProp<T>` paths through `GetTypeInfo(typeof(T))`, `JsonNode` flash and `Regex` all look AOT-safe. That is analysis, not a run.

**Recommendation.** A small `PublishAot` sample with one `[InertiaPage]`, a deferred prop, flash and a first visit would settle it cheaply.

---

## Checked and found sound

**Script-element escaping (`ToScriptJson`, `InertiaPage.cs:468`).** `JavaScriptEncoder.Default` plus `/` → `\/`. The probe `ReviewProbesM11.Xss_EveryChannel` sends `</script><!--<script>`, U+2028, U+2029, `'`, `"`, `&` and `<svg onload>` through every channel:
- a plain prop, a lazy prop, a nested set, a `JsonNode` prop, a dictionary prop key and value;
- a shared prop key and value (`Inertia.Share`), which also lands in `sharedProps`;
- flash data (`InertiaFlash`, through the session's JSON round trip);
- a validation error key and message (`FlashErrors`);
- the query string.

The script body contains no `<` and no raw U+2028 or U+2029, and every value parses back intact. `WriteRawValue(FlashJson)` is safe because the flash is re-serialized by `JsonNode.ToJsonString` with the default (escaping) encoder before it is written, and the `/` rule still applies. The encoder cannot be swapped: `JsonOptions` is read-only.

**The SSR body's own page script.** `@inertiajs/core` `buildSSRBody` escapes `/` and `<` (`node_modules/@inertiajs/core/dist/index.js:6162`).

**SSR `head` and `body` as trusted output.** They are written raw, as in Laravel. Attacker-influenced props reach them only through Vue's escaped rendering; a page that uses `v-html` is the app's own risk.

**SSR timeouts.** The linked token with `Ssr.Timeout` (default 5 seconds) falls back and logs (`InertiaSsrM11Tests`). Client aborts propagate instead of being logged as SSR failures.

**`@inertia` and `@inertiaHead` in the M10 matrix:**
- a build error in unquoted or between-attribute positions and in script, style, textarea, title and comment;
- a runtime throw inside quoted attributes, including through `@yield`;
- the page-element `id` is HTML-encoded;
- the M10 contract test is unchanged and passing.

**Precognition (`Precognition.cs`, `IRouter.cs`, the generator change at `RouteDispatcherGenerator.cs:1242`):**
- It only takes effect when `HandlePrecognitiveRequests` marks the request, so routes without it are untouched.
- On form twins the intercept sits after binding, validation and `[Can]` policies.
- On other web routes it sits before the action.
- CSRF runs earlier in the web group, so a precognitive POST still needs the XSRF token.
- `StartSession` and the Inertia middleware skip the 422-to-redirect conversion for precognitive requests.
- `Precognition-Validate-Only` builds anchored regexes from `Regex.Escape`, with no ReDoS shape.

**409 `X-Inertia-Location`.**
- `Inertia.Location` echoes only the URL the app passes, as in Laravel.
- On a version change it uses `InertiaFullUrl`, whose host is `WebState.Host`: `Host`, or `X-Forwarded-Host` from trusted proxies only. A forged `Host` is echoed (probe: `409 loc=http://evil.example/p/ok`), exactly as Laravel's `fullUrl()` does without `TrustHosts`.
- This is not exploitable: a browser cannot forge `Host` on the victim's XHR, and 409 is not heuristically cacheable.

**Partial reloads and visibility.**
- Filters apply only when `X-Inertia-Partial-Component` equals the component being rendered (`PropsResolver.cs:31`).
- Props are computed by the action for the current user, so the headers can only narrow what an action already returns.
- Asking for an optional or deferred prop is by design.

**Lazy order.** This is a line-for-line port of `PropsResolver::resolveProps`: the partial filter, then the first-load exclusion, then resolve, then unwrap a returned prop type, then metadata. My counting probe confirms it (see MIN-3).
- `unpackDotProps` runs closures on dotted top-level keys eagerly, exactly as Laravel does with `App::call($value)`.
- `ParseHeader` drops empty entries and `"0"` like `array_filter`.

**Prop types and metadata.** These match `PropsResolver.php`:
- deferred groups;
- rescue: logged, and listed in `rescuedProps`;
- merge, prepend, deep merge and `matchOn` paths;
- reset suppression;
- once keys, `As`, expiry (`availableAt(ttl) * 1000`), `Fresh` and the except-once header, honored only for Inertia requests;
- the scroll wrapper plus merge intent, computed per request instead of mutating a shared prop;
- metadata order.

**Errors.**
- An empty `errors` is `{}`.
- An error bag wraps the default bag.
- `WithAllErrors` sends arrays.

**History flags.**
- `encryptHistory` and `clearHistory` are sent only when true.
- The per-request `false` overrides the global `true`.
- `clearHistory` survives a redirect through the session (differential `history#2-3`).

**Versioning.**
- Only GETs are checked.
- A missing header compares as `""`.
- The flash pulled by the discarded render is put back (`PulledFlashJson`, the same as Laravel's `PULLED_FLASH_DATA`).
- The 409 carries `X-Inertia-Version`.

**303 conversion.** It happens in the middleware (with `QUERY`) and again in `StartSession` for early returns. M2 and M5 show that the redundancy is real and that the differential sees the result.

**Fragments and prefetch.** A fragment redirect gets 409 `X-Inertia-Redirect`, except for prefetch (`Purpose` or `Sec-Purpose`).

**Typed props.**
- The TypeScript generator quotes non-identifier JSON names.
- Nested record names follow the options' camelCase even when the app's context lacks web defaults (probe `ReviewProbesNamingM11`: `{"rowId":1,"displayName":"x"}`).

**The documented deviations:**
- **SHA-256 versions.** Harmless: the client only compares for equality. Laravel's `app.asset_url` input is not mirrored, which is a nit.
- **Relative redirects.** Harmless: `fetch`, `X-Inertia-Location` and `X-Inertia-Redirect` are all resolved against the page URL by the v3 client.
- **The HTML 404 for unmatched non-Inertia GETs.** Harmless: a first visit is a document load, so the client is not involved, and unmatched Inertia visits do get the Inertia page.

**`Vary: X-Inertia`.**
- It is on every response through the middleware.
- `RenderWebErrors` now keeps `Vary`.
- The 409 answers and the empty-response redirect carry none, as Laravel's do.

**M9 error pages.** Blade routes are unaffected. Inertia error pages apply only to requests inside the middleware or with `X-Inertia`, and a failed Inertia error page falls back to HTML for 5xx.

**Other integration.**
- The CSRF `XSRF-TOKEN` round trip works with the v3 client (browser test 5).
- The `PoC.App` `.gitignore` covers `public/build`, `public/hot` and `bootstrap/ssr`.
- The conformance app's `.env`, sqlite file, logs, compiled views and `vendor/` are all gitignored.

---

## Verification 1

15 December 2026. This pass re-checks the fixes for the 12 findings above in the current uncommitted diff.

**Method.**
- The worktree was copied to scratch (`wt2`). My probes from the first review were run against it, plus two new ones: exceptions during an Inertia visit, and a hung SSR server under concurrent load.
- The six mutations were applied one at a time, each followed by a rebuild and test run, then restored. The restore was checked by `diff` against the worktree.
- Every `dotnet` command ran under `taskset -c 0-7,10-31`, and no run aborted.
- I changed nothing in the worktree except this section.

**Verdict: PASS.** All 12 findings are fixed and verified. Nothing new is critical or major. There are two new nits (V1-N1, V1-N2).

### Runs

| What | Result |
|---|---|
| Full suite, Release | **1566 total, 1566 passed, 0 skipped**, 0 warnings, not aborted |
| Full suite, Debug | 1566 total, 1562 passed, 4 skipped (the allocation tests under `#if DEBUG`, as the decision record now says) |
| Differential | 20 scenarios, 106 steps, passes. It prints 11 documented differences, in 116 difference lines: `cache-control` on all 106 steps, plus 10 lines from steps `precognition#7`, `render-status#8` and `render-status#9`. |
| Browser suite (`scripts/run-m11-browser.sh`, port 19167) | **9 passed with CSR, 9 passed with SSR**. No `m11_browser%` schema was left in `laranet_test`. |
| `tests/LaraNet.Inertia.AotProof`: Native AOT publish and run | 0 warnings, prints "OK: Inertia first visit (root view), X-Inertia JSON visit, deferred partial reload and once-prop skip ... under Native AOT", exit 0 |
| `tests/LaraNet.Views.AotProof`: Native AOT publish and run | 0 warnings, prints OK, exit 0 |

### The original reproductions, rerun

| Finding | Before | Now |
|---|---|---|
| MAJ-1 | An Inertia visit to `Render(..., 404)` came back as the `Error` component or an HTML page. A 422 came back as an HTML page. | `404 application/json X-Inertia=true` with the app's own component, and `422 application/json`. The first visit is unchanged (404 with `Posts/Missing`). **Fixed** (`WebMiddleware.cs`, `IsProtocolResponse` now passes `X-Inertia: true`). |
| MAJ-2 | Sign-out never cleared history. | `Inertia.ClearHistory(request)` is in `Destroy` (`InertiaControllers.cs:92`). The new browser test does the following in both modes: it signs in and opens the draft, then signs out, checks that the `sessionStorage.historyKey` has changed, presses Back, and checks that the draft text is not shown. `historyKey` is the client's real key (`@inertiajs/core` `dist/index.js:261`). **Fixed.** |
| MAJ-3 | `expiresAt` omitted and `flash: null` both passed the differential. | The differential now reports `once#0 body.onceProps.plans.expiresAt: Laravel null \| LaraNet (missing)` and `first-visit#0 body.page.flash: Laravel (missing) \| LaraNet null`. `CompareJson` now compares key presence with `ContainsKey`. **Fixed.** |
| MIN-1 | The SSR answers `[1,2]`, `{"head":[1]}` and `{"body":5}` were 500s. | All three are 200 with client rendering. `null`, `false`, `[]` and `{}` render on the client as Laravel's `if (! $data = $response->json())` does. **Fixed.** |
| MIN-2 | Inertia error pages blocked a thread. | Fixed: `IAsyncHtmlErrorPages.RenderAsync` is awaited by `RenderWebErrors` (for both the 500 path and the status path) and by the kernel's HTML 404. The remaining synchronous `Render` calls `Inertia.DisableSsr` first, and no caller in Core uses it. New probe: with the SSR server hung (it answers after 30 seconds) and `Ssr.Timeout` at 2 seconds, 300 concurrent first visits (150 pages, 150 Inertia 404 error pages) all finish in **2.1 seconds**. Thread-pool threads go from 10 to a peak of 31, with the minimum at 30. A blocking design would need either 300 threads or 300 × 2 s / pool size. **No thread stall.** |
| MIN-3 | Gaps between the scenarios and the roadmap. | New scenarios: `render-status`, `csrf`, `query-and-early-redirects`, `big-integers`, `dot-keys`, `shared-once` and `all-errors`. `x-inertia-version` and `cache-control` are now compared, and cookie names are compared. **Fixed.** |
| MIN-4 | Gaps in the browser suite. | Fixed. The new tests cover SSR of the deferred, scroll and encrypted-history pages, clearing history, and an asset-version 409 that reloads the page as a document. An auto fixture fails every test on a page error, a console error or a hydration message. |
| MIN-5 | Six doc inaccuracies. | All six corrected: README 419 (not converted), `Except`/`WithoutSsr` (request paths, not components), 303 (QUERY only inside `HandleInertiaRequests`), field order, ROADMAP `Inertia.Location`, and the Debug skips. **Fixed.** |
| NIT-1 | The vue-tsc test passed when it should have been skipped. | It now reports skipped via `Skip =` when `LARANET_SKIP_NODE_TESTS=1`. **Fixed.** |
| NIT-2 | Two dev proxies with mixed settings. | Only one proxy is registered (`ViteDevProxyRegistration` marker), and it reads `vite.Options`. **Fixed.** |
| NIT-3 | The SSR response size was unbounded. | `InertiaSsrOptions.MaxResponseBytes` defaults to 8 MiB. `ReadLimitedAsync` rejects a `Content-Length` above the limit, and stops a streamed body once it passes the limit. It reads under the same timeout token, so a slow SSR process that trickles bytes is still bounded by `Ssr.Timeout`. **Fixed.** |
| NIT-4 | No AOT proof for Inertia. | `tests/LaraNet.Inertia.AotProof` exists and passes (see Runs). **Fixed.** |

The other probes pass unchanged: XSS through every channel, lazy evaluation counting, and naming.

### The six mutations, rerun

| Mutation | Differential | M11 classes |
|---|---|---|
| M1 `expiresAt` omitted | **fails** (`once#0`, `once#1`, …) | 2 fail (differential, `OnceProps_AreListedWithTheirExpiry…`) |
| M2 303 removed in `HandleInertiaRequests` only | **fails** (`query-and-early-redirects#1`: Laravel 303, LaraNet 302, the QUERY case) | 1 fails |
| M3 `flash: null` always written | **fails** (`first-visit#0`, `inertia-visit#0`, …) | 2 fail |
| M4 `/` not escaped in the script element | passes (by design: it parses the JSON) | 1 fails (`FirstVisit_RendersTheRootView…`) |
| M5 both 303 conversions removed | **fails** (`redirects#1-3`, `validation#1`, …) | 7 or more fail |
| M6 no `LeadsToOnly` | **fails** (`partial#1`, `dot-keys#1`) | 2 fail |

Every mutation is now caught by at least one test, and five of six by the differential.

### The 11 documented differences

1. **`* header cache-control`** (Laravel `no-cache, private`, LaraNet none; 106 of 106 steps, always that same pair).
   - **Source:** this is Symfony's `ResponseHeaderBag::computeCacheControlValue()` default, not `inertia-laravel`. The adapter sets no `Cache-Control` anywhere: `grep -rn "Cache-Control" vendor/inertiajs/inertia-laravel/src` finds nothing.
   - **Client impact:** none. The v3 client sends its visits with `fetch`, keeps prefetches in its own memory cache, and restores history from `history.state`. Browsers do not reuse a response without freshness information or validators. Back/forward caching is blocked by `no-store`, not `no-cache`, so it is not affected either.
   - **Verdict:** justified. It is M9's pre-existing behavior for every web page.
   - See **V1-N1** about the wildcard.
2. **`precognition#7` content-type, `body.page`, `body.error`** (a precognitive request denied by a policy: Laravel answers with an HTML Inertia `Error` page, LaraNet with JSON `{"error": ...}`; both are 403 with `Precognition: true`).
   - **Source:** in `inertia-laravel`, `handleExceptionsUsing` → `$handler->respondUsing(function ($response, $e, $request) use ($callback) { $result = $callback(new ExceptionResponse(...)); ... })` runs for every exception, whatever the request's `Accept`. The conformance app's callback renders `Error` for 403 without checking `expectsJson()`.
   - **Client impact:** none. `laravel-precognition` (`dist/client.js`) checks `validatePrecognitionResponse` (the `precognition: true` header), then dispatches on status only (`403: config.onForbidden`). It never reads the body of a 403.
   - **Verdict:** justified. LaraNet's JSON answer for a client that sent `Accept: application/json` is the more correct one.
3. **`render-status#8` vary, version, `props.errors`, `props.appName`, `sharedProps`** (an Inertia visit to an unmatched URL).
   - **Source:** `ExceptionResponse::resolveMiddleware()` is `$this->resolveMiddlewareFromRoute() ?? $this->resolveMiddlewareFromKernel()`. `resolveMiddlewareFromKernel` walks `getMiddlewareGroups()`. The conformance app attaches the middleware per route group, so neither lookup finds it, and Laravel sends `version: ""` with no shared props. With the documented setup (middleware appended to `web`), the kernel lookup finds it, and the version and shared props match LaraNet.
   - **Client impact:** LaraNet's is the better behavior. With Laravel's `version: ""`, the client sends `""` on its next visit and gets a 409 and a full reload.
   - **Verdict:** justified. See **V1-N2** for one inaccurate sentence in its explanation.
4. **`render-status#8 body.props.message`** ("The route … could not be found." against `""`). The message is whatever the app's callback chooses to show. Justified.
5. **`render-status#9 body`** (a browser GET to an unmatched URL: Laravel renders the Inertia `Error` page, LaraNet its HTML 404). This is the parity deviation already listed. It is a document load, so the client is not involved; status and headers match. Justified.

None of the 11 hides a failure, and none changes how the official Vue client or the Precognition client behaves, except in #3, where LaraNet avoids an extra reload.

### Browser suite against the roadmap (both modes run the same 9 tests)

| Roadmap item | Assertion (CSR and SSR) |
|---|---|
| Navigation | `documents` equals only the first loads; back and forward keep the URL with no document reload |
| Forms and validation | Field errors text, kept input, flash once, 303 after PUT, upload SHA-256 |
| Deferred props | `ul.drafts` arrives. In SSR the HTML holds "Loading your drafts" and the list arrives after hydration. |
| Once props | The revisit sends `x-inertia-except-once-props: authors`; the response omits `authors` and lists it in `onceProps`; the UI keeps "by 5 authors" |
| Infinite scroll | The count grows past a multiple of 10, with no duplicate titles. In SSR the first page is in the HTML. |
| Prefetch | A hover sends `purpose: prefetch`; the click makes 0 new visits |
| Polling | A partial reload with `x-inertia-partial-data: stats` and the right component within 15 seconds |
| History encryption | No plaintext in `history.state`; `historyKey` rotates on sign-out; Back shows no draft |
| SSR hydration | `data-server-rendered` and the content in the HTML (Home, posts, editor). The fixture fails any test on a hydration or console error. |

**Present but only weakly asserted:**
- Polling checks the request headers, but not that the stats text changed.
- These are not in the browser suite, but are covered by the differential and the protocol tests: deferred groups and rescue, scroll prepend and reset, once expiry, error bags, and fragment redirects.

None of these is a roadmap item on its own.

### MAJ-1's change and exceptions (question 4)

New probe `ExceptionsOnInertiaVisit`. An action that throws `InvalidOperationException("SECRET-DETAIL")`, and a prop closure that throws mid-render, both give a 500:
- **With an Inertia 500 page mapped:** `500 application/json X-Inertia: true`, with `{"component":"Error",…,"status":500,"message":""}`.
- **Without one:** the M9 HTML 500 page ("Something went wrong on our side.").
- **First visits:** HTML, in both cases.

**"SECRET" never appears in any body.** The exception is caught by `RenderWebErrors` before any response exists. `InertiaPage.Utf8Json` is serialized before the `Response` is built, so a failing prop cannot leave a partial body. The 500 path passes `message: null`.

The new pass-through applies only to a response that already carries `X-Inertia: true`, which only `Inertia.Render` writes, so it cannot carry exception details. This matches the adapter: an exception reaches Laravel's handler, and an Inertia response's status is the app's own.

### New nits

**V1-N1 · The `cache-control` entry is a wildcard.**
- **Where:** `conformance/documented-differences.json`.
- **Verdict:** CONFIRMED (design), no current defect.

`"where": "* header cache-control"` matches any step and any value. Today it covers exactly one pair, Laravel `no-cache, private` against LaraNet's none. If LaraNet one day sent a wrong `Cache-Control` on an Inertia response (for example a `public, max-age` on page JSON), the entry would hide it.

**Fix.** Make the entry match the values too, for example by giving the documented difference an expected `laravel` value and `laranet: "(none)"`, so any other value fails.

**V1-N2 · The explanation of the `render-status#8` `Vary` difference is slightly wrong.**
- **Where:** `conformance/documented-differences.json`, the `render-status#8 header vary` entry.
- **Verdict:** CONFIRMED (reading).

The entry implies Laravel would match LaraNet with the documented web-group setup. For the version and shared props that is true, through `resolveMiddlewareFromKernel`. But Laravel's `Vary: X-Inertia` comes only from `Middleware::handle`, and for an unmatched URL the router throws before any group middleware runs. `ExceptionResponse` adds no `Vary`, so Laravel would send none even then. LaraNet's extra `Vary: X-Inertia`, from `InertiaErrorPages`, is harmless and better for caches.

**Fix.** Reword the explanation for `Vary` alone.
