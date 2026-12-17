# LaraNet

LaraNet is a Laravel-inspired web framework for .NET 10. It brings Laravel's way of building an application (routes and controllers, [resource controllers, JSON resources and streaming responses](docs/guide/resources.md), middleware, form requests with Laravel's validation rules, policies and guards, Blade-style views, Inertia, broadcasting, cache, queues, events, mail, notifications, file storage, localization and feature tests) to C#. It runs directly on Kestrel, and a source generator turns controllers, views and jobs into reflection-free code at build time, so applications start fast and publish with Native AOT.

LaraNet is an independent project, inspired by Laravel and not affiliated with or endorsed by Laravel or its maintainers. "Laravel" is a trademark of its owner.

```csharp
// Adapted from the publishing sample: Laravel's validation rules on a typed form request...
public sealed record CreateDraftRequest(string Slug, string Title, string Body) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "bail|required|max:200",
        ["body"] = "present",
        ["slug"] = ["bail", "required", "max:160", "regex:/^[a-z0-9]+(?:-[a-z0-9]+)*$/D"],
    };
}

// ...an action routed by attribute, with route model binding, the current user and a policy check.
[Put("/api/v1/posts/{post}")]
[Can<AuthenticatedAuthor>(PostAbilities.EditDraft, nameof(post))]
public async Task<Response> UpdateDraft([CurrentUser] AuthenticatedAuthor author, [FromBody] UpdateDraftRequest payload,
    EditablePost post, PublishingDbContext db, CancellationToken ct)
```

## Status

LaraNet is an experimental feasibility project, not a released or production-ready framework: its APIs may change without notice, the packages are built locally, and nothing runs in production yet. Every milestone so far ends with a [decision record](docs/decisions/) and has benchmarks, run or scheduled, against ASP.NET Core Minimal API under fixed [comparison rules](ROADMAP.md#comparison-rules).

- **Done:** the HTTP runtime and its benchmarks (M0–M7), browser foundations and Blade-style views (M9–M10), full Inertia v3 with Vue (M11), broadcasting with a Reverb-compatible websocket server (M12), and Laravel parity for cache, localization, validation, queues and events, authentication, mail and notifications, testing helpers, and file storage (M13–M20). M21 adds routing, resource controllers and API resources.
- **Pending:** M20 and M21 benchmarks. The deferred M12–M18 batch ran on macOS on 2026-12-16: M16 and M18 are kept, and M12, M13, M14, M15 and M17 are to be revised, each for a reason given in the [ROADMAP](ROADMAP.md).
- **Next:** Artisan and configuration, database developer experience, the HTTP client and error handling, the request layer, helpers, and a starter kit with a usability test (M22–M27); then the pilot and Laravel's first-party packages.

The [ROADMAP](ROADMAP.md) has the status of every milestone, and the [parity report](docs/parity/overview.md) rates each Laravel area against LaraNet and ranks the biggest gaps.

## Quick start

Install the .NET 10 SDK, then start the publishing sample in memory, with no database:

```sh
dotnet run --project samples/Publishing/Publishing.App -c Release -- --port 8080
```

In another terminal, create a draft and read it back:

```sh
curl -i http://localhost:8080/health

curl -i http://localhost:8080/api/v1/posts \
  -H 'Content-Type: application/json' \
  -d '{"slug":"first-post","title":"First post","body":"Hello from LaraNet."}'

curl -i http://localhost:8080/api/v1/posts/first-post
```

The [sample's README](samples/Publishing/README.md) runs it with PostgreSQL for publishing, the browser pages, the Vue pages and the live page. Keep it on a trusted network: its publishing and diagnostic endpoints are open.

To run the tests, start the services and run the suite (details in [Contributing](CONTRIBUTING.md)):

```sh
docker compose up -d --wait
export LARANET_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=55432;Database=laranet_test;Username=postgres"
export LARANET_TEST_REDIS=127.0.0.1:16379 LARANET_TEST_MAILPIT_SMTP_PORT=19490 LARANET_TEST_MAILPIT_API_PORT=19491
(cd samples/Publishing/Publishing.App && npm ci)       # Node 22, for the tests that drive the JavaScript clients;
                                                      # the tests start `node` from PATH (or LARANET_NODE), so keep Node 22 there
dotnet build LaraNet.slnx -c Release
dotnet test LaraNet.slnx -c Release --no-build
```

To start your own application, pack the packages and use the `laranet-api` template: see [Getting started](docs/guide/getting-started.md).

## Documentation

- [Guide](docs/guide/README.md): how to use each feature, in the order of Laravel's documentation.
- [Parity tables](docs/parity/overview.md): Laravel's API mapped to LaraNet's, area by area.
- [Contributing](CONTRIBUTING.md): building, the test services, the test, AOT, browser and conformance suites, packing, and the benchmarks.
- [ROADMAP](ROADMAP.md): milestone status and the plans ahead.
- [Decision records](docs/decisions/) and their [evidence](docs/evidence/README.md); the [benchmark report](docs/benchmarks/report.md) of the first proof of concept.
- [History](docs/history/): the finished milestone plans and the [original plan](docs/history/original-plan.md).

## Repository

| Folder | What it holds |
|---|---|
| [`src/`](src) | The framework packages: `LaraNet.Core` (with the source generator), `LaraNet.Data`, `LaraNet.Mail`, `LaraNet.Storage`, `LaraNet.Testing`, the Redis and PostgreSQL drivers, and the project template. |
| [`samples/`](samples) | The [publishing sample](samples/Publishing/README.md), and an [issue tracker](samples/SPEC.md) built from the packed packages with a Minimal API twin. |
| [`tests/`](tests) | The xUnit suite, the Native AOT proofs and the Playwright browser suites. |
| [`conformance/`](conformance) | Differential tests against real Laravel, Inertia and Reverb apps. |
| [`benchmarks/`](benchmarks) | The load runner, the Minimal API and Razor Pages baselines, and microbenchmarks. |
| [`scripts/`](scripts) | Benchmark, browser-suite and development scripts. |

LaraNet is released under the [MIT license](LICENSE). Some files are ported from Laravel, Symfony and other projects; [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists them with their licenses. To report a vulnerability, see [SECURITY.md](SECURITY.md).
