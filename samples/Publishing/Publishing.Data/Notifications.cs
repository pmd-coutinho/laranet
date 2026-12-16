using System.Collections.Concurrent;

namespace Publishing.Data;

public sealed record PublicationNotificationMessage(
    Guid EventId,
    int PostId,
    string PostSlug,
    string PostTitle,
    string NotificationType,
    DateTimeOffset CreatedAtUtc,
    int Attempt);

public interface INotificationReceiver
{
    ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default);
}

public interface INotificationWorkerFailureInjector
{
    void BeforeAcknowledge(Guid eventId, int attempt);
}

public sealed class NoOpNotificationWorkerFailureInjector : INotificationWorkerFailureInjector
{
    public static readonly NoOpNotificationWorkerFailureInjector Instance = new();

    private NoOpNotificationWorkerFailureInjector() { }

    public void BeforeAcknowledge(Guid eventId, int attempt) { }
}

/// <summary>
/// Thread-safe receiver that records every raw delivery attempt by EventId
/// and deduplicates visible effects so at-least-once retries produce one effect per event.
/// </summary>
public sealed class DeduplicatingNotificationReceiver : INotificationReceiver
{
    private readonly ConcurrentDictionary<Guid, int> _deliveryCounts = new();
    private readonly ConcurrentDictionary<Guid, PublicationNotificationMessage> _effects = new();
    private long _rawDeliveryCount;
    private long _duplicateDeliveryCount;

    public long RawDeliveryCount => Volatile.Read(ref _rawDeliveryCount);
    public int UniqueEffectCount => _effects.Count;
    public long DuplicateDeliveryCount => Volatile.Read(ref _duplicateDeliveryCount);

    public IReadOnlyCollection<Guid> DeliveredEventIds => _effects.Keys.ToArray();
    public IReadOnlyList<PublicationNotificationMessage> Effects => _effects.Values.ToArray();

    public bool HasEffect(Guid eventId) => _effects.ContainsKey(eventId);

    public int GetDeliveryCount(Guid eventId)
        => _deliveryCounts.TryGetValue(eventId, out var count) ? count : 0;

    public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _rawDeliveryCount);
        _deliveryCounts.AddOrUpdate(message.EventId, 1, static (_, current) => current + 1);

        if (!_effects.TryAdd(message.EventId, message))
            Interlocked.Increment(ref _duplicateDeliveryCount);

        return ValueTask.CompletedTask;
    }

    public void Reset()
    {
        _deliveryCounts.Clear();
        _effects.Clear();
        Volatile.Write(ref _rawDeliveryCount, 0);
        Volatile.Write(ref _duplicateDeliveryCount, 0);
    }

    public NotificationDiagnosticsSnapshot Snapshot(bool workerEnabled)
        => new(
            WorkerEnabled: workerEnabled,
            RawDeliveries: RawDeliveryCount,
            UniqueEffects: UniqueEffectCount,
            DuplicateDeliveries: DuplicateDeliveryCount);
}

/// <summary>
/// Allocation-free coalescing signal used by publishers to wake the background notification worker immediately.
/// </summary>
public sealed class NotificationWorkerSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);
    private int _signaled;

    public void Notify()
    {
        if (Interlocked.Exchange(ref _signaled, 1) == 0)
        {
            try
            {
                _semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // Host is shutting down.
            }
            catch (SemaphoreFullException)
            {
                // A coalesced signal is already queued.
            }
        }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (await _semaphore.WaitAsync(timeout, ct).ConfigureAwait(false))
            Volatile.Write(ref _signaled, 0);
    }

    public void Dispose() => _semaphore.Dispose();
}

public sealed class NotificationWorkerOptions
{
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan BaseRetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    // A ceiling, not a minimum. Claim immediately even when only one item is
    // due. Reduce for slow receivers so the batch fits within the shared lease.
    public int BatchSize { get; set; } = 128;
}
