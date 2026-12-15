# LaraNet.Core

LaraNet is a Laravel-inspired HTTP framework for .NET 10. It runs directly on Kestrel and provides a radix-tree router, middleware, typed form requests, route model binding, resource policies and hosted background services (`WithWorker<T>()`). It has no job queue yet: the reliable notification delivery in the sample app is app code ([parity report](../../docs/parity/overview.md)). A source generator, bundled in this package, turns attribute-routed controller actions into reflection-free dispatchers at build time.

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

A `[FromBody]` type that implements `IFormRequest` is validated before the action runs. Declare Laravel's rules in `Rules()` ([Validation](#validation)); a hand-written `Validate()`, shown here, is the escape hatch for checks no rule covers:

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

A `[FromBody]` type that does not implement `IFormRequest` gets the same 415 and 400 handling but no validation and no `null` check: a missing member arrives as `null` whatever its annotation. Implement `IFormRequest` (no member is required) to get the check. Parameters are bound in declaration order, which decides which check wins. Put `[FromBody]` before a route-bound model to return 422 before 404, and before services that are expensive to construct (a DbContext, for example) to reject malformed requests before those services are resolved.

## Validation

Laravel 12's validator, ported: all 109 built-in rules, Laravel's string syntax, the typed `Rule` builder and M14's messages. The [parity table](../../docs/validation/parity.md) lists every rule and every difference from Laravel. A form request declares its rules, and the generated dispatcher runs them for JSON bodies, `[FromQuery]` objects and HTML forms:

```csharp
using LaraNet.Core.Http;
using LaraNet.Core.Validation;

public sealed record CreateIssueRequest(string Title, string? Description, string Priority, List<LineItem>? Lines)
    : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|between:3,120",
        ["description"] = "nullable|string|max:2000",
        ["priority"] = ["required", Rule.In("low", "normal", "high")],
        ["lines.*.sku"] = "required_with:lines|regex:/^[A-Z]{3}-\\d+$/",
    };

    public IReadOnlyDictionary<string, string>? Messages() => new Dictionary<string, string>
    {
        ["title.required"] = "Give the issue a title.",
    };

    public void PrepareForValidation(ValidationArray data)
    {
        if (data["title"] is string title) data["title"] = title.Trim();
    }
}

public sealed record LineItem(string Sku, int Quantity);
```

- The rules see the bound form by JSON name (camelCase, `[JsonPropertyName]` or `[FromQuery(Name)]`). A `null` member is a missing key. Generated code builds the data, without reflection. `confirmed` reads `{key}_confirmation`, so name that member `[JsonPropertyName("password_confirmation")]`.
- The form itself is not filtered: a member excluded by `exclude_*`, or with no rule, still holds what the client sent. Read data that must be validated from `request.Validated()`, as Laravel apps read `$request->validated()`.
- `Attributes()`, `StopOnFirstFailure` and `WithValidator(v)` (Laravel's `after` hooks) are optional. A `Validate()` still runs after the rules, and its errors are appended to theirs.
- `request.Validated()` returns `validated()`.
- A precognitive request (`Precognition: true`) never runs the action, on API, web and Inertia routes alike, as Laravel's precognition dispatchers do: it is answered with `204` (`Precognition-Success: true`) or `422`. With `Precognition-Validate-Only`, only the listed fields are validated.
- `Validator.Make(data, rules, messages, attributes, translator, services)` validates anything else: `ValidationArray.FromJson(element)`, `FormValidationData.FromForm(form)` (PHP-style nesting, uploads as `ValidationFile`), or a `ValidationArray` you build. Call `Passes()`/`Fails()`, then read `Errors` and `Validated()`, or call `Validate()` to throw a `ValidationException`.
- Custom rules extend `ValidationRule`, or are registered by name with `Validator.Extend`.
- `unique` and `exists` need a presence verifier. `services.AddLaraNetPresenceVerifier<AppDbContext>()` (LaraNet.Data) runs them on the context's database with parameterized SQL. Tables and columns are entity or table names and property or column names. `Rule.Unique("users", "email").Ignore(id)` and the `Where*` clauses work as in Laravel.

The generator checks the literal rules in `Rules()`, and the form's members, at build time:

| Code | Severity | Finding |
|---|---|---|
| LN200 | Warning | Unknown rule, with the nearest name: a different case, or at most two edits (a rule may be added at run time with `Validator.Extend`) |
| LN201 | Error | Too few parameters (`between:1`) |
| LN202 | Error | Invalid parameter: a PCRE pattern .NET cannot run, or a non-number for a size rule |
| LN203 | Warning | A key segment names no member of the form |
| LN204 | Error | A key goes through a scalar member (`title.*`) |
| LN205 | Error | The rule cannot apply to the member's type (`image` on a `string`, `email` on an `int`) |
| LN206 | Warning | A field parameter (`same:x`, `required_with:x`) names no member |
| LN207 | Error | The form is generic or not accessible to generated code |
| LN208 | Warning | Too many parameters |
| LN209 | Error | A member named like an `IFormRequest` member (`Rules()`, `Messages()`, `Attributes()`, ...) that does not implement it, so validation never calls it: a wrong signature, or a derived type whose base already implements the interface |
| LN210 | Warning | `confirmed` on a key whose `{key}_confirmation` field names no member |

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

`Build()` reports web routes without `AddWeb()`, and two routes with the same name. The full sample is in [WebRoutes.cs](../PoC.App/Routes/WebRoutes.cs) and [Controllers/Web](../PoC.App/App/Http/Controllers/Web/).

### HTML responses and error pages

Pages are normally [views](#server-rendered-views): `Views_Posts_Index.Render(request, model)`. For a small hand-written page, `Response.Html(html, status)` returns `text/html; charset=utf-8`; encode every value with `Html.Encode`. `Html.CsrfField(request)` and `Html.MethodField("PUT")` write the hidden `_token` and `_method` fields.

On web routes `RenderWebErrors` turns an error response (status 400 or above that is not already HTML) into an HTML page, and an unhandled exception into a 500 page with an `X-Correlation-Id`. The 500 page never shows the exception message. It keeps the JSON response when the request expects JSON (`Accept: application/json`, or an `X-Requested-With: XMLHttpRequest` request without a specific `Accept`), as Laravel's `expectsJson()` does. Register your own `IHtmlErrorPages` to change the pages, for example to render them with a view (see [Error pages](../../docs/views/blade-dialect.md#error-pages) in the dialect specification); implement `IAsyncHtmlErrorPages` instead when rendering a page waits on I/O. Inertia responses (`X-Inertia: true`, `X-Inertia-Location`, `X-Inertia-Redirect`) and Precognition answers pass through unchanged. A request that matches no route gets an HTML 404 only when the app has web routes and the request is a `GET` or `HEAD` that accepts `text/html`; API clients still get the plain-text `404 Not Found`.

### Sessions

`request.Session()` works on web routes and throws elsewhere. It offers `Get`, `Put`, `Has`, `Remove`, `Pull`, `Flash` (kept for the next request), `Now`, `Reflash`, `Regenerate`, `Invalidate` and `RegenerateToken`. `request.Old("title")`, `request.Errors()` and `request.Error("title")` read the old input and validation errors flashed by a redirect.

`StartSession` loads the session before the route and saves it after, on every web response. The session cookie (`laranet_session`) is encrypted, `HttpOnly`, `SameSite=Lax` and `Secure` on HTTPS requests. It expires with the idle timeout. Change these in `AddWeb(o => ...)`:

| Option | Default | Meaning |
|---|---|---|
| `IdleTimeout` | 2 hours | Session ends after this long without a request |
| `AbsoluteTimeout` | 12 hours | Session ends this long after it started, whatever the activity. Laravel has no equivalent |
| `SecureCookies` | `SameAsRequest` | `Always` forces `Secure` even when the request looks like plain HTTP |
| `TrustedProxies` | empty | Proxies (`IPNetwork`) whose `X-Forwarded-Proto` and `X-Forwarded-Host` are believed. Behind a TLS-terminating proxy, list it so the request counts as HTTPS: cookies get `Secure` and `Redirect.Back` accepts the browser's `https` `Referer`. Empty ignores forwarded headers from everyone |
| `SameSite` | `Lax` | Blocks cross-site POSTs with the cookie but keeps it on top-level links |
| `MaxRequestBodyBytes`, `MaxFileBytes` | 10 MiB, 5 MiB | Form body and per-upload limits |
| `CsrfExcept` | empty | Paths without CSRF checks; a trailing `*` matches a prefix |
| `KeysDirectory` | none | Where Data Protection keeps keys. Without it, keys live in memory and sessions end when the process restarts. The key files are not encrypted at rest on Linux: anyone who can read the directory can forge session cookies, so restrict its permissions, or register your own `IDataProtectionProvider` that protects keys with a certificate or a key vault |

There are three stores. Each request reads the session once and writes it once; two requests in flight for the same session write last-wins. A save never re-creates a session that was deleted while the request ran: the server stores update an existing session and insert only a new or regenerated ID. When the session is gone, the response sends no session or `XSRF-TOKEN` cookie, so a slow request cannot undo a logout.

- `CookieSessionStore` (the default) keeps the whole session in the encrypted cookie, at most 2,800 bytes before encryption. When a session would be larger, it drops old input first, largest field first, keeping the validation errors. Then it drops the remembered previous and intended URLs, then the errors, and logs a warning. It throws only when the application's own values do not fit. A failed form with a long field (a post body) therefore comes back without that field's old input: use a server-side store for such forms. It cannot revoke a cookie: a copy of a signed-in cookie works until it times out, even after logout. A request in flight during logout also sends its stale session cookie, which can overwrite the logout's cookie in the same browser.
- `PostgresSessionStore` in LaraNet.Data keeps one row per session and deletes the row at logout and at ID regeneration, which revokes the old cookie for good, also for requests already in flight ([LaraNet.Data](../LaraNet.Data/README.md#sessions)).
- `InMemorySessionStore` is for tests and single-process demos.

Any other store implements `ISessionStore` and is registered with `services.AddSessionStore<T>()`.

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

Name a route with `.Name("posts.edit")` right after mapping it. Inject `UrlGenerator` and call `urls.Route("posts.edit", ("post", slug))`. Values fill `{post}` in the template, are escaped, and extra values go into the query string.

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

`request.Login(user, userId)` regenerates the session ID (preventing session fixation), regenerates the CSRF token and stores the user ID. `request.Logout()` invalidates the session. On each web request `AuthenticateSession` asks your `ISessionUserProvider` for the user and calls `request.SetUser`, so `[CurrentUser]` and `[Can<TUser>]` work unchanged. With [M17's guards](#authentication-m17) (`services.AddAuth`), the session guard does this instead. A 401 on a web route redirects to the route named `login` (option `LoginRouteName`) and remembers the page for `Redirect.Intended`; a JSON request keeps its 401.

### Static files and Vite

```csharp
services.AddStaticFiles(Path.Combine(AppContext.BaseDirectory, "public"));
services.AddVite(new ViteOptions { PublicPath = Path.Combine(AppContext.BaseDirectory, "public") });
```

Static files are served only for `GET` and `HEAD` requests that match no route, so they cost routed requests nothing. Responses have a strong `ETag`, `Last-Modified` and `304 Not Modified`. Files under `/build/assets/` (Vite's hashed output) are cached for a year as `immutable`; other files revalidate. A `.br` or `.gz` file next to the original is sent when the client accepts it, with `Vary: Accept-Encoding`. Paths with `..`, hidden segments, backslashes or unknown file types return 404. Range requests are not supported.

`vite.Tags("resources/js/app.js")` writes the `<script>`, `<link rel="modulepreload">` and stylesheet tags from `public/build/manifest.json`. When `public/hot` exists (written by `laravel-vite-plugin`) or `DevServerUrl` is set, it points at the Vite dev server instead. `ViteDevProxy` forwards Vite's own paths (`/@vite/`, `/resources/`, `/node_modules/` and similar) to the dev server, but not the HMR WebSocket: point the browser at the dev server for that. It forwards the path still percent-encoded and refuses (400) one whose decoded form holds `?` or `#`. It forwards only requests from a loopback address that are addressed to a loopback host, as Vite's own `server.allowedHosts` does. A client on the network can send any `Host`, so the host list is not an access control: to serve other machines on purpose (a dev container), set `ViteOptions.ProxyAllowRemoteClients` and list the names in `ProxyAllowedHosts`. A `public/hot` file left in a deployment turns the proxy on, so never ship one.

### Hosting

Everything above runs on raw Kestrel and through `--aspnet-host`; the browser tests run both. LaraNet does not use ASP.NET Core's session, antiforgery, static file or cookie authentication middleware on either host. It reuses these ASP.NET Core pieces as libraries: Data Protection, `FormFeature`/`FormReader`, `SetCookieHeaderValue`, `FileExtensionContentTypeProvider`, `SendFileAsync` and `HtmlEncoder`.

## Inertia

M11 implements the server side of the [Inertia](https://inertiajs.com) v3 protocol, as `inertiajs/inertia-laravel` 3.x does, so a front end written for Laravel's adapter should run unchanged. Only Vue 3 is tested; React and Svelte front ends are untested. The namespace is `LaraNet.Core.Inertia`; `src/PoC.App` has a working Vue 3 version of its publishing pages under `/inertia`.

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

**The root view** is a Blade view with `@inertia` (the page JSON in `<script data-page="app" type="application/json">` and `<div id="app">`) and `@inertiaHead` (the SSR head). Its model is `InertiaRootModel`, which also carries the `viewData` passed to `Render`. See [the Blade dialect](../../docs/views/blade-dialect.md#forms-sessions-and-the-signed-in-user).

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

Differences from Laravel are listed in [the M11 decision record](../../docs/decisions/2026-12-15-m11-inertia.md#parity).

## Broadcasting

M12 adds Laravel-style [broadcasting](https://laravel.com/docs/12.x/broadcasting) and a websocket server that speaks the Pusher protocol as Laravel Reverb serves it, so `laravel-echo`, `pusher-js` and `@laravel/echo-vue` connect unchanged. The namespaces are `LaraNet.Core.Broadcasting` (events, channels, authorization, the manager) and `LaraNet.Core.Broadcasting.Server` (the server). [The protocol](../../docs/broadcasting/protocol.md), [the parity table](../../docs/broadcasting/parity.md) and [the differences](../../docs/broadcasting/differences.md) are in `docs/broadcasting`.

**Setup.** The server runs inside the app, on its port (Reverb's role). The broadcaster sends to it directly:

```csharp
var app = new BroadcastApplication { Id = "my-app", Key = "my-key", Secret = secret };
services.AddBroadcastServer(o => o.Apps.Add(app));          // config/reverb.php
services.AddBroadcasting(o =>                               // config/broadcasting.php
{
    o.AddServer("reverb", app);                             // or AddPusher(...) for a real Reverb or Pusher
    o.Default = "reverb";
    o.JsonTypeInfoResolver = AppBroadcastJsonContext.Default;
    o.Channels(c => c.Map());                               // the generated [BroadcastChannel] rules
});

router.MapBroadcastServer();      // /app/{key} and Reverb's /apps HTTP API, outside the web group
router.MapBroadcastingAuth();     // GET/POST /broadcasting/auth in the web group (session, CSRF): Broadcast::routes()
```

**Events.** `IShouldBroadcast` (queued) and `IShouldBroadcastNow` events have `BroadcastOn`, `BroadcastAs`, `BroadcastWith`, `BroadcastWhen`, `BroadcastQueue` and `BroadcastConnections`. `await broadcasts.Event(e).ToOthers(request)` skips the socket in `X-Socket-ID`; `broadcasts.On("orders").As("Shipped").With(json).SendAsync()` is `Broadcast::on(...)`. Queued events go through a bounded in-memory queue and the `BroadcastQueueWorker` hosted service (retries with `IBroadcastRetry`, `IBroadcastFailed.Failed`, `IShouldRescue`). That queue is not durable: a crash loses what is still queued, and the worker logs a warning at startup. Register a durable `IBroadcastQueue`, or call `BroadcastNowAsync` from a durable job, for broadcasts that must not be lost. `BroadcastNotificationCreated` and `ModelBroadcast.Created(model)` send the events Echo's `.notification()` and model listeners expect; the app calls them itself, since notifications and model events are not wired to broadcast on their own.

**Channel rules.** These are `routes/channels.php`. A rule is a lambda (`c.Channel<User>("orders.{id}", (user, ctx) => ...)`) or a class the generator maps:

```csharp
[BroadcastChannel("posts.{post:int}")]
public sealed class PostChannel
{
    [Can<User>("view", nameof(post))]                       // an M4 policy
    public bool Join(User user, Post post) => true;         // Post comes from its IRouteModelBinder
}
```

`Join` returns `bool`, `ChannelAuthorization`, or the presence member info (`user_info`), optionally async. Placeholders match one dot-free segment. A missing model or a failed policy is 403. A presence member's `user_id` is `IBroadcastIdentifiable.BroadcastIdentifier` or `BroadcastingOptions.UserIdentifier(user)`.

**Several nodes.** `services.AddRedisBroadcastScaling(...)` (package `LaraNet.Broadcasting.Redis`, on M13's Redis connection) or `services.AddPostgresBroadcastScaling(...)` (package `LaraNet.Broadcasting.PostgreSql`, `LISTEN/NOTIFY`) fans events, client events and presence out across processes. Presence members, counts and node liveness live in the shared store. When a node dies, another node removes its members and announces their departure.

**Bounds.** Message size, request size, connections per app, channels per connection, presence members, and a per-connection send queue (bytes, messages, write timeout) are all limited. A slow reader gets `pusher:error` 4100 and is disconnected; the server never buffers without limit. Stopping the server closes every socket with 1001.

**Inertia live props.** `Inertia.Live(callback, on: "PostPublished", channel: "posts")`, or `.Live(...)` on `Always`, `Optional`, `Defer` and `Once` props, writes `liveProps` into the page as inertia-laravel 3.8 does. `await Inertia.BroadcastPropsAsync(services, props)` builds the `{"__inertia":{"props":...}}` payload an event can carry, so clients apply the new value without a request. On the client, pass `live: echo()` from `@inertiajs/vue3/echo` to `createInertiaApp`.

## Errors and logging

An unhandled exception in an action or middleware returns `500 {"error":"Internal Server Error"}` with an `X-Correlation-Id` header (the request's own `X-Correlation-Id` if it sent a valid one). The exception is logged through `ILogger<HttpKernel>` when logging is registered, and written to standard error otherwise. A request that matches no route gets a plain-text `404 Not Found`, or an HTML page when it comes from a browser and the app has web routes. Web routes render HTML error pages ([Browser routes](#browser-routes)).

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

## Server-rendered views

Templates in `Views/**/*.blade.html` use Blade's syntax with C# expressions. The generator in this package compiles each one to a class, so a typo in a view fails the build with a diagnostic at the template's line (`LN100`–`LN114`), including an unknown model member, component, route name or translation key. `{{ }}` encodes by default, and the generator refuses output it cannot make safe, such as `{{ }}` in an unquoted attribute value. Views use no reflection and work with Native AOT.

An application project references the package (or, inside this repository, imports `buildTransitive/LaraNet.Core.targets`, as `src/PoC.App/PoC.App.csproj` does). Each file becomes a class named after its path: `Views/posts/index.blade.html` is `Views_Posts_Index` in the project's root namespace.

```blade
{{-- Views/layouts/app.blade.html --}}
<!DOCTYPE html>
<html lang="en">
<head><title>@yield('title')</title>@vite('resources/js/app.js')</head>
<body>
<nav>
@auth
    <span>{{ user<Author>()!.Name }}</span>
    <form method="post" action="{{ route("logout") }}">@csrf<button>Sign out</button></form>
@else
    <a href="{{ route("login") }}">Sign in</a>
@endauth
</nav>
@if (session("status") is { } status)<p role="status">{{ status }}</p>@endif
@yield('content')
</body>
</html>
```

```blade
{{-- Views/posts/create.blade.html --}}
@model(NewPostPage)
@extends('layouts.app')
@section('title', "New post")
@section('content')
<form method="post" action="{{ route("posts.store") }}">
    @csrf
    <x-field name="title" label="Title" />
    @error('title')<p class="error">{{ message }}</p>@enderror
    <button type="submit">Create</button>
</form>
@endsection
```

```csharp
// On a web route (router.Web()): render with the request, like Laravel's view().
[Get("/posts/create")]
public Response Create(Request request) => Views_Posts_Create.Render(request, new NewPostPage());
```

`Render(request, model)` (or `request.View(template)`) renders the page inside the route's middleware and returns it as an HTML response. That is what gives `@csrf`, `@error`, `old()`, `session()`, `route()`, `@auth`, `@can` and `@vite` the request's session, user, routes and assets, and it turns an exception in a template into the web group's 500 page. `Render(model)` without a request is for pages that need none of these: a view that uses one, itself or through its layout, partials or components, has it marked obsolete-as-error, and tests render it with `ViewRenderer.RenderToString`. `@can` needs `services.AddViewUser<TUser>()` with your session user type; `@vite` needs `services.AddVite(...)`. To render the HTML error pages (403, 404, 419, 500, ...) with a view, register an `IHtmlErrorPages` that calls your error view with `ErrorPage.For(status, message)`.

Under `dotnet watch`, a template edit appears in the running app in under half a second, without a restart.

The [dialect specification](../../docs/views/blade-dialect.md) lists every directive, the component rules, where output may go, the build errors and the Blade features left out. The publishing app's views in `src/PoC.App/Views/` are a complete example: a layout, components for form fields and the flash message, forms with validation errors and old input, and the error pages.

## Cache

`LaraNet.Core.Cache` is Laravel's cache with C# names: the same operations, expiry rules, locks, events and rate
limiter, with the array, file, database, Redis, null and failover stores. The memcached, DynamoDB, APC, Octane
and `session` stores are left out. Every operation is asynchronous, and values are typed and stored as JSON from your source-generated
`JsonSerializerContext`, so the cache stays reflection-free and AOT-clean. The [parity table](../../docs/cache/parity.md)
maps each Laravel method to its LaraNet equivalent; the [M13 decision](../../docs/decisions/2026-12-15-m13-cache.md)
explains the differences.

```csharp
// config/cache.php
services.AddCache(cache =>
{
    cache.Default = "database";
    cache.Prefix = "app_";
    cache.AddArray();
    cache.AddFile("file", "/var/cache/app");
    cache.AddDatabase(dataSource: sp => sp.GetRequiredService<NpgsqlDataSource>()); // tables: cache, cache_locks
    cache.AddRedis(connection: sp => redis);                                         // LaraNet.Cache.Redis package
    cache.AddFailover("failover", "redis", "database");
    cache.AddJsonContext(AppJsonContext.Default);                                    // your cached types
});
```

Inject `CacheRepository` (the default store) or `CacheManager` (`Store("redis")`), or use `request.Cache()` in an action:

```csharp
var posts = await request.Cache().RememberAsync("posts:published", TimeSpan.FromMinutes(10),
    async ct => await LoadPostsAsync(db, ct));                                  // Cache::remember
await request.Cache().PutAsync("visits", 1, ttl: 60);                           // int seconds, TimeSpan or DateTimeOffset
var visits = await request.Cache().IncrementAsync("visits");
var stats = await request.Cache().FlexibleAsync("stats", fresh: 5, stale: 60, LoadStatsAsync); // stale-while-revalidate
await request.Cache().Tags("people", "authors").PutAsync("ada", author, 3600);  // array and redis stores
var memo = request.CacheMemo();                                                 // Cache::memo(), for this request
```

A `null` TTL stores forever and a TTL of zero or less forgets the key, as in Laravel. A stored `null` reads as a miss.
Expiry reads the registered `TimeProvider`, so tests can move the clock. `FlexibleAsync` returns the stale value and
refreshes in the background, once per key per process; its overload with an `IServiceProvider` parameter gives the
refresh its own DI scope, because the request's is gone by then. On a missing key, concurrent `RememberAsync` and
`FlexibleAsync` callers in one process share one callback run (single-flight; Laravel runs it per caller). Reading a
value as the wrong type throws `InvalidOperationException` naming the key. The array store is per process and sweeps
expired entries once a minute; the database store prunes expired rows by lottery and with `PruneExpiredAsync()`.

**Locks.** `Lock(name, seconds)` returns an `AtomicLock` with `GetAsync`, `GetAsync(callback)`, `BlockAsync(seconds,
callback)`, `ReleaseAsync` (owner only), `ForceReleaseAsync` and `Owner`; `RestoreLock(name, owner)` releases it from
another process. `WithoutOverlappingAsync` and `Funnel(name).Limit(n).ThenAsync(...)` build on them.

**Rate limiting.** Register named limiters on the `RateLimiter` at startup (in a provider's `Boot`) and put the `throttle` middleware on routes
or groups:

```csharp
limiter.For("uploads", request => RateLimit.PerMinute(10).By(request.UserId() ?? "guest"));
router.Post("/uploads", UploadController_Store, Throttle.Using("uploads"));
router.Prefix("api").Middleware(Throttle.With(maxAttempts: 60, decayMinutes: 1)).Group(api => ...);
```

A limited request gets a 429 with `Retry-After`, `X-RateLimit-Limit`, `X-RateLimit-Remaining` and `X-RateLimit-Reset`;
a `RateLimit.Response(...)` callback's response is sent as it is. `RateLimiter` also has `AttemptAsync`,
`TooManyAttemptsAsync`, `HitAsync`, `AvailableInAsync` and `ClearAsync` for use in code. Counting is atomic on the
array, file, database and redis stores, and `throttle` and `AttemptAsync` count before they compare, so of N
concurrent requests on a limit of N exactly N pass (Laravel's non-Redis limiter can let a burst through). A limit with
`After(...)` counts after the response and keeps Laravel's check-then-hit.

**Events and sessions.** `services.AddEvents(events => events.Listen<CacheMissed>(e => ...))` receives `CacheHit`,
`CacheMissed`, `KeyWritten`, `KeyForgotten` and the other cache events. `services.AddCacheSessions()` stores M9
sessions in the cache.

## Localization

Laravel's translator, in the same layout with JSON files: groups in `lang/{locale}/{group}.json` (`messages.welcome`), sentence keys in `lang/{locale}.json`, package lines in `lang/vendor/{package}/...`. The package's targets embed `lang/**/*.json` in the assembly, and the translator reads them once at startup, AOT-clean. LaraNet ships Laravel's English `validation`, `auth`, `pagination` and `passwords` lines; an app's files override them line by line.

```csharp
// AppServiceProvider.Register
services.AddTranslator(options =>
{
    options.AddAssembly(typeof(AppServiceProvider).Assembly); // the embedded lang/ files
    options.SupportedLocales.Add("en");
    options.SupportedLocales.Add("pt");
});

// Routes: SetLocale picks each request's locale from the session ("locale"), the user, then Accept-Language.
router.Web().Middleware<SetLocale>().Group(web => { /* ... */ });
```

```csharp
request.Trans("messages.welcome", ("name", user.Name));   // __('messages.welcome', ['name' => ...])
request.TransChoice("messages.apples", 3);                // trans_choice('messages.apples', 3)
request.SetLocale("pt");                                  // App::setLocale('pt'), for this request only
request.Lang().Number.Currency(12.5m);                    // Number::currency in the request's locale
```

In views, `@lang('messages.welcome')`, `@choice('messages.apples', n)`, `{{ __("...") }}` and `{{ trans_choice("...", n) }}` work as in Blade, HTML-encoded; `{{ __html("...", ("name", v)) }}` writes a line with its own markup and encodes each replacement, and `{!! __(...) !!}` stays raw, replacements included, as in Laravel. A literal key missing from the fallback locale fails the build (LN111), as do replacements that do not match the line (LN112); other locales' missing keys are warnings (LN113). Form requests that implement `ILocalizedFormRequest` get their messages from `validation.json` in the request's locale, with its `custom` and `attributes` sections:

```csharp
public sealed record LoginRequest(string Email, string Password) : ILocalizedFormRequest
{
    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
        => string.IsNullOrWhiteSpace(Email) ? new() { ["email"] = [messages.Get("required", "email")] } : null;
}
```

The locale lives on the request, never in static state, so concurrent requests in different locales do not affect each other. The [parity table](../../docs/localization/parity.md) lists every difference from Laravel; the publishing app (`src/PoC.App/lang/`) is translated into Portuguese.

**Inertia pages** read the lines with [`laravel-vue-i18n`](https://github.com/xiCO2k/laravel-vue-i18n). Share the request's locale and a group of lines; the prop is sent once per locale and version of the lines (a hash, so a deploy that changes a line sends it again), and the client keeps it across visits:

```csharp
[InertiaSharedProps]
public sealed partial class AppSharedProps
{
    public required string Locale { get; init; }

    [ShareTranslations("messages")]                     // also generates TranslationGroups and a TypeScript TranslationKey union
    public required InertiaProp<InertiaTranslations> Translations { get; init; }
}

// HandleInertiaRequests.Share
Locale = request.CurrentLocale(),
Translations = InertiaTranslations.Share(request, AppSharedProps.TranslationGroups),
```

On the client, install the package with the page's lines in `createInertiaApp({ withApp })`, and call `trans('messages.posts.title')` or `transChoice('messages.posts.count', n)`. The publishing app's `resources/js/i18n/` shows the setup: it types the keys, so a key with no line fails `vue-tsc`, and it installs the server's plural and placeholder rules in the package (`laravel.ts`), so the client writes what `request.Trans` and `request.TransChoice` write. `GET /inertia/translations/{locale}` (`InertiaTranslations.Respond`) serves the lines of a supported locale for `loadLanguageAsync`.

## Authentication (M17)

Laravel's guards, providers, hashing, remember-me, Sanctum-style API tokens and signed URLs. The [parity table](../../docs/auth/parity.md) lists every difference from Laravel 12; the [decision record](../../docs/decisions/2026-12-15-m17-auth.md) explains the design. Password reset and email verification come after mail (M18).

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

## Queues, jobs and events

`LaraNet.Core.Queue` is Laravel's queue with C# names: jobs, the `sync`, `database` (PostgreSQL) and `null`
connections (`redis` is in the `LaraNet.Queue.Redis` package), a worker with `queue:work`'s options, `failed_jobs`,
unique jobs, job middleware, chains and batches. `LaraNet.Core.Events` is the event dispatcher, with class listeners,
subscribers, wildcards and queued listeners. The [parity table](../../docs/queue/parity.md) maps each Laravel method to
its LaraNet equivalent; the [M16 decision](../../docs/decisions/2026-12-15-m16-queues.md) explains the differences.

```csharp
// config/queue.php
services.AddQueue(queue =>
{
    queue.Default = "database";
    queue.AddDatabase("database", sp => sp.GetRequiredService<NpgsqlDataSource>(), o => o.RetryAfter = 90); // table: jobs
    queue.AddRedis("redis", sp => redis);                         // LaraNet.Queue.Redis package
    queue.AddSync();
    queue.UseDatabaseFailedJobs(sp => sp.GetRequiredService<NpgsqlDataSource>()); // failed_jobs
    queue.UseDatabaseBatches(sp => sp.GetRequiredService<NpgsqlDataSource>());    // job_batches
});
services.AddCache(...);   // unique jobs, WithoutOverlapping, RateLimited, maxExceptions and queue:restart use it
```

A job is a class deriving from `Job`; `IShouldQueue` queues it. The generator writes its payload and its `Handle` call,
whose parameters come from DI. Constructor parameters need a property of the same name (LN226):

```csharp
public sealed class SendInvoice(int orderId) : Job, IShouldQueue
{
    public int OrderId { get; } = orderId;

    public override int? Tries => 5;
    public override int[]? Backoff => [10, 60, 300];
    public override IEnumerable<IJobMiddleware> Middleware() => [new WithoutOverlapping(OrderId.ToString())];

    public async Task Handle(IMailer mailer, CancellationToken ct) => await mailer.SendInvoiceAsync(OrderId, ct);

    public void Failed(Exception error, ILogger<SendInvoice> log) => log.LogError(error, "Invoice {Id} failed", OrderId);
}

await request.Dispatch(new SendInvoice(order.Id)).OnQueue("mail").Delay(30);   // SendInvoice::dispatch(...)
await bus.DispatchSyncAsync(new SendInvoice(order.Id));                        // dispatchSync
await bus.Chain([new Charge(id), new SendInvoice(id)]).Catch(new NotifyFailure(id));
var batch = await bus.Batch([new Import(1), new Import(2)]).Then(new ImportDone()).AllowFailures().DispatchAsync();
```

A property whose type implements `IQueueableEntity<TKey>` is stored by key and fetched again before `Handle` runs,
as `SerializesModels` does (`services.AddQueueData<TDbContext>()` from `LaraNet.Data` fetches it with EF Core).

Run a worker as a separate process, as Laravel does: route the command line to `QueueCommands.RunAsync` (the
`Application` host does it for arguments starting with `queue:`), then `app queue:work database --queue=high,default
--tries=3 --timeout=60`. `queue:restart`, `queue:failed`, `queue:retry all`, `queue:forget`, `queue:flush`,
`queue:prune-failed`, `queue:prune-batches`, `queue:clear`, `queue:pause` and `queue:resume` work as in Laravel. Or run
workers inside the app with `services.AddQueueWorker(w => w.Queue = "default")`, for development and small apps
(`queue:work` is the production default). There, a timed-out job is abandoned instead of ending the process: its
token is cancelled, it keeps its reservation and DI scope until it returns, and the worker takes no new job while
`MaxAbandonedJobs` (default 1) such jobs are still running.

Events:

```csharp
services.AddEvents(events =>
{
    events.AddDiscoveredListeners();                       // every IListener class the generator found
    events.Listen<OrderShipped>(e => log.LogInformation("shipped {Id}", e.OrderId));
    events.Listen("eloquent.*", (name, payload) => { });   // wildcard
});

public sealed class EmailCustomer : IListener, IShouldQueue   // a queued listener
{
    public Task Handle(OrderShipped e, IMailer mailer) => mailer.SendShippedAsync(e.OrderId);
}

await request.Events().DispatchAsync(new OrderShipped(order.Id));
```
