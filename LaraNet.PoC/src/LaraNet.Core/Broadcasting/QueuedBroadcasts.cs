using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Broadcasting;

/// <summary>
/// M16: Laravel's <c>BroadcastEvent</c> job on the durable queue. The channels, name and payload are worked out when
/// the event is queued (Laravel serializes the event and works them out when the job runs), so the event itself
/// need not be serializable; its <c>Failed</c> callback is therefore not called from the worker (the failure is in
/// failed_jobs and the log).
/// </summary>
public sealed class BroadcastEventJob : Job, IShouldQueue
{
    /// <summary>The event's class name, shown as the job's name.</summary>
    public string EventClass { get; set; } = string.Empty;

    public string EventName { get; set; } = string.Empty;

    public string[] Channels { get; set; } = [];

    /// <summary>The payload as JSON text.</summary>
    public string Payload { get; set; } = "{}";

    public string? Socket { get; set; }

    /// <summary>The connections; null for the default one.</summary>
    public string?[]? Connections { get; set; }

    public int BroadcastTries { get; set; } = 1;

    public int BroadcastBackoffSeconds { get; set; }

    public override int? Tries => BroadcastTries;

    public override int[]? Backoff => BroadcastBackoffSeconds > 0 ? [BroadcastBackoffSeconds] : null;

    public override string DisplayName => EventClass;

    /// <summary>Builds the job for <paramref name="event"/> (Laravel's <c>new BroadcastEvent(clone $event)</c>).</summary>
    public static BroadcastEventJob For(BroadcastManager manager, IShouldBroadcast @event, IReadOnlyList<string?>? connections)
    {
        var retry = @event as IBroadcastRetry;
        var job = new BroadcastEventJob
        {
            EventClass = @event.GetType().FullName ?? @event.GetType().Name,
            EventName = BroadcastManager.EventName(@event),
            Channels = [.. @event.BroadcastOn().Select(static c => c.Name)],
            Payload = manager.Payload(@event).ToJsonString(),
            Socket = (@event as IInteractsWithSockets)?.Socket,
            Connections = connections is null ? (@event.BroadcastConnections() is { } own ? [.. own] : null) : [.. connections],
            BroadcastTries = Math.Max(1, retry?.Tries ?? 1),
            BroadcastBackoffSeconds = (int)Math.Ceiling((retry?.Backoff ?? TimeSpan.Zero).TotalSeconds),
        };
        job.OnQueue(@event.BroadcastQueue);
        return job;
    }

    public async ValueTask HandleAsync(IBroadcastManager manager, CancellationToken ct)
    {
        if (Channels.Length == 0)
            return;
        var payload = JsonNode.Parse(Payload) as JsonObject ?? [];
        foreach (var connection in Connections ?? [null])
            await manager.Connection(connection).BroadcastAsync(Channels, EventName, (JsonObject)payload.DeepClone(), Socket, ct).ConfigureAwait(false);
    }

    internal static readonly QueueableDescriptor Descriptor = new(
        typeof(BroadcastEventJob),
        "LaraNet.Core.Broadcasting.BroadcastEventJob",
        QueueableKind.Job,
        write: static (w, o) =>
        {
            var job = (BroadcastEventJob)o;
            w.WriteString("eventClass", job.EventClass);
            w.WriteString("event", job.EventName);
            w.WriteStartArray("channels");
            foreach (var channel in job.Channels)
                w.WriteStringValue(channel);
            w.WriteEndArray();
            w.WritePropertyName("payload");
            w.WriteRawValue(job.Payload);
            QueueJson.WriteString(w, "socket", job.Socket);
            if (job.Connections is { } connections)
            {
                w.WriteStartArray("connections");
                foreach (var connection in connections)
                {
                    if (connection is null)
                        w.WriteNullValue();
                    else
                        w.WriteStringValue(connection);
                }
                w.WriteEndArray();
            }
            w.WriteNumber("tries", job.BroadcastTries);
            w.WriteNumber("backoff", job.BroadcastBackoffSeconds);
        },
        read: static (e, _) => new ValueTask<object>(new BroadcastEventJob
        {
            EventClass = QueueJson.ReadString(e, "eventClass") ?? string.Empty,
            EventName = QueueJson.ReadString(e, "event") ?? string.Empty,
            Channels = e.TryGetProperty("channels", out var channels) ? [.. channels.EnumerateArray().Select(static c => c.GetString()!)] : [],
            Payload = e.TryGetProperty("payload", out var payload) ? payload.GetRawText() : "{}",
            Socket = QueueJson.ReadString(e, "socket"),
            Connections = e.TryGetProperty("connections", out var connections) && connections.ValueKind == JsonValueKind.Array
                ? [.. connections.EnumerateArray().Select(static c => c.ValueKind == JsonValueKind.Null ? null : c.GetString())]
                : null,
            BroadcastTries = (int)QueueJson.ReadInt64(e, "tries"),
            BroadcastBackoffSeconds = (int)QueueJson.ReadInt64(e, "backoff"),
        }),
        handle: static (o, invocation) => ((BroadcastEventJob)o).HandleAsync(invocation.Service<IBroadcastManager>(), invocation.CancellationToken),
        failed: static (o, invocation) =>
        {
            var job = (BroadcastEventJob)o;
            invocation.OptionalService<ILoggerFactory>()?.CreateLogger("LaraNet.Broadcasting")
                .LogError(invocation.Exception, "Broadcast {Event} failed after its last try", job.EventName);
            return ValueTask.CompletedTask;
        });
}

/// <summary>
/// M16: queued broadcasts go to the queue (Laravel's <c>Broadcast::queue</c> pushing a <c>BroadcastEvent</c> job):
/// on the default queue connection, or the event's <c>BroadcastQueue</c> queue. Registered by
/// <c>services.AddQueue(...)</c>; durable on the database and redis connections, run at once on <c>sync</c>.
/// </summary>
public sealed class QueueBroadcastQueue(IServiceProvider services) : IBroadcastQueue
{
    public async ValueTask EnqueueAsync(QueuedBroadcast broadcast, CancellationToken cancellationToken = default)
    {
        var manager = services.GetRequiredService<BroadcastManager>();
        var job = BroadcastEventJob.For(manager, broadcast.Event, broadcast.Connections);
        if (broadcast.Queue is { } queue)
            job.OnQueue(queue);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IBus>().DispatchToQueueAsync(job, cancellationToken).ConfigureAwait(false);
    }
}
