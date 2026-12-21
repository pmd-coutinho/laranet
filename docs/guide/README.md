# LaraNet guide

How to use each part of LaraNet, in the order of Laravel's documentation. Each page links to its [parity table](../parity/overview.md), which maps Laravel's API to LaraNet's method by method, and to the decision record that explains the differences.

## Getting started

- [Getting started](getting-started.md): the `laranet-vue` starter kit and `laranet-api` template, first-run steps, and running the bundled tests.
- [Starter kit](starter-kit.md): anatomy of a generated `laranet-vue` app, security defaults, and two-factor authentication.
- [Coming from Laravel](from-laravel.md): concepts that map 1:1 and what differs (EF Core, DI, build-time checks, Native AOT).
- [Laravel to LaraNet cheat sheet](laravel-cheat-sheet.md): artisan commands, folders, common APIs, and testing side by side.
- [Configuration](configuration.md): `.env` files, environments, the `config/*.json` repository with dot notation, and `config:cache`.
- [Logging](logging.md): `config/logging.php` channels, `Log`, `Log.WithContext` and `ShareContext`, and `Context` in logs and queued jobs.
- [Errors](errors.md): the exception handler and `WithExceptions`, `Abort`, `Report` and `Rescue`, error views and the debug page.
- [Errors, workers, configuration and publishing](configuration-and-hosting.md): error responses, hosted workers, `AppConfig`, trimmed and Native AOT publishing.

## The basics

- [Resource controllers, API resources and streaming responses](resources.md)
- [Routing and controllers](routing.md): attribute routes, the source generator, build and startup diagnostics, `route:list -vv`, route model binding.
- [Middleware](middleware.md): Laravel's global stack, named middleware with parameters, groups and priority, trusted proxies and hosts, input trimming, cache headers and CORS.
- [Requests and responses](requests-and-responses.md)
- [Form requests and validation](validation.md): Laravel's validation rules, checked at build time, and typed query strings.
- [Sessions, cookies, CSRF and forms](browser.md): browser routes, redirects and named routes, uploads, static files, Vite and its HMR proxy.
- [Sessions](sessions.md): the file and Redis stores, typed values and `config/session.php`.
- [Views](views.md): Blade-style server-rendered views. The [dialect specification](blade-dialect.md) defines the template language.
- [Inertia](inertia.md): Vue pages through the Inertia v3 protocol.

## Security

- [Authentication and authorization](authentication.md): the current user, resource policies, [gates](authentication.md#gates-m24), guards, hashing, remember-me, API tokens, password reset and email verification.
- [Encryption](encryption.md): `Encrypter` in Laravel's payload format, key rotation with `APP_PREVIOUS_KEYS`, and encrypted EF Core columns.

## Digging deeper

- [Broadcasting](broadcasting.md): the Reverb-compatible websocket server and Inertia live props. The [protocol](broadcasting-protocol.md) is the wire contract.
- [Artisan console](console.md): one command entry point, signatures checked at build time, the built-in commands, `make:*` and maintenance mode.
- [Cache](cache.md)
- [Events](events.md)
- [File storage](storage.md)
- [HTTP client](http-client.md): requests, retries, pools, named clients, security defaults and `Http.Fake`.
- [Localization](localization.md)
- [Mail](mail.md)
- [Notifications](notifications.md)
- [Queues and jobs](queues.md)
- [Strings](strings.md): `Str`, `Stringable`, safe Markdown, Unicode case/slugs, inflection, UUIDs and ULIDs.
- [Arrays and collections](collections.md): `Arr`, `Collection`, `LazyCollection`, key preservation, and when to prefer LINQ.
- [Processes and other helpers](helpers.md): `Number`, `Pipeline`, `Process`, `Concurrency`, `Lottery`, `Sleep` and test fakes.
- [Task scheduling](scheduling.md): `Schedule`, cron and frequency helpers, overlap and one-server locks, `schedule:run` and `schedule:work`.
- [Telescope](telescope.md): first-party debugging dashboard (18 watchers, Inertia v3 + Vue 3 UI, pre-storage scrubbing, `viewTelescope` gate, Native AOT).
- [Pulse](pulse.md): first-party performance monitoring dashboard (10 recorders, 9 built-in cards + custom cards, PostgreSQL/SQLite + optional Redis Stream ingest, `viewPulse` gate, Native AOT).

## Database

- [Database](database.md): EF Core helpers (scopes, pagination, transactions), model events, factories and seeders.
- [Pagination](pagination.md): Laravel's three paginators over EF Core queries, their JSON, URLs, `links()` views, API resources and Inertia.
- [Database conveniences](database-conveniences.md): `FindOrFail` and its 404, soft deletes, timestamps, global scopes, transactions with deadlock retry, pruning, and the migration commands.

## Testing

- [Testing](testing.md): feature tests with `LaraNet.Testing`, fakes, and testing without a server.

The [publishing sample](../../samples/Publishing) uses most of these features in one application.
