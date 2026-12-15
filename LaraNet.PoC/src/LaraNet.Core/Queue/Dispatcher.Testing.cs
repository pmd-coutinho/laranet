using LaraNet.Core.Events;
using LaraNet.Core.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

// M19 phase 2a: the seam of LaraNet.Testing's Bus fake (Laravel's Bus::fake). Read only behind TestingHooks.On.
public sealed partial class Dispatcher
{
    /// <summary>The application's bus fake, or null. It hangs off the QueueManager singleton, since a bus is scoped.</summary>
    private IBusFakeSeam? BusFake => _services.GetService<QueueManager>()?.BusFake;

    private bool RecordedByFake(BusFakeKind kind, Job job) => BusFake is { } fake && fake.Record(kind, job);

    /// <summary>
    /// The jobs the framework queues for itself: a queued listener and a queued broadcast. Laravel pushes these onto the
    /// queue directly (<c>queueHandler</c>, <c>BroadcastManager::queue</c>), not through the bus, so <c>Bus::fake</c>
    /// never sees them and <c>Queue::fake</c> does. LaraNet queues them through the bus, so the bus fake lets them by.
    /// </summary>
    private static bool QueuedByFramework(Job job) => job is CallQueuedListener or Broadcasting.BroadcastEventJob;
}

public sealed partial class QueueManager
{
    private volatile IQueueFakeSeam? _queueFake;
    private volatile IBusFakeSeam? _busFake;

    /// <summary>The queue fake that stands in for this manager's connections, or null. Set by LaraNet.Testing.</summary>
    internal IQueueFakeSeam? QueueFake
    {
        get => _queueFake;
        set => _queueFake = value;
    }

    /// <summary>The bus fake of this application's buses, or null. Set by LaraNet.Testing.</summary>
    internal IBusFakeSeam? BusFake
    {
        get => _busFake;
        set => _busFake = value;
    }
}
