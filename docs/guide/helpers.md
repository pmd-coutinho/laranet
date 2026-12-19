# Processes and other helpers

`LaraNet.Core.Support` also includes `Pipeline`, `Process`, `Concurrency`, `Lottery`, `Sleep` and `Benchmark`, and completes M14's `LaraNet.Core.Localization.Number`. Test fakes live in `LaraNet.Testing.Fakes` (`ProcessFake`, `SleepFake`). See the [helpers parity table](../parity/helpers.md).

## `Number`

Completed beside M14's `LaraNet.Core.Localization.Number`:

- Existing M14 methods: `Format`, `Parse`, `ParseInt`, `ParseFloat`, `Percentage`, `Currency`, `FileSize`, `ForHumans`, `Abbreviate`, `Ordinal`, `Spell`, `SpellOrdinal`.
- Added in M26: `Clamp`, `Pairs(to, by, start = 0, offset = 1)`, `Trim`, `DefaultLocale`, `DefaultCurrency`, `UseLocale`, `UseCurrency`, `WithLocale`, `WithCurrency`, `SetDefaultLocale` and `SetDefaultCurrency`.
- **Scoping:** `UseLocale` / `UseCurrency` are `AsyncLocal`-scoped so concurrent requests never leak state into each other. To set an application-wide default during startup (e.g. inside an async `BootAsync`), call `Number.SetDefaultLocale("pt_BR")` / `Number.SetDefaultCurrency("BRL")`.

## `Pipeline`

```csharp
var result = Pipeline.Send(10)
    .Through(
        (value, next) => next(value + 5),
        (value, next) => next(value * 2))
    .Finally(value => { /* always runs */ })
    .Then(value => value + 1); // 31
```

Async pipes use `Pipeline.SendAsync(...)` with `AsyncPipe<TPassable, TResult>` and `.ThenAsync(...)` / `.ThenReturnAsync()`. Class pipes implement `IPipe<TPassable, TResult>` and are resolved from the `IServiceProvider` passed to `.Using(services)`.

## `Process`

> **Namespace note:** Importing both `System.Diagnostics` and `LaraNet.Core.Support` in the same file causes a name clash on `Process`. Alias one (e.g. `using Proc = LaraNet.Core.Support.Process;`) or qualify it.

> **Security:** Always prefer the **array overload** (`Process.RunAsync(["git", "status"])`) for commands containing dynamic or user input. It passes arguments directly without a shell. The single-string overload (`Process.RunAsync("echo hi")`) runs via `/bin/sh -c` on Unix (`cmd.exe /c` on Windows) strictly for Laravel parity.

Security defaults:
- **Closed stdin by default:** when no `.Input(...)` is given, stdin is redirected and closed immediately (or wired to `/dev/null`), so children see immediate EOF and never inherit the host's stdin.
- **Timeouts & process-group kill:** total timeout defaults to 60 seconds (`Timeout(...)`, `IdleTimeout(...)`, `Forever()`). Timeouts remain active until all stdout/stderr pipes reach EOF. On Unix, children spawn in their own process group (macOS `posix_spawn` + `POSIX_SPAWN_SETPGROUP`; Linux `/usr/bin/setsid`) so timeout or cancellation kills the entire process group, including backgrounded grandchildren that outlive the direct child.
- **Output cap:** captured stdout/stderr is capped at 16 MiB per stream (`MaxOutputBytes(...)`); exceeding it kills the process group and throws `ProcessOutputLimitException`.
- **Environment:** inherits parent env unless `.ClearEnvironment()` is called.

Pools and pipes: `Process.ConcurrentlyAsync(...)` (fast-fails and cancels sibling processes if any member throws) and `Process.PipeAsync(...)`.

In tests:
- `var fake = ProcessFake.Fake(app);` attaches an application-wide fake to a `TestApplication` (automatically disposed with `app`).
- `using var fake = ProcessFake.Start();` installs an application-wide fake that reaches across `async` setup helpers, hosted services and background tasks.
- `using var fake = ProcessFake.StartScoped();` explicitly restricts the fake to the current `AsyncLocal` async flow.

## `Concurrency`

`Concurrency.RunAsync` runs delegates concurrently as .NET `Task`s, returning results in input order and propagating the first exception. `Concurrency.Sync` runs sequentially. Unlike Laravel, LaraNet does **not** serialize closures or fork the server process.

Deferred work:
- `Concurrency.Defer(httpContext.Response, () => ...)` schedules work to run after the HTTP response via `HttpResponse.OnCompleted`.
- `await using var scope = Concurrency.BeginScope(services)` queues `Concurrency.Defer(...)` calls and runs them when the scope finishes (not concurrently with the request).
- Deferred callbacks always run with `ExecutionContext.SuppressFlow()` so they never hold onto request-scoped `AsyncLocal` state, and unhandled exceptions are **never** swallowed (reported to `onError`, `ExceptionHandler`, `ILogger`, or `Concurrency.UnhandledException`).
- Hook `Concurrency.DrainOnShutdown(lifetime)` to drain in-flight deferred tasks on host shutdown.

## `Lottery`

```csharp
var outcome = Lottery.Odds(1, 20)
    .Winner(() => "won")
    .Loser(() => "lost")
    .Choose();
```

Uses `RandomNumberGenerator` (CSPRNG). `AlwaysWin`, `AlwaysLose`, `Fix`, `ForceResultWithSequence`, `SetResultFactory` and `DetermineResultsNormally` are scoped with `AsyncLocal`.

## `Sleep`

> **Important (.NET vs PHP):** Laravel's `Sleep` sleeps in PHP's object destructor (`__destruct`). C# has no deterministic destructor, so **calling `Sleep.For(1).Second()` without `.Run()`, `.RunAsync()`, `.While(...)`, `.Then(...)`, or `using` is a no-op**. Always terminate the fluent chain!

```csharp
Sleep.For(2).Seconds().And(500).Milliseconds().Run();
await Sleep.For(100).Milliseconds().RunAsync(cancellationToken);
Sleep.Seconds(1); // immediate (C# forbids Sleep.Sleep)
Sleep.Usleep(500);
```

In tests, use `SleepFake.Fake(app)`, `using var fake = SleepFake.Start();` (app-wide), or `SleepFake.StartScoped()` (`AsyncLocal`) with `WhenFakingSleep`, `AssertSlept`, `AssertSleptTimes`, `AssertSequence`, `AssertNeverSlept` and `AssertInsomniac`.

## `Benchmark`

```csharp
var avgMs = Benchmark.Measure(() => DoWork(), iterations: 5);
var (result, ms) = Benchmark.Value(() => Compute());
var formatted = Benchmark.Format(ms); // e.g. "1.234ms"
```

Accepts an optional `TimeProvider` (defaults to `TimeProvider.System` high-resolution timestamps) for deterministic testing, plus `MeasureAsync` and `ValueAsync`.
