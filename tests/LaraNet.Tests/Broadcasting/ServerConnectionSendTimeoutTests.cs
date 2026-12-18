using LaraNet.Core.Broadcasting.Server;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// The send timeout of <see cref="ServerConnection"/>'s writer loop, driven through a stream whose writes the test
/// controls: a write that completes late but inside the timeout, again and again; a write that never completes; a
/// write that ignores cancellation; a close or an abort while a write is pending; and a timeout that fires as the
/// write completes.
/// </summary>
public sealed class ServerConnectionSendTimeoutTests
{
    private static readonly byte[] Frame = WebSocketProtocol.TextFrame("{\"event\":\"x\"}");

    private static (BroadcastServer Server, BroadcastApplication App) Server(TimeSpan sendTimeout, int maxMessages = 1000)
    {
        var app = new BroadcastApplication
        {
            Id = TestBroadcastServer.AppId,
            Key = TestBroadcastServer.Key,
            Secret = TestBroadcastServer.Secret,
            SendTimeout = sendTimeout,
            MaxSendQueueMessages = maxMessages,
        };
        var options = new BroadcastServerOptions();
        options.Apps.Add(app);
        return (new BroadcastServer(options), app);
    }

    private static async Task Completes(Task task, TimeSpan within)
        => Assert.Same(task, await Task.WhenAny(task, Task.Delay(within)));

    private static async Task WaitUntilAsync(Func<bool> condition, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(5);
    }

    [Fact]
    public async Task Pending_writes_shorter_than_the_timeout_never_time_out_however_many()
    {
        // Each write waits 100 ms, far inside the 2.5 s timeout even on a busy machine; 35 of them, one after the other,
        // take 3.5 s in all, longer than the timeout. A timer that kept running across writes would fire during them,
        // and one left armed after the last write would fire during the wait that follows.
        var timeout = TimeSpan.FromMilliseconds(2500);
        var (server, app) = Server(timeout);
        var stream = new ControlledStream(static (_, _) => new ValueTask(Task.Delay(100)));
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        for (var i = 0; i < 35; i++)
        {
            Assert.True(connection.Send(Frame), $"closed before write {i + 1} (send timeouts: {server.Diagnostics.SendTimeouts})");
            await stream.WaitForWritesAsync(i + 1);
        }
        await stream.WaitForCompletedWritesAsync(35);
        await Task.Delay(timeout + TimeSpan.FromMilliseconds(500));
        Assert.Equal(0, server.Diagnostics.SendTimeouts);
        Assert.True(connection.IsOpen);
        Assert.Equal(0, stream.TransportAborts);
        connection.Abort();
        await Completes(run, TimeSpan.FromSeconds(5));
        Assert.Equal(0, server.Diagnostics.SendTimeouts);
        Assert.Equal(0, connection.QueuedBytes);
    }

    [Fact]
    public async Task A_write_that_never_completes_times_out_once_and_drops_the_transport()
    {
        var (server, app) = Server(TimeSpan.FromMilliseconds(100));
        var stream = new ControlledStream(static (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token)));
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        connection.Send(Frame);
        connection.Send(Frame);
        await Completes(run, TimeSpan.FromSeconds(5));
        Assert.Equal(1, server.Diagnostics.SendTimeouts);
        Assert.True(stream.TransportAborts >= 1);
        Assert.False(connection.IsOpen);
        Assert.Equal(0, connection.QueuedBytes);
    }

    [Fact]
    public async Task A_write_that_ignores_cancellation_and_completes_late_still_ends_the_connection()
    {
        // The timeout fires while the write is pending; the write then completes successfully anyway: as soon as the
        // timeout is counted, or after 3 s (the code before P5 counted only once the write had returned).
        var (server, app) = Server(TimeSpan.FromMilliseconds(100));
        var stream = new ControlledStream((_, _) => new ValueTask(WaitUntilAsync(() => server.Diagnostics.SendTimeouts > 0, 3_000)), abortFailsWrites: false);
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        connection.Send(Frame);
        connection.Send(Frame);
        await Completes(run, TimeSpan.FromSeconds(10));
        Assert.Equal(1, server.Diagnostics.SendTimeouts);
        Assert.Equal(1, stream.Writes);
        Assert.Equal(0, connection.QueuedBytes);
    }

    [Fact]
    public async Task An_abort_during_a_pending_write_is_not_a_send_timeout()
    {
        var (server, app) = Server(TimeSpan.FromSeconds(2));
        var stream = new ControlledStream(static (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token)));
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        connection.Send(Frame);
        await stream.WaitForWritesAsync(1);
        connection.Abort();
        await Completes(run, TimeSpan.FromSeconds(5));
        // Past the timeout: the timer was disarmed and disposed, and fires nothing late.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(0, server.Diagnostics.SendTimeouts);
    }

    [Fact]
    public async Task Over_capacity_during_a_stuck_write_closes_as_over_capacity_not_as_a_send_timeout()
    {
        // The over-capacity grace (1 s) ends well before the send timeout (4 s): the connection is aborted by the close,
        // and the send timeout, still armed for the stuck write, must not count it.
        var (server, app) = Server(TimeSpan.FromSeconds(4), maxMessages: 4);
        var stream = new ControlledStream(static (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token)));
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        for (var i = 0; i < 10; i++)
            connection.Send(Frame);
        await Completes(run, TimeSpan.FromSeconds(5));
        Assert.Equal(1, server.Diagnostics.OverCapacityDisconnects);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(0, server.Diagnostics.SendTimeouts);
    }

    [Fact]
    public async Task A_timeout_that_races_the_write_completing_ends_cleanly_every_time()
    {
        // Writes take about as long as the timeout: some time out, some do not. Either way the connection ends, the
        // queue is released, and a connection is counted at most once.
        var (server, app) = Server(TimeSpan.FromMilliseconds(15));
        var runs = new List<(ServerConnection Connection, Task Run)>();
        for (var i = 0; i < 200; i++)
        {
            var stream = new ControlledStream(static (_, _) => new ValueTask(Task.Delay(15)));
            var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
            runs.Add((connection, connection.RunAsync()));
            for (var f = 0; f < 3; f++)
                connection.Send(Frame);
        }
        await Task.Delay(500);
        foreach (var (connection, _) in runs)
            connection.Abort();
        foreach (var (connection, run) in runs)
        {
            await Completes(run, TimeSpan.FromSeconds(10));
            Assert.Equal(0, connection.QueuedBytes);
        }
        Assert.InRange(server.Diagnostics.SendTimeouts, 0, runs.Count);
    }

    [Fact]
    public async Task Starting_the_connection_does_not_wait_for_a_pending_first_write()
    {
        // The writer loop starts on the caller's thread: a first write that pends must not hold up RunAsync's caller.
        var (server, app) = Server(TimeSpan.FromSeconds(10));
        var stream = new ControlledStream(static (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token)));
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        connection.Send(Frame);
        var run = connection.RunAsync();
        Assert.False(run.IsCompleted);
        await stream.WaitForReadAsync();
        connection.Abort();
        await Completes(run, TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A duplex stream: reads wait until the transport is aborted (then end), and each write runs the test's function.
    /// Aborting the transport fails a pending write, as a dropped socket does, unless <c>abortFailsWrites</c> is false.
    /// </summary>
    private sealed class ControlledStream(Func<int, CancellationToken, ValueTask> write, bool abortFailsWrites = true) : Stream
    {
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;
        private int _completedWrites;
        private int _transportAborts;

        public int Writes => Volatile.Read(ref _writes);

        public int TransportAborts => Volatile.Read(ref _transportAborts);

        public void AbortTransport()
        {
            Interlocked.Increment(ref _transportAborts);
            _aborted.TrySetResult();
        }

        public async Task WaitForWritesAsync(int count)
        {
            var deadline = Environment.TickCount64 + 5_000;
            while (Writes < count)
            {
                Assert.True(Environment.TickCount64 < deadline, $"{Writes} writes of {count}");
                await Task.Delay(5);
            }
        }

        public async Task WaitForCompletedWritesAsync(int count)
        {
            var deadline = Environment.TickCount64 + 10_000;
            while (Volatile.Read(ref _completedWrites) < count)
            {
                Assert.True(Environment.TickCount64 < deadline, $"{Volatile.Read(ref _completedWrites)} writes completed of {count}");
                await Task.Delay(5);
            }
        }

        public Task WaitForReadAsync() => _reading.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref _writes);
            var pending = write(index, cancellationToken).AsTask();
            if (abortFailsWrites)
            {
                if (await Task.WhenAny(pending, _aborted.Task).ConfigureAwait(false) != pending)
                    throw new IOException("aborted");
            }
            await pending.ConfigureAwait(false);
            Interlocked.Increment(ref _completedWrites);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult();
            await _aborted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
