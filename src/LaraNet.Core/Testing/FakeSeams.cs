using LaraNet.Core.Queue;

namespace LaraNet.Core.Testing;

// M19 phase 2a: the seams LaraNet.Testing's Event, Queue and Bus fakes plug into. They are internal (LaraNet.Testing and
// LaraNet.Tests see them through InternalsVisibleTo), they hang off the application's own singletons (EventDispatcher
// and QueueManager), so a fake acts on one application only, and every read of them is guarded by TestingHooks.On,
// which is false outside tests and the constant false in trimmed and AOT output (ILLink.Substitutions.xml).

/// <summary>Laravel's <c>EventFake</c> as the event dispatcher sees it.</summary>
internal interface IEventFakeSeam
{
    /// <summary>
    /// True when the event is faked (Laravel's <c>shouldFakeEvent</c>): the dispatcher must not call any listener and
    /// records it with <see cref="Record"/>, at once or, for an after-commit event in a transaction, at the commit.
    /// <paramref name="eventType"/> is null for a string event.
    /// </summary>
    bool ShouldFake(Type? eventType, string name, object @event);

    /// <summary>Records a faked event.</summary>
    void Record(Type? eventType, string name, object @event, object?[] payload);

    /// <summary>True when an event of this type or name could be faked, so <c>HasListeners</c> answers true for it.</summary>
    bool MayFake(Type? eventType, string name);
}

/// <summary>Laravel's <c>QueueFake</c> as the queue manager sees it: it stands in for every connection.</summary>
internal interface IQueueFakeSeam
{
    /// <summary>The connection the queue manager hands out instead of <paramref name="name"/>.</summary>
    IQueue Connection(string name, QueueManager queues);
}

/// <summary>Which of the bus's methods a job went through (Laravel's <c>BusFake</c> keeps three lists).</summary>
internal enum BusFakeKind
{
    /// <summary><c>dispatch</c>, <c>dispatchNow</c> and <c>dispatchToQueue</c>: <c>$commands</c>.</summary>
    Dispatched,

    /// <summary><c>dispatchSync</c>: <c>$commandsSync</c>.</summary>
    Sync,

    /// <summary><c>dispatchAfterResponse</c>: <c>$commandsAfterResponse</c>.</summary>
    AfterResponse,
}

/// <summary>Laravel's <c>BusFake</c> as the bus sees it.</summary>
internal interface IBusFakeSeam
{
    /// <summary>True when the job is faked: the fake recorded it and the bus must not run or queue it.</summary>
    bool Record(BusFakeKind kind, Job job);

    /// <summary>Records a batch (every batch is faked, as in Laravel) and returns the stored fake batch.</summary>
    ValueTask<Batch> RecordBatchAsync(PendingBatch batch, CancellationToken ct);

    /// <summary><c>Bus::findBatch</c> under the fake: the batch from the fake's repository.</summary>
    ValueTask<Batch?> FindBatchAsync(string batchId, CancellationToken ct);
}
