# Errors, workers, configuration and publishing

## Errors and logging

An unhandled exception in an action or middleware returns Laravel's `500 {"message": "Server Error"}` (since M24; it was `{"error":"Internal Server Error"}`) with an `X-Correlation-Id` header (the request's own `X-Correlation-Id` if it sent a valid one). The exception is logged through `ILogger<HttpKernel>` when logging is registered, and written to standard error otherwise. A request that matches no route gets a plain-text `404 Not Found`, or an HTML page when it comes from a browser and the app has web routes. Web routes render HTML error pages ([Browser routes](browser.md#browser-routes)). The exception handler, `WithExceptions`, error views and the debug page are described in [Errors](errors.md).

## Workers and configuration

- `Application.Configure().WithWorker<TWorker>()` registers an `IHostedService` (for example a `BackgroundService`). `RunAsync` starts it with the server and stops it on shutdown.
- `Application.Configure().WithConfig("appsettings.json")` loads a flat `AppConfig` (inject `AppConfig`). `config.Get("Section:Key")` checks the `SECTION_KEY` environment variable first. For `.env` files, environments and Laravel-style `config/*.json` files read with dot notation, see [configuration](configuration.md).

## Publishing

A trimmed self-contained publish (`-p:PublishTrimmed=true`) of the M6 issue tracker builds with no trim warnings and passes its HTTP contract. Core is marked trimmable and annotated: `Response.Json<T>(T, int)` and `Request.JsonAsync<T>` without a `JsonTypeInfo` use reflection and warn under trimming, so pass generated metadata (`AppJsonContext.Default.X`) instead. A Native AOT publish (`-p:PublishAot=true`, linux-x64) of the same sample also builds with no warnings and passes the contract. It starts in about 16 ms and is a single 9 MB file. Publishing needs a native toolchain (clang and `objcopy`), and the binary needs a glibc at least as new as the one it was linked against. A binary linked on NixOS also records a Nix store loader path. LaraNet.Data does not make EF Core AOT-ready: an EF Core application needs a compiled model and must not run migrations from the AOT binary.
