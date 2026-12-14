# LaraNet.Core

LaraNet is a Laravel-inspired HTTP framework for .NET 10. It runs directly on Kestrel and provides a radix-tree router, middleware, typed form requests, route model binding, resource policies and background workers. A source generator, bundled in this package, turns attribute-routed controller actions into reflection-free dispatchers at build time.

This package is a proof of concept. It is distributed as a local NuGet package, not from nuget.org.

## Start a project

Build the packages from the LaraNet repository. This writes `LaraNet.Core`, `LaraNet.Data` and `LaraNet.Templates` to `LaraNet.PoC/artifacts/packages`:

```bash
LaraNet.PoC/scripts/pack-local.sh
```

Install the project template once, then create an application:

```bash
dotnet new install LaraNet.PoC/artifacts/packages/LaraNet.Templates.0.2.0-local.nupkg
dotnet new laranet-api -n MyApi --feed /absolute/path/to/LaraNet.PoC/artifacts/packages
cd MyApi
dotnet run -- --port 5080          # GET http://localhost:5080/health -> OK
```

The template creates the project file, `Program.cs`, a service provider, a JSON context and a sample controller. `--feed` also writes a `nuget.config` that takes `LaraNet.*` only from the local folder, so a public package with the same name can never be restored. Leave `--feed` out if a `nuget.config` higher up already points at the folder. `--defaultPort` sets the port used when the app starts without `--port`, and `--laranetVersion` the package version.

<details>
<summary>Without the template</summary>

Create `dotnet new console -n MyApi`, then `dotnet add package LaraNet.Core --version 0.2.0-local` with this `nuget.config` next to the project or solution:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="laranet-local" value="path/to/LaraNet.PoC/artifacts/packages" />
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
    .Build();

await app.RunAsync(args, defaultPort: 8080);   // honours --port 5080 or --port=5080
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
        GeneratedRouteRegistry.RegisterControllers(services); // controllers + [Middleware<T>] types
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

`Application.Configure()` builds the container in two phases. Every provider's `Register` runs first, then the container is built, then every provider's `Boot` runs. `WithServices(services => ...)` adds registrations without a provider class. `RunAsync(args, defaultPort)` starts Kestrel on all interfaces and any registered workers, and returns on Ctrl+C or SIGTERM. `RunAsync(port, cancellationToken)` takes the port directly.

### Namespaces

| Namespace | Contains |
|---|---|
| `LaraNet.Core.Hosting` | `Application` |
| `LaraNet.Core.Http` | `Request`, `Response`, `IMiddleware`, `NextMiddleware`, `IFormRequest` |
| `LaraNet.Core.Routing` | `[Get]`/`[Post]`/`[Put]`/`[Patch]`/`[Delete]`, `[FromBody]`, `[Middleware<T>]`, `IRouter`, `IRouteModelBinder<,>`, `AddRouteModelBinder` |
| `LaraNet.Core.Auth` | `SetUser`/`GetUser`/`TryGetUser`, `IResourcePolicy<,>`, `PolicyResult`, `AddPolicy`, `AddAuthorizer` |
| `LaraNet.Core.Configuration` | `AppConfig` |
| `LaraNet.Generated` (your project) | `GeneratedDispatchers`, `GeneratedRouteRegistry` (both `internal`) |

## Controllers and the source generator

Mark a public method with `[Get]`, `[Post]`, `[Put]`, `[Patch]` or `[Delete]` (or `[Route("METHOD", "/template")]`). The generator emits two internal static classes into the `LaraNet.Generated` namespace of your project. A project without route attributes emits neither, and each project only sees its own:

- `GeneratedDispatchers` has one method per action, named `{ControllerClassName}_{ActionName}`, for example `GeneratedDispatchers.HelloController_Show`. Controller class names and action names must therefore be unique as a pair (no overloads, no two `UsersController` classes in different namespaces).
- `GeneratedRouteRegistry.RegisterControllers(IServiceCollection)` registers every controller and every `[Middleware<T>]` type as scoped services. `GeneratedRouteRegistry.MapRoutes(IRouter)` maps every attribute route with its attribute middleware.

An action returns `Response`, `Task<Response>` or `ValueTask<Response>`. Its parameters are bound in declaration order:

| Parameter | Bound from |
|---|---|
| `Request` | The current request |
| `CancellationToken` | `request.Aborted`, cancelled when the client disconnects |
| `[FromBody] T` | The JSON request body (see [Form requests](#form-requests)) |
| A name that matches a `{parameter}` in the route template (case-insensitive) | The route value. `int`, `long`, `Guid` and `string` are parsed directly. A class type is loaded through [route model binding](#route-model-binding) |
| Any other class or interface type | The request's DI scope (`GetRequiredService<T>()`) |

Route templates support `{name}`, `{id:int}`, `{id:long}`, `{id:guid}` and `{slug:string}`. An `int` parameter accepts `{id}` or `{id:int}`. A value that does not parse (`/issues/abc` for `int id`) returns 404. Prefer the typed constraint: the router then rejects the path before your action is considered.

To read the generated code, keep these properties in the project file (the template adds them) and look under `obj/Generated` after a build:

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

`Build()` also checks that every service a mapped generated route resolves is registered: its controller, its DI parameters, its route model binders and its `[Middleware<T>]` types. A missing one throws `InvalidOperationException` listing each route, the missing service and the call that registers it, instead of failing on the first request. This means an application that maps every generated route must register what every route needs.

When a route is mapped explicitly (below), `router.Map`/`Get`/… checks that the template supplies every route value the dispatcher reads and throws `InvalidOperationException` at startup otherwise, naming the route, the action and the fix.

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

## Requests

```csharp
request.Query("limit");         // first query-string value, or null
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

public sealed record CreateIssueRequest(string? Title, string? Priority) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Title)) errors["title"] = ["The title field is required."];
        return errors.Count == 0 ? null : errors;
    }
}

[Post("/issues")]
public Response Store([FromBody] CreateIssueRequest form, IIssueStore store) { ... }
```

The generated dispatcher returns these responses without calling the action:

| Case | Status | Body |
|---|---|---|
| Content type is not JSON | 415 | `{"error":"Expected a JSON content type."}` |
| Empty body, malformed JSON, trailing data, wrong field types or `null` | 400 | `{"error":"Invalid JSON request payload."}` |
| `Validate()` returns errors | 422 | `{"errors":{"title":["The title field is required."]}}` |

A `[FromBody]` type that does not implement `IFormRequest` gets the same 415 and 400 handling but no validation. Parameters are bound in declaration order, which decides which check wins. Put `[FromBody]` before a route-bound model to return 422 before 404, and before services that are expensive to construct (a DbContext, for example) to reject malformed requests before those services are resolved.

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

services.AddRouteModelBinder<Issue, int, IssueBinder>();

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
- `router.Middleware<RequireApiKey>().Group(...)` or `router.Prefix("x").Middleware<T>()`. You must register `T` yourself.
- Globally with `Application.Configure().WithMiddleware(m => m.Use<T>())` (scoped) or `m.UseSingleton<T>()`.

Middleware with no per-request fields can be registered as a singleton. Keep per-request data on the `Request` (`SetItem`/`GetItem`) or in locals. Requests and HTTP contexts are pooled and reused.

## Authentication and policies

LaraNet does not ship an authentication scheme. Authenticate in middleware and attach the user to the request:

```csharp
using LaraNet.Core.Auth;

request.SetUser(user);                            // in middleware
var user = request.GetUser<User>();              // in an action that takes a Request; null when anonymous
if (!request.TryGetUser<User>(out var current))  // same, as a try-pattern
    return Response.Error("Authentication required.", 401).WithHeader("WWW-Authenticate", "Bearer");
```

A resource policy is a stateless class that decides whether a user may perform an ability on a resource:

```csharp
using LaraNet.Core.Auth;

public sealed class IssuePolicy : IResourcePolicy<User, Issue>
{
    public PolicyResult Authorize(User user, Issue issue, string ability)
        => issue.OwnerId == user.Id ? PolicyResult.Allow() : PolicyResult.Deny("Only the owner can update this issue.");
}

services.AddPolicy<User, Issue, IssuePolicy>();   // singleton IResourcePolicy<User, Issue>
services.AddAuthorizer();                          // optional: scoped IAuthorizer that looks policies up by type
```

Inject `IResourcePolicy<User, Issue>` (or `IAuthorizer`) into the action and map a denial to a response:

```csharp
var decision = policy.Authorize(user, issue, "update");
if (!decision.IsAllowed)
    return Response.Error(decision.Reason ?? "Forbidden", decision.StatusCode);
```

`PolicyResult` has `IsAllowed`, `StatusCode` and `Reason`. `PolicyResult.Deny(reason, statusCode)` defaults to 403, and `PolicyResult.Conflict(reason)` uses 409.

## Errors and logging

An unhandled exception in an action or middleware returns `500 {"error":"Internal Server Error"}` with an `X-Correlation-Id` header (the request's own `X-Correlation-Id` if it sent a valid one). The exception is logged through `ILogger<HttpKernel>` when logging is registered, and written to standard error otherwise. A request that matches no route gets a plain-text `404 Not Found`.

## Workers and configuration

- `Application.Configure().WithWorker<TWorker>()` registers an `IHostedService` (for example a `BackgroundService`). `RunAsync` starts it with the server and stops it on shutdown.
- `Application.Configure().WithConfig("appsettings.json")` loads a flat `AppConfig` (inject `AppConfig`). `config.Get("Section:Key")` checks the `SECTION_KEY` environment variable first.

## Testing without a server

`await app.Kernel.HandleAsync(Request.Create("GET", "/hello/ada"), CancellationToken.None)` runs the full pipeline in memory and returns the `Response`. `Request.Create` accepts a body, headers and query values.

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

A trimmed self-contained publish (`-p:PublishTrimmed=true`) of the M6 issue tracker builds with no trim warnings and passes its HTTP contract. Core is marked trimmable and annotated: `Response.Json<T>(T, int)` and `Request.JsonAsync<T>` without a `JsonTypeInfo` use reflection and warn under trimming, so pass generated metadata (`AppJsonContext.Default.X`) instead. Native AOT publishing has not been tested.
