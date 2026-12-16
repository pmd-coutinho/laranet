# M19 phase 2a review: fakes, seams, ActingAs on M17's guards

**2026-12-15.** This is an independent adversarial review of the uncommitted phase 2a diff, over `main` at `349e152`.

**Counts:** 0 critical, 2 major, 7 minor, 3 nits.

**Laravel reference:** laravel/framework 12.77.0. The source was read from the M17 conformance vendor tree:
- `Support/Testing/Fakes/{EventFake,QueueFake,BusFake,BatchRepositoryFake,PendingBatchFake}.php`;
- `Support/Facades/{Event,Queue,Bus}.php`;
- `Foundation/Testing/Concerns/InteractsWithAuthentication.php`;
- `laravel/sanctum`'s `Sanctum::actingAs`.

Sanctum's mocked token was run under PHP 8.4 with Mockery 1.6.

**How the probes ran:**
- They live in a test class, `ReviewProbes2aM19Tests`, inside a copy of the tree outside the repository.
- The mutants ran in the same copy.
- Nothing in the worktree was edited except this file.

## Major

### 1. `Event.Fake` records an after-commit event at once, so `AssertDispatched` passes for an event whose transaction rolled back

- **Where:** `src/LaraNet.Core/Events/EventDispatcher.cs`, `DispatchCoreAsync`. The fake check comes before the `IShouldDispatchAfterCommit` deferral. The recording is in `src/LaraNet.Testing/Fakes/EventFake.cs` (`IEventFakeSeam.Record`).
- **Laravel 12:** `EventFake::fakeEvent` defers the recording for an after-commit event:
  ```php
  if ($event instanceof ShouldDispatchAfterCommit && Container::getInstance()->bound('db.transactions')) {
      return Container::getInstance()->make('db.transactions')
          ->addCallback(fn () => $this->events[$name][] = $arguments);
  }
  ```
  `addCallback` runs at once when no transaction is open. Inside a transaction it waits for the commit, and a rollback discards it.
- **Reproduction (probe P1):**
  - Steps: `Event.Fake(host.Services)`, then `AdoDatabaseTransactions.RunAsync` with `DispatchAsync(new CommittedEvent(...))` (M16's `IShouldDispatchAfterCommit` event), then throw to roll back.
  - Actual:
    - `AssertDispatched<CommittedEvent>()` **passes**;
    - `AssertNotDispatched<CommittedEvent>()` fails with "The unexpected [LaraNet.Tests.Queue.CommittedEvent] event was dispatched."
  - Expected (Laravel): the reverse. The event is also visible before the commit, where Laravel's is not.
- **Why major:** this is a lenient assertion. A test that checks "the event fires only when the order is saved" passes even when the save rolls back. The Phase 2a decisions mention after-commit only for the queue fake, where Laravel's `QueueFake::push` really does record at once. The event fake's difference is not in the parity gaps.
- **Fix:** in the seam, when the event is `IShouldDispatchAfterCommit` and `Transactions(services)` is in a transaction, return true (faked) and record through `transactions` after the commit. Add the rollback case to `FakesM19Tests`.

### 2. A fake outlives its test on a shared application; disposing the `TestApplication` does not remove it

- **Where:**
  - `TestApplication.DisposeAsync` disposes the application only when it owns it (`src/LaraNet.Testing/TestApplication.cs:774`).
  - The fakes live on the application's `EventDispatcher` and `QueueManager` singletons until `Dispose` (`EventFake.cs`, `QueueFake.cs`, `BusFake.cs`).
- **Laravel:** every test gets a fresh application, and the facades are cleared between tests. A bare `Event::fake();` is the usual idiom, and it never leaks into the next test.
- **Reproduction (probe P4):**
  - One `Application` is built once and shared, the way a class fixture would.
  - Test 1 runs `await using var t1 = TestApplication.For(shared); Event.Fake(t1);`, ignoring the return value as the Laravel idiom does, and fires an event.
  - Test 2 runs `TestApplication.For(shared)` and fires the event: the real listener **does not run** (count 0, expected 1). Every later test on that application has its events faked.
- **Why major:**
  - The task asked whether a fake leaks across tests, and here it does.
  - `Event.Fake(app);` as a bare statement compiles with no warning.
  - The leak changes behaviour silently in other tests: listeners don't run, and jobs aren't queued. Those tests can then pass vacuously or fail far from the cause.
  - The docs say "dispose the returned fake (or let the application go)", but letting a `For()` `TestApplication` go does not release the fake.
- **Fix:**
  - Track each fake made from a `TestApplication` and restore it in `DisposeAsync`, whoever owns the application.
  - Or refuse `Fake(app)` on a non-owned application unless the result is disposed.
  - Add a test with a shared application.

## Minor

### 3. Disposing nested fakes out of order reinstalls a disposed fake

- **Where:** the `Dispose` methods (`EventFake.cs`, `QueueFake.cs`, `BusFake.cs`). Each restores `_previous` only if it is still the installed fake.
- **Reproduction (probe P3):**
  - Steps: `a = Event.Fake(...)`, `b = Event.Fake(...)`, `a.Dispose()`, `b.Dispose()`.
  - Result: `b` restores `a`, which is already disposed. Events are still swallowed (the listener does not run), and `a` keeps recording.
- **Expected:** after both are disposed, the real dispatcher is back.
- **Fix:** on dispose, unlink from a chain, or skip any `_previous` that is disposed.

### 4. "N times" messages are not Laravel's in the singular

- **Where:**
  - `EventFake.AssertTimes`;
  - `QueueFake.AssertPushedTimes`;
  - `BusFake.AssertDispatchedTimes`, `AssertDispatchedSyncTimes`, `AssertDispatchedAfterResponseTimes`.

  All of them hard-code "times".
- **Laravel:** uses `Str::plural('time', $count)` and `Str::plural('time', $times)`, giving for example "was dispatched 1 time instead of 2 times."
- **LaraNet (probe P2):** "was dispatched 1 times instead of 2 times."
- **Tests and docs:** `FakesM19Tests` asserts the wrong text, for example "3 times instead of 1 times." and "1 times instead of 2 times.". The parity tables and the decision record claim Laravel's exact messages.
- **Fix:** use `FakeNames.Times` on both numbers, which is already used for `AssertNothingDispatched`.

### 5. `pushRaw` is documented as "as Laravel's does nothing", but Laravel 12 records it

- **Where:**
  - `QueueFake.FakeConnection.PushRawAsync`, with the comment "Laravel's QueueFake::pushRaw does nothing";
  - `docs/testing/parity.md`, Queue table: "`pushRaw` | Does nothing | Yes, as Laravel's does nothing".
- **Laravel 12.77:** `pushRaw` appends to `$rawPushes`. `pushedRaw($callback)` and `rawPushes()` read it back.
- **Also missing and undisclosed:** `listenersPushed($listenerClass, $callback)`.
- **Fix:** record raw pushes and add `PushedRaw`, or move both to the gap list.

### 6. `Bus.AssertChained` fails on mixed chains that Laravel accepts

- **Where:** `BusFake.AssertChained` uses `Chains.Matches`, which has QueueFake's all-objects-or-all-classes rule.
- **Laravel:** `BusFake::assertDispatchedWithChainOfObjects` compares **per entry**:
  - a class string by `get_class`;
  - an object by `serialize`;
  - a closure by its type and the callback;
  - a `ChainedBatchTruthTest` entry.
- **Reproduction (probe P7):** the chain `Mail("first") → Report(2) → Mail("third")` was dispatched under `Bus.Fake`.
  - `AssertChained(typeof(Mail), typeof(Report), new Mail("third"))` fails with "The expected chain was not dispatched.". Laravel passes.
  - `AssertChained(typeof(Mail), new Report(2), typeof(Mail))` fails the same way. Laravel passes.
- **Docs:** the parity row says "Yes". It lists only `chainedBatch` entries as missing.
- **Fix:** a per-entry comparison for the bus fake: a `Type` by class, a job by serialized form, and a `Func<Job,bool>` as Laravel's closure.

### 7. Laravel 12 BusFake APIs missing and not in the gap list

- `assertNothingPlaced()` (nothing dispatched and nothing batched).
- `assertNothingChained()`.
- `assertBatched(array $jobs)` and `PendingBatchFake::hasJobs([...])`: class, object or closure per job.
- `dispatchedBatches()`.

The Phase 2a "Parity gaps" lists only `dispatchFakeBatch`, `withFakeBatch`, `BatchFake` and chained batches. Add these four or list them.

### 8. `ActingAs` raises `Authenticated` on every request, not once

- **Where:** `AuthManager.ActAs` calls `guard.SetUser` each time a request builds the guard.
- **Laravel:** `be()` calls `guard($guard)->setUser($user)` once, when `actingAs` is called. `SessionGuard::setUser` fires `Authenticated` once.
- **Reproduction (probe P6):** `ActingAs(ada)` and three requests to `/dashboard` give **3** `Authenticated` events. Laravel gives 1.
- **Effect:** under `Event.Fake`, `AssertDispatchedOnce<Authenticated>()` (or a listener counter) differs from Laravel. There is also an ordering difference: Laravel's event fires at `actingAs` time, so an `Event::fake()` made after `actingAs` records none.
- **Docs:** the parity row says "setUser, which raises Authenticated", without the per-request multiplicity.
- **Fix:** document it, or raise it once per `ActingAs` and suppress it on later requests.

### 9. Two lenient mutants survive the fake tests

Beyond the implementer's 36 (`Check.That(true || ...)`), I ran 23 of my own. 19 were killed; the 4 survivors are below. Two of them are leniency changes that no test catches:
- **X2:** `EventFake` type filters match `IsAssignableFrom` (instanceof) instead of the exact class. The fake then fakes subclasses of a filtered event, and Laravel does not.
- **X5:** `QueueFake.Pushed<TJob>` returns jobs of every subclass of `TJob`. `AssertPushed<Base>()` then passes when only a `Derived` was pushed. Laravel keys `$this->jobs` by `get_class` and does not.

**Fix:** add a subclass event and a subclass job to `FakesM19Tests`, checked for both. The other two survivors are nit 10.

## Nits

### 10. Two `ActingAs` behaviours have no test (mutants X18 and X23 survive)

- **X18:** "acting stops when the app signs someone else in" (`GuardActingAsDriver.IsStillSignedIn`, the last line returns true) is untested. Reading the code, it looks right.
- **X23:** removing `request.SetUser(actingAs.User)` from `Prepare` breaks no test.

### 11. An event-fake predicate gets the event object, and Laravel's closure gets `($eventName, $payload)`

- Laravel's `shouldFakeEvent` calls `$event($eventName, $payload)`. For an object event, `$payload` is `[]`, so the closure cannot inspect the event.
- LaraNet's `FakeFilter.When(e => ...)` gets the event (or a `StringEvent`). That is more useful, but it differs from Laravel's closure, which the docs say it mirrors.
- Document it.

### 12. `HasListeners` answers true for every event once any predicate filter is set

- `EventFake.MayFake` returns true when `_eventsToFake` holds any predicate, whatever the event.
- Laravel's `EventFake::hasListeners` forwards to the real dispatcher.
- This only matters to app code that calls `HasListeners` itself. `DispatchIfListened` then dispatches events it would have skipped, though the fake still records only matching ones.
- It is documented in spirit ("answer yes for a faked event"). Mention the predicate case.

## Seam safety (focus 3): sound

**Reachability:**
- Every read is behind `TestingHooks.On` (`Supported && Active`), as listed in the record. I checked each call site in the diff:
  - `MiddlewareChain`, `WebViews`;
  - `EventDispatcher.HasListeners` (×2), `DispatchNamedAsync` and `DispatchCoreAsync`;
  - `QueueManager.Connection`;
  - the five `Dispatcher` entry points, `FindBatchAsync` and `PendingBatch.DispatchAsync`;
  - `AuthManager.Guard` and `Auth()`.
- `Active` is set only by `Seams.SwitchOn`, which is called by `TestApplication` and by the fakes' constructors in LaraNet.Testing.
- The seam types (`IEventFakeSeam`, `IQueueFakeSeam`, `IBusFakeSeam`, `ActingAsHook`) and the `Fake`, `QueueFake` and `BusFake` properties are `internal`. `InternalsVisibleTo` covers only LaraNet.Testing and LaraNet.Tests.
- App code cannot build an `ActingAsHook` without reflection, so a request item cannot act as a user.
- Setting the `LaraNet.Testing.Hooks` switch on does not turn the hooks on in production: `Active` stays false.

**Leaks and parallel tests:**
- A fake hangs off one application's singletons, so parallel tests with their own applications are isolated. The implementer's `Fakes_restore_the_previous_fake_and_leave_other_applications_alone` shows this, and I confirmed it.
- An exception inside `FakeFor` restores the dispatcher, because of `using` (probe P10). Laravel's `fakeFor` does not even do that.
- The leaks I found are majors 2 and minor 3, not cross-application ones.

**The ILC map, verified myself:**
- I published `LaraNet.Queue.AotProof`, `LaraNet.Auth.AotProof` and, as the positive control, `LaraNet.Testing.AotProof` with `-p:IlcGenerateMapFile=true`.
- In the Queue and Auth maps, these all count 0: `TestingHooks`, `IEventFakeSeam`, `IQueueFakeSeam`, `IBusFakeSeam`, `ActingAsHook`, `BusFakeKind`, `RecordedByFake`, `UseActingAsGuard`, `ActAs`, `MayBeFaked`, `ListenerTypes`, `Skips` and `ViewRendered`.
- Those same maps do contain the code that carries the seams: `EventDispatcher__DispatchCoreAsync` and `QueueManager__Connection` (Queue), and `AuthManager__Guard` (Auth).
- The Testing proof's map has `TestingHooks` (8 lines), `IEventFakeSeam` (12), `ActingAsHook` (15) and `IBusFakeSeam` (2).
- `strings -el` finds the `laranet.testing.*` keys in the Testing binary only: 3 in the Testing proof, 0 in the eight others.

## `ActingAs` and `Sanctum.ActingAs` (focus 4)

- **No session write:**
  - `ActingAs_sets_the_user_on_the_default_session_guard_without_writing_the_session` checks the `login_web_*` key is missing and no `Login` event fires. This matches Laravel's `be()`: `setUser` plus `shouldUse`, with no session.
  - Probe P5: with `ActingAs(ada, "api")`, a route with `auth:web` answers 302 to the login page, and the web guard has no user, as in Laravel.
- **Token abilities:** I ran Laravel's mock (Mockery 1.6, `shouldIgnoreMissing(false)`, `shouldReceive('can')->with('read')`). It gives:
  - `can('read')` true;
  - `can('write')` false;
  - `cant('read')` false and `cant('write')` false;
  - with no abilities, `can('read')` false.

  LaraNet's `ActingAsToken.Can` matches all of that, and `*` is true for any ability. The `abilities` and `ability` middleware use `TokenCan`, so they agree with Laravel. Only a direct `Cant` differs (`!Can` against false), and that is the documented gap.
- **`ShouldUse(null)`:**
  - The change matches Laravel's `shouldUse($name ?: getDefaultDriver())`. P11: `ShouldUse("api")` then `ShouldUse(null)` keeps `api`.
  - The only other caller, `Authenticate.HandleAsync`, calls `ShouldUse(name)` after a guard succeeded, as Laravel's `authenticate()` does.
  - With the change reverted (X22), only `ActingAs_on_a_named_guard_makes_it_the_default_guard` fails.
  - All M17 tests pass in the full run. No regression.
- **Signature change:** `ActingAs(user, guard, id)`. No caller in the repository passes an ID by position. A stale positional ID now throws, with "Auth guard [x] is not defined." or `NotSupportedException`, so it cannot fail silently.

## Mutation run (focus 2)

**My own mutants** were applied one at a time in a copy. After each, I rebuilt and ran the M19 tests (297, including my probe class, whose probes never fail). For X22 I also ran the M17 tests.
- **Killed (19):**
  - X1: event `except` ignored.
  - X3: `AssertDispatched` ignores its callback.
  - X4: `AssertPushedOn` ignores the queue.
  - X6: `AssertCount` counts classes.
  - X7: sync dispatches recorded as dispatched.
  - X8: `AssertNotDispatched` ignores the sync list.
  - X9: chain order ignored.
  - X10: a chain of jobs compared by class.
  - X11: `AssertChained`'s first job compared by class.
  - X12: `Bus.Fake(only)` fakes everything.
  - X13: `later` not faked.
  - X14: the bus fake swallows queued listeners.
  - X15: the `DispatchSync` seam removed.
  - X16: `Dispose` does not restore.
  - X17: logout does not stop acting.
  - X19: the token can do everything.
  - X20: `ActAs` on every guard.
  - X21: no `ShouldUse` for the acting guard.
  - X22: `ShouldUse(null)` reverted.
- **Survived (4):** X2 and X5 (minor 9), X18 and X23 (nit 10).

**The implementer's log:** 36 of 36 killed.

## Reruns (focus 5)

- **Build:** `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release` on the worktree: 0 warnings, 0 errors.
- **Full suite:** `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release`: **3300 passed**, 0 failed, 0 skipped, no aborted test host. This matches the reported total.
- **AOT proofs:** all nine were published from an identical copy of the tree. `diff -rq` against the worktree shows only my probe file. The command was `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib --command dotnet publish … -r linux-x64 -p:TrimmerSingleWarn=false`, then each binary was run. All nine had 0 warning or error lines and exit 0:
  - Testing;
  - Views;
  - Inertia;
  - Cache;
  - Cache.Redis;
  - Broadcasting;
  - Auth;
  - Queue;
  - Validation.

## Checked and sound

- **Laravel's semantics:**
  - Event and bus fakes match the exact class; the queue fake matches `instanceof` on the filter and the exact class on the assertion keys.
  - Batches are recorded under any `Bus.Fake` filter.
  - The fake batch's counters: total = pending = number of jobs, failed 0 (probe P8, Laravel's `BatchRepositoryFake::store`).
  - `FindBatchAsync` reads the fake repository.
  - `until` returns null.
  - `assertNothingDispatched` on the bus checks only `$commands`.
  - Queued listeners go through the queue fake, and the sync connection's `dispatchNow` goes through the bus fake, as `CallQueuedHandler` does.
  - A unique job keeps its lock under the bus fake.
  - `OnConnection` jobs are still faked (P9).
  - `Queue.FakeFor` and `FakeExceptFor` restore.
- **The facades' fake methods:** each fake has the methods Laravel 12's `Event`, `Queue` and `Bus` facades offer: `fake`, `fakeExcept`, `fakeFor` and `fakeExceptFor` for events and queues; `fake` (and `fakeExcept`) for the bus.
- **Gaps listed honestly:** Mail and Notification wait for M18, and the record also lists:
  - queued closures;
  - `serializeAndRestore`;
  - `$data`;
  - `pop` and the pending, delayed and reserved sizes;
  - `dispatchFakeBatch`;
  - chained batches;
  - model-event coverage;
  - `Cant`;
  - `assertAuthenticated`.

  The exceptions are 1, 5, 6 and 7 above.

## Verification 1

Verdict: **PASS**. Both majors are fixed, and the fixes hold for nested transactions, savepoints, a commit that throws,
and a dispose after an exception. Minors 3 to 9 and nits 10 are fixed. Nits 11 and 12 are documented honestly as
differences in `docs/testing/parity.md` (Events). One new **minor** (V4 below) and no new major or critical.

All probes and mutants ran on a copy of the worktree outside the repository. Its sources were identical to the
worktree (`diff -rq` shows only the two probe files).

### Status of each finding

| # | Status | Evidence |
|---|---|---|
| 1 | Fixed | P1: after a rollback, `AssertNotDispatched` passes and `AssertDispatched` fails. V1, V2 and V3 below |
| 2 | Fixed | P4: after the `TestApplication` made with `For(shared)` is disposed, the real listener runs. V4 and V5 below |
| 3 | Fixed | P3: after an out-of-order dispose the listener runs, and the disposed fake records nothing |
| 4 | Fixed | P2: "1 time instead of 2 times." |
| 5 | Fixed | `PushedRaw`, `RawPushes` and `ListenersPushed` added; the comment and the parity row are corrected; their undos are in the revert log |
| 6 | Fixed | P7: both mixed chains (class then instance, instance then class) pass |
| 7 | Fixed | The four APIs are present; P8 batch counters are 2/2/0, as `BatchRepositoryFake` |
| 8 | Fixed | P6: `Authenticated` is raised once over three requests |
| 9 | Fixed | X2 and X5 are now killed |
| 10 | Fixed | X18 and X23 are now killed |
| 11 | Documented | Parity table (Events), "Different" row |
| 12 | Documented | The same row, which also notes that the fake records only matching events |

### Majors under stress

| Probe | Case | Result |
|---|---|---|
| V1 | EF context: outer transaction, a savepoint released, a savepoint rolled back, then the commit | Nothing is recorded before the commit. After it, the outer event and the released savepoint's event are recorded; the rolled-back savepoint's event is not. A full rollback records nothing. Correct |
| V2 | The commit throws (a deferred unique violation, `PostgresException`) | Nothing is recorded. Correct, as `AdoDatabaseTransactions.RunAsync` runs the callbacks only after a successful commit |
| V3 | Nested `RunAsync` on ADO, each with its own connection and transaction; the inner one commits, the outer one rolls back | The inner event is recorded at the inner commit and stays recorded. This is the same as for real listeners, because the two are separate transactions. Acceptable |
| V4 | Two tests run in parallel on ONE shared application, each with its own `TestApplication.For(shared)` and `Event.Fake` | The fakes cross-record: test 1 sees `[]` and test 2 sees `[2, 1]`. After both are disposed the real listener runs. See the new minor below |
| V5 | A test throws inside `await using`; two fakes, the first disposed early, the second live | After the exception the listener runs (1). The live second fake records 1. After `DisposeAsync` the real listener runs (2, as expected) |

**New minor (V4): fakes on one shared application are a single slot per application, so parallel tests cross-record.**
The fake is installed on the application's dispatcher. Two tests that run at the same time on the same application
see each other's events, and the newest fake gets both. After both are disposed, the nearest-live restore leaves the
real dispatchers in place, so nothing leaks past the tests. Laravel avoids this because each test boots its own
application. xUnit serializes the tests in one class and in one collection, so this happens only when an application
is shared across collections (for example a static application, or an assembly fixture). Fix: state in the README's
shared-application line and in the parity table that tests faking on a shared application must not run in parallel,
or refuse a second live fake from a different `TestApplication`.

### New code from the fixes

- **Nearest-live restore** (`LivePrevious`): mutant Y3 (return `_previous`) is killed. P3, V5 and the three-deep chain
  test pass.
- **`TestApplication` tracking**: mutant Y4 (do not dispose the fakes) is killed. Fakes are disposed newest first,
  whether or not the `TestApplication` owns the application. `FakeFor` is not tracked; it is scoped by `using` (P10:
  after an exception inside `FakeFor`, the real dispatcher is restored).
- **After-commit deferral**: mutant Y2 (ignore the transaction) is killed.
- **`AuthManager` quiet flag**:
  - Mutant Y1 (never set the flag) is killed.
  - `_actingAsQuiet` is read only after the `TestingHooks.On &&` short-circuit in `Dispatch`. It is set only in
    `ActAs`, which `Guard()` calls only under `TestingHooks.On`.
  - It is reset in a `finally`, so a throwing `SetUser` cannot leave it set.
  - The production AOT maps hold no seam symbols (see "Reruns").

### Mutants (rerun on the fixed code; the M19 tests, 312 with the probes)

| Mutant | Result |
|---|---|
| X1 event except ignored | Killed (1 test fails) |
| X2 (survived before) | Killed |
| X4 `pushedOn` ignores the queue | Killed (1) |
| X5 (survived before) | Killed |
| X6 queue `AssertCount` counts distinct classes | Killed (1) |
| X7 bus sync recorded as dispatched | Killed (3) |
| X12 bus fake only becomes all | Killed (1) |
| X14 queued listener swallowed | Killed (1) |
| X15 `DispatchSync` seam removed | Killed (3) |
| X17 logout does not stop acting | Killed (3) |
| X18 (survived before) | Killed |
| X19 token can do everything | Killed (2) |
| X20 `ActAs` on every guard | Killed (1) |
| X22 `ShouldUse(null)` reverted | Killed (1) |
| X23 (survived before) | Killed |
| Y1 quiet flag never set | Killed |
| Y2 after-commit deferral ignored | Killed |
| Y3 `LivePrevious` returns `_previous` | Killed |
| Y4 `TestApplication` does not dispose its fakes | Killed |

### Reruns

- **Full suite on the worktree**, run with `taskset -c 0-7,10-31 dotnet build` and then `dotnet test LaraNet.PoC.sln
  -c Release --no-build`: build with 0 errors. Tests: 3310 passed, 0 failed, 0 skipped, total 3310. No test host
  aborted.
- **Native AOT**: all nine proofs publish with no warnings, with `-p:IlcGenerateMapFile=true`, and each binary exits 0.
  The proofs are Testing, Views, Inertia, Cache, Cache.Redis, Broadcasting, Auth, Queue and Validation.
  - The eight production maps hold no seam symbols. The pattern searched was `_actingAsQuiet`, `TestingHooks`,
    `ActingAsHook`, `ActAs`, `I*FakeSeam`, `EventDispatcher.Faked` and its closures, `RecordedByFake` and
    `LaraNet_Testing`.
  - The eight production binaries also hold no "LaraNet.Testing" strings.
  - Only the Testing proof contains them.
  - Note: `EventDispatcher.DeferAsync` appears in the Cache and Queue maps. It is M16's existing after-commit helper,
    present at HEAD and used by the real dispatch, not seam code.
