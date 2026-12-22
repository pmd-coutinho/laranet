# Telescope parity table

Comparison of `LaraNet.Telescope` against [`laravel/telescope`](https://github.com/laravel/telescope) **`v5.20.0`** (commit `c58a99335e18e61e9911a188b8120aa8c59e0d33`, current with Laravel 12).

## Summary

- **Watchers:** 18 / 18 implemented (`Request`, `Command`, `Schedule`, `Job`, `Batch`, `Exception`, `Log`, `Dump`, `Query`, `Model`, `Event`, `Mail`, `Notification`, `Gate`, `Cache`, `Redis`, `View`, `ClientRequest`).
- **Storage schema:** 3 / 3 tables (`telescope_entries`, `telescope_entries_tags`, `telescope_monitoring`) with matching columns and indexes on PostgreSQL and SQLite (both ADO.NET and EF Core `TelescopeDbContext`).
- **Dashboard:** All 19 screens served at `/telescope` via Inertia v3 + Vue 3 + Tailwind v4 from embedded assembly assets (zero CDN, zero `v-html`).
- **Security:** `viewTelescope` gate (local-only default; production with no gate denies all HTML/Inertia/JSON/asset endpoints with 403), CSRF on all mutating endpoints, pre-storage secret scrubbing, sandboxed `<iframe sandbox="">` + strict CSP mail preview, bounded off-request-path buffer with drop counter.

## Watchers

| Laravel Watcher | LaraNet Watcher | Framework Hook | Parity | Notes |
|---|---|---|---|---|
| `RequestWatcher` | `RequestWatcher` | `RequestHandled` event in `HttpKernel` | High | Records method, URI, status, duration, IP, headers, payload, response, memory; scrubs hidden headers/params/cookies before storage; truncates payloads over `SizeLimitKb` |
| `CommandWatcher` | `CommandWatcher` | `CommandStarting` / `CommandFinished` | High | Records command name, exit code, arguments, options, duration; ignores `telescope:*` commands |
| `ScheduleWatcher` | `ScheduleWatcher` | `ScheduledTaskFinished` | High | Records command/description, cron expression, timezone, duration |
| `JobWatcher` | `JobWatcher` | `JobQueued`, `JobProcessing`, `JobProcessed`, `JobFailed` | High | Records pending job and updates status to processed/failed via deferred `EntryUpdate`; links batch ID |
| `BatchWatcher` | `BatchWatcher` | `BatchDispatched` | High | Records batch ID, name, job counts, options |
| `ExceptionWatcher` | `ExceptionWatcher` | `ExceptionReported` in `ExceptionHandler` | High | Computes `family_hash`, groups occurrences on index, captures stack frames via AOT-safe `DiagnosticMethodInfo.Create`, supports resolve endpoint |
| `LogWatcher` | `LogWatcher` | `MessageLogged` in `LaraNetLogger` | High | Respects `LogWatcherOptions.Level`; scrubs hidden keys in log context |
| `DumpWatcher` | `DumpWatcher` + `Telescope.Dump(...)` | Explicit `Telescope.Dump(value)` | Adapted | .NET has no PHP `VarDumper::setHandler`; explicit `Telescope.Dump` / `RecordDump` captures caller file, line, and formatted value cleanly under AOT |
| `QueryWatcher` | `QueryWatcher` | `QueryExecuted` via `QueryEventsInterceptor` (`AddLaraNetObservability`) | High | Records SQL, scrubbed bindings (including multi-row `INSERT`, `LIKE`/`ILIKE`/`IN`/`BETWEEN`), duration, connection; tags slow queries (`>= SlowMs`); supports `HideQueryBindings = true`; skips Telescope's own tables |
| `ModelWatcher` | `ModelWatcher` | `ModelHydrated` (`ModelHydrationInterceptor`) & `eloquent.*` events | High | Records created/updated/deleted actions and aggregates hydrated entity counts per model type per batch. The hydration interceptor is attached to a context only when wanted (EF Core's interception path costs about 1.2 µs and 670 B per row even when idle), so a context built before the first `ModelHydrated` listener does not report unless `alwaysTrackHydration` is passed |
| `EventWatcher` | `EventWatcher` | `EventDispatcher.ListenToAll` | High | Ignores framework events by default (opt-in via `RecordFrameworkEvents()`) and `Ignore` patterns |
| `MailWatcher` | `MailWatcher` | `MessageSent` in `LaraNet.Mail` | High | Records mailable, queued flag, recipients, subject, HTML preview, raw `.eml` download |
| `NotificationWatcher` | `NotificationWatcher` | `NotificationSent` | High | Records notification class, channel, notifiable, queued flag, response |
| `GateWatcher` | `GateWatcher` | `GateEvaluated` in `Gate` | High | Records ability, allowed/denied result, message, arguments; ignores `viewTelescope`/`viewPulse` and `IgnoreAbilities` |
| `CacheWatcher` | `CacheWatcher` | `CacheHit`, `CacheMissed`, `KeyWritten`, `KeyForgotten` | High | Records operation type, key, store; ignores `telescope:*` keys |
| `RedisWatcher` | `RedisWatcher` | `RedisCommandObserver` in `LaraNet.Cache.Redis` | High | Records command, connection, duration; unsubscribes on disposal |
| `ViewWatcher` | `ViewWatcher` | `ViewRenderer.Rendered` | High | Records view name, path, data keys; ignores `Telescope/*` Inertia views; unsubscribes on disposal |
| `ClientRequestWatcher` | `ClientRequestWatcher` | `RequestSending`, `ResponseReceived`, `ConnectionFailed` | High | Records method, URI, status, scrubbed headers/payload/response, duration; no changes to `PendingRequest.cs` |

## API, filtering, and commands

| Laravel Feature | LaraNet Equivalent | Parity | Notes |
|---|---|---|---|
| `Telescope::filter` / `filterBatch` / `tag` | `Telescope.Filter` / `FilterBatch` / `Tag` | Full | `FilterBatch` evaluates complete request/job/command/scoped batches; monitored tags bypass `Filter` and `FilterBatch` |
| `Telescope::hideRequestParameters` / `hideRequestHeaders` | `Telescope.HideRequestParameters` / `HideRequestHeaders` | Full | Scrubbed before storage across URI query strings, form payloads, JSON request/response bodies, and headers |
| `Telescope::night()` / `avatar()` | `Telescope.Night()` / `Avatar(...)` | High | Night mode toggles dark theme in dashboard; `Avatar(...)` populates `content.user.avatar` on authenticated request entries |
| `Telescope::withoutRecording` / `startRecording` / `stopRecording` | `Telescope.WithoutRecording` / `StartRecording` / `StopRecording` | Full | Uses `AsyncLocal` suppression + cache-synced pause flag (`PauseCacheKey`) across processes |
| `config/telescope.php` | `config/telescope.json` (loaded, `$env` syntax), `telescope.*` keys in an `IConfigFile`, or `TelescopeOptions` in code (code wins) | High | Binds `enabled`, `path`, `domain`, `driver`, `ignore_paths`, `hide_query_bindings`, every watcher's on/off switch, `watchers.query.slow_ms`, `watchers.log.level`, `watchers.request.size_limit_kb`, `watchers.model.hydrations`, `watchers.dump.always`. `TELESCOPE_ENABLED` is `(bool) env('TELESCOPE_ENABLED', true)` as in PHP (`off`/`no` are on, empty is off); differs by keeping the production-off default when the variable is unset, by warning on ambiguous negatives (`off`, `no`, ...) and by keeping Telescope off in production for them (Laravel turns it on). Not read: Laravel's `middleware`, `storage.database.connection`, `queue.*`, `only_paths`, `ignore_commands`, `watchers.*` settings other than those listed |
| `Telescope::auth` & `viewTelescope` gate | `TelescopeAuthorization.Callback` & `viewTelescope` `Gate` | Full | Local-only default; production with no gate returns 403 on every route and JSON endpoint |
| `telescope:install`, `publish`, `prune`, `clear`, `pause`, `resume` | Same 6 commands + `telescope:list` and `telescope:show` | Full | `prune` supports `--hours` and `--keep-exceptions` in chunked deletes |
| Dashboard screens (19) | `/telescope/{screen}` (Inertia v3 + Vue 3 + Tailwind v4) | Full | Embedded in `LaraNet.Telescope.dll`, zero CDN, zero `v-html`, sandboxed mail preview iframe |

## Security improvements over upstream

1. **Query binding scrubbing:** Laravel stores raw query bindings. LaraNet records safe bindings for debugging parity, but automatically masks bindings matching the hide list or secret-named SQL columns (`password`, `token`, `secret`, `api_key`, etc.) before storage.
2. **Sandboxed mail preview:** Served with `Content-Security-Policy: default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'self'` inside `<iframe sandbox="">`, verified by Playwright that scripts in mail bodies cannot execute.
3. **Zero CDN:** All JS and CSS are bundled into `LaraNet.Telescope.dll` as embedded resources; verified by Playwright that zero external network requests are made.
4. **Bounded off-request-path buffer:** Uses a bounded `Channel<T>` with atomic `DroppedEntries` and `StorageErrors` counters and log-once outage suppression so a database outage never fails or slows application requests.
