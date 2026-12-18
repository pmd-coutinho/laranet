# Browser routes: sessions, cookies, CSRF and forms

## Browser routes

Browser pages use Laravel's split into `web` and `api` routes. `router.Web()` is a group that runs four middleware before the route's own: `RenderWebErrors` (HTML error pages), `StartSession`, `VerifyCsrfToken` and `AuthenticateSession` (the session user). Every other route is an API route. API routes have no session, cookies or CSRF check, keep their JSON errors and Bearer authentication, and never resolve the web middleware. `router.Api()` is an empty group that makes the split explicit. An allocation test checks that API routes allocate the same with and without web routes in the app.

```csharp
using LaraNet.Core.Web;

services.AddWeb();                              // options, Data Protection keys, cookie session store, error pages
services.AddSessionUsers<SessionAuthors>();     // ISessionUserProvider: turns the stored user ID into a user

router.Api().Group(api => ApiRoutes.Define(api));
router.Web().Group(web =>
{
    web.Get("/login", GeneratedDispatchers.SessionController_Create).Name("login");
    web.Post("/login", GeneratedDispatchers.SessionController_Store).Name("login.store");
    web.Get("/posts/{post}/edit", GeneratedDispatchers.DraftPageController_Edit).Name("posts.edit");
    web.Put("/posts/{post}", GeneratedDispatchers.DraftPageController_Update).Name("posts.update");
});
```

`Build()` reports web routes without `AddWeb()`, and two routes with the same name. The full sample is in [WebRoutes.cs](../../samples/Publishing/Publishing.App/Routes/WebRoutes.cs) and [Controllers/Web](../../samples/Publishing/Publishing.App/App/Http/Controllers/Web/).

### HTML responses and error pages

Pages are normally [views](views.md#server-rendered-views): `Views_Posts_Index.Render(request, model)`. For a small hand-written page, `Response.Html(html, status)` returns `text/html; charset=utf-8`; encode every value with `Html.Encode`. `Html.CsrfField(request)` and `Html.MethodField("PUT")` write the hidden `_token` and `_method` fields.

On web routes `RenderWebErrors` turns an error response (status 400 or above that is not already HTML) into an HTML page, and an unhandled exception into a 500 page with an `X-Correlation-Id`. The 500 page never shows the exception message. It keeps the JSON response when the request expects JSON (`Accept: application/json`, or an `X-Requested-With: XMLHttpRequest` request without a specific `Accept`), as Laravel's `expectsJson()` does. Register your own `IHtmlErrorPages` to change the pages, for example to render them with a view (see [Error pages](../guide/blade-dialect.md#error-pages) in the dialect specification); implement `IAsyncHtmlErrorPages` instead when rendering a page waits on I/O. Inertia responses (`X-Inertia: true`, `X-Inertia-Location`, `X-Inertia-Redirect`) and Precognition answers pass through unchanged. A request that matches no route gets an HTML 404 only when the app has web routes and the request is a `GET` or `HEAD` that accepts `text/html`; API clients still get the plain-text `404 Not Found`.

### Sessions

`request.Session()` works on web routes and throws elsewhere. It offers `Get`, `Put`, `Has`, `Remove`, `Pull`, `Flash` (kept for the next request), `Now`, `Reflash`, `Regenerate`, `Invalidate` and `RegenerateToken`. `request.Old("title")`, `request.Errors()` and `request.Error("title")` read the old input and validation errors flashed by a redirect.

`StartSession` loads the session before the route and saves it after, on every web response. The session cookie (`laranet_session`) is encrypted, `HttpOnly`, `SameSite=Lax` and `Secure` on HTTPS requests. It expires with the idle timeout. Change these in `AddWeb(o => ...)`:

| Option | Default | Meaning |
|---|---|---|
| `IdleTimeout` | 2 hours | Session ends after this long without a request |
| `AbsoluteTimeout` | 12 hours | Session ends this long after it started, whatever the activity. Laravel has no equivalent |
| `SecureCookies` | `SameAsRequest` | `Always` forces `Secure` even when the request looks like plain HTTP |
| `TrustedProxies` | empty | Proxies (`IPNetwork`) whose `X-Forwarded-Proto` and `X-Forwarded-Host` are believed. Behind a TLS-terminating proxy, list it so the request counts as HTTPS: cookies get `Secure` and `Redirect.Back` accepts the browser's `https` `Referer`. Empty ignores forwarded headers from everyone. Still read; since M25 prefer `m.TrustProxies(at: [...])` in `WithMiddleware`, which also sets the client IP ([Middleware](middleware.md#trusted-proxies)) |
| `SameSite` | `Lax` | Blocks cross-site POSTs with the cookie but keeps it on top-level links |
| `MaxRequestBodyBytes`, `MaxFileBytes` | 10 MiB, 5 MiB | Form body and per-upload limits |
| `CsrfExcept` | empty | Paths without CSRF checks; a trailing `*` matches a prefix |
| `KeysDirectory` | none | Where Data Protection keeps keys. Without it, keys live in memory and sessions end when the process restarts. The key files are not encrypted at rest on Linux: anyone who can read the directory can forge session cookies, so restrict its permissions, or register your own `IDataProtectionProvider` that protects keys with a certificate or a key vault |

There are three stores. Each request reads the session once and writes it once; two requests in flight for the same session write last-wins. A save never re-creates a session that was deleted while the request ran: the server stores update an existing session and insert only a new or regenerated ID. When the session is gone, the response sends no session or `XSRF-TOKEN` cookie, so a slow request cannot undo a logout.

- `CookieSessionStore` (the default) keeps the whole session in the encrypted cookie, at most 2,800 bytes before encryption. When a session would be larger, it drops old input first, largest field first, keeping the validation errors. Then it drops the remembered previous and intended URLs, then the errors, and logs a warning. It throws only when the application's own values do not fit. A failed form with a long field (a post body) therefore comes back without that field's old input: use a server-side store for such forms. It cannot revoke a cookie: a copy of a signed-in cookie works until it times out, even after logout. A request in flight during logout also sends its stale session cookie, which can overwrite the logout's cookie in the same browser.
- `PostgresSessionStore` in LaraNet.Data keeps one row per session and deletes the row at logout and at ID regeneration, which revokes the old cookie for good, also for requests already in flight ([LaraNet.Data](database.md#sessions)).
- `InMemorySessionStore` is for tests and single-process demos.

Any other store implements `ISessionStore` and is registered with `services.AddSessionStore<T>()`.

M25 adds the `file` and `redis` stores, typed values, `keep`, `push`, `increment` and `config/session.php`: see [Sessions](sessions.md).

### Cookies

`CookieProtector` uses ASP.NET Core Data Protection as a standalone library (no ASP.NET Core host needed), with one purpose per cookie name, so a value encrypted for one cookie does not decrypt as another. `request.EncryptedCookie(name)` reads an encrypted cookie, and `request.QueueEncryptedCookie(name, value)` sets one on the response. `protector.Sign(name, value)` gives a readable but tamper-proof value. A tampered, truncated or foreign-key cookie reads as missing. `request.Cookie(name)` reads a raw cookie; `response.WithCookie(header)` and `Cookies.Build(...)` write one.

### CSRF

`VerifyCsrfToken` checks `POST`, `PUT`, `PATCH` and `DELETE` on web routes. It accepts the token from the `_token` form field, the `X-CSRF-TOKEN` header, or the `X-XSRF-TOKEN` header carrying the encrypted `XSRF-TOKEN` cookie that axios and Inertia send back. A missing or wrong token returns 419 (the HTML "Page Expired" page, or `{"error":"CSRF token mismatch."}` for JSON requests). The token is compared in fixed time and changes at login and logout. The `XSRF-TOKEN` cookie is not `HttpOnly`, so scripts can read it. A `_token` inside a JSON body is not read.

### Forms and uploads

On web routes a `[FromBody]` `IFormRequest` binds from `application/x-www-form-urlencoded` and `multipart/form-data` as well as JSON. The source generator reuses the query-string binders (same type rules, same messages for bad numbers, enums and repeated keys), and then runs the same `Validate()`. It emits this as a second dispatcher, `{Controller}_{Action}__WebForm`, used only when the action is mapped inside `router.Web()`; the dispatcher you map stays JSON-only, so API routes run exactly the code they ran before. Map the generated dispatcher itself (not a lambda that calls it) for the web route to get form binding. A failed form validation (422) redirects back with the errors and the old input, as Laravel does; a JSON request still gets the 422 JSON. API routes keep their 415 for form bodies.

```csharp
public sealed record CreateDraftRequest(string Slug, string Title, string Body) : IFormRequest { ... }

[Post("/posts")]
public async Task<Response> Store([FromBody] CreateDraftRequest form, [CurrentUser] AuthenticatedAuthor author, Request request) { ... }
```

For files, read the form yourself: `var result = await FormBinding.ReadAsync(request);` returns the `IFormCollection` or the error response (413 over the size limits, 400 for a malformed body). Uploads are streamed by ASP.NET Core's `FormFeature`; files over 64 KiB are buffered to a temporary file, never fully into memory. An `IFormFile` property on an `IFormRequest` is not supported.

An HTML form can only `POST`. Add `_method=PUT`, `PATCH` or `DELETE` (`Html.MethodField("PUT")`) to reach a web route with that method. The spoofed method applies only when the target is a web route, and only from a form `POST`. `X-HTTP-Method-Override` is not supported.

### Redirects and named routes

Name a route with `.Name("posts.edit")` right after mapping it. Inject `UrlGenerator` and call `urls.Route("posts.edit", ("post", slug))`, or `urls.Route(request, "posts.edit", ("post", slug))` to put the request's base URL in front (a trusted proxy's `X-Forwarded-Prefix`, `UsePathBase`; `urls.AbsoluteRoute(request, ...)` adds the scheme and host, as Laravel's `route()` does). Views, `Redirect.Route` and the login redirects use the request form. Values fill `{post}` in the template, are escaped, and extra values go into the query string.

| Helper | Goes to |
|---|---|
| `Redirect.To("/posts")` | A local path. Throws for `//evil.example`, `/\evil.example`, absolute URLs and control characters |
| `Redirect.Away(url)` | An absolute `http`/`https` URL, when you mean to leave the site |
| `Redirect.Route(request, "posts.edit", ("post", slug))` | A named route |
| `Redirect.Back(request, fallback)` | The `Referer` when it has the request's own scheme, host and port (from a trusted proxy's forwarded headers, see `TrustedProxies`), then the last page in the session, then the fallback, then `/` |
| `Redirect.Intended(request, fallback)` | The page that sent the user to sign in |

The previous and intended URLs are stored as the browser sent them, still percent-encoded, so `/a%3Fb` stays one path segment. `Response.Redirect` percent-encodes any non-ASCII character, control or space left in a location, so a redirect can never fail on its `Location` header.

Chain `.With(request, "status", "Saved.")` to flash a message, `.WithErrors(request, errors)` for validation errors, and `await ... .WithInputAsync(request)` for the old input. Old input never contains `_token`, `_method` or any field whose name contains `password`.

### Cookie login

`request.Login(user, userId)` regenerates the session ID (preventing session fixation), regenerates the CSRF token and stores the user ID. `request.Logout()` invalidates the session. On each web request `AuthenticateSession` asks your `ISessionUserProvider` for the user and calls `request.SetUser`, so `[CurrentUser]` and `[Can<TUser>]` work unchanged. With [M17's guards](authentication.md#authentication-m17) (`services.AddAuth`), the session guard does this instead. A 401 on a web route redirects to the route named `login` (option `LoginRouteName`) and remembers the page for `Redirect.Intended`; a JSON request keeps its 401.

### Static files and Vite

```csharp
services.AddStaticFiles(Path.Combine(AppContext.BaseDirectory, "public"));
services.AddVite(new ViteOptions { PublicPath = Path.Combine(AppContext.BaseDirectory, "public") });
```

Static files are served only for `GET` and `HEAD` requests that match no route, so they cost routed requests nothing. Responses have a strong `ETag`, `Last-Modified` and `304 Not Modified`. Files under `/build/assets/` (Vite's hashed output) are cached for a year as `immutable`; other files revalidate. A `.br` or `.gz` file next to the original is sent when the client accepts it, with `Vary: Accept-Encoding`. Paths with `..`, hidden segments, backslashes or unknown file types return 404. Range requests are not supported.

`vite.Tags("resources/js/app.js")` writes the `<script>`, `<link rel="modulepreload">` and stylesheet tags from `public/build/manifest.json`. When `public/hot` exists (written by `laravel-vite-plugin`) or `DevServerUrl` is set, it points at the Vite dev server instead. `ViteDevProxy` forwards Vite's own paths (`/@vite/`, `/resources/`, `/node_modules/` and similar) to the dev server. It forwards the path still percent-encoded and refuses (400) one whose decoded form holds `?` or `#`. It forwards only requests from a loopback address that are addressed to a loopback host, as Vite's own `server.allowedHosts` does. A client on the network can send any `Host`, so the host list is not an access control: to serve other machines on purpose (a dev container), set `ViteOptions.ProxyAllowRemoteClients` and list the names in `ProxyAllowedHosts`. A `public/hot` file left in a deployment turns the proxy on, so never ship one.

Since M25 the HMR WebSocket is proxied too, so a page served by LaraNet reloads live while `vite dev` runs. `ViteHmrProxy` takes a WebSocket upgrade that asks for Vite's `vite-hmr` (or `vite-ping`) subprotocol on the application's own port. It connects only to `DevServerUrl` and takes the same clients and hosts as the HTTP proxy. It also checks the WebSocket's `Origin`: it must have the request's scheme and port, and the page's own host or an allowed host, so another site, another app on another port of `localhost`, or a sandboxed page (`Origin: null`) cannot open it. It answers 403 otherwise, and 502 when the dev server is down. `AddVite` registers the HMR proxy only in the `local` and `development` environments (never in `staging`, `testing`, `production` or an application without an environment, whatever `public/hot` says) and the HTTP proxy in no environment named `production`; both stay idle while no dev server is configured. A proxied socket is closed after `ViteOptions.HmrIdleTimeout` without traffic (one hour) and after `HmrMaxLifetime` (twelve hours); `null`, zero or more than about 49.7 days (`TimeSpan.FromDays(365)`) means no limit; Vite's client then reloads the page. Leave `server.hmr` in `vite.config.js` at its default, or point `clientPort` at the application's port.

### Hosting

Everything above runs on raw Kestrel and through `--aspnet-host`; the browser tests run both. LaraNet does not use ASP.NET Core's session, antiforgery, static file or cookie authentication middleware on either host. It reuses these ASP.NET Core pieces as libraries: Data Protection, `FormFeature`/`FormReader`, `SetCookieHeaderValue`, `FileExtensionContentTypeProvider`, `SendFileAsync` and `HtmlEncoder`.
