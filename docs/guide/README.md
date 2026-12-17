# LaraNet guide

How to use each part of LaraNet, in the order of Laravel's documentation. Each page links to its [parity table](../parity/overview.md), which maps Laravel's API to LaraNet's method by method, and to the decision record that explains the differences.

## Getting started

- [Getting started](getting-started.md): the `laranet-api` template, a project without it, the minimal application and its namespaces.
- [Errors, workers, configuration and publishing](configuration-and-hosting.md): error responses, hosted workers, `AppConfig`, trimmed and Native AOT publishing.

## The basics

- [Resource controllers, API resources and streaming responses](resources.md)
- [Routing and controllers](routing.md): attribute routes, the source generator, build and startup diagnostics, `--routes`, route model binding.
- [Middleware](middleware.md)
- [Requests and responses](requests-and-responses.md)
- [Form requests and validation](validation.md): Laravel's validation rules, checked at build time, and typed query strings.
- [Sessions, cookies, CSRF and forms](browser.md): browser routes, redirects and named routes, uploads, static files and Vite.
- [Views](views.md): Blade-style server-rendered views. The [dialect specification](blade-dialect.md) defines the template language.
- [Inertia](inertia.md): Vue pages through the Inertia v3 protocol.

## Security

- [Authentication and authorization](authentication.md): the current user, resource policies, guards, hashing, remember-me, API tokens, password reset and email verification.

## Digging deeper

- [Broadcasting](broadcasting.md): the Reverb-compatible websocket server and Inertia live props. The [protocol](broadcasting-protocol.md) is the wire contract.
- [Cache](cache.md)
- [Events](events.md)
- [File storage](storage.md)
- [Localization](localization.md)
- [Mail](mail.md)
- [Notifications](notifications.md)
- [Queues and jobs](queues.md)

## Database

- [Database](database.md): EF Core helpers (scopes, pagination, transactions), model events, factories and seeders.

## Testing

- [Testing](testing.md): feature tests with `LaraNet.Testing`, fakes, and testing without a server.

The [publishing sample](../../samples/Publishing) uses most of these features in one application.
