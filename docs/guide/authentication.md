# Authentication and authorization

## Authentication and policies

LaraNet does not ship an authentication scheme. Authenticate in middleware and attach the user to the request:

```csharp
using LaraNet.Core.Auth;
using LaraNet.Core.Http;

public sealed class Authenticate : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var user = Users.FromAuthorizationHeader(request.Header("Authorization"));
        if (user is null)
            return ValueTask.FromResult(request.Unauthenticated());

        request.SetUser(user);
        return next(request);
    }
}
```

`request.Unauthenticated()` returns the same 401 that `[CurrentUser]` and `[Can]` return, so both are defined in one place. To add a challenge header to it, register the scheme in your service provider:

```csharp
using LaraNet.Core.Auth;

services.AddAuthenticationChallenge("Bearer");   // 401 also carries WWW-Authenticate: Bearer
```

### The current user

An action receives the user through a `[CurrentUser]` parameter:

```csharp
using LaraNet.Core.Auth;

[Post("/issues")]
[Middleware<Authenticate>]
public Response Store([CurrentUser] User user, [FromBody] CreateIssueRequest form, IIssueStore store)
    => ...;
```

The dispatcher reads the user before anything else, whatever the parameter order. When the request has no user it returns 401 `{"error":"Authentication required."}` without reading the body, resolving services or calling the action, so a route whose middleware did not authenticate the request fails closed. A route with no middleware at all is rejected when the application is built (see [Build and startup diagnostics](routing.md#build-and-startup-diagnostics)). Declare the parameter nullable (`User? user`) for an action that also serves anonymous requests. If the middleware stored a user of another type, the request fails with a 500 whose logged message names both types.

`request.GetUser<User>()` and `request.TryGetUser<User>(out var user)` still work in actions that take a `Request`, and in middleware.

### Resource policies

A resource policy is a stateless class that decides whether a user may perform an ability on a resource:

```csharp
using LaraNet.Core.Auth;

public sealed class IssuePolicy : IResourcePolicy<User, Issue>
{
    public PolicyResult Authorize(User user, Issue issue, string ability)
        => issue.OwnerId == user.Id ? PolicyResult.Allow() : PolicyResult.Deny("Only the owner can update this issue.");
}
```

`PolicyResult` has `IsAllowed`, `StatusCode` and `Reason`. `PolicyResult.Deny(reason, statusCode)` defaults to 403, and `PolicyResult.Conflict(reason)` uses 409. `RegisterControllers` registers the policy as transient by convention, so it can take scoped services such as a `DbContext` in its constructor. A policy is found by its exact interface: `[Can<User>]` on an `Issue` parameter needs a class that implements `IResourcePolicy<User, Issue>` itself, not `IResourcePolicy<object, Issue>`.

Declare the check on the action with `[Can<TUser>(ability, nameof(parameter))]`:

```csharp
[Put("/issues/{issue:int}")]
[Middleware<Authenticate>]
[Can<User>("update", nameof(issue))]
public Response Update([FromBody] UpdateIssueRequest form, Issue issue, IIssueStore store)
    => ...;   // only runs when IssuePolicy allows "update"
```

The dispatcher binds every parameter, then calls `IResourcePolicy<User, Issue>` with the current user, the bound `issue` and `"update"`. A denial returns `{"error":"<reason>"}` with the policy's status code (403 when the policy returns a status below 400), and the action is not called. The order of checks is fixed: authentication (401), the body (415, 400, 422), route models (404), each `[Can]` in declaration order, then the action. Denial responses are cached per status code and reason, so a policy with constant reasons allocates nothing when it denies. `[Can]` needs a user, so an anonymous request gets the 401 above even without a `[CurrentUser]` parameter. The action can still take `[CurrentUser] User user` if it uses the user.

`[Can]` can authorize a route model, a route value such as `int id`, a `[FromBody]` value or a service parameter. A nullable parameter is rejected at build time (LN011): make the route model non-nullable so a miss returns its 404 before the policy runs.

To check a policy inside an action instead, inject `IResourcePolicy<User, Issue>` (or `IAuthorizer`, registered with `services.AddAuthorizer()`) and map the result yourself:

```csharp
var decision = policy.Authorize(user, issue, "update");
if (!decision.IsAllowed)
    return Response.Error(decision.Reason ?? "Forbidden", decision.StatusCode);
```

### Changing the 401 and denial responses

`services.AddAuthenticationChallenge(scheme)` only adds `WWW-Authenticate` to the default 401. To change the bodies or status codes, register your own `IAuthorizationResponses` singleton. `[CurrentUser]`, `[Can]` and `request.Unauthenticated()` all use it:

```csharp
public sealed class ProblemResponses : IAuthorizationResponses
{
    private static readonly Response Challenge = Response.Error("Sign in first.", 401)
        .WithHeader("WWW-Authenticate", "Bearer").Freeze();

    public Response Unauthenticated(Request request) => Challenge;
    public Response Denied(Request request, PolicyResult decision)
        => DefaultAuthorizationResponses.Instance.Denied(request, decision);
}

services.AddSingleton<IAuthorizationResponses, ProblemResponses>();
```

Freeze any response you cache, as with every shared response. Register only one: the last `IAuthorizationResponses` registration wins, including one from `AddAuthenticationChallenge`.

### Registration by convention

`GeneratedRouteRegistry.RegisterControllers` registers every class in your project that implements `IRouteModelBinder<TModel, TKey>` or `IResourcePolicy<TUser, TResource>`, as transient. Each one is resolved once per use from the request's scope, so scoped dependencies are the request's own. A class qualifies when it is concrete, not generic, accessible from the project (not `private` or `file`), has a public constructor and is not marked `[RegisterExplicitly]`. Classes in referenced projects are not registered.

The registrations use `TryAdd`, so your own registration always wins: one made before `RegisterControllers` is kept, and one made after it is the one the container resolves. Use that to change a lifetime, for example `services.AddPolicy<User, Issue, IssuePolicy>()` for a singleton. When two classes implement the same service, neither is registered; if a route needs that service the build warns (LN012) and `Build()` reports the missing registration. Register the one to use and mark the other `[RegisterExplicitly]` (namespace `LaraNet.Core.DependencyInjection`), which also clears the warning. Mark a class `[RegisterExplicitly]` too when you register it only in some environments.

`services.AddRouteModelBinder<TModel, TKey, TBinder>()` and `services.AddPolicy<TUser, TResource, TPolicy>()` remain available for explicit registration.

To see which class and lifetime serve each binder and policy a route uses, run `dotnet run -- route:list -vv` ([Listing routes](routing.md#listing-routes)) instead of reading the generated registry.

### Gates (M24)

A gate answers abilities that have no resource, or that you prefer to write as a closure: Laravel's `Gate::define`.
Register one for your user type, beside your policies:

```csharp
services.AddGate<User>(gate =>
{
    gate.Before((user, ability) => user.IsAdmin ? true : null);              // null falls through
    gate.Define("view-reports", user => user.Role == "manager");
    gate.Define<Issue>("close", (user, issue) => issue.OwnerId == user.Id
        ? PolicyResult.Allow()
        : PolicyResult.DenyAsNotFound());                                    // 404 instead of 403
    gate.DefineAllowingGuests("view-status", user => true);                  // guests too (Laravel's ?User)
    gate.After((user, ability, result) => result);                           // fills in only a null result
});
```

A callback returns `bool`, a `PolicyResult` or null. `PolicyResult.Allow`, `Denied(message, code)`,
`DenyWithStatus(status)` and `DenyAsNotFound()` are Laravel's `Response` methods.

Gates fail closed:

- an undefined ability is denied;
- a guest reaches only abilities defined `AllowingGuests`;
- an exception thrown in a callback propagates (a 500) and never becomes an allow.

Check abilities from a request:

```csharp
var gate = request.Gate();
if (gate.Denies("view-reports")) { ... }
gate.Authorize("close", issue);            // throws AuthorizationException: 403 or the result's status
gate.Any("view-reports", "export");        // also Allows, Check (all), None, Inspect, Has, ForUser(other)
gate.AllowsFor<Issue>("create");           // a policy ability without a model
```

Outside a request, use `services.GateFor(user)`.

The same check runs everywhere:

- `.Can("view-reports")` on a route or group (Laravel's `can:` middleware);
- `[Can<User>]` and `.Can<User, Issue>(...)`, which now run the gate's `Before` and `After` hooks around the policy;
- `@can` in a view (an `IViewAuthorizer` you register yourself replaces the gate there and answers alone);
- a form request's `Authorize`, which runs after `PrepareForValidation` and before the rules, as in Laravel.

A thrown `AuthorizationException` renders as Laravel does: `{"message": "This action is unauthorized."}`. The route
middleware's denial keeps M4's `IAuthorizationResponses` shape, `{"error": "..."}`. A gate check allocates almost
nothing once warm. The [authorization parity table](../parity/authorization.md) lists every difference.

## Authentication (M17)

Laravel's guards, providers, hashing, remember-me, Sanctum-style API tokens and signed URLs. The [parity table](../parity/auth.md) lists every difference from Laravel 12; the [decision record](../decisions/2026-12-15-m17-auth.md) explains the design. Password reset and email verification come after mail (M18).

Mark the user model `[Authenticatable]` (a partial class). The generator implements Laravel's `Authenticatable` contract and the queries the EF Core provider runs: the identifier is `Id` (int, long, short, Guid or string), the password hash `Password`, the optional remember token `RememberToken`, and every other string property is a credential key, by column name (`email`) or property name (`Email`). `[HasApiTokens]` adds `TokenCan` and `TokenCant`. Mistakes are build errors, LN240 to LN246.

```csharp
[Authenticatable, HasApiTokens]
public sealed partial class User
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string Password { get; set; } = "";
    public string? RememberToken { get; set; }
}

// config/auth.php
services.AddAuth(auth => auth
    .EloquentProvider<AppDbContext, User>()          // LaraNet.Data: provider "users"
    .SessionGuard("web")                              // the default guard
    .TokenGuard("api", hash: true)                    // api_token, stored as SHA-256
    .SanctumGuard());                                 // auth:sanctum
services.AddSanctum(s => s.Stateful.Add("app.example.com"));
services.AddPostgresPersonalAccessTokens();           // LaraNet.Data, or the in-memory store
services.AddSignedUrls();                             // APP_KEY and APP_PREVIOUS_KEYS
```

`AddAuth` registers `Hash` (`IHasher`, bcrypt cost 12 by default, as `config/hashing.php`) and checks the configuration when the application starts. Signing in is `Auth::attempt`:

```csharp
[Post("/login")]
public async Task<Response> Store([FromBody] LoginRequest form, Request request, LoginRateLimiter throttle)
{
    if (await throttle.EnsureIsNotRateLimitedAsync(request, form.Email) is { } locked)
        return await Redirect.Back(request).WithErrors(request, locked).WithInputAsync(request);   // auth.throttle
    if (!await request.Auth().AttemptAsync(Credentials.Of(("email", form.Email), ("password", form.Password)), remember: form.Remember))
    {
        await throttle.HitAsync(request, form.Email);
        return await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans("auth.failed")] }).WithInputAsync(request);
    }
    await throttle.ClearAsync(request, form.Email);
    return Redirect.Intended(request, "/dashboard");
}

[Post("/logout")]
public async Task<Response> Destroy(Request request)
{
    await request.Auth().LogoutAsync();               // rotates the remember token
    request.Session().Invalidate();
    return Redirect.To("/");
}
```

`request.Auth()` has the rest of the facade: `UserAsync`, `CheckAsync`, `IdAsync`, `LoginAsync`, `LoginUsingIdAsync`, `OnceAsync`, `ValidateAsync`, `Guard("api")`, `ViaRemember` and `LogoutOtherDevicesAsync`. On web routes the web group restores the default session guard's user (from the session, then the remember cookie), so `[CurrentUser]`, `[Can]` and `@auth` see it. The events (`Attempting`, `Login`, `Failed`, `Logout`, `Lockout`, ...) go through `IEventDispatcher` when one is registered.

Route middleware, as Laravel's aliases:

```csharp
web.Get("/dashboard", handler, Requires.Auth());                     // auth
web.Get("/login", handler, Requires.Guest());                        // guest
web.Get("/settings", handler, Requires.Auth(), Requires.PasswordConfirm());  // password.confirm
web.Get("/account", handler, Requires.Auth(), Requires.Session());   // auth.session
web.Get("/unsubscribe/{user}", handler, Requires.Signed()).Name("unsubscribe");   // signed
router.Prefix("api").Middleware(sp => sp.GetRequiredService<EnsureFrontendRequestsAreStateful>()).Group(api =>
    api.Get("/posts", handler, Requires.Auth("sanctum"), Requires.Abilities("posts:read")));
```

API tokens are shown once and stored as SHA-256: `var token = await tokens.CreateTokenAsync("users", user.Id.ToString(CultureInfo.InvariantCulture), "cli", ["posts:read"]);` (`PersonalAccessTokens` from DI) then send `token.PlainTextToken` as a Bearer token. Signed URLs: `signer.SignedRoute(request, "unsubscribe", ("user", "1"))` and `signer.TemporarySignedRoute(request, "unsubscribe", TimeSpan.FromMinutes(30), ("user", "1"))` produce the same URLs as Laravel for the same `APP_KEY`.

Set `APP_KEY` (`AppKey.Generate()` makes one): without it, `Build` fails outside a `local`, `development` or `testing` environment (`APP_ENV`, else `DOTNET_ENVIRONMENT`), as Laravel's `MissingAppKeyException`, and warns inside one. Behind a load balancer, list it in `WebOptions.TrustedProxies`: login throttling and `throttle` key guests by `request.ClientIp()`, which reads `X-Forwarded-For` only from a trusted peer. Put `Requires.Auth(...)` before `Throttle.With(...)` so a token user is throttled per user. `Check` refuses a stored hash above `HashingOptions.Limits` (bcrypt cost 16, Argon2 256 MiB, 16 passes, 16 lanes) without hashing it.
