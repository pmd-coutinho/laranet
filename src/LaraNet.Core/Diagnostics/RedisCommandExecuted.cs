namespace LaraNet.Core.Diagnostics;

/// <summary>
/// Raised when a Redis command executes (Laravel's <c>Illuminate\Redis\Events\CommandExecuted</c>).
/// </summary>
public sealed record RedisCommandExecuted(string ConnectionName, string Command, TimeSpan Duration);

/// <summary>
/// Lightweight static observer hook for Redis commands. When no observer is subscribed,
/// <see cref="HasObservers"/> is <c>false</c> and Redis callers incur zero allocations.
/// </summary>
public static class RedisCommandObserver
{
    private static readonly Lock Gate = new();
    private static Action<RedisCommandExecuted>[] _observers = [];

    /// <summary>True when at least one observer is subscribed.</summary>
    public static bool HasObservers => Volatile.Read(ref _observers).Length > 0;

    /// <summary>Subscribes an observer and returns a handle that unsubscribes on dispose.</summary>
    public static IDisposable Subscribe(Action<RedisCommandExecuted> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (Gate)
            _observers = [.. _observers, observer];
        return new Subscription(observer);
    }

    /// <summary>Publishes a completed Redis command to all subscribed observers.</summary>
    public static void Record(string connectionName, string command, TimeSpan duration)
    {
        var snapshot = Volatile.Read(ref _observers);
        if (snapshot.Length == 0)
            return;

        var entry = new RedisCommandExecuted(connectionName, command, duration);
        foreach (var observer in snapshot)
        {
            try
            {
                observer(entry);
            }
            catch
            {
                // Observability must never break Redis operations.
            }
        }
    }

    private sealed class Subscription(Action<RedisCommandExecuted> observer) : IDisposable
    {
        private Action<RedisCommandExecuted>? _observer = observer;

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref _observer, null);
            if (target is null)
                return;
            lock (Gate)
            {
                var idx = Array.IndexOf(_observers, target);
                if (idx < 0)
                    return;
                var next = new Action<RedisCommandExecuted>[_observers.Length - 1];
                if (idx > 0)
                    Array.Copy(_observers, 0, next, 0, idx);
                if (idx < _observers.Length - 1)
                    Array.Copy(_observers, idx + 1, next, idx, _observers.Length - idx - 1);
                _observers = next;
            }
        }
    }
}
