# M16 adversarial review: findings

**2026-12-15.** This is an independent review of the uncommitted M16 work (queues, jobs and events) in the
`m16-queues` worktree. The branch is `pmd-coutinho/m16-queues`, based on `main` at `cc74679`. Laravel quotes come
from `laravel/framework` **12.77.0** (a vendored copy in the M17 conformance app).

**Counts:** 0 critical, 9 major, 7 minor, 3 nits.

**How it was checked:**

- Read every new and changed file.
- Ran throwaway probes outside the repository. Each probe used its own schema in `laranet_test`, dropped afterwards.
  The kill probes used throwaway `postgres:17` and `redis:7` containers on ports 55432 and 56379. `laranet-pg` was
  not changed, and Redis probes used DB 13.
- Ran the queue tests: 121 of 121 passed, none aborted.
- Ran the M9 browser tests five times. The 2,722-test full suite was not re-run.
- Republished and ran the Queue AOT proof.

All `dotnet` commands ran under `taskset -c 0-7,10-31`.

The probe sources are in the session scratchpad (`probe/Program.cs` and `killprobe.sh`), which is not durable.
Each finding below gives enough code to reproduce it.

Paths are relative to `LaraNet.PoC/`.

---

## Major

### 1. A unique job dispatched inside a transaction that rolls back keeps its lock

**Where:** `src/LaraNet.Core/Queue/Queue.cs:236-239`, `src/LaraNet.Core/Queue/DatabaseQueue.cs:126-140` and
`src/LaraNet.Core/Queue/Bus.cs:288`.

**Reproduction (probe P1):**

```csharp
await using var tx = await db.Database.BeginTransactionAsync();
await bus.Dispatch(new UniqueJob("u1"));   // true
await tx.RollbackAsync();
await bus.Dispatch(new UniqueJob("u1"));   // in a new scope
```

**Actual:** The job row is rolled back, which is correct. But the second dispatch returns **false** and the jobs
table holds 0 rows. The lock outlives a job that never existed. Every later dispatch with that unique id is dropped
silently until the lock expires. With `UniqueFor = 0` (the default) that is 86,400 s on the database cache store, and
forever on stores without a default lock timeout.

**Cause:** `PendingDispatch.SendAsync` takes the lock before the push. Only the after-commit branch registers a
rollback callback that releases it. The enlisted insert, which is the default (`EnlistInTransaction = true`), never
registers one.

**Expected:** Laravel registers the release on rollback for after-commit pushes:

```php
if ($this->shouldDispatchAfterCommit($job) && $this->container->bound('db.transactions')) {
    if ($job instanceof ShouldBeUnique) {
        $this->container->make('db.transactions')->addCallbackForRollback(
            function () use ($job) { (new UniqueLock(...))->release($job); });
```

Its non-after-commit push is never rolled back, so the job runs and releases the lock in `CallQueuedHandler::call`.

**Fix:** In `PushToDatabaseAsync`'s enlisted branch, or in `EnqueueUsingAsync` whenever
`transactions.InTransaction`, register `AddCallbackForRollback(() => UniqueLock.ReleaseAsync(job, ...))` for an
`IShouldBeUnique` job.

**Verdict:** CONFIRMED.

### 2. A batch dispatched inside a transaction that rolls back still runs

**Where:** `src/LaraNet.Core/Queue/Bus.cs:451-461`, `src/LaraNet.Core/Queue/Batches.cs:143-148` and `:400-401`.

**Reproduction (probe P2):** Inside an EF transaction, run `bus.Dispatch(new Rec("plain"))` and
`bus.Batch([new Rec("batch")]).DispatchAsync()`, then roll back.

**Actual:** One job is left. It is the batch's. The worker runs it, and the ledger reads `[batch-in-rolled-back-tx]`.

**Cause:** `DatabaseBatchRepository` stores the batch on its own connection. `Batch.AddAsync` then opens its **own**
ADO transaction (`AdoDatabaseTransactions.RunAsync`), which commits on its own, whatever the caller's transaction
does.

**Expected:** Laravel's `DatabaseBatchRepository` uses the app's connection. So `store`,
`$this->repository->transaction(...)` and `bulk()` nest inside the caller's `DB::transaction` as savepoints and roll
back with it. The plain job in the same probe is rolled back correctly, so batches break the guarantee that the
decision record gives for database pushes.

**Fix:** Pass the scope's `IDatabaseTransactions` into `StoreAsync` and `AddAsync`. When it is open and on the same
database, run the inserts and the counter update on its connection and transaction, as `PushToDatabaseAsync` does,
instead of opening a new ADO transaction.

**Verdict:** CONFIRMED.

### 3. An observer that injects `IBus` is not enlisted in the saving transaction

**Where:** `src/LaraNet.Data/Events/ModelEvents.cs:111-126` and `:249`.

**Reproduction (probe P4):** Register `services.AddModelObserver<Parent, CtorBusObserver>()`, where
`CtorBusObserver(IBus bus)` dispatches in `Created`. Then begin an EF transaction, add a `Parent`,
`SaveChangesAsync()` and roll back.

**Actual:** Before the rollback, another connection can already see the job. After the rollback the job remains,
and a worker would run it for a row that was never committed.

**Cause:** `ModelEventServices` swaps `IBus` and `IDatabaseTransactions` only when they are requested *through it*.
`GetServices<IModelObserver>()` is forwarded to the inner scope. That scope builds the observer with its own
`Dispatcher`, whose `IDatabaseTransactions` belongs to a different `DbContext` instance (the new scope's), which has
no transaction.

The same applies to any scoped service the observer or a class listener takes in its constructor. Only
`ModelObserver.Services.GetRequiredService<IBus>()` works, and that is what M5's observer happens to use.

**Expected:** The decision record says a job an observer dispatches is enlisted in the same transaction. In Laravel
there is one transaction manager per connection, so any dispatch from anywhere in the request is inside the
transaction.

**Fix:**

- Resolve observers and listeners through a scope where `IDatabaseTransactions` and `IBus` are bound to the saving
  `DbContext`. For example, set a scoped "current context" holder in the new scope before resolving.
- Or make `EfDatabaseTransactions` follow the ambient transaction on the connection rather than a `DbContext`
  instance.

**Verdict:** CONFIRMED.

### 4. Cancelling `creating` on a principal drops its dependants silently, and fires `created` for rows never written

**Where:** `src/LaraNet.Data/Events/ModelEvents.cs:163-180`.

**Reproduction (probe P5):** An observer's `Creating(parent)` returns false. Then run:

```csharp
db.Children.Add(new Child { Name = "kid", Parent = new Parent { Name = "cancel-me" } });
await db.SaveChangesAsync();
```

**Actual:**

- `SaveChangesAsync` returns **0**. The child, whose own events did not cancel, is not saved and no error is raised.
  Detaching the principal makes EF stop tracking the dependant too.
- The child's observer still gets **`created`** (ledger `child-created:0`). The child is still in the `changes` list
  built before the detach.

An observer that dispatches a job on `created` therefore queues work for a row that does not exist.

**Expected:** Laravel fires `created` only after the model's insert succeeds (`performInsert` → `fireModelEvent('created')`).
The parity table says a cancel affects "that entity's write only".

**Fix:**

- After applying the cancellations, rebuild `changes` from the entries that are still `Added`, `Modified` or
  `Deleted`.
- When a cancelled entry has dependants that are still `Added`, either throw or cancel them explicitly, with their
  events. A silent drop is the one outcome to avoid.

**Verdict:** CONFIRMED.

### 5. An after-commit job is not dropped when its savepoint rolls back

**Where:** `src/LaraNet.Data/Queue/EfQueueIntegration.cs:17-80` and `docs/queue/parity.md:174`.

**Reproduction (probe P3):**

```csharp
var tx = await db.Database.BeginTransactionAsync();
await tx.CreateSavepointAsync("inner");
await bus.Dispatch(new Rec("x")).AfterCommit();
await tx.RollbackToSavepointAsync("inner");
await tx.CommitAsync();
```

**Actual:** The worker runs `aftercommit-in-rolled-back-savepoint`. An enlisted job in the same savepoint is rolled
back correctly. `IShouldDispatchAfterCommit` events, `IShouldHandleEventsAfterCommit` listeners and the
`QueueSignal` callbacks are kept in the same way.

**Cause:** Callbacks are keyed on the `DbTransaction` only, and `RollbackToSavepoint` is not intercepted.

**Expected:** Laravel's `DatabaseTransactionsManager::rollback($connection, $newTransactionLevel)` rejects the pending
transactions whose `level > $newTransactionLevel`, so their callbacks are discarded. The parity row ("dropped on
rollback", **Same**) does not hold for savepoints.

**Fix:** Track a savepoint stack per transaction. `DbTransactionInterceptor` has `CreatingSavepoint`,
`RolledBackToSavepoint` and `ReleasedSavepoint`. Attach callbacks to the innermost level, and discard that level's
callbacks on `RolledBackToSavepoint`.

**Verdict:** CONFIRMED.

### 6. Redis: a stale worker's release creates a second copy of the job

**Where:** `src/LaraNet.Queue.Redis/RedisQueue.cs:48-52` and `:202-207`, and the decision record's line 60
("Redis gets the same fence from Laravel's scripts").

**Reproduction (probe P7, `retry_after = 1`):**

1. Push one job.
2. Worker A pops it (attempts 1).
3. Wait 2.2 s. Worker B pops it (attempts 2).
4. A calls `ReleaseAsync(0)`.

**Actual:** The size goes from 1 to **2** (1 delayed and 1 reserved). After B finishes and deletes its copy, another
pop returns a **second copy** (attempts 2), and the job runs again. The database driver in the same scenario stays
at 1 (fenced, sound).

**Cause:** The release script removes the exact reserved payload, which is already gone, and then adds it to
`:delayed` anyway.

**Expected:** Laravel 12.77 has the same unconditional script:

```lua
redis.call('zrem', KEYS[2], ARGV[1])
redis.call('zadd', KEYS[1], ARGV[2], ARGV[1])
```

So this is a Laravel duplicate. But the decision record and the `RedisQueue` docs claim a fence that only `delete`
has.

**Fix:** `if redis.call('zrem', KEYS[2], ARGV[1]) == 1 then redis.call('zadd', KEYS[1], ARGV[2], ARGV[1]) end`.
Then correct the decision record.

**Verdict:** CONFIRMED.

### 7. In-process timeouts (`AbandonJob`, the `AddQueueWorker` default) run one job several times at once, against disposed services

**Where:**

- `src/LaraNet.Core/Queue/Worker.cs:301-357`: the scope at 303 is disposed while the job runs, and 350-355 abandon it.
- `src/LaraNet.Core/Queue/QueueCommands.cs:27`.

**Reproduction (probe P8):**

- Configuration: `retry_after = 3`, `timeout = 1`, two in-process `QueueWorker`s with `AbandonJob`.
- Job: one that ignores its token, runs 6 s, then resolves a service.

**Actual:**

- Ledger: `start:1, start:2, start:3, after-timeout:ObjectDisposedException ×2, start:4, start:5, ...`.
- At most **3 runs of the same job at once**.
- Every abandoned run that touches its `IServiceProvider` gets `ObjectDisposedException`, because the job's scope
  is disposed when `RunJobAsync` returns. Work done before that point has already happened. A partial side effect,
  such as an HTTP call or a payment, followed by an `ObjectDisposedException` on the acknowledgement, is the typical
  result.
- Nothing bounds the number of abandoned runs. Each holds a thread-pool thread (blocking) or a pending task until it
  ends. `QueueWorkerService` also sets `Memory = 0`, so a leak in stuck jobs is never stopped by the worker.

**Expected:** Laravel ends the process on a timeout (`registerTimeoutHandler` → `$this->kill(static::EXIT_ERROR, $options)`),
so a job never outlives its reservation. The decision record states "nothing is lost or run twice at once". That
holds for `queue:work` (`ExitProcess`, sound in the tests), but not for the in-process default.

**Verdict on in-process as a default:** Not safe for jobs with side effects that can hang.

**Fix:**

- Keep the scope alive until the abandoned task finishes (dispose it in the continuation).
- Stop popping new jobs while more than *N* abandoned runs are alive (*N* = 1 per worker by default).
- Release the reservation at timeout only after the run has really stopped. Or keep it reserved and extend it by
  re-stamping `reserved_at` while the run is alive.
- Document `AbandonJob` as unsafe for non-cooperative jobs, and recommend `queue:work` for those.

**Verdict:** CONFIRMED.

### 8. A failed job is lost when storing it in `failed_jobs` fails, or when the worker dies between delete and insert

**Where:** `src/LaraNet.Core/Queue/Queue.cs:418-437` and `src/LaraNet.Core/Queue/Worker.cs:479-489`.

**Reproduction (probe P10):** Dispatch a job that throws, with tries = 1. Rename `failed_jobs` (to simulate a
database error at that moment) and run the worker.

**Actual:** 0 jobs left and 0 `failed_jobs` rows. The job is gone, with one log line.

**Cause:** `FailAsync` deletes the job first, then runs `Failed()`, chain catch callbacks and batch accounting (app
code of any length), and only then inserts into `failed_jobs`. `LogAsync` also swallows the insert error. A SIGKILL
anywhere in that window loses the job the same way.

**Expected:** Laravel has the same order:

```php
$this->delete(); $this->failed($e);
```

`failed_jobs` is written by the `JobFailed` listener afterwards. But Laravel does not swallow the listener's
exception, and M16's decision record promises no loss.

**Fix:** For `DatabaseQueuedJob`, delete the job and insert the `failed_jobs` row in one transaction (`DELETE ...
RETURNING payload` + `INSERT`) before calling `Failed()`. Elsewhere, write `failed_jobs` before deleting. A failed
insert should leave the job reserved (it comes back after `retry_after`) instead of being swallowed.

**Verdict:** CONFIRMED.

### 9. The M5 port drops several of M5's durability tests, and the job loses M5's stale-attempt fence

**Where:** `tests/LaraNet.Tests/Queue/PublishNotifyQueueM16Tests.cs` and
`src/PoC.App/App/Jobs/DeliverPublicationNotification.cs:41-73`.

**Ported:** rollback (three fault points), restart, failure after send, dead-letter and retry, concurrency, live
Kestrel.

**Not ported:** these tests from `PublishNotifyM5Tests` have no equivalent:

- `Worker_CommittedNotificationsSurviveRestartAndExpiredLeaseRecovery` (expired-lease recovery after a crash
  mid-delivery)
- `Worker_StaleLeaseFencing_SlowAttemptDoesNotOverwriteDeliveredRow`
- `Worker_DoesNotOverwriteAReplacedLeaseWithTheSameAttemptNumber`
- `Worker_LeaseExpiryOnFinalAttempt_DeadLettersWithoutExtraDelivery`
- `Worker_CancellationReturnsUnstartedFinalAttemptsToQueue`
- `Worker_ProcessesEachNotificationInOwnIsolatedAndDisposedScope`

The generic `WorkerProcessM16Tests` kill tests use `EffectJob`, not the notification job and its row.

**The guarantee that changed:** The job updates `post_notifications` with unfenced `ExecuteUpdate ... WHERE Id = row.Id`.

1. Attempt 1 is slower than `retry_after`, which needs timeouts off or longer than `retry_after`.
2. Attempt 2 is reserved by another worker, delivers and sets `Delivered`.
3. Attempt 1's receiver then throws, and its `catch` sets the row back to `Pending` with a `LastError`.
4. The row stays `Pending` forever with no job behind it, which `/api/v1/notifications` shows as undelivered.

M5's worker fenced its updates on the lease. In AbandonJob mode the disposed `DbContext` happens to block this write
(see finding 7).

Shutdown also behaves differently. A host shutdown that cancels the job's token on its final attempt now dead-letters
the notification (`OperationCanceledException` → `HandleJobExceptionAsync` → `FailAsync`). M5 put it back on the
queue.

**Fix:**

- Fence the row updates on the attempt: `WHERE Id = @id AND AttemptCount = @attempt`, or on a status of `Processing`
  for this attempt.
- Port the expired-lease, stale-fence and final-attempt-cancellation tests against the job.
- In the worker, treat an `OperationCanceledException` caused by the hard-stop token as a release without counting
  the attempt.

**Verdicts:** The coverage gap is CONFIRMED. The stale overwrite is PLAUSIBLE: there was no probe against the
PoC app. The shutdown dead-letter is PLAUSIBLE.

---

## Minor

### 10. A stale worker can fail a job that another worker re-reserved and completed

**Where:** `src/LaraNet.Core/Queue/Queue.cs:418-437` and `src/LaraNet.Core/Queue/DatabaseQueue.cs:268-272`.

**Reproduction (probe P13):**

- Configuration: two workers, timeout 0, `retry_after = 3`.
- Job: attempt 1 sleeps 4.5 s and then calls `FailAsync("...")`; attempt 2 succeeds.

**Actual:** The ledger shows `attempt 2 succeeded` and then `Failed() called`, and there is **1 `failed_jobs` row**.

**Cause:** The fenced delete returns false, but `FailAsync` ignores the result. It still runs `Failed()`, batch
failure accounting (the batch may be cancelled and run `catch` after a success), unique-lock release and the
`failed_jobs` insert. `queue:retry` would then run the job a third time.

**Fix:** Make `DeleteAsync` report whether it deleted. In `FailAsync`, if the reservation was lost, mark the job and
return without the failure side effects. Release has the same shape, but its effect is already fenced.

**Verdict:** CONFIRMED.

### 11. A batch whose enqueue fails part way is left unfinished forever

**Where:** `src/LaraNet.Core/Queue/Batches.cs:144-148` and `:349-356`.

**Reproduction (probe P12):** `bus.Batch([new Rec("ok"), new Throwing()]).Then(...).DispatchAsync()`, where
`Throwing` has a property getter that throws.

**Actual:** The dispatch throws. `job_batches` has `total=2, pending=2, finished_at=NULL` and no jobs, so `then` and
`finally` can never run.

**Cause:** `IncrementTotalJobsAsync` runs on its own autocommit connection, not in the transaction that
`TransactionAsync` opened.

**Expected:** Laravel runs `incrementTotalJobs` and `bulk` inside `$this->repository->transaction(...)` on one
connection, so both roll back together.

**Fix:** Run the increment on `transactions.Connection` and `transactions.Transaction`.

**Verdict:** CONFIRMED.

### 12. A unique job reached through a chain skips its lock, then releases another dispatch's lock

**Where:** `src/LaraNet.Core/Queue/CallQueuedHandler.cs:98-111`.

**Reproduction (probe P14):** Dispatch `bus.Chain([new Rec("head"), new UniqueJob("c")])`, then dispatch
`bus.Dispatch(new UniqueJob("c"))`, which returns true and holds the lock. Run one job.

**Actual:** 2 copies of `UniqueJob(c)` are queued. When the chained copy finishes, it force-releases the lock that
the other copy owns, so a third dispatch is accepted while that copy is still pending.

**Expected:** Laravel's `Queueable::dispatchNextJobInChain` calls `dispatch(tap(unserialize(...)))`, a
`PendingDispatch` that checks `ShouldBeUnique`. The parity rows 53 and 60 say **Same**.

**Fix:** Dispatch the next chained job through `bus.Dispatch(next)` (`PendingDispatch.SendAsync`).

**Verdict:** CONFIRMED.

### 13. A transaction on the same database is not enlisted when the connection string is spelled differently

**Where:** `src/LaraNet.Core/Queue/DatabaseQueue.cs:141-147` and `:160-184`.

**Reproduction (probe P15):** The queue's data source uses `Host=127.0.0.1`. The transaction is opened on
`Host=localhost` against the same server, database and search path. Push, then roll back.

**Actual:** 1 job remains. The push quietly falls back to an autocommit insert, with no log.

The same fallback happens when usernames differ (with a `$user` search path), when the search path is set through
`Options=-c search_path=...`, or behind a pooler alias. The app loses the outbox guarantee without knowing.

**Fix:**

- When `InTransaction` is true but the connection cannot be enlisted, log a warning once per connection identity, or
  throw when `EnlistInTransaction` was set explicitly.
- Compare `current_database()`, `inet_server_addr()` and `current_schemas()` at first use, rather than parsing
  strings.

**Verdict:** CONFIRMED.

### 14. Several job-middleware rows marked Same differ from Laravel 12

**Where:** `src/LaraNet.Core/Queue/JobMiddleware.cs:131`, `:228-235` and `:244`, and `docs/queue/parity.md:201` and
`:203`.

**`RateLimited` and `ThrottlesExceptions` release delay:** Both release after `AvailableIn(key)`. Laravel releases
after `getTimeUntilNextRetry($key) { return $this->limiter->availableIn($key) + 3; }`, in both middlewares. Without
the margin, a job can come back a little before the window has reset.

**`RateLimited` release override:** It uses `ReleaseAfterSeconds ?? ...`. Laravel uses
`$this->releaseAfter ?: $this->getTimeUntilNextRetry(...)`, so a configured 0 means "computed" in Laravel and "at
once" here.

**`ThrottlesExceptions` keys:**

| Case | LaraNet | Laravel |
|---|---|---|
| Default key | `md5(FullName)` | `$this->prefix.hash('xxh128', $jobName)`, using `displayName()` |
| `byJob()` | `md5(type-UniqueId)` | `$job->job->uuid()` |

So `byJob()` throttles all jobs of a type that share a `UniqueId` (all of them, when there is none) instead of one
queued job.

**Fix:** Add the `+ 3`, use `is { } r && r != 0`, and key `byJob` on `CurrentJob.Uuid` and the default on
`DisplayName`. Alternatively, mark the rows **Different**.

**Verdict:** CONFIRMED (code compared with 12.77).

### 15. A Redis-only setup silently gets in-memory failed jobs and batches

**Where:** `src/LaraNet.Core/Queue/QueueManager.cs:237` and `:246`.

**Scenario:** `services.AddQueue(q => q.AddRedis(...))` with no database connection, with the dispatching web
process and `queue:work` as separate processes:

- Batches are stored in the web process's memory. The worker's `FindAsync` returns null, so progress, `then`,
  `catch` and `finally` never run, and `SkipIfBatchCancelled` never sees a cancel.
- Failed jobs live only in the worker's memory and are gone on restart. `queue:failed` and `queue:retry` in another
  process see nothing.

Nothing is logged.

**Expected:** Laravel's default failed driver is `database-uuids`, and batching needs the `job_batches` table.

**Fix:** Log a warning at startup, or fail fast when an out-of-process driver is configured without durable failed
and batch stores.

**Verdict:** PLAUSIBLE. The path is deterministic from the code, but no probe was run.

### 16. Overstated claims in the decision record and the parity table

**Decision record line 11:** "nothing is lost or run twice at once". Findings 7 and 8 contradict it.

**Decision record line 60 and the `RedisQueue` class comment:** They claim the Redis fence. Finding 6 contradicts
it.

**Parity rows marked Same but not Same:**

| Row | Topic | Finding |
|---|---|---|
| 25 and 26 | Unique jobs | 1 and 12 |
| 53 and 60 | Chains | 12 |
| 174 | After-commit dropped on rollback | 5 |
| 201 and 203 | Middleware | 14 |
| 236 | `created`/`updated` after the write | 4 |

**Fix:** Correct the text once the fixes land, or mark the rows **Different**.

**Verdict:** CONFIRMED.

---

## Nits

### 17. Listener order differs from Laravel

**Where:** `src/LaraNet.Core/Events/EventDispatcher.cs:265-289`.

`ListenersFor` returns exact-type listeners, then base-class and interface listeners, then wildcards. Laravel's
`getListeners` merges exact listeners and wildcards, and only then calls `addInterfaceListeners`. A wildcard listener
and an interface listener of the same event run in the opposite order.

**Verdict:** CONFIRMED (code).

### 18. A non-awaited `bus.Dispatch(job)` dispatches nothing

**Where:** `src/LaraNet.Core/Queue/Bus.cs:286-297`.

Laravel's `dispatch($job)` statement queues the job. Here `PendingDispatch` only dispatches when awaited.

**Probe P6:** A bare statement leaves 0 jobs. Inside an `async` method, CS4014 warns. In a non-async method, such
as a `ValueTask` observer override that returns `default`, nothing warns.

**Fix:** An analyzer (an LN23x diagnostic) for an unawaited `PendingDispatch`, `PendingChain` or `PendingBatch`.

**Verdict:** CONFIRMED.

### 19. The Queue AOT proof covers only Core and the database driver

**Where:** `tests/LaraNet.Queue.AotProof`.

The proof exercises Core and the database driver only. `LaraNet.Queue.Redis` and the EF interceptors (model events,
after-commit) are outside the AOT claim. That is fine, but the decision record should say so.

---

## Checked and found sound

**Delivery and kills:**

- **Database reservation and fencing:** `UPDATE ... WHERE id = (SELECT ... FOR UPDATE SKIP LOCKED LIMIT 1)`
  increments `attempts`, and delete and release are fenced on `attempts`. In probe P7, a stale release and delete
  never touched the new reservation, and the size stayed 1, then 0.
- **Enlisted pushes:** An enlisted push inside a rolled-back EF transaction, or a rolled-back savepoint, is gone
  (P1, P3).
- **SIGKILL and PostgreSQL kill (`killprobe.sh`):**
  - Setup: a throwaway `postgres:17`, `WorkerHost`, and 4 `queue:work` processes.
  - Kills: 42 random SIGKILLs over 30 s, plus a `docker kill -s KILL` of PostgreSQL with 233 of 300 jobs pending
    (250 ms each, `retry_after = 3`).
  - Result: 300/300 effects, 0 jobs left, 0 `failed_jobs`, 38 keys run more than once, and 0 keys with more than one
    *finished* run.
  - A second run (400 jobs, 43 kills): 400/400, and one duplicate finished run (killed between the effect and the
    delete). That is the documented at-least-once.
- **Redis kill (P11):** A throwaway `redis:7` with AOF `always`, 300 jobs, 3 in-process workers, and Redis killed
  for 3 s mid-run. Result: 300/300 done, 301 runs, size 0, 0 failed.
- **Redis scripts:** push, later, migrate, size and clear match `LuaScripts` 12.77. The pop script's in-place
  `gsub` of `"attempts"` is safe because `WithDriverKeys` always writes `{"id":"…","attempts":N` first, and an `id`
  cannot contain an unescaped quote.

**Worker semantics** (compared line by line with `Illuminate\Queue\Worker` 12.77):

- `process`
- `markJobAsFailedIfAlreadyExceedsMaxAttempts`
- `markJobAsFailedIfWillExceedMaxAttempts` and `MaxExceptions` (the `job-exceptions:{uuid}` cache counter)
- `handleJobException` with its `finally` release
- `calculateBackoff` (per attempt, the last entry repeating)
- `timeoutForJob`
- the timeout handler's order (fail when tries will be exceeded, then `maxExceptions`, then `failOnTimeout`, then
  `JobTimedOut`)
- the stop conditions

`queue:work` with `ExitProcess` exits on a timeout. The real-process tests show this.

**Handlers and callbacks:**

- **`CallQueuedHandler`:** `call` and `failed` match 12.77, including the unique-lock release rules for
  `ShouldBeUniqueUntilProcessing` and the order of chain catch callbacks before `failed()`.
- **Batch counters:** single `UPDATE ... RETURNING` statements (row-locked), so `then` (pending = 0) and `finally`
  (pending − failed = 0) each fire once per transition under concurrency. `RecordSuccessfulJob` and `RecordFailedJob`
  follow Laravel's order, including the cancel on the first failure without `allowFailures`. Callback exceptions are
  reported, not thrown, as in `invokeHandlerCallback`.
  - Laravel's limitation is kept: an at-least-once duplicate run decrements twice and can fire `then` early. That is
    the same in Laravel, but worth one line in the docs.
- **Middleware:** `WithoutOverlapping`, `Skip`, `SkipIfBatchCancelled` and `FailOnException` match Laravel's.

**Security:**

- **Payloads:** A payload resolves its type only through `QueueRegistry` names, which the generator and the
  framework register. There is no `Type.GetType` and no polymorphic `JsonSerializer`. App types go through the app's
  own `JsonSerializerContext`. A crafted row can only build registered jobs, callbacks or listeners with chosen
  property values. A chain catch callback can name any registered handler, which is acceptable given that the
  attacker already has write access to the jobs table.
- **Routing:** `Application.cs` routes only `args[0]` starting with `queue:`, before the server starts, and hosted
  services (the in-process worker) are not started for a command.

**Tests and AOT:**

- **AOT:** `dotnet publish tests/LaraNet.Queue.AotProof -c Release -r linux-x64` under `nix shell` gave exit 0 with
  no warnings. The binary printed `OK: database queue with generated payloads, unique job, chain, batch, queued
  listener and failed job`.
- **Tests:** `--filter LaraNet.Tests.Queue` passed 121 of 121, none aborted.
- **M9 CSRF flake:** It is a pre-existing race. `BrowserM9UnitTests` (lines 221-231) calls
  `GeneratedDispatchers.SignupController_Store` twice. It runs in parallel with `BrowserM9Tests`, which asserts on
  the static `SignupController.Calls` (lines 180, 216 and 230). M16 does not touch either file. It adds parallel test
  load, which changes timing but not the race. Five runs of the 85 M9 tests passed. Fix it separately, with an
  instance counter or `[Collection]`.

**Events and broadcasting:**

- **Model events (read, not probed):** Model broadcasts are registered after the commit and dropped on rollback. In
  a rolled-back save, `created` and `updated` fire inside the transaction, as Eloquent's do. Jobs enlisted by them
  roll back, except for finding 3. There are no duplicate broadcasts per `SaveChanges`.

## Verification 1

Scope: the fixes for majors 1–9 after the rebase onto `6babbfb` (M17 phase 1), the revert script, and reruns. Minors and nits
10–19 were checked only where they touch these items. Throwaway probes live outside the repository. They used Redis
DB numbers apart from the suites and a throwaway postgres:17 for the kill runs.

**Verdict: PASS.** All 9 major findings are fixed. No new finding is major or critical. There is one new minor
(V1-1) and two observations (V1-2, V1-3).

### Majors 1, 2, 3 and 5: rollback enlistment

| Probe | Scenario | Before the fix (reverted copy) | After the fix |
|---|---|---|---|
| P1 | Unique dispatch, then a rollback, then a second dispatch | The second dispatch was refused: the lock was held | The second dispatch is accepted |
| P2 | Batch dispatched in a rolled-back transaction | The batch ran | 0 jobs, nothing ran |
| P3 | Job dispatched inside a rolled-back savepoint | n/a | Nothing ran |
| P4 | Job visibility before and after the rollback | The job leaked | 0 jobs visible before, 0 after |
| P5 | Cancelled model save | n/a | `ModelSaveCancelledException`; no `created` events |
| P12 | Batch row after a rollback | n/a | total=0, pending=0; 0 jobs |
| P14 | Unique job dispatched twice around a rollback | n/a | 1 copy |
| P15 | Plain job in a rolled-back transaction | n/a | 0 jobs |
| P16 (new) | A unique dispatch whose push throws | Lock held; the next dispatch was refused | Lock released; the next dispatch is accepted |
| P17 (new) | A unique job and a batch, both inside a rolled-back savepoint | Lock held, and the batch ran | Lock released. The batch is gone (0 `job_batches` rows). The unique job outside the savepoint ran once |

### Major 6: fenced Redis release and renew

**Release.** `ReleaseScript` acts only when `zrem(reserved, payload) == 1`. A stale worker whose reservation has
already moved to delayed, migrated or been re-popped gets 0 and changes nothing. Laravel's `release` is
unconditional, so this is stricter than Laravel, and the difference is intended.

**Renew.** `RenewScript` is atomic: it runs `zscore`, then `zadd XX`. It cannot resurrect a member that has been
removed.

**P7.** A stale release leaves the queue at size 1, with no second copy. On the reverted copy it produced a duplicate.

**ABA analysis.** A counted release, and an expiry migration, both change the attempts field. Either way the next
reservation is a different string. An uncounted release (a hard stop) puts back the copy as it was popped, so the
next reservation can be byte-identical to the old one. That is safe, because the releasing run has already finished:

- The hard-stop path runs only after the handler has thrown `OperationCanceledException`.
- `KeepReservedAsync` stops once the job is released.

**Database driver.** Renew and release are fenced on `id` + `attempts`, and a release inserts a new row with a new
`id`. A stale worker cannot release or renew a reservation it no longer owns.

### Majors 7 and 9: abandoned jobs and fenced row writes

| Probe | Scenario | Before the fix | After the fix |
|---|---|---|---|
| P8 | In-process timeout in AbandonJob mode | 3 concurrent runs and an `ObjectDisposedException` | Ledger `[start:1, side-effect:1]`, at most 1 concurrent run |
| P13 | A stale attempt fails after attempt 2 succeeded (database) | A stale `failed_jobs` row and a `Failed()` call | Only "attempt 2 succeeded"; 0 `failed_jobs` |

- **After a timeout,** `KeepReservedAsync` holds the reservation until the handler returns. The daemon takes no new
  job while `Abandoned.Count >= MaxAbandonedJobs`.
- **A hard stop** waits for the handler, then releases the job uncounted (`ReleaseUnattemptedAsync`). The attempt
  count is neither lost nor double-counted.
- **M5 port.** The 7 `PublishNotifyM5PortM16Tests` cases and `m5-guarantees.md` match. The claim fence
  (`AttemptCount <= attempt OR Failed`) and the outcome writes (`attempt_count = attempt AND status = Processing`)
  cover crashed-worker recovery, a slow attempt, a crash on the final attempt, and shutdown. The two M5 batch tests
  are not ported, because the queue pops one job at a time and has no batches. That justification holds.

### Major 8: failed jobs never lost

**Database driver.** The store and the delete are one `DELETE ... RETURNING` + `INSERT` statement, so no kill can
land between them. `WorkerProcessM16Tests.A_worker_killed_between_storing_a_failed_job_and_deleting_it_loses_nothing_and_stores_it_once`
passes.

**Redis driver with the database failed-job store (P19, new).** I sent a real SIGKILL from the `StoredAsFailed` hook,
between the store and the delete:

- **After the kill:** the job is still reserved (queue size 1), and there is 1 `failed_jobs` row.
- **Second worker:** it re-pops the expired job, calls `Failed()` once and re-stores it. The store is an upsert on
  `uuid`.
- **End state:** queue size 0, 1 `failed_jobs` row. No loss and no duplicate row.

**P10.** With the `failed_jobs` table missing, the job stays reserved (1 left) instead of being deleted.

**My own kill run** (`killprobe.sh`) used 4 `queue:work` processes on the WorkerHost binary with 300 jobs. It sent 40
random SIGKILLs, then killed PostgreSQL with 236 jobs pending. Result: 300/300 effects, 0 left, 0 failed, 0 missing,
and 1 duplicate finished run. The duplicate is at-least-once delivery, which Laravel also allows.

### Revert script spot-check

I ran `revert-fixes.py` on a scratch copy of `LaraNet.PoC` and built it. My probes reproduce the original bugs for
fixes 1, 2, 3, 6, 7 and 10: P1, P2, P4, P7, P8, P13, P16, P17 and P18 all fail as described above.

The new tests (filter `Review|PublishNotifyM5Port|killed_between_storing`) on the reverted copy: 31 of 362 failed.

- **28 failures are M16 queue tests.** That matches the claimed 28 of 35.
- **3 failures are artifacts of the copy, which left out `conformance`, `node_modules` and the benchmarks:**
  - `ReviewFindingsM17Tests.m3_*`
  - `ReviewFindingsM17Tests.n2_*`
  - `ReviewFixesM12Tests.MIN3_pusher_js_*`

  All three pass in the real worktree.

### Reruns

All dotnet runs used `taskset -c 0-7,10-31`.

| Check | Result |
|---|---|
| Build | 0 warnings, 0 errors |
| Full suite | 2,859/2,859 passed, 0 failed, none aborted (1 m 20 s). No Redis reruns were needed |
| `WorkerProcessM16Tests` alone | 6/6 passed, twice |
| AOT proofs | All 7 published with exit 0 and no IL or AOT warnings, and each binary printed its OK line: Auth, Broadcasting, Cache, Cache.Redis, Inertia, Queue and Views. Queue printed "database queue with generated payloads, unique job, chain, batch, queued listener and failed job" |

### New items

**V1-1 (minor, CONFIRMED; Laravel also does this). A stale fail on the store-then-delete path still writes a
`failed_jobs` row.**

- **Where:** `Queue.DeleteAsFailedAsync` (base, around line 470), with Redis or any driver that does not use the
  database driver's single statement.
- **Scenario (P18):** Redis queue, database failed-job store. Attempt 1 times out and is re-popped, and attempt 2
  succeeds. Then attempt 1 fails late.
- **What happens:** `LogAsync` stores the `failed_jobs` row before the fenced delete finds the reservation lost.
  `Failed()` is correctly skipped and the queue ends empty, but 1 `failed_jobs` row remains.
- **Why it matters:** `queue:retry` can rerun a job that another worker already finished.
- **Laravel:** a stale fail also logs the job there, so this is parity, not a regression.
- **Fix:** check ownership before the store (for example a `zscore` on the reserved set), or forget the row when the
  fenced delete returns false.

**V1-2 (observation, minor, PLAUSIBLE, not probed). A timeout on the final attempt in AbandonJob mode fails the job
while its handler is still running.**

- **Where:** `Worker.cs:400`, `:448`.
- **What happens:** the job is stored in `failed_jobs`, `Failed()` runs and the job is deleted.
  `KeepReservedAsync` then stops, but the abandoned handler keeps running.
- **Impact:** nothing reruns the job automatically. An operator's `queue:retry` during that window could start a
  second, overlapping run.
- **`queue:work`:** in ExitProcess mode the process exits instead, as Laravel's worker does, so this is limited to
  AbandonJob mode.
- **Fix:** delay the retry-visible store until the abandoned handler returns, or document the window.

**V1-3 (observation, not a finding). A crash between the store/delete and `Failed()` skips the follow-up steps.**

- **Where:** the gap between the atomic store/delete and the `Failed()` call.
- **What is skipped:** `Failed()`, batch failure accounting, chain catch callbacks and the unique-lock release.
- **Impact:** the job is in `failed_jobs`, so `queue:retry` can recover it. Laravel has a comparable window.
