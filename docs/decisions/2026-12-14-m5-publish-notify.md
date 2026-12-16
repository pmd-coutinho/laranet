# M5 · Publish and notify

**2026-12-14 · GO for M6.** The PostgreSQL outbox passed the rollback, restart, retry and delivery checks with the test receiver. The [review retest](../evidence/m5-review/summary.md) exposed a growing backlog. The [backlog follow-up](../evidence/m5-backlog/summary.md) reduced it to a median 14 events at cutoff across three 32-worker runs. The 30-second check ended with 35 events outstanding and drained in another 98 ms.

## Review after implementation

The original HTTP results below include only the work completed during the load window. Across four runs per load, the LaraNet test receiver saw a median **15.81%** of committed events by the first diagnostics snapshot after 16-worker load and **6.86%** at 32 workers. Draining the rest took another **28.408 s** and **36.074 s** respectively. Minimal API showed the same pattern at 15.86% and 6.66%, followed by 27.013 s and 38.021 s of drain. The original 100% figure measures eventual delivery after traffic stopped.

The [review retest](../evidence/m5-review/summary.md) uses [shared publication code](../../samples/Publishing/Publishing.Data/PostPublication.cs) that updates the draft inside the transaction before reading its content. The response and queued title now reflect an edit that wins the race. The worker recovers expired leases separately from claiming due rows, acknowledges successful sends together, and returns untouched reservations on cancellation. It still creates one scope per send. Ordinary shutdown stops intake and allows the worker to finish its bookkeeping. Pending work remains durable for the next start.

The retest passed 95 Release tests and reduced median additional drain time to 2.926 s at 16 workers and 9.012 s at 32 workers. The 32-worker publish P99 ratio was 1.103× after four pairs and 1.019× after six. Keep this workload under review.

The test receiver stores effects in memory. Worker restart tests retain that receiver. A real receiver must persist its own event IDs atomically with the effect to deduplicate a retry after the receiving process restarts. The short benchmarks do not establish sustainable throughput or bounded memory for the M7 pilot.

## What we tested

Can a background worker deliver a publication notification reliably—saving the publication and a pending notification in the same transaction, processing each notification in a separate worker DI scope with a stable event ID, surviving rollbacks and worker restarts, deduplicating retries and post-send failures, and surfacing exhausted retries—while keeping LaraNet's contribution to thin lifecycle conventions and matching Minimal API performance?

The [M5 gate](../history/milestones-m0-m10.md#m5--publish-and-notify) adds:
- **Zero-reflection worker hosting in `LaraNet.Core`** ([Application.cs](../../src/LaraNet.Core/Hosting/Application.cs), [ServerBootstrap.cs](../../src/LaraNet.Core/Hosting/ServerBootstrap.cs)): `ApplicationBuilder.WithWorker<TWorker>()` registers standard `IHostedService` workers without adding new packages; `ServerBootstrap.RunAsync` starts Kestrel and then workers in registration order, and on shutdown (`SIGTERM`/`SIGINT`/token) stops Kestrel first and calls `StopAsync` on started workers in reverse order (with startup-failure rollback if a later worker fails to start).
- **Transactional outbox & shared worker in `PoC.Data`** ([PostNotificationEntity.cs](../../samples/Publishing/Publishing.Data/PostNotificationEntity.cs), [Notifications.cs](../../samples/Publishing/Publishing.Data/Notifications.cs), [PublicationNotificationWorker.cs](../../samples/Publishing/Publishing.Data/PublicationNotificationWorker.cs), [20261214000000_AddPostNotifications.cs](../../samples/Publishing/Publishing.Data/Migrations/20261214000000_AddPostNotifications.cs)):
  - `post_notifications` table with unique `event_id` (`Guid`), unique `(post_id, notification_type)`, `status` (`pending`, `processing`, `delivered`, `failed`), `attempt_count`, `max_attempts`, `next_attempt_at_utc`, `locked_until_utc`, `last_error`, `created_at_utc`, `delivered_at_utc`, `post_slug`, and `post_title`.
  - Both LaraNet ([DirectPublishingController.cs](../../samples/Publishing/Publishing.App/App/Http/Controllers/DirectPublishingController.cs), [HelperPublishingController.cs](../../samples/Publishing/Publishing.App/App/Http/Controllers/HelperPublishingController.cs)) and Minimal API ([PublishingEndpoints.cs](../../benchmarks/MinimalApi.Baseline/PublishingEndpoints.cs)) insert `PostEventEntity` and `PostNotificationEntity` in the same publish transaction (batched in one `SaveChangesAsync`, preserving 5 Npgsql commands/publish) and wake `NotificationWorkerSignal` only after `CommitAsync` succeeds.
  - `PublicationNotificationWorker` claims due or lease-expired rows via PostgreSQL `FOR UPDATE SKIP LOCKED`, dead-letters expired leases that already reached `max_attempts`, executes each notification in its own fresh `AsyncServiceScope`, fences all status updates with `(id, status = 'processing', attempt_count)`, and delivers to `INotificationReceiver` (`DeduplicatingNotificationReceiver` deduplicating visible effects by `EventId`).
- **Inspection endpoints** on both hosts: `GET /api/v1/notifications` (`?status=pending|processing|delivered|failed&limit=1..200`, ordered by `id DESC`), `GET /api/v1/notifications/{eventId}`, and `/_diagnostics/notifications`. Background polling is opt-in via `--enable-worker` / `LARANET_ENABLE_WORKER` so M0–M4 exact HTTP command-count suites remain unaffected.

### Pass criteria agreed before the run

- Rolled-back publishes never enqueue or notify; committed notifications survive worker restarts and expired leases; duplicate deliveries and failures after sending but before DB acknowledgement produce one visible effect per `EventId`; exhausted retries transition to `failed` and are inspectable over HTTP.
- Paired median throughput ≥ 90% of Minimal API, paired median P99 ≤ 1.10× Minimal API, DB allocation overhead ≤ 512 B/request and ≤ 10%, unchanged in-memory controls (`360 / 688 / 1,112 B/req`), zero unexpected errors, zero connection timeouts, 100% worker drain with zero duplicate visible effects, and `HasPendingModelChanges() == false`.

## Correctness, reliability tests, and independent review

- **Tests.** All 90 Release tests in `tests/LaraNet.Tests` (including 18 tests in [PublishNotifyM5Tests.cs](../../tests/LaraNet.Tests/PublishNotifyM5Tests.cs)) passed on three consecutive runs (zero failed, zero skipped).
  - Verified `HasPendingModelChanges() == false` and migration/index creation on a fresh schema.
  - Verified rollback on `AfterPostUpdated`, `AfterEventInserted`, and `AfterNotificationInserted` (both direct and helper modes): post remains `draft`, zero events, zero notifications, zero deliveries.
  - Verified per-notification isolated `AsyncServiceScope` creation and disposal.
  - Verified worker restart survival and expired-lease recovery via `FakeTimeProvider`.
  - Verified failure after send before DB acknowledgement (`BeforeAcknowledge` fault injector): attempt 1 delivers and fails ack, attempt 2 retries with the identical `EventId` and succeeds, and `DeduplicatingNotificationReceiver` records 2 raw deliveries and exactly 1 visible effect.
  - Verified exhausted retries dead-letter to `status = 'failed'` with `attempt_count == max_attempts`, a length-limited `last_error`, no further retries, and HTTP inspection via `GET /api/v1/notifications?status=failed` in the LaraNet test host.
  - Verified live Kestrel `Application.RunAsync` worker startup/shutdown ordering, pre-canceled token handling, and rollback cleanup when a second worker fails to start.
- **Independent adversarial review fixes (before benchmarking):**
  - Fixed a `NotificationWorkerSignal` race between `WaitAsync` timeout and concurrent `Notify()` that could throw `SemaphoreFullException`, and moved `workerSignal.Notify()` outside the publish transaction `try/catch` in `DirectPublishingController` and `MinimalApi.Baseline/PublishingEndpoints` so post-commit signaling can never trigger a rollback/500.
  - Added `DeadLetterExpiredSql` ahead of `ClaimDueSql` and restricted `ClaimDueSql` with `AND attempt_count < max_attempts` so a worker crash on the final attempt dead-letters cleanly instead of exceeding `max_attempts`.
  - Added `(status = 'processing' AND attempt_count = item.AttemptCount)` fencing to all `delivered`, `pending`, and `failed` updates so a stalled worker whose lease expired cannot overwrite a newer attempt or revert a delivered notification.
  - Sanitized `\0` and UTF-16 surrogate boundaries in `TruncateError`, enforced a DB command lower bound (`dbCmds >= count * CommandsPerRequest`) and in-window `UniqueEffects` logging in `LoadRunner`, and added 7 regression tests covering concurrent `FOR UPDATE SKIP LOCKED` workers (4 workers draining 24 items with 0 duplicates), final-attempt lease expiry, stale-lease fencing, signal timeout/notify races, startup failure cleanup, and non-shutdown receiver `OperationCanceledException` retries.
- **Preflight.** `--suite notify --validate-only --db-max-pool-size 1 --reverse-order` and `--suite inmemory --validate-only` passed on both hosts.

## Results by scenario

Ratios are `LaraNet / Minimal API` (medians and min–max ranges of paired runs). Allocation deltas are `LaraNet − Minimal API` in B/request; the last column shows separate absolute medians. 16-worker and 32-worker notify runs each use 4 balanced pairs (2 normal, 2 reversed). In-memory controls use 3 alternating pairs at 64 workers. No run was discarded.

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, LaraNet / Minimal |
|---:|---|---:|---:|---:|---:|
| 16 | M5 1 · Publish + outbox + worker (200) | 101.13% (100.53–101.72%) | 0.974× (0.931–1.018×) | +336.0 (+107 to +467) | 64,979.0 / 64,660.0 |
| 16 | M5 2 · Inspect delivered notifications (200) | 98.05% (93.83–106.74%) | 0.994× (0.964–1.052×) | +304.0 (+120 to +378) | 30,327.5 / 30,029.0 |
| 32 | M5 1 · Publish + outbox + worker (200) | 100.22% (95.60–103.96%) | 0.962× (0.925–1.200×) | +251.0 (−557 to +740) | 63,464.5 / 63,239.5 |
| 32 | M5 2 · Inspect delivered notifications (200) | 104.56% (102.90–107.18%) | 0.949× (0.738–1.007×) | +259.0 (+131 to +279) | 30,265.0 / 30,024.5 |
| 64 | Health (control) | 100.74% (98.45–103.57%) | 1.009× (0.952–1.051×) | −656.0 | 360.0 / 1,016.0 |
| 64 | User read (control) | 99.90% (99.11–102.75%) | 1.005× (0.991–1.047×) | −24.0 | 688.0 / 712.0 |
| 64 | User create (control) | 102.43% (102.10–103.23%) | 0.987× (0.969–0.991×) | −688.0 | 1,112.0 / 1,800.0 |

- **Worker drain & deduplication.** 100% of committed publishes drained to `delivered` with **0 duplicate visible effects** and **0 unexpected errors** across all 8 PostgreSQL runs (`55,304–59,984` drained per run on LaraNet; `54,601–61,398` on Minimal API; in-window `UniqueEffects` parity `8,816–8,944` vs `8,560–9,072` at 16w and `3,787–4,508` vs `3,799–4,080` at 32w).
- **Database & pool health.** Exact command parity (`5.17 / 5.17` cmds/req at 16w M5 1, `5.07 / 5.07` at 32w M5 1, `1.00 / 1.00` on M5 2), **0 connection timeouts** on all runs, and **0 pool waits** at 16w. At 32w M5 1 (32 HTTP workers + 1 background worker sharing 32 connections), both hosts showed symmetric contention (`21,699.5` vs `21,733.0` median waits, `0.057` vs `0.056 ms/req` queue time).
- **GC & allocations.** M5 1 recorded identical Gen2 counts (`1–2`/run at 16w, `1`/run at 32w; pause medians `112.36` vs `106.29 ms` at 16w and `100.09` vs `108.06 ms` at 32w) and M5 2 recorded `0 / 0` Gen2. Allocation deltas were `+251` to `+336 B/req` (`0.4–1.0%`), well within the ≤ 512 B/req gate. In-memory controls remained exact (`360`, `688`, `1,112 B/req`).

## Developer experience

- **Setup & concepts introduced:** `ApplicationBuilder.WithWorker<TWorker>()` reuses standard `Microsoft.Extensions.Hosting.IHostedService` / `BackgroundService` instead of inventing a proprietary worker runtime. The exact same `PublicationNotificationWorker` class runs unmodified in both `PoC.App` and `MinimalApi.Baseline`.
- **Comparison with Minimal API:** Registering a worker is one line on either host (`WithWorker<PublicationNotificationWorker>()` vs `AddHostedService<PublicationNotificationWorker>()`), and the transactional outbox lives in shared application/data code. Keeping LaraNet's contribution to thin `IHostedService` lifecycle integration avoids maintaining a custom queue or scheduler while letting developers reuse existing .NET worker tooling.
- **Example of a change that became harder:** Because LaraNet hosts Kestrel directly via `ServerBootstrap` rather than `IHost`, features that rely on `IHostApplicationLifetime` or `IHostEnvironment` (such as coordinating graceful drain hooks with third-party `IHostedService` packages) are not wired automatically and would need explicit adapters if adopted later.

## Environment, commands and evidence

Measured on 2026-12-14 on an Apple M1 Pro (10 cores, 16 GiB RAM), macOS 27.2.1 (`26B131`, arm64), .NET SDK `10.0.405`, runtime `10.0.16` (Server GC), Npgsql EF Core `10.0.4`, and PostgreSQL `17.12` on loopback. Source SHA-256 across 94 `.cs`/`.csproj` files (`src`, `tests`, `benchmarks`): `4aff062f04c2313b0d4e2daadd8ba49cb4f22288d11f9d0542cb3a20b760257f`.

```bash
dotnet build LaraNet.PoC.sln -c Release -m:1 --no-restore
for attempt in 1 2 3; do dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build; done

runner=(dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll
        src/PoC.App/bin/Release/net10.0/PoC.App.dll
        benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll)
db=(--connection-string 'Host=127.0.0.1;Port=5432;Database=laranet_test')

"${runner[@]}" --suite notify --validate-only --db-max-pool-size 1 --reverse-order "${db[@]}"
"${runner[@]}" --suite inmemory --validate-only

for run in 1 2 3 4; do
  order=(); [[ $run == 2 || $run == 4 ]] && order=(--reverse-order)
  "${runner[@]}" 16 3 8 --suite notify --db-max-pool-size 32 "${db[@]}" "${order[@]}"
done
for run in 1 2 3 4; do
  order=(); [[ $run == 2 || $run == 4 ]] && order=(--reverse-order)
  "${runner[@]}" 32 3 8 --suite notify --db-max-pool-size 32 "${db[@]}" "${order[@]}"
done
for run in 1 2 3; do
  order=(); [[ $run == 2 ]] && order=(--reverse-order)
  "${runner[@]}" 64 3 8 --suite inmemory "${order[@]}"
done
```

### Raw evidence

- 16 workers, pool 32 · [run 1](../evidence/m5/notify-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m5/notify-c16-pool32-run2-rev.txt) · [run 3](../evidence/m5/notify-c16-pool32-run3.txt) · [run 4 (reversed)](../evidence/m5/notify-c16-pool32-run4-rev.txt)
- 32 workers, pool 32 · [run 1](../evidence/m5/notify-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m5/notify-c32-pool32-run2-rev.txt) · [run 3](../evidence/m5/notify-c32-pool32-run3.txt) · [run 4 (reversed)](../evidence/m5/notify-c32-pool32-run4-rev.txt)
- 64 workers, in memory · [run 1](../evidence/m5/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m5/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m5/inmemory-c64-run3.txt)

## Decision — Continue to M6

**GO for the M6 packaging experiment.** Preserve the PostgreSQL outbox and the standard hosted worker. Check backlog growth and delivery latency under sustained traffic before a pilot.

## What would change the decision

- If real-world deployments require richer worker orchestration (multi-queue routing, distributed cron, `IHostApplicationLifetime` hooks, or OpenTelemetry host integration), evaluate M7's ASP.NET Core hosting adapter rather than reimplementing generic host infrastructure inside `ServerBootstrap`.
- If sustained 30-minute load (M7) shows outbox backlog growth, heap retention, or pool starvation when HTTP and worker traffic share a pool, separate the worker connection pool or move the worker to a dedicated process.

## Next smallest experiment

Proceed to [M6 (Build a second application from packages)](../history/milestones-m0-m10.md#m6--build-a-second-application-from-packages): pack `LaraNet.Core` and `LaraNet.Generators` locally and build a small issue tracker from a clean consumer following only the README, comparing setup effort and diagnostics against Minimal API.
