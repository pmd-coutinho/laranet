# LaraNet.Core

LaraNet is a Laravel-inspired web framework for .NET 10. It runs directly on Kestrel and provides a radix-tree router, middleware, typed form requests with Laravel's validation rules, route model binding, resource policies and guards, sessions and CSRF, Blade-style views, Inertia, broadcasting, cache, localization, queues and events. A source generator, bundled in this package, turns attribute-routed controller actions, views and jobs into reflection-free code at build time, so applications work with trimming and Native AOT.

This package is a proof of concept. It is distributed as a local NuGet package, not from nuget.org: run `scripts/dev/pack-local.sh` in the [LaraNet repository](https://github.com/pmd-coutinho/laranet) to build it into `artifacts/packages`.

## Start a project

```bash
dotnet new install /path/to/packages/LaraNet.Templates.0.4.0-local.nupkg
dotnet new laranet-api -n MyApi --feed /path/to/packages
cd MyApi
dotnet run -- --port 5080          # GET http://localhost:5080/health -> OK
dotnet run -- route:list -vv       # list every route and exit
```

## Documentation

The guide is in the repository's [`docs/guide`](../../docs/guide/README.md):

- [Getting started](../../docs/guide/getting-started.md): the template, a project without it, the minimal application
- [Routing and controllers](../../docs/guide/routing.md), [middleware](../../docs/guide/middleware.md), [requests and responses](../../docs/guide/requests-and-responses.md), [form requests and validation](../../docs/guide/validation.md)
- [Authentication and authorization](../../docs/guide/authentication.md), [sessions, cookies, CSRF and forms](../../docs/guide/browser.md)
- [Views](../../docs/guide/views.md), [Inertia](../../docs/guide/inertia.md), [broadcasting](../../docs/guide/broadcasting.md)
- [Cache](../../docs/guide/cache.md), [localization](../../docs/guide/localization.md), [queues](../../docs/guide/queues.md), [events](../../docs/guide/events.md)
- [Errors, workers, configuration and publishing](../../docs/guide/configuration-and-hosting.md), [testing](../../docs/guide/testing.md)

The [parity report](../../docs/parity/overview.md) rates every Laravel area against LaraNet.
