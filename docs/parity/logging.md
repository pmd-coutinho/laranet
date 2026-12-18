# M25 · Logging and Context: parity with Laravel 12

This table maps Laravel 12's logging (`Illuminate\Log\LogManager`, `config/logging.php`, Monolog's `LineFormatter`
and `PsrLogMessageProcessor`) and `Illuminate\Log\Context\Repository` (the `Context` facade) to LaraNet's
`LaraNet.Core.Logging`. The reference is `laravel/framework` v12.77.0 with Monolog 3, recorded by
[`conformance/m25-laravel/laravel.php`](../../conformance/m25-laravel/laravel.php) (sections `context` and
`log_format`). The decision record is [2026-12-18-m25-request-layer.md](../decisions/2026-12-18-m25-request-layer.md);
the guide is [Logging](../guide/logging.md).

Status words:

- **Same** behaves as Laravel's; the named test proves it.
- **Different** exists and differs as described.
- **Extension** is a LaraNet addition.
- **Left out** does not exist; the reason is given.

Tests are `Class.Method` in `tests/LaraNet.Tests/RequestLayer/`.

## `Context`

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `add`, `addIf`, `addHidden`, `addHiddenIf`, `get`, `getHidden`, `pull`, `pullHidden`, `only`, `except`, `all`, `allHidden`, `has`, `missing`, `forget`, `forgetHidden`, `flush` | The same names on `Context` (static) and `ContextRepository` | Same | `NamesSessionContextConformanceM25Tests.ContextOperationsScopesAndPayloadMatchLaravel` |
| `push`, `pop`, `pushHidden`, `popHidden`, `stackContains`, `hiddenStackContains`, `increment`, `decrement`, `remember`, `rememberHidden`, `when`, `scope` | The same | Same | `push` onto a value that is not a stack throws Laravel's message. Same test |
| `pop` on a missing key: PHP's "Undefined array key" warning, an `ErrorException` | `InvalidOperationException` | Different | An error either way. Same test |
| Any PHP value (objects too, `serialize()`d) | Strings, numbers, booleans, null, and lists and maps of them, up to 32 levels deep; anything else is refused when added | Different | What goes into a job payload is a safe subset, restored without creating arbitrary types. `ContextLoggingM25Tests.HydrationReadsOnlyTheSafeSubset` |
| One context per request or job | The kernel and the queue worker start an empty context for each request and job; it never reaches the next one | Same | `ContextLoggingM25Tests.ContextFromOneRequestNeverReachesAnother` |
| `dehydrating()`, `hydrated()` callbacks | `Context.Dehydrating(...)`, `Context.Hydrated(...)` | Same | `ContextLoggingM25Tests.AJobPayloadCarriesTheContextUnderLaravelsKeyOnlyWhenThereIsSome` |

## Context in queued jobs and broadcasts

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| The payload key `illuminate:log:context` with `data` and `hidden`, written only when there is context | The same key and shape, with JSON values | Different | Laravel stores each value as a PHP `serialize()` string; LaraNet stores JSON. Payloads are not shared with PHP workers. `NamesSessionContextConformanceM25Tests.ContextOperationsScopesAndPayloadMatchLaravel`, `ContextLoggingM25Tests.AJobPayloadCarriesTheContextUnderLaravelsKeyOnlyWhenThereIsSome` |
| The worker restores the dispatching request's context, data and hidden, for the job | The same, on every queue driver | Same | `ContextLoggingM25Tests.AQueuedJobRunsWithTheDispatchingContextAndNothingElse` |
| The `sync` queue runs the job with the context restored from its payload | The same | Same | `ContextLoggingM25Tests.TheSyncQueueRunsTheJobInItsOwnContext` |
| Queued broadcasts (`BroadcastEvent` is a job) carry the context | The same: `BroadcastEventJob`'s payload has the key, and the worker broadcasts with that context restored | Same | `ContextLoggingM25Tests.AJobPayloadCarriesTheContextUnderLaravelsKeyOnlyWhenThereIsSome`, `ContextLoggingM25Tests.AQueuedBroadcastRunsWithTheDispatchingContext` |
| A payload whose context cannot be read | The job fails (and is retried or recorded as failed); the worker keeps running | Same | `ContextLoggingM25Tests.AJobWhosePayloadContextCannotBeReadFailsInsteadOfStoppingTheWorker` |

## Context in log records

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `ContextLogProcessor`: `Context::all()` as the record's `extra`; hidden context never | The same | Same | `NamesSessionContextConformanceM25Tests.LogRecordsCarryContextAsExtraAndNeverHiddenContext` |
| `Log::withContext()` (one channel), `Log::withoutContext()`, `Log::shareContext()` (every channel, now and later), `sharedContext()`, `flushSharedContext()` | The same on `Log` and `LogManager`, for the rest of the request or job | Same | `ContextLoggingM25Tests.WithContextAndShareContextLastForOneRequestOrJob` |
| `ILogger` (Microsoft.Extensions.Logging) | Records go to the default channel with the context; hidden context never | Extension | `ContextLoggingM25Tests.MicrosoftLoggingWritesToTheDefaultChannelWithContextAndNeverHiddenContext` |

## Channels (`config/logging.php`)

LaraNet reads the `logging` configuration file (or uses Laravel's default `config/logging.php` when there is none) and
writes with its own handlers, which follow Monolog's. `services.AddLogChannels()` registers the `LogManager` and an
`ILoggerProvider`, so `ILogger<T>` writes to the default channel too. Microsoft's own providers (console, debug,
EventSource, systemd's journal through `AddSystemdConsole`) can sit beside it; the mapping below says which channel a
provider replaces.

| Laravel driver | LaraNet | Microsoft.Extensions.Logging counterpart | Status | Notes and test |
|---|---|---|---|---|
| `single` (`path`, `level`, `permission`, `replace_placeholders`) | `FileLogHandler`: one file, appended | None built in | Same | `ContextLoggingM25Tests.SingleDailyStackAndNullChannelsWriteWhereLaravelsDo` |
| `daily` (`days`) | `DailyFileLogHandler`: `laravel-YYYY-MM-DD.log`, older files deleted after `days` | None built in | Same | Same test |
| `stack` (`channels`, `ignore_exceptions`) | Every channel's handlers; `replace_placeholders` when any channel has it | Several providers | Same | Same test |
| `stderr` (`monolog` with `StreamHandler` on `php://stderr`) | `StreamLogHandler` on standard error; `php://stdout` and a file path too | `AddConsole()` with `LogToStandardErrorThreshold` | Same | Laravel's line on standard error. `LogDriversM25Tests.ErrorlogAndStderrWriteLaravelsLineToStandardError` |
| `syslog` (`facility`) | `SyslogLogHandler`: RFC 3164 datagrams to `/dev/log` (dropped where there is none; a failed send, such as a restarting daemon, closes the socket and the next record connects again, as `syslog(3)` does; a record is sent whole, and cut on a character boundary only when the socket refuses its size (a datagram over the socket buffer, about 200 KiB on Linux), as `syslog(3)` truncates at the transport; a stalled daemon stops a send after two seconds), with `Str::snake(app.name, '-')` as the ident and Laravel's default line format | `AddSystemdConsole()` with journald | Same | One datagram per record: `<facility + severity>ident[pid]: [date] channel.LEVEL: message context extra`, the channel's level applied. syslog(3) adds its own header to Laravel's; LaraNet writes the datagram itself. `LogDriversM25Tests.SyslogSendsOneDatagramWithTheFacilitySeverityAndIdent`, `LogDriversM25Tests.SyslogWithoutASocketDropsRecordsInsteadOfFailing`, `Round3FixesM25Tests.ASyslogRestartDoesNotTurnTheChannelOff`, `Round3FixesM25Tests.AnOversizedSyslogRecordIsTruncatedAndTheChannelKeepsWriting`, `Round3FixesM25Tests.ARecordTheSocketTakesIsSentWholeWhateverItsSize`, `Round3FixesM25Tests.ATruncatedSyslogRecordNeverEndsInHalfACharacter` |
| `errorlog` | Standard error (PHP's `error_log` goes to the SAPI's log; a .NET process has none) | `AddConsole()` | Different | `LogDriversM25Tests.ErrorlogAndStderrWriteLaravelsLineToStandardError` |
| `null` (`monolog` with `NullHandler`) | `NullLogHandler` | No provider | Same | Same test |
| `custom` (`via`), `Log::extend()` | `LogManager.Extend(driver, factory)`; `via` names a registered factory | A custom `ILoggerProvider` | Different | A factory, not a class name; it gets the channel's whole configuration, as the `via` class's `__invoke($config)` does. An unregistered `via` falls back to the emergency logger. `LogDriversM25Tests.ACustomChannelIsBuiltByTheFactoryItsViaNames` |
| `monolog` with other handlers | — | — | Left out | Only `StreamHandler` and `NullHandler`; others throw and the emergency logger takes the record |
| `slack`, `papertrail` | Documented only: using one falls back to the emergency logger | — | Left out | Register a handler with `LogManager.Extend("slack", ...)`. `ContextLoggingM25Tests.SingleDailyStackAndNullChannelsWriteWhereLaravelsDo` |
| The emergency logger (`logging.channels.emergency`) when a channel cannot be built | The same file and message | — | Same | Same test |
| `Log::build([...])` (on-demand channels), `Log::stack([...])` | `Log.Build(config)`, `Log.Stack(channels)` | — | Same | Same test |

## Format

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| Monolog's `LineFormatter`: `[%datetime%] %channel%.%level_name%: %message% %context% %extra%` with Laravel's date format | `LineFormatter.Format`, the same text | Same | `NamesSessionContextConformanceM25Tests.LineFormatterAndPlaceholdersMatchMonolog` |
| `PsrLogMessageProcessor` (`replace_placeholders`): `{name}` from the context, scalars, null, booleans, dates, arrays | `LineFormatter.ReplacePlaceholders`, the same results | Same | Same test |
