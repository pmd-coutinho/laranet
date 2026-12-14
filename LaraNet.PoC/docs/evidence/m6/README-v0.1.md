# LaraNet.Core

LaraNet is a Laravel-inspired HTTP framework for .NET 10. It runs directly on Kestrel and provides a radix-tree router, middleware, typed form requests, route model binding, resource policies and background workers. A source generator, bundled in this package, turns attribute-routed controller actions into reflection-free dispatchers at build time.

This package is a proof of concept. It is distributed as a local NuGet package, not from nuget.org.

## Install from the local feed

Build the packages from the LaraNet repository:

```bash
LaraNet.PoC/scripts/pack-local.sh            # writes artifacts/packages/LaraNet.Core.0.1.0-local.nupkg
```

Point your application at that folder with a `nuget.config` next to your project or solution. Package source mapping makes sure `LaraNet.*` only ever comes from the local folder:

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

Create a console project and add the package:

```bash
dotnet new console -n MyApi
cd MyApi
dotnet add package LaraNet.Core --version 0.1.0-local
```

The package brings in the ASP.NET Core shared framework, the source generator and Server GC as the default garbage collector. No other references are needed.

NuGet caches packages by id and version. If you repack the framework without changing the version, clear the cached copy (`dotnet nuget locals global-packages --clear`, or delete the `laranet.core` folder from your package cache) or pack a new version.

## A minimal application

```csharp
// Program.cs
using LaraNet.Core.Hosting;
using LaraNet.Generated;   // emitted by the source generator in your project

var app = Application.Configure()
    .WithProviders(p => p.Add(new AppServiceProvider()))
    .WithRoutes(r => r.Map(GeneratedRouteRegistry.MapRoutes))
    .Build();

await app.RunAsync(port: 8080);
```

```csharp
// AppServiceProvider.cs
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        GeneratedRouteRegistry.RegisterControllers(services); // controllers + attribute middleware
        services.AddSingleton<IGreetingService, GreetingService>();
    }

    public override void Boot(IServiceProvider app)
    {
        // Runs after the container is built. Resolve services here if you need to.
    }
}
```

```csharp
// HelloController.cs
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

public sealed class HelloController
{
    [Get("/hello/{name}")]
    public Response Show(string name, IGreetingService greetings)
        => Response.Text(greetings.Greet(name));
}
```

`Application.Configure()` builds the container in two phases. Every provider's `Register` runs first, then the container is built, then every provider's `Boot` runs. `WithServices(services => ...)` adds registrations without a provider class. `RunAsync(port, cancellationToken)` starts Kestrel on `http://localhost:{port}` and also starts any registered workers. It returns when the token is cancelled or the process receives Ctrl+C.

## Controllers and the source generator

Mark a public method with `[Get]`, `[Post]`, `[Put]`, `[Patch]` or `[Delete]` (or `[Route("METHOD", "/template")]`). The generator emits two static classes into the `LaraNet.Generated` namespace of your project:

- `GeneratedDispatchers` has one method per action, named `{ControllerClassName}_{ActionName}`, for example `GeneratedDispatchers.HelloController_Show`.
- `GeneratedRouteRegistry.RegisterControllers(IServiceCollection)` registers every controller and every `[Middleware<T>]` type as scoped services. `GeneratedRouteRegistry.MapRoutes(IRouter)` maps every attribute route with its attribute middleware.

An action returns `Response`, `Task<Response>` or `ValueTask<Response>`. Its parameters are bound in declaration order:

| Parameter | Bound from |
|---|---|
| `Request` | The current request |
| `CancellationToken` | `request.Aborted`, cancelled when the client disconnects |
| `[FromBody] T` | The JSON request body (see [Form requests](#form-requests)) |
| A name that matches a `{parameter}` in the route template (case-insensitive) | The route value. `int`, `long`, `Guid` and `string` are parsed directly. A class type is resolved through route model binding |
| Anything else | The request's DI scope (`GetRequiredService<T>()`) |

Route templates support `{name}`, `{id:int}`, `{id:long}`, `{id:guid}` and `{slug:string}`. An `int` parameter needs `{id}` or `{id:int}`, and so on. To see what the generator produced, add this to your project file and look under `obj/Generated` after a build:

```xml
<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
<CompilerGeneratedFilesOutputPath>$(BaseIntermediateOutputPath)Generated</CompilerGeneratedFilesOutputPath>
```

### Build diagnostics

| Id | Meaning |
|---|---|
| LN001 | The route template is malformed or uses an unsupported constraint |
| LN002 | The action does not return `Response`, `Task<Response>` or `ValueTask<Response>` |
| LN003 | A route parameter's C# type does not match its constraint, for example `string id` with `{id:int}` |

### Mapping routes explicitly

`GeneratedRouteRegistry.MapRoutes` uses the templates in the attributes. To group routes, add prefixes or apply middleware by group, map the generated dispatchers yourself instead:

```csharp
.WithRoutes(r => r.Map(router =>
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

The dispatcher reads route values by the parameter names in the action's attribute template. Keep the parameter names in the explicit template and the attribute identical. Middleware used through `.Middleware<T>()` must be registered in DI by you; only `[Middleware<T>]` types are registered by `RegisterControllers`.

You can also map a plain lambda: `router.Get("/ping", static (services, request) => ValueTask.FromResult(Response.Text("pong")))`.

## Responses

```csharp
Response.Text("OK");
Response.Json(issue, AppJsonContext.Default.IssueDto);            // source-generated JSON (recommended)
Response.Json(issue, AppJsonContext.Default.IssueDto, statusCode: 201)
        .WithHeader("Location", $"/issues/{issue.Id}");
Response.Json(anything);                                         // reflection-based System.Text.Json fallback
Response.Empty(204);
Response.NotFound(); Response.Unauthorized(); Response.Forbidden(); // plain-text bodies
```

`WithHeader` and `WithStatus` mutate the response in place. A response kept in a `static readonly` field and returned to many requests must be frozen first with `.Freeze()`. Calling `WithHeader` on a frozen response returns a copy.

### JSON metadata

Declare a `JsonSerializerContext` in your project for your request and response types:

```csharp
using System.Text.Json.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IssueDto))]
[JsonSerializable(typeof(CreateIssueRequest))]
public sealed partial class AppJsonContext : JsonSerializerContext;
```

The LaraNet generator looks for `[JsonSerializable]` entries on contexts **in the same project** as the controller. When it finds the body type, the dispatcher reads the body with that metadata. Otherwise it falls back to reflection-based deserialization with web defaults (camelCase, case-insensitive). A context in a referenced class library is not discovered.

## Form requests

A `[FromBody]` type that implements `IFormRequest` is validated before the action runs:

```csharp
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

A `[FromBody]` type that does not implement `IFormRequest` gets the same 415 and 400 handling but no validation. Parameters are bound in order, so put `[FromBody]` before services that are expensive to construct (a DbContext, for example) if you want malformed requests rejected before those services are resolved.

## Route model binding

A class-typed parameter whose name matches a route parameter is loaded through `IRouteModelBinder<TModel, TKey>`. The key type comes from the constraint: `{issue:int}` uses `int`, `{issue}` uses `string`.

```csharp
public sealed class IssueBinder(IIssueStore store) : IRouteModelBinder<Issue, int>
{
    public ValueTask<Issue?> BindAsync(int id, CancellationToken ct = default)
        => ValueTask.FromResult(store.Find(id));
}

services.AddRouteModelBinder<Issue, int, IssueBinder>();

[Get("/issues/{issue:int}")]
public Response Show(Issue issue) => Response.Json(issue, AppJsonContext.Default.Issue);
```

If the binder returns `null` the dispatcher responds with 404 and the plain-text body `Not Found`. Declare the parameter as nullable (`Issue? issue`) to receive `null` and handle the miss yourself.

## Middleware

```csharp
public sealed class RequireApiKey : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (request.Header("X-Api-Key") is null)
            return Response.Unauthorized();
        var response = await next(request).ConfigureAwait(false);
        return response.WithHeader("X-Checked", "1");
    }
}
```

Attach middleware in one of three ways:

- `[Middleware<RequireApiKey>]` on a controller class or action. Class middleware runs first. `RegisterControllers` registers the type as scoped.
- `router.Middleware<RequireApiKey>().Group(...)` or `router.Prefix("x").Middleware<T>()`. You must register `T` yourself.
- Globally with `Application.Configure().WithMiddleware(m => m.Use<T>())` (scoped) or `m.UseSingleton<T>()`.

Middleware with no per-request fields can be registered as a singleton. Keep per-request data on the `Request` (`SetItem`/`GetItem`) or in locals. Requests and HTTP contexts are pooled and reused.

## Authentication and policies

LaraNet does not ship an authentication scheme. Authenticate in middleware and attach the user to the request:

```csharp
request.SetUser(user);                          // in middleware
if (!request.TryGetUser<User>(out var user))     // in an action (take a Request parameter)
    return Response.Unauthorized();
```

A resource policy is a stateless class that decides whether a user may perform an ability on a resource:

```csharp
public sealed class IssuePolicy : IResourcePolicy<User, Issue>
{
    public PolicyResult Authorize(User user, Issue issue, string ability)
        => issue.OwnerId == user.Id ? PolicyResult.Allow() : PolicyResult.Deny("Only the owner can update this issue.");
}

services.AddPolicy<User, Issue, IssuePolicy>();   // singleton IResourcePolicy<User, Issue>
services.AddAuthorizer();                          // optional: scoped IAuthorizer that looks policies up by type
```

Inject `IResourcePolicy<User, Issue>` (or `IAuthorizer`) into the action and map a denial to a response. `PolicyResult.Deny(reason, statusCode)` defaults to 403, and `PolicyResult.Conflict(reason)` uses 409.

## Errors and logging

An unhandled exception in an action or middleware returns `500 {"error":"Internal Server Error"}` with an `X-Correlation-Id` header (the request's own `X-Correlation-Id` if it sent a valid one). The exception is logged through `ILogger<HttpKernel>` when logging is registered, and written to standard error otherwise.

## Workers and configuration

- `Application.Configure().WithWorker<TWorker>()` registers an `IHostedService` (for example a `BackgroundService`). `RunAsync` starts it with the server and stops it on shutdown.
- `Application.Configure().WithConfig("appsettings.json")` loads a flat `AppConfig` (inject `AppConfig`). `config.Get("Section:Key")` checks the `SECTION_KEY` environment variable first.

## Testing without a server

`await app.Kernel.HandleAsync(Request.Create("GET", "/hello/ada"), CancellationToken.None)` runs the full pipeline in memory and returns the `Response`. `Request.Create` accepts a body, headers and query values.
