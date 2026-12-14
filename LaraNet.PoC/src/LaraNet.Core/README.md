# LaraNet.Core

LaraNet is a Laravel-inspired HTTP framework for .NET 10. It runs directly on Kestrel and provides a radix-tree router, middleware, typed form requests, route model binding, resource policies and background workers. A source generator, bundled in this package, turns attribute-routed controller actions into reflection-free dispatchers at build time.

This package is a proof of concept. It is distributed as a local NuGet package, not from nuget.org.

## Start a project

You need a folder with the three packages: `LaraNet.Core`, `LaraNet.Data` and `LaraNet.Templates`, version 0.4.0-local. Install the project template from that folder once, then create an application. `--feed` takes the folder's absolute path:

```bash
dotnet new install /path/to/packages/LaraNet.Templates.0.4.0-local.nupkg
dotnet new laranet-api -n MyApi --feed /path/to/packages
cd MyApi
dotnet run -- --port 5080          # GET http://localhost:5080/health -> OK
dotnet run -- --routes             # list every route and exit (see Listing routes)
```

To build the packages yourself, run `LaraNet.PoC/scripts/pack-local.sh` in the LaraNet repository. It writes them to `LaraNet.PoC/artifacts/packages`.

The template creates the project file, `Program.cs`, a service provider, a JSON context and a sample controller. `--feed` also writes a `nuget.config` that takes `LaraNet.*` only from the local folder, so a public package with the same name can never be restored. Leave `--feed` out if a `nuget.config` higher up already points at the folder. `--defaultPort` sets the port used when the app starts without `--port`, and `--laranetVersion` the package version.

<details>
<summary>Without the template</summary>

Create `dotnet new console -n MyApi`, then `dotnet add package LaraNet.Core --version 0.4.0-local` with this `nuget.config` next to the project or solution, with `value` set to the packages folder:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="laranet-local" value="/path/to/packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="laranet-local">
      <package pattern="LaraNet.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

Copy `Program.cs` and `AppServiceProvider.cs` from [the minimal application](#the-minimal-application).

</details>

The package brings in the ASP.NET Core shared framework, the source generator and Server GC as the default garbage collector. No other references are needed.

NuGet caches packages by id and version. If you repack the framework without changing the version, clear the cached copy (`dotnet nuget locals global-packages --clear`) or pack a new version.

## The minimal application

```csharp
// Program.cs
using LaraNet.Core.Hosting;
using LaraNet.Generated;   // emitted by the source generator in your project
using MyApi;

var app = Application.Configure()
    .WithProviders(providers => providers.Add(new AppServiceProvider()))
    .WithRoutes(routes => routes.Map(GeneratedRouteRegistry.MapRoutes))
    .Build(args);   // a failed startup check is printed by RunAsync(args) and exits with code 1

await app.RunAsync(args, defaultPort: 8080);   // honours --port 5080 or --port=5080; --routes lists routes and exits
```

```csharp
// AppServiceProvider.cs
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace MyApi;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        GeneratedRouteRegistry.RegisterControllers(services); // controllers, [Middleware<T>] types, binders, policies
        services.AddSingleton<IGreetingService, GreetingService>();
    }

    public override void Boot(IServiceProvider app)
    {
        // Optional. Runs after the container is built.
    }
}
```

```csharp
// HelloController.cs
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace MyApi;

public sealed class HelloController
{
    [Get("/hello/{name}")]
    public Response Show(string name, IGreetingService greetings)
        => Response.Text(greetings.Greet(name));
}
```

`Application.Configure()` builds the container in two phases. Every provider's `Register` runs first, then the container is built, then every provider's `Boot` runs. Both also run under `--routes` (see [Listing routes](#listing-routes), and `IsListingRoutes` to skip `Boot` work there). `WithServices(services => ...)` adds registrations without a provider class. `RunAsync(args, defaultPort)` starts Kestrel on all interfaces and any registered workers, and returns on Ctrl+C or SIGTERM. `RunAsync(port, cancellationToken)` takes the port directly.

### Namespaces

| Namespace | Contains |
|---|---|
| `LaraNet.Core.Hosting` | `Application` |
| `LaraNet.Core.Http` | `Request`, `Response`, `IMiddleware`, `NextMiddleware`, `IFormRequest` |
| `LaraNet.Core.Routing` | `[Get]`/`[Post]`/`[Put]`/`[Patch]`/`[Delete]`, `[FromBody]`, `[Middleware<T>]`, `IRouter`, `IRouteModelBinder<,>`, `AddRouteModelBinder` |
| `LaraNet.Core.Auth` | `[CurrentUser]`, `[Can<TUser>]`, `SetUser`/`GetUser`/`TryGetUser`, `IResourcePolicy<,>`, `PolicyResult`, `IAuthorizationResponses`, `AddPolicy`, `AddAuthorizer`, `AddAuthenticationChallenge`, `request.Unauthenticated()` |
| `LaraNet.Core.Configuration` | `AppConfig` |
| `LaraNet.Core.DependencyInjection` | `ServiceProvider` (base class for providers), `[RegisterExplicitly]` |
| `LaraNet.Generated` (your project) | `GeneratedDispatchers`, `GeneratedRouteRegistry` (both `internal`) |

## Controllers and the source generator

Mark a public method with `[Get]`, `[Post]`, `[Put]`, `[Patch]` or `[Delete]` (or `[Route("METHOD", "/template")]`). The generator emits two internal static classes into the `LaraNet.Generated` namespace of your project. A project without route attributes emits neither, and each project only sees its own:

- `GeneratedDispatchers` has one method per action, named `{ControllerClassName}_{ActionName}`, for example `GeneratedDispatchers.HelloController_Show`. Controller class names and action names must therefore be unique as a pair (no overloads, no two `UsersController` classes in different namespaces).
- `GeneratedRouteRegistry.RegisterControllers(IServiceCollection)` registers every controller and every `[Middleware<T>]` type as scoped services. It also registers, by convention, every [route model binder](#route-model-binding) and [resource policy](#resource-policies) class in the project (transient); see [Registration by convention](#registration-by-convention). `GeneratedRouteRegistry.MapRoutes(IRouter)` maps every attribute route with its attribute middleware.

An action returns `Response`, `Task<Response>` or `ValueTask<Response>`. Its parameters are bound in declaration order:

| Parameter | Bound from |
|---|---|
| `Request` | The current request |
| `CancellationToken` | `request.Aborted`, cancelled when the client disconnects |
| `[CurrentUser] T` | The authenticated user (see [The current user](#the-current-user)) |
| `[FromBody] T` | The JSON request body (see [Form requests](#form-requests)) |
| `[FromQuery] T` | The query string, bound into a class or record (see [Query strings](#query-strings)) |
| A name that matches a `{parameter}` in the route template (case-insensitive) | The route value. `int`, `long`, `Guid` and `string` are parsed directly. A class type is loaded through [route model binding](#route-model-binding) |
| Any other class or interface type | The request's DI scope (`GetRequiredService<T>()`) |

Route templates support `{name}`, `{id:int}`, `{id:long}`, `{id:guid}` and `{slug:string}`. An `int` parameter accepts `{id}` or `{id:int}`. A value that does not parse (`/issues/abc` for `int id`) returns 404. Prefer the typed constraint: the router then rejects the path before your action is considered.

To see what each route does without reading generated code, run `dotnet run -- --routes` (see [Listing routes](#listing-routes)). To read the generated code itself, keep these properties in the project file (the template adds them) and look under `obj/Generated` after a build:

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

Types in these messages are written as in C# and in `--routes`: `IRouteModelBinder<Issue, int>`, not `Int32`.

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

The authorization checks live in the generated dispatcher and binders and policies are registered by convention, so the action and the provider no longer show why a request got 401 or 403, or which class serves a service. `--routes` lists it:

```bash
dotnet run -- --routes
```

`RunAsync(args, ...)` prints the listing and returns without starting the server or any worker, so the process exits with code 0. The listing is most useful when the application fails its startup checks, so build it with `Build(args)` (the template does). `Build(args)` keeps the validation errors instead of throwing them, and with `--routes`, `RunAsync(args)` prints the listing, then the same errors on standard error, and the process exits with code 1. Exceptions thrown by your own providers or route definitions are not kept.

`--routes` does not start Kestrel or any worker, but the application is still built: the container is created and every provider's `Register` and `Boot` runs, because the listing shows the real registrations. If `Boot` does work the listing does not need, such as migrating or warming a database or opening connections, skip it when `IsListingRoutes` is true. The property is set on every provider when `Build(args)` sees `--routes`, and is false with `Build()`:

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
- Each service shows its lifetime, and the implementation when another class serves it: `-> transient IssuePolicy`, `instance of …`, `factory (…)`. `(replaces 1 earlier registration)` means a later registration won, for example an `AddPolicy` singleton after `RegisterControllers`. `NOT REGISTERED` marks a service or middleware that would fail at request time. `Build()` rejects it, so you see it only under `--routes` with `Build(args)`, next to the error that names it. When the project has a class that implements the service but the convention skipped it, the row says so: `NOT REGISTERED (IssueBinder implements it but is marked [RegisterExplicitly], so RegisterControllers skips it)`.

A hand-written handler (a lambda) lists its method, template and middleware, and says the rest is unknown. Middleware added with a custom factory (`sp => new MyMiddleware()`) is listed as `custom factory`.

In code, `app.DescribeRoutes()` returns the same information as `RouteDescription` records (namespace `LaraNet.Core.Routing`), and `app.WriteRoutes(output, errors)` writes the text and any kept validation errors, returning 0 or 1. `app.ValidationErrors` holds the kept errors. Both use reflection over metadata the generator adds to each dispatcher, so call them from tooling or tests, not per request. If your `Program.cs` parses its own arguments, pass the original `args` to `Build(args)` and call `app.RunAsync(args, defaultPort: port)`, or check `Application.IsRouteListingRequested(args)` yourself.

## Requests

```csharp
request.Query("limit");         // the query-string value (repeated values joined with commas), or null
request.QueryValues("tag");     // every value of a repeated key, as StringValues
request.Header("Authorization"); // header value, or null
request.RouteParam("id");       // raw route value, or null
request.Path; request.Method; request.Aborted;
```

## Responses

```csharp
using LaraNet.Core.Http;

Response.Text("OK");
Response.Json(issue, AppJsonContext.Default.Issue);                 // source-generated JSON (recommended)
Response.Json(issue, AppJsonContext.Default.Issue, statusCode: 201)
        .WithHeader("Location", $"/issues/{issue.Id}");
Response.Error("Issue not found.", 404);                           // {"error":"Issue not found."}
Response.ValidationFailed(errors);                                 // 422 {"errors":{"field":["message"]}}
Response.Json(anything);                                           // reflection-based System.Text.Json fallback
Response.Empty(204);
Response.NotFound(); Response.Unauthorized(); Response.Forbidden(); // plain-text bodies
```

`Response.Error` and `Response.ValidationFailed` produce the same JSON shapes as the framework's own 400, 415, 422 and 500 responses, so an API's errors look alike without an error class of your own.

`WithHeader` and `WithStatus` mutate the response in place. A response kept in a `static readonly` field and returned to many requests must be frozen first with `.Freeze()`. Calling `WithHeader` on a frozen response returns a copy.

### JSON metadata

Declare a `JsonSerializerContext` in your project for your request and response types (the template creates `AppJsonContext`):

```csharp
using System.Text.Json.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(CreateIssueRequest))]
public sealed partial class AppJsonContext : JsonSerializerContext;
```

The LaraNet generator looks for `[JsonSerializable]` entries on contexts **in the same project** as the controller. When it finds the body type, the dispatcher reads the body with that metadata. Otherwise it falls back to reflection-based deserialization with web defaults (camelCase, case-insensitive). A context in a referenced class library is not discovered. Types from a referenced library can be listed on a context in your project. Set `PropertyNameCaseInsensitive = true` as above to accept `{"Title": ...}` as well as `{"title": ...}`, like ASP.NET Core's web defaults; without it, property names in request bodies must match the naming policy exactly.

## Form requests

A `[FromBody]` type that implements `IFormRequest` is validated before the action runs:

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

public sealed record CreateIssueRequest(string Title, string? Description) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Title)) errors["title"] = ["The title field is required."];
        return errors.Count == 0 ? null : errors;
    }
}

[Post("/issues")]
public Response Store([FromBody] CreateIssueRequest form, IIssueStore store)
    => ... store.Create(form.Title.Trim(), form.Description) ...;
```

Every non-nullable reference-type member (`string Title`) that JSON can set is never `null` in the action. System.Text.Json does not enforce nullable annotations, so a missing or `null` JSON value still arrives as `null`. After `Validate()`, the dispatcher checks every such member and answers 422 with one entry per `null` member, base type first, in declaration order:

```json
{"errors":{"title":["The title field is required."]}}
```

Everything comes in one response: when `Validate()` returns errors, the 422 holds its keys first, in its order, followed by a required entry for each `null` member whose key `Validate()` did not report. For a key it does report, its message wins, so check a member there to give it your own message. `Validate()` runs first and can still see `null` (`string.IsNullOrWhiteSpace` handles it). For example, with a `Validate()` that checks only the priority, `POST {}` answers `{"errors":{"priority":["..."],"title":["The title field is required."]}}`. The key is the JSON property name the body was read with: `[JsonPropertyName]` if present, otherwise your context's naming policy (`title` with camelCase, `display_name` with snake_case), resolved once on the first failure. A member is checked when the action can read it and JSON can set it:

- a public property with a public `set` or `init`, including record positional properties and those of a base type;
- a property with `[JsonInclude]` and a setter of any accessibility;
- a `[JsonInclude]` field that is not `readonly`. A plain public field is not checked: JSON reads fields only with `[JsonInclude]` or the `IncludeFields` option, so add `[JsonInclude]` to a field you want checked;
- a getter-only property or `[JsonInclude] readonly` field matched by a parameter of the constructor JSON uses. That is the `[JsonConstructor]` one at any accessibility; without it, the public parameterless constructor if there is one (then no parameter binds); otherwise the only public constructor.

The declaration closest to the body type that JSON can see (public, or with `[JsonInclude]`) decides: an `override string Name` of a `string?` base property is required, a `new string? Name` that hides a required base property is optional, and a `private new` member or a field without `[JsonInclude]` leaves the base property visible. An override uses its own JSON attributes, including its own name and ignore condition. These are not checked: nullable (`string?`) and value-type members, members in a `#nullable disable` context, `[JsonIgnore]` and `[JsonExtensionData]` members, and other members JSON never sets (their value comes from your own initializers or constructor). Nested objects and collection elements are not checked, and for a polymorphic body (`[JsonDerivedType]`) only the members of the declared parameter type are: validate the rest in `Validate()`.

Do not turn on `RespectNullableAnnotations` in the JSON options; with it, a missing required field becomes a 400 `Invalid JSON request payload.` instead of a 422 that names the field.

The generated dispatcher returns these responses without calling the action:

| Case | Status | Body |
|---|---|---|
| Content type is not JSON | 415 | `{"error":"Expected a JSON content type."}` |
| Empty body, malformed JSON, trailing data, wrong field types or `null` | 400 | `{"error":"Invalid JSON request payload."}` |
| `Validate()` returns errors | 422 | `{"errors":{"title":["The title field is required."]}}` |
| A non-nullable reference-type member is `null` (also added to `Validate()`'s errors when its key is not there) | 422 | `{"errors":{"title":["The title field is required."]}}` |

A `[FromBody]` type that does not implement `IFormRequest` gets the same 415 and 400 handling but no validation and no `null` check: a missing member arrives as `null` whatever its annotation. Implement `IFormRequest` (with a `Validate()` that returns `null`) to get the check. Parameters are bound in declaration order, which decides which check wins. Put `[FromBody]` before a route-bound model to return 422 before 404, and before services that are expensive to construct (a DbContext, for example) to reject malformed requests before those services are resolved.

## Query strings

Take the query string as a typed object instead of a `Request`. Mark a class or record parameter `[FromQuery]`; the generator emits the code that reads and parses each member:

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

public enum IssueSort { Newest, Oldest }

public sealed record IssueListQuery(
    string? Status,
    [FromQuery(InvalidMessage = "The limit must be an integer between 1 and 100.")] int? Limit,
    IssueSort Sort = IssueSort.Newest,
    [FromQuery(Name = "created_after")] DateOnly? CreatedAfter = null) : IFormRequest
{
    public int ListLimit => Limit ?? 20;   // get-only: computed, not bound

    public Dictionary<string, string[]>? Validate()
        => Limit is < 1 or > 100 ? new() { ["limit"] = ["The limit must be an integer between 1 and 100."] } : null;
}

[Get("/issues")]
public Response Index([FromQuery] IssueListQuery query, IIssueStore store)
    => Response.Json(new IssueList(store.List(query.Status, query.ListLimit)), AppJsonContext.Default.IssueList);
```

**Members.** The type needs exactly one public constructor; internal and private ones are ignored. Its parameters are bound, and so are public properties with a public `set` or `init` accessor that no constructor parameter covers. A positional record and a class with settable properties both work. Get-only properties are not bound. A `required` property is set in the object initializer, like an `init` one.

**Keys.** A member reads the camelCase form of its name (`CreatedAfter` reads `createdAfter`), the same rule as the JSON naming policy. `[FromQuery(Name = "created_after")]` on the member, or on the positional record parameter, changes the key. Keys match case-insensitively. Keys that match no member are ignored.

**Types.** Values are parsed with the invariant culture, so a server culture with a decimal comma changes nothing:

| Member type | Accepts | Default 422 message |
|---|---|---|
| `string` | any value, including the empty string. Only a repeated key fails | `The {key} field may only be given once.` (repeated key) |
| `bool` | `true`, `false`, any case | `The {key} field must be true or false.` |
| `int`, `long` | digits with an optional leading `-`: no `+`, spaces, NUL characters, decimals or thousands separators | `The {key} field must be a whole number.` |
| `decimal` | digits, an optional leading `-` and a decimal point. No `+` or exponent | `The {key} field must be a number.` |
| `double` | digits, an optional leading `-`, a decimal point and an exponent (`1.5e3`, `1e-3`). No leading `+`, `NaN` or infinities | `The {key} field must be a number.` |
| `Guid` | any format `Guid.TryParse` accepts | `The {key} field must be a GUID.` |
| `DateOnly` | `yyyy-MM-dd` | `The {key} field must be a date (yyyy-MM-dd).` |
| `DateTimeOffset` | `yyyy-MM-ddTHH:mm[:ss[.fffffff]]` (one to seven fraction digits) followed by `Z`, an offset written `+hh:mm` or `-hh:mm`, or nothing, which is UTC. `+0100` and a bare trailing `.` are rejected. Send `+` as `%2B`: a raw `+` decodes to a space | `The {key} field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).` |
| an enum | a member name, any case. Numbers and comma lists are rejected. Of names that differ only in case, the first declared wins | `The {key} field must be one of: newest, oldest.` |

The nullable form of each (`int?`, `IssueSort?`) is supported too. Any other member type is a build error (LN016).

**Missing, empty and repeated keys.**

- Leave the key out to use the default. Only an absent key keeps the member's default: `null` for a nullable member, `default` for a non-nullable one, the constructor parameter's default value when it has one (`IssueSort Sort = IssueSort.Newest`), and the property's initializer for a `{ get; set; }` property. A settable property is assigned only when its key is present. An `init` property is always assigned, so its initializer is lost (warning LN019).
- An empty value (`?limit=`) is a value, not a missing key. A string member receives `""`, and `Validate()` decides whether that is allowed. Every other kind fails to parse it and answers 422 with the member's message.
- A repeated key (`?limit=5&limit=6`) is a 422: `The {key} field may only be given once.` Use `request.QueryValues` in an action that takes a `Request` if you need every value.
- A non-nullable `string` member of a type that implements `IFormRequest` is never `null` in the action: when its key is missing, the dispatcher answers 422 `{"errors":{"term":["The term field is required."]}}`, keyed by the query key, as it does for [form request](#form-requests) bodies, in the same response as any other errors. The dispatcher checks readable public properties after construction and validation. A constructor or validator can supply a default. A validator that clears a required property still gets a 422. For a constructor argument with no matching readable property the dispatcher can only check the argument itself. A query type that does not implement `IFormRequest` has no such check, so its non-nullable string receives `null` for a missing key: declare it `string?`, or implement `IFormRequest`.

**Errors.** A value that does not parse, or a repeated key, is a 422 in the shape of `Response.ValidationFailed`, keyed by the query key: `{"errors":{"limit":["The limit field must be a whole number."]}}`. Every member is read first, so one response lists every bad value. `[FromQuery(InvalidMessage = "...")]` on a member replaces both of its messages, the invalid-value one and the repeated-key one, for every member type including `string`. Use it to keep an existing contract, as above, where `limit=abc` and `limit=0` give the same message.

**Validation.** When the type implements `IFormRequest`, `Validate()` runs after binding, **even if binding failed**. A member that did not parse keeps its default, exactly as if its key were missing, which `Validate()` must handle anyway: like a body's `Validate()`, it can see `null` in a non-nullable `string` member (`string.IsNullOrEmpty` handles it) and `default` in a value-type one, so do not dereference a member before testing it. The response holds the keys `Validate()` returned, in its order, followed by the binding errors, then the required entries for missing members whose key is not already there; a binding error replaces `Validate()`'s message for the same key. So `?status=bogus&limit=abc` reports both fields, and the action is never called with an invalid query.

**Order.** The query object is bound where its parameter is declared, like `[FromBody]` and route models:

1. `[CurrentUser]` (401) always comes first, whatever its position, so an anonymous request is rejected before the query is read.
2. Then each parameter in declaration order: the body (415, 400, 422), the query (422) and route models (404). Put `[FromQuery]` before a route model to return the query's 422 without loading the model; put it after `[FromBody]` to let the body's errors win.
3. Then each `[Can]` policy, then the action.

Binding uses no reflection. The generated code reads each key once, parses with spans, and allocates only the query object (and the error dictionary when a value is bad). Look under `obj/Generated` to see it.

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

The dispatcher reads the user before anything else, whatever the parameter order. When the request has no user it returns 401 `{"error":"Authentication required."}` without reading the body, resolving services or calling the action, so a route whose middleware did not authenticate the request fails closed. A route with no middleware at all is rejected when the application is built (see [Build and startup diagnostics](#build-and-startup-diagnostics)). Declare the parameter nullable (`User? user`) for an action that also serves anonymous requests. If the middleware stored a user of another type, the request fails with a 500 whose logged message names both types.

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

To see which class and lifetime serve each binder and policy a route uses, run `dotnet run -- --routes` ([Listing routes](#listing-routes)) instead of reading the generated registry.

## Errors and logging

An unhandled exception in an action or middleware returns `500 {"error":"Internal Server Error"}` with an `X-Correlation-Id` header (the request's own `X-Correlation-Id` if it sent a valid one). The exception is logged through `ILogger<HttpKernel>` when logging is registered, and written to standard error otherwise. A request that matches no route gets a plain-text `404 Not Found`.

## Workers and configuration

- `Application.Configure().WithWorker<TWorker>()` registers an `IHostedService` (for example a `BackgroundService`). `RunAsync` starts it with the server and stops it on shutdown.
- `Application.Configure().WithConfig("appsettings.json")` loads a flat `AppConfig` (inject `AppConfig`). `config.Get("Section:Key")` checks the `SECTION_KEY` environment variable first.

## Testing without a server

`await app.Kernel.HandleAsync(Request.Create("GET", "/hello/ada"), CancellationToken.None)` runs the full pipeline in memory and returns the `Response`. `Request.Create` accepts a body, headers and query values. To test routes that need a user, authenticate through middleware as in production, for example a test middleware that calls `request.SetUser` from a header. A route with no middleware at all fails the startup check above, even if the test sets the user on the `Request` before calling `HandleAsync`.

`GeneratedRouteRegistry` is internal to your application, so a separate test project cannot call it. Put the configuration in a public method of your application and call that from both `Program.cs` and the tests:

```csharp
using LaraNet.Core.Hosting;
using LaraNet.Generated;

public static class App
{
    public static ApplicationBuilder Configure() => Application.Configure()
        .WithProviders(providers => providers.Add(new AppServiceProvider()))
        .WithRoutes(routes => routes.Map(GeneratedRouteRegistry.MapRoutes));
}
```

Alternatively, add `<InternalsVisibleTo Include="MyApi.Tests" />` to the application's project file.

## Publishing

A trimmed self-contained publish (`-p:PublishTrimmed=true`) of the M6 issue tracker builds with no trim warnings and passes its HTTP contract. Core is marked trimmable and annotated: `Response.Json<T>(T, int)` and `Request.JsonAsync<T>` without a `JsonTypeInfo` use reflection and warn under trimming, so pass generated metadata (`AppJsonContext.Default.X`) instead. A Native AOT publish (`-p:PublishAot=true`, linux-x64) of the same sample also builds with no warnings and passes the contract. It starts in about 16 ms and is a single 9 MB file. Publishing needs a native toolchain (clang and `objcopy`), and the binary needs a glibc at least as new as the one it was linked against. A binary linked on NixOS also records a Nix store loader path. LaraNet.Data does not make EF Core AOT-ready: an EF Core application needs a compiled model and must not run migrations from the AOT binary.
