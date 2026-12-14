# M10 phase 2 review: findings

14 December 2026. Independent adversarial review of the uncommitted phase 2 diff in the `m10-blade` worktree, on top of `9b54743` (phase 1).

## How it was reviewed

- I read the whole diff and the new files:
  - runtime: `WebViews.cs`, `ViewEnvironment.cs`, the `ViewContext`, `Vite` and `Html` changes;
  - generator: emitter, parser, semantic check, syntax, models, generator;
  - PoC.App: views, controllers, `ViewModels.cs`;
  - tests, docs and evidence.
- I read the M9 code that phase 2 depends on: `WebMiddleware.cs` (`RenderWebErrors`, `StartSession`, `VerifyCsrfToken`), `FormBinding.OldInput`, `Session.Token`, `UrlGenerator.Route`, `HttpKernel` method spoofing, and `Response.Custom`.
- I used an in-memory generator harness outside the repository. It has a `Debug`/`Release` switch and a fake `ViewEnvironment` that returns hostile values. With it I probed every new directive and helper in every context, plus LN110 and Debug vs Release output.
- I ran my own mutations on an rsync copy of `LaraNet.PoC` in the scratchpad.
- I reproduced the dev loop with `dotnet watch` on a scratch copy of the app.
- I reran the Release suite, the Native AOT proof, both generator fuzz seeds and the concurrency probe.
- I edited no source, test or doc file in the worktree, and ran no load benchmark.

**Result: no critical and no major findings. 4 minor, 6 nits.** The security properties I was asked to check all hold (see "Checked and sound"). The findings are about usability, the generator's diagnostics and test gaps.

| Severity | Count |
|---|---|
| Critical | 0 |
| Major | 0 |
| Minor | 4 |
| Nit | 6 |

## Findings

### P2-1 (minor): helper local functions turn common loop variable names into compile errors, and nested `@error` fails with an unmapped error

- **Where:** `src/LaraNet.Generators/Views/BladeEmitter.cs:387-391` declares `old`, `route`, `session` and `user` as local functions of every `ExecuteCore`. `:584-589` wraps each `@error` in a block that declares `message`.
- **Reproduction** (harness, Release and Debug alike):
  ```
  @model(string[])
  <ul>@foreach (var user in Model)<li>{{ user }}</li>@endforeach</ul>
  @forelse (var old in Model)<b>{{ old }}</b>@empty<b>none</b>@endforelse
  @for (var session = 0; session < 1; session++)<u>{{ session }}</u>@endfor
  ```
  Each loop gives `CS0136 page.blade.html(…): A local or parameter named 'user' cannot be declared in this scope because that name is used in an enclosing local scope`. The same happens in a component body, for example `<ul>@foreach (var user in items)…` in `components/row.blade.html`.
  - Inside a `@section` (a lambda) and in a lambda parameter (`Model.Select(user => …)`) it compiles, because C# allows shadowing there.
  - So it breaks layouts, partials, components and pages without `@extends`.
  - Nested `@error('a')…@error('b'){{ message }}@enderror…@enderror` fails with `CS0136 Views_Page.g.cs(39,57)`. That position is in the *generated file*, not the template, so the error has no template line.
- **Actual vs expected:**
  - `@foreach (var user in Model.Users)` is the most common loop in a user list. It compiled in phase 1 and is a build error in phase 2. The spec does document "a local of the same name … is a compile error at the template".
  - Blade allows nested `@error` (the inner `$message` simply replaces the outer one). Here it fails, and not at the template, contrary to the spec's and decision 27's claims.
- **Fix:**
  - Emit each helper local function only when the template calls it. Any `old(`, `route(`, `session(` or `user<` invocation is visible to the emitter, or to the semantic check through the syntax tree. A template that only loops over `var user` then compiles. Declaring and calling the same name stays an error, as now.
  - For `@error`, name the pattern variable `message` only on the outermost `@error`, and reuse it by assignment in nested ones. Or map the CS0136 to the inner `@error` directive.
- **Verdict:** CONFIRMED.

### P2-2 (minor): `@vite` inserted into a quoted attribute writes raw tags

- **Where:** `src/LaraNet.Core/Views/ViewContext.cs:63`: `WriteVite` calls `Writer.WriteRaw(...)`, which ignores attribute-value mode. `WritesElement` (`BladeEmitter.cs:947`) checks only where `@vite` is written lexically, not where its section is inserted.
- **Reproduction:**
  - layout: `<div data-x="@yield('s')">k</div>`
  - page: `@section('s')@vite('resources/js/app.js') @csrf @method('PUT')@endsection`
  - The fake environment returns `<script type="module" src="/build/app.js"></script>`.
  - Output: `<div data-x="<script type="module" src="/build/app.js"></script> &lt;input type=&quot;hidden&quot; name=&quot;_token&quot; …">`.
- **Actual vs expected:**
  - `@csrf` and `@method` go through `WriteLiteral` and are encoded in attribute mode, as phase 1's invariant requires ("only `{!! !!}` is raw").
  - `@vite` is written raw: the script's `"` closes `data-x`, and the page's structure changes.
  - The tags come from the manifest and the developer's own entries, not from request data, so this is not an injection. It is a second raw path outside the audited one, and it breaks the page.
  - The output-context matrix places `@vite` only directly. Directly in an attribute it is LN109, so the insertion path is never exercised.
- **Fix:** in `WriteVite`, throw `InvalidOperationException` when `Writer.InAttributeValue`, as `RenderStack` does for a `@stack`. Add "`@vite` through `@yield`/`@include`" rows to the matrix.
- **Verdict:** CONFIRMED.

### P2-3 (minor): LN110 false positives

- **Where:** `src/LaraNet.Generators/Views/BladeSemanticCheck.cs:110-133`. `RouteNames`:
  - scans only `compilation.SyntaxTrees`, the project's own code;
  - counts a call only when it has the form `x.Name("…")` with exactly one argument (`:120`);
  - turns the check on as soon as one name is found.
- **Reproduction** (harness, `Models.cs` beside the templates):
  1. `RouteNaming.Name(r, "via.static")`, the static-call form of M9's own extension method, has two arguments, so it is not counted. `route("via.static")` in a template then gives `LN110 No route is named 'via.static' … Named routes: home, posts.index`, although the route exists. **CONFIRMED**.
  2. `Func<IRouter, string, IRouter> f = RouteNaming.Name; f(r, "via.lambda");` gives the same false LN110. **CONFIRMED** (contrived).
  3. Routes from a referenced project: an app that names one route itself and uses a library (a shared auth or admin module) whose routes are named in that library. The library's names are not in the set, so `route("login")` for a library route is LN110 at build. Decision 30 and the spec say "with no named routes in the project (they are in another project) … nothing is checked". The mixed case is not covered. **PLAUSIBLE** (from the code; not built as two projects).
- **Actual vs expected:** LN110 is an error, so each case fails a build whose route exists at run time. Expected: no LN110 unless the name is known to be missing.
- **Fix:**
  - Count every invocation that resolves to `RouteNaming.Name` or `ScopedRouter.Name`, whatever its syntax. Take the name argument by parameter (`name`), not position.
  - Turn the check off when a referenced assembly references `LaraNet.Core` and maps routes. Or make LN110 a warning when the project references other assemblies that use `LaraNet.Core.Routing`.
  - Document `dotnet_diagnostic.LN110.severity = none` as the escape hatch.
- **Verdict:** CONFIRMED (1, 2), PLAUSIBLE (3).

### P2-4 (minor): `Render(model)` without the request in a web route bypasses the HTML 500 page

- **Where:**
  - `BladeEmitter.cs:342/352` generates `Render(model, statusCode)`, the request-less overload, next to `Render(request, model, statusCode)` on every view.
  - `ViewRenderer.ToResponse` (`src/LaraNet.Core/Views/ViewRenderer.cs:23`) renders lazily, when the kernel writes the body, after the middleware pipeline.
- **Reproduction** (from the code): a web controller returns `Views_Pages_Posts_Create.Render()` instead of `.Render(request)`.
  - The view's `@csrf` throws `InvalidOperationException("@csrf needs the request …")` from `ViewEnvironment.None`, inside `Response.WriteBodyAsync`.
  - That is outside `RenderWebErrors`, so there is no HTML 500 page and no `X-Correlation-Id`.
  - The client gets the kernel-level failure, which phase 1 documents as an empty 500.
  - `route()` in the shared layout does the same for *every* page rendered this way.
- **Actual vs expected:**
  - The two overloads differ by one argument, and the wrong one compiles silently. The failure appears only at run time, on the first request, and without the app's error page.
  - Expected: either the request-less overload is not offered where a template (or its layout or partials) uses request directives, or the failure is a build diagnostic.
- **Fix:** the generator knows which templates use `@csrf`, `route()`, `old()`, `session()`, `@error`, `@auth`, `@can` or `@vite`, through their `@extends`/`@include` closure. For those, mark the request-less `Render` `[Obsolete("Use Render(request, …) on web routes", error: false)]`, or omit it. Keep `RenderToString` for tests.
- **Verdict:** CONFIRMED by code reading for the bypass of `RenderWebErrors`. The client-visible body relies on phase 1's documented behavior and was not re-run.

### P2-5 (nit): `Content-Length` is never asserted

- **Where:** `src/LaraNet.Core/Web/WebViews.cs:55`.
- **Reproduction:** mutation on a scratch copy, which removes `response.ContentLength = buffer.WrittenSpan.Length;`. `BrowserContractM10`, `BladeWebDirectivesM10`, `BrowserM9`: **137/137 pass**. The response falls back to chunked encoding and nothing notices.
- **Actual vs expected:** decision 25 and the remarks promise a `Content-Length`. The code is right (`WrittenSpan.Length` is bytes, so it is correct for multi-byte UTF-8), but no test locks it.
- **Fix:** assert `response.Content.Headers.ContentLength == body bytes` in `WebView_ReadsTheSessionToken…`, with a non-ASCII page larger than 16 KiB (above the initial buffer size).
- **Verdict:** CONFIRMED (the test gap).

### P2-6 (nit): `@csrf`, `@method` and `@vite` are accepted inside `<textarea>`, `<title>` and `<style>`

- **Where:** `BladeEmitter.cs:947` allows `HtmlContext.Text`, which the tracker also uses for RCDATA and `<style>`. The matrix rule `OnlyInText` allows it on purpose.
- **Reproduction:** `<textarea>@csrf</textarea><title>@vite('a.js')</title><style>@method('PUT')</style>` builds. It renders the `<input …>` and `<script …>` as the textarea's text, the title, and CSS text.
- **Actual vs expected:** this is harmless, but never what was meant. The spec says these directives write "elements", and here no element is created.
- **Fix:** LN109 when the tracker's raw-text end tag is set (`textarea`, `title`, `style`).
- **Verdict:** CONFIRMED.

### P2-7 (nit): `old('x')`, `route('x')` and `session('x')` with single quotes are a confusing C# error

- **Where:** the helpers are plain C#. `@error('f')` and `@method('PUT')` accept single quotes through `TrySplitName`.
- **Reproduction:** `<input value="{{ old('a') }}">` gives `CS1503 Argument 1: cannot convert from 'char' to 'string'`.
- **Actual vs expected:** every Blade form writes `old('email')`. Inside the same template, `@error('email')` is fine and `old('email')` is not. The spec's examples all use double quotes, but it never says single quotes fail for the helpers.
- **Fix:** add one sentence to the helper table, or have the semantic check rewrite CS1503 on a helper's first argument into an LN100 that says "use double quotes".
- **Verdict:** CONFIRMED.

### P2-8 (nit): stylesheet detection is case-sensitive

- **Where:** `src/LaraNet.Core/Web/Vite.cs:109-115`.
- **Reproduction:** an entry `resources/css/App.CSS` in dev mode becomes `<script type="module" src="/resources/css/App.CSS">`.
- **Expected:** `<link rel="stylesheet">`. Laravel's `isCssPath` uses a case-insensitive regex.
- **Fix:** `Path.GetExtension(query).ToLowerInvariant()`, or compare with `StringComparison.OrdinalIgnoreCase`.
- **Verdict:** CONFIRMED by code reading.

### P2-9 (nit, pre-existing in M9): `route()` does not escape dot segments

- **Where:** `src/LaraNet.Core/Web/UrlGenerator.cs:46`. `Uri.EscapeDataString("..")` is `..`.
- **Reproduction:** `route("posts.edit", ("post", ".."))` gives `/posts/../edit`, which the browser resolves to `/edit`. `/`, `?` and `#` are escaped (the harness confirms this through the fake environment, and the code through `EscapeDataString`), so a value cannot add a path segment or a query. It can only produce a dot segment.
- **Fix:** encode a whole-segment `.` or `..` as `%2E` / `%2E%2E`. The PoC's slugs are validated, so nothing is exploitable in the app. This is M9 code, reached through the new helper.
- **Verdict:** CONFIRMED by code reading.

### P2-10 (nit): the generator fuzzer does not know the phase 2 directives

- **Where:** the phase 1 review fuzzer (`Fuzz.cs` in the review scratchpad, not in the repository).
- **Detail:** both seeds still give 0 crashes and 0 unmapped errors, but the alphabet has no `@csrf`, `@method`, `@error`, `@auth`, `@can` or `@vite`, so the rerun says little about the phase 2 parser paths. If the implementer has a fuzzer, add them.
- **Verdict:** note.

## Checked and sound

### Security

- **CSRF:**
  - `@csrf` reads `request.Session().Token` at render time, inside the route's middleware. `Session.Token` is created with the session, so a new session's token is the one `StartSession` saves afterwards.
  - A `request.View` response is single-use (`Interlocked` guard in `RenderedPage`): caching it and serving it to a second request throws instead of leaking one session's token to another.
  - The token is HTML-encoded (`Writer.Write`). The matrix renders it with all 9 payloads.
  - A form without `@csrf` still fails closed: M9 answers 419 before the action. My mutation (no `@csrf` in the login view) failed BrowserM9 and BrowserContract tests.
  - The test browser sends no `X-CSRF-TOKEN`/`X-XSRF-TOKEN` header, so the token really comes from the parsed form.
- **`_method`:**
  - The emitter accepts only `PUT`/`PATCH`/`DELETE` (`@method('GET')` and `@method('POST')` are LN100) and writes a constant.
  - Spoofing itself is M9's and unchanged: `HttpKernel` checks `_method` only on a POST to a path with web routes, before routing. CSRF then runs inside the web group on the spoofed method, which is unsafe.
- **`old()`:**
  - It is encoded like `{{ }}`. The harness shows double-quoted, single-quoted, textarea and `@json` in a script all encoded with a hostile value, and the matrix covers 17 places.
  - M9's `FormBinding.OldInput` drops `_token`, `_method` and every key that contains `password`, so a password is never old input. The `field` component also blanks `type="password"`.
- **`session()`** reads the current request's session object only. No static or shared state exists in `WebViewEnvironment`. M9's interleaved-session isolation test passes with the views.
- **`route()`** values go through `Uri.EscapeDataString` (`/ ? # &` escaped), and the result is HTML-encoded at the echo. The dot-segment nit is P2-9.
- **`@vite` dev mode** writes same-origin, root-relative URLs (`/@vite/client`, `/<entry>`) and never uses the request's `Host`. The proxy's host and loopback checks (M9's fix) are unchanged.
- **500 page:**
  - `ErrorPage.For` replaces the message of every status of 500 and above with "Something went wrong on our side." in every environment. There is no environment switch.
  - `RenderWebErrors` passes `null` as the message for exceptions.
  - The PoC error view prints only `StatusCode`, `Title` and `Message`.
  - If the error view itself throws, the kernel's fixed JSON "Internal Server Error" is the fallback.
  - `WebView_RenderErrorsBecomeThe500Page_WithNoPartialOutput` checks that neither the partial page nor `NullReference` appears.

### Pooled-buffer response

- **Exception mid-render:** the buffer is disposed in `catch` and the exception reaches `RenderWebErrors`. No `Response` exists yet, so no 200 or partial body can be sent.
- **Written once:** `RenderedPage` writes once. `BodyWriter.WriteBytes` *copies* into the pipe's own memory, so returning the buffer before `FlushAsync` completes is safe: Kestrel never reads the pooled array.
- **No double return:** `PooledBufferWriter.Dispose` swaps in an empty array before returning, and a second call is a no-op.
- **Copies:** `Response.WithCookie`/`WithHeader` copy the same writer delegate, so the guard still covers them.
- **Large pages:** `Ensure` grows by doubling and returns the old array. Above `ArrayPool`'s largest bucket it allocates, which is correct.
- **Content length:** `Content-Length` is a byte count (P2-5 is only the missing test).
- **Concurrency:** the buffer and environment are per call.
- **Pool leak:** when a response is created but never written (a later middleware replaces it), the rented array is not returned. It is only garbage collected; there is no correctness impact.

### Session ordering

- The view renders inside the action, before `StartSession` saves, so a flash is read and then aged exactly once. BrowserContract checks "the flash lasts one request".
- Redirects render nothing.
- Error pages for 4xx are rendered by `RenderWebErrors` *after* the save, which is fine: the PoC error view reads no session, and the spec tells error views to stay off the layout.
- When a view throws, `StartSession` does not save. The flash then survives to the next page, which is reasonable since the user never saw it, and matches M9's behavior for any exception.

### Generator

- **LN109 for `@csrf`, `@method` and `@vite`:** every in-tag place, script and comment (matrix and my probes), apart from P2-6.
- **Reserved prop names:** `old`, `route`, `session`, `user` and `message` are rejected as props.
- **`@error` with a C# field:** `@error(string.Concat("f","x"))` and the `field` component's `@error(name)` work.
- **`@auth`, `@guest`, `@can`, `@cannot`:** correct with a fake signed-in user.
- **LN110:** has no false positives for constants from other files or constant interpolated strings (`$"{N.P}.index"`), and checks names inside section lambdas. A non-constant `.Name(n)` correctly turns the check off.
- **Debug vs Release are byte-identical.** I tested a template with `\r\n`, a tab, `"`, `\`, a literal `\n` and `A`, `é`, U+2028, U+2029, an emoji, NUL, DEL and a BOM in the middle of the text, in a page and a component slot. Both outputs compared equal with `cmp`.
- **Release has only UTF-8 literals:** 0 `GetBytes` calls in Release-generated code.
- **The hot-reload switch has no Release effect.** It keys on `OptimizationLevel.Debug`, so a Release build with `<Optimize>false</Optimize>` would get string literals: slower, same bytes.

### Tests

- **BrowserContractM10Tests really drives the DOM:**
  - Forms are submitted from their parsed `action`, `method`, inputs and textareas, hidden `_token`/`_method` included.
  - Links are followed by text.
  - Redirects are followed with the page as `Referer`.
  - Nothing is hard-coded except the field values a user would type.
- **My mutations:**
  1. No `@csrf` in the login view: many BrowserM9 and BrowserContract tests fail.
  2. `old()` ignores the flashed input: 4 fail, including `PublishingFlow_ThroughTheRenderedPages`.
  3. No `Content-Length`: 0 fail (P2-5).

### Accuracy

- **Decision record arithmetic:** 1118 (phase 1) + 240 = 1358. 410 matrix tests at phase 1 + 187 new = 597 = 35 × 17 + 2.
- **Binary size:** the AOT binary is 12,767,856 bytes, as recorded.
- **Dev loop:** reproduced on a scratch copy with `dotnet watch` (Debug). Startup took 5.0 s. Four successive template edits took 0.52, 0.21, 0.10 and 0.11 s, with no "assembly update failed". This matches `dev-loop.md` (0.11–0.46 s, startup 5.0 s). I did not re-time the C# edit or the rude-edit restart.
- **Fresh-developer evidence:** honestly labelled as an AI agent run of 1.4 min. Its file list matches `fresh-dev/app/`. Its README complaint is fixed: "no view engine yet" no longer appears outside the decision record's quote.
- **Docs:** the spec documents the reserved local names. It does not mention nested `@error` (P2-1) or single quotes in helpers (P2-7). The editor table was not re-checked by hand; it is stated as verified for VS Code and Rider only.

## Reruns

| Check | Result |
|---|---|
| Release build | 0 warnings, 0 errors |
| Release suite (`dotnet test LaraNet.PoC.sln -c Release`) | **1358/1358 passed** (Postgres tests on the existing `laranet-pg`) |
| Native AOT proof | publish with no warnings; binary 12,767,856 bytes; prints `OK: … a web view with @csrf, @method, route(), old(), @error and @auth (419 without a token) …`, exit 0 |
| Fuzz seeds 1 and 7, 3000 iterations each | 0 crashes, 0 unmapped (4 and 2 mapped CS0246, unchanged since phase 1) |
| Concurrency probe (`shared`) | wrong=0, exceptions=0, for a shared instance and new instances |
| Dev loop (`dotnet watch`, template edits) | 5.0 s startup; 0.52 / 0.21 / 0.10 / 0.11 s per edit |

## Verification 1

14 December 2026 (task_cbd91689b9e8). I checked the fixes listed under "## Phase 2 review" in the decision record.

- I reran my reproductions with the in-memory generator harness, rebuilt against the current generator. The previous binary had failed to rebuild, because the probe project was compiling a case's `Models.cs`; I fixed the probe's glob.
- I reran my mutations on an rsync copy in the scratchpad.

I edited nothing in the worktree except this section.

**Result: PASS.** All 10 findings are verified fixed and my three mutations are now all killed. The `[ThreadStatic]` design held under a 40,000-render interleaving probe. There are two new nits and no new minor, major or critical findings.

### Findings

| Finding | Verdict | Evidence |
|---|---|---|
| P2-1 | **VERIFIED** | Each of these now compiles and renders: `@foreach (var user in Model)`, `var session`, `var route`, `@forelse (var old ...)`, `@for (var session = 0; ...)`, a lambda `user => ...`, and a loop inside a section. Nested `@error('a')…@error('b'){{ message }}@enderror…@enderror` renders `ERR a <i>ERR b</i>`. `message` is also correct through a layout's `@error` around `@yield`, a section's own `@error`, a component's `@error` around `{{ Slot }}` and the slot inside it. The output was `[L:b Y:(A:a <w>W:w S:slot:a W2:w</w> A2:a) L2:b] [out:]`, so each scope sees its own message, the outer one is restored, and `message` is empty outside every block. |
| P2-2 | **VERIFIED** | `@vite` in a section yielded into `data-x="…"` now throws `InvalidOperationException: @vite writes <script> and <link> elements, but this content is being written inside an attribute value …`. |
| P2-3 | **VERIFIED** | `RouteNaming.Name(r, "via.static")` is now counted, so there is no LN110. The method-group form turns the check off instead of giving a false error. **In PoC.App** (a scratch copy), `route("login.stor")` in `login.blade.html` fails the Release build with `error LN110 … Named routes: home, login, login.store, logout, posts.create, …`, so the switch-off heuristic does not disable the check for an ordinary app. I read `ReferencesMayNameRoutes`. It skips `LaraNet.Core` and `LaraNet.Data`, and switches off only for a referenced assembly that references `LaraNet.Core` and exposes a public type or method touching `LaraNet.Core.Routing` or `LaraNet.Core.Hosting`. A library can only get its routes mapped through such a surface (`IRouteDefinition`, `Map(IRouter)`, `RouteRegistry`), so it errs toward switching off, never toward a false error. |
| P2-4 | **VERIFIED** | Through a recursive partial (`partials.tree` that `@include`s itself) that reads `old("x")`, `Views_Page.Render(int)` is `CS0619 … reads the request through 'partials.tree'`. Without the read, the same recursion builds and renders (`3 > 2 > 1 > 0`): the walk has a `seen` set, so cycles end. The dialect has no dynamic component names (`<x-name>` is literal), so the reference graph is complete. For a false positive, see V1-N1. |
| P2-5 | **VERIFIED** | My mutation (no `response.ContentLength = …`) now fails `WebView_ReadsTheSessionToken_TheSessionUser_AndNamedRoutes`. |
| P2-6 | **VERIFIED** | `<textarea>@csrf</textarea><title>@vite('a.js')</title><style>@method('PUT')</style>` gives three LN109s at the right columns: "… not inside <textarea>, whose content is text …". |
| P2-7 | **VERIFIED** | `old('email')` and `route('home')` give "Too many characters in character literal. C# strings take double quotes, as in old("email")…". `session('s')` gives "'s' is a character: C# strings take double quotes …". All are LN100 at the template. |
| P2-8 | **VERIFIED** (code and test) | `OrdinalIgnoreCase` on the extension. `Vite_EmitsManifestTagsInProductionAndProxiedTagsInDevelopment` covers `App.CSS` and `x.Scss?inline`. |
| P2-9 | **VERIFIED** | `UrlGenerator.cs`: only a path value that *is* exactly `.` or `..` throws. Slugs with dots (`v1.2`, `a..b`, `...`, `.hidden`) pass unchanged, and `%2E` is itself escaped to `%252E`. Query-string values are untouched. |
| P2-10 | **VERIFIED** | `LARANET_FUZZ_ITERATIONS=3000` (the test reads it, with 150 by default): `BladeFuzzM10Tests` seeds 1 and 7 pass (15 s and 9 s). My own fuzzer, seeds 1 and 7 with 3000 iterations each: 0 crashes, 0 unmapped. |

### My mutations

| Mutation | Before | Now |
|---|---|---|
| A: no `@csrf` in the login view | killed | **killed** (BrowserM9 CSRF and cookie tests, among others) |
| B: `old()` ignores the flashed input | killed | **killed**: 4 tests, including `PublishingFlow_ThroughTheRenderedPages` |
| C: no `Content-Length` | **survived** | **killed**: `WebView_ReadsTheSessionToken_TheSessionUser_AndNamedRoutes` |

### The `[ThreadStatic]` context (P2-1 design)

- **No thread switch inside a render.** `ExecuteCore` is synchronous, and template code cannot `await`. A model member that blocks on async work (`Task.Run(async … await Task.Yield() …).Result`) resumes the template on the same thread, so the helpers see the right context.
- **Restored on throw.** `Execute` restores the previous context in a `finally`, so a render that throws leaves its thread's context as it found it (null at the top level). Error pages render through a new `request.View` → `Execute`, so they get their own context.
- **Concurrency probe.** 40,000 renders, `Parallel.For` with 64 workers, each with its own environment that tags every value (old input, session, CSRF token, error) with its render id. Each page has:
  - a nested render of another view with a different environment, which throws and is caught inside the outer model member on every eleventh id;
  - a component whose slot throws on every seventh id;
  - a nested `@error`, a section, a blocking async model member, and helpers called again after the nested render.

  Result: **ok=34,285, thrown=5,715, wrong=0**. No output ever contained another render's id. Helpers called after a caught nested-render exception still read the outer render.
- **Helpers on another thread fail closed.** A helper called inside a PLINQ lambda in a template runs on worker threads and throws "Template helpers such as old() and route() work only while a template renders", in all 34,285 samples. It never reads another render's context: a thread's context is non-null only while that thread is inside `Execute`, and a thread inside a synchronous render does not run other work.
- **Webprobe `shared` concurrency:** wrong=0, exceptions=0.

### New findings

#### V1-N1 (nit): the request-use scan matches helper names inside string literals and comments

- **Where:** `src/LaraNet.Generators/Views/BladeModels.cs:301`. `RequestUse.HelperCall` is a regex over the expression text.
- **Reproduction:**
  - template `<p>{{ "Use the route(name) helper" }} {{ Model /* session( */ }}</p>`;
  - app code `Views_Page.Render()`;
  - result: `CS0619 'Views_Page.Render(int)' is obsolete: 'The view 'page' reads the request …'`, although the view reads nothing.
- **Impact:** a false build error with a misleading message. Workarounds: `ViewRenderer.ToResponse(new Views_Page(...))`, or `Render(request)`. It needs a helper name followed by `(` inside a literal or a comment, so it is rare.
- **Fix:** scan with Roslyn tokens (skip string, char and comment tokens) instead of a regex. Or reuse the semantic check's symbol binding, which already finds `Template.route` invocations for LN110.
- **Verdict:** CONFIRMED.

#### V1-N2 (nit): a component rendered inside the caller's `@error` block sees the caller's `message`

- **Where:** `ViewContext.ErrorMessage` is per render, not per template. `Template.message` reads it from whatever component is executing.
- **Reproduction:**
  - component `c`: `<span>[{{ message }}]</span>`, with no `@error` of its own;
  - page: `@error('a')<x-c />@enderror`;
  - output: `<span>[ERR a]</span>`.
- **Impact:**
  - `Template.message`'s summary says "Empty elsewhere", and in Blade a component cannot see the parent's `$message`.
  - It is the same request's own validation error, so nothing crosses users. It only makes a component's output depend on where it is placed.
  - An `@include` inherits it, which matches Blade.
- **Fix:** the component call saves `ErrorMessage`, sets it to null for the component's `Execute`, and restores it afterwards. A slot still sets its own scope when it runs, as now.
- **Verdict:** CONFIRMED.

### Reruns

| Check | Result |
|---|---|
| Release build | 0 warnings, 0 errors |
| Release suite | **1410/1410 passed** |
| Native AOT proof | publish with no warnings; 12,767,856 bytes; `OK: … a web view with @csrf, @method, route(), old(), @error and @auth (419 without a token) …`, exit 0 |
| My fuzzer, seeds 1 and 7, 3000 iterations each | 0 crashes, 0 unmapped (4 and 2 mapped CS0246, unchanged) |
| `BladeFuzzM10Tests` with `LARANET_FUZZ_ITERATIONS=3000` | seeds 1 and 7 pass |
| Concurrency: webprobe `shared` and the `[ThreadStatic]` probe | wrong=0 for both |

**Overall: PASS.** P2-1 to P2-10 are VERIFIED. New: V1-N1 (nit) and V1-N2 (nit). Nothing is new at minor, major or critical.
