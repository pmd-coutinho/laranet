# Middleware

## Middleware

```csharp
using LaraNet.Core.Http;

public sealed class RequireApiKey : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (request.Header("X-Api-Key") is null)
            return Response.Error("API key required.", 401);
        var response = await next(request).ConfigureAwait(false);
        return response.WithHeader("X-Checked", "1");
    }
}
```

Attach middleware in one of three ways:

- `[Middleware<RequireApiKey>]` on a controller class or action. Class middleware runs first. `RegisterControllers` registers the type as scoped. The middleware is part of the generated dispatcher, so it runs however the route is mapped, including explicit `router.Put(...)` maps. It runs after any group or global middleware and before the body is read. Do not also add the same middleware to the route's group, or it runs twice.
- `router.Middleware<RequireApiKey>().Group(...)` or `router.Prefix("x").Middleware<T>()`. You must register `T` yourself; `Build()` reports it when you forget.
- Globally with `Application.Configure().WithMiddleware(m => m.Use<T>())` (scoped) or `m.UseSingleton<T>()`.

Middleware with no per-request fields can be registered as a singleton. Keep per-request data on the `Request` (`SetItem`/`GetItem`) or in locals. Requests and HTTP contexts are pooled and reused.

## Laravel's global stack (M25)

Every application runs Laravel's default global middleware, in Laravel's order, before its own (middleware you add
with `m.Use`/`m.Append` runs after these):

1. `ValidatePathEncoding`: a path that is not UTF-8 is a 400.
2. `TrustProxies`: trusts no proxy until you name one (below).
3. `TrustHosts`: only when you turn it on; never in the `local` and `testing` environments.
4. `HandleCors`: the `cors` configuration file (below).
5. Maintenance mode (`php artisan down`'s `PreventRequestsDuringMaintenance`), when the application uses it.
6. `ValidatePostSize`: a `Content-Length` over the server's body limit (Kestrel's `MaxRequestBodySize`, 30,000,000
   bytes unless you change it) is a 413, before the body is read.
7. `TrimStrings`, then `ConvertEmptyStringsToNull`.

The stack is built once at startup. On a warm request it allocates nothing, `api/*` requests with their CORS header
included.

Change it in `WithMiddleware`:

```csharp
Application.Configure()
    .WithMiddleware(m =>
    {
        m.TrustProxies(at: ["10.0.0.0/8"]);                   // a load balancer
        m.TrustHosts(at: ["example\\.com"], subdomains: true);
        m.ValidatePostSize(ValidatePostSize.ParsePhpSize("8M"));
        m.TrimStrings(except: ["api_key"]);                    // added to password, password_confirmation, current_password
        m.Remove<ConvertEmptyStringsToNull>();
        m.Append(static _ => new RequireApiKey());
    })
```

`ValidatePostSize` never changes the server's limit: raise it (or remove it) on Kestrel, or per endpoint with
`IHttpMaxRequestBodySizeFeature`, and the 413 follows. `m.ValidatePostSize(bytes)` sets a limit of its own, which also
lowers the server's for that request so a chunked body cannot pass it; it does not raise a lower server limit.

`m.Replace<T>(factory)` swaps a default for your own, and `m.UseOnly(...)` replaces the whole list as Laravel's
`$middleware->use([...])` does.

### Trusted proxies

Behind a load balancer the peer is the proxy, and the client's address, scheme and host arrive in `X-Forwarded-*`
headers. Those headers can be forged by anyone, so LaraNet reads them only from a proxy you list, as Laravel does:

- `m.TrustProxies(at: ["10.0.0.1", "10.0.0.0/8", "fd00::/8"])`: addresses and ranges, IPv4 and IPv6.
- `at: ["*"]` or `["REMOTE_ADDR"]`: whatever connects directly. Use it only when nothing but the proxy can reach the
  application.
- `headers:` chooses the `X-Forwarded-*` headers (`For`, `Host`, `Port`, `Proto` and `Prefix` by default, as in
  Laravel; `TrustedHeaders.XForwardedAwsElb` and `XForwardedTraefik` too). `Forwarded` (RFC 7239) is refused at
  startup rather than silently ignored.
- **`X-Forwarded-Prefix`** is the path a proxy removed before forwarding (`/app`). From a trusted peer, and only when
  `XForwardedPrefix` is in `headers:`, its first value becomes part of the request's *base URL*, which every URL
  LaraNet generates starts with: `urls.Route(request, ...)`, `Redirect.Route`, redirects to a fallback, signed URLs
  (signing and checking), pagination links, the intended URL and `@vite` tags. It never changes routing: a route
  matches the path the application receives, so the prefix is not part of it. `request.BaseUrl()` is that path and
  `request.Root()` is the scheme, host, port and base URL (Laravel's `$request->root()`). The value must be a plain
  path, checked as Laravel's `TrustProxies` checks it (every comma-separated value, with the pattern
  `^(/[A-Za-z0-9\-._~%!$&*+;=:@]+)*/?$`): if any value is not a path, the whole header is dropped, as if it had not come.
  `'`, `(`, `)`, `?`, `#`, a space, `\`, `//` and `/app//` are refused there too. LaraNet also refuses, as an extra
  safety check, a dot segment (`..`, `%2e%2e`), an encoded slash or backslash, a bad `%` escape and more than 2,048
  characters; Laravel would keep a dot segment. A signed URL carries the prefix it was signed under and verifies only
  behind it.

  **A trusted proxy must set or clear `X-Forwarded-Prefix`.** A client that reaches the proxy can send its own prefix, and
  one the proxy passes through moves a signature to another route (the signed path is `prefix + path`), as it does in
  Laravel. In nginx, `proxy_set_header X-Forwarded-Prefix "";` clears it, or set the real prefix. Traefik's `StripPrefix`
  sets the real one. An application that is not served under a prefix should leave `XForwardedPrefix` out of `headers:`.
  `app.UsePathBase("/prefix")` works the same way: its `PathBase` is part of the base URL.

From any other peer the headers change nothing: not `ClientIp`, not the scheme (secure cookies, generated URLs, HTTPS
redirects) and not the host. When several proxies append to `X-Forwarded-Proto` or `-Host`, LaraNet takes the rightmost
value, the one your proxy added. Laravel takes the leftmost.

### Trusted hosts

Generated URLs, password-reset links and signed URLs use the request's host. `m.TrustHosts()` answers 404 to any other
host, so a forged `Host` (or a trusted proxy's `X-Forwarded-Host`) cannot get into them. With no `at`, the trusted host
is `app.url`'s host, and its subdomains when `subdomains` is true. Patterns are regular expressions that must match the
whole host. Laravel's match anywhere, so `example\.com` there also trusts `example.com.evil.test`.

### Input normalization

`TrimStrings` trims Laravel's set of whitespace (`Str::trim`) from the query, forms and JSON bodies, nested values too.
It never trims the top-level `password`, `password_confirmation` or `current_password` keys. The except list names
dotted keys, as Laravel's does, so a nested `user.password` is trimmed unless you add `user.password` (or
`*.password`). `ConvertEmptyStringsToNull` makes an empty
JSON string `null` and `request.Query(name)` return null. Typed query and form binding keep `""`, which validation
treats as Laravel treats the null. Neither middleware copies anything when no value changes. Skip either with
callbacks: `m.TrimStrings(skipWhen: [r => r.Path.StartsWith("/webhooks")])`,
`m.ConvertEmptyStringsToNull(except: [...])`.

## Named middleware, groups and priority (M25)

Routes can name middleware, with Laravel's parameters:

```csharp
router.Middleware("auth", "throttle:60,1").Group(api =>
{
    api.Put("/posts/{post}", PostsController_Update, RouteMiddleware.Named("can:update,post"));
});
router.Get("/feed", FeedController_Index, RouteMiddleware.Named("cache.headers:public;max_age=600;etag"));
```

The names are resolved and their parameters parsed once, when the route is mapped. An unknown name fails at startup.
Laravel's aliases are there: `auth`, `auth.basic`, `auth.session`, `cache.headers`, `can`, `guest`,
`password.confirm`, `precognitive`, `signed`, `throttle`, `verified`, and Sanctum's `abilities` and `ability`. Add
your own:

```csharp
.WithMiddleware(m =>
{
    m.Alias("tenant", parameters => _ => new RequireTenant(parameters[0]));   // "tenant:acme"
    m.Group("admin", "auth", "verified", "can:admin");
    m.AppendToGroup("web", static sp => sp.GetRequiredService<TrackVisits>());
    m.Priority(typeof(StartSession), typeof(IAuthenticatesRequests), typeof(ThrottleRequests));
})
```

Route middleware is sorted by Laravel's priority list, and duplicates are removed, as Laravel's `SortedMiddleware` and
`uniqueMiddleware` do. `m.StatefulApi()` adds Sanctum's `EnsureFrontendRequestsAreStateful` to the `api` group, and
`m.ThrottleApi()` adds `throttle:api`.

The `can` alias passes its parameters to the gate as Laravel does: a bound model by name, a quoted name
(`can:create,'post'`) as a string, any other route value as a string, and `null` for a name the route does not have.
With one argument a model's policy decides; with two, the ability's `Define<T1, T2>` gets both. Abilities take at most
two arguments, so a route that names more fails at startup. A parameter bound to no model (a binding that answered
null) is a 404. `route.WithoutMiddleware<T>()` removes middleware added by name too, such as a `can:` or `throttle:`.

### Cache headers

`cache.headers` is Laravel's `SetCacheHeaders`: `public`, `private`, `no_cache`, `no_store`, `max_age=N`,
`s_maxage=N`, `must_revalidate`, `proxy_revalidate`, `immutable`, `last_modified=<unix time>` and `etag`. With `etag`,
a matching `If-None-Match` (or `If-Modified-Since`) gets a 304 with no body. An unknown option is an error at startup.

## CORS (M25)

`HandleCors` reads the `cors` configuration file, Laravel's `config/cors.php`: an [`IConfigFile`](configuration.md) named
`cors` (or `config/cors.json`, see [configuration](configuration.md#config-json)). Its keys, shown as JSON:

```json
{
  "paths": ["api/*", "sanctum/csrf-cookie"],
  "allowed_methods": ["*"],
  "allowed_origins": ["https://app.example.com"],
  "allowed_origins_patterns": [],
  "allowed_headers": ["*"],
  "exposed_headers": [],
  "max_age": 0,
  "supports_credentials": true
}
```

With no file, Laravel's defaults apply: every origin on `api/*` and `sanctum/csrf-cookie`, without credentials. You can
also register a `CorsOptions` in services. A preflight (`OPTIONS` with `Access-Control-Request-Method`) is answered
with a 204 and never reaches your route. An origin that is not allowed gets no CORS headers.

Security differences from Laravel:

- `allowed_origins: ["*"]` with `supports_credentials: true` is refused at startup. Laravel would reflect any origin
  with credentials, which lets any site read your users' data.
- A single allowed origin is sent only to that origin, with `Vary: Origin`. Laravel sends it to every origin.

Error responses get the same headers as any other: an exception, `abort(404)`, a 422 or `ValidatePostSize`'s 413 on a
CORS path is rendered by the exception handler inside `HandleCors`, so a browser on an allowed origin can read it, as
in Laravel. A client that disconnected gets nothing rendered.

`m.SkipCorsWhen(request => ...)` is Laravel's `HandleCors::skipWhen`.

See the [middleware parity table](../parity/middleware.md) for every difference from Laravel.
