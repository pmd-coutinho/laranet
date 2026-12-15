using System.Text.Json;
using LaraNet.Core.Queue;

namespace LaraNet.Core.Events;

/// <summary>
/// The job that runs a queued listener (Laravel's <c>CallQueuedListener</c>): it carries the listener's class name
/// and the event, serialized by the event's generated descriptor, and the listener's retry options. When it runs,
/// it creates the listener from the job's scope and calls its <c>Handle</c> method for the event.
/// </summary>
public sealed class CallQueuedListener : Job, IShouldQueue
{
    /// <summary>The listener's full class name.</summary>
    public string ListenerClass { get; set; } = string.Empty;

    /// <summary>The event.</summary>
    public object Event { get; set; } = null!;

    public int? ListenerTries { get; set; }

    public int? ListenerMaxExceptions { get; set; }

    public int? ListenerTimeout { get; set; }

    public bool ListenerFailOnTimeout { get; set; }

    public int[]? ListenerBackoff { get; set; }

    public DateTimeOffset? ListenerRetryUntil { get; set; }

    public override int? Tries => ListenerTries;

    public override int? MaxExceptions => ListenerMaxExceptions;

    public override int? Timeout => ListenerTimeout;

    public override bool FailOnTimeout => ListenerFailOnTimeout;

    public override int[]? Backoff => ListenerBackoff;

    public override DateTimeOffset? RetryUntil => ListenerRetryUntil;

    /// <summary>The listener's name (Laravel's <c>displayName()</c>).</summary>
    public override string DisplayName => ListenerClass;

    /// <summary>The listener's middleware for this event, when it declares any.</summary>
    public override IEnumerable<IJobMiddleware> Middleware()
    {
        if (CurrentJob?.Services is not { } services || QueueRegistry.Find(ListenerClass) is not { Create: { } create })
            return [];
        return create(services) is IQueuedListenerOptions options ? options.Middleware(Event) : [];
    }

    internal static readonly QueueableDescriptor Descriptor = new(
        typeof(CallQueuedListener),
        "LaraNet.Core.Events.CallQueuedListener",
        QueueableKind.Job,
        write: static (w, o) =>
        {
            var job = (CallQueuedListener)o;
            w.WriteString("class", job.ListenerClass);
            w.WriteString("method", "handle");
            w.WritePropertyName("data");
            QueueJson.WriteDescribedValue(w, job.Event);
            if (job.ListenerTries is { } tries) w.WriteNumber("tries", tries);
            if (job.ListenerMaxExceptions is { } max) w.WriteNumber("maxExceptions", max);
            if (job.ListenerTimeout is { } timeout) w.WriteNumber("timeout", timeout);
            if (job.ListenerFailOnTimeout) w.WriteBoolean("failOnTimeout", true);
            if (job.ListenerBackoff is { Length: > 0 } backoff)
            {
                w.WriteStartArray("backoff");
                foreach (var b in backoff)
                    w.WriteNumberValue(b);
                w.WriteEndArray();
            }
            if (job.ListenerRetryUntil is { } until) w.WriteNumber("retryUntil", until.ToUnixTimeSeconds());
        },
        read: static async (e, context) => new CallQueuedListener
        {
            ListenerClass = QueueJson.ReadString(e, "class") ?? string.Empty,
            Event = await QueueJson.ReadDescribedValueAsync(e.GetProperty("data"), context).ConfigureAwait(false),
            ListenerTries = (int?)QueueJson.ReadNullableInt64(e, "tries"),
            ListenerMaxExceptions = (int?)QueueJson.ReadNullableInt64(e, "maxExceptions"),
            ListenerTimeout = (int?)QueueJson.ReadNullableInt64(e, "timeout"),
            ListenerFailOnTimeout = QueueJson.ReadBoolean(e, "failOnTimeout"),
            ListenerBackoff = e.TryGetProperty("backoff", out var b) && b.ValueKind == JsonValueKind.Array ? [.. b.EnumerateArray().Select(static x => x.GetInt32())] : null,
            ListenerRetryUntil = QueueJson.ReadNullableInt64(e, "retryUntil") is { } r ? DateTimeOffset.FromUnixTimeSeconds(r) : null,
        },
        handle: static async (o, invocation) =>
        {
            var job = (CallQueuedListener)o;
            var descriptor = QueueRegistry.Get(job.ListenerClass);
            var listener = descriptor.Create!(invocation.Services);
            var handler = EventDispatcher.FindHandler(descriptor.Handlers, job.Event.GetType())
                ?? throw new InvalidOperationException($"{job.ListenerClass} has no Handle method for {job.Event.GetType()}.");
            await handler.Invoke(listener, job.Event, new QueueInvocation(invocation.Services, invocation.CancellationToken) { Event = job.Event, Job = invocation.Job }).ConfigureAwait(false);
        },
        failed: static async (o, invocation) =>
        {
            var job = (CallQueuedListener)o;
            var descriptor = QueueRegistry.Get(job.ListenerClass);
            var handler = EventDispatcher.FindHandler(descriptor.FailedHandlers, job.Event.GetType());
            if (handler is null)
                return;
            var listener = descriptor.Create!(invocation.Services);
            await handler.Invoke(listener, job.Event, new QueueInvocation(invocation.Services, invocation.CancellationToken) { Event = job.Event, Exception = invocation.Exception, Job = invocation.Job }).ConfigureAwait(false);
        });
}
