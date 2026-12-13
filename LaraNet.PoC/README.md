# LaraNet PoC

Laravel-inspired .NET 10 web framework Proof of Concept built directly on raw Kestrel (`IHttpApplication<DefaultHttpContext>`), a zero-allocation method-isolated Radix Tree router, a functional `IMiddleware` pipeline, two-phase `ServiceProvider` bootstrapping, and Roslyn Incremental Source Generators (`IIncrementalGenerator`).

## Next milestone

The [M1 database retest](docs/decisions/2026-12-13-m1-persistent-posts.md#retest-results) passed. M2 compares successful draft creation with rejected form requests. The [roadmap](ROADMAP.md) tracks the remaining milestones.

## Solution Structure

- `src/LaraNet.Core` — Transport (`ServerBootstrap`, `FrameworkHttpApplication`), HTTP abstractions (`Request`, `Response`, `IMiddleware`, `HttpKernel`), `RadixRouter` & fluent route groups, two-phase `ServiceProvider`, `AppConfig`, and `Application` builder.
- `src/LaraNet.Generators` — `netstandard2.0` Roslyn `IIncrementalGenerator` emitting static zero-reflection action dispatchers, DI/route/body parameter binding, and compile-time diagnostics (`LN001`–`LN003`).
- `src/PoC.Data` — Framework-agnostic EF Core + PostgreSQL persistence layer (`PublishingDbContext`, migrations, repeatable seeder, `IPostStore`, `EfPostStore`, `InMemoryPostStore`, `DbDiagnosticsTracker`, and shared JSON contracts).
- `src/PoC.App` — Sample Laravel-structured application implementing in-memory control scenarios and M1 persistent post endpoints.
- `tests/LaraNet.Tests` — xUnit unit & live Kestrel integration test suite.
- `benchmarks/MinimalApi.Baseline` — Equivalent stock ASP.NET Core Minimal APIs baseline app.
- `benchmarks/LaraNet.Benchmarks` — BenchmarkDotNet microbenchmarks (`RadixRouter` & `HttpKernel`).
- `benchmarks/LaraNet.LoadRunner` — Sustained multi-worker HTTP load tester + server-side GC/allocation profiler.
- `BENCHMARK_REPORT.md` — Full benchmark measurements and Go/No-Go architectural review.

## Build & Test

The PostgreSQL tests use `LARANET_TEST_CONNECTION_STRING` or the local `laranet_test` database on port 5432. The database must exist and the role needs permission to create schemas. Each persistence test and each benchmark host uses a new `laranet_test_<id>` schema for migrations, resets and lock checks. The harness drops its schema on disposal. An interrupted process can leave its schema behind.

```bash
dotnet build LaraNet.PoC.sln -c Release -m:1
dotnet test LaraNet.PoC.sln -c Release -m:1
```

The allocation regression test runs in Release. Debug builds allocate async state machines even when the operation completes synchronously.

## Request lifecycle

Route handlers, `IMiddleware.HandleAsync`, `NextMiddleware` and `IHttpKernel.HandleAsync` now return `ValueTask<Response>`. For synchronous route lambdas use `ValueTask.FromResult(response)`. Await each result once. Controller actions still support `Response`, `Task<Response>` and `ValueTask<Response>`.

Middleware should pass the current request to `next(request)`. Keep request-specific data on the request or in method locals. Use scoped middleware when it needs scoped constructor dependencies. Hosted requests and HTTP contexts can be reused after completion. Call `.Freeze()` on cached responses before sharing them across requests.

The host passes the output response to the kernel so it can write while the DI scope is alive. Omitting the output is intended for standalone kernel calls that inspect the result after the scope closes.

## Run PoC App

In-memory mode (default):
```bash
dotnet run --project src/PoC.App -c Release -- --port 8080
```

PostgreSQL database mode (runs migration + repeatable seed with `--migrate`):
```bash
dotnet run --project src/PoC.App -c Release -- --port 8080 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" \
  --db-max-pool-size 32 --migrate
```

Test endpoints:
```bash
curl -i http://localhost:8080/health
curl -i http://localhost:8080/api/v1/users/42
curl -i -X POST http://localhost:8080/api/v1/users \
  -H "Content-Type: application/json" \
  -H "X-Correlation-Id: demo-1" \
  -d '{"name":"Alice","email":"alice@laranet.dev","role":"admin"}'
curl -i http://localhost:8080/api/v1/posts/hello-laranet
curl -i -X POST http://localhost:8080/api/v1/posts \
  -H "Content-Type: application/json" \
  -d '{"slug":"my-draft","title":"My Draft","body":"Draft content"}'
```

## Run Benchmarks

### BenchmarkDotNet Microbenchmarks
```bash
dotnet run --project benchmarks/LaraNet.Benchmarks -c Release -- --filter "*"
```

### Sustained HTTP Load & GC Diagnostics (LaraNet vs Minimal API Baseline)
```bash
dotnet build LaraNet.PoC.sln -c Release -m:1

# In-memory controls (add --reverse-order to start Minimal API first)
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  64 3 8

# PostgreSQL database scenarios (lookup hit, lookup miss 404, draft create)
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll \
  src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll \
  32 3 8 --suite db --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" --db-max-pool-size 32
```

Replace `64 3 8` / `32 3 8` with `--validate-only` (and `--suite all` for both control and DB checks, including concurrent duplicate-slug conflict and in-flight cancellation recovery) to check the HTTP payloads, status codes and middleware headers on both servers without running load. These checks also run before warmup in a normal comparison. The HTTP runner fails a measurement if it observes errors.

The DB table reports mean Npgsql command duration and estimated connection queue time per HTTP request. The tracker integrates pending requests over time, including overlapping waits. `Other/Req` also includes the client, transport and scheduling. The runner rejects a measurement with a command count different from the request count, connection timeouts or requests still queued after draining. Use `--reverse-order` to alternate which host runs first.

## Inspect Roslyn-Generated Code

After building `PoC.App`, inspect the compile-time generated dispatchers and route registry at:
`src/PoC.App/obj/Generated/LaraNet.Generators/LaraNet.Generators.RouteDispatcherGenerator/GeneratedRouteRegistry.g.cs`
