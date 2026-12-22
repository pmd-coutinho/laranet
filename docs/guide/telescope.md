# Telescope

`LaraNet.Telescope` is a first-party debugging assistant for LaraNet applications, mirroring [`laravel/telescope`](https://github.com/laravel/telescope) (`v5.20.0`). It records incoming HTTP requests, database queries, exceptions, logs, commands, scheduled tasks, queued jobs, batches, mail (with a sandboxed HTML preview), notifications, gates, events, cache operations, Redis commands, views, models, outgoing HTTP client requests, and explicit dumps, and serves an interactive Vue 3 + Inertia v3 dashboard at `/telescope` with zero external CDN requests.

## Installation

Add the `LaraNet.Telescope` package reference and register it in `Program.cs` (for example in a `laranet-vue` starter kit app):

```csharp
using LaraNet.Telescope;
using LaraNet.Telescope.Http;
using Microsoft.Data.Sqlite;

// 1. Register Telescope services, watchers, commands, and background buffer writer.
services.AddTelescope(options =>
{
    options.ConnectionFactory = _ => new SqliteConnection(connectionString); // or NpgsqlConnection
    options.Watchers.Query.SlowMs = 100;
});

// 2. Map the /telescope dashboard and JSON API routes.
router.MapTelescope(sp.GetRequiredService<TelescopeOptions>());
```

To enable EF Core query and model tracking, attach the observability interceptors on your `DbContext`:

```csharp
using LaraNet.Data;

services.AddDbContext<AppDbContext>((sp, db) =>
{
    db.UseSqlite(connectionString)
      .AddLaraNetObservability(sp);
});
```

The options are built in every scope; `AddLaraNetObservability` hands EF Core the same interceptors each time (one materialization interceptor for the whole process, one query interceptor per event dispatcher and connection name), so EF Core stays on one internal service provider instead of failing with `ManyServiceProvidersCreatedWarning` after 20 requests.

**Model hydrations cost EF Core a slower path, so they are attached only when wanted.** With any materialization interceptor registered, EF Core materializes every row through its interception path: about 1.2 µs and 670 B more per row, even for an interceptor that does nothing (`benchmarks/LaraNet.Hydration.Benchmarks`: 1,000 rows 409 µs without, 1,640 µs with an empty interceptor). EF decides this when a context's options are built, so `AddLaraNetObservability` adds the hydration interceptor only when a `ModelHydrated` listener exists at that moment, or Telescope is enabled with the model watcher's `Hydrations` on (Telescope registers an `IModelHydrationDemand`, since its watcher subscribes when Telescope is first resolved). In production, where Telescope is off, rows materialize exactly as without observability. Things to know: a context built before the first `ModelHydrated` listener was subscribed does not report (a scoped context is built per request, so the next one does); pass `AddLaraNetObservability(sp, alwaysTrackHydration: true)` for a long-lived context whose listener may arrive later. This includes `AddDbContextPool` and `AddDbContextFactory` (and their pooled variant): they build their options once, so a listener subscribed after the first context is never seen unless you pass `alwaysTrackHydration: true`. Whether Telescope wants hydrations is asked once per application, so an installed but disabled Telescope costs nothing per scope.

Run `dotnet run -- telescope:install` to create the `telescope_entries`, `telescope_entries_tags`, and `telescope_monitoring` tables and scaffold `config/telescope.json`. That file holds Laravel Telescope's `config/telescope.php` defaults, and LaraNet loads it ([`config/*.json`](configuration.md#config-json)): `enabled`, `path`, `domain`, `driver`, `ignore_paths`, `hide_query_bindings` and the `watchers` (`"query": {"enabled": false, "slow_ms": 100}`, or `"mail": false`, by the watcher's snake_case name) take effect, with `$env` objects where Laravel calls `env()`. Options set in code with `AddTelescope(options => ...)` win over the file, and an [`IConfigFile`](configuration.md) class with `telescope.*` keys sits below it. `enabled` is `{"$env": "TELESCOPE_ENABLED", "default": null}`: the variable is Laravel's `env('TELESCOPE_ENABLED', true)` cast with PHP's `(bool)` (so `off` and `no` are **on**, an empty value is off), and when it is unset Telescope is on only in local, development, dev, testing and test environments, which is LaraNet's production-off default.

## Production safety (off by default)

- **Off by default in `production`:** when `APP_ENV=production`, `TelescopeOptions.Enabled` defaults to `false`. Zero watchers are registered, no entries are buffered, and no database writes occur unless you explicitly opt in with `TELESCOPE_ENABLED=true` or `options.Enabled = true`. `TELESCOPE_ENABLED` is read like `PULSE_ENABLED` (Laravel's `(bool)` cast, see [Pulse](pulse.md#installation)): `off`, `no`, `disabled`, `n`, `f` and `"false"` in quotes are **on** under that cast, so LaraNet warns at startup (log, console and `about`) and, **in `production`, keeps Telescope off** and logs an error; write `false` or `0` to turn it off, `true` or `1` to turn it on. Telescope stores request payloads, queries, mail and logs, which is why the guard exists.
- **Authorization gate (`viewTelescope`):** every Telescope route — HTML dashboard, Inertia visits, JSON API endpoints, mail preview/download, and embedded assets — is guarded by `AuthorizeTelescopeMiddleware`.
  - In `local` (`APP_ENV=local`), access is allowed by default (matching Laravel's `TelescopeApplicationServiceProvider`).
  - In any non-local environment (including `production`), if no `viewTelescope` gate or custom `TelescopeAuthorization.Callback` is defined, **every request is denied with `403 Forbidden`**.
  - Define a `viewTelescope` gate to grant access to specific users:

```csharp
services.AddGate<User>(gate =>
{
    gate.Define("viewTelescope", user => user.Email == "admin@example.com");
});
```

## Sensitive data & scrubbing

All sensitive data is scrubbed **before** entries are enqueued or written to storage:

- **Request parameters** (default hide list): `password`, `password_confirmation`, `current_password`, `_token`, `token`, `secret`, `api_key`, `access_token`, `refresh_token`, `credit_card`, `card_number`, `cvv`, `ssn`. Masked in query-string URIs, form payloads, and JSON request/response bodies. Add more with `telescope.HideRequestParameters(...)`.
- **Request headers** (default hide list): `authorization`, `proxy-authorization`, `php-auth-pw`, `cookie`, `set-cookie`, `x-xsrf-token`, `x-csrf-token`. Add more with `telescope.HideRequestHeaders(...)`.
- **Cookies & session values:** never stored in clear.
- **Query bindings:** safe parameter values are recorded (matching Laravel), while bindings whose parameter name matches the hide list or whose SQL references a secret-like column (`password`, `passwd`, `pwd`, `secret`, `token`, `api_key`, `private_key`, `credential`, `authorization`, `cookie`, `session`, `app_key`, `salt`, `client_secret`) are masked with `********` before storage. The SQL analyzer covers `=`, `!=`, `<>`, `LIKE`, `ILIKE`, `SIMILAR TO`, `IS NOT DISTINCT FROM`, `[NOT] IN (...)`, `BETWEEN ... AND ...`, and single-row or multi-row `INSERT INTO ... VALUES (...), (...)`. Complex SQL shapes where parameter-to-column mapping cannot be reliably inferred from SQL text alone (for example stored procedure calls, CTE column aliases, or dynamic expressions) and raw string literals embedded in SQL text are not parsed; if your workload passes secrets through such shapes, set `options.HideQueryBindings = true` in `AddTelescope(options => ...)` to mask **every** query binding unconditionally.
- **Secrets & connection strings:** `APP_KEY` and configured database/Redis connection string values are automatically added to `TelescopeOptions.SecretsToScrub` and replaced with `********` anywhere in recorded entries.
- **Payload truncation:** request and response payloads larger than `Watchers.Request.SizeLimitKb` (default `64` KB) are replaced with a size-limit placeholder.
- **Mail previews:** rendered inside `<iframe sandbox="">` (no `allow-scripts`, no `allow-same-origin`) served with `Content-Security-Policy: default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'self'`, and only accessible behind the `viewTelescope` gate.

## Filtering, tagging, and hooks

```csharp
var telescope = sp.GetRequiredService<Telescope>();

// Filter individual entries (bypassed for monitored tags, matching Laravel)
telescope.Filter(entry =>
    entry.Type == EntryType.Exception ||
    entry.Type == EntryType.Request ||
    entry.Tags.Contains("slow"));

// Filter a batch of entries together
telescope.FilterBatch(entries => entries.Any(e => e.Type == EntryType.Exception));

// Add custom tags
telescope.Tag(entry => entry.Type == EntryType.Request ? [$"status:{entry.Content["response_status"]}"] : []);

// Suppress recording for a block
telescope.WithoutRecording(() => DoInternalMaintenance());

// Explicit dump helper (AOT-safe equivalent of PHP's dump())
Telescope.Dump(orderSummary);
```

## Resource limits & resilience

Recording runs through a bounded `Channel<T>` (`BufferCapacity`, default `4096`) flushed off the request path by a background `IHostedService` in configurable chunks (`ChunkSize`, default `1000`; `FlushInterval`, default `250ms`). If the buffer is full, new entries are dropped immediately without blocking requests and `TelescopeBuffer.DroppedEntries` is incremented. If the database is unreachable, failures are swallowed, `TelescopeBuffer.StorageErrors` is incremented, and a single warning is logged until storage recovers.

## Artisan commands

| Command | Description |
|---|---|
| `telescope:install` | Creates the Telescope schema and scaffolds `config/telescope.json` (Laravel's defaults, loaded by LaraNet) and `app/Providers/TelescopeServiceProvider.cs` (in the application's `{RootNamespace}.App.Providers` namespace, as `make:*` uses; call `TelescopeServiceProvider.ConfigureGate(gate, user => ...)` from `AddGate`) |
| `telescope:publish` | Confirms embedded assets are bundled in `LaraNet.Telescope.dll` (zero external files needed) |
| `telescope:prune [--hours=24] [--keep-exceptions]` | Deletes entries older than `--hours` in chunks |
| `telescope:clear` | Deletes all Telescope entries and tags |
| `telescope:pause` | Pauses entry recording (persisted to cache when available) |
| `telescope:resume` | Resumes entry recording |
| `telescope:list [--type=] [--limit=20]` | Lists recent entries in the console |
| `telescope:show <uuid>` | Displays full JSON details for an entry in the console |

## Native AOT

`LaraNet.Telescope` is Native AOT-compatible when using `AdoNetEntriesRepository` (PostgreSQL via `Npgsql` or SQLite via `Microsoft.Data.Sqlite`), with zero trim or AOT warnings verified by `tests/aot/LaraNet.Telescope.AotProof`. The optional EF Core `TelescopeDbContext` is also included for apps that manage migrations through EF Core.

See the [Telescope parity table](../parity/telescope.md) and the [M28 Phase A decision record](../decisions/2026-12-20-m28-telescope.md) for details.
