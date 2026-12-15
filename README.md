# LaraNet

LaraNet is a Laravel-inspired web framework experiment for .NET 10. It combines fluent route groups, middleware, typed form requests and resource policies with a Kestrel host and source-generated controller dispatch.

The [sample publishing API](LaraNet.PoC/src/PoC.App) takes a post from draft to publication. It validates input, checks who can edit a draft, and commits the published post and its pending notification in one PostgreSQL transaction. A background worker delivers notifications with retries and stable event IDs. That worker and its outbox are app code; LaraNet has no job queue yet.

**Project status** · The feature milestones through M6.2 are complete, and M7 has a pilot decision. [M6](LaraNet.PoC/docs/decisions/2026-12-14-m6-second-application.md) showed that a second application can be built from locally packed LaraNet packages by following only the README. A mismatched route parameter now fails the build or startup with the fix in the message. [M6.1](LaraNet.PoC/docs/decisions/2026-12-14-m6.1-developer-experience.md) removed the user lookup, the policy plumbing and the binder and policy registrations from everyday endpoints. [M6.2](LaraNet.PoC/docs/decisions/2026-12-14-m6.2-developer-experience.md) added typed query-string binding, guaranteed non-null form fields and a `--routes` listing of the generated wiring. A [correction pass](LaraNet.PoC/docs/decisions/2026-12-14-m62-correction.md) tightened query binding and packaging. Strict query binding remains provisional. [M7](LaraNet.PoC/docs/decisions/2026-12-14-m7-pilot.md) chose a limited pilot on LaraNet's own raw Kestrel host. An ASP.NET Core hosting adapter that runs the same kernel and controllers also passed, and remains an opt-in alternative. Nothing has been deployed.

## Try it locally

Install the .NET 10 SDK. From the repository root, start the sample in memory with no database configuration.

```sh
dotnet run --project LaraNet.PoC/src/PoC.App -c Release -- --port 8080
```

In another terminal, create a draft and read it back.

```sh
curl -i http://localhost:8080/health

curl -i http://localhost:8080/api/v1/posts \
  -H 'Content-Type: application/json' \
  -d '{"slug":"first-post","title":"First post","body":"Hello from LaraNet."}'

curl -i http://localhost:8080/api/v1/posts/first-post
```

For owner-only edits, publishing and notification delivery, use PostgreSQL. The [setup guide](LaraNet.PoC/README.md#run-poc-app) covers migrations, signing keys and the optional worker. Keep the sample on a trusted network. Publishing and diagnostic endpoints are open, and the test receiver deduplicates events in memory.

## Build and test

The integration tests need an existing PostgreSQL database and a role that can create schemas. They default to `laranet_test` on localhost, port 5432. Set `LARANET_TEST_CONNECTION_STRING` to use another test database. Each run isolates its data in temporary schemas.

```sh
dotnet build LaraNet.PoC/LaraNet.PoC.sln -c Release -m:1
dotnet test LaraNet.PoC/LaraNet.PoC.sln -c Release -m:1 --no-build
```

## Explore the code

| Area | Start here |
| --- | --- |
| HTTP runtime | [LaraNet.Core](LaraNet.PoC/src/LaraNet.Core) handles routing, middleware, request scopes and worker lifecycle. |
| Compile-time dispatch | [LaraNet.Generators](LaraNet.PoC/src/LaraNet.Generators) generates controller invocation and parameter binding. |
| Data access | [LaraNet.Data](LaraNet.PoC/src/LaraNet.Data) offers optional EF Core helpers for query scopes, pagination and transactions. |
| Publishing example | [Routes](LaraNet.PoC/src/PoC.App/Routes/ApiRoutes.cs) connect the controllers to [shared persistence and delivery code](LaraNet.PoC/src/PoC.Data). |
| Second application | The [issue tracker](LaraNet.PoC/samples) is built from the local packages, with a [Minimal API twin](LaraNet.PoC/samples/IssueTracker.MinimalApi) and a shared [HTTP contract](LaraNet.PoC/samples/SPEC.md). Start a new project with the [`laranet-api` template](LaraNet.PoC/src/LaraNet.Core/README.md). |
| Performance | [Minimal API baseline](LaraNet.PoC/benchmarks/MinimalApi.Baseline) and [load runner](LaraNet.PoC/benchmarks/LaraNet.LoadRunner) compare equivalent workloads. |

## Performance and decisions

The benchmarks compare LaraNet with ASP.NET Core Minimal API using the same database and notification worker. The [M5 backlog investigation](LaraNet.PoC/docs/evidence/m5-backlog/summary.md) measures HTTP responses and delivery separately. In a 30-second local run, LaraNet published 211,492 posts. The receiver had 35 events left when HTTP load stopped, and the runner confirmed full delivery 98 ms later.

See the [benchmark commands](LaraNet.PoC/README.md#run-benchmarks), [decision records](LaraNet.PoC/docs/decisions) and [roadmap](LaraNet.PoC/ROADMAP.md) for the comparison criteria, raw results and remaining experiments.
