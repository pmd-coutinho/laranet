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

Run `dotnet run -- telescope:install` to create the `telescope_entries`, `telescope_entries_tags`, and `telescope_monitoring` tables and scaffold `config/telescope.json`. That file is a reference copy of Laravel Telescope's `config/telescope.php` defaults: LaraNet does not load `config/*.json`, so set options in code with `AddTelescope(options => ...)`, or put the same `telescope.*` keys in an [`IConfigFile`](configuration.md) class, which `TelescopeOptions` reads.

## Production safety (off by default)

- **Off by default in `production`:** when `APP_ENV=production`, `TelescopeOptions.Enabled` defaults to `false`. Zero watchers are registered, no entries are buffered, and no database writes occur unless you explicitly opt in with `TELESCOPE_ENABLED=true` or `options.Enabled = true`.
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
| `telescope:install` | Creates the Telescope schema and scaffolds `config/telescope.json` (a reference copy of Laravel's defaults; LaraNet does not load it) and `app/Providers/TelescopeServiceProvider.cs` (in the application's `{RootNamespace}.App.Providers` namespace, as `make:*` uses; call `TelescopeServiceProvider.ConfigureGate(gate, user => ...)` from `AddGate`) |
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
