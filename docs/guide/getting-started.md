# Getting started

LaraNet is a Laravel-inspired web framework for .NET 10. It runs directly on Kestrel, and a source generator bundled in `LaraNet.Core` turns attribute-routed controller actions, Blade-style views and jobs into reflection-free code at build time. Applications use no runtime reflection, so they work with trimming and Native AOT. The packages are distributed locally, not from nuget.org.

## Start a project

You need a folder with the three packages: `LaraNet.Core`, `LaraNet.Data` and `LaraNet.Templates`, version 0.4.0-local. Install the project template from that folder once, then create an application. `--feed` takes the folder's absolute path:

```bash
dotnet new install /path/to/packages/LaraNet.Templates.0.4.0-local.nupkg
dotnet new laranet-api -n MyApi --feed /path/to/packages
cd MyApi
dotnet run -- --port 5080          # GET http://localhost:5080/health -> OK
dotnet run -- route:list -vv       # list every route and exit (see Listing routes)
```

To build the packages yourself, run `scripts/dev/pack-local.sh` in the LaraNet repository. It writes them to `artifacts/packages` ([Contributing](../../CONTRIBUTING.md#packages-and-the-template) has the details).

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

await app.RunAsync(args, defaultPort: 8080);   // honours --port 5080 or --port=5080; route:list -vv lists routes and exits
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

`Application.Configure()` builds the container in two phases. Every provider's `Register` runs first, then the container is built, then every provider's `Boot` runs. Both also run under `route:list` (see [Listing routes](routing.md#listing-routes), and `IsListingRoutes` to skip `Boot` work there). `WithServices(services => ...)` adds registrations without a provider class. `RunAsync(args, defaultPort)` starts Kestrel on all interfaces and any registered workers, and returns on Ctrl+C or SIGTERM. `RunAsync(port, cancellationToken)` takes the port directly.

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
