# M10 phase 1 · Independent adversarial review

14 December 2026 · Reviewed: the uncommitted diff in the `m10-blade` worktree (branch `pmd-coutinho/m10-blade`, base `5e348cb`), including untracked files. Scope: the "M10 · Blade-style server-rendered views" section of `ROADMAP.md`, `docs/views/blade-dialect.md` and `docs/decisions/2026-12-14-m10-blade-views.md`. Phase 2 items are out of scope.

**Totals: 1 critical, 2 major, 8 minor, 3 nits.** Every finding below was reproduced (CONFIRMED). Reasoning that could not be backed by a run was dropped.

## How the findings were reproduced

- The Release build of `LaraNet.PoC.sln` has 0 warnings. **405 of 405 tests pass**, 67 of them Blade tests.
- **Probe harness.** A throwaway console app outside the repository (in the session scratchpad) runs `BladeViewGenerator` in memory over probe templates, as `BladeGeneratorHarness` does. It compiles the result with Roslyn, loads it and renders with `ViewRenderer.RenderToString`. It prints generator diagnostics as `GEN`, compiler errors as `CSC` (with the mapped file, line and column), and the rendered output.
- **Web probe.** A throwaway ASP.NET Core app imports `LaraNet.Core.targets` and uses the in-repo generator as an analyzer, as an application would. It ran three checks:
  - the HTTP behavior when a template throws partway through a render, with curl against Kestrel on 127.0.0.1;
  - allocations per render, from `GC.GetAllocatedBytesForCurrentThread` over 20,000 renders into a reused `ArrayBufferWriter`;
  - concurrent rendering, with `Parallel.For` at 4 threads.
- **Fuzz.** 3,000 random templates were built from directives, braces, quotes, component tags, comment markers, `\r\n`, U+2028, a lone surrogate and NUL. Each run checked for a generator exception, compiler errors outside the template, and compiler errors on top of a LaraNet diagnostic.

No load benchmark was run.

---

## Critical

### C1. `@json` inside a double-quoted attribute breaks out of the attribute (XSS), although the docs say it is safe there

- **Severity:** critical
- **Where:**
  - `src/LaraNet.Core/Views/HtmlWriter.cs:172-174`, `:190-198`: `WriteJson` writes raw JSON; its XML doc says "safe inside a script element or a quoted attribute".
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:563-565`: `@json` is emitted the same way in every context.
  - Docs: `docs/views/blade-dialect.md:194` and decision #11 (`docs/decisions/2026-12-14-m10-blade-views.md:90`).
- **Scenario.** The Alpine.js pattern `x-data="{ ... @json(...) }"` is exactly the Vue/Alpine use the dialect targets, and it is injectable. `JavaScriptEncoder.Default` escapes `"` inside the string, but a JSON string's own delimiters are literal `"`, which close a double-quoted attribute. Spaces and `=` are not escaped, so the attacker writes new attributes.

  ```blade
  @model(string)
  <div x-data="{ name: @json(Model) }">x</div>
  <div data-name="@json(Model)">y</div>
  ```

  With the model `"a onmouseover=alert(document.domain) b"`, the output is:

  ```html
  <div x-data="{ name: "a onmouseover=alert(document.domain) b" }">x</div>
  <div data-name=""a onmouseover=alert(document.domain) b"">y</div>
  ```

  `onmouseover` becomes a real attribute. The same happens with `@json(value, Ctx.Default.Type)` for any object, since `{"k":"v"}` contains bare `"`. Only single-quoted attributes are safe, because `'` is written as `'`.
- **Expected:** either output that cannot leave a quoted attribute, or a build error.
- **Fix:**
  - The lexer can already tell when it is inside a `<tag ...>` (the same information is needed for M1). Inside a tag, emit a `WriteJsonAttribute` that HTML-encodes the JSON, so `"` becomes `&quot;`. The browser decodes it before Alpine or Vue reads the value, so `x-data="{ name: &quot;a&quot; }"` works.
  - Otherwise, report an LN diagnostic for `@json` inside a double-quoted attribute.
  - In every case, correct the three docs that call it safe, and add an escaping test with the `x-data` template above.
- **Verdict:** CONFIRMED (probe case `h01-jsonattr`).

---

## Major

### M1. `{{ }}` in an unquoted attribute value lets data add attributes

- **Severity:** major. The spec documents it as a limit "Blade has the same" (`docs/views/blade-dialect.md:61`), but the review bar is "safe for quoted and unquoted attributes", and nothing stops it at build time.
- **Where:**
  - `src/LaraNet.Core/Views/HtmlWriter.cs:43-58`: only `& < > " '` are encoded.
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:322-329`: the echo is emitted without its context.
- **Scenario:**

  ```blade
  @model(string)
  <div class={{ Model }}>x</div>
  ```

  With the model `"a onmouseover=alert(1)"`, the actual output is `<div class=a onmouseover=alert(1)>x</div>`. Whitespace, `=` and backtick need no quote to break out.
- **Fix:** the generator sees the text before each echo. When the text node ends with `=` (optionally followed by whitespace) inside an open tag, report an LN diagnostic ("quote the attribute value"). Templates are compiled, so this can be a build error at no runtime cost, which Blade cannot do. The alternative, encoding whitespace, `=` and backtick as entities in every `{{ }}`, is also safe but changes the output everywhere.
- **Verdict:** CONFIRMED (`b01-unquoted`).

### M2. `AttributeBag` writes attribute names unchecked, so a dynamic name injects attributes

- **Severity:** major
- **Where:** `src/LaraNet.Core/Views/HtmlContent.cs:63-77` (the public constructor) and `:156-174` (`WriteTo` calls `writer.Write(name)`, which only entity-encodes `& < > " '`). `Merge`, `Only` and `Except` pass names through the same way.
- **Scenario:** `AttributeBag` is public and is written raw by `{{ }}` as `HtmlContent`. A view model that builds a bag from data, for example CMS-supplied `data-*` attributes, injects attributes:

  ```blade
  @model(LaraNet.Core.Views.AttributeBag)
  <div {{ Model }}>x</div>
  ```

  With the model `new AttributeBag(("data-x onmouseover=alert(1) data-y", "v"))`, the actual output is `<div data-x onmouseover=alert(1) data-y="v">x</div>`. The values are encoded correctly; only the names are the problem. Template-written component attributes are safe, because their names are literal in the template.
- **Fix:** validate names in the constructor and in `Merge`. Reject (throw) any name that is empty or contains whitespace, a control character, `"`, `'`, `>`, `/`, `=` or `<`, following the HTML attribute-name grammar. Alternatively, skip invalid names in `WriteTo`. Add a test.
- **Verdict:** CONFIRMED (`b02-bagname`).

---

## Minor

### m1. A `{{ }}` expression can close the generated call and run statements, giving raw output without `{!! !!}`

- **Where:**
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:328`: the expression text is pasted into `__w.Write(...);`.
  - `src/LaraNet.Generators/Views/BladeParser.cs:527-553`: `FindEchoEnd` balances `{}` but not `()`.
- **Scenario:**

  ```blade
  @model(string)
  <p>{{ 1); __w.WriteRaw(Model); __w.Write(2 }}</p>
  ```

  With the model `"<script>alert(1)</script>"`, the output is `<p>1<script>alert(1)</script>2</p>`. The same works in `@if (...)` and other directive arguments.
- **Why it matters:**
  - The spec and decision #10 say `{!! !!}` is the only raw path, and that "a test checks that only `{!! !!}` compiles to `WriteRaw`". A reviewer who greps templates for `{!!` misses this.
  - It also contradicts "templates do not run statements" (the reason `@php` is left out).
  - Template authors are trusted, so this is not an external attack. It is a hole in the auditing guarantee.
- **Fix:** parse each expression with `SyntaxFactory.ParseExpression`. Report LN100 when it has diagnostics or does not consume the whole text. This also catches m2. Parse directive arguments the same way, as `@foreach` and `@model` already are.
- **Verdict:** CONFIRMED (`b11-stmt`).

### m2. A C# comment in an expression produces a cascade of compiler errors, some in the generated file

- **Where:** `src/LaraNet.Generators/Views/BladeParser.cs:527-553` and `:555-571`: `FindEchoEnd` and `FindRawEchoEnd` skip strings but not comments.
- **Scenario A:** `<p>{{ Model // trailing comment }}</p>` gives `CS1003` at the template and `CS1026` at `Views_Page.g.cs(28,44)`, which is outside the template.
- **Scenario B:**

  ```blade
  <p>{{ Model /* a }} b */ }}</p>
  <p>{{ Model.Length }}</p>
  ```

  The echo ends at the `}}` inside the comment. The emitted `/*` then comments out the rest of the generated class, which gives **18 compiler errors**, several in `Views_Page.g.cs` and several at unrelated template lines.
- **Expected:** one LN100 at the comment, or correct handling.
- **Fix:** skip `//` and `/* */` in `FindEchoEnd`, `FindRawEchoEnd` and `FindClosing`, or report LN100 when an expression contains a comment. The m1 fix also covers it.
- **Verdict:** CONFIRMED (`b09-comment1`, `b10-comment2`).

### m3. An invalid `@model` gives LN100 plus a cascade of compiler errors in the generated file

- **Where:**
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:184` and `:189-192`: the stub still uses the invalid model text, in the base type, the constructor and `Render`.
  - The spec says otherwise at `docs/views/blade-dialect.md:198`: "the compiler does not add follow-on errors".
- **Scenario A:** `@model('a')` gives the expected LN100 at (1,8), plus 9 compiler errors, all at `Views_Page.g.cs` (CS1031, CS1001, CS0246, CS0103).
- **Scenario B:** `@model(int a = 1)` gives LN100 plus 14 compiler errors.
- **Fuzzing** found 13 more inputs of this kind, through `@model` and `@use`.
- **Fix:** when `@model` fails validation, build both stubs with `object?`, which is the untyped stub that already exists. Leave invalid `@use` lines out of the stub.
- **Verdict:** CONFIRMED (`f01-badmodel`, `f02-badmodel2`, fuzz seed 1).

### m4. An `@extends` cycle builds cleanly and crashes the process with a stack overflow on the first render

- **Where:**
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:139-146` and `:263-276`: there is no cycle check.
  - At runtime, each template calls `new Layout(...).Execute(__ctx)`.
- **Scenario:**
  - `layouts/a.blade.html`: `@extends('layouts.b')` followed by `@section('x')a@endsection`
  - `layouts/b.blade.html`: `@extends('layouts.a')` followed by `@section('y')b@endsection`

  The build gives no diagnostic. Rendering `Views_Layouts_A` prints `Stack overflow. Repeated 43542 times` and the process dumps core. In a server, the whole process dies, not just the request.
- **Fix:** every signature is already collected. Add `Extends` (the layout name) to `TemplateSignature` and report LN102 or LN106 on a cycle at the `@extends` that closes it. Recursion through `@include` is legitimate (trees) and should stay allowed.
- **Verdict:** CONFIRMED (`cases-crash/d05-cycle`).

### m5. Sections are separate methods, rendered lazily, so they cannot use enclosing variables, do not define nested sections, and change push order compared with Blade

- **Where:**
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:470-489`: each section becomes a `private void __SectionN(ViewContext)` method.
  - Docs: decision #5 and `docs/views/blade-dialect.md` ("Layouts").
- **Scenario A, a loop variable in a section:**

  ```blade
  @extends('layouts.l')
  @foreach (var i in new[] { 1, 2 })
  @section('a'){{ i }}@endsection
  @endforeach
  ```

  This gives `CS0103: The name 'i' does not exist` at (3,17). Blade allows it, and so do `@if`/`@foreach` locals in general. The message does not say why.
- **Scenario B, a nested section:** the layout is `<b>@yield('inner')</b><a>@yield('outer')</a>` and the view is:

  ```blade
  @extends('layouts.l')
  @section('outer')O[@section('inner')I@endsection]@endsection
  ```

  The actual output is `<b></b><a>O[]</a>`. Blade gives `<b>I</b><a>O[]</a>`. The inner section is defined only when the outer one renders, which is after `inner` was yielded. There is no error.
- **Scenario C, push order:** the layout is `<h>@stack('css')</h>@yield('c')<f>@stack('js')</f>` and the view is:

  ```blade
  @extends('layouts.l')
  @section('c')C@push('js')J1@endpush@endsection
  @push('js')J0@endpush
  ```

  The output is `<f>J0J1</f>`. Blade renders sections eagerly, so it gives `J1J0`.
- **Fix:**
  - Either emit sections as lambdas (`__ctx.DefineSection("a", __c => { ... })`) so they capture locals, or report a LaraNet diagnostic for a section inside a block or inside another section.
  - Document the lazy order for pushes.
- **Verdict:** CONFIRMED (`d02-sectionloop`, `d03-nestedsec`, `g06-push-in-section`).

### m6. `loop` state lives on the template instance, so a shared view instance renders wrong output under concurrency

- **Where:** `src/LaraNet.Core/Views/Template.cs:13`, `:20` and `:53-62`: the mutable field `_loop`, with `BeginLoop` and `EndLoop`.
- **Scenario:** LaraNet caches `Response` objects itself (`CachedNotFound`, `CachedServerError`), so an application caching a static page is plausible:

  ```csharp
  static readonly Response NotFoundPage = Views_Errors_NotFound.Render();
  ```

  Every request then renders the same `Template` instance. The web probe rendered one `Views_List(int[8])` instance with nested `@foreach` and `loop.Index`/`loop.Parent` 20,000 times on 4 threads. Results:
  - Shared instance: **19,869 wrong outputs and 130 exceptions.**
  - A new instance per render: 0 wrong outputs.
  - Sequential renders of one instance are correct.
- **Fix:**
  - Emit a local `loop` per `@foreach` in the generated method; slots and sections capture it, which also fits m5. Or keep the loop stack in `ViewContext`.
  - At minimum, document that a view instance and its `Response` are single-use, and throw on concurrent reuse.
- **Verdict:** CONFIRMED. The corruption was reproduced; the cached-`Response` usage is the plausible route to it.

### m7. "Streaming" is not what happens: the whole page is buffered until one flush

- **Where:**
  - `src/LaraNet.Core/Views/Template.cs:34-46`: synchronous render, then `FlushAsync` once.
  - The claims: `docs/views/blade-dialect.md:3` and `:147` ("The output streams into the response until the first `@stack` ... to keep most of the page streaming"), and decision #6 ("Output before the first stack streams").
- **Scenario:** a template with `@for` over N rows followed by `{{ Model.Boom() }}`, served by Kestrel with status 200 set first. With N=0, 100 and 5,000 (about 250 KB), and 200,000 rows (about 11 MB), and with `@stack` before the throw, curl always got **`HTTP/1.1 500`, `Content-Length: 0`**. No byte of the body reached the client before the render finished. The process RSS was 79 MB after the 11 MB page.
- **What is good:** an exception mid-render never sends a partial body with a 200. Kestrel discards the unflushed pipe and returns an empty 500, so neither the exception text (`secret-db-password=...` in the probe) nor partial HTML leaks.
- **What is inaccurate:**
  - The "streams" wording.
  - Decision #7's "an aborted connection after [output starts]". With the current `WriteToAsync`, output never starts before the end.
  - The page is held in Kestrel memory without backpressure. Decision #7 does say this, but the spec contradicts it.
- **Fix:**
  - Reword the spec (§ "Stacks and streaming") and decision #6: output is written into the response pipe and sent at the end.
  - Note the clean 500 as the error behavior, and add an HTTP test for it.
  - Keep the async, flush-every-N-KiB option for later.
- **Verdict:** CONFIRMED.

### m8. `@{{ }}` and `{{-- --}}` are not honored inside component attribute values

- **Where:** `src/LaraNet.Generators/Views/BladeParser.cs:463-505` (`MakeAttribute` treats every `{{` as interpolation).
- **Scenario A:** `<x-c title="@{{ vueVar }}" />` gives `CS0103: The name 'vueVar' does not exist` at (2,17). The spec says `@{{ }}` writes `{{ }}` for Vue and Alpine.
- **Scenario B:** `<x-c title="{{-- note --}}x">` gives `CS0103: The name 'note'...`.
- **Fix:** in `MakeAttribute`, treat `@{{` as literal text and drop `{{-- --}}`, as the main lexer does. Add parser tests.
- **Verdict:** CONFIRMED (`g01-attr`, `g03-attrcomment`).

---

## Nits

### n1. `@stack` inside `@push` is a runtime exception, not a build error, and its stack trace has no template line

- **Where:** `src/LaraNet.Core/Views/ViewContext.cs:97-100`. The emitted call is under `#line hidden`.
- **Scenario:** `@push('js')@stack('other')@endpush` builds cleanly. Rendering throws `InvalidOperationException: @stack cannot be used inside @push`, and the frame is `Views_Page.ExecuteCore(ViewContext __ctx)` with no file or line.
- **Fix:** report LN106 when `@stack` appears lexically inside `@push` or `@prepend`. Keep the runtime check for the `@include` case.
- **Verdict:** CONFIRMED (`d07-stack`).

### n2. `AttributeBag` allocates a closure and a list for each attribute

- **Where:** `src/LaraNet.Core/Views/HtmlContent.cs:69` and `:104`: `FindIndex` with capturing lambdas, plus a `List` copied to an array.
- **Measurement** (bytes per render, 20,000 renders, reused output buffer):

  | Template | B/render |
  |---|---|
  | Static text | 144 |
  | Three echoes | 176 |
  | `@foreach` over 20 items | 224 |
  | Layout with 2 sections | 816 |
  | `@stack` + `@push` | 904 |
  | One component, no attributes, `Attributes.Merge(("class","card"))` | 696 |
  | The same component with 2 bag attributes and an echo in the slot | 1,536 |

  The engine is lean except for attribute bags.
- **Fix:** use plain loops instead of `FindIndex` lambdas, and size the arrays directly.
- **Verdict:** CONFIRMED.

### n3. A wrong tuple type in `@class` gives a misleading compiler message

- **Scenario:** `<p @class(["a", ("b", Model)])>` with `@model(string)` gives `CS9174: Cannot initialize type 'ClassEntry' with a collection expression because the type is not constructible` at (2,11). The real error is that `string` is not `bool`. The column is right.
- **Fix:** emit `__w.WriteClassAttribute((ReadOnlySpan<ClassEntry>)` before the template's text, or document the message.
- **Verdict:** CONFIRMED (`e07-class`).

---

## Checked and found sound

**Encoding**
- `{{ }}` encodes all five characters in text and in quoted attributes.
- Component static attributes with `{{ }}` interpolation, bound bag attributes (`:data-b`), `::name` passthrough, default and named slot content, and slot attributes are all encoded (`b05-comp`, payload `"><script>1</script>&'`).
- `@class` and `@style` encode each entry. `@checked` writes only the literal name.
- `@yield` defaults and `@section('x', expr)` are encoded.

**`@json`**
- Inside `<script>`, `</script>` becomes `</script>`, `<!--` becomes `<!--`, and U+2028/U+2029, `'`, `"`, `&`, `+` and backtick are all escaped (`b03-json`).
- The `JsonTypeInfo` overload keeps that escaping even when the context's options use `UnsafeRelaxedJsonEscaping`: dictionary keys, string values and `JsonElement` all go through the writer's encoder (`b04-jsonti`). The only exception is a compile-time `[JsonPropertyName]`, which is developer-controlled.
- The single-quoted attribute form is safe. The double-quoted form is not (C1).

**Escapes and lexing**
- `@{{ }}`, `@{!! !!}` and `@verbatim` (with directives, echoes and `<x-foo/>` inside) are emitted as literal text (`b07-verbatim`).
- The lexer handles `}}` inside regular, verbatim (`@"q""}}"`), interpolated (`$"{Model}}}"`) and raw (`"""x}}y"""`) strings, char literals (`'}'`) and anonymous objects (`new { A = "}" }.A`) (`b08-expr`).
- E-mail addresses (`team@json.org`, `a@section.com`), Alpine attributes (`@click.prevent`, `@keyup.enter`, `@update:value`) and CSS at-rules stay text (`b12-at`).
- Template text with U+2028, U+0085 and U+2029 is escaped correctly in the emitted UTF-8 literals (`c01-ls`).

**Parser and generator**
- Nested layouts with `@parent` across three levels (`Page>App>Base`), with stacks, prepends and pushes from two levels, give the expected output (`d01-layouts`).
- Nested `@foreach` with `loop.Parent`, `loop.Depth`, `loop.Last` and `@continue`, `@forelse`/`@empty` over an empty array, and `@break(cond)` over a lazy `Enumerable.Range` are correct (`d04-loops`).
- A slot reads the caller's loop while the component runs its own loop (`d08-loopslot`).
- `#line` mapping was exact in every case tried:
  - LN104 on `Model.Lenght`;
  - CS0029 in `@if`, in a bound prop and in a `@props` default;
  - CS0103 on the second line of a multi-line expression;
  - LN104 in a `@foreach` source;
  - CS1503 for `@extends` and `@include` models;
  - a CRLF template;
  - LN104 inside an interpolated component attribute (`e01`–`e12`).

  LaraNet diagnostics are also reported at the right path in a real MSBuild build.
- Fuzzing: 3,000 random templates gave **0 generator crashes and no hangs over 5 s**. Every unmapped or duplicate compiler error traced back to m3.
- Incremental caching: the three caching tests are meaningful. A C# edit leaves `Generated` and the outputs cached; a body edit regenerates one template; a prop change re-checks the callers. The step values are value-equal records.

**Runtime**
- `BufferWriterExtensions.WriteBytes` always passes a size hint. `HtmlWriter` asks for at most `GetMaxByteCount(2048)` per chunk and never splits a surrogate pair.
- Through Kestrel, a 250 KB page and an 11 MB page rendered without the empty-span failure.
- An exception mid-render through Kestrel gives a clean empty 500 with no leak (see m7 for the docs).
- Static state is only immutable singletons (`Slot.Empty`, `AttributeBag.Empty`, `SearchValues`, `JsonWriterOptions`). One instance per render is thread-safe: 20,000 parallel renders gave 0 wrong outputs.
- `ViewContext.Dispose` returns every pooled buffer once, on the normal path and when an exception leaves a capture open.

**Accuracy**
- Every Blade feature that was tested and is not listed above behaves as the spec says.
- The decision record's "Not done" list and its phase 2 exclusions are accurate.
- The 405/405 test count and the 0-warning build were reproduced.

---

## Verification

14 December 2026 · Re-review of the fixed uncommitted diff in the same worktree. Same method as above:
- the in-memory generator and renderer probe, with every original probe case rerun unchanged;
- the web probe, built with the real targets;
- 2 × 3,000 fuzz cases, with an alphabet extended by HTML context markup;
- new bypass probes.

**Overall: FAIL.** All 14 original findings are fixed for their reported scenarios. N1 below is a new **major** finding: it bypasses the C1 and M1 defenses through `@yield`, `@include`, `@stack` and slots.

### Suite, AOT, fuzz, runtime checks

- **Release build:** 0 warnings. **Tests:** 449 of 449 pass.
- **AOT:** the publish of `LaraNet.Views.AotProof` is clean (8,944,976-byte binary). It runs, prints `OK`, and exits 0.
- **Fuzz:** seeds 1 and 7, 3,000 cases each. The alphabet adds `<div `, `x-data="`, `title='`, `<!--`, `-->`, `<!-->`, `--!>`, `<script>`, `<SCRIPT type=x>`, `<style>`, `<textarea>`, `<title>`, `<![CDATA[`, `@json(Model)`, `{{ Model }}`, `{!! Model !!}`, `@yield`, `@include` and slots. Results:
  - **0 generator crashes and 0 compiler errors outside the template.** Before the fixes, seed 1 had 6 outside the template.
  - 6 cases still give a compiler error next to a LaraNet diagnostic. Each is `CS0246` on a syntactically valid `@use(Model)` or `@model(Model)`, and each is mapped to the template. This is acceptable.
- **Concurrency:** one shared `Views_List` instance rendered 20,000 times on 4 threads gave **0 wrong outputs and 0 exceptions**. Before the fixes: 19,869 wrong and 130 exceptions.
- **Allocations** (B/render, same views as n2):

  | View | Before | After |
  |---|---|---|
  | text | 144 | 136 |
  | echo | 176 | 168 |
  | loop20 | 224 | 240 |
  | component | 696 | **384** |
  | comp+attrs | 1,536 | **648** |
  | layout | 816 | 832 |
  | stack | 904 | 896 |
  | full page | 1,507 | **988** |

### Original findings

| Finding | Verdict | Evidence |
|---|---|---|
| C1 | VERIFIED for the reported scenario | `h01-jsonattr`: `x-data="{ name: &quot;a onmouseover=alert(document.domain) b&quot; }"`, and the same for `data-name`. In a single-quoted attribute the JSON is HTML-encoded too (`b03-json`). `<script>` output is unchanged. Also correct: uppercase `<DIV X-DATA=...>`, `>` inside a quoted value (`title='x>y'`), CDATA inside `<svg>`, and an attribute after `@class`/`@checked` (`x08`, `x10`). **Bypassed through composition: see N1.** |
| M1 | VERIFIED for the reported scenario | `b01-unquoted` and `x10` (`title={{ Model }}`) give **LN109**. `{{ }}` between attributes with an `AttributeBag` renders `a="&quot;x"` (`z07`). **Bypassed through `@yield`: see N1.** |
| M2 | VERIFIED | The probe app's `b02-bagname` scenario now throws `ArgumentException`. Rejected, in both the constructor and `Merge`: `""`, space, tab, NBSP, U+0085, U+2028, NUL, U+001F, `/`, `=`, `<`, `>`, `"` and `'`. Accepted, none of which can end an attribute name in the HTML tokenizer: backtick, `&` (written `&amp;`), `data-é`, `x-on:click`, `@click`, `:bind`, U+200B, U+FEFF and U+FFFD. |
| m1 | VERIFIED | `b11-stmt` gives LN100 "must be one C# expression". `z02` (a lambda block body calling `__w.WriteRaw`) gives LN100 "names starting with `__` are reserved". These all still compile and render correctly: lambdas, `switch` expressions, `$"{Model}{{lit}}{new { A = 1 }.A}"`, verbatim `@"a ""}}"" b"`, raw `"""raw "}}" str"""`, `$$"""{{Model}} {x}"""`, property patterns, and block-bodied lambdas without `__` (`z01`). |
| m2 | VERIFIED | `b09` (`//` comment) gives one LN100. `b10` (`/* }} */`) renders `M`. `@if (Model /* ) */ != null)` works. `"http://x.y/*z*/"`, `'/'` and `"//"` inside strings are not taken as comments. An unclosed `/*` gives one LN100 (`z03`). |
| m3 | VERIFIED | `f01-badmodel` and `f02-badmodel2` give LN100 only, with no compiler errors. `f03-baduse` gives LN100 only. Fuzz found 0 compiler errors outside the template. |
| m4 | VERIFIED | The two-file cycle gives LN106. A three-file cycle `a→b→c→a`, extended by a fourth view, gives LN106 at each `@extends` in the cycle, with the full chain in the message (`z04-cycle3`). Mutual `@include` (`z05`) is still allowed, by design. |
| m5 | VERIFIED | Sections are lambdas. `y01`: a section captures `first` from an enclosing `@if (Model is [var first, ..])`, and `loop` works in sections and in slots within sections (`p0p1q\|[0p0][0q1]`). LN106 for a section inside `@foreach` (`d02`), `@while`, another section (`d03`), a component slot or `@push` (`z06`). The push order is documented. |
| m6 | VERIFIED | `loop` is a per-render `LoopScope` local (generated code inspected). The shared-instance concurrency check passes. Nested loops are unchanged (`d04`, `d08`). |
| m7 | VERIFIED | The spec, the `Template`/`ViewContext`/`ViewRenderer` docs and decisions 6 and 7 no longer claim streaming. The m7 HTTP test passes in the suite. |
| m8 | VERIFIED | `g01`: `title="@{{ vueVar }}"` renders `t="{{ vueVar }}"`. `g03`: `{{-- note --}}` is dropped. |
| n1 | VERIFIED | `d07-stack` gives LN106 at (3,12). |
| n2 | VERIFIED | See the allocation table. |
| n3 | VERIFIED | `e07-class` gives `CS0029: Cannot implicitly convert type '(string, string Model)' to 'ClassEntry'` at the entry (2,17). |
| `#line` columns (implementer's own fix) | VERIFIED | `e01`–`e12` columns are exact, for example LN104 at `Lenght` (3,12) and CS0103 at `Math` (3,14). |

### New findings

#### N1 (major). Context tracking stops at the template boundary: `@yield`, `@include`, `@stack` and slots placed inside an attribute or tag bring back C1 and M1

- **Where:**
  - `src/LaraNet.Generators/Views/HtmlContextTracker.cs`: each template is tracked on its own, starting in `Data`.
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:700-735`: `@yield`, `@stack` and `@include` are emitted with no context check.
  - The spec's "Where output may go" table does not mention this limit.
- **Scenario.** With the model `"a onmouseover=alert(1) b"` (cases `x01`, `x02`, `x03`, `x04`, `x07`):

  | Template | Output |
  |---|---|
  | Layout `<body x-data="@yield('alpine')">`, view `@section('alpine'){ name: @json(Model) }@endsection` | `<body x-data="{ name: "a onmouseover=alert(1) b" }">` |
  | `<div x-data="@include('partials.data')">`, partial `{ name: @json(Model) }` | `<div x-data="{ name: "a onmouseover=alert(1) b" }` |
  | Component `<div x-data="{{ Slot }}">`, caller `<x-c>{ name: @json(Model) }</x-c>` | same breakout |
  | `<div x-data="@stack('d')">` with `@push('d'){ n: @json(Model) }@endpush` | same breakout |
  | Layout `<div @yield('attrs')>` and `<p class=@yield('cls')>`, sections `{{ Model }}` | `<div a onmouseover=alert(1) b>` and `<p class=a onmouseover=alert(1) b>` |

  The last row is the M1 attack, plus `{{ }}` of a plain string between attributes, which M1's fix makes a compile error when written directly.

  All five give the same XSS as C1 and M1. A layout that takes its Alpine state, `lang` or classes from a section (`<html lang="@yield('lang')">`, `<body class=@yield('bodyClass')>`) is an ordinary Blade pattern.
- **Expected:** a build error, or encoding that matches the context the output lands in.
- **Fix (either):**
  - Report LN109 when `@yield`, `@include`, `@stack`, `@section…@show` or an echo whose expression is a `Slot` appears in a `Tag`, `UnquotedAttribute`, `DoubleQuotedAttribute` or `SingleQuotedAttribute` context. Document "these render HTML, so put them in text".
  - Or make the context a runtime property of `HtmlWriter`. Generated code would set it around those directives when they sit in an attribute, and `WriteJson` and `Write` would check it, HTML-encoding JSON in a quoted attribute and throwing in a tag or unquoted value.

  Add regression tests built from the five rows above.
- **Verdict:** CONFIRMED.

#### N2 (minor). The tracker's comment rules differ from the HTML tokenizer's, so `@json` after `<!-->`, `<!--->` or `--!>` is written raw inside an attribute

- **Where:** `src/LaraNet.Generators/Views/HtmlContextTracker.cs:189-216`. After `<!--`, a `>` closes the comment only after two dashes, and `!` resets the count. In the HTML standard, `<!-->` and `<!--->` are complete (abruptly closed) comments, and `--!>` also closes a comment.
- **Scenario** (`x05-comment`):

  ```blade
  <!--><div x-data="{ n: @json(Model) }">1</div>
  <!-- a --!><div x-data="{ n: @json(Model) }">2</div><!-- -->
  ```

  The tracker thinks both `@json` calls are inside a comment, so the JSON is written raw. Actual output: `<!--><div x-data="{ n: "a onmouseover=alert(1) b" }">1</div>`, and the same for 2. These comment forms are unusual in real templates, hence minor.
- **Fix:** in `MarkupDeclaration`/`Comment`, treat `>` right after `<!--` or `<!---` as the end of the comment, and treat `--!>` as a close. Add the two cases as tests.
- **Verdict:** CONFIRMED.

#### N3 (minor). `<script type="text/x-template">` (or `text/html`) is treated as JavaScript, so `@json` in an attribute of the HTML template inside it is written raw

- **Where:** `HtmlContextTracker.EndTag`: every `<script>` is `Script`, whatever its `type`.
- **Scenario** (`x08`): `<script type="text/x-template"><div x-data="@json(Model)"></div></script>` gives `<div x-data=""a onmouseover=alert(1) b"">`. Vue and Knockout mount that content as live markup, so the injected attribute runs.
- **Fix:** when a script's `type` is not a JavaScript MIME type, `module` or `importmap`, track its content as HTML. Alternatively, report LN109 for `@json` inside such a script, or document the limit.
- **Verdict:** CONFIRMED.

#### N4 (nit). Conditional branches are tracked as one stream of text

- **Scenario** (`x06`): `@if (true)<div x-data="@else"><p>@endif{ n: @json(Model) }">x</div>`. The tracker reads the `@else` text, decides the context is text, and writes raw JSON. At run time the `@if` branch is taken, so the JSON lands in the attribute. The template is contrived.
- **Fix:** track each branch from the state at the `@if` and report LN109 when the branches end in different contexts. Or document the limit.
- **Verdict:** CONFIRMED.

#### Checked and sound in the re-review

- `{!! !!}` that opens an attribute (`x09`) is not tracked. The spec documents this, because `{!! !!}` output is trusted.
- `<textarea>` and `<title>` hold `@json` as plain JSON, and `<` is escaped, so it cannot close them.
- CDATA in `<svg>` does not desynchronize the tracker in a harmful direction.
- Template-written component attribute names are checked at build time.
- No static mutable state was added.

---

## Verification 2

14 December 2026 · Re-review of the N1–N4 fixes: the runtime attribute-value mode in `HtmlWriter` (`BeginAttributeValue`/`EndAttributeValue` and `WriteAttributeValue`), the new LN109 rules, and branch and loop-body context tracking. Method: as before. Probe cases `x01`–`x10` were rerun unchanged, and new cases were added (`v01`–`v09`, `w01`–`w04`, and a `ViewContext`-reuse leak probe).

**Overall: FAIL.** N1–N4 are fixed for their reported scenarios. **V2-1 is a new major finding:** markup from a section, partial or slot that is inserted into a quoted attribute keeps its own literal quotes. Those quotes end the outer attribute, and data then adds attributes.

### Suite, AOT, fuzz, concurrency

- **Release build:** 0 warnings. **Tests:** 497 of 497 pass.
- **AOT:** the `LaraNet.Views.AotProof` publish has 0 warnings or errors, and the binary prints `OK` and exits 0.
- **Context-aware fuzz** (seeds 1 and 7, 3,000 cases each): **0 crashes and 0 compiler errors outside the template**. 4 and 2 cases still give a mapped `CS0246` for `@use(Model)` or `@model(Model)` next to a LaraNet diagnostic, which is acceptable and unchanged.
- **Concurrency:** one shared instance rendered 20,000 times on 4 threads gave 0 wrong outputs. A new instance per render also gave 0.
- **Allocations** are unchanged within ±8 B per view: text 144, component 392, comp+attrs 656, full page 996.

### N1–N4

| Finding | Verdict | Evidence |
|---|---|---|
| N1 | VERIFIED for the reported scenarios | `@yield` (`x01`), `@include` (`x02`) and `{{ Slot }}` (`x03`) in a quoted attribute now write `&quot;`-encoded JSON. `<div @yield(...)>` and `class=@yield(...)` give LN109 (`x04`). `@stack` in an attribute gives LN109 (`x07`). **Bypassed by literal markup: see V2-1.** |
| N2 | VERIFIED | `x05`: after `<!-->`, `<!--->` and `--!>`, `@json` in `x-data` is `&quot;`-encoded. |
| N3 | VERIFIED | `x08`: in `<script type="text/x-template">`, `x-data="&quot;…&quot;"`. A normal `<script>` still gets plain JSON (`v03`, `v05`). |
| N4 | VERIFIED | `x06` gives LN109 "The branches of @if end in different HTML contexts". |

### The attribute-value mode under attack

| Check | Result |
|---|---|
| Nested includes in attribute mode | **Sound.** In `v05`, `partials.a` includes `partials.b`, both inside `x-data="..."`: the JSON is encoded. A `<script>` after the tag gets plain JSON, so the mode was reset. |
| One section yielded in text, in an attribute and in a script | **Sound** (`v03`): `<title>"…"</title>`, `<meta content="&quot;…&quot;">`, `<script>var t = "…"</script>`. |
| `@parent` chain across three levels, in `@section…@show` inside `x-data` | **Sound** (`v04`): every level's `@json` is encoded, and a `<p>@json</p>` after the tag is plain. |
| A component in a slot in an attribute | `@json` and `{{ }}` are encoded, but the component's literal `class="badge"` ends the outer attribute (`v02`). See V2-1. |
| `@class` or `{{ Attributes }}` inside inserted content | Throws `InvalidOperationException` at run time (`v08`), as designed. This is a run-time check, not a build error. |
| Double encoding | **None** (`v06`): `{{ Model }}` with `a&b"c` in a section yielded into `title="..."` gives `a&amp;b&quot;c` once. Literal `&amp;` stays `&amp;`. |
| Reset after an exception | **Not reset** (V2-2, nit). There is no `try`/`finally` around `BeginAttributeValue`/`EndAttributeValue`. A fresh render is unaffected, because the writer belongs to its `ViewContext`. |
| `{!! !!}` in a section yielded into an attribute | `v07`: `title="{!! Model !!}"` with `" onmouseover="alert(1)` gives `<div title="" onmouseover="alert(1)">`. **Judged acceptable.** `{!! !!}` is the dialect's single explicit raw opt-in, the spec says its output is trusted HTML and is not tracked, and Blade behaves the same. A one-line note in the spec would help: raw output inside a section can land in an attribute through `@yield`. |
| Real-world templates | **Compile and render correctly** (`w01`, `w03`): `@if (…) checked @endif` in a tag, `@checked`/`@disabled`/`@selected`, conditional `target="_blank"`, `class="card @if(…) active @endif"`, `@class` in a `@foreach` with `loop.First`, `<option>` lists, `@if/@else` choosing attributes, multi-line `@if` between attributes, a component with `Attributes.Class(...)`, and `@json` in `<script>`. |
| Intentional restrictions confirmed | The Blade idiom `<input {{ $x ? "checked" : "" }}>` gives CS0619 (only an `AttributeBag` is allowed between attributes; use `@checked`). An echo in an attribute name (`data-{{ a }}="1"`) also gives CS0619. Both are documented consequences of M1. |

### New findings

#### V2-1 (major). Literal markup inserted into a quoted attribute ends it, and data in the inserted markup then adds attributes

- **Where:**
  - `src/LaraNet.Core/Views/HtmlWriter.cs:46`: `WriteLiteral` writes template text as it is, even in attribute-value mode.
  - `src/LaraNet.Generators/Views/BladeEmitter.cs:704-711`: the inserted body was tracked as text, so its own `title="{{ x }}"` counts as a safe quoted attribute.
- **Scenario A** (`v01`): layout `<div data-tip="@yield('tip')">x</div>`, view `@section('tip')<b title="{{ Model }}">hi</b>@endsection`, model `a onmouseover=alert(1) b`.
  - Actual: `<div data-tip="<b title="a onmouseover=alert(1) b">hi</b>">x</div>`.
  - The browser reads `data-tip` as `<b title=`. Then `a`, `onmouseover=alert(1)` and `b"` become attributes of the `<div>`, which is XSS from data.
  - HTML in tooltip and popover attributes (`data-bs-content`, `data-tippy-content`, `title`) built from a section or partial is a common pattern.
- **Scenario B** (`v09`): the same layout with a single-quoted `data-tip='@yield("tip")'`. The apostrophe in the literal text `It's` ends the attribute.
- **Scenario C** (`v02`): the component in a slot breaks the outer attribute at `class="badge"`.
- **Expected:** inserted markup stays inside the attribute value, so the browser sees it as text.
- **Fix:** while `_attributeDepth > 0`, make `WriteLiteral` encode at least `"` and `'`. Encoding all five characters (`& < > " '`) is better: inserted markup becomes inert text, which is what an attribute value holds. This does not double-encode `{{ }}`, because echoes go through `Write`, not `WriteLiteral`. A literal entity the author wrote, such as `&amp;`, would read as `&amp;amp;`, which is the correct meaning inside an attribute. Add regression tests from scenarios A–C.
- **Verdict:** CONFIRMED.

#### V2-2 (nit). The attribute-value depth is not restored when an exception is thrown

- **Where:**
  - `BladeEmitter.cs:704-711` emits `__w.BeginAttributeValue(); …; __w.EndAttributeValue();` without `try`/`finally`.
  - `HtmlWriter.WriteAttributeValue<T>` has the same pattern.
- **Scenario** (leak probe): `<div title="@include('leak_boom')">` throws. The caller catches the exception and executes another view on the same `ViewContext`. That view's `<script>var x = @json(Model);</script>` comes out as `&quot;x&quot;`, and `@class` would throw.
- **Impact:** a fresh `ViewContext` is clean, and the leak only adds encoding (it fails safe). It is visible only to code that reuses a context after an exception.
- **Fix:** wrap the emitted pair and `WriteAttributeValue<T>` in `try`/`finally`, or reset the depth in `ViewContext.Complete` and `Dispose`.
- **Verdict:** CONFIRMED.

---

## Verification 3

14 December 2026 · Re-review of the V2-1 and V2-2 fixes: in attribute-value mode `WriteLiteral` now encodes `& < > " '`, `WriteBooleanAttribute` goes through `WriteLiteral`, and attribute-mode regions use `try`/`finally`. Method: as before. I reran `v01`–`v09` and the leak probe unchanged, and added `s01`–`s04`.

**Overall: FAIL.** V2-1 and V2-2 are fixed for their reported scenarios. **V3-1 is a new major finding:** a `@stack` reached through `@yield` or `@include` inside a quoted attribute writes pushed markup without the attribute-mode encoding, so the V2-1 breakout comes back.

### Suite, AOT, fuzz, concurrency, text output

- **Release build:** 0 warnings. **Tests:** 506 of 506 pass.
- **AOT:** the `LaraNet.Views.AotProof` publish has 0 warnings or errors, and the binary prints `OK` and exits 0.
- **Context-aware fuzz** (seeds 1 and 7, 3,000 cases each): 0 crashes and 0 compiler errors outside the template. The 4 and 2 mapped `CS0246` cases for `@use(Model)` are the same as before.
- **Concurrency:** a shared instance rendered 20,000 times on 4 threads gave 0 wrong outputs.
- **Text-context output is unchanged.** The golden files and the test views were last modified at 18:41, before the first review round, and all golden tests pass, so they still check the same output. The ordinary-page probes give the same output as in rounds 1 and 2: escaping (`b05`, `b06`), layouts (`d01`), loops (`d04`) and the real-world template `w01`.

### V2-1 and V2-2

| Finding | Verdict | Evidence |
|---|---|---|
| V2-1 | VERIFIED for the reported scenarios (bypass: V3-1) | `v01`: `<div data-tip="&lt;b title=&quot;a onmouseover=alert(1) b&quot;&gt;hi&lt;/b&gt;">`. `v09`: `It&#39;s &lt;b class=x&gt;…`. In `v02`, the component in a slot is fully encoded inside `data-tip`. `s04`: `@checked` gives `&lt;input checked value=&quot;…&quot;&gt;`. `@json`, `{{ true }}`, `{{ 5 }}` and `{{ 1.5m }}` are correct. |
| V2-2 | VERIFIED | Leak probe: after a throwing `@include` in `title="..."` is caught, a view executed on the same `ViewContext` writes `<script>var x = "x";</script>` with plain JSON. The depth is reset. |

### Encoded once, and the decoded value

- `v06`: `{{ Model }}` with `a&b"c` in a section yielded into `title="..."` gives `a&amp;b&quot;c`, encoded once.
- The literal `&amp;` written in the section becomes `&amp;amp;`, which decodes back to the literal text `&amp;`, as the spec's "Markup from another template" paragraph says.
- `@json` in attribute mode is `&quot;`-encoded once (`v03`, `v04`, `v05`).
- The decoded attribute is the inserted markup as text, with data exactly as given. This matches the spec, which names HTML-mode tooltip libraries as a second sink. I agree with that documented choice.

### Method audit

I compared the audit table in the decision record with `HtmlWriter.cs`. Every `Target` write outside `WriteLiteral` writes only fixed ASCII (`true`/`false`, digits), goes through the encoder, or is a method that throws in the mode (`WriteClassAttribute`, `WriteStyleAttribute`, `AttributeBag.WriteTo`). The table is accurate for `HtmlWriter`.

**It does not cover `ViewContext`.** `ViewContext.Complete` writes `@stack` content directly to the output, and that path ignores the mode (V3-1).

### New findings

#### V3-1 (major). `@stack` reached through `@yield` or `@include` in a quoted attribute writes pushed markup raw into the attribute

- **Where:**
  - `src/LaraNet.Core/Views/ViewContext.cs`: `RenderStack` records a placeholder without checking `Writer.InAttributeValue`.
  - `Complete` then copies the captured push buffers to `_output` as they are. They were captured in normal mode, so their literal quotes are unencoded.
  - LN109 only rejects `@stack` written lexically inside an attribute. Inside a section or partial, the body is tracked as text, so `@stack` is allowed there.
- **Scenario A** (`s01`): layout `<div data-tip="@yield('tip')">x</div>`, view `@section('tip')@stack('s')@endsection` and `@push('s')<b title="{{ Model }}">hi</b>@endpush`, model `a onmouseover=alert(1) b`. Actual output: `<div data-tip="<b title="a onmouseover=alert(1) b">hi</b>">x</div>`. That is the V2-1 breakout: data adds `onmouseover` to the `<div>`.
- **Scenario B** (`s03`): a partial containing only `@stack('s')`, included as `<div data-tip="@include('partials.p')">`. The output is the same.
- **Fix:** in `RenderStack`, throw `InvalidOperationException` when `Writer.InAttributeValue` is true ("a stack cannot be written inside an attribute value"). That is consistent with LN109 for a direct `@stack`. The alternative is to record the mode with the placeholder and encode the stack content in `Complete`. Add both scenarios as tests, and add `ViewContext` to the audit table.
- **Verdict:** CONFIRMED.

#### V3-2 (minor). A `@push` inside content written in attribute mode stores HTML-encoded markup, which breaks the script or markup where the stack is written

- **Where:** `ViewContext.BeginPush` swaps the target but leaves the writer's attribute depth as it is. The pushed literal text is encoded for an attribute but written into the stack's context.
- **Scenario** (`s02`): layout `<div data-tip="@yield('tip')">` and `<script>@stack('js')</script>`, section `tip @push('js')if (a < b && c) { go("x"); }@endpush`. Actual: `<script>if (a &lt; b &amp;&amp; c) { go(&quot;x&quot;); }</script>`. The script is broken. This is fail-safe (it over-encodes), but a push in a section is common, and the section only becomes broken when the layout happens to yield it into an attribute.
- **Fix:** in `BeginPush`, save the attribute depth and set it to 0; restore it in `EndPush`. Push content belongs to the stack's context, not the attribute's.
- **Verdict:** CONFIRMED.

#### `{!! !!}`

The judgment is unchanged: raw output is the developer's explicit opt-in, and the spec now says so.

## Verification 4

Fifth round (task_309d8fc4ddda), 2026-12-14. The worktree was rebuilt in Release (0 warnings, 0 errors). Probes ran outside the repository with the in-memory generator harness and an AngleSharp 1.11.1 parser harness. Mutations were made on an rsync copy of `LaraNet.PoC` in the scratchpad. The worktree was not edited except for this section.

**Result: FAIL.** V3-1, V3-2 and V3-3 are verified, and every mutation claim I checked holds. One new **major** finding, V4-1: `@class` and `@style` have no HTML-context check. Written directly inside an attribute value, they let model data add attributes, so the output-path audit's "encoded, or throws" claim for them is false.

### Findings from Verification 3

| Finding | Verdict | Evidence |
|---|---|---|
| **V3-1** (major): a `@stack` reached through `@yield` or `@include` in a quoted attribute is written raw by `Complete` | **VERIFIED** | Probes `s01` (stack in a section yielded into `data-tip="…"`) and `s03` (stack in a partial included into an attribute) now throw `InvalidOperationException: @stack('s') cannot be written inside an attribute value…` from `ViewContext.RenderStack` (`ViewContext.cs:111-115`). `V3_1_*` tests and 6 matrix rows pass. A `@stack` inside `@push` still throws first. |
| **V3-2** (minor): a `@push` in attribute mode stores encoded markup | **VERIFIED** | Probe `s02` now writes `<script>if (a < b && c) { go("x"); }</script>` at the stack, unencoded, and the attribute gets only the section's text (`data-tip="tip "`). `BeginPush` saves `Writer.AttributeDepth` in the capture and sets it to 0. `EndPush` restores it (`ViewContext.cs:72-96`). |
| **V3-3** (major): `@parent` in a tag lost its context | **VERIFIED** | `@section('s')<i data-x="@parent">c</i>` over a parent `<b title='{{ Model }}'>it's</b>` renders `data-x="&lt;b title=&#39;x&quot; onmouseover=&quot;alert(1)&#39;&gt;it&#39;s&lt;/b&gt;"`. That is one encoding, and AngleSharp finds no injected attribute. `<i @parent>` and `<i data-x=@parent>` are LN109 at the directive's position. |

### Mutation spot-checks (on a scratchpad copy)

| Mutation | Claimed | Observed |
|---|---|---|
| `RenderStack`: the attribute-mode check disabled (`if (false && Writer.InAttributeValue)`) | 9 (3 V3-1 + 6 matrix) | **9**: the 3 `V3_1_*Throws` tests and `InsertedMarkupStaysInItsContext` for the 3 stack constructs × {DoubleQuoted, SingleQuoted} |
| `BeginPush`: `Writer.AttributeDepth = 0` removed | 5 (3 V3-2 + 2 matrix) | **5**: the 3 `V3_2_*` tests and `APushInInsertedContentIsWrittenWhereTheStackIs` for {SingleQuoted, DoubleQuoted}. The push row in the text place still passes, as expected. |

The matrix detects both reverted fixes, and with the right rows. I did not re-run the `@parent`, `WriteLiteral` and `@json` mutations.

### Output-path audit check

I read `ViewContext.cs`, `HtmlWriter.cs` and `HtmlContent.cs`, then compared them with the audit table. The runtime rows are accurate:
- `Complete` copies only buffers and push captures, after all regions have closed.
- `WriteAttributeValue<T>` raises the depth for any `HtmlContent`. So `title="{{ Attributes }}"` written directly in a component throws (probed: `An AttributeBag writes attributes, but this content is being written inside an attribute value`).
- `WriteJson(string)` and `WriteJson<T>(…, typeInfo)` check the depth. The bool and number overloads write no markup characters.
- `Write(bool)`, `Write(int)` and `Write(long)` bypass encoding but cannot write markup.

What the audit omits is the build-time half. Its row "`HtmlWriter` write methods … throws (`{{ Attributes }}`, `@class`, `@style`)" is true only in *runtime* attribute-value mode, which only an insertion (`@yield`, `@include`, `@parent`, a slot) turns on. When `@class` or `@style` is written *directly* in a quoted or unquoted attribute value, the depth is 0 and the generator emits no context check. See V4-1.

### Matrix assessment

- **Coverage of insertion constructs.** The 16 constructs cover every runtime path by which one template's output reaches another's attribute. I checked these constructs, which the matrix does not list, by probe:
  - A named-slot prop `{{ title }}` in `data-t="…"`, with markup, an apostrophe and `@json` in the slot: encoded once, `@json` HTML-encoded.
  - `@section…@show` written directly in a layout attribute, and `@yield('t', "q\" r")` with a default: `&lt;i title=&#39;a&quot;b&#39;…` and `q&quot; r`.

  Both are correct.
- **Assertion strength.** The checks are strong for what they target: an exact attribute set on the outer element, no other element, no `on*` attribute, a decoded value equal to an inline render, and byte-identical text. Deriving expectations from inline renders is sound.
- **Weakness.** The matrix's axis is *insertion constructs*. Its "places" are only reached by an insertion. Directives that *write attribute syntax themselves* (`@class`, `@style`, `@checked`, …) are never placed in the five places. So the matrix, like the audit, does not exercise the build-time context check for them. Adding "`@class([Model])` / `@style([Model])` directly" as a construct would have caught V4-1 on the unquoted, double-quoted and between-attributes rows.
- **Out of scope.** Script, comment and RCDATA places are absent. The spec documents `{{ }}` in `<script>` as HTML-encoded text, which is not JS escaping, as in Blade. Inserted content there is developer-authored markup plus encoded data. I found nothing new there.

### New findings

#### V4-1 — `@class` / `@style` written inside an attribute value let data add attributes (major)

- **Where:** `src/LaraNet.Generators/Views/BladeEmitter.cs:807-819` (`case "class": case "style":`). The case emits `__w.WriteClassAttribute(…)` / `WriteStyleAttribute(…)` without checking `directive.Context`. Compare `case "stack"` at `:783`, which reports LN109 when `directive.Context.IsInTag()`. At runtime, `HtmlWriter.WriteClassAttribute` / `WriteStyleAttribute` throw only when `_attributeDepth > 0`, which a direct placement never sets.
- **Scenario:** model `string`, value `x onmouseover=alert(1) y`. HTML encoding leaves spaces and `=` unchanged.
  ```
  @model(string)
  <div title="@class([Model])">x</div>
  <div title=@class([Model])>x</div>
  ```
  Actual output, with no build error:
  ```
  <div title="class="x onmouseover=alert(1) y"">x</div>
  <div title=class="x onmouseover=alert(1) y">x</div>
  ```
  AngleSharp parses them as `<div> title=[class=] | x=[] | onmouseover=[alert(1)] | y""=[]` and `<div> title=[class="x] | onmouseover=[alert(1)] | y"=[]`. That is a script-bearing attribute built from model data. `@style` behaves the same way in a double-quoted value (`title="style="…;""`). In a single-quoted value the output is `title='class="…"'`: wrong, but data cannot leave it, because `'` is encoded. `<p>@class([Model])</p>` in text writes the text `class="…"`, which is harmless. `@checked`, `@selected`, `@disabled`, `@readonly` and `@required` write a constant name and carry no data. `title="@checked(x)"` gives `title="checked"`, which is wrong but safe.
- **Expected:** LN109 wherever the directive is not between a tag's attributes (`HtmlContext.Tag`), like `{{ Attributes }}` and `@stack`. At minimum, LN109 in quoted and unquoted attribute values. This makes the dialect's claim true: "`@class` and `@style` throw … because they write attribute syntax" (`blade-dialect.md:100`).
- **Fix:**
  - In `BladeEmitter`, for `class`/`style` (and, for consistency, the five boolean directives), report `UnsafeContext` unless `directive.Context == HtmlContext.Tag`, with a message like the `@stack` one.
  - Add a direct `@class`/`@style` construct to `BladeAttributeMatrixM10Tests`: build error for the quoted and unquoted places, normal output between attributes.
  - Correct the audit row, which now reads as if the runtime throw covers every attribute placement.
- **Status:** CONFIRMED. Severity **major**: model data executes script with no `{!! !!}`, and the developer's mistake (a directive in the wrong spot) is one that LN109 exists to catch. This code predates round 1, so it is not a regression of the V3 fixes. All five earlier rounds missed it, including the matrix.

### Reruns

| Check | Result |
|---|---|
| Release suite | **599/599 passed** (`dotnet test LaraNet.PoC.sln -c Release --no-build`) |
| Fuzz seed 1, 3000 iterations | 0 crashes, 0 unmapped. 4 mapped CS0246 for `@use(Model)`, unchanged and accepted earlier |
| Fuzz seed 7, 3000 iterations | 0 crashes, 0 unmapped. 2 mapped CS0246, unchanged |
| Concurrency (`webprobe shared`) | same instance: wrong=0 exceptions=0; new instance per render: wrong=0 exceptions=0 |
| Native AOT proof | publish clean (no warnings); binary prints `OK: layout, component, loop, stack and @json rendered under Native AOT (single native binary)` |

**Overall: FAIL.** V3-1, V3-2 and V3-3 are VERIFIED. New: **V4-1 (major)**.

## Verification 5

Sixth round (task_80a1e87740d2), 2026-12-14. The worktree was rebuilt in Release (0 warnings, 0 errors). Probes ran outside the repository with the in-memory generator harness and an AngleSharp 1.11.1 parser harness. Mutations were made on an rsync copy of `LaraNet.PoC` in the scratchpad. The worktree was not edited except for this section.

**Result: PASS.** V4-1 and V4-2 are verified, and both mutation claims I checked hold exactly. There is one new **minor** finding, V5-1: the tracker treats `<script>`, `<style>`, `<title>` and `<textarea>` inside `<svg>`/`<math>` as raw text, which the browser does not. There are two nits. Nothing new is major or critical.

### Findings from Verification 4

| Finding | Verdict | Evidence |
|---|---|---|
| **V4-1** (major): `@class`/`@style` in an attribute value let data add attributes | **VERIFIED** | The round-5 probes now give LN109 at the directive's position. `<div title="@class([Model])">`, `<div title='@style([Model])'>` and `<div title=@class([Model])>` report "must be between a tag's attributes … not in an (unquoted) attribute value". `title="@checked(Model)"` and `<p>@class(...)</p>` are LN109 too. The check is `WritesAttributes(directive, name)`, on both the `class`/`style` and the boolean cases in `BladeEmitter.cs`. |
| **V4-2** (minor): a directive right before `-->` was lexed as text | **VERIFIED** | `<!--@if(Model.Length > 0){{ Model }}@endif-->` builds. With `--><img src=x onerror=alert(1)>` it renders `<!----&gt;&lt;img src=x onerror=alert(1)&gt;-->`: one comment, payload encoded. `@custom-event="b"` and `x-on:custom-event` stay literal attributes. |

### Mutation spot-checks (on a scratchpad copy)

| Mutation | Claimed | Observed |
|---|---|---|
| Both `if (!WritesAttributes(directive, name)) return;` lines removed (no LN109 for the 7 attribute-writing directives) | 78 of 876 (8 V4-1 + 70 matrix) | **78 of 876**: 70 `BladeOutputContextMatrixM10Tests` cells and the 8 `V4_1_*` cases (5 boolean, class/style in an attribute value, style, text/script/comment) |
| `Write(string)` not encoding `'` (`HtmlSpecialChars` without `'`) | 38 matrix cells | **38 of 266**: every single-quoted insertion and `{{ }}` cell, the text cells whose inserted markup has `title='…'`, and every `@push`/`@prepend at the hole` cell |

### Matrix assessment

- **Directive completeness.** `EveryDirectiveHasARule` reads `BladeDirectives.Supported` (`BladeSyntax.cs:307-360`, 50 directives) by reflection. I compared the table with `Constructs` and `WritesNoOutput` by hand: every entry is covered, and the two sets don't overlap. `LeftOut` (`@csrf`, `@method`, … phase 2) is rejected at build time, so it needs no rule. Non-directive outputs are present too: `{{ }}`, `{!! !!}`, `{{ Attributes }}`, the component tag and `{{ Slot }}`. The directive side is complete.
- **Context completeness.**
  - `EveryContextOfTheTrackerHasAPlace` pins the tracker's 7 contexts, and the 11 places cover them, plus the four elements tracked as text and a `text/x-template` script.
  - That is complete with respect to *the tracker's model*. The weakness is the model itself: whether an element is raw text depends on its namespace, which the tracker does not follow (V5-1). The matrix inherits that blind spot, because all its places are in the HTML namespace.
  - I also probed 21 tokenizer edge cases outside the matrix, which all build-fail or encode correctly:
    - `title=''{{ }}` with no space after the value;
    - `title=x"{{ }}"`, `title= {{ }}`, `title = "{{ }}"`;
    - `<div/title=…>`, `b=c=d {{ }}`, `title="a"/{{ }}`, `"…"x="…"`;
    - `<xmp>`, `<plaintext>`, `<noscript>`, `<noembed>`-style raw text;
    - `<script type=module>`, unquoted `type=text/x-template`;
    - `<!-- a -- > … -->`, `<div <!-- {{ }}>`, `<?php … ?>`.
- **Assertion strength.** DOM-structure equality against a harmless payload is the right property for "data cannot add elements, attributes or comments". The 150 encoded cells also check decoded values for echo-type constructs, and the earlier attribute matrix still checks decoded insertion values. Two weaker spots:
  - (nit) A `BuildError` cell passes on `LN109 || any compile error` (`EveryOutputIsEncodedRejectedOrDocumentedRaw`). A typo or unrelated error in a construct's template would also satisfy every build-error cell of that construct. Assert the expected id (LN109, or CS0619 for between attributes) per cell.
  - Structure ignores text-node content, so in the `Script` place a payload that changed JavaScript meaning without adding nodes would pass. That is the inherent limit below, not a matrix defect.
- **Value-level changes without structural change.** I classify each as an engine defect or an inherent HTML-escaping limit:
  - `href="{{ u }}"` with `javascript:alert(1)`, and `style="background:url({{ u }})"` or `@style([u])` with CSS from data. **Inherent:** HTML encoding does not validate URL schemes or CSS. Blade behaves the same, and the spec says so (`blade-dialect.md`, "`{{ }}` still does not make a URL scheme safe").
  - Event-handler attributes already in the template, such as `onclick="go('{{ x }}')"` with `');alert(1);//`. The browser decodes `&#39;` back to `'` before the JavaScript runs. **Inherent**, as in Blade. Insertion (`onclick="@yield('h')"`) behaves exactly like the inline form, because each part is encoded once. The spec covers `<script>` but does not name event-handler attributes (nit: one sentence would help).
  - `<iframe srcdoc="<b>{{ x }}</b>">`. The decoded attribute is parsed again as HTML, so `<img onerror>` from data runs inside the frame. **Inherent** (attribute decoding followed by a second HTML parse), as in Blade, and the spec's "second sink" paragraph covers it. `srcdoc="@yield('s')"` is the same as the inline form.

  None of these is a defect of this engine.

### New findings

#### V5-1 — `<script>`, `<style>`, `<title>`, `<textarea>` inside SVG/MathML are tracked as raw text (minor)

- **Where:** `src/LaraNet.Generators/Views/HtmlContextTracker.cs:448-466` (`EndTag`). `name is "script" or "style" or "textarea" or "title"` switches to `State.RawText` whatever the namespace. In the HTML standard, raw-text and RCDATA tokenizer states are entered only for HTML-namespace elements. Inside `<svg>` or `<math>` (outside an integration point) these elements are foreign, and their content is tokenized as markup. SVG `<title>` is also an HTML integration point, so the tags inside it are HTML.
- **Scenario:** model `string`, value `x onmouseover=alert(1) y`. All of these build without LN109:
  ```
  <svg><title><a href="#" x={{ Model }}>t</a></title></svg>
  <svg><style><rect width=10 class={{ Model }}></rect></style></svg>
  <svg><script><a x={{ Model }}>t</a></script></svg>
  <svg><title>Close<a href="#" title="@json(Model)">x</a></title></svg>
  ```
  - AngleSharp parses the first three as an `<a>`/`<rect>` with `onmouseover=[alert(1)]`.
  - In the fourth, the tracker sees Script/Text rather than a double-quoted attribute, so `@json` is written as plain JSON: `title=""x onmouseover=alert(1) y""`. AngleSharp gives `title=[] | x=[] | onmouseover=[alert(1)] | y""=[]`. That is a breakout from a *quoted* attribute.
  - Fail-safe direction: `<svg><title>t</svg><p class={{ Model }}>` is LN109, because the template ends in RCDATA by the tracker's account.
  - Ordinary SVG is fine: `<svg><title>Icon {{ Model }}</title><path …/></svg>` renders correctly.
- **Expected:** LN109 or HTML-correct tracking. Inside foreign content these elements should be tracked as markup. Either way, unquoted `{{ }}` is LN109 and `@json` in a quoted attribute is HTML-encoded.
- **Fix:**
  - Track an `<svg>`/`<math>` depth (open and close tags, self-closing). While it is above zero, don't enter `RawText` for these four names. Treat `foreignObject` (SVG) and `annotation-xml` / `mi`/`mo`/`mn`/`ms`/`mtext` (MathML) as integration points where HTML rules return.
  - Simplest alternative: report LN109 for any `{{ }}`, `@json` or directive inside a raw-text element that is inside `<svg>`/`<math>`.
  - Add `<svg><title>…</title></svg>`, `<svg><style>` and `<svg><script>` places to the matrix.
- **Status:** CONFIRMED. Severity **minor**: it bypasses the LN109 and attribute-encoding net. But it needs HTML markup *inside* an SVG `<title>`, `<style>` or `<script>`, which hold text, CSS or JavaScript in practice, and nesting tags there has no ordinary use. Blade has no context net at all, so the same templates are unsafe there too. This is a gap in this engine's extra guarantee, not a regression.

### Reruns

| Check | Result |
|---|---|
| Release suite | **876/876 passed** |
| Fuzz seed 1, 3000 iterations | 0 crashes, 0 unmapped (4 mapped CS0246 for `@use(Model)`, unchanged and accepted) |
| Fuzz seed 7, 3000 iterations | 0 crashes, 0 unmapped (2 mapped CS0246, unchanged) |
| Concurrency (`webprobe shared`) | same instance: wrong=0 exceptions=0; new instance per render: wrong=0 exceptions=0 |
| Native AOT proof | publish clean (no warnings); prints `OK: layout, component, loop, stack and @json rendered under Native AOT (single native binary)` |

**Overall: PASS.** V4-1 and V4-2 are VERIFIED. New: **V5-1 (minor)**. Nits: build-error cells should assert the expected diagnostic id, and the spec should name event-handler attributes next to `<script>` as a JavaScript context that HTML encoding does not protect.
