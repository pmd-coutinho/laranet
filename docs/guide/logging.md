# Logging

LaraNet logs through `ILogger<T>` (Microsoft.Extensions.Logging) as any .NET application does. Since M25 it also has
Laravel's logging: channels from `config/logging.php`, the `Log` facade, `Log.WithContext` and `Log.ShareContext`, and
Laravel's `Context`, which reaches log records, queued jobs and broadcasts. Every difference from Laravel is in the
[logging parity table](../parity/logging.md).

## Channels

```csharp
Application.Configure()
    .WithServices(s => s.AddLogChannels())
```

`AddLogChannels` reads the `logging` configuration file (an [`IConfigFile`](configuration.md) named `logging`), or Laravel's default
`config/logging.php` when there is none. It also routes `ILogger` records to the default channel. Then:

```csharp
Log.Info("Order {id} shipped", new Dictionary<string, object?> { ["id"] = order.Id });
Log.Channel("slow-queries").Warning("Query took {ms} ms", new Dictionary<string, object?> { ["ms"] = 950 });
Log.Stack(["single", "stderr"]).Error("Payment failed");
```

Lines are written in Monolog's format, `[2026-12-18 10:11:12] production.INFO: Order 42 shipped {"id":42} []`, so
tools that read Laravel's logs read LaraNet's.

A configuration in Laravel's shape:

```json
{
  "default": "stack",
  "channels": {
    "stack": { "driver": "stack", "channels": ["daily", "stderr"], "ignore_exceptions": false },
    "daily": { "driver": "daily", "path": "storage/logs/laravel.log", "level": "debug", "days": 14, "replace_placeholders": true },
    "stderr": { "driver": "monolog", "handler": "Monolog\\Handler\\StreamHandler", "handler_with": { "stream": "php://stderr" } }
  }
}
```

### From Laravel's drivers to .NET

| `config/logging.php` driver | In LaraNet | If you would rather use a Microsoft.Extensions.Logging provider |
|---|---|---|
| `single` | One file, appended | Serilog's file sink |
| `daily` | `laravel-YYYY-MM-DD.log`, keeping `days` files | Serilog's rolling file sink |
| `stack` | Every listed channel | Several providers at once |
| `stderr` (`monolog` + `StreamHandler`) | Standard error (`php://stdout` and file paths too) | `AddConsole()` |
| `syslog` | RFC 3164 datagrams to `/dev/log` (reconnects after a failed send, like `syslog(3)`; a record is sent whole and cut, on a character boundary, only when the socket refuses its size) with `facility`, `Str::snake(app.name, '-')` as the ident and Laravel's line format | `AddSystemdConsole()` under systemd |
| `errorlog` | Standard error | `AddConsole()` |
| `null` | Nothing | — |
| `custom` (`via`) | `manager.Extend("name", config => handlers)` | Your own `ILoggerProvider` |
| `slack`, `papertrail` | Documented only: register a handler with `Extend` | A provider from the service's SDK |

`AddLogChannels(m => m.Extend("slack", config => [new MySlackHandler(...)]))` adds a driver. A channel that cannot be
built falls back to Laravel's emergency logger (`storage/logs/laravel.log`) and says so in that file.

You can keep Microsoft's providers beside the channels (`services.AddLogging(b => b.AddConsole())`): `ILogger` writes
to both.

## Context

`Context` is information about the current request or job that every log record carries, as Laravel's does:

```csharp
public sealed class AddRequestId : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        Context.Add("request_id", request.Header("X-Request-Id") ?? Guid.NewGuid().ToString());
        Context.AddHidden("api_key_id", request.Header("X-Api-Key-Id"));   // never logged
        return next(request);
    }
}
```

Records get the context as `extra`. Hidden context is never logged, but jobs carry it. Laravel's API is there: `Add`, `AddIf`,
`AddHidden`, `Get`, `Has`, `Forget`, `Push`/`Pop` (stacks), `Increment`, `Remember`, `When`, `Scope`, and the
`Dehydrating`/`Hydrated` callbacks.

Each request and each job starts with an empty context, so nothing leaks from one into another. (The first read of `Context.Current` anywhere in the process turns this on for every request after it: each then allocates a context of its own, about 290 bytes more per request on top of a minimal request's 530. An application that never reads `Context` pays nothing.) A job dispatched during a
request carries the request's context in its payload (`illuminate:log:context`), and the worker restores it while the job
runs. Queued broadcasts carry it too. Only strings, numbers, booleans, null, and lists and maps of them can be
added, so a payload never creates other types when it is read. Anything else is refused when you add it.

### `Log.WithContext` and `Log.ShareContext`

```csharp
Log.WithContext(new Dictionary<string, object?> { ["tenant"] = tenant.Id });   // the default channel, for the rest of the request
Log.ShareContext(new Dictionary<string, object?> { ["tenant"] = tenant.Id });  // every channel, also those used later
```

Both last until the end of the request or job. `Log.WithoutContext()` and `Log.FlushSharedContext()` remove the values again.
