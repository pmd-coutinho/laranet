# M10 · Blade-style server-rendered views

14 December 2026 · Phase 1 on `main` as `9b54743` (revised after an independent review: see [Review](#review)). Phase 2 on `main` as `da5d68a`. Benchmarked against Razor Pages on 15 December 2026.

**Status: Kept** ([benchmark against Razor Pages](#2026-12-15--benchmark-against-razor-pages)). Phase 1 built the dialect, the generator and the renderer. [Phase 2](#phase-2-browser-directives-and-the-publishing-apps-pages) added the browser directives on M9, the publishing app's pages and error pages as views, a browser contract test, the developer-loop timings, editor checks and a fresh-developer run. Against Razor Pages, the same pages meet the comparison rules on every workload, build errors point at the template, and the edit-to-refresh loop matches Razor's to within about 0.6 s.

## Question and scope

The owner chose a Blade-syntax dialect compiled to C# by LaraNet's source generator, with C# expressions. That choice is not reopened here. Phase 1 answers a narrower question: **can the dialect be compiled at build time into reflection-free, AOT-clean code that renders into the response pipe, with errors at the template's file, line and column?**

Pass criteria, from the M10 plan and the phase 1 task:

- A written dialect specification listing every supported directive and every Blade feature left out, with reasons.
- One generated class per template, each view with a typed model.
- Unknown directives, views, components and model members, and malformed syntax, fail the build with a LaraNet diagnostic at the template's file, line and column. Compile errors in C# expressions and runtime stack traces point at the template.
- An incremental generator, with caching tests like the existing ones.
- Rendering straight into the response `PipeWriter`, HTML-encoded by default, no reflection, trim- and AOT-clean, proven by a Native AOT publish that renders a layout, a component and a loop.
- Parser, directive, golden-output, escaping, diagnostic and caching tests. A zero-warning Release build with every test passing.
- No edits to the files M9 is changing (Response, Request, routing, the binding generator).

Benchmarks are out of scope for phase 1: the owner runs them all at the end. Nothing here measures throughput or allocations.

## What was built

| Part | Files |
|---|---|
| Dialect specification | [`docs/views/blade-dialect.md`](../guide/blade-dialect.md) |
| Runtime (`LaraNet.Core.Views`) | `src/LaraNet.Core/Views/`: `Template`, `ViewTemplate<TModel>`, `ComponentTemplate`, `ViewContext` (sections, stacks), `HtmlWriter` (encoding, helpers, `@json` for scripts and attributes), `HtmlContent`/`Slot`/`AttributeBag`/`AttributeValue`/`ClassEntry`, `Loop`/`LoopScope`/`LoopIterator<T>`, `ViewRenderer` (entry point), `PooledBufferWriter`, `BufferWriterExtensions` |
| Generator | `src/LaraNet.Generators/Views/`: `BladeViewGenerator` (pipeline, LN100–LN109), `BladeParser` (lexer and block builder), `HtmlContextTracker` (where in the HTML each echo is written), `BladeSyntax` (nodes, directive tables), `BladeEmitter` (C# with `#line`, expression checks), `BladeSemanticCheck` (LN104/LN108), `BladeModels`, `BladeSyntaxDump` (parser outline for tests and debugging) |
| MSBuild | `src/LaraNet.Core/buildTransitive/LaraNet.Core.targets` (new): passes `Views/**/*.blade.html` as `AdditionalFiles`, exposes `RootNamespace` and `LaraNetViewsRoot`, adds templates to `dotnet watch` |
| Tests | `tests/LaraNet.Tests/Blade*M10Tests.cs` (including `BladeReviewM10Tests.cs`, one regression test per review finding), `BladeGeneratorHarness.cs` (also compiles, loads and renders templates in memory), `BladeViewModels.cs`, templates in `tests/LaraNet.Tests/Views/`, golden files in `tests/LaraNet.Tests/Golden/` |
| AOT proof | `tests/LaraNet.Views.AotProof/` (not in the solution) |

### Shared files touched

Only four, each with a small additive change:

- `src/LaraNet.Core/LaraNet.Core.csproj`: two lines that pack the new `LaraNet.Core.targets`.
- `tests/LaraNet.Tests/LaraNet.Tests.csproj`: one `<Import>` of that targets file, so the test project compiles its templates as an application would.
- `src/LaraNet.Core/README.md`: a new section appended at the end.
- `ROADMAP.md`: one status paragraph inside the M10 section.

`Response.cs`, `Request.cs`, routing, `HttpKernel` and `RouteDispatcherGenerator` are unchanged. The view generator is a separate `IIncrementalGenerator` in its own folder. A view response is built with the existing `Response.Custom`.

## Results

| Check | Result |
|---|---|
| Release build of `LaraNet.PoC.sln` | 0 warnings, 0 errors |
| Test suite | **1118 passed of 1118** after rebasing onto M9 (424 outside M10, including M9's; 694 for views, of which 84 are the attribute-insertion matrix and 410 the output-context matrix) |
| View tests | Parser 14, diagnostics 26, rendering (golden) 11, escaping 13, generator caching 3, review regressions 44, re-review regressions 48 |
| Native AOT publish of the proof app | 0 trim/AOT warnings, with `TreatWarningsAsErrors` and `TrimmerSingleWarn=false` ([log](../evidence/m10-blade/aot-publish.log)). One 9,165,664-byte binary (8,945,104 bytes before the rebase; the difference is M9's code in `LaraNet.Core`). Re-run after the rebase onto M9. |
| Native AOT run | Renders a layout, a component, a loop, a stack and `@json` to a string and through LaraNet's kernel and Kestrel; both match the expected HTML; exit code 0 ([output](../evidence/m10-blade/aot-run.txt)) |

Commands, from `LaraNet.PoC` (`$OUT` is any scratch folder):

```sh
dotnet build LaraNet.PoC.sln -c Release -m:1
dotnet test LaraNet.PoC.sln -c Release -m:1
nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib --command \
  dotnet publish tests/LaraNet.Views.AotProof -c Release -r linux-x64 -p:TrimmerSingleWarn=false -o $OUT
$OUT/LaraNet.Views.AotProof     # prints OK and exits 0
```

`PublishAot` is set in the proof's project file, not on the command line: `-p:PublishAot=true` would also reach the `netstandard2.0` generator project and fail with `NETSDK1207`, as recorded in the [Native AOT decision](2026-12-14-native-aot.md).

### Errors at the template

The diagnostic tests check the exact file, line and column of every LaraNet diagnostic, LN100 to LN109, and of compiler errors in template expressions: an operator error (`CS0019`), a condition of the wrong type (`CS0029`), an `@include` or `@extends` model of the wrong type (`CS1503`), `@json` without metadata and a non-bag value between attributes (`CS0619`, with a message that gives the fix), and a name error in the middle of an expression (`CS0103`). The rendering tests check that a runtime exception from `{{ Model.Explode() }}` has a stack frame at `Views/features/throws.blade.html:line 4`.

### Defects found while building

1. **Kestrel returns an empty span from `GetSpan()`.** The first JIT run of the proof app over HTTP failed with a 500. Kestrel's response `PipeWriter` returns a zero-length span from `GetSpan()` without a size hint before the response has started. `BuffersExtensions.Write` asks for exactly that and throws. The unit tests had used `System.IO.Pipelines.Pipe` and `ArrayBufferWriter`, which never do this. The renderer now writes through `BufferWriterExtensions.WriteBytes`, which always passes a size hint, and a regression test renders through a writer that behaves like Kestrel. The JSON paths in `Response` were not affected: `Utf8JsonWriter` and `WriteTextDirectAsync` already pass size hints.
2. **Members added by other source generators.** The semantic check binds the generated classes without the output of other generators, so `EscapingJsonContext.Default` (from the JSON generator) was reported as an unknown member. LN104 is now skipped for members of `partial` types, and the compiler reports those errors instead, still at the template. A test covers it.
3. **Compiler errors inside an expression were one column to the left.** Found while fixing review nit n3. The `#line` span directive's offset was written as the 1-based column of the template code, but the compiler subtracts it as a 0-based one. Errors at the start of an expression were right, so the first tests missed it; `{{ 1 + nope }}` put `CS0103` on the space before `nope`. The offset is now the 0-based column, an existing test that had recorded the wrong column (`MembersOfPartialTypesAreLeftToTheCompiler`) was corrected, and `CompilerErrorsInsideAnExpressionMapToTheirExactColumn` checks errors in the middle of an echo and of an `@if` condition.

## Decisions

| # | Decision | Reason |
|---|---|---|
| 1 | **Extension `.blade.html`.** | Every editor highlights it as HTML with no setup. A Blade extension highlights it after one `files.associations` line. `.blade.php` would give Blade highlighting with no setup, but would mark C# templates as PHP for tools, linters and language statistics. Editor claims are from documentation and not verified on this machine, which has no Blade extension; phase 2 checks them. |
| 2 | **`@model(Type)` and `@use(Namespace)`**, LaraNet additions to Blade's syntax, in Blade's parenthesized form. A view without `@model` has an `object?` model. | Blade has untyped variables. A typed model is what makes member checks and IntelliSense-like errors possible. Parentheses keep the directive syntax uniform. |
| 3 | **Generated classes are `internal`, named `Views_Posts_Index`, in the project's root namespace**, with a static `Render(model, statusCode)`. | A Razor-style mangled name cannot collide with a model type. Nested names (`Views.Posts.Index`) read better but shadow model types: inside `Views.Posts`, a model named `Post` would resolve to a view class `Views.Posts.Post`. The root namespace lets models in it resolve without `@use`. A friendlier accessor can be added later without changing the classes. |
| 4 | **Components are templates under `Views/components/` with `@props` written as a C# parameter list.** Unmatched attributes go to an `AttributeBag`; named slots are declared as `Slot?` props. | It matches Blade's anonymous components and gives typed props, required-prop checks (LN105) and compiler-checked values. Class-based components are left out. |
| 5 | **Sections, slots and layouts render lazily, as delegates (lambdas in the generated method), straight into the output.** The first definition of a section wins; later ones are its `@parent`. A `@section` inside a loop, another section, a component, a slot or a push is LN106; inside `@if` it is allowed and can use the condition's variables. | No intermediate strings for layouts, sections or slots. Blade renders sections and slots into strings first. A lazy section in a loop or a nested section would render with the wrong state or too late, so those places are build errors instead of silent differences. A `@push` inside a section runs when the section renders, after pushes outside sections; the [specification](../guide/blade-dialect.md#sections) lists each difference from Blade. |
| 6 | **`@stack` is a placeholder.** From the first `@stack` on, the output is collected in pooled buffers instead of the response pipe, and the stacks and buffers are written to the pipe in order at the end. `@stack` inside `@push` is LN106. | Pushes made after a stack's position (a `@push` in the content section, with the `@stack` in `<head>`) are still included, including pushes that Blade would drop. |
| 7 | **Rendering is synchronous, into the response `PipeWriter`, with one flush at the end, so the page is buffered until it has fully rendered.** | Templates evaluate in-memory models, so there is nothing to await. Writes go into Kestrel's pooled memory with no intermediate string. Because nothing is sent before the flush, an exception in a template reaches Kestrel before any byte of the body: the client gets an empty 500, never a partial page or the exception text (tested over Kestrel). The cost is that the whole page sits in the pipe, without backpressure, until the end. An async renderer that flushes every few KiB is the option if pages get large; it would trade the clean 500 for an aborted connection after the first flush. |
| 8 | **The entry point is `ViewRenderer.ToResponse`, built on `Response.Custom`.** | No change to `Response`, which M9 is extending. Once M9's HTML response type lands, the generated `Render` can switch to it in one place. |
| 9 | **Encoding is LaraNet's own 5-character encoder, from UTF-16 straight to UTF-8.** Formatting uses the invariant culture; `bool` writes `true`/`false`. | It encodes exactly Blade's `htmlspecialchars` set and is easy to audit. `HtmlEncoder.Default` would also encode every non-ASCII character as an entity. Invariant formatting keeps output independent of the server's culture. |
| 10 | **`{!! !!}` is the only raw path.** `HtmlContent` has a `private protected` constructor; `Slot` and `AttributeBag` are its only subclasses. There is no `Html.Raw`. Every echo and directive argument must parse as one C# expression (or argument list, or loop header), with no `//` comment and no name starting with `__`. | Application code cannot mark a string as trusted HTML. Template code cannot close the generated call, run statements or name the generated writer (`__w`), so it cannot call `WriteRaw` itself. A test checks that only `{!! !!}` compiles to `WriteRaw`, and the review tests check that the escapes the reviewer found are build errors. |
| 11 | **`@json` needs a `JsonTypeInfo` except for strings, booleans and numbers, and its output depends on where it is written.** In a script element or text the JSON is written as is; in a quoted attribute value it is also HTML-encoded (`WriteJsonAttribute`); in an unquoted value or between attributes it is LN109. A generic overload marked `[Obsolete(error: true)]` turns a missing `JsonTypeInfo` into a build error with the fix. Output uses `JavaScriptEncoder.Default`. | Reflection-based JSON is not AOT-safe. The encoder escapes `<`, `>`, `&` and quotes *inside* strings, so the output cannot end a script element. The quotes that delimit JSON strings are literal, so plain JSON would end a double-quoted attribute (`x-data="{ name: @json(...) }"`); HTML-encoding them as `&quot;` keeps them inside, and the browser decodes them before Alpine or Vue reads the value. |
| 12 | **Diagnostics LN100–LN109**, not the next free numbers. LN109 (output in an unsafe HTML context) was added after the review. | M9 is adding to the route and binding generator in parallel and may take LN020 onward. A separate range avoids a clash when the branches merge. |
| 13 | **LN104 (unknown member) and LN108 (unknown model type) come from trial-binding the generated classes** against the compilation, without adding them. A template with any LaraNet error is emitted as a stub with the same public shape; when the `@model` text itself is not a C# type, the stub is untyped and invalid `@use` lines are left out. | Checking every member access by hand would miss loop variables, props and chains. The compiler already knows. The stub stops the compiler from repeating the error, and keeps the callers of that template compiling. The check re-runs on each C# edit; its result is compared by value, so the sources stay cached. |
| 14 | **`#line (start) - (end) offset "file"` span directives** (C# 10) around every piece of template C#, one statement per mapped line, `#line hidden` elsewhere. The offset is the 0-based column of the code in the generated line. | Diagnostics land on the exact column, also in the middle of an expression, and sequence points (and stack traces) on the template line. |
| 15 | **Pipeline: templates, signatures, generated source, semantic check, output.** | Editing a template's body re-generates only that template. A C# edit re-generates nothing. Changing a component's props re-checks its callers. The caching tests check all three. |
| 16 | **After a word character, a known directive still counts** (`</li>x@endforeach`), unless a `.` follows (`team@json.org`). Unknown names stay text. | Blade treats every `word@name` as text. That silently turned one-line templates such as `@endforeach@forelse` into text during testing. The rule keeps e-mail addresses as text. |
| 17 | **One newline after a directive is dropped**, as PHP does after `?>`; echoes keep theirs. Literal whitespace at the edges of a slot is trimmed at build time, as Blade trims slots. | Output matches Blade's whitespace for the same template. |
| 18 | **`loop` is a local of each render (a `LoopScope`), not state on the template instance.** `loop.Last` reads one item ahead; `loop.Count` and `loop.Remaining` need a collection. | A view instance holds only its model or props, so one instance, or a cached `Response`, can be rendered by many requests at once; the review measured corrupted output when `loop` lived on the instance. Slots and sections are lambdas, so they capture the `loop` of the template that wrote them. `Last` works for any sequence without materializing it; a lazy sequence is evaluated one item early. |
| 19 | **Unknown `@identifier` is an error**, except CSS at-rules, Tailwind directives and Alpine/Vue attributes (`@click=`). | The task asks for unknown directives to fail the build. Blade prints them as text, which hides typos such as `@endfroeach`. |
| 20 | **The AOT proof project is outside the solution.** | The normal build and test need no native toolchain, as before. |
| 21 | **The lexer follows the template's HTML** (`HtmlContextTracker`: the HTML standard's tag, attribute and comment states, raw-text elements, and a script's `type`) and records where each echo and directive is written. `{{ }}` in an unquoted attribute value is LN109; between attributes it compiles to `WriteAttributes`, which accepts only an `AttributeBag` (any other type is CS0619). Context crosses template boundaries by rule (decision 24). Each `@if` branch starts from the context before it and all branches must end in the same context; a loop body must end where it starts (LN109). A `<script>` whose type is not JavaScript, `module`, `importmap` or JSON is tracked as HTML. | Encoding cannot make an unquoted value safe: a space or `=` in the value adds attributes, and HTML has no entity that prevents it without changing every echo's output. A compiled template can refuse the context at build time at no run-time cost, which Blade cannot. Branches are tracked separately because only one of them runs; requiring the same end context keeps the context after the block known. Vue's `text/x-template` scripts hold markup that is later parsed as HTML, so treating them as JavaScript would let `@json` break out of an attribute in them. The tracker assumes encoded output does not change the HTML state; `{!! !!}` is trusted and not tracked. |
| 22 | **`AttributeBag` validates attribute names** when it is built or merged: empty names and names with whitespace, control characters, noncharacters or `" ' < > / =` throw `ArgumentException`. Component attribute names written in a template are checked at build time (LN100). | A bag is public and is written as HTML, so a name taken from data (CMS `data-*` attributes) could otherwise add attributes. Throwing is louder than skipping the attribute, which would hide the bad data. |
| 23 | **An `@extends` cycle is LN106** at each `@extends` in the cycle. `@include` recursion stays allowed. | A cycle compiled cleanly and crashed the process with a stack overflow on the first render. Layout chains are known at build time from the template signatures. Recursion through `@include` is how tree views are written and normally ends on a condition. |
| 24 | **Markup from another template keeps its own context check, and is only allowed where that is enough.** Section, push, component and slot bodies are tracked from text and must end in text, as must every template. `@yield`, `@show`, `@parent`, `@include` and `{{ Slot }}` inside a quoted attribute value render in a run-time attribute-value mode of `HtmlWriter`: the inserted template's literal text is HTML-encoded, `{{ }}` is encoded once as usual, `@json` is HTML-encoded, `{{ Attributes }}`, `@class` and `@style` throw, and only `{!! !!}` is written as is (the audit is in "Verification 2" below). The mode is ended in a `finally`, so an exception does not leave a reused `ViewContext` in it. A `@stack` reached inside the mode throws at render, and a `@push` inside it is captured in normal mode ("Verification 3" below). Between attributes or as an unquoted value they are LN109. `@stack` and component tags anywhere inside a tag are LN109. | Each template is compiled alone, so a section does not know where a layout will yield it. Tracking bodies from text and requiring them to end in text makes them safe wherever text is allowed; the attribute-value mode makes the one other common place, a quoted attribute (`<html lang="@yield('lang')">`, `x-data="@yield('alpine')"`), safe at the cost of one counter per render. Encoding the literal text too means the decoded attribute holds the section's markup as text, with each `{{ }}` value in it exactly once, which is what `title="{{ x }}"` gives when written directly. Rendering into a buffer and encoding it, the other design considered, would double-encode every `{{ }}` in the section (`Tom &amp;amp; Jerry`). Stacks are filled before their place is rendered, and components write tags, so neither has a safe meaning inside a tag. |

## Not done in phase 1

- Phase 2 directives and pages (listed in the status line). They are recognized and fail with LN101, which names the reason.
- `@once`, `@pushOnce` and the other left-out features in the [specification](../guide/blade-dialect.md#blade-features-left-out).
- Editor checks: highlighting and go-to-definition are unverified. No editor has go-to-definition from a template to C#.
- `dotnet watch` edit-to-refresh time: the targets file adds templates to `Watch`, but the loop was not timed (phase 2).
- No README in `LaraNet.PoC/README.md` mentions views yet: M9 is editing the same lines. The Core README has a new section at its end.
- Benchmarks against Razor Pages (owner runs all benchmarks at the end).

## What would change the decision

- If the edit-to-refresh loop under `dotnet watch` is much slower than Razor's (phase 2 measurement), consider a runtime-compiled development mode.
- If error positions turn out wrong in an IDE (Rider or VS Code with C# Dev Kit), revisit how diagnostics on additional files are surfaced.
- If pages are large enough that holding them in the pipe matters, add async rendering with periodic flushes (and accept an aborted connection, instead of a clean 500, for a failure after the first flush).
- If real templates need `@section` inside a loop or nested sections, render those sections eagerly into a pooled buffer, as Blade does, instead of rejecting them.
- If the semantic check makes builds slow on a large view set, cache it per template instead of binding all templates together.

## Next smallest experiment

Phase 2 is done: see below. Next: the reviewer reviews phase 2. Then the owner runs the page benchmark against Razor Pages (throughput, P99, allocations per page) with the other benchmarks.

## Phase 2: browser directives and the publishing app's pages

### What was built

| Part | Files |
|---|---|
| Runtime | `src/LaraNet.Core/Views/ViewEnvironment.cs` (new): what a view may read from the request (CSRF token, old input, errors, session values, user, policies, routes, Vite tags); `ViewEnvironment.None` without a request. `ViewContext` takes an environment and writes `@csrf` and `@vite`. `src/LaraNet.Core/Web/WebViews.cs` (new): `request.View(template, status)`, `WebViewEnvironment` over M9, `AddViewUser<TUser>()` for `@can`, and `ErrorPage` for error views. |
| Generator | `BladeSyntax`/`BladeParser`: `@csrf`, `@method`, `@error`/`@enderror`, `@auth`/`@endauth`, `@guest`/`@endguest`, `@can`/`@endcan`, `@cannot`/`@endcannot`, `@vite`. `BladeEmitter`: their code; the helpers `old()`, `route()`, `session()`, `user<T>()`; `Render(request, model, status)` on every view; string literals in Debug builds. `BladeSemanticCheck`: LN110 for unknown route names. `BladeModels`: the helper names are reserved as props. |
| M9 files touched | `Web/Vite.cs` (CSS entries, defect 1 below), `Web/Html.cs` (`DefaultHtmlErrorPages.Title` and `Detail` made `internal` for `ErrorPage`). No other M9 file changed. |
| Publishing app | `src/PoC.App/Views/`: `layouts/app`; components `field`, `textarea` and `flash`; pages `home`, `auth/login`, `uploads/create`, `uploads/show`, `posts/index`, `posts/create`, `posts/edit`; and `errors/error`. `App/Http/Views/ViewModels.cs` replaces `Pages.cs`, with the view models and `ViewErrorPages`. The controllers return `Views_….Render(request, model)`. `AppServiceProvider` adds `AddViewUser<AuthenticatedAuthor>()` and replaces `IHtmlErrorPages`. The csproj imports `LaraNet.Core.targets`. |
| Tests | `BladeWebDirectivesM10Tests` (84 after the review), `BrowserContractM10Tests` (1), `BladeHotReloadM10Tests` (1), `BladeFuzzM10Tests` (2 seeds); 12 new constructs in the output-context matrix (204 cells). |
| AOT proof | A web route that renders a view with `@csrf`, `@method`, `route()`, `old()`, `@error` and `@auth` through `request.View`, and a POST without a token that must get 419. |
| Docs | The [dialect specification](../guide/blade-dialect.md): rendering with the request, error pages, the development loop, the verified editor table, "Forms, sessions and the signed-in user", LN110 and the left-out table. Also the Core README's views section and the PoC README. |

The routes, behaviour and security properties of M9's pages did not change. All M9 browser tests pass unchanged against the views: 24 in `BrowserM9Tests`, 5 in `BrowserM9DatabaseTests` and 56 unit tests. The markup they read is the same: `span.user[data-user-id]`, `p.flash[role=status]`, `p.error[data-field]`, the `<li>Title by Author</li>` rows and the `N | Title` error headings.

### Decisions

| # | Decision | Reason |
|---|---|---|
| 25 | **`Render(request, model)` renders the view at once, inside the route's middleware, into a pooled buffer.** The response writes the buffer to the pipe with a `Content-Length` when the kernel sends it, then returns the buffer to the pool, so it is written once. `request.View(template)` is the same for any template. `Render(model)` without a request still renders into the pipe at write time, and a view that reads the request does not offer it (decision 34). | The kernel writes a response after `StartSession` has saved the session. A view rendered then would read the session too late: a flash value would already be gone, and a new CSRF token would not be saved. An exception in the template must also reach `RenderWebErrors` to become the 500 page, which only happens inside the pipeline. M9's HTML response and error pages are reused: there is no second response path. The page is buffered either way, so the cost is one copy into the pipe; the buffer comes from the pool, so no page-sized array is allocated per request. |
| 26 | **`ViewEnvironment` is an abstract class in `LaraNet.Core.Views`, implemented over M9 by `WebViewEnvironment` in `LaraNet.Core.Web`.** Without a request (`ViewEnvironment.None`), `old()` returns the fallback, `session()`, `@error` and `user<T>()` find nothing, `@auth` and `@can` are false, and `@csrf`, `route()` and `@vite` throw with the fix. | The renderer stays independent of HTTP. Tests and the output-context matrix use a fake environment that returns the attack payload as every value. A page rendered without a request fails loudly where a value would otherwise be silently missing, such as a form without its CSRF field. |
| 27 | **`old`, `route`, `session`, `user<T>` and `message` are `protected static` members of `Template`, the generated classes' base class** (changed in the phase 2 review, P2-1; they were local functions of `ExecuteCore`). They read the render's `ViewContext`, which `Template.Execute` keeps in a `[ThreadStatic]` field for the duration of the synchronous render and restores after it, so a nested template call reads its own. `message` reads the current `@error` message, which each `@error` sets and restores, and which a section or slot written inside the block sets again when it runs. A template local of the same name hides the member, as in any C# method. A prop with one of these names is still LN100. | Laravel's helpers keep their names and call shape, `old("title", Model.Title)`, and stay typed C#: no globals, no reflection. As local functions they took the names from the template: `@foreach (var user in ...)` and a nested `@error` did not compile, with an error in the generated file. Members take no name from the template. Props stay reserved because a prop is a property of the same generated class: a prop `old` would hide the helper `old` in the whole template (CS0108), which is the silent change of meaning this rule exists to prevent. |
| 28 | **`@csrf`, `@method` and `@vite` are allowed only in text (LN109 elsewhere).** `@method` accepts `PUT`, `PATCH` or `DELETE`. | They write elements. In an attribute or a script, the element's markup would become part of the value, or code. A form cannot send `GET` with `_method`, and a POST needs no spoofing. |
| 29 | **`@can` runs through `IViewAuthorizer`, registered by `services.AddViewUser<TUser>()`.** | M9's session user is an `object`, and `IAuthorizer.Authorize<TUser, TResource>` needs the user's type at compile time. Registering the type once gives `@can` the same policies as `[Can]`, without reflection. Without the registration, `@can` throws and names the fix. |
| 30 | **LN110 checks `route("literal")` against the constant names given to routes in the project's own code.** Every call that binds to `RouteNaming.Name` or `ScopedRouter.Name` counts, whatever its syntax (extension, static `RouteNaming.Name(r, "x")`, named arguments, `?.`); the name is the argument of the parameter `name`. Nothing is checked when the project names no route, when a name is not a constant or `Name` is used as a method group, or when a referenced assembly other than LaraNet.Core and LaraNet.Data may map routes (its public API takes or returns a `LaraNet.Core.Routing` or `LaraNet.Core.Hosting` type, or implements a routing interface). | The roadmap asks for an unknown route name to fail the build. A false LN110 would block a correct build, while a missed one still throws at render, so every doubt turns the check off. Names are known at build time only when they are literals in this compilation, and another project's routes are not in it (P2-3). The check is by name, not by registration: a name mapped only with a database still counts. `dotnet_diagnostic.LN110.severity = none` turns it off. |
| 31 | **Debug builds write the template's text as string literals; Release keeps UTF-8 literals.** | With UTF-8 literals, hot reload applied the first template edit and refused the second. After that, `dotnet watch` reported every change as applied while the app served the old page (defect 2). String literals are what Razor emits, and hot reload applies their edits. Debug pays a UTF-8 encode per literal per render; published (Release) apps do not. |
| 32 | **Error pages are a view behind M9's `IHtmlErrorPages`, with an `ErrorPage` model, outside the app layout.** For a 500, `ErrorPage.For` keeps M9's rule: the message is always the generic one. | The 404 for an unmatched URL is rendered outside the web group, without a session or user, and a 500 must still render when the layout is what failed. |
| 33 | **`@vite` takes quoted entries, as arguments or as Laravel's array.** | `@vite(['resources/css/app.css', 'resources/js/app.js'])` is how Laravel apps write it. |
| 34 | **A view that reads the request, itself or through its layout, partials and components, marks its request-less `Render(model)` `[Obsolete(..., error: true)]`** (phase 2 review, P2-4). Each template's signature records whether it uses `@csrf`, `@vite`, `@error`, `@auth`, `@guest`, `@can`, `@cannot` or calls `old`, `route`, `session` or `user`, and the templates it renders; the emitter follows them. | `Render(model)` renders when the kernel writes the response, after `RenderWebErrors`, so a request directive there failed on the first request without the HTML 500 page. The two overloads differ by one argument, so the mistake has to be a build error. Rendering `Render(model)` eagerly would also have reached the 500 page, but the page would still be wrong on every request: a build error is earlier. `ViewRenderer.RenderToString` stays for tests. A helper call is found by its text, so the error can be too strict (a local delegate named `old`), never too lenient for these names. |
| 35 | **`@csrf`, `@method` and `@vite` are LN109 in `<textarea>`, `<title>` and `<style>` too, and `@vite` throws when inserted into a quoted attribute** (phase 2 review, P2-6 and P2-2). | Those elements hold text, so the directive's element would not exist. In an attribute value the tags would be encoded into a useless value, or end the attribute if written raw; `@stack` already throws there. `@csrf` and `@method` inserted into an attribute are encoded like any inserted markup. |

### Defects found while building phase 2

1. **M9's `Vite.Tags` wrote a CSS entry as `<script type="module">`**, in dev-server mode and from the manifest. Laravel writes a `<link rel="stylesheet">`. Found by `WebView_ViteWritesDevServerTags_ThenManifestTags`. Fixed in `Vite.cs` with Laravel's list of stylesheet extensions.
2. **Hot reload stopped after one template edit.** See decision 31 and the [timings](../evidence/m10-blade/dev-loop.md). `BladeHotReloadM10Tests` checks both literal forms and that they render the same page.
3. **Two `@error` blocks in one scope did not compile** (CS0128), and `{{ message }}` after an `@error` gave CS0165 instead of "not defined". Found by `Error_ShowsTheFirstMessageAsMessage_AndOldInputWinsOverTheValue`. Each `@error` now has its own block.
4. **`@vite()` reported two errors for one mistake.** It now reports only the parser's "needs arguments".

### Browser contract test

`BrowserContractM10Tests.PublishingFlow_ThroughTheRenderedPages` runs the publishing app over Kestrel and PostgreSQL and parses every page with AngleSharp. It clicks links by their text. It submits forms from the DOM: their action, method, hidden `_token` and `_method`, and the current field values, with the current page as `Referer`. A view that loses a CSRF field, a method field, an old value or a link therefore breaks the test. The flow:

1. Home as a guest.
2. Sign in with a wrong password: the error under the field, the email kept, the password not.
3. Sign in: the welcome flash, the author in the layout, the sign-out form. The flash is gone on the next page.
4. Post list: 20 published rows, and the draft links.
5. Create with invalid fields: redirected back, one error per field, the old input, encoded, in the fields.
6. Create: the edit page with "Draft created." and a `PUT` form.
7. Save with an empty title: the error, and the submitted body shown instead of the stored one. Then save.
8. As another author: the 403 page for the edit page and for the replayed publish form, the 404 page for an unknown post and for an unknown URL.
9. Ada's form submitted with the other author's cookies: the 419 page.
10. Publish: the flash on the post list, the post among the published and gone from the drafts, and the 409 page for editing it again.
11. Sign out from the layout's form: the flash and the guest layout. The draft pages then redirect to sign-in.

Mutation check: with `@csrf` removed from the publish form, or `old()` removed from the field component, the test fails.

### Developer loop

[Timings](../evidence/m10-blade/dev-loop.md) under `dotnet watch` (Debug, warm, i9-14900HX), from saving the file to the first response with the change:

| Edit | Time | How |
|---|---|---|
| Template text | 0.11–0.46 s | hot reload |
| C# method body (a value in a controller) | 0.11 s | hot reload |
| New property on the view model, used in the template | 7.5–8.0 s | restart after a rude edit |
| Startup | 5.0 s | |

Before decision 31, the second template edit was never applied (see defect 2).

**Editor support** was checked on the development machine; the [specification's table](../guide/blade-dialect.md#editor-support) has the details:

- **VS Code with either common Blade extension:** Blade highlighting after the setting `"files.associations": { "*.blade.html": "blade" }`. This was verified by tokenizing the app's views with the extensions' own grammars. Every directive used, `{{ }}` and `{{-- --}}` get Blade scopes. C# generics and `:prop` values are not highlighted correctly.
- **Rider 2026.2:** HTML only. It has no Blade plugin.
- **Neovim:** the filetype setting works, but the parser was not installed.
- **Go-to-definition from a template to C#:** not feasible with these editors. Compiler errors and stack traces point at the template.

### Fresh developer

An AI agent with no prior context read only the Core README, the dialect specification and the publishing app's own code (not the generator, the framework source, the tests or the decision records). It worked in a copy of the repository. The task: add a "Report a problem" page at `/feedback`, a form with email, message and a category `<select>`, validated with errors and old input, and a flash on success; a new `<x-panel>` component with a title prop, slot and merged `class`; and a named-route link in the layout. [Log](../evidence/m10-blade/fresh-dev/FRESH-DEV-LOG.md), [code](../evidence/m10-blade/fresh-dev/app/).

| Measure | Result |
|---|---|
| Time to task complete | 1.4 min (21:26:55 to 21:28:17), mostly reading; first render at 0.6 min |
| Build errors | 0; the first build succeeded with no warnings |
| Code written | 66 lines in 4 new files (form request 25, controller 17, page 18, component 6), plus 2 route lines, 1 nav link and 1 CSS rule |
| Checks | All passed, and re-run independently: the page and component render; an invalid submit redirects back with the errors, the old input (encoded) and the chosen category selected; 419 without a token; a valid submit shows the flash once |

What it found unclear, with the change made after the run:

1. No example of a `<select>` that keeps old input; it guessed `@selected(old("category") == "bug")`, which was right. **Fixed:** the specification's form example now has a `<select>` and a checkbox.
2. That a failed validation never reaches the action was only in a code comment. **Fixed:** the specification says so next to the form example.
3. The Core README's "HTML responses and error pages" still said "LaraNet has no view engine yet (M10)". **Fixed**, with a link to rendering error pages as views.
4. Where to add routes so they work without a database, and that attribute routes are inert unless mapped. That is the app's and M9's routing, not views; not changed.
5. `@enderror` drops the newline after it, as documented (cosmetic).

### Results

| Check | Result |
|---|---|
| Release build of `LaraNet.PoC.sln` | 0 warnings, 0 errors |
| Test suite | **1415 passed of 1415** after the phase 2 review (1358 before it). The output-context matrix has 36 constructs × 17 places, in 614 tests. |
| Native AOT publish of the extended proof | 0 warnings with `TreatWarningsAsErrors` ([log](../evidence/m10-blade/aot-publish.log)), rerun after the phase 2 review. One 12,767,856-byte binary; it was 9,165,664 bytes before, and the difference is M9's web stack (sessions, data protection, CSRF), now linked because the proof uses a web route. |
| Native AOT run | The phase 1 checks, plus the web view and the 419 ([output](../evidence/m10-blade/aot-run.txt)); exit code 0 |

### Not done in phase 2

- The Razor Pages benchmark: done on 15 December 2026, [below](#2026-12-15--benchmark-against-razor-pages).
- `@canany`, named error bags and guards ([left out](../guide/blade-dialect.md#blade-features-left-out)).
- Go-to-definition from templates.
- Editors other than VS Code and Rider were not checked by hand.

## Review

An independent adversarial review of the phase 1 diff is in [`docs/evidence/m10-review/phase1-findings.md`](../evidence/m10-review/phase1-findings.md) (1 critical, 2 major, 8 minor, 3 nits, all reproduced). Every finding is fixed. Each fix has a regression test in `tests/LaraNet.Tests/BladeReviewM10Tests.cs` built from the reviewer's scenario. The phase 1 files are untracked, so there was no earlier build to run the tests against. Instead each fix was mutated out of the current code, and the tests were run again: every test that checks a fix failed. The tests that pass either way are positive checks of behavior that must not change: valid bag names, `@include` recursion, the documented push order, an error at the very start of an expression, and the new `WriteJsonAttribute` method called directly. m7 and n2 are also exceptions, explained below.

| Finding | Fix | Regression tests |
|---|---|---|
| **C1** (critical): `@json` in a double-quoted attribute breaks out of it | The lexer records the HTML context. In a quoted attribute value `@json` compiles to `WriteJsonAttribute`, which HTML-encodes the JSON; in a script or text it is written as is; in an unquoted value or between attributes it is LN109. Spec, `HtmlWriter` docs and decision 11 corrected. | `C1_JsonInQuotedAttributesIsHtmlEncodedAndInScriptsStaysPlain` (Alpine `x-data`, double- and single-quoted attributes, `<script>`, plus decoding the attribute back to the model), `C1_JsonWithMetadataInAnAttributeCannotCloseIt`, `C1_JsonOutsideAQuotedValueInsideATagIsABuildError` |
| **M1** (major): `{{ }}` in an unquoted attribute adds attributes | LN109 at build time ("quote the value"). Between attributes `{{ }}` accepts only an `AttributeBag` (CS0619 otherwise). Decision 21. | `M1_EchoInAnUnquotedAttributeValueIsABuildError` (3 cases), `M1_BetweenAttributesOnlyAnAttributeBagCompiles` |
| **M2** (major): `AttributeBag` names from data inject attributes | Names validated in the constructor and in `Merge`; template attribute names checked at build time. Decision 22. | `M2_AttributeBagRejectsNamesThatCouldAddAttributes` (10 cases), `M2_ValidNamesStillWork`, `M2_AnInvalidComponentAttributeNameIsABuildError` |
| **m1**: `{{ }}` can close the generated call and call `WriteRaw` | Every echo and directive argument is parsed as one expression (argument list, loop header); `__` names are reserved, so template code cannot reach `__w`. Decision 10. | `m1_AnEchoThatClosesTheGeneratedCallIsABuildError`, `m1_TemplateCodeCannotReachTheGeneratedWriter` (lambda in `{{ }}`, lambda in `@if`, `__ctx`) |
| **m2**: a C# comment cascades into errors | The scanners skip `/* */`, so `}}` or `)` inside one does not end the echo; `//` is one LN100. | `m2_ALineCommentInAnExpressionIsOneDiagnostic`, `m2_ABlockCommentMayContainClosingBraces` |
| **m3**: a bad `@model` adds unmapped compiler errors | An invalid `@model` makes the stubs untyped; invalid `@use` lines are left out of the stub. Decision 13. | `m3_AnInvalidModelIsOneDiagnosticWithoutCompilerErrors` (3 cases), `m3_AnInvalidUseIsOneDiagnosticWithoutCompilerErrors` |
| **m4**: an `@extends` cycle overflows the stack at run time | `TemplateSignature` carries the layout name; a cycle is LN106. Decision 23. | `m4_AnExtendsCycleIsABuildError`, `m4_AViewThatExtendsItselfIsABuildError`, `m4_IncludeRecursionIsStillAllowed` |
| **m5**: sections cannot use enclosing variables, nested sections vanish, push order differs | Sections are lambdas (they capture `@if` variables); a section in a loop, section, component, slot or push is LN106; the push order difference is documented in the spec with its reason. Decision 5. | `m5_ASectionCanUseAVariableOfTheEnclosingIf`, `m5_ASectionInsideALoopIsABuildError`, `m5_ANestedSectionIsABuildError`, `m5_PushesInsideASectionRunWhenTheLayoutYieldsIt` |
| **m6**: `loop` on the template instance corrupts concurrent renders | `loop` is a `LoopScope` local of each render; `Template` keeps no render state. Decision 18. | `m6_OneViewInstanceRendersCorrectlyOnManyThreadsAtOnce` (one instance, 4,000 renders on 4 threads) |
| **m7**: the docs say the page streams, but it is buffered | Buffering kept, for the clean 500. Spec ("Stacks and buffering"), `Template`, `ViewContext` and `ViewRenderer` docs, the Core README and decisions 6 and 7 now say the page is sent after it has fully rendered. | `m7_AnExceptionMidRenderGivesAnEmpty500OverKestrel` (5,000 rows, then a throw, over Kestrel: empty 500). This pins behavior that was already correct, so it passes with or without the doc fix. |
| **m8**: `@{{ }}` and `{{-- --}}` not honored in component attributes | Handled in component attribute values as in template text. | `m8_EscapedEchoesAndCommentsWorkInComponentAttributes` |
| **n1**: `@stack` inside `@push` fails only at run time | LN106 when `@stack` is lexically inside `@push` or `@prepend`; the run-time check stays for `@include`. | `n1_StackInsidePushIsABuildError` |
| **n2**: `AttributeBag` allocates closures and lists | The constructor, `Merge`, `Only` and `Except` use plain loops over arrays sized up front, with no capturing lambdas and no `List` copies. | None: the change is an allocation improvement, and measuring allocations is a benchmark, which the owner runs at the end. The existing bag tests cover its behavior. |
| **n3**: a wrong `@class` entry gives a misleading CS9174 | A single list argument of `@class` or `@style` is cast to `ReadOnlySpan<ClassEntry>`, so the error is CS0029 on the wrong entry. | `n3_AWrongClassEntryIsReportedAsAConversionOnThatEntry` |
| Found while fixing n3 | `#line` offsets were one column off for errors inside an expression (defect 3 above). | `CompilerErrorsInsideAnExpressionMapToTheirExactColumn` (3 cases) |

### Re-review

The re-review (the "Verification" section of the same report) verified all 14 findings and the `#line` fix, and found four new problems. All four are fixed. The regression tests are in `tests/LaraNet.Tests/BladeReviewVerificationM10Tests.cs`. As before, each fix was mutated out of the code and the tests were run again: 38 of the 48 tests failed. The 10 that pass either way check behavior that must not change: plain JSON in a real comment and in JavaScript and JSON scripts, conditional attributes, a slot between attributes (already a compile error since M1), a section and slot body tracked as text, and a branch starting from the context before the `@if`.

| Finding | Fix | Regression tests |
|---|---|---|
| **N1** (major): `@yield`, `@include`, `@stack` and slots inside a tag or attribute bypass C1 and M1 | Bodies and templates are tracked from text and must end in text. Inside a quoted attribute, `@yield`, `@show`, `@parent`, `@include` and `{{ Slot }}` render in attribute-value mode (HTML-encoded `@json`; attribute helpers throw). Between attributes or unquoted they are LN109. `@stack` and component tags inside a tag are LN109. Decision 24, and the spec's "Markup from another template". | The reviewer's five rows: `N1_YieldInAQuotedAttributeEncodesTheSectionsJson`, `N1_IncludeInAQuotedAttributeEncodesThePartialsJson`, `N1_SlotInAQuotedAttributeEncodesTheCallersJson`, `N1_StackInAnAttributeIsABuildError`, `N1_YieldBetweenAttributesOrAsAnUnquotedValueIsABuildError`. Every construct in every tag context: `N1_InsertedMarkupInAQuotedAttributeIsEncoded` (7 cases: yield, show, include and slot, in double and single quotes), `N1_InsertedMarkupBetweenAttributesOrUnquotedIsABuildError` (13 cases: yield, include, stack, show, slot and component, between attributes, unquoted, and stack and component in quotes), `N1_ASlotBetweenAttributesDoesNotCompile`. Plus `N1_AnAttributeBagCannotBeWrittenIntoAnAttributeThroughASlot`, `N1_ABodyThatEndsInsideATagIsABuildError` (section, push, component), `N1_ATemplateThatEndsInsideATagIsABuildError` and `N1_SectionAndSlotBodiesAreTrackedAsText` |
| **N2** (minor): `<!-->`, `<!--->` and `--!>` | The tracker uses the HTML standard's comment start, comment end and comment end bang states. | `N2_AbruptlyClosedCommentsEndTheComment` (3 cases), `N2_JsonInsideARealCommentIsStillPlain` |
| **N3** (minor): `<script type="text/x-template">` treated as JavaScript | The reviewer's suggested fix: the content of a script whose `type` is not JavaScript, `module`, `importmap` or `speculationrules` is tracked as HTML. JSON data blocks (`application/json`, `application/ld+json`) stay raw text, as the browser treats them. | `N3_AScriptThatHoldsMarkupIsTrackedAsHtml` (3 cases), `N3_JavaScriptAndJsonScriptsKeepPlainJson` (4 cases) |
| **N4** (nit): branches tracked as one stream | Each branch starts from the context before the `@if`. Branches, including a missing `@else`, must end in the same context, and a loop body must end where it starts (LN109). | `N4_BranchesThatEndInDifferentContextsAreABuildError`, `N4_AnIfWithoutElseMustEndWhereItStarted`, `N4_ALoopBodyMustEndWhereItStarted`, `N4_EachBranchStartsFromTheContextBeforeTheIf`, `N4_ConditionalAttributesStillCompile` |

### Verification 2

The second re-review (the "Verification 2" section of the same report) verified N1–N4 and found one major problem and one nit. Both are fixed. The regression tests are in `tests/LaraNet.Tests/BladeReviewVerification2M10Tests.cs`. Each fix was mutated out and the tests were run again. With `WriteLiteral` writing as is in attribute-value mode, 6 of the 9 tests failed. With the `try`/`finally` replaced by a plain `EndAttributeValue()` call, the 2 V2-2 tests failed. `V2_1_PlainTextSectionsAreEncodedOnlyOnce` passes either way: it checks that the fix does not double-encode `{{ }}`.

| Finding | Fix | Regression tests |
|---|---|---|
| **V2-1** (major): literal markup inserted into a quoted attribute keeps its quotes (`<div data-tip="@yield('tip')">` with section `<b title="{{ Model }}">hi</b>`) | In attribute-value mode `WriteLiteral` HTML-encodes (`& < > " '`), so the inserted template's tags and quotes become text in the attribute. `WriteBooleanAttribute` now goes through `WriteLiteral`. Every write method was audited (table below): only `{!! !!}` bypasses the mode. `{{ }}` values are still encoded once, so after the browser decodes the attribute, the value is the section's markup as text with the data exactly as given. Spec: "Markup from another template", including the note that `{!! !!}` in such content is the developer's raw opt-in. | `V2_1_SectionMarkupWithDoubleQuotesStaysInsideTheAttribute`, `V2_1_SectionTextWithAnApostropheStaysInsideASingleQuotedAttribute`, `V2_1_AComponentInASlotStaysInsideTheAttribute`, `V2_1_IncludedMarkupWithAmpersandsIsEncodedOnceForTheAttribute` (also decodes the attribute), `V2_1_PlainTextSectionsAreEncodedOnlyOnce`, `V2_1_BooleanAttributesAndJsonInInsertedMarkupStayEncoded`, `V2_1_OnlyRawOutputBypassesTheAttributeEncoding` (calls every non-raw write method in the mode) |
| **V2-2** (nit): the attribute depth is not reset when an exception is thrown | Generated code wraps the insert in `try { ... } finally { __w.EndAttributeValue(); }`. `WriteAttributeValue` for a slot uses `try`/`finally` too. `EndAttributeValue` never goes below zero. | `V2_2_AnExceptionInsideAnAttributeDoesNotLeaveTheModeOn` (a throwing `@include` in an attribute, then `@json` and `@class` on the same `ViewContext`), `V2_2_AnExceptionFromASlotInsideAnAttributeDoesNotLeaveTheModeOn` |

#### `HtmlWriter` write methods

| Method | Compiled from | Normal mode | Attribute-value mode |
|---|---|---|---|
| `WriteLiteral` | template text, boolean attribute names | as is | HTML-encoded (`& < > " '`) |
| `Write(string)`, `Write<T>` (string, `IUtf8SpanFormattable`, other values via `Format`) | `{{ }}` | HTML-encoded | HTML-encoded (unchanged) |
| `Write(int)`, `Write(long)`, `Write(bool)` | `{{ }}` | digits, `-`, `true`/`false` | same: nothing to encode |
| `Write<T>` with a `Slot` | `{{ Slot }}` in text | renders the slot | renders the slot in the mode |
| `Write<T>` with an `AttributeBag` | `{{ Attributes }}` in text | names validated, values encoded and quoted | throws `InvalidOperationException` |
| `WriteAttributeValue` (all overloads) | `{{ }}` in a quoted attribute | as `Write`; a slot renders in the mode | as `Write` |
| `WriteAttributes(AttributeBag)` | `{{ Attributes }}` between attributes | as the bag | throws |
| `WriteAttributes<T>` | other values between attributes | compile error CS0619 | compile error CS0619 |
| `WriteClassAttribute`, `WriteStyleAttribute` | `@class`, `@style`, only between a tag's attributes (anywhere else LN109, V4-1) | `class="..."`, entries encoded | throws (reached only through inserted content) |
| `WriteBooleanAttribute` | `@checked` and the like, only between a tag's attributes (anywhere else LN109, V4-1) | the name, through `WriteLiteral` | the name, encoded |
| `WriteJson(string)`, `WriteJson<T>(T, JsonTypeInfo<T>)` | `@json` in a script or text | script-safe JSON | HTML-encoded JSON (`WriteJsonAttribute`) |
| `WriteJson(bool/int/long/double/decimal)` | `@json` | JSON literal | same: no `& < > " '` in it |
| `WriteJsonAttribute*` | `@json` in a quoted attribute | HTML-encoded JSON | HTML-encoded JSON |
| `WriteJson<T>(T)`, `WriteJsonAttribute<T>(T)` | `@json` without metadata | compile error | compile error |
| `WriteRaw`, `WriteRaw<T>` | `{!! !!}` | as is | **as is: the only bypass, the developer's opt-in** |
| `Format` | component attribute values | writes nothing | writes nothing |

The private helpers (`WriteEncodedUtf8`, `WriteEntity`, `WriteFormatted`, `WriteUtf8`, `WriteJsonCore`, `WriteJsonEncoded`) are only reached through the methods above; `WriteUtf8` writes as is only for `WriteRaw` and for the safe runs between entities in `Write(string)`.

### Verification 3

The third re-review (the "Verification 3" section of the same report) verified V2-1 and V2-2, and found that `ViewContext` writes stacks outside the `HtmlWriter` audit. This was the third round in which a new path into an attribute bypassed the encoding. So, besides the two fixes, every path by which bytes reach the response was audited (table below), and a property-style matrix now checks every insertion construct with a real HTML parser. The matrix found a third bypass that the review had not: `@parent` written directly inside an attribute (V3-3).

| Finding | Fix | Regression tests |
|---|---|---|
| **V3-1** (major): a `@stack` inside a section, partial or slot that is yielded, included or written into a quoted attribute is written by `Complete` as captured | The reviewer's suggested fix: `ViewContext.RenderStack` throws `InvalidOperationException` while the writer is in attribute-value mode. This matches LN109 for a `@stack` written directly in a tag. Encoding the stack in `Complete` was not chosen: a stack holds markup, which as attribute text is never what the author meant. | `V3_1_AStackInASectionYieldedIntoAnAttributeThrows`, `V3_1_AStackInAPartialIncludedIntoAnAttributeThrows`, `V3_1_AStackInASlotWrittenIntoAnAttributeThrows` (the slot path was not in the report), `V3_1_TheSameStackInTextStillRenders`. Matrix rows for `stack in a yielded section`, `stack in an included partial` and `stack in a slot`. |
| **V3-2** (minor): a `@push` inside attribute-mode content stores attribute-encoded markup | The reviewer's suggested fix: `BeginPush` saves the attribute depth with the capture and sets it to 0, and `EndPush` restores it. Pushed content is written where the stack is, which is always text. | `V3_2_APushInASectionYieldedIntoAnAttributeIsWrittenAsScript` (the reviewer's `s02`), `V3_2_APrependInAPartialIncludedIntoAnAttributeIsWrittenAsMarkup`, `V3_2_TheAttributeModeResumesAfterThePush`. Matrix: `APushInInsertedContentIsWrittenWhereTheStackIs` (3 styles × 7 payloads). |
| **V3-3** (major, found by the matrix): `@parent` written inside a tag (`<div title="@parent">`, `<div @parent>`, `class=@parent`) | The parser built the `@parent` node without the token's HTML context, so the emitter saw text: no attribute-value mode in a quoted attribute, and no LN109 between attributes or unquoted. The parser now copies the context onto every directive node, including those that write nothing (`@extends`, `@use`, `@break`, `@continue`), so no node is left with the default. | `V3_3_ParentInAQuotedAttributeIsEncoded`, `V3_3_ParentBetweenAttributesOrUnquotedIsABuildError`. Matrix rows for `parent in an attribute` (5 styles). |

Each fix was mutated out and the V3 and matrix tests were run again:

| Mutation | Tests that fail |
|---|---|
| no throw in `RenderStack` | 9 (3 V3-1 tests, 6 matrix rows) |
| no depth reset in `BeginPush` | 5 (3 V3-2 tests, 2 matrix rows) |
| `@parent` without its context | 6 (2 V3-3 tests, 4 matrix rows) |
| `WriteLiteral` not encoding in the mode (V2-1) | 24 matrix rows |
| `@json` not encoded in the mode (N1) | 11 matrix rows (the double-quoted ones: JSON quotes are `"`) |

#### Output paths

Every way bytes reach the response. A region is a quoted attribute value into which another template's markup is inserted (`@yield`, `@show`, `@parent`, `@include` or `{{ Slot }}` in a quoted attribute); the writer is in attribute-value mode inside it.

| Path | Can run inside a region? | What happens there |
|---|---|---|
| `HtmlWriter` write methods | yes | as in the method table under "Verification 2": encoded, or throws (`{{ Attributes }}`, `@class`, `@style`); only `{!! !!}` is raw. The runtime throw only covers a region opened by an insertion: written directly in an attribute value, the writer is not in the mode, so `@class`, `@style` and the boolean helpers are rejected at build time instead (LN109 anywhere but between attributes, V4-1) |
| Template text, `@verbatim` | yes | `WriteLiteral`: encoded |
| `@yield` default value, inline `@section('s', value)` | yes | `Write`: encoded once |
| `ViewContext.RenderSection` (`@yield`, `@show`), `RenderParentSection` (`@parent`) | yes | the section delegate writes through the same writer, so its output is encoded; nested inserts open nested regions (a depth counter) |
| `DefineSection` | yes | writes nothing; a section renders in the mode of the place it is yielded |
| `@include` and a layout (`@extends`, including the layout of an included view) | yes | `Template.Execute` on the same `ViewContext`: encoded |
| Component (`<x-name>`) | yes, inside inserted content (a component tag written directly in a tag is LN109) | `Execute` on the same context: its markup is encoded |
| `Slot` (`{{ Slot }}`) | yes | the slot's lambda writes through the writer in the mode it is rendered in: encoded |
| `AttributeBag.WriteTo` (`{{ Attributes }}`) | yes | throws `InvalidOperationException` |
| `ViewContext.RenderStack` (`@stack`) | yes, through inserted content (written directly in a tag: LN109) | **throws** (V3-1) |
| `ViewContext.BeginPush` / `EndPush` (`@push`, `@prepend`) | yes | captured with depth 0, so as text; the depth is restored at `@endpush` (V3-2). Written only where a `@stack` is, which is always text |
| `ViewContext.Complete`: buffered output after the first `@stack` | no: called after the outermost template, when every region has closed in a `finally` | copies buffers whose bytes were already encoded for their place when they were written |
| `ViewContext.Complete`: stack content | no | copies push captures, which are text, to stack places, which are text (LN109 and the V3-1 throw keep stacks out of attributes) |
| `Template.WriteToAsync`, `ViewRenderer.Render` / `RenderToString` | no: they create the context and call `Complete` | flush only |
| `{!! !!}` (`WriteRaw`) | yes | **raw: the developer's explicit opt-in**, documented in the spec |

Generated code only calls the `HtmlWriter` and `ViewContext` members above. `HtmlWriter.Target` and the writer's constructor are internal, and templates cannot run statements (`@php` is rejected), so application code cannot write to the response around them. At build time, the lexer records the HTML context of every echo, directive, section and component tag, and the parser now copies it onto every node (V3-3).

#### Attribute-insertion matrix

`tests/LaraNet.Tests/BladeAttributeMatrixM10Tests.cs` renders each insertion construct in each place with hostile payloads and parses the output with AngleSharp. AngleSharp is a test-only dependency (`AngleSharp` 1.11.1 in `LaraNet.Tests.csproj`). It was chosen because it implements the HTML standard's tokenizer and tree construction, as a browser does, is pure managed code, and is not referenced by any shipped project.

- **Constructs (16):**
  - `@yield`, `@show`, `@parent` (through `@show` in an attribute), `@parent` written in an attribute, and `@yield` through a layout chain;
  - `@include`, nested `@include`, `@include` of a view with its own layout, and `@include` in a yielded section;
  - a slot, a component in a slot, `@include` in a slot, and a component in a yielded section;
  - `@stack` in a yielded section, in an included partial, and in a slot.
- **Places (5):** a double-quoted attribute, a single-quoted attribute, text, an unquoted attribute value, and between attributes.
- **Payloads (7):** `x" onmouseover="alert(1)`, `x' onmouseover='alert(1)`, `a onmouseover=alert(1) b`, `"><img src=x onerror=alert(1)>`, `</script><script>alert(1)</script>`, `Tom & Jerry &amp; &lt;b&gt;`, and nested markup with its own quotes (`<b title="q'q" onclick='x'>n</b>`).
- **Inserted content:** literal markup with both quote styles, an apostrophe and an entity, with the model in a double-quoted attribute, a single-quoted attribute, text and `@json`.

The properties checked:

- **Quoted attribute:**
  - The outer element has exactly `id` and `data-x` and its own text.
  - The page has no other element, and no element has an `on*` attribute.
  - The decoded `data-x` equals the same content written inline in a page with `{!! !!}` for each value: the markup as text, with each value encoded exactly once.
  - The three `@stack` constructs must instead throw `InvalidOperationException`.
- **Text:** the output is byte-identical to the same content written inline. The parsed page has the content's own element with the payload as its attribute values and text, no `script`, `img` or injected element, and no `on*` attribute.
- **Unquoted or between attributes:** the build fails (LN109, or CS0619 for a slot between attributes).
- **Push:** a `@push` in a section yielded into each place is written at the stack exactly as in text, and the attribute gets only the section's own text.

The expected values are derived from inline renders, not written by hand, so a construct added to the list is checked without new expectations. Each (construct, place) pair is compiled once and rendered with every payload. In all, 48 rendered rows (336 renders), 32 build rows, 3 push rows (21 renders) and 1 coverage row: 84 tests, all passing. With any one of the fixes above mutated out, the matrix fails (table above).

### Verification 4

The fourth re-review (the "Verification 4" section of the same report) verified V3-1, V3-2 and V3-3, and found that `@class` and `@style` had no build-time context check. The insertion matrix did not catch it, because its axis was insertion constructs, and `@class` writes attribute syntax itself. So a second matrix now covers every output-producing directive and expression in every context the tracker distinguishes. It found one more defect (V4-2).

| Finding | Fix | Regression tests |
|---|---|---|
| **V4-1** (major): `@class` and `@style` written in an attribute value let data add attributes (`<div title="@class([Model])">`, `title=@class([Model])`) | `@class`, `@style`, `@checked`, `@selected`, `@disabled`, `@readonly` and `@required` are LN109 unless their context is `Tag` (between a tag's attributes). They write a whole attribute, so every other place is wrong: in an attribute value the data escapes, and in text, a script or a comment the output is never what was meant. The audit rows for `HtmlWriter` now say that the runtime throw covers only inserted content, and that direct placement is a build error. | `V4_1_ClassInAQuotedOrUnquotedAttributeValueIsABuildError` (the reviewer's scenario, with positions), `V4_1_StyleInAnAttributeValueIsABuildError`, `V4_1_BooleanAttributeDirectivesOutsideATagAreABuildError` (5 cases), `V4_1_ClassAndStyleInTextScriptOrCommentAreABuildError`, `V4_1_BetweenAttributesTheyStillRender`. 70 output-context matrix cells. |
| **V4-2** (minor, found by the matrix): a directive directly followed by `-->` was lexed as text (`<!--@if(x)...@endif-->`) | The rule that keeps `@name-` as text, for Alpine and Vue attributes such as `@custom-event`, no longer applies when the `-` starts `-->`. Before the fix the build failed with a misleading "`@if` is not closed". It failed safe, so this is not a security defect. | `V4_2_ADirectiveRightBeforeACommentEndIsStillADirective`, `V4_2_AlpineAndVueAttributesWithADashStayText`. Matrix cells `@show`, `@push at the hole` and `@prepend at the hole` in a comment. |

Mutation results:

| Mutation | Tests that fail |
|---|---|
| no LN109 rule for the attribute-writing directives (V4-1) | 78 of 876: 8 V4-1 tests and 70 output-context matrix cells (every non-`Tag` cell of the 7 directives) |
| the same, with the matrix told to expect encoded output for `@class` and `@style` everywhere | the parse-based structure check alone fails the double-quoted and unquoted cells (`x" onmouseover="alert(1)` adds attributes), so the property catches the breakout even without the rule |
| `-->` lexed as text again (V4-2) | 4: 1 V4-2 test and 3 matrix cells |
| `Write(string)` not encoding `'` | 38 matrix cells (single-quoted attributes, and every construct whose inserted markup has its own single quotes) |

#### Output-context matrix

`tests/LaraNet.Tests/BladeOutputContextMatrixM10Tests.cs` puts every output-producing directive and expression in every place, renders it with hostile payloads, and parses the page with AngleSharp.

- **Constructs (24):**
  - expressions: `{{ }}`, `{!! !!}` and `{{ Attributes }}`;
  - helpers: `@json`, `@class`, `@style`, `@checked`, `@selected`, `@disabled`, `@readonly`, `@required` and `@verbatim`;
  - components: a component tag and `{{ Slot }}`;
  - layouts: `@yield`, `@yield` with a default, `@section(name, value)`, `@show` and `@parent`;
  - inclusion and stacks: `@include`, `@stack`, `@stack` through `@include`, and `@push` and `@prepend` at the place.
- **Places (11):**
  - every context of `HtmlContextTracker`: text, double-quoted attribute, single-quoted attribute, unquoted value, between attributes, a JavaScript `<script>` and a comment;
  - the elements it tracks as text: `<style>`, `<textarea>`, `<title>` and a `text/x-template` script.
- **Payloads (9):** quotes of both kinds with `onmouseover=`, an unquoted `onmouseover=`, `"><img onerror>`, `</script><script>`, `--><img …><!--`, `</textarea></title></style><img …>`, `&` with entities, and nested markup with its own quotes.

Each of the 264 cells has one rule:
- **encoded:** with every payload, the parsed page has the same structure (elements, their attribute names, comments and text nodes, in order) as with a harmless payload, so data can only change values. Where the browser decodes the value (text, attribute values, `<textarea>`, `<title>`), the value is the payload, and `@json` parses back to it.
- **build error:** LN109 or a compile error.
- **throws:** at render, by design (`{{ Attributes }}` and a `@stack` reached in an attribute value).
- **raw:** `{!! !!}`, the documented opt-in.

The rules in brief:
- `{{ }}`, `@json` and the insertions are encoded everywhere except unquoted and between attributes, where they are build errors.
- The seven attribute-writing directives are valid only between attributes.
- `@stack` and component tags are build errors inside a tag.

`EveryDirectiveHasARule` reads the parser's directive table (`BladeDirectives.Supported`) by reflection. Every directive must belong to a construct or to the list of directives that write no output of their own (control flow, loops, `@model`, `@props`, `@use`, `@stop`). So a directive added to the dialect fails the test until it is given a rule. `EveryContextOfTheTrackerHasAPlace` fails if the tracker gains a context. The cells: 150 encoded (each rendered with the 9 payloads and the harmless one), 99 build errors, 4 throwing and 11 raw. In all, 266 tests and 1,635 renders, all passing.

### Verification 5

The fifth re-review (the "Verification 5" section of the same report) gave a **PASS**. It verified V4-1 and V4-2 and judged both matrices complete against the tracker's model. It found one minor gap in that model (V5-1) and two nits. All three are fixed.

| Finding | Fix | Regression tests |
|---|---|---|
| **V5-1** (minor): `title`, `style`, `script` and `textarea` inside `<svg>`/`<math>` were tracked as raw text, but in foreign content they hold markup. `<svg><style><rect class={{ Model }}>` built without LN109, and `@json` in an attribute inside `<svg><title>` was written as plain JSON. | `HtmlContextTracker` follows the HTML standard's foreign-content rules. It keeps the elements open since the outermost `<svg>` or `<math>` (immutable, so snapshots share them). Raw text is entered only in the HTML namespace. The tracker handles integration points (SVG `foreignObject`/`desc`/`title`; MathML `mi`/`mo`/`mn`/`ms`/`mtext`, and `annotation-xml` with an HTML `encoding`), the breakout start tags (`<p>`, `<div>`, `<span>`, `<font>` with color/face/size, …) and `</br>`/`</p>`, self-closing tags (`<svg/>`), and `<svg>` inside MathML. A template or body that ends inside `<svg>`/`<math>` is LN109, and so are branches that end with different foreign elements open (the snapshot key includes them). | `V5_1_MarkupInsideForeignTitleStyleOrScriptIsTrackedAsMarkup` (the reviewer's three scenarios, plus MathML), `V5_1_JsonInAnAttributeInsideSvgTitleIsEncoded` (the fourth, parsed), `V5_1_TextInAnSvgTitleIsEncoded`, `V5_1_HtmlRulesReturnWhereTheStandardSaysSo` (foreignObject, breakout, `<svg/>`, after `</svg>`), `V5_1_ATemplateThatEndsInsideSvgIsABuildError`, `V5_1_BranchesThatEndInDifferentNamespacesAreABuildError`. Output-context matrix: 6 new places. |
| **Nit:** build-error cells passed on LN109 *or any* compile error | Each build-error cell now asserts its one expected diagnostic, with nothing else: only LN109 from the generator and no compile error, or for `{{ }}` and `{{ Slot }}` between attributes only CS0619 (`WriteAttributes<T>` is obsolete-as-error). This applies to both matrices. | `EveryOutputIsEncodedRejectedOrDocumentedRaw` (all build-error cells), `InsertedMarkupInAnUnquotedValueOrBetweenAttributesDoesNotBuild` |
| **Nit:** the spec did not name event-handler attributes and the other inherent limits | New spec section "What HTML encoding cannot do", with guidance for each limit: `<script>` content, `on*` attributes, URL attributes with `javascript:`, `srcdoc`, CSS (`style`, `@style`, `url()`), and attributes that a script parses as HTML. Blade has the same limits. | documentation |

**Output-context matrix, extended.** There are 6 foreign-content places: `<svg><title><a data-x="…">`, `<svg><style><rect data-x="…">`, `<svg><script><a data-x=…>`, `<math><style><mi data-x='…'>`, `<svg><foreignObject><style>…` and `<math><mtext>…`. The hole is put in an attribute of an element *inside* the foreign title, style or script, because only there does reading them as raw text change the context. Each place follows the rules of the HTML place it is equivalent to (double-quoted, unquoted, single-quoted, `<style>`, text). The matrix now has 24 constructs × 17 places = 408 cells, in 410 tests.

**Mutation.** With foreign content not recognized (`InForeignContent` always false), 37 tests fail: the 5 V5-1 tests that depend on it and 32 matrix cells in the SVG title, style and script places and the MathML style place.

## Phase 2 review

An independent review of the phase 2 diff is in [`docs/evidence/m10-review/phase2-findings.md`](../evidence/m10-review/phase2-findings.md): no critical or major findings, 4 minor and 6 nits. All ten are fixed. Each fix has a test that fails without it: the fix was mutated out, or the test exercises a case that did not build or behaved differently before (noted per row).

| Finding | Fix | Tests |
|---|---|---|
| **P2-1** (minor): the helpers were local functions, so `@foreach (var user/old/route/session ...)` and a nested `@error` did not compile, with the error in the `.g.cs` | The helpers and `message` are members of `Template` (decision 27). `@error` declares a numbered local, sets `ViewContext.ErrorMessage` and restores the outer one after the block; a section or slot body inside the block sets it again when it runs. No name is reserved beyond the props, which must stay reserved (decision 27). | `HelperNames_CanBeTemplateLocals_WhichShadowTheHelper` (5 names), `HelperNames_CanBeLocalsOfAnErrorBlockOrASection`, `Error_Nests_AndEachBlockSeesItsOwnMessage`, `Error_ASlotOrSectionInsideTheBlock_SeesTheBlocksMessage`, `Message_IsEmptyOutsideAnErrorBlock`, `ACSharpErrorNearAHelper_IsReportedAtTheTemplate` (LN104 and a mapped CS0029 at `page.blade.html`). The first three did not compile with local functions. |
| **P2-2** (minor): `@vite` inserted into a quoted attribute wrote raw tags into it | `ViewContext.WriteVite` throws `InvalidOperationException` in attribute-value mode, as `@stack` does (decision 35). | Output-context matrix construct `@vite through @yield` (17 cells: throws in quoted attributes, LN109 between attributes or unquoted). With the throw removed, 5 cells fail. |
| **P2-3** (minor): LN110 missed `RouteNaming.Name(r, "x")` and reported false errors for routes named in another project | Names are taken from every call that binds to `RouteNaming.Name`/`ScopedRouter.Name`, through the parameter `name`. The check is off when a name or call is not a constant call, or a referenced assembly may map routes (decision 30). The local `route` is now found as the member `Template.route`. | `RouteNames_AreFoundWhateverTheCallSyntax` (static form, named arguments in both orders, `?.`), `RouteNames_AreNotCheckedWhenANameIsNotAConstantCall` (method group, computed name), `RouteNames_AreNotCheckedWhenAReferencedAssemblyMayMapRoutes` (a compiled library with `Map(IRouter)`; a library without routing surface keeps the check). The test harness no longer references the PoC app, and the LN110 tests use `RunWithoutTestTypes`, without the test assembly, because both map routes and would turn the check off. In PoC.App, `route("login.stor")` is still LN110. |
| **P2-4** (minor): `Render(model)` on a web route bypassed the HTML 500 page | Build time: a view that reads the request marks its request-less `Render` obsolete-as-error, with a message that names the view that reads it and says to use `Render(request, ...)` (decision 34). | `RenderWithoutTheRequest_IsACompileError_ForAViewThatReadsIt` (7 cases: in the view, through a layout, a partial, a component, `route ( ... )`, `user<T>()`, `@error`), `RenderWithoutTheRequest_StaysForAViewThatDoesNotReadIt` (2 cases). |
| **P2-5** (nit): `Content-Length` never asserted | Test only. | `WebView_ReadsTheSessionToken_TheSessionUser_AndNamedRoutes` renders a 3,000-row page with `é€😀` (over 16 KiB) and asserts no chunked encoding and `Content-Length` = body bytes. With `response.ContentLength = ...` removed, it fails. |
| **P2-6** (nit): `@csrf`, `@method`, `@vite` accepted in `<textarea>`, `<title>`, `<style>` | The parser records the raw-text element a directive is in; an element-writing directive there is LN109 (decision 35). | `ElementWritingDirectives_OnlyGoInText` (4 new cases, including upper-case `<TEXTAREA>`), `ElementWritingDirectives_InsideSvgTitle_AreText`; the matrix's `OnlyInText` rule now expects LN109 in the style, textarea and title places. |
| **P2-7** (nit): `old('email')` gave a bare C# error | LN100 at the quote: "C# strings take double quotes, as in old("email"); single quotes hold one character", for a multi-character literal anywhere (CS1012) and for a one-character literal passed to `old`, `route` or `session`. Blade's single quotes stay valid in directive names. Spec updated. | `HelperArguments_InSingleQuotes_AreABuildErrorThatSaysToUseDoubleQuotes` (4 cases, with columns). |
| **P2-8** (nit): CSS detection in `Vite.Tags` was case-sensitive | Extensions compared with `OrdinalIgnoreCase`. | `Vite_EmitsManifestTagsInProductionAndProxiedTagsInDevelopment`: `App.CSS` and `x.Scss?inline` are `<link>` tags. |
| **P2-9** (nit): a `.` or `..` route value became a dot segment | `UrlGenerator.Route` throws `ArgumentException` for a path parameter that is `.` or `..`. Encoding was not enough: URL parsers treat `%2E` and `%2E%2E` as dot segments too. In the query string the value is kept. | `UrlGenerator_FillsTemplatesEncodesValuesAndAppendsTheRest`: `..` and `.` throw, `... ` and `?q=..` are kept. |
| **P2-10** (nit): the review fuzzer did not know the phase 2 directives | The fuzzer was in the review scratchpad, so a fuzzer is now in the repository: `BladeFuzzM10Tests`, with the phase 2 directives and helpers, raw-text elements, single-quoted helper calls and helper-named locals in its alphabet, against a fixed layout, partial and component. It checks for generator exceptions, hangs (10 s) and compiler errors outside the templates. | Seeds 1 and 7: 150 pages each in the suite; with `LARANET_FUZZ_ITERATIONS=3000`, 3,000 each: 0 crashes, 0 hangs, 0 errors outside the templates. |
| **V1-N1** (nit, verification 1): the request-use scan matched helper names in strings and comments, so `{{ "the route(name) helper" }}` removed a view's `Render(model)` | The scan reads the C# tokens (`SyntaxFactory.ParseTokens`): strings, characters and comments are skipped, and an interpolated string is parsed as an expression and searched for helper invocations. A member access such as `x.route(` is not a helper call. | `RenderWithoutTheRequest_StaysForAViewThatDoesNotReadIt` (2 new cases: helper names in regular, verbatim and interpolated strings, a character, comments and a component attribute), `RenderWithoutTheRequest_IsACompileError_ForAViewThatReadsIt` (2 new cases: a call inside `$"..."` and `$@"..."`). With the regex put back, the 2 new cases fail. |
| **V1-N2** (nit, verification 1): a component inside the caller's `@error` saw the caller's `message` | `Template.Execute` clears `ErrorMessage` for a `ComponentTemplate` and restores it afterwards. Each component call captures the caller's message, and its slots set it while they run, so slot content shows the message of the `@error` it was written in, inside or outside the component's own `@error`, as in Blade. Spec updated. | `Error_AComponentDoesNotSeeTheCallersMessage_ButItsSlotDoes` (a component with no `@error`, a slot inside and outside the component's `@error`). With the clear removed, it fails. |

| Check after the fixes | Result |
|---|---|
| Release build of `LaraNet.PoC.sln` (`--no-incremental`) | 0 warnings, 0 errors |
| Test suite | 1415 passed of 1415 |
| Native AOT proof | published with 0 warnings ([log](../evidence/m10-blade/aot-publish.log)); 12,767,856 bytes; exit 0 ([output](../evidence/m10-blade/aot-run.txt)) |
| `git diff --check` | clean |

## 2026-12-15 · Benchmark against Razor Pages

Evidence: [README](../evidence/m10-bench/README.md) (hosts, intentional differences, protocol, reproduction), [summary](../evidence/m10-bench/summary.md), the 12 run logs, the [build-error locations](../evidence/m10-bench/build-errors.md) and the [dev-loop timings](../evidence/m10-bench/dev-loop/).

**Pass criteria, set before the run.** These come from the [M10 keep rule](../history/milestones-m0-m10.md#m10--blade-style-server-rendered-views) and the [comparison rules](../../ROADMAP.md#comparison-rules):

- a median paired throughput of at least 90% of Razor Pages;
- a median paired P99 of at most 1.10×;
- the same SQL;
- zero errors;
- allocations within the rules.

The rule's two Revise triggers are build-time errors that point at generated C# instead of the template, and an edit-to-refresh loop much slower than Razor's. The browser contract, escaping, CSRF and fresh-developer parts were met in phase 2.

**Method.** [`benchmarks/RazorPages.Baseline`](../../benchmarks/RazorPages.Baseline/) renders the same pages from the same `PoC.Data` queries, using ASP.NET Core's own mechanisms:

- precompiled Razor, with `_Layout` and partials for the components;
- cookie authentication, antiforgery and cookie TempData;
- `UseHttpMethodOverride` and status code pages;
- `IAuthorizationService` for the draft policy.

Before any load, every run compared each page on both hosts after normalizing CSRF tokens, whitespace and character references. They were identical in all 12 runs, and the byte-level differences are listed in the README. The load runner gained `--suite pages`: 8 workloads, 32 workers, pool 32, 5 s of warmup and 10 s of measurement. There were 12 interleaved runs, alternately starting with either host, each with a fresh schema and seed. Every run started at a 1-minute load of at most 2 (1.56–1.96). All 12 runs completed with zero errors and exact SQL counts.

### Results: LaraNet Blade / Razor Pages

Median over 12 paired runs, with the range in brackets. The forward runs start with LaraNet and the reversed runs with Razor.

| Workload | Throughput | Forward / reversed | P99 ratio | Req/s Razor → Blade | B/request Razor → Blade | SQL |
|---|---:|---:|---:|---:|---:|---:|
| Post list, 10 posts | 116.8% (112.8–121.0%) | 117.2% / 116.6% | 0.839× (0.791–0.887×) | 20,590 → 24,075 | 68,297 → 53,648 | 2 |
| Post list, 100 posts | 108.7% (98.1–109.9%) | 109.3% / 106.8% | 0.925× (0.884–1.086×) | 20,144 → 21,812 | 104,256 → 89,578 | 2 |
| Encoding-heavy list, 100 posts | 107.6% (86.5–134.1%) | 122.2% / 90.0% | 0.909× (0.692–1.174×) | 16,515 → 17,682 | 149,794 → 102,458 | 2 |
| Edit form | 129.6% (111.3–150.9%) | 147.9% / 112.6% | 0.762× (0.639–0.934×) | 36,761 → 47,434 | 55,432 → 30,507 | 1 |
| Edit form, errors + old input | 133.4% (105.5–170.1%) | 155.9% / 120.2% | 0.742× (0.579–0.955×) | 35,101 → 46,711 | 59,298 → 34,535¹ | 1 |
| Home page | 132.6% (127.7–141.5%) | 135.0% / 132.1% | 0.817× (0.771–0.852×) | 86,747 → 116,586 | 26,752 → 14,912 | 0 |
| 404 error page (missing draft) | 115.8% (96.3–137.2%) | 130.0% / 102.2% | 0.826× (0.683–0.989×) | 43,354 → 49,806 | 40,101 → 27,081¹ | 1 |
| Form cycle (GET + PUT + redirect GET), per cycle | 101.6% (92.3–105.8%) | 103.7% / 100.0% | 0.919× (0.806–1.111×) | 2,278 → 2,261 cycles/s | 175,984 → 112,896¹ | 4 |

¹ Some pairs are left out of the B/request column only, where the GC snapshot went backwards during a Gen2 collection (the M9 artifact; the [summary](../evidence/m10-bench/summary.md) lists them). The cycle keeps 4 pairs, the 404 page 5 and the errors form 9. Within the kept pairs, allocation varies by under 1%.

**Throughput and P99.** Every workload meets the thresholds, and LaraNet is ahead on all of them except the form cycle. The cycle is bound by the PostgreSQL commit of its UPDATE (about 11 ms of command time per cycle on both hosts), so it is a tie. The median P99 is lower than Razor's everywhere.

**Order effect.** The first host in a run is 10–20% faster on workloads 3, 4, 5 and 7, whichever host it is, probably because the CPU heats up through the first host's two minutes. The *position-matched* ratios compare each host when first with the other when first, and the same for second. They give 104.8% for the encoding-heavy list (108.1% first, 101.7% second), 129.4% for the edit form and 115.4% for the 404 page, close to the paired medians.

The encoding-heavy list is the one workload whose forward and reversed medians point in different directions (122.2% and 90.0%). Under the comparison rules it is reported as **parity**, not as a lead. Its position-matched lead is 2–8%. That is LaraNet's smallest lead: each of its 100 rows has 16 characters to escape, so the encoder dominates on both hosts.

**Allocations.** LaraNet allocates less on every page: 12–47 KB less per page request (63 KB per form cycle), 14–45% less. It does so although it re-encrypts the session cookie and `XSRF-TOKEN` on every response, which Razor does not do on a page view. The largest saving is on the encoding-heavy page: 47 KB per request, because Blade encodes straight into the response buffer.

**SQL** is identical on every workload: 2, 1, 0 or 4 commands, exact in every run.

**Regressions.** None was found in LaraNet, so no fix commit was needed.

### Build-error location

[build-errors.md](../evidence/m10-bench/build-errors.md): the same three mistakes in each engine, built in Debug.

| Mistake | Blade | Razor Pages |
|---|---|---|
| Misspelt model member (`post.Titel`) | Build error LN104 at `index.blade.html(9,13)` | Build error CS1061 at `Index.cshtml(10,11)` |
| Misspelt component or partial (`<x-feild>`, `Html.PartialAsync("_Feild")`) | Build error LN103 at `home.blade.html(5,2)`: "Unknown component `<x-feild>`… would be components/feild.blade.html" | Builds. At run time the page is a 500: `InvalidOperationException: The partial view '_Feild' was not found` |
| Misspelt route or page name (`route("uploads.creat")`, `Url.Page("/Upload")`) | Build error LN110 at `home.blade.html(5,22)`, listing the named routes | Builds. The page renders 200 with `<a>Upload a file</a>`: no `href`, and no error anywhere |

Both engines report C# mistakes at the template's file and line. Blade also reports component and route names at build time, where Razor fails at run time or not at all.

### Edit-to-refresh loop

The [M10 protocol](../evidence/m10-blade/dev-loop.md) was applied to both engines with the same home page model and the same edits. The runs were under `dotnet watch`, in Debug, with no database, two runs each, alternating, after the load runs ([logs](../evidence/m10-bench/dev-loop/)). Times are from saving the file to the first response with the change.

| Edit | Blade | Razor Pages | How (both) |
|---|---|---|---|
| Startup (build and run) | 6.15 s, 6.05 s | 5.48 s, 5.42 s | |
| Template text (3 edits) | 0.52, 0.21, 0.11 s; 0.52, 0.16, 0.11 s | 0.49, 0.13, 0.13 s; 0.48, 0.13, 0.07 s | hot reload |
| C# value in the controller or page model (3 edits) | 0.21, 0.11, 0.16 s; 0.21, 0.11, 0.11 s | 0.12, 0.14, 0.07 s; 0.17, 0.12, 0.14 s | hot reload |
| New property on the view model, used in the template (2 edits) | 8.03, 7.51 s; 7.98, 7.56 s | 7.30, 7.04 s; 7.35, 7.04 s | rude edit, restart |

Razor is slightly faster: startup by about 0.6 s, a hot-reloaded edit by 0–0.1 s, and a restart by about 0.5 s (7%). The difference is the larger PoC.App and its generators. The loop has the same shape and is not much slower.

### Verdict: **Keep**

The criteria were met:

- The pages meet the comparison rules against Razor Pages: throughput 101.6–133.4% at the median, P99 0.74–0.93×, less allocation, the same SQL and zero errors. The encoding-heavy list is parity under the order rule, and the form cycle is a database-bound tie.
- Build errors point at the template, and they catch two kinds of mistake that Razor does not catch at build time.
- The edit-to-refresh loop matches Razor's to within about 0.6 s.

The browser contract, escaping and CSRF tests and the fresh-developer run passed in phase 2.

**Caveats.** There is one machine, and the runner shares its CPUs with the hosts; the order effect above comes from that. LaraNet's per-response cookie re-encryption is included in its numbers. The Razor baseline uses post/redirect/get with TempData for failed forms, to match LaraNet's contract; a Razor app that re-renders on POST would do different work.
