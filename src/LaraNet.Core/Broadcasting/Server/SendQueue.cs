using System.Threading.Tasks.Sources;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// A connection's send queue: many writers, one reader (the connection's writer loop). It replaces an unbounded
/// <see cref="System.Threading.Channels.Channel{T}"/>, which in .NET 10 allocates a waiter object (about 100 bytes)
/// every time the reader waits on an empty queue: once per delivery in a broadcast fan-out, where every event wakes
/// every subscriber's writer. Here the reader waits on one reusable <see cref="IValueTaskSource{TResult}"/>, so a
/// delivery allocates nothing, and an idle connection holds no queue storage at all (the ring is created on the
/// first frame and dropped again once it has been drained).
/// </summary>
/// <remarks>
/// <para>
/// Same contract as the channel it replaces: <see cref="TryWrite"/> fails once the queue is completed;
/// <see cref="WaitToReadAsync"/> returns true while frames are queued, and false once the queue is completed and
/// empty; only one reader may wait at a time. The waiting reader resumes on the thread pool, never inline in a
/// writer (the channel ran with <c>AllowSynchronousContinuations = false</c>): a broadcast never runs a subscriber's
/// socket write on its own thread.
/// </para>
/// <para>
/// There is no cancellation token: the connection completes the queue before it cancels its writer (Close and Abort
/// both do), and completing wakes the reader.
/// </para>
/// </remarks>
internal sealed class SendQueue : IValueTaskSource<bool>
{
    private const int InitialCapacity = 4;

    private readonly Lock _gate = new();
    private byte[]?[]? _ring;
    private int _head;
    private int _count;
    private bool _completed;
    private bool _waiting;
    private ManualResetValueTaskSourceCore<bool> _signal = new() { RunContinuationsAsynchronously = true };

    /// <summary>Frames waiting (for tests and diagnostics).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _count;
        }
    }

    /// <summary>Queues <paramref name="frame"/>; false once the queue is completed.</summary>
    public bool TryWrite(byte[] frame)
    {
        lock (_gate)
        {
            if (_completed)
                return false;
            var ring = _ring;
            if (ring is null)
                _ring = ring = new byte[]?[InitialCapacity];
            else if (_count == ring.Length)
                ring = Grow();
            ring[(_head + _count) % ring.Length] = frame;
            _count++;
            if (!_waiting)
                return true;
            _waiting = false;
        }
        _signal.SetResult(true);
        return true;
    }

    /// <summary>No more frames are accepted; the reader still gets the queued ones. False when already completed.</summary>
    public bool TryComplete()
    {
        lock (_gate)
        {
            if (_completed)
                return false;
            _completed = true;
            if (!_waiting)
                return true;
            _waiting = false;
        }
        _signal.SetResult(false);
        return true;
    }

    /// <summary>Takes the oldest frame, if any.</summary>
    public bool TryRead(out byte[] frame)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                frame = null!;
                return false;
            }
            var ring = _ring!;
            frame = ring[_head]!;
            ring[_head] = null;
            _count--;
            if (_count == 0)
            {
                _head = 0;
                // A drained queue gives its ring back unless it is the small one: a burst does not stay resident.
                if (ring.Length > InitialCapacity)
                    _ring = null;
            }
            else
                _head = (_head + 1) % ring.Length;
            return true;
        }
    }

    /// <summary>
    /// True as soon as a frame is queued; false once the queue is completed and empty. One reader at a time, and the
    /// returned task must be awaited before the next call.
    /// </summary>
    public ValueTask<bool> WaitToReadAsync()
    {
        lock (_gate)
        {
            if (_count > 0)
                return new ValueTask<bool>(true);
            if (_completed)
                return new ValueTask<bool>(false);
            _signal.Reset();
            _waiting = true;
            return new ValueTask<bool>(this, _signal.Version);
        }
    }

    private byte[]?[] Grow()
    {
        var old = _ring!;
        var ring = new byte[]?[old.Length * 2];
        for (var i = 0; i < _count; i++)
            ring[i] = old[(_head + i) % old.Length];
        _head = 0;
        _ring = ring;
        return ring;
    }

    bool IValueTaskSource<bool>.GetResult(short token) => _signal.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _signal.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _signal.OnCompleted(continuation, state, token, flags);
}
