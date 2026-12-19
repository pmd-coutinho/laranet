# M26 · Helpers: parity with Laravel 12

This table maps Laravel 12's helper classes (`Illuminate\Support\Str`, `Stringable`, `Arr`, `Number`, `Pluralizer`, `Lottery`, `Sleep`, `Benchmark`, `Illuminate\Pipeline\Pipeline`, `Illuminate\Process\*` and `Illuminate\Concurrency`) to LaraNet's `LaraNet.Core.Support` (with `Number` completed beside M14's `LaraNet.Core.Localization.Number`, and `ProcessFake` / `SleepFake` in `LaraNet.Testing.Fakes`). Collections have their own table: [collections.md](collections.md).

The reference is `laravel/framework` v12.77.0 with `league/commonmark` 2.10.15, recorded by [`conformance/m26-laravel/laravel.php`](../../conformance/m26-laravel/laravel.php). The decision record is [2026-12-19-m26-helpers.md](../decisions/2026-12-19-m26-helpers.md); the guides are [Strings](../guide/strings.md), [Arrays and collections](../guide/collections.md) and [Processes and other helpers](../guide/helpers.md).

Status words:

- **Same** behaves as Laravel's; the named test proves it.
- **Different** exists and differs as described (security, .NET types, AOT or concurrency safety).
- **Extension** is a LaraNet addition.
- **Missing** / **Left out** does not exist; the reason is given.

---

## `Str` (`LaraNet.Core.Support.Str`)

Moved from `LaraNet.Core.Auth.Str` (`SessionGuard.cs`) into `LaraNet.Core.Support.Str`. All Unicode case/width/word logic uses code points (`Mb.cs`) and generated tables from `voku/portable-ascii` (`AsciiTables.g.cs`, shared with `ContentDispositionFormatter`) and `doctrine/inflector` (`InflectorTables.g.cs`).

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `after`, `afterLast`, `before`, `beforeLast`, `between`, `betweenFirst` | Same names | Same | `StrConformanceM26Tests` |
| `apa` | `Apa` | Same | `StrConformanceM26Tests` |
| `ascii` | `Ascii` | Same | Generated from `voku/portable-ascii` (`AsciiTables.g.cs`). `StrConformanceM26Tests` |
| `camel`, `snake`, `kebab`, `studly`, `pascal`, `title`, `headline`, `ucsplit`, `ucfirst`, `lcfirst`, `ucwords`, `lower`, `upper`, `convertCase` | Same names | Different | PHP's byte-oriented `lcfirst()` leaves non-ASCII initials uppercase in `Str::camel` (e.g. `é`, `Привет`, `Ωmega`, `ÆØÅ`, `İstanbul`); LaraNet lowercases Unicode initials properly. Turkish dotless `ı` uppercases to `I` matching PHP. `StrConformanceM26Tests` |
| `charAt`, `length`, `substr`, `substrCount`, `substrReplace`, `position`, `take`, `reverse`, `repeat` | Same names | Same | Code-point semantics matching PHP `mb_*`; `charAt`/`position` return `null` instead of `false` when not found. `StrConformanceM26Tests` |
| `chopStart`, `chopEnd`, `start`, `finish`, `wrap`, `unwrap`, `ltrim`, `rtrim`, `trim`, `squish`, `deduplicate`, `numbers` | Same names | Same | `Str.Trim` whitespace set matches M25 / Laravel. `StrConformanceM26Tests` |
| `contains`, `containsAll`, `doesntContain`, `startsWith`, `doesntStartWith`, `endsWith`, `doesntEndWith` | Same names | Same | Single value or `IEnumerable<string>`, optional `ignoreCase`. `StrConformanceM26Tests` |
| `excerpt` | `Excerpt` | Same | `StrConformanceM26Tests` |
| `fromBase64`, `toBase64` | Same names | Same | `StrConformanceM26Tests` |
| `initials` | `Initials` | Same | `StrConformanceM26Tests` |
| `inlineMarkdown`, `markdown` | `InlineMarkdown`, `Markdown` | Different | **Security:** uses Markdig 1.6.0 (AOT-clean) and defaults to `HtmlInputMode.Strip` and `AllowUnsafeLinks = false` (drops `href` to `<a>...</a>` on inline, reference, and `<scheme:...>` autolinks, including case, whitespace, HTML entity, and percent-encoded schemes; restricts `data:` to `data:image/png\|gif\|jpeg\|webp` on images only). Pass `MarkdownOptions.Laravel` to opt in to Laravel's unsafe defaults. `StrSecurityAndIdentifiersM26Tests`, `StrConformanceM26Tests` |
| `is`, `isMatch`, `match`, `matchAll`, `replaceMatches` | Same names | Different | **Security:** `is` uses linear-time glob matching; regex helpers enforce `RegexOptions.NonBacktracking` where supported or fall back to backtracking with a 100 ms timeout (fail-open: returns `false`/`""` on timeout, as PHP's `preg_match` does on `pcre.backtrack_limit`). `StrSecurityAndIdentifiersM26Tests`, `StrConformanceM26Tests` |
| `isAscii`, `isJson`, `isUlid`, `isUrl`, `isUuid` | Same names | Same | `StrConformanceM26Tests` |
| `limit`, `words`, `wordCount`, `wordWrap`, `mask`, `padBoth`, `padLeft`, `padRight` | Same names | Different | `words` trims trailing NBSP (`\u00A0`) where PHP keeps it (`wordCount` matches Linux glibc `str_word_count`; macOS libc treats non-ASCII lead bytes as Latin-1 letters). `StrConformanceM26Tests` |
| `of` | `Of` | Same | Returns `Stringable`. `StrConformanceM26Tests` |
| `orderedUuid`, `uuid`, `uuid7`, `ulid` | Same names | Same | CSPRNG only. `OrderedUuid` uses 48-bit 10-µs units matching ramsey/uuid `CombGenerator`; `Uuid7` is strictly monotonic within a millisecond (RFC 9562 method 1/3); `Ulid(time)` honours explicit past timestamps. `StrSecurityAndIdentifiersM26Tests` |
| `createUuidsUsing`, `createUuidsUsingSequence`, `createUuidsNormally`, `freezeUuids`, `createUlidsUsing`, `createUlidsUsingSequence`, `createUlidsNormally`, `freezeUlids`, `createRandomStringsUsing`, `createRandomStringsUsingSequence`, `createRandomStringsNormally` | Same names | Different | Uses `AsyncLocal` so parallel tests and requests never leak factories across threads. `StrSecurityAndIdentifiersM26Tests` |
| `parseCallback` | `ParseCallback` | Same | Returns `(string Class, string? Method)`. `StrConformanceM26Tests` |
| `password` | `Password` | Same | CSPRNG picks and shuffle, Laravel's default length (32) and character classes. `StrSecurityAndIdentifiersM26Tests` |
| `plural`, `pluralPascal`, `pluralStudly`, `singular` | Same names | Same | Delegates to `Pluralizer` (generated from `doctrine/inflector`). `StrConformanceM26Tests` |
| `random` | `Random` | Same | CSPRNG, exact 62-char alphanumeric alphabet. `StrSecurityAndIdentifiersM26Tests` |
| `remove`, `replace`, `replaceArray`, `replaceEnd`, `replaceFirst`, `replaceLast`, `replaceStart`, `swap` | Same names | Same | Returns original reference with 0 B allocation when unchanged where cheap to detect (`Trim`, `Lower`, `Upper`, `Title`, `Slug`, `Snake`, `Studly`, `Ascii`, `Limit`, `Replace`). `StrConformanceM26Tests`, `HelpersAllocationM26Tests` |
| `slug` | `Slug` | Same | `StrConformanceM26Tests`, `HelpersAllocationM26Tests` |
| `transliterate` | `Transliterate` | Different | Uses generated `AsciiTables.g.cs` (`to_ascii` table); omits `voku/portable-ascii`'s larger CJK/emoji `to_transliterate` table. `StrConformanceM26Tests` |
| `flushCache` | `FlushCache` | Same | No-op for parity (LaraNet keeps no unbounded mutable case-conversion caches). `StrConformanceM26Tests` |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | PHP runtime dynamism; write C# extension methods instead. |

---

## `Stringable` (`LaraNet.Core.Support.Stringable`)

Immutable wrapper over `string` returned by `Str.Of(...)`.

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `after`, `afterLast`, `apa`, `append`, `ascii`, `before`, `beforeLast`, `between`, `betweenFirst`, `charAt`, `chopEnd`, `chopStart`, `contains`, `containsAll`, `convertCase`, `deduplicate`, `doesntContain`, `doesntEndWith`, `doesntStartWith`, `endsWith`, `exactly`, `excerpt`, `finish`, `fromBase64`, `headline`, `initials`, `inlineMarkdown`, `is`, `isAscii`, `isEmpty`, `isJson`, `isMatch`, `isNotEmpty`, `isUlid`, `isUrl`, `isUuid`, `kebab`, `lcfirst`, `length`, `limit`, `lower`, `ltrim`, `markdown`, `mask`, `match`, `matchAll`, `newLine`, `numbers`, `padBoth`, `padLeft`, `padRight`, `parseCallback`, `pascal`, `plural`, `pluralPascal`, `pluralStudly`, `position`, `prepend`, `remove`, `repeat`, `replace`, `replaceArray`, `replaceEnd`, `replaceFirst`, `replaceLast`, `replaceMatches`, `replaceStart`, `reverse`, `rtrim`, `singular`, `slug`, `snake`, `squish`, `start`, `startsWith`, `stripTags`, `studly`, `substr`, `substrCount`, `substrReplace`, `swap`, `take`, `test`, `title`, `toBase64`, `transliterate`, `trim`, `ucfirst`, `ucsplit`, `ucwords`, `unwrap`, `upper`, `wordCount`, `wordWrap`, `wrap` | Same names | Same | Fluent wrappers over `Str` / `Markdown` (including `StripTags(allowedTags)`). `StrConformanceM26Tests` |
| `camel`, `words` | Same names | Different | Same Unicode differences as `Str.Camel` (lowercases non-ASCII initials) and `Str.Words` (trims trailing NBSP). `StrConformanceM26Tests` |
| `basename`, `classBasename`, `dirname` | Same names | Same | Path/namespace segment helpers. `StrConformanceM26Tests` |
| `explode`, `split` | Same names | Same | Returns `Collection<int, string>`. `StrConformanceM26Tests` |
| `hash` | `Hash` | Different | Supports common .NET algorithms (`md5`, `sha1`, `sha256`, `sha384`, `sha512`, `xxh128`). `StrConformanceM26Tests` |
| `encrypt`, `decrypt` | — | Left out | Pass `Encrypter` via DI (`LaraNet.Core.Encryption`); avoids global static facade coupling. |
| `pipe`, `tap` | Same names | Same | Typed `Func<Stringable, T>` / `Action<Stringable>`. `StrConformanceM26Tests` |
| `when`, `unless`, `whenContains`, `whenContainsAll`, `whenDoesntEndWith`, `whenDoesntStartWith`, `whenEmpty`, `whenEndsWith`, `whenExactly`, `whenIs`, `whenIsAscii`, `whenIsUlid`, `whenIsUuid`, `whenNotEmpty`, `whenNotExactly`, `whenStartsWith`, `whenTest` | Same names | Same | `StrConformanceM26Tests` |
| `toBoolean`, `toInteger`, `toFloat`, `toDate`, `toString`, `value` | Same names | Same | `StrConformanceM26Tests` |
| `toHtmlString` | — | Left out | **Security:** M24 seals `HtmlContent` so arbitrary strings cannot bypass `{{ }}` auto-escaping (`{!! !!}` stays the only raw HTML path). |
| `toUri` | `ToUri` | Same | Returns `Uri?`. `StrConformanceM26Tests` |
| `scan` | — | Left out | PHP `sscanf` format strings have no safe AOT equivalent; use `Regex` / `Span` parsing. |
| `dd`, `dump` | — | Left out | CLI/HTML debug dumpers do not fit a compiled server. |
| `offsetExists`, `offsetGet`, `offsetSet`, `offsetUnset` | — | Left out | PHP `ArrayAccess` on strings; use indexing or `CharAt`. |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

---

## `Arr` (`LaraNet.Core.Support.Arr`)

Note: `LaraNet.Core.Validation.Internal.Arr` stays internal to avoid touching M15's validation hot path. Public `LaraNet.Core.Support.Arr` operates on `OrderedDictionary<string, object?>` (`Arr.Map(...)`), `IDictionary<string, object?>`, `IList`, and `IDataSource`, with a bounded dot-path depth (`DataPath.MaxSegments = 256`).

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `accessible` | `Accessible` | Same | Checks dictionaries, lists, and `IDataSource`. `ArrAndCollectionConformanceM26Tests` |
| `add`, `exists`, `get`, `has`, `hasAll`, `hasAny`, `set`, `forget`, `pull`, `push`, `prepend` | Same names | Same | Dot paths bounded to `MaxSegments = 256`; literal dotted key checked first before splitting; `Push` refuses maps. `ArrAndCollectionConformanceM26Tests` |
| `dot`, `undot` | `Dot`, `Undot` | Same | `Undot` rebuilds sequential numeric keys (`0`, `1`, …) into lists so `Undot(Dot(...))` round-trips, matching PHP. `ArrAndCollectionConformanceM26Tests` |
| `array`, `boolean`, `float`, `integer`, `string` | `Array_`, `Boolean`, `Float`, `Integer`, `String` | Different | `array`/`string` are C# keywords (`Array_` avoids colliding with `System.Array`); typed getters throw `InvalidOperationException` on mismatch. `ArrAndCollectionConformanceM26Tests` |
| `collapse`, `divide`, `every`, `except`, `exceptValues`, `first`, `flatten`, `from`, `isAssoc`, `isList`, `join`, `keyBy`, `last`, `map`, `mapSpread`, `only`, `onlyValues`, `partition`, `pluck`, `prependKeysWith`, `query`, `random`, `reject`, `select`, `shuffle`, `sole`, `some`, `sort`, `sortDesc`, `sortRecursive`, `sortRecursiveDesc`, `take`, `toCssClasses`, `toCssStyles`, `where`, `whereNotNull`, `wrap` | Same names | Same | `IsList`/`IsAssoc` check dictionaries before `IList`; `OnlyValues`/`ExceptValues` preserve keys on dictionary overloads; typed delegates instead of reflection. `ArrAndCollectionConformanceM26Tests` |
| `crossJoin` | `CrossJoin` | Same | `ArrAndCollectionConformanceM26Tests` |
| `arrayable` | — | Left out | PHP `Arrayable` contract; .NET uses `IEnumerable<T>` / `IDictionary<,>`. |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

---

## `Pluralizer` (`LaraNet.Core.Support.Pluralizer`)

M14's localization uses `MessageSelector` for translation plural selection (`one|many`). `Pluralizer` provides Laravel's English noun inflector (generated from `doctrine/inflector` rules into `InflectorTables.g.cs`) and is shared by `Str.Plural`, `Str.PluralStudly`, `Str.PluralPascal` and `Str.Singular`.

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `plural`, `singular` | Same names | Same | Preserves case style (lower, upper, title) as Laravel does. `StrConformanceM26Tests` |
| `inflector` | — | Left out | Direct `doctrine/inflector` object is PHP-specific. |
| `useLanguage` | — | Missing | English inflector rules only (same limitation as `Number.Spell`). |

---

## `Number` (`LaraNet.Core.Localization.Number`)

Completed in place beside M14's `Number` (no second copy). Diffed across all 9 M14 locales (`en`, `en_US`, `pt`, `pt_BR`, `es`, `fr`, `de`, `it`, `nl`).

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `format`, `parse`, `parseInt`, `parseFloat`, `percentage`, `currency`, `fileSize`, `forHumans`, `abbreviate`, `ordinal` | Same names | Same | `NumberAndHelpersConformanceM26Tests` (plus M14 tests). |
| `spell`, `spellOrdinal` | Same names | Different | English matches Laravel; non-English locales fall back to `Format`/`Ordinal`. `NumberAndHelpersConformanceM26Tests` |
| `clamp` | `Clamp` | Same | `double`, `long`, `decimal` overloads. `NumberAndHelpersConformanceM26Tests` |
| `pairs` | `Pairs` | Same | Signature `Pairs(to, by, start = 0, offset = 1)` with `Math.Abs(by)`, matching Laravel. `NumberAndHelpersConformanceM26Tests` |
| `trim` | `Trim` | Same | Strips trailing fractional zeros as Laravel does. `NumberAndHelpersConformanceM26Tests` |
| `defaultLocale`, `defaultCurrency`, `withLocale`, `withCurrency` | Same names | Different | Scoped via `AsyncLocal` with app-wide fallback (`SetDefaultLocale`/`SetDefaultCurrency`) so concurrent requests never mutate each other. `NumberAndHelpersConformanceM26Tests` |
| `useLocale`, `useCurrency` | `UseLocale`, `UseCurrency` + `SetDefaultLocale`, `SetDefaultCurrency` | Different | `UseLocale`/`UseCurrency` scope to the current async flow (`AsyncLocal`); call `SetDefaultLocale`/`SetDefaultCurrency` during startup for an app-wide default. `NumberAndHelpersConformanceM26Tests` |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

---

## `Pipeline` (`LaraNet.Core.Support.Pipeline` / `Pipeline<TPassable, TResult>` / `AsyncPipeline<TPassable, TResult>`)

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `send`, `through`, `pipe`, `then`, `thenReturn`, `finally`, `when`, `unless` | Same names (+ `SendAsync`, `ThenAsync`, `ThenReturnAsync`) | Same | Sync (`Pipeline.Send`) and async (`Pipeline.SendAsync`) pipelines. `NumberAndHelpersConformanceM26Tests` |
| `setContainer` | `Using(IServiceProvider)` | Different | Resolves typed `IPipe<TPassable, TResult>` classes from DI with zero reflection. `NumberAndHelpersConformanceM26Tests` |
| `via` | — | Left out | Custom method name dispatch requires reflection; pass delegates or `IPipe<TPassable, TResult>`. |
| `withinTransaction` | — | Left out | Database transaction wrapping belongs on `DbContext` (`LaraNet.Data.Eloquent.TransactionAsync`). |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

---

## `Process` (`LaraNet.Core.Support.Process` + `LaraNet.Testing.Fakes.ProcessFake`)

Note: importing both `System.Diagnostics` and `LaraNet.Core.Support` in the same file causes a name clash on `Process`; alias one (`using Proc = LaraNet.Core.Support.Process;`) or qualify it.

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `command` (array form) | `Command(IReadOnlyList<string> args)` / `Command(params string[] args)` | Same | **Security:** never invokes a shell; passes args directly via `ArgumentList` / `posix_spawn`. `ProcessAndConcurrencyM26Tests` |
| `command` (string form) | `Command(string shellCommand)` | Different | **Security:** runs via `/bin/sh -c` on Unix (`cmd.exe /c` on Windows) strictly for Laravel parity; always prefer the array overload for dynamic/user input. `ProcessAndConcurrencyM26Tests` |
| `path`, `env`, `input`, `timeout`, `idleTimeout`, `forever`, `quietly`, `when`, `unless` | Same names | Same | Always redirects stdin and closes it when no input is given (children see immediate EOF, never inherit host stdin). Spawns in its own Unix process group (macOS `posix_spawn` + `POSIX_SPAWN_SETPGROUP` + `POSIX_SPAWN_CLOEXEC_DEFAULT` with async pipes; Linux `/usr/bin/setsid --`) and kills all live process groups on timeout, cancellation, or host `SIGINT`/`SIGTERM`/`SIGHUP`/`ProcessExit` (note: because children run in their own group/session, interactive terminal prompts cannot read the host TTY). Missing executables return a failed `ProcessResult` (exit 127) on both macOS and Linux. `ProcessAndConcurrencyM26Tests` |
| `maxOutputBytes` (security extension) | `MaxOutputBytes(long bytes)` | Extension | **Security:** caps captured stdout/stderr (default 16 MiB per stream); kills the process group and throws `ProcessOutputLimitException` when exceeded. `ProcessAndConcurrencyM26Tests` |
| `run`, `start` | `RunAsync`/`Run`, `Start` | Same | Returns `ProcessResult` / `InvokedProcess`. `ProcessAndConcurrencyM26Tests` |
| `pool`, `concurrently`, `pipe` | `Pool`, `ConcurrentlyAsync`, `PipeAsync` | Same | Named entries (`As(name)`), fast-fail pool cancellation when a member throws, and stdin→stdout piping. `ProcessAndConcurrencyM26Tests` |
| `ProcessResult`: `command`, `output`, `errorOutput`, `exitCode`, `successful`, `failed`, `seeInOutput`, `seeInErrorOutput`, `throw`, `throwIf` | Same names | Same | `ProcessAndConcurrencyM26Tests` |
| `tty`, `supportsTty`, `options` | — | Left out | POSIX PTY allocation is platform-specific; .NET `Process` has no portable PTY. |
| `fake`, `result`, `describe`, `sequence`, `preventStrayProcesses`, `assertRan`, `assertRanTimes`, `assertDidntRun`, `assertNotRan`, `assertNothingRan` | `ProcessFake.Fake(TestApplication)` / `ProcessFake.Start()` / `ProcessFake.StartScoped()` (`LaraNet.Testing.Fakes.ProcessFake`) | Different | `ProcessFake.Fake(app)` integrates with `TestApplication` (`IOwnedFake`); `ProcessFake.Start()` intercepts across the application (reaching async helpers, hosted services and background tasks); `ProcessFake.StartScoped()` is the explicit `AsyncLocal` variant. `ProcessAndConcurrencyM26Tests` |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

---

## `Concurrency` (`LaraNet.Core.Support.Concurrency`)

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `run` | `RunAsync` / `Run` | Different | Runs delegates as .NET `Task`s concurrently by default (no closure serialization, no process forks). Preserves result order and propagates first exception. `ProcessAndConcurrencyM26Tests` |
| `defer` | `Defer(HttpResponse, ...)` / `Defer(...)` + `BeginScope()` + `DrainOnShutdown(IHostApplicationLifetime)` | Different | Runs after HTTP response via `HttpResponse.OnCompleted`, or at end of `BeginScope()`; suppresses `ExecutionContext` flow so deferred work never holds request-scoped state; always reports unhandled exceptions to `onError` / `ExceptionHandler` / `ILogger` / `UnhandledException` (never swallows); drains on host shutdown. `ProcessAndConcurrencyM26Tests` |
| `driver("sync")`, `driver("process")`, `driver("fork")` | `Sync` / `Task` | Different | **Security:** no arbitrary closure serialization or deserialization; `fork` is unsafe on multi-threaded .NET/Kestrel processes. `ProcessAndConcurrencyM26Tests` |
| `extend` | — | Left out | No dynamic driver registry needed. |

---

## `Lottery` (`LaraNet.Core.Support.Lottery`)

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `odds`, `winner`, `loser`, `choose` | Same names | Same | Uses CSPRNG (`RandomNumberGenerator.GetInt32`). `NumberAndHelpersConformanceM26Tests` |
| `alwaysWin`, `alwaysLose`, `fix`, `forceResultWithSequence`, `determineResultsNormally`, `determineResultNormally`, `setResultFactory` | Same names | Different | Scoped via `AsyncLocal` so parallel tests never interfere. `NumberAndHelpersConformanceM26Tests` |

---

## `Sleep` (`LaraNet.Core.Support.Sleep` + `LaraNet.Testing.Fakes.SleepFake`)

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `for`, `until`, `usleep`, `microsecond(s)`, `millisecond(s)`, `second(s)`, `minute(s)`, `and`, `then`, `when`, `unless`, `while` | Same names (+ `Run` / `RunAsync` / `WhileAsync` / `ThenAsync`) | Different | C# has no deterministic destructor like PHP, so call `.Run()`, `.RunAsync()`, `.While(...)`, `.Then(...)`, or `using` on `PendingSleep` (dropping a `PendingSleep` without calling one of these is a no-op). `NumberAndHelpersConformanceM26Tests` |
| `sleep` | `Seconds(double)` | Different | C# forbids a member with the same name as its enclosing class (`Sleep.Sleep` is CS0542). `NumberAndHelpersConformanceM26Tests` |
| `fake`, `whenFakingSleep`, `assertSlept`, `assertSleptTimes`, `assertSequence`, `assertNeverSlept`, `assertInsomniac` | `SleepFake.Fake(TestApplication)` / `SleepFake.Start()` / `SleepFake.StartScoped()` (`LaraNet.Testing.Fakes.SleepFake`) | Different | `SleepFake.Fake(app)` integrates with `TestApplication` (`IOwnedFake`); `Start()` is app-wide; `StartScoped()` is `AsyncLocal`. `NumberAndHelpersConformanceM26Tests` |
| `syncWithCarbon` | — | Left out | Use `TimeProvider` (M13/M19 standard) instead of Carbon. |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

---

## `Benchmark` (`LaraNet.Core.Support.Benchmark`)

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `measure` | `Measure` / `MeasureAsync` | Same | Single callback, list, or named dictionary overloads; returns average milliseconds using `TimeProvider` (default `TimeProvider.System` high-resolution timestamps). `NumberAndHelpersConformanceM26Tests` |
| `value` | `Value` / `ValueAsync` | Same | Returns `(T Result, double Milliseconds)`. `NumberAndHelpersConformanceM26Tests` |
| `dd` | `Format` (helper) | Left out | No PHP `dd()` die-and-dump in a compiled server; `Benchmark.Format(ms)` formats with `N3` (`"1,234.568ms"`), matching Laravel's `number_format($ms, 3).'ms'`. `NumberAndHelpersConformanceM26Tests` |
