# LaraNet Blade dialect

14 December 2026, revised after the [phase 1 review](../evidence/m10-review/phase1-findings.md) · M10 phases 1 and 2 · Status: implemented. Phase 2 added the browser directives (forms, CSRF, validation errors, old input, flash, named routes, the signed-in user, policies, Vite) on top of M9's browser support.

LaraNet views use Blade's syntax with C# expressions in place of PHP. The source generator compiles each template to a C# class at build time, so a typo in a view fails the build instead of a request. Rendering writes UTF-8 into the response's `PipeWriter` and sends the page when it has fully rendered. It encodes HTML by default and uses no reflection, so views work with trimming and Native AOT.

This document is the contract for the dialect. [Left out](#blade-features-left-out) lists every Blade feature the dialect does not support, with the reason. The [decision record](../decisions/2026-12-14-m10-blade-views.md) explains the design choices.

## Files and names

| Item | Rule |
|---|---|
| Extension | `.blade.html` |
| Location | `Views/` in the project. Set the MSBuild property `LaraNetViewsRoot` to use another folder, or `EnableLaraNetViews=false` to turn views off. |
| View name | The path under `Views/` without the extension, with dots: `Views/posts/index.blade.html` is `posts.index`. |
| Component | A template under `Views/components/`. `components/alert.blade.html` is `<x-alert>`. `components/forms/input.blade.html` is `<x-forms.input>`. `components/card/index.blade.html` is also `<x-card>`. |
| Generated class | `Views_` plus each path segment in PascalCase, joined with `_`, in the project's root namespace: `posts.index` is `MyApp.Views_Posts_Index`, `components.post-card` is `MyApp.Views_Components_PostCard`. Classes are `internal`. Two files that map to the same class name are an error (LN107). |
| Type names | Template expressions resolve names as code in the root namespace does, plus `LaraNet.Core.Views`, plus each `@use`. |

The package's `buildTransitive/LaraNet.Core.targets` adds every `Views/**/*.blade.html` as an `AdditionalFiles` item, exposes `RootNamespace` and `LaraNetViewsRoot` to the generator, and adds the templates to `dotnet watch`.

### Rendering a view

```csharp
// A web route (in router.Web()): Laravel's view()
[Get("/posts")]
public Response Index(Request request) => Views_Posts_Index.Render(request, new PostListPage(...)); // 200, text/html; charset=utf-8
return Views_Errors_Error.Render(request, ErrorPage.For(404, null), statusCode: 404);
return request.View(new Views_Posts_Index(page));                 // the same, from a view instance

// No request: tests, e-mail bodies
return Views_Posts_Index.Render(new PostListPage(...));
string html = ViewRenderer.RenderToString(new Views_Posts_Index(page));
ViewRenderer.Render(new Views_Posts_Index(page), bufferWriter);
```

Each generated class has both `Render(request, model, statusCode = 200)` and `Render(model, statusCode = 200)`; a view without `@model` has them without the model. Use the overload with the request on web routes: it is what gives the [browser directives](#forms-sessions-and-the-signed-in-user) their CSRF token, old input, errors, flash values, user, routes and Vite tags. It renders the view inside the route's middleware into a pooled buffer and returns the HTML response, so:

- an exception in the template becomes the web group's 500 page (with an `X-Correlation-Id`), never part of a page;
- the session is read before `StartSession` saves it, so a flash value is shown once and then gone.

`Render(model)` without a request writes the template into the response body when the kernel writes the response, with no copy. That is after the web middleware, where a failure has no HTML 500 page. So a view that reads the request (`@csrf`, `@error`, `@auth`, `@guest`, `@can`, `@cannot`, `@vite`, or a call of `old`, `route`, `session` or `user`), itself or through its layout, an `@include` or a component, has no usable `Render(model)`: calling it is compile error CS0619, whose message names the view that reads the request and says to use `Render(request, ...)`. The check finds a helper call in the C# tokens (not in strings or comments), so a local delegate named `old` counts too; such a view then needs the request, it is never rendered wrongly. For a view that reads the request, use `ViewRenderer.RenderToString(new Views_X(model))` in tests and e-mail bodies. There, `old()` returns its fallback, `session()`, `@error` and `user<T>()` find nothing, `@auth` and `@can` are false, and `@csrf`, `route()` and `@vite` throw `InvalidOperationException` with a message that says to use `request.View(...)`.

### Error pages

M9's web group renders an HTML page for every error response (400 and above) and every exception: `IHtmlErrorPages.Render(status, request, message)`. To render them with a view, implement it and replace the default:

```csharp
public sealed class ViewErrorPages : IHtmlErrorPages
{
    public Response Render(int statusCode, Request request, string? message)
        => Views_Errors_Error.Render(request, ErrorPage.For(statusCode, message), statusCode);
}

services.Replace(ServiceDescriptor.Singleton<IHtmlErrorPages, ViewErrorPages>());   // after services.AddWeb()
```

`ErrorPage` has `StatusCode`, `Title` ("Forbidden", "Page Expired", ...) and `Message`. The message can contain request data, such as the request path in a 405 message: `{{ }}` encodes it, so never write it with `{!! !!}` or into a raw response. For a 500 the message is always "Something went wrong on our side.", whatever the exception said. Keep the error view free of the app layout's session and auth: a 404 for a URL that matches no route is rendered outside the web group, without a session, and a 500 must still render when the layout itself is what failed.

### Development loop

Under `dotnet watch`, a template edit is applied to the running app by hot reload: about 0.1–0.5 s from saving the file to the new page, with no restart. In a Debug build the generator writes the template's text as string literals, because hot reload cannot apply a second edit of a UTF-8 literal; Release builds write UTF-8 literals. A change to a C# method body (a controller, a value in a model) is also hot reloaded. A change that hot reload cannot apply, such as a new property on a view model, restarts the app (about 8 s in the publishing app). `dotnet watch` asks before it restarts; set `DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1` to restart without asking.

A view instance holds only its model: the render state, including `loop`, is local to each render. A view or its `Response` can be cached and rendered by several requests at once.

### Editor support

| Editor | Highlighting of `.blade.html` | How it was checked |
|---|---|---|
| Any editor, no setup | HTML | Directives and `{{ }}` show as plain text inside HTML. |
| VS Code 1.150 with *Laravel Blade Snippets* (`onecentlin.laravel-blade` 1.38) or *Laravel Blade formatter and syntax* (`amirmarmul.laravel-blade-vscode` 2.0.4) | Blade, after one setting: `"files.associations": { "*.blade.html": "blade" }` | **Verified**: both extensions register the language `blade` for `*.blade.php` only, so the setting is needed. Tokenizing the publishing app's views with each extension's own grammar gives Blade scopes to every directive used (`@extends`, `@section`, `@csrf`, `@method`, `@error`, `@auth`, `@can`, `@props`, `@yield`, `@stack`, and `@model` and `@use` as unknown directives), to `{{ }}` and to `{{-- --}}`. Expressions are tokenized as PHP: member access and calls look right; generics (`user<Author>()`) and `:prop="..."` values on component tags do not. |
| PhpStorm (Blade plugin) | Blade, after adding `*.blade.html` to the Blade file type | From the documentation; not installed on the development machine. Same caveat on expressions. |
| Rider 2026.2, Visual Studio | HTML only | Rider checked: no Blade or PHP plugin is bundled, and the PhpStorm Blade plugin does not install in Rider. Visual Studio from the documentation. |
| Neovim with `tree-sitter-blade` | Blade, after `vim.filetype.add({ pattern = { ['.*%.blade%.html'] = 'blade' } })` | The setting checked: Neovim gives `.blade.html` the filetype `html` by default and `blade` with it. The parser itself was not installed on the development machine. |

Go-to-definition from a template to C# does not exist in any editor. The `#line` mapping does make compiler errors and stack traces point at the template, and `dotnet build` prints them at the template's file, line and column, which editors with a build task can follow.

`.blade.php` was rejected: it would give Blade highlighting with no setup, but it marks the files as PHP, so PHP tooling, linters and GitHub's language statistics would treat C# templates as PHP.

## Output

| Syntax | Behavior |
|---|---|
| `{{ expression }}` | Writes the value HTML-encoded: `&` `<` `>` `"` `'` become `&amp;` `&lt;` `&gt;` `&quot;` `&#039;` (Laravel's `e()`; `&#39;` before M24). `null` writes nothing. Numbers and other `IFormattable` values use the invariant culture. `bool` writes `true` or `false`. See [Where output may go](#where-output-may-go). |
| `{!! expression !!}` | Writes the value without encoding. **The only raw output in the dialect.** |
| `@{{ text }}`, `@{!! text !!}` | Writes `{{ text }}` or `{!! text !!}` as text, for Vue and Alpine templates. Also inside component attribute values. |
| `@verbatim ... @endverbatim` | Writes the content as text. Nothing inside is parsed. |
| `{{-- comment --}}` | Removed at build time. Also inside component attribute values. |
| `@@name` | Writes `@name`. |

### Expressions

`{{ }}`, `{!! !!}` and every directive argument hold **one C# expression** (or, for `@json`, `@class` and `@style`, a C# argument list; for `@foreach` and `@for`, a loop header). The generator parses each one and reports LN100 for anything else, so an expression cannot close the generated call and add statements. Two more rules keep template code inside its expression:

- A `//` comment is LN100: it would comment out the generated code after it. `/* */` comments are allowed, and a `}}` or `)` inside one does not end the echo.
- Names starting with `__` are reserved for the generated code (`__w`, `__ctx`), and using one is LN100. Template code therefore cannot reach the writer, so `{!! !!}` stays the only raw output. The exceptions are calls of the translation helpers `__(...)` and `__html(...)` (see [Translations](#translations)).
- A string takes double quotes, as in C#: Blade's `old('email')` is a character literal with too many characters, and `old('e')` is a character. Both are LN100 at the quote, with a message that says to write `old("email")`. Directive names such as `@error('email')`, `@section('title')` and `@vite('resources/js/app.js')` keep Blade's single quotes, because the generator reads them, not the C# compiler.

### Where output may go

The generator follows the template's HTML (tags, attributes, quotes, comments, `<script>`) to know where each `{{ }}` and `@json` is written, and acts on it.

It also follows the HTML standard's rules for SVG and MathML. Inside `<svg>` or `<math>`, the elements `title`, `style`, `script` and `textarea` hold markup, not raw text, so the tags written in them are tracked as tags. HTML rules return at the integration points: SVG's `foreignObject`, `desc` and `title`, MathML's `mi`, `mo`, `mn`, `ms` and `mtext`, and `annotation-xml` with an HTML encoding. They also return after a tag that leaves foreign content, such as `<p>`, `<div>`, `<span>` or `<font color>`. A template, or a section, push or slot body, must close every `<svg>` and `<math>` it opens (LN109), because the template that continues after it is tracked as HTML. All branches of an `@if` must end with the same SVG or MathML elements open.

The places it acts on:

| Place | `{{ expression }}` | `@json(...)` |
|---|---|---|
| Text, `<style>`, `<textarea>`, `<title>`, comments | encoded | JSON as is |
| Quoted attribute value: `title="{{ x }}"`, `data-x='{{ x }}'` | encoded | JSON, HTML-encoded: its quotes become `&quot;`, which the browser decodes before Alpine, Vue or a script reads the value |
| Unquoted attribute value: `class={{ x }}` | **LN109**: quote the value. Encoding does not stop a space or `=` in the value from adding attributes. | **LN109** |
| Between attributes: `<div {{ Attributes }}>` | only an `AttributeBag`; any other type is compile error CS0619 at the template | **LN109** |
| `<script>` (JavaScript, `module`, `importmap`, JSON data blocks) | encoded as text (use `@json` instead) | JSON as is: it cannot close the script element |
| `<script>` of any other type (`text/x-template`, `text/html`) | as in HTML: its content is markup that Vue or another library parses later, so it is tracked like the rest of the page | as in HTML |

`@class`, `@style`, `@checked`, `@selected`, `@disabled`, `@readonly` and `@required` write a whole attribute (`class="..."`, `checked`), so they are only valid **between a tag's attributes**: `<div @class([...])>`, `<input @checked(x)>`. Anywhere else (an attribute value, quoted or not, text, a script, a comment) they are **LN109**. Inside an attribute value, the quotes they write would end the value, and a space or `=` in the data would add attributes. `{!! !!}` is the one output that is never checked or encoded: the developer's explicit raw opt-in.

The tracker follows the HTML standard's tokenizer for tags, attributes and comments, including comments that close early (`<!-->`, `<!--->`) and the `--!>` ending. `{!! !!}` output is trusted and does not change the tracked context.

#### Branches, loops and bodies

The context is tracked through the template's text, so blocks have rules that keep it known:

- Each branch of `@if`, `@unless`, `@isset`, `@hasSection` and `@sectionMissing` starts from the context before the directive. All branches, including the missing `@else`, must end in the same context; otherwise the closing directive is LN109. `<input @if (x) checked @endif>` is fine: both branches end inside the tag.
- A loop body (`@foreach`, `@forelse` and its `@empty`, `@for`, `@while`) must end in the context it starts in, because the next iteration continues from there (LN109).
- The body of a `@section`, `@push`, `@prepend`, component tag or `<x-slot>` is written somewhere else, so it is tracked from text and must end in text (LN109). A whole template must also end in text, because the template that includes, extends or calls it continues as text.

#### Markup from another template

`@yield`, `@section ... @show`, `@parent`, `@include`, `@stack`, a component tag and `{{ Slot }}` write markup that was checked as text in its own template or body. Where they may go:

| Place | `@yield`, `@show`, `@parent`, `@include`, `{{ Slot }}` | `@stack`, `<x-component>` |
|---|---|---|
| Text, script, comment | written as is | written as is |
| Quoted attribute value: `<body x-data="@yield('alpine')">`, `<html lang="@yield('lang')">` | written in *attribute-value mode*: `{{ }}` encodes as usual, `@json` is HTML-encoded as in an attribute, and `{{ Attributes }}`, `@class` and `@style` throw `InvalidOperationException`, because they write attribute syntax (written directly in an attribute value, `@class` and `@style` are already LN109; the throw covers them in content inserted from another template). The inserted template's own literal text, its tags and quotes included, is HTML-encoded, so it stays text inside the attribute. Only `{!! !!}` is written as is. | **LN109**: a stack is filled before its place is known; a component writes tags. A component inside inserted content is encoded like the rest of it, and a `@stack` inside inserted content throws at render (below). |
| Between attributes or unquoted: `<div @yield('attrs')>`, `class=@yield('cls')` | **LN109** (a slot between attributes is compile error CS0619) | **LN109** |

So a layout can take its Alpine state or its `lang` from a section, and the section's markup, `@json` and `{{ }}` stay inside the attribute.

Each part is encoded once. With layout `<div data-tip="@yield('tip')">` and section `<b title="{{ name }}">hi</b>`, the output is `<div data-tip="&lt;b title=&quot;…&quot;&gt;hi&lt;/b&gt;">`. The browser decodes the attribute to the section's markup as text, `<b title="…">hi</b>`, with `name` in it exactly as the data has it. That matches `title="{{ name }}"` written directly in the layout: the attribute holds the value, not HTML. A script that then parses an attribute as HTML (for example a tooltip library in HTML mode) receives the data unencoded, and must be treated as a second sink, as in Blade. Write a section's text without entities when it is meant for an attribute: `Tom &amp; Jerry` written as template text reads `Tom &amp; Jerry` in the decoded attribute, while `{{ 'Tom & Jerry' }}` reads `Tom & Jerry`.

`{!! !!}` inside a section, partial or slot that is yielded into an attribute is the developer's explicit raw opt-in and is not encoded: `{!! '" onclick="x' !!}` there ends the attribute. Use it only for values that are already valid attribute text.

Stacks and pushes in inserted content:

- A `@stack` written directly in a tag is LN109. A `@stack` inside a section, partial or slot that is then yielded, included or written into a quoted attribute **throws `InvalidOperationException` at render**. A stack's content is written when the page completes, after every push, so it cannot be encoded for the attribute it would land in.
- A `@push` or `@prepend` inside such content is captured as text, not as attribute text, because it is written where the stack is. Attribute-value mode resumes after `@endpush`. So `<script>@stack('js')</script>` gets a working script even when the section that pushed it is yielded into an attribute.

To vary attributes themselves, pass an `AttributeBag` in the model or use a component.

#### What HTML encoding cannot do

HTML encoding keeps data from adding elements, attributes or comments. It does not make data safe in a place where the browser decodes the value and hands it to another language. These are inherent limits of HTML escaping, and Blade has the same ones:

| Place | Why encoding is not enough | Do this instead |
|---|---|---|
| `<script>` content | `{{ }}` there is HTML-encoded, which is not JavaScript escaping. | Use `@json(value)`, which is valid JavaScript and cannot close the element. |
| Event-handler attributes (`onclick`, `onload`, any `on*`) | The browser decodes the attribute before running it, so in `onclick="go('{{ x }}')"` the value `');alert(1);//` becomes code again. | Do not write data into `on*` attributes. Put it in a `data-*` attribute with `{{ }}` and read it from script, or pass it as JSON: `onclick="go(@json(x))"`, `x-on:click="go(@json(x))"`. The JSON is HTML-encoded for the attribute, and once decoded it is a JavaScript string literal. |
| URL attributes (`href`, `src`, `action`, `formaction`, `xlink:href`) | Encoding leaves `javascript:alert(1)` intact. | Build URLs in C#. Check that a URL from data is relative or uses an allowed scheme (`http`, `https`, `mailto`) before it reaches the view, for example with `Uri.TryCreate` and `Uri.Scheme`. Prefer URLs built by the application (routes) to URLs from data. |
| `srcdoc` | The decoded attribute is parsed again as a whole HTML document, so `<img src=x onerror=…>` from data runs inside the frame. | Do not put data in `srcdoc`. Use `src` with a URL of the application that renders the content as a view. |
| CSS: `style="…{{ x }}…"`, `@style([x])`, `url({{ x }})`, `<style>` | Encoding does not stop `;` or `)` from starting other declarations, or `url()` from loading another resource. | Do not put free text in CSS. Choose from fixed classes with `@class`, or check the value against a strict format (a color `#rrggbb`, a number with a unit) in the model. |
| An attribute that a script parses as HTML (tooltips in HTML mode, `innerHTML`) | The browser decodes the attribute, and the script parses the decoded value as HTML. | Treat it as a second sink: pass text and use the library's text mode, or sanitize in the script. |


Two engine types are written by `{{ }}` as HTML: a `Slot` (component content the engine rendered from template output) and an `AttributeBag`, which encodes each value and accepts only valid attribute names: building a bag with a name that is empty or contains whitespace, a control character or `" ' < > / =` throws `ArgumentException`, so a name from data cannot add attributes. Their base class, `HtmlContent`, has a `private protected` constructor, so application code cannot create other trusted HTML. There is no `Html.Raw` or `HtmlString`. M14 adds a third, `TranslatedHtml`, returned only by `__html(...)`: a translation line from the application's `lang/` files with each replacement encoded (see [Translations](#translations)).

### Text that looks like a directive

An `@` starts a directive when an identifier follows it. These stay text:

- `@` followed by a non-letter (`@ `, `@1`);
- an identifier followed by `.`, `:`, `-` or `=`: Alpine and Vue attributes such as `@click="..."`, `@keyup.enter="..."`, `@custom-event="..."` and `@update:value="..."`, and addresses such as `team@json.org`. A comment's end is the exception: in `<!--@if (x)...@endif-->` the `-->` ends the directive name, so `@endif` stays a directive;
- CSS at-rules: `@media`, `@import`, `@keyframes`, `@supports`, `@font-face`, `@charset`, `@layer`, `@container`, `@page`, `@namespace`, `@property`, `@scope`, `@document`, `@viewport`, and the Tailwind directives `@tailwind`, `@apply`, `@theme`, `@utility`, `@variant`, `@source`, `@plugin`, `@config`, `@reference`, `@custom`;
- `@name` right after a letter or digit, when `name` is not a directive (`user@example.com`).

Any other `@identifier` is a build error (LN101). Write `@@name` for the text. **Difference from Blade:** Blade treats every `word@name` as text. LaraNet treats `word@directive` as the directive, so `</li>x@endforeach` works.

### Whitespace

Text is written as it appears. As in Blade, one newline right after a directive is dropped, so a directive on its own line leaves no blank line. The indentation before it stays. A newline after `{{ }}` stays.

## Typing

| Directive | Meaning |
|---|---|
| `@model(Type)` | The view's model type. `Model` has this type in the template, and the generated class takes it in its constructor and `Render`. Without `@model`, the model is `object?` and `Render` takes no model. An unknown type is LN108. Text that is not a C# type is LN100 alone: the view is then compiled untyped, so the compiler adds no errors of its own. |
| `@use(Namespace)`, `@use(Alias = Namespace.Type)` | A `using` directive for the template. |
| `@props(Type name = default, ...)` | A component's props, written as a C# parameter list. See [Components](#components). |

`@model`, `@use`, `@props` and `@extends` must be at the top level of the template.

## Control flow

C# expressions go in parentheses, as in Blade.

| Directive | Generated C# |
|---|---|
| `@if (condition)` ... `@elseif (condition)` ... `@else` ... `@endif` | `if` / `else if` / `else` |
| `@unless (condition)` ... `@else` ... `@endunless` | `if (!(condition))` |
| `@isset(expression)` ... `@else` ... `@endisset` | `if ((expression) is not null)` |
| `@hasSection('name')` ... `@else` ... `@endif` | true when a view or layout defined the section |
| `@sectionMissing('name')` ... `@else` ... `@endif` | the opposite |
| `@foreach (var item in items)` ... `@endforeach` | `foreach`, with `loop` |
| `@forelse (var item in items)` ... `@empty` ... `@endforelse` | `foreach`, with `loop`; the `@empty` branch runs when there were no items |
| `@for (var i = 0; i < n; i++)` ... `@endfor` | `for` |
| `@while (condition)` ... `@endwhile` | `while` |
| `@break`, `@break(condition)`, `@continue`, `@continue(condition)` | `break;`, `if (condition) break;`, ... |

The `@foreach` header is any C# `foreach` header: `var (key, value) in Model.Pairs` and `Post post in Model.Posts` work.

### The `loop` variable

Inside `@foreach` and `@forelse`, `loop` is the innermost loop:

| Member | Value |
|---|---|
| `loop.Index` | zero-based index |
| `loop.Iteration` | one-based number |
| `loop.First`, `loop.Last` | first or last item. `Last` reads one item ahead, so it works on any sequence. |
| `loop.Even`, `loop.Odd` | by `Iteration` |
| `loop.Count`, `loop.Remaining` | needs a collection (`ICollection<T>`, `IReadOnlyCollection<T>` or `ICollection`); throws for other sequences |
| `loop.Depth` | 1 for an outer loop |
| `loop.Parent` | the enclosing loop, or `null` |

A slot's content reads the loop of the template that wrote it. A component does not see its caller's loop. `loop` is a local of each render, so concurrent renders of one view do not share it. Using `loop` in a template that has no `@foreach` is a compile error at the template.

## Layouts

| Directive | Meaning |
|---|---|
| `@extends('layouts.app')` | Render this view inside the layout. The layout receives this view's `Model`. If its `@model` type does not accept it, the compile error is at `@extends`. |
| `@extends('layouts.app', expression)` | Pass the layout another model. |
| `@section('name')` ... `@endsection` | Define a section. |
| `@section('name', expression)` | Define a section whose content is the encoded expression. |
| `@section('name')` ... `@show` | In a layout: define the section and render it here. A view that defines the same section replaces it. |
| `@parent` | Inside a section: render the layout's definition of the same section. |
| `@yield('name')`, `@yield('name', expression)` | Render a section, or the encoded default. |
| `@include('view')`, `@include('view', expression)` | Render another view. Without an expression it receives this view's `Model`. |
| `@push('name')` ... `@endpush` | Add content to a stack. |
| `@prepend('name')` ... `@endprepend` | Add content to the front of a stack. A later `@prepend` goes in front of an earlier one. |
| `@stack('name')` | Render a stack. Not allowed inside `@push` or `@prepend` (LN106). |

A view that `@extends` a layout renders only its sections and pushes. Any other content outside a section is a build error (LN106). Blade would print it before the layout.

Layouts nest: a view can extend a layout that extends another. The view's definition of a section wins. `@parent` walks one level up each time. A chain of `@extends` that comes back to a view (`a` extends `b`, `b` extends `a`, or a view that extends itself) is LN106 at each `@extends` in the cycle; at run time it would recurse until the process ran out of stack. Recursion through `@include` (a tree view including itself) is allowed.

### Sections

A section is compiled to a delegate that writes straight into the output when a layout yields it; Blade instead renders each section to a string first, while the view runs. The content and the order of the output are the same in the common case. The differences, each for a reason:

| Case | LaraNet | Blade | Reason |
|---|---|---|---|
| `@section` inside `@foreach`, `@for`, `@while` | LN106 | allowed; the first iteration's content wins | A section renders after the loop has ended, so it cannot see the loop's variables or `loop` as they were. Loop inside the section instead. |
| `@section` inside another `@section` | LN106 | allowed | The inner section would be defined only when the outer one renders, after a layout may already have yielded it. Define sections side by side. |
| `@section` inside a component, slot or `@push` | LN106 | allowed | Same timing problem. |
| `@section` inside `@if`, `@unless`, `@isset` | allowed; the section can use the variables of the condition (`@if (Model.User is { } user)`) | allowed | |
| A `@push` inside a section | runs when the layout yields the section, so it comes after pushes made outside sections | runs while the view runs, before the layout | Sections are not buffered. Order the pushes explicitly, or push from one place, when the order matters. |

### Stacks and buffering

Nothing is sent to the client until the page has fully rendered. The output is written into the response's `PipeWriter`, which Kestrel sends when the render flushes it at the end. If a template throws, no byte has been sent, so the client gets an empty `500` and never a partial page or the exception text. The whole page is held in Kestrel's memory until then. Rendering asynchronously with a flush every few KiB is the option if pages get large.

A stack may still receive pushes after the point where it is written: a `@push` in the content section reaches a `@stack('styles')` in `<head>`. From the first `@stack` on, the output is collected in pooled buffers instead of the pipe, and the stacks and buffers are written to the pipe in order at the end. All pushes are included, whatever their order. In Blade, a push made after its stack was rendered is lost.

## Components

A component is a template under `Views/components/`. It declares its props:

```blade
{{-- Views/components/alert.blade.html --}}
@props(string type = "info", Slot? title = null)
<div {{ Attributes.Merge(("class", "alert alert-" + type), ("role", "alert")) }}>
    @if (title is not null && title.HasContent)<strong>{{ title }}</strong>@endif
    {{ Slot }}
</div>
```

```blade
<x-alert type="error" :dismissible="Model.CanClose" class="mb-4" data-id="{{ Model.Id }}">
    <x-slot:title>Could not save</x-slot>
    Check the fields below.
</x-alert>
```

| Item | Rule |
|---|---|
| `@props(...)` | A C# parameter list. Each entry becomes a property. An entry without a default is required: leaving it out is LN105. |
| `name="text"` | A string prop, or a bag attribute. `{{ }}` inside the value is interpolated; `@{{ }}` stays text and `{{-- --}}` is removed. For a prop that is not a string this is LN105: write `:name="..."`. |
| `:name="expression"` | A C# expression. A prop gets the value, type-checked by the compiler. A bag attribute gets the text of the value, or a flag for a `bool`. Use single quotes around the value when the expression contains double quotes: `:title='Model.Name ?? "Untitled"'`. |
| `::name="text"` | Passes `:name` through as text (Vue bindings). |
| `name` (no value) | `true` for a `bool` prop, or a valueless bag attribute. |
| Attribute names | `post-id` matches the prop `postId`. A name that is not a valid HTML attribute name (with `/`, `<` or a control character) is LN100. |
| `Attributes` | An `AttributeBag` with every attribute that is not a prop. `{{ Attributes }}` writes them encoded. `Merge(defaults...)` appends `class` and `style` to the defaults and lets the other passed attributes win. `Class(...)` merges conditional classes. `Only`, `Except`, `Has` and `Get` are also available. |
| `Slot` | The content between the tags. Its literal leading and trailing whitespace is removed, as in Blade. `Slot.IsEmpty` is known at build time. |
| Named slots | Declare a `Slot?` prop, fill it with `<x-slot:name>...</x-slot>` or `<x-slot name="name">`. A slot can carry attributes: `<x-slot:footer class="muted">` is `footer.Attributes`. An unknown slot is LN105. |
| Nesting | Components can contain components. A slot renders lazily each time the component writes it. |

The names `Attributes`, `Slot`, `Model`, `loop` and `Execute` cannot be props, nor the helper names `old`, `route`, `session`, `user` and `message`.

## Helpers

| Directive | Output |
|---|---|
| `@class(["p-4", ("font-bold", Model.Active)])` | `class="p-4 font-bold"`, with the classes whose condition is true. An entry is a string or a `(string, bool)` tuple; an entry of another type is a conversion error on that entry. |
| `@style(["color: red", ("font-weight: bold", Model.Active)])` | `style="color: red; font-weight: bold;"` |
| `@checked(condition)`, `@selected(...)`, `@disabled(...)`, `@readonly(...)`, `@required(...)` | The bare attribute name when the condition is true. |
| `@json(value)` | JSON for a `string`, `bool`, `int`, `long`, `double` or `decimal`. |
| `@json(value, AppJsonContext.Default.Type)` | JSON for any other type, through source-generated metadata. Without the metadata, the build fails with a message that says how to fix it. |

`@class`, `@style` and the boolean helpers go between a tag's attributes; anywhere else they are LN109 (see [Where output may go](#where-output-may-go)).

`@json` escapes `<`, `>`, `&`, quotes and non-ASCII inside strings as `\uXXXX`, so in a `<script>` element its output cannot close the element. The quotes that delimit JSON strings are literal, so inside a quoted attribute value (`x-data="{ user: @json(...) }"`) the generator HTML-encodes the JSON as well; in an unquoted value or between attributes `@json` is LN109. See [Where output may go](#where-output-may-go).

## Forms, sessions and the signed-in user

These read the request through M9's web group: render the view with `Render(request, ...)` or `request.View(...)` (see [Rendering a view](#rendering-a-view)).

| Syntax | Behavior |
|---|---|
| `@csrf` | `<input type="hidden" name="_token" value="...">` with the session's CSRF token, which M9's `VerifyCsrfToken` checks on every POST, PUT, PATCH and DELETE (419 otherwise). |
| `@method('PUT')` | `<input type="hidden" name="_method" value="PUT">`. `PUT`, `PATCH` or `DELETE`, in any case; anything else is LN100, since a form can only send GET and POST. |
| `@error('field')` ... `@else` ... `@enderror` | The first validation error of the field, as `message` inside the block. The field is a quoted name or a C# string expression (`@error(name)` in a component). `@error` blocks nest: each sees its own field's message, and the outer message is back after the inner `@enderror`. A section or slot written inside the block sees that block's message wherever it is rendered. A component's own template does not see its caller's message, as in Blade, and its slots always show the caller's message, not the component's. An `@include` sees the message of the block it is in. Outside every `@error`, `message` is empty. |
| `old("field")`, `old("field", fallback)` | The value the user submitted before a failed validation redirected back; otherwise `fallback` (or `null`). Use it in `value="{{ old("title", Model.Title) }}"` and in `<textarea>{{ old("body", Model.Body) }}</textarea>`. M9 never keeps passwords as old input. |
| `session("key")` | A session value, typically a flash message from `.With(request, "status", "Saved.")`: `@if (session("status") is { } status)<p>{{ status }}</p>@endif`. |
| `route("name")`, `route("posts.edit", ("post", post.Slug))` | The URL of a named route (M9's `UrlGenerator`), with each `(name, value)` filling a route parameter or else the query string, URL-escaped. A parameter value of `.` or `..` throws `ArgumentException`: the browser would remove that path segment and go to another URL. A literal name that no route in the project has is LN110 at the template. |
| `user<TUser>()` | The signed-in user as `TUser`, or `null` for a guest or another type. |
| `@auth` ... `@else` ... `@endauth`, `@guest` ... `@endguest` | Whether a user is signed in (M9's session user). |
| `@can("ability", resource)` ... `@else` ... `@endcan`, `@cannot(...)` ... `@endcannot` | Runs the application's policy for the signed-in user, as `[Can]` does on an action. A guest cannot. Needs `services.AddViewUser<TUser>()`, with the user type the `ISessionUserProvider` returns; without it `@can` throws and says so. |
| `@vite('resources/js/app.js')`, `@vite(['resources/css/app.css', 'resources/js/app.js'])` | M9's Vite tags: the dev server's client and entries while `public/hot` exists, otherwise the built files from the manifest (CSS as `<link rel="stylesheet">`, imports as `modulepreload`). Needs `services.AddVite(...)`. |
| `@inertia`, `@inertia('root')` | M11, in the Inertia root view only: the page object as `<script data-page="app" type="application/json">...</script>` followed by `<div id="app"></div>`, or the server-rendered body when SSR is on. The id is one quoted name (a letter, then letters, digits, `-`, `_`, `:` or `.`); anything else is LN100. The JSON escapes `<`, `>`, `&`, quotes and non-ASCII inside strings as `\uXXXX`, and `/` as `\/`, so a prop cannot close the script element. See the [Inertia section of the Core README](inertia.md#inertia). |
| `@inertiaHead` | M11, in the Inertia root view only: the head tags the SSR server returned, or nothing without SSR. It takes no arguments, so `@inertiaHead('x')` writes `('x')` as text. |

`@csrf`, `@method`, `@vite`, `@inertia` and `@inertiaHead` write elements, so they are only allowed in text (LN109 inside a tag, an attribute value, a comment, `<script>`, `<style>`, `<textarea>` or `<title>`). Inside a section, partial or slot that is then written into a quoted attribute, `@vite`, `@inertia` and `@inertiaHead` throw `InvalidOperationException` at render, as `@stack` does; `@csrf` and `@method` are encoded there. `@inertia` and `@inertiaHead` in a view that is not being rendered as the Inertia root view (by `Inertia.Render`'s first, full-page response) also throw `InvalidOperationException`, saying so. The other helpers are C# expressions, so they go anywhere `{{ }}` does and are encoded the same way.

`old`, `route`, `session`, `user` and `message` are members of the generated class, like `Model`. A local of the same name hides the helper, as in any C# method: `@foreach (var user in Model.Users)` works, and `user` in the loop is the loop variable. A prop with one of these names is LN100, because a prop is a property of the same class and would hide the helper in the whole template.

A form with old input and errors, as a component:

```blade
{{-- Views/components/field.blade.html --}}
@props(string name, string label, string? value = null, string type = "text")
<label>{{ label }} <input type="{{ type }}" name="{{ name }}" value="{{ type == "password" ? null : old(name, value) }}" {{ Attributes }}></label>
@error(name)<p class="error" data-field="{{ name }}">{{ message }}</p>@enderror
```

```blade
<form method="post" action="{{ route("posts.update", ("post", Model.Slug)) }}">
    @csrf
    @method('PUT')
    <x-field name="title" label="Title" :value="Model.Title" />
    <label>Status <select name="status">
        @foreach (var status in Model.Statuses)
            <option value="{{ status }}" @selected(old("status", Model.Status) == status)>{{ status }}</option>
        @endforeach
    </select></label>
    @error('status')<p class="error">{{ message }}</p>@enderror
    <button type="submit">Save draft</button>
</form>
```

The action that receives the form takes the form request as `[FromBody] UpdatePostRequest form` on a web route. When its `Validate()` returns errors, M9 redirects back to the form with the errors and the old input before the action runs, so the action handles only valid input. A checkbox keeps its old state the same way: `<input type="checkbox" name="notify" value="1" @checked(old("notify") == "1")>`.

## Translations

M14. The helpers read the translator (`services.AddTranslator(...)`) in the locale of the request the view renders for, which the `SetLocale` middleware chooses. Without a request or without a translator, they use the framework's English lines. See the [parity table](../parity/localization.md) for the lookup rules.

| Syntax | Behavior |
|---|---|
| `__("messages.welcome")`, `__("messages.welcome", ("name", Model.Name))` | The line for the key, with `:name`, `:Name` and `:NAME` replaced. A key with no line gives the key back. `trans(...)` is the same. |
| `trans_choice("messages.apples", count)`, `trans_choice("messages.apples", count, ("color", "red"))` | The pluralized line (`apple\|apples`, `{0} none\|[1,19] some\|[20,*] many`) by the locale's plural rule, with `:count` replaced. The count is a whole number, a fraction or a collection. |
| `@lang('messages.welcome')`, `@lang('messages.welcome', ("name", Model.Name))` | `{{ __(...) }}`. Blade's single-quoted key is accepted and read as PHP reads it: `\'` is a quote, `\\` a backslash, and a `"` inside is allowed (each escape added for C# moves the columns after the key by one in a diagnostic). Replacements are C# `(name, value)` tuples. |
| `@choice('messages.apples', count)` | `{{ trans_choice(...) }}`. |
| `__html("messages.intro", ("name", Model.Name))` | A line with trusted markup (`"Hello <b>:name</b>"`), written as HTML with each replacement HTML-encoded: `{{ __html(...) }}`. A replacement that is itself an `__html(...)` result is written as its HTML, not encoded twice. A missing key calls the missing-key handler once and is written encoded. In a quoted attribute value the whole text is encoded, markup included. The key is checked at build time like `__`. |
| `lang.Locale`, `lang.IsLocale("pt")`, `lang.HtmlLang` | The request's locale. `lang.HtmlLang` is its BCP 47 form (`pt_BR` is `pt-BR`), for `<html lang="{{ lang.HtmlLang }}">`. |
| `lang.Number.Format(n)`, `.Currency(n)`, `.FileSize(n)`, `.ForHumans(n)`, `.Percentage(n)`, `.Ordinal(n)` | Laravel's `Number` helpers in the request's locale. |
| `lang.Date(d).TranslatedFormat("l, j F Y")`, `lang.Date(d).DiffForHumans()` | Carbon's `translatedFormat` and `diffForHumans` in the request's locale. |

Every helper's output is **HTML-encoded**, as `{{ }}` is. Laravel echoes `@lang` and `@choice` raw, which is an XSS hole as soon as a replacement holds input; here they are encoded. `@lang` and `@choice` go wherever `{{ }}` does: text, a quoted attribute value, a script, a comment; an unquoted value or between attributes is LN109.

**A line with markup.** Which form to use:

| The line | Use | Why |
|---|---|---|
| Plain text, with or without replacements | `@lang('key', ...)` or `{{ __("key", ...) }}` | Everything is encoded. |
| Markup of its own (`"Read <a href='/guide'>the guide</a>, :name"`), replacements that can hold input | `{{ __html("key", ("name", Model.Name)) }}` | The line's markup is kept; each replacement is encoded after its `:Name`/`:NAME` form is made. |
| Markup of its own, and replacements that are themselves trusted markup written in the template | `{!! __("key", ("email", "<code>a@b</code>")) !!}` | Laravel's form: the line and every replacement raw. Never pass a value that can hold input. |

The publishing app's home page uses the third form, because its replacement is a `<code>` element written in the template.

A view that uses a helper reads the request, so render it with `Render(request, ...)`, or render it in a chosen locale without a request with `LocalizedViews.RenderToString(view, translator, "pt")` (e-mails, tests). `trans`, `trans_choice` and `lang` are members of the generated class, so a prop with one of these names is LN100. A template local with the name `lang` (`@foreach (var lang in Model.Languages)`, a `@for` variable, a lambda or query parameter) shadows the helper, as a local named `old` or `route` does, and reading it does not make the view read the request.

**Checked at build time.** The LaraNet targets pass `lang/**/*.json` to the generator, with `LaraNetFallbackLocale` (default `en`; `LaraNetLangRoot` moves the folder). For each call of `__`, `trans`, `trans_choice`, `@lang` or `@choice` whose key is a string literal:

- the key must have a line in the fallback locale, in `lang/{fallback}/{group}.json`, `lang/{fallback}.json` or the framework's English lines (`validation.*`, `auth.*`, `pagination.*`, `passwords.*`): otherwise **LN111** at the key;
- when every replacement is a tuple literal with a literal name, each must be one of the line's placeholders, and, once at least one replacement is given, every placeholder must be filled (`count` is supplied by `trans_choice`): a replacement the line does not use, or a placeholder no replacement fills, is **LN112**. With no replacement at all, a colon in the line (`Thanks :D`, `:hover`) is text, because Laravel replaces only the names it is given. A replacement whose value is a function (`("b", (Func<string, string>)(s => ...))`, a lambda or an anonymous method, through a cast or parentheses) is a tag replacement, as Laravel's closure value is: the line must contain `<b>` and `</b>`, and it is not counted as a placeholder;
- every other locale with files must have a line too, with the same placeholders: otherwise **LN113**, a warning, because that locale shows the fallback's line.

The key is the first argument or the one named `key:`. A dotted key below the top level of a group (`{"a": {"b.c": "x"}}`) cannot be reached at run time (as in Laravel), so `messages.a.b.c` is LN111, and so is a key whose value is an empty object. A key built at run time (`__(Model.Title)`), a key with a package namespace (`laranet::dates.ago`) and the files under `lang/vendor/` are not checked. A key that names a group of lines is not an error. A key used only in C# code is not checked. To turn a check off, set `dotnet_diagnostic.LN111.severity = none` (or LN112, LN113) in `.editorconfig`.

## Build errors

Template errors stop the build with a diagnostic at the template's file, line and column. The template with the error is compiled as a stub with the same public shape (untyped when the `@model` itself is invalid), so the compiler does not add follow-on errors for it. LN113 is a warning: the template is compiled as usual.

| Id | Cause |
|---|---|
| LN100 | Malformed syntax: an unclosed `{{`, `{!!`, `{{--`, parenthesis, block or component tag; a stray `@endif`; a `@foreach` or `@for` header that is not one; an echo or directive argument that is not one C# expression; a `//` comment or a `__` name in template code (other than a call of `__(...)`); `@lang` or `@choice` without a key or count; a bad `@model`, `@use` or `@props`; an invalid component attribute name. |
| LN101 | Unknown directive, or a Blade directive the dialect leaves out (the message gives the reason). |
| LN102 | `@extends` or `@include` names a view that does not exist, or a component. |
| LN103 | `<x-name>` with no template under `components/`. |
| LN104 | A template expression uses a member that does not exist: `Model.Titel`, `post.Nmae`. See the note below. |
| LN105 | A component is missing a required prop, gets a text value for a non-string prop, or gets an unknown or repeated slot. |
| LN106 | A directive in the wrong place: `@parent` outside a section, `@break` outside a loop, `@props` in a view, `@model` in a component, content outside sections in a view that `@extends`, a `@section` inside a loop, section, component, slot or push, `@stack` inside `@push`, an `@extends` cycle. |
| LN107 | Two templates generate the same class name. |
| LN108 | The `@model` type was not found. |
| LN109 | Output in a place where encoding cannot make it safe: `{{ }}` in an unquoted attribute value; `@json` in an unquoted value or between attributes; `@yield`, `@show`, `@parent`, `@include` or a slot between attributes or unquoted; `@stack` or a component tag anywhere inside a tag; `@class`, `@style`, `@checked`, `@selected`, `@disabled`, `@readonly` or `@required` anywhere except between a tag's attributes; `@csrf`, `@method`, `@vite`, `@inertia` or `@inertiaHead` anywhere except in text; branches or a loop body that end in a different context; a section, push, component, slot body or template that ends inside a tag, attribute, comment or raw-text element. |
| LN110 | `route("name")` with a literal name that no `.Name("name")` in the project gives a route. The message lists the named routes. LN110 is never reported for a name that exists, so it is checked only when the project's own code is known to give every name. A name counts from every call that binds to `RouteNaming.Name` or `ScopedRouter.Name`: `r.Get(...).Name("x")`, `RouteNaming.Name(r, "x")`, named arguments and `?.`, including routes mapped only under a condition. Nothing is checked, and a wrong name throws at render, when the project names no route; when a name is not a constant or `Name` is used as a method group; or when a referenced assembly other than LaraNet.Core and LaraNet.Data may map routes (its public API takes or returns a `LaraNet.Core.Routing` or `LaraNet.Core.Hosting` type, or implements a routing interface). Routes named through a helper method of your own, `void Named(IRouter r, string n) => r.Name(n)`, turn the check off too. To turn LN110 off, set `dotnet_diagnostic.LN110.severity = none` in `.editorconfig`. |
| LN111 | `__`, `__html`, `trans`, `trans_choice`, `@lang` or `@choice` with a literal key that has no line in the fallback locale (`LaraNetFallbackLocale`, default `en`). The message names the file to add it to. See [Translations](#translations). |
| LN112 | The replacements of a literal key do not match its fallback line: a replacement the line does not use, a tag replacement (a function value) whose `<tag>...</tag>` is not in the line, or, once a replacement is given, a `:placeholder` no replacement fills. Checked only when every replacement is a `("name", value)` tuple with a literal name. |
| LN113 | Warning. Another locale has no line for a literal key, or its line has different placeholders. That locale shows the fallback's line. |
| LN114 | A file under `lang/` is not valid JSON, or its top level is not an object. Reported at the file's line and column. |

Every other C# error in a template expression (a type mismatch, a wrong argument) is reported by the compiler. The `#line` directives place it at the template's file, line and column. Runtime exceptions thrown from a template expression have a stack frame at the template's file and line, for example `at MyApp.Views_Posts_Show.ExecuteCore(ViewContext) in Views/posts/show.blade.html:line 12`.

LN104 is not reported for members of `partial` types, because another source generator may add them (`JsonSerializerContext.Default` comes from the JSON generator). The compiler reports those errors instead, still at the template.

## Blade features left out

Using one of these directives is LN101, with the reason in the message.

| Blade feature | Status and reason |
|---|---|
| `@canany` / `@endcanany` | Left out. Use `@can` with `||` inside one condition, or `@if`. |
| `@error('field', 'bag')`, `$errors`, named error bags | Left out. M9 keeps one error bag per request; read it with `@error`. |
| Guards: `@auth('admin')`, `@guest('admin')` | Left out. M9 has one session user. |
| `csrf_token()`, `csrf_field()`, `method_field()`, `auth()`, `request()` | Left out. Use `@csrf`, `@method`, `user<T>()`, and pass other request values in the view model. |
| `@php` / `@endphp`, `@inject` | Left out. Templates do not run statements or resolve services: compute values in the view model. This keeps templates readable and testable. |
| `@switch`, `@case`, `@default` | Left out. Use `@if`/`@elseif` or a C# `switch` expression in `{{ }}`. |
| `@includeIf`, `@includeFirst` | Left out. Views are checked at build time, so an include cannot be missing. |
| `@includeWhen`, `@includeUnless`, `@each` | Left out. Use `@if`, `@unless` or `@foreach` around `@include`. |
| `@empty(expression)` as a conditional, `@endempty` | Left out. `@empty` only separates the empty branch of `@forelse`. Use `@if`. |
| `@once`, `@pushOnce`, `@prependOnce`, `@pushIf`, `@hasstack` | Not yet. Can be added when a page needs them. |
| `@append`, `@overwrite` (old section endings) | Left out. Use `@endsection` and `@parent`. |
| `@env`, `@production` | Left out. Pass environment-dependent values in the view model. |
| `@session('key')` | Left out. Use `@if (session("key") is { } value)`. |
| `@lang` ... `@endlang` (the block form) | Left out. Use `@lang('key')`. `@lang('key')`, `@choice`, `__()` and `trans_choice()` are supported (M14): see [Translations](#translations). |
| `@dd`, `@dump`, `@fragment`, `@aware`, `@livewire` | Left out. |
| Variables shared from the parent in `@include` | Replaced: an included view receives a typed model, by default the parent's `Model`. |
| `$attributes` forwarding in a component tag (`<x-button {{ $attributes }}>`) | Not supported. Pass attributes by name. |
| Class-based components (a PHP class per component) | Left out. A component is a template with typed `@props`. |
| `<x-dynamic-component>` | Left out. The component must be known at build time. |
| Component namespaces (`<x-package::name>`), `<x:name>` syntax | Left out. |
| Slots inside conditionals | Left out. `<x-slot>` must be a direct child of the component tag. |
| `Html::raw`, `HtmlString`, `Htmlable` | Left out on purpose. `{!! !!}` is the only raw path. |
| View composers, `View::share`, `view()->with()` | Left out. A view gets exactly its model. |
| Rendering by name at runtime (`view('posts.index')`) | Left out. Use the generated class, which the compiler checks. |
| Escaping in `{{ }}` of PHP's `e()` double-encode flag | `{{ }}` always encodes, including existing entities, like Blade's default. |
| Stringable `$slot->isEmpty()` on rendered content | `Slot.IsEmpty` is decided at build time from the literal content. A slot whose expressions render nothing still counts as not empty. |
