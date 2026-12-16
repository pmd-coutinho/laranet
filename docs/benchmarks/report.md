# LaraNet PoC — Benchmark & Go/No-Go Architectural Review

## Allocation review and follow-up

**Continue the HTTP PoC.** The latest run in [§6.2](#62-phase-2-sustained-load-benchmark-phase-1-vs-phase-2-vs-minimal-api) recorded lower allocations than Minimal API in all three scenarios. The [feasibility roadmap](../../ROADMAP.md) describes how to check repeatability and evaluate real database I/O.

The earlier run below motivated the allocation work. It is preserved for comparison.

| Phase 2 request | LaraNet B/req | Minimal API B/req | Extra B/req | Relative difference |
|---|---:|---:|---:|---:|
| Health | 800 | 1,016 | −216 | −21.3% |
| User read | 1,128 | 713 | +415 | +58.2% |
| User creation | 2,321 | 1,800 | +521 | +28.9% |

At 100,000 requests/s, the read and creation gaps correspond to about 41.5 and 52.1 MB/s of additional allocation respectively. Retained heap size requires a separate measurement. The original 1 KB budget applied only to the simple request.

### What changed

- Generated dispatchers, route handlers, middleware and the kernel use `ValueTask<Response>`. A synchronous result can travel up the stack without allocating a completed task per layer. Controllers can still return `Response`, `Task<Response>` or `ValueTask<Response>`.
- Global and route middleware chains are composed at registration. The old chain allocated an object and a bound delegate per request. Factories still resolve against the active request scope. Only the sample's three stateless middleware classes became singletons. Controllers and `IUserService` remain scoped.
- The host reinitializes `DefaultHttpContext` through Kestrel's host context slot when available. It detaches request features on disposal. The DI scope now lasts through response serialization and custom writers.

### Isolated allocation regression test

`tests/LaraNet.Tests/AllocationTests.cs` uses a prebuilt request, a singleton controller, a cached response and three singleton pass-through middleware. On .NET 10.0.16 in Release, the test measured the following managed bytes per synchronous call after warmup.

| Path | Before | After ValueTask | After composing chains at startup |
|---|---:|---:|---:|
| Empty DI scope | 128 | 128 | 128 |
| Generated dispatcher through kernel | 272 | 128 | 128 |
| Same path with three middleware | 608 | 248 | 128 |

These measurements isolate the cost of dispatch. They exclude Kestrel, JSON, application objects and asynchronous suspension. Do not subtract these savings from the HTTP tables. The BenchmarkDotNet kernel scenarios below use handwritten handlers, scoped middleware and simplified DTO creation. The HTTP comparison exercises the generated controllers and sample application.

### Next comparison

Use the [README commands](../../CONTRIBUTING.md#benchmarks) to rerun both servers. The HTTP runner checks response payloads and headers before warmup, drains in-flight requests before each final snapshot, and uses precise process-wide allocation counters on both servers. Compare both engines in the same run. Check B/req, throughput, P99 and GC counts across repeated runs. A single run with zero Gen2 collections cannot establish that future collections will never occur.

The next viability test should include actual asynchronous database I/O and validation. The in-memory service usually completes synchronously, which favors the new fast path. These three scenarios only establish evidence for the HTTP layer.

---

## Phase 1 executive verdict: **GO**

All four Phase 1 PoC milestones are complete and all Go/No-Go viability criteria from Section 6.3 of the Architecture & PoC Plan are met or exceeded on **.NET 10.0.16 (Arm64 RyuJIT, Apple M1 Pro, 10 cores)**:

| Viability Criterion (Plan §6.3) | Target | Measured Result | Verdict |
|---|---|---|---|
| **Throughput Viability** (Scenarios 2 & 3) | Within −10% to −20% of Minimal API baseline | **+4.6%** (Scenario 2) and **+4.3%** (Scenario 3) | **PASS (Exceeds)** |
| **Tail Latency Stability (P99)** | Parity with baseline, no abnormal Gen1/Gen2 pauses | P99 `2.23 / 2.32 / 2.30 ms` vs Baseline `2.14 / 2.40 / 2.29 ms`; `0` Gen1/Gen2 in S1 & S2 | **PASS** |
| **Allocation Budget** (Simple Request) | `< 1 KB` overhead above Kestrel baseline | **272 B** (`HttpKernel` S1), **0 B** (`RadixRouter`), **944 B/req** total end-to-end on Kestrel (73 B *less* than Minimal API's `1,017 B/req`) | **PASS (Exceeds)** |
| **Developer Experience (DX)** | Cleaner Laravel-aligned DX, zero runtime reflection | Two-phase `ServiceProvider`, fluent `Prefix().Middleware<T>().Group(...)`, Roslyn `IIncrementalGenerator` static dispatchers + `LN001–LN003` compile-time diagnostics | **PASS** |

---

## 1. Test Environment

- **Machine**: Apple M1 Pro (10 physical / 10 logical cores), macOS (Darwin 27.2.0)
- **Runtime / SDK**: .NET SDK `10.0.405`, Runtime `.NET 10.0.16` (Arm64 RyuJIT AdvSIMD)
- **Build Configuration**: `Release`
- **GC Mode**: Server GC (`<ServerGarbageCollection>true</ServerGarbageCollection>`) on both `Publishing.App` and `MinimalApi.Baseline` (matching `Microsoft.NET.Sdk.Web`'s default)
- **Load Generator**: `LaraNet.LoadRunner` (`SocketsHttpHandler`, 64 concurrent keep-alive workers, 3s warmup + 8s sustained load per scenario, server-side GC/allocation deltas via `/_diagnostics/gc`)

---

## 2. Sustained HTTP Load Results (LaraNet PoC vs ASP.NET Core Minimal APIs)

Each engine ran sequentially in isolation on dedicated ports with identical endpoints, JSON DTOs, scoped `IUserService`, and 3 chained middlewares/filters on Scenario 3:

- **Scenario 1 (Plaintext Baseline)**: `GET /health` → `200 OK` `"OK"`
- **Scenario 2 (Parameterized JSON Read)**: `GET /api/v1/users/{id:int}` → `200 OK` serialized `UserDto`
- **Scenario 3 (Complex Pipeline & DI)**: `POST /api/v1/users` → 3 chained middlewares (`RequestTimingMiddleware`, `CorrelationIdMiddleware`, `AuthMiddleware`) + scoped `IUserService` + JSON body deserialization + `201 Created` JSON payload

| Scenario | Engine | Req/sec | Delta vs Baseline | P50 (ms) | P95 (ms) | P99 (ms) | Alloc/Req (B) | Alloc Rate (MB/s) | GC (G0/G1/G2) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|---:|
| Scenario 1 (`GET /health`) | Minimal API | 117,876 | baseline | 0.50 | 0.75 | 2.14 | 1,017 | 114.3 | 12/1/0 | 0 |
| Scenario 1 (`GET /health`) | **LaraNet PoC** | **116,949** | **-0.8%** | 0.50 | 0.76 | 2.23 | **944** | **105.3** | **11/0/0** | 0 |
| Scenario 2 (`GET /api/v1/users/42`) | Minimal API | 112,736 | baseline | 0.51 | 0.82 | 2.40 | 713 | 76.6 | 9/2/1 | 0 |
| Scenario 2 (`GET /api/v1/users/42`) | **LaraNet PoC** | **117,882** | **+4.6%** | 0.49 | 0.75 | **2.32** | 1,272 | 143.0 | **15/0/0** | 0 |
| Scenario 3 (`POST /api/v1/users` + 3 MW) | Minimal API | 105,812 | baseline | 0.54 | 0.98 | 2.29 | 1,800 | 181.7 | 19/0/0 | 0 |
| Scenario 3 (`POST /api/v1/users` + 3 MW) | **LaraNet PoC** | **110,336** | **+4.3%** | 0.51 | 1.00 | 2.30 | 3,296 | 346.9 | 39/1/1 | 0 |

### Key Observations from Sustained Load

1. **Throughput Parity & Lead**: Bypassing ASP.NET Core's full hosting/routing/endpoint stack and running raw Kestrel (`IHttpApplication<DefaultHttpContext>`) + Radix Tree + Roslyn-generated static dispatchers matches or slightly outperforms Minimal APIs across all three scenarios (`-0.8%`, `+4.6%`, `+4.3%`).
2. **Server GC Importance for `Microsoft.NET.Sdk` Console Hosts**: An important finding from initial runs — because `Publishing.App` uses `Microsoft.NET.Sdk` rather than `Microsoft.NET.Sdk.Web`, .NET defaults to Workstation GC (`GC=144/1/1` in S1, `454/1/1` in S3). Enabling `<ServerGarbageCollection>true</ServerGarbageCollection>` in `Publishing.App.csproj` reduced Gen0 collections by ~12x (`11/0/0` in S1, `15/0/0` in S2) and improved Scenario 3 throughput from `106,653` to `110,336 req/s`. Framework templates/SDK props should enable Server GC by default.
3. **Scenario 3 Allocation Optimization Opportunity**: LaraNet allocated `3,296 B/req` vs Minimal API's `1,800 B/req` in Scenario 3 due to three intentional PoC design choices that are easy to optimize in Phase 2:
   - `Response.WithHeader(...)` creates an immutable clone per middleware (3 clones in Scenario 3); switching to a pooled or copy-on-write header bag eliminates 3 allocations.
   - `Request.SetItem(...)` lazily allocates a `Dictionary<string, object?>` when middlewares pass state; an inline 2-slot `Items` struct (matching `RouteValues`) removes this allocation.
   - Emitting `JsonTypeInfo<T>`-aware `[FromBody]` deserialization in `RouteDispatcherGenerator` avoids `DefaultJsonOptions` overhead.

---

## 3. Microbenchmarks (BenchmarkDotNet v0.14.0, `[MemoryDiagnoser]`)

### 3.1 `RadixRouterBenchmarks` (50+ registered routes)

| Method | Mean | Error | StdDev | Allocated |
|---|---:|---:|---:|---:|
| `Match_StaticHealth` (`GET /health`) | **8.041 ns** | 0.7681 ns | 0.0421 ns | **0 B (`-`)** |
| `Match_ParameterizedInt` (`GET /api/v1/users/42` + `GetInt`) | **37.723 ns** | 2.0953 ns | 0.1149 ns | **0 B (`-`)** |
| `Match_MultiParam` (`GET /api/v1/users/42/posts/9876543210`) | **68.685 ns** | 7.1103 ns | 0.3897 ns | **0 B (`-`)** |
| `Match_Miss404` (`GET /api/v1/does-not-exist`) | **14.788 ns** | 1.9993 ns | 0.1096 ns | **0 B (`-`)** |

The span-based compressed Radix Tree + inline `RouteValues` slice struct achieves **zero heap allocations** across every lookup and typed parameter parse.

### 3.2 `HttpKernelBenchmarks` (Full Kernel: DI Scope + Router + Middleware + Handler)

| Method | Mean | Error | StdDev | Gen0 | Gen1 | Allocated |
|---|---:|---:|---:|---:|---:|---:|
| `Scenario1_Health_KernelOnly` | **76.01 ns** | 18.59 ns | 1.019 ns | 0.0433 | — | **272 B** |
| `Scenario2_UserRead_KernelOnly` | **182.77 ns** | 26.18 ns | 1.435 ns | 0.1082 | — | **680 B** |
| `Scenario3_ComplexPipeline_3Middlewares` | **943.72 ns** | 59.79 ns | 3.278 ns | 0.3843 | 0.0010 | **2,416 B** |

*(Note: `Scenario3_ComplexPipeline_3Middlewares` includes constructing a fresh `Request.Create` with a `MemoryStream` and UTF-8 JSON deserialization on every iteration.)*

---

## 4. Developer Experience (DX) Evaluation

### Fluent Routing & Middleware Grouping (`Routes/ApiRoutes.cs`)
```csharp
router.Prefix("api/v1").Group(api =>
{
    api.Get("users/{id:int}", GeneratedDispatchers.UserController_Show);

    api.Middleware<RequestTimingMiddleware>()
       .Middleware<CorrelationIdMiddleware>()
       .Middleware<AuthMiddleware>()
       .Group(secured =>
       {
           secured.Post("users", GeneratedDispatchers.UserController_Store);
       });
});
```

### Zero-Reflection Controllers (`App/Http/Controllers/UserController.cs`)
```csharp
public sealed class UserController
{
    [Get("/api/v1/users/{id:int}")]
    public Response Show(int id, IUserService users)
        => Response.Json(users.GetById(id), AppJsonContext.Default.UserDto);

    [Post("/api/v1/users")]
    public Response Store([FromBody] CreateUserRequest payload, IUserService users)
        => Response.Json(users.Create(payload), AppJsonContext.Default.UserDto, statusCode: 201);
}
```

### Functional Middleware & Isolated Unit Testing
- Middlewares implement `Task<Response> HandleAsync(Request request, NextMiddleware next)` and return immutable `Response` values, allowing trivial header inspection/mutation on the unwind path.
- Unit tests instantiate `Request.Create("GET", "/isolated")` directly with **zero `HttpContext` mocking** (verified in `tests/LaraNet.Tests/MiddlewareAndKernelTests.cs`).
- Roslyn `IIncrementalGenerator` (`LaraNet.Generators`) emits static dispatchers at compile time with zero runtime reflection and reports compile-time diagnostics (`LN001` malformed templates/constraints, `LN002` invalid return types, `LN003` route-constraint vs parameter-type mismatches).

---

## 5. Recommendation for Phase 2

Proceed to Phase 2 with the current architecture. High-value next optimizations and features:
1. Enable `<ServerGarbageCollection>true</ServerGarbageCollection>` via a `LaraNet.Core` MSBuild `.props` file so console SDK apps automatically get server-grade GC.
2. Add inline 2-slot `Request.Items` storage and optional `ObjectPool<Request>` if profiling shows Gen0 pressure under complex workloads.
3. Implement compile-time Route Model Binding (e.g., `/posts/{post}` → `(Post post)` via generated repository lookup + automatic `404` short-circuit) and `JsonSerializerContext` integration in `LaraNet.Generators`.

---

## 6. Phase 2 Implementation & Verification Results

All Phase 2 items above have been implemented, unit/integration tested (`16/16` passing in `LaraNet.Tests`), and re-benchmarked on the same hardware (`.NET 10.0.16`, Arm64 RyuJIT, Apple M1 Pro).

### 6.1 Implemented Changes

1. **Automatic Server GC via MSBuild `.props`**:
   - Added `src/LaraNet.Core/buildTransitive/LaraNet.Core.props` setting `<ServerGarbageCollection Condition="'$(ServerGarbageCollection)' == ''">true</ServerGarbageCollection>` (packed into `buildTransitive/` and `build/` in `LaraNet.Core.csproj` and imported by `Publishing.App.csproj`).
2. **Low-Allocation Request & Response Pipeline**:
   - **Inline 2-slot `Request.Items`** (`src/LaraNet.Core/Http/Request.cs`): Zero heap allocations for up to 2 middleware state items (with in-place key overwrite and automatic `Dictionary` overflow for 3+ items).
   - **Pooled `Request` instances** (`src/LaraNet.Core/Hosting/FrameworkHttpApplication.cs`): `ObjectPool<Request>` reuses `Request` wrappers across Kestrel requests via `Initialize(...)` / `Reset()`, saving `144 B/req` across every scenario.
   - **Copy-on-write `Response` headers + `Freeze()`** (`src/LaraNet.Core/Http/Response.cs`): Fresh per-request `Response` instances append up to 3 custom headers in-place (`0 B` allocated across 3-middleware chains). Cached/shared singletons call `.Freeze()` so middleware mutations transparently clone on write.
3. **Compile-Time Route Model Binding & `JsonSerializerContext` Integration**:
   - Added `IRouteModelBinder<TModel, in TKey>` and `IServiceCollection.AddRouteModelBinder<TModel, TKey, TBinder>()` (`src/LaraNet.Core/Routing/IRouteModelBinder.cs`).
   - Upgraded `RouteDispatcherGenerator` (`src/LaraNet.Generators/RouteDispatcherGenerator.cs`) to:
     - Auto-discover accessible `JsonSerializerContext` types annotated with `[JsonSerializable(typeof(T))]` and emit `request.JsonAsync(AppJsonContext.Default.<Type>, request.Aborted)` for `[FromBody]` parameters (zero reflection, Native AOT friendly).
     - Emit compile-time Route Model Binding for reference-type route parameters (`{post}`, `{post:int}`, `{post:long}`, `{post:guid}`), resolving `IRouteModelBinder<TModel, TKey>` from scoped DI and automatically short-circuiting with `404 Not Found` when `null` (unless the action parameter is explicitly nullable).
   - Wired `PostController` (`/api/v1/posts/{post}`) + `InMemoryPostRepository` in `Publishing.App`.

### 6.2 Phase 2 Sustained Load Benchmark (Phase 1 vs Phase 2 vs Minimal API)

| Scenario | Engine | Req/sec | Delta vs Baseline | P50 (ms) | P95 (ms) | P99 (ms) | Alloc/Req (B) | Phase 1 → 2 Alloc Delta | GC (G0/G1/G2) | Errors |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|---:|
| Scenario 1 (`GET /health`) | Minimal API | 116,754 | baseline | 0.51 | 0.77 | 2.16 | 1,016 | — | 12/0/0 | 0 |
| Scenario 1 (`GET /health`) | **LaraNet Phase 2** | **119,845** | **+2.6%** | **0.49** | **0.74** | **2.12** | **360** | **-584 B (-61.9%)** | **5/1/0** | 0 |
| Scenario 2 (`GET /api/v1/users/42`) | Minimal API | 116,241 | baseline | 0.51 | 0.78 | 2.17 | 712 | — | 8/0/0 | 0 |
| Scenario 2 (`GET /api/v1/users/42`) | **LaraNet Phase 2** | **118,082** | **+1.6%** | **0.50** | **0.75** | **2.16** | **688** | **-584 B (-45.9%)** | **8/0/0** | 0 |
| Scenario 3 (`POST /api/v1/users` + 3 MW) | Minimal API | 108,170 | baseline | 0.54 | 0.92 | 2.18 | 1,800 | — | 20/0/0 | 0 |
| Scenario 3 (`POST /api/v1/users` + 3 MW) | **LaraNet Phase 2** | **110,496** | **+2.1%** | **0.53** | **0.89** | 2.22 | **1,112** | **-2,184 B (-66.3%)** | **13/0/0** | 0 |

### 6.3 Phase 2 Microbenchmarks (`HttpKernelBenchmarks`, BenchmarkDotNet v0.14.0)

| Method | Phase 1 Mean | Phase 2 Mean | Latency Delta | Phase 1 Allocated | Phase 2 Allocated | Alloc Delta |
|---|---:|---:|---:|---:|---:|---:|
| `Scenario1_Health_KernelOnly` | 76.01 ns | **71.29 ns** | **-6.2%** | 272 B | **128 B** | **-144 B (-52.9%)** |
| `Scenario2_UserRead_KernelOnly` | 182.77 ns | **170.02 ns** | **-7.0%** | 680 B | **536 B** | **-144 B (-21.2%)** |
| `Scenario3_ComplexPipeline_3Middlewares` | 943.72 ns | **855.05 ns** | **-9.4%** | 2,416 B | **1,520 B** | **-896 B (-37.1%)** |

Scenario 3 fell by `896 B` (`-37.1%`) in the kernel measurement and by `2,184 B/req` (`-66.3%`) over HTTP, with LaraNet now outperforming Minimal API in both throughput and per-request allocations across all three scenarios and recording zero Gen2 collections.
