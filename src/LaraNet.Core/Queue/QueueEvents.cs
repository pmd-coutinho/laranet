namespace LaraNet.Core.Queue.Events;

// Laravel's Illuminate\Queue\Events and Illuminate\Bus\Events, raised through LaraNet.Core.Events.IEventDispatcher.

/// <summary>A job is about to be pushed (<c>JobQueueing</c>).</summary>
public sealed record JobQueueing(string ConnectionName, string Queue, Job Job, string Payload, TimeSpan? Delay);

/// <summary>A job was pushed (<c>JobQueued</c>).</summary>
public sealed record JobQueued(string ConnectionName, string Queue, string? Id, Job Job, string Payload, TimeSpan? Delay);

/// <summary>The worker is about to reserve a job (<c>JobPopping</c>).</summary>
public sealed record JobPopping(string ConnectionName);

/// <summary>The worker reserved a job (<c>JobPopped</c>).</summary>
public sealed record JobPopped(string ConnectionName, QueuedJob Job);

/// <summary>A job is about to run (<c>JobProcessing</c>, <c>Queue::before</c>).</summary>
public sealed record JobProcessing(string ConnectionName, QueuedJob Job);

/// <summary>A job ran without an exception (<c>JobProcessed</c>, <c>Queue::after</c>).</summary>
public sealed record JobProcessed(string ConnectionName, QueuedJob Job);

/// <summary>A job attempt ended, with or without an exception (<c>JobAttempted</c>).</summary>
public sealed record JobAttempted(string ConnectionName, QueuedJob Job, bool ExceptionOccurred);

/// <summary>A job threw (<c>JobExceptionOccurred</c>, <c>Queue::exceptionOccurred</c>).</summary>
public sealed record JobExceptionOccurred(string ConnectionName, QueuedJob Job, Exception Exception);

/// <summary>A job failed for good (<c>JobFailed</c>, <c>Queue::failing</c>).</summary>
public sealed record JobFailed(string ConnectionName, QueuedJob Job, Exception Exception);

/// <summary>A job that threw was put back with a backoff (<c>JobReleasedAfterException</c>).</summary>
public sealed record JobReleasedAfterException(string ConnectionName, QueuedJob Job, int BackoffSeconds);

/// <summary>A job ran out of time (<c>JobTimedOut</c>).</summary>
public sealed record JobTimedOut(string ConnectionName, QueuedJob Job);

/// <summary>A failed job is being retried (<c>JobRetryRequested</c>).</summary>
public sealed record JobRetryRequested(FailedJobRecord Job);

/// <summary>The worker loop is about to look for a job (<c>Looping</c>, <c>Queue::looping</c>).</summary>
public sealed record Looping(string ConnectionName, string Queue);

/// <summary>A worker started (<c>WorkerStarting</c>).</summary>
public sealed record WorkerStarting(string ConnectionName, string Queue, WorkerOptions Options);

/// <summary>A worker is stopping (<c>WorkerStopping</c>, <c>Queue::stopping</c>).</summary>
public sealed record WorkerStopping(int Status, WorkerOptions Options, WorkerStopReason Reason);

/// <summary>A batch was dispatched (<c>BatchDispatched</c>).</summary>
public sealed record BatchDispatched(Batch Batch);

/// <summary>A queue grew past its threshold (<c>QueueBusy</c>, from <c>queue:monitor</c>).</summary>
public sealed record QueueBusy(string Connection, string Queue, long Size);
