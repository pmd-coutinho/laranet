# Pulse

`LaraNet.Pulse` is LaraNet's first-party application performance monitoring dashboard, mirroring `laravel/pulse` `v1.12.0`. It records aggregated metrics off the request path into PostgreSQL or SQLite (with optional Redis stream buffering via `LaraNet.Pulse.Redis`), renders 9 built-in cards plus custom cards in an embedded Inertia v3 + Vue 3 dashboard with zero CDN dependencies, and is Native AOT compatible.

See the [Pulse parity table](../parity/pulse.md) and the [M28 Phase B decision record](../decisions/2026-12-20-m28-pulse.md) for every recorder, configuration option, and intentional difference from Laravel.

## Installation

Register `LaraNet.Pulse` in DI and map its dashboard routes:

```csharp
using LaraNet.Core.Configuration;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Pulse;
using LaraNet.Pulse.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddSingleton(new ApplicationEnvironment("local"));
services.AddSingleton<ConfigRepository>();
services.AddWeb();
services.AddInertia();

services.AddPulse(options =>
{
    options.ConnectionFactory = _ => new SqliteConnection("Data Source=pulse.db");
    options.Recorders.SlowRequests.ThresholdMs = 1000;
    options.Recorders.SlowQueries.ThresholdMs = 1000;
});

var router = new RadixRouter();
services.AddSingleton<IRouter>(router);
```

Then mount the dashboard (default path `/pulse`):

```csharp
router.MapPulse(serviceProvider.GetRequiredService<PulseOptions>());
```

The three Pulse tables (`pulse_values`, `pulse_entries`, `pulse_aggregates`) are created automatically on first use (or explicitly via `IPulseStorage.EnsureSchemaAsync()`).

Pulse is on unless `options.Enabled`, the `pulse.enabled` configuration value or `PULSE_ENABLED` says otherwise, in that order (a configured value that is not `null` decides before the variable is read); with none of them set it is off when `APP_ENV=production` (Laravel's default is on everywhere).

`PULSE_ENABLED` is Laravel's `(bool) env('PULSE_ENABLED', true)`: `false`, `(false)`, `null`, `(null)`, `empty`, `0`, an empty value and `"0"` are off, and every other value is on, **including `off`, `no`, `disabled`, `n`, `f`, `"false"` in quotes and `false ` with a space**. `off` and `no` used to switch Pulse off in LaraNet; under Laravel's cast they switch it on, so check your `.env` files.

Because that is rarely what someone writing `off` means, LaraNet adds a guard around the cast. When the value is one of those ambiguous negatives (`off`, `no`, `disabled`, `n`, `f`, or `false`/`0`/`null`/`empty` with spaces or quotes, in any case):

- in any environment, a warning goes to the log when the server starts and to standard error when a console command starts, and `about` shows it under Pulse: `PULSE_ENABLED is "off", which Laravel's env() cast reads as ON ... Write false or 0 to turn it off.`;
- in `production`, it is an error instead and **Pulse stays off**: the value is not trusted to mean "on". Write `true` or `1` to turn it on there, `false` or `0` to turn it off.

`Enabled` set in code decides over all of this and warns about nothing. With a cached configuration (`config:cache`) whose `pulse.enabled` is `null`, the variable is not read again: the cache already decided, so the environment default applies.

### Slow queries from EF Core

The slow queries card records the `QueryExecuted` events of EF Core contexts that attach the LaraNet interceptors:

```csharp
using LaraNet.Data;

services.AddDbContext<AppDbContext>((sp, db) =>
{
    db.UseNpgsql(connectionString)
      .AddLaraNetObservability(sp);
});
```

The options are built in every scope; `AddLaraNetObservability` hands EF Core the same interceptors each time, so it stays on one internal service provider (a new materialization interceptor per scope made EF Core fail with `ManyServiceProvidersCreatedWarning` after 20 requests).

Pulse records queries, not entity hydrations: `AddLaraNetObservability` adds the per-row hydration interceptor only when something listens to `ModelHydrated` (see the [Telescope guide](telescope.md)), so a Pulse-only application pays nothing per materialized row.

## Authorization (`viewPulse` gate)

By default, Pulse is **only** accessible in the `local` environment (matching Laravel Pulse's local-only default). In any non-local environment (`development`, `staging`, `production`), every Pulse route—including `/pulse`, `/pulse/pulse-api/cards`, `/pulse/pulse-api/cards/{card}`, `/pulse/pulse-api/clear`, and `/pulse/assets/*`—returns HTTP **403 Forbidden** unless a `viewPulse` gate allows the authenticated user:

```csharp
services.AddGate<AppUser>(gate =>
{
    gate.Define("viewPulse", user => user is { IsAdmin: true });
});
```

You can also restrict Pulse to a dedicated hostname via `options.Domain = "pulse.internal.example"`. Requests arriving on any other `Host` header return `404 Not Found`.

## Filtering, Ignoring, and User Resolution

Register a filter predicate, suppress recording during an operation, or resolve user display names for the Application Usage card:

```csharp
var pulse = serviceProvider.GetRequiredService<LaraNet.Pulse.Pulse>();

// Filter entries before they enter storage
pulse.Filter(item => item is not PulseEntry e || e.Key != "/healthz");

// Ignore work temporarily (async-safe via AsyncLocal)
pulse.Ignore(() =>
{
    // Nothing recorded inside this scope
});
```

To resolve user IDs into display names, emails, and avatars on the Application Usage card, register an `IPulseUserResolver` in DI:

```csharp
public sealed class AppPulseUserResolver : IPulseUserResolver
{
    public Task<IReadOnlyDictionary<string, PulseUser>> ResolveAsync(
        IReadOnlyList<string> userIds, CancellationToken ct = default)
    {
        var map = userIds.ToDictionary(
            id => id,
            id => new PulseUser(id, $"User {id}", $"user{id}@example.com", null));
        return Task.FromResult<IReadOnlyDictionary<string, PulseUser>>(map);
    }
}
```

## Custom Cards

Implement `IPulseCard` and register it with `pulse.AddCard(...)`:

```csharp
public sealed class ActiveTenantsCard : IPulseCard
{
    public string Name => "active-tenants";
    public string Title => "Active Tenants";

    public Task<JsonObject> ResolveAsync(
        IPulseStorage storage, PulsePeriod period, CancellationToken ct = default) =>
        Task.FromResult(new JsonObject
        {
            ["active"] = 42,
            ["period"] = period.Slug,
        });
}
```

## Optional Redis Ingest (`LaraNet.Pulse.Redis`)

To offload high-throughput writes from the database into a Redis Stream (`laravel:pulse:ingest`), add `LaraNet.Pulse.Redis` and call `AddPulseRedisIngest(...)`, then run `pulse:work` as a dedicated worker process to drain the stream into `IPulseStorage`:

```csharp
services.AddPulse(options =>
{
    options.ConnectionFactory = _ => new NpgsqlConnection(connectionString);
    options.IngestDriver = "redis";
});
services.AddPulseRedisIngest(redisConnectionMultiplexer);
```

If Redis or the database is temporarily unavailable, Pulse drops excess items from its bounded buffer (`PulseBuffer.DroppedItems`) without failing or blocking HTTP requests.

## Sensitive Data Scrubbing

Before any item reaches storage:
- Query strings and fragments are stripped from recorded request and outgoing HTTP URLs by default (matching Laravel Pulse).
- Query parameter bindings are **never** stored; inline SQL string literals compared against hidden columns (`password`, `token`, `secret`, `api_key`, etc.)—including `INSERT INTO ... VALUES (...)` statements—are masked with `********`.
- Bearer tokens, connection string passwords, URI credentials, and any configured `options.SecretsToScrub` values are masked across all keys.

## Artisan Commands

| Command | Purpose |
|---|---|
| `pulse:check` | Daemon: records server metrics (`ServersRecorder`) every 5 seconds until stopped or `pulse:restart`; `--once` takes a single snapshot and exits. |
| `pulse:work` | Daemon: drains the configured `IPulseIngest` (e.g. Redis Stream) into `IPulseStorage` until stopped or `pulse:restart`; `--stop-when-empty` exits once the stream is empty. |
| `pulse:clear` | Purges all Pulse tables, or specific types via `--type=slow_query`. As in Laravel Pulse (`ConfirmableTrait`), in production it asks first, and without a terminal it refuses and exits 1 unless `--force` is passed. |
| `pulse:purge` | Alias for `pulse:clear`, with the same production confirmation. |
| `pulse:restart` | Signals running `pulse:check` and `pulse:work` daemons to gracefully restart via cache timestamp. |
| `pulse:install` | Writes `config/pulse.json` with Laravel Pulse v1.12.0 defaults (`enabled` is `null`, leaving the decision to `PULSE_ENABLED` and `APP_ENV`) and `app/Providers/PulseServiceProvider.cs` in the application's `{RootNamespace}.App.Providers` namespace (the namespace `make:*` uses); call `PulseServiceProvider.ConfigureGate(gate, user => ...)` from `AddGate`. Existing files are kept unless `--force` is passed. LaraNet loads `config/pulse.json` ([`config/*.json`](configuration.md#config-json)): `enabled`, `path`, `domain`, `ingest`, `storage` and every recorder's `enabled`, `sample_rate` and `threshold` take effect, with `$env` objects where Laravel calls `env()`. Options set in code with `AddPulse(options => ...)` win over the file, and a `pulse` [`IConfigFile` class](configuration.md) sits below it. `PULSE_ENABLED` is Laravel's `env('PULSE_ENABLED', true)` cast with PHP's `(bool)`: `off` and `no` are **on**, `false`, `0`, `null`, `empty` and an empty value are off. When it is unset, Pulse is off in `production` (LaraNet's safety default; Laravel's is on). |
