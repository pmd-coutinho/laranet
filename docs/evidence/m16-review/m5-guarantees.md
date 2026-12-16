# M5 guarantees on the M16 queue

**2026-12-15.** M16 moved M5's notification outbox onto the queue. The `post_notifications` row is still written by
the publish transaction. A `PostNotificationEntity` observer dispatches `DeliverPublicationNotification` in the same
transaction, and a queue worker delivers it. Review finding 9 found that the first port dropped some of M5's worker
tests and the job's stale-attempt fence. This file lists every test in
[`PublishNotifyM5Tests`](../../../tests/LaraNet.Tests/PublishNotifyM5Tests.cs) and the test that shows the same
guarantee on the queue.

In the tests, the queue's reservation (`retry_after`, 90 s) plays M5's lease. The job's attempt is the queue's
attempt count.

**The job's fence.** The job claims the row (`status = Processing`, `attempt_count = attempt`) only when the row:

- is not `Delivered`;
- and has `attempt_count <= attempt`, or is `Failed` (a retried dead letter).

Its delivered and failed writes then match only `attempt_count = attempt AND status = Processing`. A later attempt has
claimed the row with a higher count, so a slow attempt writes nothing
([`DeliverPublicationNotification`](../../../samples/Publishing/Publishing.App/App/Jobs/DeliverPublicationNotification.cs)). The queue
fences its own delete, release and failure on the reservation in the same way.

Test files: `PublishNotifyQueueM16Tests` (Q), `PublishNotifyM5PortM16Tests` (P), `ReviewWorkerM16Tests` (W), all in
`tests/LaraNet.Tests/Queue/`.

| M5 test | Guarantee | M16 test |
|---|---|---|
| `Publish_RollsBackNeverNotifies_AndCommitsPendingNotificationAtomically` | A rolled-back publish queues nothing; a committed one queues exactly one job, atomically with the row | Q `A_failed_publish_queues_nothing_and_a_committed_one_queues_exactly_one_job` (three fault points) |
| `Worker_CommittedNotificationsSurviveRestartAndExpiredLeaseRecovery` | Committed work survives a restart; a crashed worker's job is not taken before the lease expires, then is recovered and delivered once | Q `Committed_jobs_survive_a_restart`; P `M5_a_job_reserved_by_a_crashed_worker_is_not_taken_before_retry_after_and_is_recovered_after_it` |
| `Worker_StaleLeaseFencing_SlowAttemptDoesNotOverwriteDeliveredRow` | A slow attempt that fails after another attempt delivered leaves the row delivered | P `M5_a_slow_attempt_whose_reservation_was_taken_over_does_not_overwrite_the_row(lateFailure: True)` |
| `Worker_DoesNotOverwriteAReplacedLeaseWithTheSameAttemptNumber` | A replaced lease cannot be overwritten | P `M5_a_slow_attempt_whose_reservation_was_taken_over_does_not_overwrite_the_row` (both cases). The queue never gives two live runs the same attempt number, so the "same number" case becomes "a lower number" |
| `Worker_LeaseExpiryOnFinalAttempt_DeadLettersWithoutExtraDelivery` | A crash on the last attempt dead-letters after the lease without delivering again | P `M5_a_crash_on_the_final_attempt_dead_letters_after_retry_after_without_another_delivery` |
| `Worker_CancellationReturnsUnstartedFinalAttemptsToQueue` | A shutdown on the last attempt puts the work back instead of dead-lettering it | P `M5_a_shutdown_on_a_final_attempt_returns_the_job_to_the_queue_instead_of_dead_lettering_it`; W `Finding9_a_job_stopped_by_a_shutdown_on_its_last_try_goes_back_without_using_the_attempt` |
| `Worker_NonShutdownOperationCanceledExceptionFromReceiver_RetriesNormally` | A cancellation the worker did not cause is an ordinary, retried failure | P `M5_a_cancellation_the_worker_did_not_cause_is_retried_like_any_failure` |
| `Worker_ProcessesEachNotificationInOwnIsolatedAndDisposedScope` | Each delivery has its own DI scope, disposed afterwards | P `M5_each_job_runs_in_its_own_scope_which_is_disposed` |
| `Worker_FailureAfterSendBeforeAck_RetriesSameEventIdAndProducesOneVisibleEffect` | A failure after sending retries with the same event id and one visible effect | Q `A_failure_after_sending_before_acknowledging_retries_the_same_event_with_one_visible_effect` |
| `Worker_ExhaustedRetries_AreDeadLetteredAndInspectableOverHttp` | Exhausted retries are dead-lettered, inspectable over HTTP, and can be retried | Q `Exhausted_tries_dead_letter_the_notification_and_retry_brings_it_back` |
| `Worker_ConcurrentWorkers_ClaimWithSkipLockedAndDeliverWithoutDuplicates` | Concurrent workers deliver each notification once | Q `Concurrent_workers_deliver_each_notification_once` |
| `LiveKestrel_PublishAndBackgroundWorkerDeliverAndInspectEndToEnd` | End to end over real HTTP with a background worker | Q `Live_Kestrel_publish_is_delivered_by_the_in_process_queue_worker` (port 19320) |
| `Worker_ExpiredBatchDoesNotSendItemsAlreadyRecoveredByAnotherWorker` | An expired batch does not send items another worker recovered | Not ported as a batch: the queue reserves one job per pop, so there are no batches. The per-item guarantee is P's stale-attempt test |
| `Worker_MixedBatchOnlyAcknowledgesSuccessfulDeliveries` | In a batch, only successes are acknowledged | Not ported as a batch, for the same reason. Each job is deleted on its own success and released on its own failure: Q `A_failure_after_sending_...` and `Exhausted_tries_...` |
| `Publish_WaitsForEditingTransactionAndUsesCommittedContent` | Publishing waits for a concurrent edit and uses committed content | Unchanged publish code; the M5 test still runs against the M16 app |
| `DeduplicatingNotificationReceiver_*`, `ApplicationRunAsync_*`, `NotificationWorkerSignal_*`, `InMemoryHostDoesNotExposeNotificationEndpoints`, `MigrationHasNoPendingChangesAndCreatesPostNotificationsIndexes` | The receiver, M5's hosted-worker plumbing, routes and migration | Not queue guarantees; the M5 tests still run (M5's worker class stays for its baseline) |

Five of P's seven cases also passed with the review's other fixes reverted: the lease-expiry, final-attempt,
non-shutdown-cancellation and scope tests, and the late-success case of the stale-attempt theory. They are guarantees
the port had lost coverage for, not behaviour that was broken. The late-failure case and the shutdown case failed
without the fixes ([run without the fixes](without-fixes.txt)).
