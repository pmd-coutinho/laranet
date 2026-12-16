# Inertia

## Inertia

M11 implements the server side of the [Inertia](https://inertiajs.com) v3 protocol, as `inertiajs/inertia-laravel` 3.x does, so a front end written for Laravel's adapter should run unchanged. Only Vue 3 is tested; React and Svelte front ends are untested. The namespace is `LaraNet.Core.Inertia`; `samples/Publishing/Publishing.App` has a working Vue 3 version of its publishing pages under `/inertia`.

**Setup.** Register the services and the middleware, and put the routes in a web group behind it:

```csharp
services.AddVite(new ViteOptions { PublicPath = Path.Combine(AppContext.BaseDirectory, "public") });
services.AddInertia(o => o.JsonTypeInfoResolver = AppInertiaJsonContext.Default);
services.AddInertiaMiddleware<AppInertia>();

router.Web().Middleware<AppInertia>().Group(r => r.Get("/dashboard", ...));

public sealed class AppInertia : HandleInertiaRequests
{
    public override InertiaProps Share(Request request) => base.Share(request).Merge(new AppSharedProps { ... });
    public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
        => static (request, model) => Views_App.Render(request, model);   // Views/app.blade.html
}
```

The middleware mirrors Laravel's `HandleInertiaRequests`: `Version` (default: a hash of the Vite manifest), `Share`, `ShareOnce`, `RootView`, `UrlResolver`, `WithoutSsr`, `WithAllErrors`, `OnEmptyResponse` and `OnRedirectWithFragment`. It answers a stale `X-Inertia-Version` on a GET with `409` and `X-Inertia-Location`, turns `302` after `PUT`, `PATCH`, `DELETE` and `QUERY` into `303` (M9's web group does the same for `PUT`, `PATCH` and `DELETE` redirects returned before the Inertia middleware, as Laravel's global `EnsureGetOnRedirect` does), shares `errors` (the first message per field, or all with `WithAllErrors`) and adds `Vary: X-Inertia`. Validation failures (422) and the 401 login redirect become Inertia redirects with the errors in the session, so `useForm` sees them; the error bag comes from `X-Inertia-Error-Bag`. A CSRF failure (419) is not converted: it renders the error page, an Inertia page when `AddInertiaErrorPages` covers 419. An `Inertia.Render` with an error status (`Inertia.Render(request, page, 404)`) is kept as rendered on first visits and Inertia visits alike; the web group's error pages replace only responses that are not Inertia pages, as in Laravel.

**The root view** is a Blade view with `@inertia` (the page JSON in `<script data-page="app" type="application/json">` and `<div id="app">`) and `@inertiaHead` (the SSR head). Its model is `InertiaRootModel`, which also carries the `viewData` passed to `Render`. See [the Blade dialect](../guide/blade-dialect.md#forms-sessions-and-the-signed-in-user).

**Pages and props.** A page is a `partial` class with `[InertiaPage("Posts/Index")]`. Its public properties are its props, camel-cased as System.Text.Json writes them:

```csharp
[InertiaPage("Posts/Index")]
public sealed partial class PostsIndexPage
{
    public required InertiaProp<ScrollPage<PostRow>> Published { get; init; }   // Inertia.Scroll(...)
    public required DeferProp<IReadOnlyList<DraftRow>?> Drafts { get; init; }   // Inertia.Defer(...)
    public required InertiaProp<PostStats> Stats { get; init; }                 // Inertia.Lazy(...)
}

return Inertia.Render(request, new PostsIndexPage { ... });
```

`Inertia.Lazy` (evaluated only when needed), `Optional`, `Always`, `Defer` (with groups and `rescue`), `Merge`, `DeepMerge` (with `MatchOn`, `Append` and `Prepend`), `Once` (with `As`, `Until` and `Fresh`), and `Scroll` (`ScrollPage<T>` or your own `ScrollMetadata`) produce the same page fields as Laravel: `deferredProps`, `mergeProps`, `prependProps`, `deepMergeProps`, `matchPropsOn`, `scrollProps`, `onceProps`, `sharedProps`, `rescuedProps`. Partial reloads (`X-Inertia-Partial-Data`, `-Except`, `X-Inertia-Reset`, `X-Inertia-Except-Once-Props`) select props the same way and never evaluate a lazy prop they do not send. Untyped props work too: `Inertia.Render(request, "Component", new InertiaProps { ["key"] = value })`.

Also available: `Inertia.Location` (`409` with `X-Inertia-Location`, or a plain redirect), `Inertia.Back`, `Inertia.Share`, `Inertia.EncryptHistory` and `InertiaOptions.EncryptHistory`, `Inertia.ClearHistory`, `Inertia.PreserveBigIntegers` (per response, or `InertiaOptions.PreserveBigIntegers`), `PreserveFragment`, `Inertia.Flash` and `response.InertiaFlash(request, key, value)` (the page's `flash` field), `AddInertiaErrorPages` (an Inertia error page for chosen status codes), and Precognition (`Precognition: true` requests answered with `204` or `422` after binding and validation, the action never runs; `HandlePrecognitiveRequests` adds the headers, as Laravel's middleware does).

**TypeScript types.** The generator writes TypeScript for every page, the `[InertiaSharedProps]` type and the `[InertiaFlashData]` type, including the `InertiaConfig` augmentation, so `usePage().props.auth` and `defineProps<PostsIndexPage>()` are checked by `vue-tsc`. Set `<LaraNetInertiaTypesOutput>resources/js/types/inertia.generated.d.ts</LaraNetInertiaTypesOutput>` in the project file and each build writes the file (only when it changed). Renaming or removing a C# property then fails `vue-tsc` on every page that reads it. A page class that is not `partial`, a duplicate component name, a nested or generic page class, or more than one shared or flash type is a build error (`LN120`–`LN123`).

**Server-side rendering.** `InertiaOptions.Ssr` posts the page to the Node SSR server (`node bootstrap/ssr/app.js`, port 13714 by default) and writes its body and head into the root view. If the server is down, or the bundle is missing while `EnsureBundleExists` is on, the page is rendered on the client, as in Laravel. So is an SSR answer that is not `{"head": [string, ...], "body": string}` or is larger than `Ssr.MaxResponseBytes` (8 MiB by default); the failure is logged. `Except` and `WithoutSsr` match the request path (without the leading `/`), with `*` patterns, as Laravel's `$request->is()` does; they do not match component names. Error pages are rendered with SSR too: they implement `IAsyncHtmlErrorPages`, so waiting for the SSR server does not block a thread.

Differences from Laravel are listed in [the M11 decision record](../decisions/2026-12-15-m11-inertia.md#parity).
