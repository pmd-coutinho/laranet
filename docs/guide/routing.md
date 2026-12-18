# Routing and controllers

See [resource controllers and responses](resources.md) for optional parameters, constraints, generated resource tables, keyed and scoped binding, and streaming.

## Controllers and the source generator

Mark a public method with `[Get]`, `[Post]`, `[Put]`, `[Patch]` or `[Delete]` (or `[Route("METHOD", "/template")]`). The generator emits two internal static classes into the `LaraNet.Generated` namespace of your project. A project without route attributes emits neither, and each project only sees its own:

- `GeneratedDispatchers` has one method per action, named `{ControllerClassName}_{ActionName}`, for example `GeneratedDispatchers.HelloController_Show`. Controller class names and action names must therefore be unique as a pair (no overloads, no two `UsersController` classes in different namespaces).
- `GeneratedRouteRegistry.RegisterControllers(IServiceCollection)` registers every controller and every `[Middleware<T>]` type as scoped services. It also registers, by convention, every [route model binder](#route-model-binding) and [resource policy](authentication.md#resource-policies) class in the project (transient); see [Registration by convention](authentication.md#registration-by-convention). `GeneratedRouteRegistry.MapRoutes(IRouter)` maps every attribute route with its attribute middleware.

An action returns `Response`, `Task<Response>` or `ValueTask<Response>`. Its parameters are bound in declaration order:

| Parameter | Bound from |
|---|---|
| `Request` | The current request |
| `CancellationToken` | `request.Aborted`, cancelled when the client disconnects |
| `[CurrentUser] T` | The authenticated user (see [The current user](authentication.md#the-current-user)) |
| `[FromBody] T` | The JSON request body (see [Form requests](validation.md#form-requests)) |
| `[FromQuery] T` | The query string, bound into a class or record (see [Query strings](validation.md#query-strings)) |
| A name that matches a `{parameter}` in the route template (case-insensitive) | The route value. `int`, `long`, `Guid` and `string` are parsed directly. A class type is loaded through [route model binding](#route-model-binding) |
| Any other class or interface type | The request's DI scope (`GetRequiredService<T>()`) |

Route templates support `{name}`, `{id:int}`, `{id:long}`, `{id:guid}` and `{slug:string}`. An `int` parameter accepts `{id}` or `{id:int}`. A value that does not parse (`/issues/abc` for `int id`) returns 404. Prefer the typed constraint: the router then rejects the path before your action is considered.

To see what each route does without reading generated code, run `dotnet run -- route:list -vv` (see [Listing routes](#listing-routes)). To read the generated code itself, keep these properties in the project file (the template adds them) and look under `obj/Generated` after a build:

```xml
<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
<CompilerGeneratedFilesOutputPath>$(BaseIntermediateOutputPath)Generated</CompilerGeneratedFilesOutputPath>
```

### Build and startup diagnostics

Route parameter names are written twice, once in the template and once as the action parameter, so a rename on one side is the most common routing mistake. LaraNet stops it at build time, or at startup for explicitly mapped routes:

| Id | Severity | Meaning |
|---|---|---|
| LN001 | Error | The route template is malformed or uses an unsupported constraint |
| LN002 | Error | The action does not return `Response`, `Task<Response>` or `ValueTask<Response>` |
| LN003 | Error | A route parameter's C# type does not match its constraint, for example `string id` with `{id:int}` |
| LN004 | Error | A scalar parameter (`int id`, `string slug`, …) matches no route parameter, for example after renaming `{id}` to `{issueId}` |
| LN005 | Error | A route parameter is bound by no action parameter while a parameter whose type has a route model binder would come from DI, for example `{id}` with `Issue issue` |
| LN006 | Error | Two actions would generate the same dispatcher name |
| LN007 | Warning | A route parameter is bound by no action parameter and the action takes no `Request`. Add the parameter, read it with `request.RouteParam`, or suppress LN007 (`#pragma warning disable LN007` or `<NoWarn>`) if middleware reads it |
| LN008 | Error | One action has several route attributes that bind its parameters differently, for example `{issue:int}` and `{issue}`. An action has one dispatcher, so every template must bind the same way |
| LN009 | Error | A `[CurrentUser]` parameter has a value type, is the `Request` or `CancellationToken`, or is also `[FromBody]` |
| LN010 | Error | `[Can]` names a parameter the action does not have, for example after renaming `issue`. Write `nameof(issue)` so a rename updates both |
| LN011 | Error | `[Can]` names a parameter it cannot authorize: a nullable one, the `Request`, the `CancellationToken` or the current user |
| LN012 | Warning | Two classes in the project implement the same binder or policy and a route needs it, so neither is registered by convention. Register the one to use and mark the others `[RegisterExplicitly]` |
| LN013 | Error | `[Can]` has a null ability or resource. The route is not generated, so it can never run without its check |
| LN014 | Error | A `[FromQuery]` parameter is not a class or record (`int`, `string`, an enum, a struct, an interface, an abstract class), is the `Request` or `CancellationToken`, is also `[FromBody]` or `[CurrentUser]`, or sets `Name`/`InvalidMessage`, which belong on the members |
| LN015 | Error | A `[FromQuery]` type does not have exactly one public constructor (internal and private constructors are not counted) |
| LN016 | Error | A member of a `[FromQuery]` type has a type the binder does not parse, for example `int[]` or `TimeSpan` |
| LN017 | Error | Two members of a `[FromQuery]` type read the same query key, including two properties whose names differ only in case |
| LN018 | Error | `[FromQuery]` on a member has an empty `Name` or `InvalidMessage` |
| LN019 | Warning | An `init` property of a `[FromQuery]` type has an initializer. The binder always sets `init` properties, so a missing key gives `default`, not the initializer. Use `{ get; set; }` or a constructor parameter default |

`Build()` also checks that every service a mapped generated route resolves is registered: its controller, its DI parameters, its route model binders, its `[Can]` policies and its `[Middleware<T>]` types. A missing one throws `InvalidOperationException` listing each route, the missing service and the call that registers it, instead of failing on the first request. This means an application that maps every generated route must register what every route needs.

When a binder or policy class that implements the missing service exists in the project but the convention skipped it, the message names it and the fix instead of suggesting that you add a class. It covers a class marked `[RegisterExplicitly]`, several classes implementing the same service (LN012), a class with no public constructor, and a private, file-local or generic class. For example:

```text
parameter 'issue' needs a route model binder: IRouteModelBinder<Issue, int> is not registered. IssueBinder implements it but is marked [RegisterExplicitly], so RegisterControllers skips it. Register it with services.AddRouteModelBinder<Issue, int, IssueBinder>(), or remove [RegisterExplicitly] from IssueBinder.
```

Types in these messages are written as in C# and in `route:list -vv`: `IRouteModelBinder<Issue, int>`, not `Int32`.

`Build()` also checks group and global middleware: every type added with `router.Middleware<T>()`, a group's `.Middleware<T>()` or `WithMiddleware(m => m.Use<T>())` must be registered. A missing one throws, naming the middleware, the routes it guards (or "global") and the registration to add, for example `services.AddScoped<T>()`. Without the check, every request through that middleware failed with a logged 500. Middleware added with a hand-written factory (`sp => new MyMiddleware()`) is not checked.

`Build()` also rejects a route that needs a user (`[CurrentUser]` or `[Can]`) when no middleware at all runs before it: no `[Middleware<T>]` on the action or controller, no group middleware and no global middleware. Nothing could call `SetUser`, so every request would get 401. This is a coarse check: it cannot tell authentication middleware from any other, so any middleware on the route, or any global middleware, satisfies it. A route whose middleware does not authenticate still fails closed with 401 at request time.

When a route is mapped explicitly (below), `router.Map`/`Get`/… checks that the template supplies every route value the dispatcher reads and throws `InvalidOperationException` at startup otherwise, naming the route, the action and the fix.

How a failed check is reported depends on which `Build` you call:

- `Build(args)`, which the template uses, keeps the errors in `app.ValidationErrors`. `RunAsync(args)` then writes them to standard error, without a stack trace, and returns with exit code 1 without starting anything:

  ```text
  1 startup check failed, so the application cannot start:

  Some routes resolve services that are not registered, so every request to them would fail:
    GET /widgets (WidgetController.Index): parameter 'store' resolves IWidgetStore from DI, but it is not registered. ...
  ```

  On such an application `app.Kernel` and `RunAsync(port)` throw the same messages, so it can never handle a request. `app.Services` stays usable. Code you put between `Build(args)` and `RunAsync(args)` still runs, so check `app.ValidationErrors` before doing work there. `app.WriteValidationErrors(writer)` writes the same text.
- `Build()` throws the first failed check as an `InvalidOperationException`. Tests and hosts that embed LaraNet use it.

### Mapping routes explicitly

`GeneratedRouteRegistry.MapRoutes` uses the templates in the attributes. To group routes, add prefixes or apply middleware by group, map the generated dispatchers yourself instead:

```csharp
using LaraNet.Generated;

.WithRoutes(routes => routes.Map(router =>
{
    router.Get("/health", GeneratedDispatchers.HealthController_Check);

    router.Prefix("api/v1").Group(api =>
    {
        api.Get("posts/{post}", GeneratedDispatchers.PostController_Show);

        api.Middleware<AuthenticateMiddleware>().Group(secured =>
        {
            secured.Put("posts/{post}", GeneratedDispatchers.PostController_Update);
        });
    });
}))
```

The route parameter names in the explicit template must match the action's attribute template; the startup check enforces it. The action's `[Middleware<T>]` attributes still apply. Middleware used through `.Middleware<T>()` must be registered in DI by you; only `[Middleware<T>]` types are registered by `RegisterControllers`. Groups start from `router.Prefix(...)` or `router.Middleware<T>()`; `IRouter` itself has no `Group` method.

You can also map a plain lambda: `router.Get("/ping", static (services, request) => ValueTask.FromResult(Response.Text("pong")))`.

### Listing routes

The authorization checks live in the generated dispatcher and binders and policies are registered by convention, so the action and the provider no longer show why a request got 401 or 403, or which class serves a service. `route:list -vv` lists it:

```bash
dotnet run -- route:list -vv
```

Without `-vv`, `route:list` prints Laravel's table instead ([console](console.md#built-in-commands)). `--routes`, the flag this listing used before M22, still works as a deprecated alias of `route:list -vv`.

`RunAsync(args, ...)` prints the listing and returns without starting the server or any worker, so the process exits with code 0. The listing is most useful when the application fails its startup checks, so build it with `Build(args)` (the template does). `Build(args)` keeps the validation errors instead of throwing them, and with `route:list -vv`, `RunAsync(args)` prints the listing, then the same errors on standard error, and the process exits with code 1. Exceptions thrown by your own providers or route definitions are not kept.

The listing does not start Kestrel or any worker, but the application is still built: the container is created and every provider's `Register` and `Boot` runs, because the listing shows the real registrations. If `Boot` does work the listing does not need, such as migrating or warming a database or opening connections, skip it when `IsListingRoutes` is true. The property is set on every provider when `Build(args)` sees `route:list` or `--routes`, and is false with `Build()`:

```csharp
using Microsoft.Extensions.DependencyInjection;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Boot(IServiceProvider app)
    {
        if (IsListingRoutes)
            return;   // dotnet run -- --routes: nothing to warm up
        app.GetRequiredService<Database>().Migrate();
    }
}
```

One block per route, in mapping order, covering routes from `MapRoutes`, explicit maps and groups:

```text
PUT /issues/{issue:int}  ->  IssueController.Update
  middleware  Authenticate  attribute  scoped
  user        required: User (401 if no middleware called SetUser)
  can         "update" on issue (Issue)  IResourcePolicy<User, Issue>  -> transient IssuePolicy
  parameter   form   body, IFormRequest   UpdateIssueRequest
              issue  route model {issue}  Issue        via IRouteModelBinder<Issue, int>  -> transient IssueBinder
              store  service              IIssueStore  -> singleton instance of InMemoryIssueStore
  controller  IssueController  scoped
```

- **middleware**: in the order it runs: `global` (`WithMiddleware`), then `route` (a group's `.Middleware<T>()` or middleware passed to `router.Map`), then `attribute` (`[Middleware<T>]`). A 401 that is not `Authentication required.` comes from one of these.
- **user**: `required` means the dispatcher answers 401 when no middleware called `SetUser`; `optional` means a nullable `[CurrentUser]`.
- **can**: each `[Can]` in the order it runs: the ability, the parameter, the policy interface and the class registered for it. A 403 or 409 from a declared policy comes from that class.
- **parameter**: each action parameter and its source. Route models name the binder and the class that serves it; a body says whether it is an `IFormRequest` (validated, 422).
- Each service shows its lifetime, and the implementation when another class serves it: `-> transient IssuePolicy`, `instance of …`, `factory (…)`. `(replaces 1 earlier registration)` means a later registration won, for example an `AddPolicy` singleton after `RegisterControllers`. `NOT REGISTERED` marks a service or middleware that would fail at request time. `Build()` rejects it, so you see it only under `route:list -vv` with `Build(args)`, next to the error that names it. When the project has a class that implements the service but the convention skipped it, the row says so: `NOT REGISTERED (IssueBinder implements it but is marked [RegisterExplicitly], so RegisterControllers skips it)`.

A hand-written handler (a lambda) lists its method, template and middleware, and says the rest is unknown. Middleware added with a custom factory (`sp => new MyMiddleware()`) is listed as `custom factory`.

In code, `app.DescribeRoutes()` returns the same information as `RouteDescription` records (namespace `LaraNet.Core.Routing`), and `app.WriteRoutes(output, errors)` writes the text and any kept validation errors, returning 0 or 1. `app.ValidationErrors` holds the kept errors. Both use reflection over metadata the generator adds to each dispatcher, so call them from tooling or tests, not per request. If your `Program.cs` parses its own arguments, pass the original `args` to `Build(args)` and call `app.RunAsync(args, defaultPort: port)`, or check `Application.IsRouteListingRequested(args)` yourself.

## Route model binding

A class-typed parameter whose name matches a route parameter is loaded through `IRouteModelBinder<TModel, TKey>`. The key type comes from the constraint: `{issue:int}` uses `int`, `{issue}` uses `string`.

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

public sealed class IssueBinder(IIssueStore store) : IRouteModelBinder<Issue, int>
{
    private static readonly Response Missing = Response.Error("Issue not found.", 404).Freeze();

    public ValueTask<Issue?> BindAsync(int id, CancellationToken ct = default)
        => ValueTask.FromResult(store.Find(id));

    public Response NotFoundResponse => Missing;   // optional; the default is a plain-text 404
}

// No registration needed: RegisterControllers registers IssueBinder by convention.

[Get("/issues/{issue:int}")]
public Response Show(Issue issue) => Response.Json(issue, AppJsonContext.Default.Issue);
```

If the binder returns `null`, the dispatcher returns the binder's `NotFoundResponse`, or a plain-text 404 `Not Found` when it has none, without calling the action. Declare the parameter as nullable (`Issue? issue`) to receive `null` and handle the miss yourself.
