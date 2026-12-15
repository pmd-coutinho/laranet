# M16 · Queue, jobs and events: parity with Laravel 12

Every public method of Laravel 12's `Queue` (the `QueueManager` and a connection), `Bus` (the dispatcher, pending
dispatches, chains and batches), `Event` (the dispatcher), the `Dispatchable`, `Queueable`, `InteractsWithQueue` and
`Batchable` traits, the job middleware, the worker options and the `queue:*` commands, with the LaraNet equivalent or
why it is left out. Laravel source compared: `laravel/framework` 12.x `src/Illuminate/{Queue,Bus,Events,Foundation/Bus}`.
The decision record is [2026-12-15-m16-queues.md](../decisions/2026-12-15-m16-queues.md).

Status words: **Same** behaves as Laravel's (tested); **Different** exists but differs as described; **Left out** does
not exist, with the reason; **Later** belongs to a planned milestone.

.NET naming applies throughout: methods are PascalCase, I/O methods are `async` and end in `Async`, and a `Pending*`
object is awaited where Laravel dispatches it from its destructor.

## Jobs

A job is a class deriving from `LaraNet.Core.Queue.Job` with a `Handle` (or `HandleAsync`) method whose parameters are
resolved from DI, as Laravel resolves `handle()`'s. `IShouldQueue` makes it queued. The source generator writes its
payload reader and writer and its `Handle` call, so nothing uses reflection.

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `implements ShouldQueue` | `: Job, IShouldQueue` | Same | A `Job` without `IShouldQueue` runs at once on `Dispatch`, as a non-queued command does |
| `ShouldQueueAfterCommit` | `IShouldQueueAfterCommit` | Same | |
| `ShouldBeUnique`, `ShouldBeUniqueUntilProcessing` | `IShouldBeUnique`, `IShouldBeUniqueUntilProcessing` | Different | Lock key `laravel_unique_job:{class}:{uniqueId}` on M13 cache locks. Laravel releases the lock on rollback only for an after-commit push; LaraNet also releases it when an enlisted push rolls back (Laravel's push on the same connection rolls back too, but its lock stays until it expires), when a savepoint around it rolls back, and when the dispatch throws. A unique job reached through a chain takes its lock, as in Laravel |
| `uniqueId()`, `$uniqueFor`, `uniqueVia()` | `UniqueId`, `UniqueFor`, `UniqueVia(services)` | Same | Tested directly and through a chain (`ReviewTransactionsM16Tests.Finding12_*`) |
| `handle(...)` with injected dependencies | `Handle(...)` / `HandleAsync(...)`, parameters from DI, plus `CancellationToken`, `QueuedJob`, `IServiceProvider` | Same | Return `void`, `Task`, `ValueTask`. Wrong shapes are build errors (LN221–LN223, LN232) |
| `failed(Throwable $e)` | `Failed(Exception e, ...)` / `FailedAsync` | Same | Runs after chain catch callbacks, as in `CallQueuedHandler::failed` |
| `$tries` / `tries()` | `override int? Tries` | Same | |
| `$maxExceptions` | `override int? MaxExceptions` | Same | Counted in the cache under `job-exceptions:{uuid}`, as Laravel does |
| `$timeout` | `override int? Timeout` | Different | Laravel kills the worker with `SIGALRM`. LaraNet cancels the job's token and, under `queue:work`, exits the process (exit code 1) so the supervisor restarts it; in-process workers abandon the job instead (see [Workers](#workers)) |
| `$failOnTimeout` | `override bool FailOnTimeout` | Same | |
| `$backoff` / `backoff()` | `override int[]? Backoff` | Same | One value or one per attempt, last repeated |
| `retryUntil()` | `override DateTimeOffset? RetryUntil` | Same | Stored in the payload at dispatch; overrides `tries` until it passes |
| `$deleteWhenMissingModels` | `override bool DeleteWhenMissingModels => true` or `[DeleteWhenMissingModels]` | Same | The generator needs a literal `true` or the attribute: the job cannot be built to ask it |
| `middleware()` | `override IEnumerable<IJobMiddleware> Middleware()` | Same | |
| `displayName()` | `override string DisplayName` | Same | |
| `SerializesModels` | Properties of a type implementing `IQueueableEntity<TKey>` (key `int`, `long`, `string`, `Guid`) are stored as `{class, id}` and fetched again through `IQueueModelResolver` | Different | Explicit interface instead of a trait; EF Core resolver `AddQueueData<TDbContext>()`. Relations are not re-loaded (Laravel restores loaded relations); a missing model throws `ModelNotFoundException`, or deletes the job with `DeleteWhenMissingModels` |
| `serialize($command)` in the payload | The command as a JSON object from source-generated metadata | Different | PHP serialization is meaningless to .NET. Supported property types: primitives, enums, `Guid`, dates, `TimeSpan`, models, and anything in a registered `JsonSerializerContext` (LN224 otherwise) |
| Constructor property promotion restores the job | The generator calls the constructor with the stored properties of the same name, then sets settable ones | Different | LN225/LN226 when a constructor parameter has no property; LN231 warns that a get-only property without one is lost |
| Encrypted jobs (`ShouldBeEncrypted`) | Left out | | Needs the encrypter (M8b area); planned with it |
| Queued closures (`dispatch(function () {...})`) | Left out; use a small `Job` class | | A closure cannot be serialized without reflection. `QueueCallback` classes play the part of batch and chain closures |
| `Job` group / deduplicator (`onGroup`, `withDeduplicator`) | Left out | | Only used by the SQS FIFO driver |

### Dispatchable and Queueable

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `Job::dispatch(...)` | `await bus.Dispatch(new Job(...))` or `await request.Dispatch(job)` | Different | No static dispatch: the bus comes from DI (`IBus`) or the request |
| `dispatchIf` / `dispatchUnless` | `if (...) await bus.Dispatch(job)` | Left out | A C# `if` is shorter |
| `dispatchSync` | `bus.DispatchSyncAsync(job)` | Same | |
| `dispatchAfterResponse` | `bus.DispatchAfterResponseAsync(job)` or `.AfterResponse()` | Same | Runs when the response has been sent (`HttpResponse.OnCompleted`), in its own scope; at once outside a request |
| `withChain([...])` | `job.Chain([...])` / `.Chain([...])` | Same | Each next job is dispatched through the bus, as Laravel's `dispatchNextJobInChain` uses `dispatch()`, so unique locks and enlistment apply to it |
| `onConnection`, `onQueue`, `allOnConnection`, `allOnQueue` | Same names on `Job` and `PendingDispatch` | Same | |
| `delay(int|DateTimeInterface|DateInterval)` | `Delay(int seconds)`, `Delay(TimeSpan)`, `Delay(DateTimeOffset)` | Same | |
| `withoutDelay()` | `WithoutDelay()` | Same | |
| `afterCommit()`, `beforeCommit()` | `AfterCommit()`, `BeforeCommit()` | Same | See [after commit](#transactions-and-after-commit) |
| `through($middleware)` | Left out | | Use `Middleware()` |
| `prependToChain`, `appendToChain` | `PrependToChain(job)`, `AppendToChain(job)` | Same | Inside a running job |
| `dispatchNextJobInChain`, `invokeChainCatchCallbacks` | Internal (`CallQueuedHandler`) | Same | The next job goes through `IBus`, with the job's cancellation token |
| `assertHasChain`, `assertDoesntHaveChain` | Later (M19) | | Testing helpers |

### InteractsWithQueue

| Laravel | LaraNet | Status |
|---|---|---|
| `attempts()` | `Attempts()` | Same |
| `delete()` | `DeleteAsync()` | Same |
| `fail($exception = null)` (string message too) | `FailAsync(Exception?)`, `FailAsync(string)` | Same |
| `release($delay = 0)` (int, date, interval) | `ReleaseAsync(int)`, `ReleaseAsync(TimeSpan)` | Same |
| `$this->job` | `CurrentJob` (`QueuedJob`) | Same |
| `withFakeQueueInteractions`, `assertDeleted`, `assertFailed`, `assertFailedWith`, `assertReleased`, ... | Later (M19) | Testing helpers |

## Bus (dispatcher)

| Laravel | LaraNet (`IBus`, `Dispatcher`) | Status | Notes |
|---|---|---|---|
| `dispatch($command)` | `Dispatch(job)` → awaitable `PendingDispatch`; `DispatchAsync(job)` | Same | |
| `dispatchSync` | `DispatchSyncAsync` | Same | |
| `dispatchNow` (deprecated) | `DispatchNowAsync` | Same | Runs the job with the bus's pipes, no queue |
| `dispatchToQueue` | `DispatchToQueueAsync` → job id | Same | |
| `dispatchAfterResponse` | `DispatchAfterResponseAsync` | Same | |
| `chain($jobs)` | `Chain(jobs)` → `PendingChain` | Same | |
| `batch($jobs)` | `Batch(items)` → `PendingBatch` | Same | Items are jobs or arrays of jobs (a chain inside the batch) |
| `findBatch($id)` | `FindBatchAsync(id)` | Same | |
| `pipeThrough($pipes)` | `PipeThrough(pipes)`, `Dispatcher.PipeThroughGlobally(pipes)` | Same | |
| `map`, `hasCommandHandler`, `getCommandHandler` | Left out | | Separate command-handler classes are rare in Laravel 12; a job handles itself |
| `withDispatchingAfterResponses`, `withoutDispatchingAfterResponses` | Left out | | Test-only switches (M19) |
| `Bus::fake()` and its assertions | Yes (M19 phase 2a) | | In LaraNet.Testing: see the [testing parity table](../testing/parity.md#bus) |

### PendingDispatch

| Laravel | LaraNet | Status |
|---|---|---|
| `onConnection`, `onQueue`, `allOnConnection`, `allOnQueue`, `delay`, `withoutDelay`, `afterCommit`, `beforeCommit`, `chain`, `afterResponse` | Same names | Same |
| `getJob()` | `Job` | Same |
| Dispatches in `__destruct`, and returns nothing for a unique job already queued | Awaited; `await` returns `false` when a unique job's lock is held | Different | No destructors in .NET. Forgetting the `await` is warning LN233 (a `Dispatch`, `Chain` or `Batch` used as a statement or discarded), and CS4014 in an `async` method |
| `onGroup`, `withDeduplicator` | Left out (SQS FIFO only) | |
| Forwarding unknown calls to the job (`__call`) | Set the job's properties before dispatching | Left out |

### PendingChain

| Laravel | LaraNet | Status |
|---|---|---|
| `onConnection`, `onQueue`, `delay`, `catch` | Same names; `Catch` takes a `QueueCallback` | Same |
| `catchCallbacks()` | Stored in the payload's `chainCatchCallbacks` | Same |
| `prepend`, `append` | Left out: build the list before calling `Chain` | Left out |
| `dispatch`, `dispatchIf`, `dispatchUnless` | `DispatchAsync`, `DispatchIfAsync`, awaiting the chain | `dispatchUnless` left out |

## Batches

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `job_batches` table, `queue:batches-table` | `DatabaseBatchRepository` (`EnsureTableAsync`), migration `20261216160000_AddQueueTables` | Same | Columns as Laravel's |
| `PendingBatch::then`, `catch`, `finally`, `progress`, `before` | `Then`, `Catch`, `Finally`, `Progress`, `Before` with `QueueCallback` classes | Different | Callbacks are classes (`QueueCallback`) whose `Handle(Batch, ...)` is resolved like a job's, not serialized closures |
| `allowFailures(bool)` | `AllowFailures(bool)` | Same | |
| `allowFailures(callable)` (failure callbacks, `hasFailureCallbacks`) | Left out | | New in Laravel 12; use `Catch` or `Progress` |
| `name`, `onConnection`, `onQueue` | `WithName`, `OnConnection`, `OnQueue` | Same | |
| `withOption` | Left out | | No callers in Laravel itself |
| `add($jobs)` on a pending batch | Left out | | Pass every job to `Batch(...)` |
| `dispatch`, `dispatchIf` | `DispatchAsync`, `DispatchIfAsync` | Same | |
| `dispatchAfterResponse`, `dispatchUnless` | Left out | | |
| `Batch::fresh`, `add`, `processedJobs`, `progress`, `finished`, `hasFailures`, `allowsFailures`, `has*Callbacks`, `cancel`, `cancelled`, `delete`, `toArray` | `FreshAsync`, `AddAsync`, `ProcessedJobs()`, `Progress()`, `Finished()`, `HasFailures()`, `AllowsFailures()`, `Has*Callbacks()`, `CancelAsync`, `Cancelled`, `DeleteAsync`, `ToJson()` | Same | `canceled()` alias left out |
| Counting: a failed job stays pending; `finally` when pending − failed = 0; `cancel()` also sets `finished_at` | Same | Same | Tested in `BatchesM16Tests` |
| `Batchable::batch()`, `batching()`, `withBatchId` | `BatchAsync()`, `!await BatchCancelledAsync()`, `BatchId` | Same | |
| `withFakeBatch` | Later (M19) | | |
| `queue:retry-batch`, `queue:prune-batches --unfinished --cancelled` | Same commands | Same | |
| DynamoDB batch repository | Left out | | No DynamoDB support |

## Queue (manager and connections)

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `config/queue.php` connections | `services.AddQueue(q => q.AddDatabase(...).AddSync().AddNull().AddRedis(...))`, `q.Default` | Same | `AddRedis` is in `LaraNet.Queue.Redis` |
| `Queue::connection($name)`, `connected`, `getDefaultDriver`, `setDefaultDriver`, `getName` | `QueueManager.Connection(name)`, `Connected`, `DefaultConnection`, `IQueue.ConnectionName` | Same | |
| `extend`, `addConnector` | `QueueOptions.Add(name, factory)` | Same | |
| `before`, `after`, `exceptionOccurred`, `looping`, `failing`, `stopping` | Same names on `QueueManager` | Same | |
| `starting` | `events.Listen<WorkerStarting>` | Same | |
| `pause`, `pauseFor`, `resume`, `isPaused` | `PauseAsync`, `PauseForAsync`, `ResumeAsync`, `IsPausedAsync`; `queue:pause` / `queue:resume` | Same | Cache key `illuminate:queue:paused:{connection}:{queue}` |
| `withoutInterruptionPolling` | Left out | | |
| `push`, `pushOn`, `pushRaw`, `later`, `laterOn`, `bulk`, `pop` | `PushAsync`, `PushRawAsync`, `LaterAsync`, `BulkAsync`, `PopAsync` (queue as a parameter) | Same | |
| `size`, `pendingSize`, `delayedSize`, `reservedSize`, `creationTimeOfOldestPendingJob` | Same names, `Async` | Same | |
| `clear` | `ClearAsync`; `queue:clear` | Same | |
| `createPayloadUsing` | `QueueBase.CreatePayloadUsing(hook)` | Same | |
| `getJobTries`, `getJobBackoff`, `getJobExpiration` | Internal to payload creation | Same | |
| `Queue::fake()` | Yes (M19 phase 2a) | | In LaraNet.Testing: see the [testing parity table](../testing/parity.md#queue) |

### Drivers

| Laravel driver | LaraNet | Status | Notes |
|---|---|---|---|
| `sync` | `SyncQueue` (`AddSync(afterCommit)`) | Same | Fires the same events; a failure runs `Failed`, then throws. As in Laravel, only a worker writes `failed_jobs` (Laravel's `WorkCommand` logs on `JobFailed`) |
| `database` | `DatabaseQueue` on any `DbDataSource` with PostgreSQL SQL: `FOR UPDATE SKIP LOCKED`, `retry_after` | Different | PostgreSQL only (Laravel also supports MySQL, SQLite, SQL Server). Delete and release are fenced on the reservation (`attempts`, which each reservation increments), so a worker whose reservation expired cannot delete a job another worker took (Laravel can). Pushes enlist in the caller's transaction on the same database ([below](#transactions-and-after-commit)) |
| `redis` | `RedisQueue` (`LaraNet.Queue.Redis`, StackExchange.Redis) with Laravel's keys and Lua scripts | Different | `block_for` (BLPOP) is left out: it would hold the multiplexed connection. The pop script increments `attempts` in the payload text instead of decoding and re-encoding it with cjson; the result is the same JSON. The release script is fenced: it puts the job back only if its reservation was still there (Laravel's adds it back unconditionally, so a stale worker's release duplicates the job). Reservations can be renewed (for `AbandonJob`) |
| `null` | `NullQueue` | Same | |
| `beanstalkd`, `sqs`, `failover`, `deferred`, `background` | Left out | | No client chosen; add with `QueueOptions.Add` |

### Failed jobs

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `failed_jobs` table (`database-uuids`) | `DatabaseFailedJobProvider` (uuid ids) | Same | |
| `Job::fail` deletes the job, then `JobFailed`'s listener stores it | Stored, then deleted. On the database driver with `failed_jobs` in the same database: one statement. Otherwise an upsert on `uuid`, then the fenced delete. A failed store leaves the job reserved | Different | Laravel loses the job if the worker dies or the store fails between the two. A worker that lost the reservation stores nothing and raises no `JobFailed`: it checks the reservation (fenced renewal) before storing. Laravel stores a stale worker's failure too |
| `FailedJobProviderInterface::log`, `ids`, `all`, `find`, `forget`, `flush` | `LogAsync`, `IdsAsync`, `AllAsync`, `FindAsync`, `ForgetAsync`, `FlushAsync(hours)` | Same | |
| `PrunableFailedJobProvider::prune`, `CountableFailedJobProvider::count` | `PruneAsync`, `CountAsync` | Same | |
| `null` provider | `UseNullFailedJobs()`; in-memory provider when none is configured | Different | Laravel's default is `database-uuids`. The in-memory fallback logs a warning when a connection other than `sync` or `null` exists, since other processes cannot see it; `UseInMemoryFailedJobs()` (and `UseInMemoryBatches()` for batches) chooses it on purpose |
| `database` (integer ids), `dynamodb`, `file` providers | Left out | | uuid is Laravel's default |
| `queue:failed`, `queue:retry {id|all} --queue --range`, `queue:forget`, `queue:flush --hours`, `queue:prune-failed --hours` | Same commands | Different | `--range` is left out. Retry resets attempts and recomputes `retryUntil`, as Laravel does |
| `JobRetryRequested` event | Same | Same | |

## Transactions and after commit

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `after_commit` connection option, `afterCommit()`, `ShouldQueueAfterCommit` | `AfterCommit` option on `database`, `redis` and `sync`; `AfterCommit()`; `IShouldQueueAfterCommit` | Same | The push waits for the outermost commit and is dropped on rollback, including the rollback of a savepoint around it (`ReviewTransactionsM16Tests.Finding5_*`) |
| `DatabaseTransactionsManager` | `IDatabaseTransactions`: `AdoDatabaseTransactions` (Core) and `EfContextTransactions` (LaraNet.Data, a `DbTransactionInterceptor` reports commit, rollback and savepoints) | Different | One scope per DI scope instead of one manager per app. Savepoints are levels as in Laravel: a released one merges into its parent, a rolled-back one runs its rollback callbacks and drops its after-commit callbacks. EF's savepoint events carry no name, so the levels are a stack; a raw-SQL rollback past an inner savepoint is not followed |
| — | A `database` push or batch inside a transaction on the same database enlists in it, even without after-commit | LaraNet only | The job row commits or rolls back with the caller's work: the M5 outbox guarantee. The server says whether it is the same database (not the connection string). `EnlistInTransaction`: null warns once and pushes outside a foreign transaction, true throws, false never enlists |

## Workers

| Laravel (`queue:work` / `WorkerOptions`) | LaraNet (`queue:work` / `WorkerOptions`) | Status | Notes |
|---|---|---|---|
| `connection` argument, `--queue=high,default` priorities | Same | Same | |
| `--name`, `--backoff`, `--memory`, `--timeout`, `--sleep`, `--rest`, `--tries`, `--force`, `--stop-when-empty`, `--stop-when-empty-for`, `--max-jobs`, `--max-time`, `--once` | Same flags and `WorkerOptions` properties | Same | `--sleep` takes fractions as in Laravel |
| `--memory` (PHP's memory usage) | The managed heap (`GC.GetTotalMemory`), exit code 12 | Different | The in-process worker has no memory limit by default: the heap is the application's |
| `--timeout` kills the job with `SIGALRM` | `WorkerTimeoutBehavior.ExitProcess` (default for `queue:work`, the production default): marks the job, then `Environment.Exit(1)`; `AbandonJob` (default in-process, for development and small apps): cancels the job's token | Different | .NET cannot kill a thread. Under `AbandonJob`, a job that ignores its token keeps its reservation (renewed) and its DI scope until it returns, and the worker takes no new job while `MaxAbandonedJobs` (default 1) are still running |
| `--delay` (deprecated), `--daemon` (deprecated), `--json` | Left out | | `--json` output is not implemented |
| `SIGTERM`/`SIGINT`/`SIGQUIT` finish the current job and stop; `SIGUSR2` pauses; `SIGCONT` resumes | Same (`PosixSignalRegistration`) | Same | Tested with real processes |
| — | The host's hard stop (the in-process worker's shutdown timeout) cancels the running job and puts it back without using its attempt | LaraNet only | Laravel has no second stop: `SIGKILL` leaves the job reserved until `retry_after`. M5's worker did the same, so a job on its last try is not dead-lettered by a shutdown |
| `queue:restart` (cache key `illuminate:queue:restart`) | Same | Same | The in-process `QueueWorkerService` starts its worker again, as a supervisor would |
| Maintenance mode skips work unless `--force` | `IsDownForMaintenance` hook | Same | |
| `queue:listen` | Left out | | It restarts the framework per job, which a long-lived .NET process does not need |
| Several worker processes | Several `queue:work` processes, or `QueueWorkerServiceOptions.Workers` in one | Same | Tested with real processes |
| Worker events (`JobPopping`, `JobPopped`, `JobProcessing`, `JobProcessed`, `JobAttempted`, `JobExceptionOccurred`, `JobFailed`, `JobReleasedAfterException`, `JobTimedOut`, `Looping`, `WorkerStarting`, `WorkerStopping`, `JobQueueing`, `JobQueued`, `QueueBusy`) | Same records in `LaraNet.Core.Queue.Events` | Same | `WorkerStopping` carries the stop reason |
| `queue:monitor`, Horizon | Left out | | `QueueBusy` exists; the command does not |
| `queue:table`, `queue:failed-table`, `queue:batches-table` | One EF migration in `PoC.Data`; `EnsureTableAsync` on each store | Different | |

## Job middleware

| Laravel | LaraNet (`LaraNet.Core.Queue.Middleware`) | Status | Notes |
|---|---|---|---|
| `WithoutOverlapping($key)`: `releaseAfter`, `dontRelease`, `expireAfter`, `withPrefix`, `shared`, `getLockKey` | Same | Same | Key `laravel-queue-overlap:{class}:{key}` |
| `RateLimited($name)`: `releaseAfter`, `dontRelease` | Same, with `RateLimiter.ForJobs(name, job => RateLimit...)` | Same | Released for `availableIn + 3` seconds, or `releaseAfter` when it is not 0, as `getTimeUntilNextRetry` (`ReviewMiscM16Tests.Finding14_*`). Laravel's `RateLimiter::for` also serves jobs; LaraNet keeps job limiters apart because a job limiter takes the job, not a request |
| `RateLimitedWithRedis` | Left out | | M13's rate limiter is atomic on every store, which is what the Redis variant adds |
| `ThrottlesExceptions($max, $decay)`: `when`, `deleteWhen`, `failWhen`, `report`, `backoff`, `by`, `byJob`, `withPrefix` | Same | Different | Keys as Laravel's: `prefix + key`, `byJob` on the queued job's UUID. The default key hashes the display name with MD5, where Laravel uses `hash('xxh128', ...)`: xxHash is not in the BCL, and the key only needs to be stable within the app. The too-many release adds Laravel's 3 seconds. `deleteWhen` and `failWhen` take a predicate or a `Type` |
| `ThrottlesExceptionsWithRedis` | Left out | | Same reason as `RateLimitedWithRedis` |
| `Skip::when`, `Skip::unless` | `Skip.When`, `Skip.Unless` | Same | |
| `SkipIfBatchCancelled` | Same | Same | |
| `FailOnException([...])` / closure | `new FailOnException(types...)` / `(Func<Exception, Job, bool>)` | Same | |

## Events

| Laravel (`Event` facade, `Dispatcher`) | LaraNet (`EventDispatcher`, `IEvents`) | Status | Notes |
|---|---|---|---|
| `listen($event, $listener)`: closure, class, `[Class, 'method']`, array of events | `Listen<TEvent>(closure)`, `Listen<TEvent, TListener>()`, `Listen(Type event, Type listener)`, `Listen(Type listener)` (event from `Handle`) | Same | `[Class, 'method']` is left out: a listener's method is `Handle`/`HandleAsync` |
| String events `Event::listen('name', ...)`, `dispatch('name', $payload)` | `Listen(string, ...)`, `Dispatch(string, params object?[])`, `DispatchAsync`, `Until` | Same | |
| Wildcard listeners (`'eloquent.*'`, `'*'`) and `hasWildcardListeners` | Same | Same | Order as Laravel's `getListeners`: exact listeners, then wildcards, then base-class and interface listeners (`ReviewMiscM16Tests.Finding17_*`) |
| `ListenToAll` / `'*'` for class events | `ListenToAll(Action<object>)` | Same | |
| `hasListeners`, `getListeners`, `getRawListeners` | `HasListeners<T>()`, `HasListeners(string)`, `ListenerCount(Type)` | Different | Listener objects are not exposed |
| `until($event)` (halting, first non-null) | `Until`, `UntilAsync` | Same | A `false` return stops propagation on `Dispatch` too |
| `push`, `flush`, `forgetPushed` | Same | Same | |
| `subscribe($subscriber)` | `Subscribe(IEventSubscriber)` | Same | |
| `forget($event)` | `Forget<T>()`, `Forget(string)` | Same | |
| Event discovery (`app/Listeners` scan) | The generator lists `IListener` classes; `events.AddDiscoveredListeners()` | Different | Build time, not a directory scan or cache |
| Queued listeners (`ShouldQueue` listener, `$connection`, `$queue`, `$delay`, `viaConnection`, `viaQueue`, `withDelay`, `shouldQueue`, `$tries`, `backoff`, `retryUntil`, `middleware`, `$afterCommit`, `failed`) | `IListener` + `IShouldQueue`; options through `IQueuedListenerOptions`; `CallQueuedListener` job | Same | The event must be serializable (LN229) |
| `ShouldDispatchAfterCommit` events, `ShouldHandleEventsAfterCommit` listeners | `IShouldDispatchAfterCommit`, `IShouldHandleEventsAfterCommit` | Same | |
| `Event::defer()` | Left out | | |
| `setQueueResolver`, `setTransactionManagerResolver` | DI | Same | |
| `makeListener`, `createClassListener` | Internal | | |
| `Event::fake()` and assertions | Yes (M19 phase 2a) | | In LaraNet.Testing: see the [testing parity table](../testing/parity.md#events) |
| `Dispatchable` on events: `Event::dispatch(...)`, `dispatchIf`, `dispatchUnless`, `broadcast` | `events.DispatchAsync(new E(...))` / `request.Events()` | Different | No static dispatch |

### Model events (Eloquent) on EF Core

| Laravel | LaraNet (`LaraNet.Data.Events`) | Status | Notes |
|---|---|---|---|
| `saving`, `creating`, `updating`, `deleting` (return `false` to cancel) | Same, fired from a `SaveChangesInterceptor` before `SaveChanges` | Different | A cancelled insert is detached and a cancelled update or delete is reset to `Unchanged`; the rest of the batch is saved, and `context.CancelledModels()` lists the cancelled ones (Laravel's `save()` returns false). EF writes a graph in one call: when another model of the save points to a cancelled insert, `SaveChanges` throws `ModelSaveCancelledException` and saves nothing, where Laravel's dependant `save()` would fail on its own |
| `created`, `updated`, `saved`, `deleted` | Same, after `SaveChanges` | Same | Only for models that were written: a cancelled model gets none. Order per model: the model's class event (`IDispatchesModelEvents`), observers, then the `eloquent.{event}: {Model}` string event |
| `retrieved`, `trashed`, `forceDeleting`, `forceDeleted`, `restoring`, `restored`, `replicating` | Left out | | No load hook is used, and LaraNet has no soft deletes or `replicate()` |
| Observers (`#[ObservedBy]`, `Model::observe`) | `ModelObserver<TModel>` registered with `services.AddModelObserver<TModel, TObserver>()` | Different | DI registration instead of an attribute; an observer gets a fresh DI scope per `SaveChanges` |
| `$dispatchesEvents` | `IDispatchesModelEvents.ModelEvent(name)` | Same | |
| `ShouldHandleEventsAfterCommit` observers | Left out | | Observers run right after `SaveChanges`, inside an open transaction. The bus and queue they get from `Services` see that transaction, so a job they dispatch to the database queue commits or rolls back with it, and `AfterCommit()` waits for the commit |
| `withoutEvents`, `saveQuietly` | Left out | | |
| Mass updates (`Model::where()->update()`) skip events | `ExecuteUpdate`/`ExecuteDelete` skip them | Same | |
| `BroadcastsEvents` models | `IBroadcastsEvents` entities broadcast `created`, `updated`, `deleted` after the commit | Same | Replaces M12's manual `ModelBroadcast` calls |

## Queued broadcasts (M12)

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `BroadcastEvent` job | `BroadcastEventJob`, pushed by `QueueBroadcastQueue` when `AddQueue` is called | Different | Channels, name and payload are computed at enqueue, so the job does not carry the event; the event's `failed()` is not called |
| `$broadcastQueue`, `broadcastQueue()` | `BroadcastQueue` | Same | |
| `$tries`, `$backoff` on the event | `IBroadcastRetry` | Same | |
| `ShouldBeUnique` broadcast, `afterCommit` broadcast | Left out | | See [M12 differences](../broadcasting/differences.md) |

## Diagnostics

| Id | Meaning |
|---|---|
| LN220 | A job, listener or callback is not accessible to generated code |
| LN221 | No `Handle`/`HandleAsync` method |
| LN222 | More than one `Handle` method |
| LN223 | `Handle` returns something other than `void`, `Task` or `ValueTask` |
| LN224 | A property's type cannot be stored in the payload |
| LN225 | No constructor the generator can call |
| LN226 | A constructor parameter has no property of the same name |
| LN227 | Generic jobs are not supported |
| LN228 | A listener has no `Handle` with an event parameter |
| LN229 | A queued listener's event cannot be stored in the payload |
| LN230 | A model property's key type is not `int`, `long`, `string` or `Guid` |
| LN231 | Warning: a get-only property without a constructor parameter is lost when queued |
| LN232 | A `Handle` parameter cannot be supplied there (a `Batch` outside callbacks, an exception outside `Failed`/catch) |
| LN233 | Warning: a `Dispatch`, `Chain` or `Batch` is never sent (used as a statement or discarded instead of awaited) |
