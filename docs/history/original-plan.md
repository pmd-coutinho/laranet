# Laravel-Style .NET Framework Architecture & PoC Plan

> The original plan for LaraNet, converted from `Laravel-Style .NET Framework Architecture & PoC Plan.docx` with pandoc in R1 (December 2026). The `.docx` was then deleted; Git history keeps it. The text is unchanged, apart from a stray "p" before the first middleware code block. Code that the document set in a monospace font is shown as code blocks, and parts of sections 4.2–5 that the document typed as Markdown are rendered as Markdown. The plan is history: the [ROADMAP](../../ROADMAP.md) and the [decision records](../decisions/) record what was built.

## 1. Executive Summary & Architectural Philosophy

- **Objective:** Design an opinionated, Laravel-inspired web framework for .NET that prioritizes Developer Experience (DX), convention over configuration, and expressive APIs. The framework completely bypasses ASP.NET Core MVC, Razor Pages, Minimal APIs, and the default WebApplication hosting stack.

- **Transport Strategy:** Following Laravel's pattern of delegating low-level HTTP socket operations to Symfony HttpFoundation and battle-tested servers (Nginx/PHP-FPM or Octane/Swoole), this framework delegates socket management, TLS termination, and HTTP/1.1, HTTP/2, and HTTP/3 transport handling directly to Kestrel via Microsoft.AspNetCore.Server.Kestrel.Core and Microsoft.AspNetCore.Http.

- **Control Boundary:** Kestrel supplies an IFeatureCollection to a custom IHttpApplication\<TContext\> implementation. Beyond this interface, 100% of the request lifecycle—including Dependency Injection (DI) scoping, middleware pipeline execution, route matching, model binding, controller invocation, and response serialization—is owned and executed by the framework.

- **Paradigm Adaptation (PHP vs. C#):** Rather than forcing PHP's runtime dynamic metaprogramming (\_\_call, \_\_get, dynamic properties) onto C#—which severely compromises type safety, IntelliSense, and performance—the architecture embraces native .NET paradigms. It commits to Roslyn Source Generators (specifically IIncrementalGenerator) from day one—including the PoC—for compile-time, zero-allocation dispatching, strongly-typed parameter binding, and Native AOT compatibility, avoiding runtime reflection and startup Expression Tree compilation altogether.

## 2. Request Lifecycle (Onion Architecture)

The request execution pipeline follows an explicit, sequential layered structure:

1.  **Client HTTP Request:** Handled by KestrelServer, processing raw TCP/TLS sockets and parsing HTTP protocol semantics.

2.  **FrameworkHttpApplication:** Custom implementation of IHttpApplication\<DefaultHttpContext\>. Wraps incoming feature primitives into framework-native Request and Response abstractions.

3.  **HttpKernel:** Instantiates an isolated per-request Dependency Injection scope and establishes top-level unhandled exception boundaries.

4.  **Global Middleware Pipeline:** Sequential execution of cross-cutting concerns (CORS, Error Handling, Telemetry/Logging, Session State).

5.  **Router:** High-performance Radix Tree lookup indexed by HTTP method, extracting URI parameters and resolving Route Model Bindings.

6.  **Route Middleware Pipeline:** Action-level middleware execution (Authentication, Rate Limiting / Throttling, Policy Authorization).

7.  **Controller / Action Invoker:** Direct invocation of statically generated action dispatchers emitted at compile time via Roslyn Source Generators, eliminating runtime reflection and startup compilation overhead.

8.  **Response Writer:** Serializes returned payloads and writes HTTP status codes, headers, and the response stream back into Kestrel's underlying transport pipes.

## 3. Transport Layer: Bootstrapping Raw Kestrel

### Project Configuration & Dependencies

The framework application runs on the standard .NET console SDK (Microsoft.NET.Sdk) rather than the Web SDK (Microsoft.NET.Sdk.Web):

- Microsoft.AspNetCore.Server.Kestrel.Core

- Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets

- Microsoft.AspNetCore.Http

### Custom HttpApplication Implementation

The custom FrameworkHttpApplication accepts the raw feature collection, constructs the internal context, invokes the framework's HTTP kernel, and streams the response back to the transport layer.

```csharp
using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

public sealed class FrameworkHttpApplication : IHttpApplication<DefaultHttpContext>
{
    private readonly IHttpKernel _kernel;

    public FrameworkHttpApplication(IHttpKernel kernel)
    {
        _kernel = kernel;
    }

    public DefaultHttpContext CreateContext(IFeatureCollection contextFeatures)
    {
        return new DefaultHttpContext(contextFeatures);
    }

    public async Task ProcessRequestAsync(DefaultHttpContext context)
    {
        var request = new Request(context.Request);

        Response response = await _kernel.HandleAsync(request, context.RequestAborted);

        await response.WriteToAsync(context.Response);
    }

    public void DisposeContext(DefaultHttpContext context, Exception? exception)
    {
        // Teardown per-request resources if applicable
    }
}
```

### Server Bootstrap & Lifecycle Management

Kestrel is instantiated directly via constructor invocation without relying on WebApplicationBuilder or generic host orchestrators.

```csharp
using System;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

public static class ServerBootstrap
{
    public static async Task RunAsync(IHttpKernel kernel, int port = 8080)
    {
        var serverOptions = new KestrelServerOptions();
        serverOptions.Listen(IPAddress.Any, port);

        var socketOptions = new SocketTransportOptions();
        var transportFactory = new SocketTransportFactory(
            Options.Create(socketOptions),
            NullLoggerFactory.Instance
        );

        using var server = new KestrelServer(
            Options.Create(serverOptions),
            transportFactory,
            NullLoggerFactory.Instance
        );

        IHttpApplication<DefaultHttpContext> application = new FrameworkHttpApplication(kernel);
        using var cts = new CancellationTokenSource();

        // Register POSIX signal handling for clean termination
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => cts.Cancel());
        PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => cts.Cancel());

        await server.StartAsync(application, cts.Token);
        Console.WriteLine($"Server running on port {port}. Press Ctrl+C to shut down.");

        // Block until termination is signaled
        var tcs = new TaskCompletionSource();
        cts.Token.Register(() => tcs.TrySetResult());
        await tcs.Task;

        // Drain active connections and shut down cleanly
        await server.StopAsync(CancellationToken.None);
    }
}
```

## 4. Core Framework Pillars

### 4.1 Service Container & Two-Phase Bootstrapping

The framework wraps Microsoft.Extensions.DependencyInjection to provide Laravel-style phased initialization. This prevents initialization races by separating service binding from dependency consumption.

```csharp
using Microsoft.Extensions.DependencyInjection;
using System;

public abstract class ServiceProvider
{
    // Phase 1: Bind services, factories, and configurations into the container
    public virtual void Register(IServiceCollection services) { }

    // Phase 2: Resolve services, attach event listeners, and register routes
    public virtual void Boot(IServiceProvider app) { }
}
```

### 4.2 Functional Middleware Pipeline

ASP.NET Core uses a side-effect-heavy RequestDelegate where components mutate HttpContext and return Task. This framework adopts a functional, contract-driven pipeline:

```csharp
public delegate Task NextMiddleware(Request request);

public interface IMiddleware
{
    Task HandleAsync(Request request, NextMiddleware next);
}
```

* **Unit Testing Ergonomics:** Middlewares can be tested in isolation using lightweight, instantiated `Request` and `Response` objects without complex mocking of `HttpContext`.
* **Explicit Flow:** Returning immutable `Response` representations allows downstream middleware to easily inspect, modify, or wrap response headers and payloads on the unwind path.
* **Composition:** The `HttpKernel` composes these handlers via reverse aggregation, wrapping the terminal route handler in the configured middleware chain.

### 4.3 High-Performance Router (Radix Tree) & Route Model Binding

* **Radix Tree Engine:** The routing system maintains a dedicated Radix Tree (compact prefix tree) for each standard HTTP method (`GET`, `POST`, `PUT`, `PATCH`, `DELETE`). This ensures lookups scale by path length rather than the number of registered routes.
* **Fluent API:** Clean grouping APIs allow prefixing, tagging, and applying middleware layers hierarchically:
  `Route.Prefix("api/v1").Middleware<AuthMiddleware>().Group(() => { ... });`
* **Route Model Binding:** If a route signature specifies `/posts/{post}` and the controller action expects `(Post post)`, the invoker extracts the route segment, resolves the data repository from the current request's DI scope, executes the lookup query, and provides the hydrated entity. If the record does not exist, the invoker short-circuits execution with a `404 Not Found` response.

### 4.4 Controller Invocation Without Runtime Reflection Overhead

To eliminate both the performance penalty of runtime reflection (`MethodInfo.Invoke()`) and the startup latency of runtime Expression Tree compilation, the framework adopts a unified Roslyn Source Generators-first design from day one:

* **Incremental Source Generation:** A dedicated `netstandard2.0` generator project uses Roslyn's `IIncrementalGenerator` API to inspect route registrations and controller action declarations at compile time.
* **Static Dispatch & Binding Generation:** Emits static, zero-allocation dispatcher methods and strongly-typed DI parameter-binding code directly into the compiled assembly.
* **Key Benefits From Day One:**
  * **Zero Runtime Reflection:** Completely avoids invocation overhead and metadata scanning during request handling.
  * **Zero Startup Penalty:** Eliminates warm-up delays and JIT/Expression Tree compilation costs during application boot.
  * **Compile-Time Diagnostics:** Surface mismatched route parameters, invalid controller signatures, and unsupported parameter types at build time.
  * **Native AOT Compatibility:** Fully trimmable and compatible with Ahead-Of-Time compilation without needing dynamic code execution.

### 4.5 Memory & Allocation Discipline

Kestrel achieves exceptional throughput by minimizing garbage collection pauses. The framework layers preserve this efficiency:

* Custom `Request` and `Response` instances remain thin wrappers around Kestrel's raw primitives.
* Heavy operations such as JSON deserialization and query-string parsing are deferred until explicit calls (e.g., `request.JsonAsync<T>()`).
* Per-request context objects can optionally be recycled via `Microsoft.Extensions.ObjectPool` if profiling reveals Gen0 GC pressure under heavy load.

## 5. Proposed Project Structure & Developer Experience (DX)

### Target Folder Architecture

```text
MyApp/
├── App/
│   ├── Http/
│   │   ├── Controllers/
│   │   │   └── UserController.cs
│   │   ├── Middleware/
│   │   │   └── AuthMiddleware.cs
│   │   └── Requests/
│   │       └── CreateUserRequest.cs
│   ├── Models/
│   │   └── User.cs
│   └── Providers/
│       └── AppServiceProvider.cs
├── Bootstrap/
│   └── App.cs
├── Routes/
│   ├── Api.cs
│   └── Web.cs
└── Program.cs
```

### Route Definitions (Routes/Api.cs)

```csharp
public static class ApiRoutes
{
    public static void Define(IRouter router)
    {
        router.Prefix("api/v1")
              .Middleware<ApiLoggingMiddleware>()
              .Group(api =>
              {
                  api.Get("users/{id:int}", [Controller<UserController>] (c, req) => c.Show(req));

                  api.Middleware<AuthMiddleware>().Group(auth =>
                  {
                      auth.Post("users", [Controller<UserController>] (c, req) => c.Store(req));
                  });
              });
    }
}
```

### Application Entry Point (Program.cs)

```csharp
using MyApp.Bootstrap;
using MyApp.Providers;
using MyApp.Routes;

var app = Application.Configure()
    .WithProviders(providers =>
    {
        providers.Add<AppServiceProvider>();
    })
    .WithRoutes(routes =>
    {
        routes.Load<ApiRoutes>();
    })
    .Build();

await app.RunAsync();
```

## 6. Phase 1: Technical & Performance Proof of Concept (PoC) Plan

The PoC validates core runtime performance, GC allocation characteristics, and developer ergonomics prior to developing higher-level ecosystem features such as an ORM, background job system, or CLI tooling.

### 6.1 PoC Scope Boundary

| Functional Domain | In-Scope (Phase 1 PoC) | Out-of-Scope (Deferred to Later Phases) |
|----|----|----|
| **Transport Layer** | Raw Kestrel bootstrap via IHttpApplication, clean POSIX shutdown | Custom socket server, manual HTTP/1.1 or HTTP/2 protocol parsers |
| **HTTP Abstractions** | Thin Request & Response wrappers, System.Text.Json integration | Multi-part file uploads, comprehensive cookie/session drivers |
| **Routing System** | Method-specific Radix Tree, static & typed segments ({id:int}) | Regex route constraints, localized routes, reverse named URL generation |
| **Pipeline & Scope** | Functional IMiddleware chain, isolated per-request IServiceScope | Rate limiting policies, comprehensive CORS engine, auth state guards |
| **Action Invocation** | Roslyn Incremental Source Generators (IIncrementalGenerator) for static action dispatchers and DI parameter resolution | Automatic Route Model Binding resolution, advanced macro/attribute code generation |
| **Ecosystem Components** | Minimal configuration loading | Active-Record ORM, Blade-style templates, Artisan CLI, Queues |

### 6.2 Benchmarking & Profiling Strategy

- **Baseline Reference:** An identical set of target endpoints authored using stock ASP.NET Core Minimal APIs hosted on the identical .NET runtime and hardware.

- **Benchmark Test Scenarios:**

  - *Scenario 1 (Plaintext Baseline):* GET /health returning string "OK". Measures baseline request-response cycle and router overhead.

  - *Scenario 2 (Parameterized JSON Read):* GET /api/v1/users/{id:int} returning a serialized DTO. Validates Radix Tree parameter extraction and JSON streaming overhead.

  - *Scenario 3 (Complex Pipeline & DI):* POST /api/v1/users passing through 3 chained functional middlewares, resolving a scoped service, deserializing a JSON payload, and returning a 201 Created JSON payload.

- **Tooling Setup:**

  - *Sustained Load Testing:* bombardier or wrk measuring Requests/sec, P50, P95, and P99 latency.

  - *Microbenchmarks:* BenchmarkDotNet executions assessing the Radix Tree router and middleware execution chains (tracking operation duration and allocated bytes).

  - *Runtime Diagnostics:* dotnet-counters and dotnet-trace to verify allocation rates (MB/s), garbage collection events (Gen0, Gen1, Gen2), and thread pool health.

### 6.3 Viability & Go/No-Go Criteria

- **Throughput Viability:** The custom framework engine must sustain throughput within 10% to 20% of the ASP.NET Core Minimal API baseline under identical load conditions in Scenarios 2 and 3.

- **Tail Latency Stability:** P99 latency figures must maintain parity without exhibiting abnormal pauses driven by Gen1/Gen2 garbage collection phases.

- **Allocation Budgets:** Heap allocation overhead per request must not exceed Kestrel's baseline by more than a minimal margin (under 1 KB per simple request).

- **Developer Experience Metric:** Route configuration, custom middleware implementation, and controller signatures must offer cleaner DX, lower ceremony, and closer alignment with Laravel patterns compared to ASP.NET Core conventions.

### 6.4 PoC Execution Roadmap

- **Milestone 1 — Raw Kestrel Harness:** Establish standard console application executing raw KestrelServer via IHttpApplication\<DefaultHttpContext\>, serving hardcoded content with full graceful shutdown hooks.

- **Milestone 2 — Kernel, Wrappers & Middleware Pipeline:** Implement framework Request and Response objects, per-request dependency injection scoping, and the functional IMiddleware execution pipeline.

- **Milestone 3 — Radix Tree Router & Source-Generated Invoker:** Deliver method-isolated Radix Tree routing, fluent grouping syntax, and a Roslyn Incremental Source Generator (IIncrementalGenerator) project that emits static controller/action dispatchers and DI parameter bindings at compile time.

- **Milestone 4 — Benchmark Suite & Ergonomic Evaluation:** Execute benchmark test matrix against the Minimal API baseline, record allocations using dotnet-counters, and publish the final Go/No-Go architectural review.
