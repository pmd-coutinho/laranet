# Fresh developer log: "Report a problem" page

## Timeline (UTC)

| Time | Event |
|---|---|
| 21:26:55 | Start. Read `src/LaraNet.Core/README.md` and `docs/views/blade-dialect.md`, then the app's routes, web controllers, requests, layout, components and views. |
| 21:27:19 | Wrote all files. First `dotnet build src/PoC.App -c Debug`: succeeded, 0 warnings, 0 errors. |
| 21:27:33 | App started on port 18300; `GET /feedback` rendered the page in the layout (first render). |
| 21:27:50 | All curl checks passed, app stopped, port 18300 free. |
| 21:28:17 | End (log written). |

Total: about 1 minute of wall-clock time (21:26:55 to 21:28:17). This was a single, fast pass: the reading took most of it.

## Build errors

None. The first build succeeded with 0 warnings and 0 errors. No runtime errors either.

## What I did

- `FeedbackRequest` (`IFormRequest`, record with `Email`, `Message`, `Category`), modelled on `LoginRequest`. `Validate()` checks: email required and contains `@`; message required and at most 500 characters; category one of `bug`, `idea`, `other`.
- `FeedbackController`: `Create` renders `Views_Pages_Feedback.Render(request)`; `Store([FromBody] FeedbackRequest form, Request request)` returns `Redirect.Route(request, "feedback.create").With(request, "status", "Thanks, we got your report.")`. The failed-validation redirect is done by the framework (no code needed), as `SessionController`'s comment says.
- Routes in `WebRoutes.cs` inside `router.Web()`, before the `if (!withDatabase) return;` so they work without a database: `GET /feedback` named `feedback.create`, `POST /feedback` named `feedback.store`.
- `<x-panel>`: `@props(string title)`, `<section {{ Attributes.Merge(("class", "panel")) }}>`, an `<h2>` with the title, then `{{ Slot }}`.
- Page `Views/pages/feedback.blade.html`: extends `layouts.app`, title section "Report a problem", reuses the existing `<x-field>` and `<x-textarea>` components (old input + error), a hand-written `<select>` with `@selected(old("category") == "bug")` etc. and its own `@error('category')`.
- Layout nav: `<a href="{{ route("feedback.create") }}">Report a problem</a>`.
- One CSS rule for `.panel`.

## Checks (all passed)

| Check | Result |
|---|---|
| Build | Succeeded, 0 warnings |
| `GET /feedback` | 200, layout, `<title>Report a problem · LaraNet Publishing</title>`, `<h1>Report a problem</h1>`, nav link `/feedback`, panel `<section class="panel feedback">`, hidden `_token` |
| Invalid POST (`email=notanemail`, 501-char message, `category=idea`) with token and Referer | 302 to `/feedback`; the follow-up page shows the email error and the 500-char error under their fields, `value="notanemail"`, the 501-char text in the textarea, and `<option value="idea" selected>` |
| Empty POST (`category=other`) | 302; "The email field is required.", "The message field is required.", `other` selected |
| Invalid category (`hack`) | 302; "The selected category is invalid." |
| POST without `_token` | 419 (CSRF on) |
| Valid POST | 302 to `/feedback`; the next page shows `<p class="flash" role="status">Thanks, we got your report.</p>`; a reload no longer shows it (flash shown once) |
| Cleanup | App process killed, nothing listening on 18300 |

## Unclear, missing or guessed

1. **Where a web form's failed validation goes.** The README says a failed form validation "redirects back with the errors and the old input", but only `SessionController`'s code comment told me the action is then never called, so I needed no `if (!valid)` branch. Worked as expected.
2. **No `<x-select>` component and no dialect example of a `<select>` with old input.** The spec only lists `@selected(...)` in a table. I guessed `<option value="bug" @selected(old("category") == "bug")>`; it worked first time. A one-line example in the spec would remove the guess.
3. **Default category after a failed submit / first visit.** Not specified; with no old input nothing is `selected`, so the browser picks the first option (`bug`). I left it so.
4. **Named route naming convention.** The task says "use the named route" but gives no name. I followed the app's `resource.action` pattern (`posts.create`/`posts.store`): `feedback.create` and `feedback.store`.
5. **Where to add routes so they work without a database.** `WebRoutes.cs` returns early when `!withDatabase`; the routes must go above that line. Clear from the code, not from the docs. Also had to check that `ApiRoutes` does not call `GeneratedRouteRegistry.MapRoutes` (which would also have mapped the new attribute routes as API routes without CSRF). It maps explicitly, so fine, but the README never says that attribute routes are inert unless mapped when you map explicitly; I inferred it.
6. **The README section "HTML responses and error pages" is outdated**: it says "LaraNet has no view engine yet (M10); encode every value with `Html.Encode`", while the end of the same README describes the view engine. Mildly confusing.
7. **README view example uses `Views/posts/create.blade.html` → `Views_Posts_Create`**, the app uses `Views/pages/...` → `Views_Pages_...`. The naming rule is clear enough to derive `Views_Pages_Feedback`.
8. **`Attributes.Merge` signature** (tuples `("class", "panel")`) only appears in the alert example; it was enough.
9. **Whitespace:** `@enderror` swallowed the following newline, so `<button>` is on the same line as the category error. Documented ("one newline right after a directive is dropped"), cosmetic only.
10. **Cookie session size limit (2,800 bytes)** in the README made me check the 500-char message fits in old input; it does (the 501-char text came back intact).

## Files

| File | Status | Lines |
|---|---|---|
| `src/PoC.App/App/Http/Requests/FeedbackRequest.cs` | created | 25 |
| `src/PoC.App/App/Http/Controllers/Web/FeedbackController.cs` | created | 17 |
| `src/PoC.App/Views/components/panel.blade.html` | created | 6 |
| `src/PoC.App/Views/pages/feedback.blade.html` | created | 18 |
| `src/PoC.App/Routes/WebRoutes.cs` | changed (+2) | 38 |
| `src/PoC.App/Views/layouts/app.blade.html` | changed (nav link on line 13) | 27 |
| `src/PoC.App/public/css/app.css` | changed (+1 rule) | 7 |
| `FRESH-DEV-LOG.md` | created | this file |
