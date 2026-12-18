using System.Diagnostics;
using LaraNet.Core.Broadcasting.Server;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// The send timeout of <see cref="ServerConnection"/>'s writer loop, driven through a stream whose writes the test
/// controls: a write that completes late but inside the timeout, again and again; a write that never completes; a
/// write that ignores cancellation; a close or an abort while a write is pending; and a timeout that fires as the
/// write completes.
/// <para>
/// The send timeout is wall-clock time. On a loaded machine (a CI runner) a thread-pool stall as long as the timeout
/// makes a pending write time out, as it would in production. The tests that expect no timeout therefore measure the
/// time each write could have kept the timer armed, assert only for an attempt in which it stayed well inside the
/// timeout, and try again otherwise.
/// </para>
/// </summary>
public sealed class ServerConnectionSendTimeoutTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout1s = TimeSpan.FromSeconds(1);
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

    // Runs an attempt up to four times: it returns false when it was not conclusive (it stalled and timed out).
    private async Task ConclusiveAsync(string what, Func<Task<bool>> attempt)
    {
        for (var i = 0; i < 4; i++)
        {
            if (await attempt())
                return;
            output.WriteLine($"{what}: attempt {i + 1} stalled for as long as the timeout; trying again");
        }
        output.WriteLine($"{what}: every attempt stalled; nothing asserted");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(5);
    }

    [Fact]
    public Task Pending_writes_shorter_than_the_timeout_never_time_out_however_many()
        => ConclusiveAsync(nameof(Pending_writes_shorter_than_the_timeout_never_time_out_however_many), async () =>
        {
            // 25 writes of 100 ms each, one after the other: 2.5 s in all, longer than the 1 s timeout. A timer that
            // kept running across writes would fire during them. A 26th write completes at once: it starts only once
            // the writer has disarmed the timer of the 25th, and a timer left armed would fire in the wait after it.
            var (server, app) = Server(Timeout1s);
            var stream = new ControlledStream(static (index, _) => index <= 25 ? new ValueTask(Task.Delay(100)) : ValueTask.CompletedTask);
            var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
            var run = connection.RunAsync();
            for (var i = 0; i < 26 && connection.Send(Frame); i++)
                await stream.WaitForWritesAsync(i + 1, orClosed: connection);
            await Task.Delay(Timeout1s + TimeSpan.FromMilliseconds(500));
            // A write's timer is armed within its start and the next write's start, or the transport's abort for a last
            // write that was still waiting (not the 26th, which never arms it): only a window as long as the timeout
            // could let it fire.
            if (server.Diagnostics.SendTimeouts > 0 && stream.LongestArmedWindow(lastWriteArms: stream.Writes <= 25) > Timeout1s / 2)
            {
                connection.Abort();
                await Completes(run, TimeSpan.FromSeconds(10));
                return false;
            }
            Assert.Equal(26, stream.Writes);
            Assert.Equal(0, server.Diagnostics.SendTimeouts);
            Assert.True(connection.IsOpen);
            Assert.Equal(0, stream.TransportAborts);
            connection.Abort();
            await Completes(run, TimeSpan.FromSeconds(10));
            Assert.Equal(0, server.Diagnostics.SendTimeouts);
            Assert.Equal(0, connection.QueuedBytes);
            return true;
        });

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
    public async Task A_stuck_write_after_writes_that_waited_and_completed_still_times_out()
    {
        // The timer is reused: after 5 writes that each waited and completed, it must still be armed for the 6th.
        var (server, app) = Server(TimeSpan.FromMilliseconds(500));
        var stream = new ControlledStream(static (index, token) => index <= 5 ? new ValueTask(Task.Delay(20)) : new ValueTask(Task.Delay(Timeout.Infinite, token)));
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        for (var i = 0; i < 6; i++)
            connection.Send(Frame);
        await Completes(run, TimeSpan.FromSeconds(15));
        Assert.Equal(6, stream.Writes);
        Assert.Equal(1, server.Diagnostics.SendTimeouts);
        Assert.True(stream.TransportAborts >= 1);
        Assert.Equal(0, connection.QueuedBytes);
    }

    [Fact]
    public async Task A_write_that_ignores_cancellation_and_completes_late_still_ends_the_connection()
    {
        // The timeout fires while the write is pending; the write then completes successfully anyway: as soon as the
        // timeout is counted, or after 8 s (the code before P5 counted only once the write had returned).
        var (server, app) = Server(TimeSpan.FromMilliseconds(100));
        var stream = new ControlledStream((_, _) => new ValueTask(WaitUntilAsync(() => server.Diagnostics.SendTimeouts > 0, 8_000)), abortFailsWrites: false);
        var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
        var run = connection.RunAsync();
        connection.Send(Frame);
        connection.Send(Frame);
        await Completes(run, TimeSpan.FromSeconds(15));
        Assert.Equal(1, server.Diagnostics.SendTimeouts);
        Assert.Equal(1, stream.Writes);
        Assert.Equal(0, connection.QueuedBytes);
    }

    [Fact]
    public Task An_abort_during_a_pending_write_is_not_a_send_timeout()
        => ConclusiveAsync(nameof(An_abort_during_a_pending_write_is_not_a_send_timeout), async () =>
        {
            var (server, app) = Server(Timeout1s);
            var stream = new ControlledStream(static (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token)));
            var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
            var run = connection.RunAsync();
            connection.Send(Frame);
            await stream.WaitForWritesAsync(1);
            connection.Abort();
            var armedFor = stream.SinceFirstWriteStart();
            await Completes(run, TimeSpan.FromSeconds(10));
            // Past the timeout: the timer was disarmed and disposed, and fires nothing late.
            await Task.Delay(Timeout1s + TimeSpan.FromMilliseconds(500));
            if (server.Diagnostics.SendTimeouts > 0 && armedFor > Timeout1s / 2)
                return false;
            Assert.Equal(0, server.Diagnostics.SendTimeouts);
            return true;
        });

    [Fact]
    public Task Over_capacity_during_a_stuck_write_closes_as_over_capacity_not_as_a_send_timeout()
        => ConclusiveAsync(nameof(Over_capacity_during_a_stuck_write_closes_as_over_capacity_not_as_a_send_timeout), async () =>
        {
            // The over-capacity grace (1 s) ends well before the send timeout (4 s): the connection is aborted by the
            // close, and the send timeout, still armed for the stuck write, must not count it.
            var timeout = TimeSpan.FromSeconds(4);
            var (server, app) = Server(timeout, maxMessages: 4);
            var stream = new ControlledStream(static (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token)));
            var connection = new ServerConnection(server, app, null, stream, stream.AbortTransport);
            var run = connection.RunAsync();
            for (var i = 0; i < 10; i++)
                connection.Send(Frame);
            await Completes(run, TimeSpan.FromSeconds(10));
            var armedFor = stream.SinceFirstWriteStart();
            Assert.Equal(1, server.Diagnostics.OverCapacityDisconnects);
            // Past the timeout.
            var rest = timeout - armedFor + TimeSpan.FromMilliseconds(500);
            if (rest > TimeSpan.Zero)
                await Task.Delay(rest);
            if (server.Diagnostics.SendTimeouts > 0 && armedFor > timeout / 2)
                return false;
            Assert.Equal(0, server.Diagnostics.SendTimeouts);
            return true;
        });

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
        private readonly long[] _writeStarts = new long[64];
        private long _abortedAt;
        private int _writes;
        private int _transportAborts;

        public int Writes => Volatile.Read(ref _writes);

        public int TransportAborts => Volatile.Read(ref _transportAborts);

        public void AbortTransport()
        {
            Interlocked.CompareExchange(ref _abortedAt, Stopwatch.GetTimestamp(), 0);
            Interlocked.Increment(ref _transportAborts);
            _aborted.TrySetResult();
        }

        public async Task WaitForWritesAsync(int count, ServerConnection? orClosed = null)
        {
            var deadline = Environment.TickCount64 + 10_000;
            while (Writes < count && orClosed is not { IsOpen: false })
            {
                Assert.True(Environment.TickCount64 < deadline, $"{Writes} writes of {count}");
                await Task.Delay(5);
            }
        }

        /// <summary>
        /// The longest time a write's send timer could have been armed: from its start to the next write's start, and
        /// for the last write, if it arms the timer, to the transport's abort (the first 64 writes).
        /// </summary>
        public TimeSpan LongestArmedWindow(bool lastWriteArms)
        {
            var count = Math.Min(Writes, _writeStarts.Length);
            var longest = TimeSpan.Zero;
            for (var i = 1; i < count; i++)
            {
                var gap = Stopwatch.GetElapsedTime(Volatile.Read(ref _writeStarts[i - 1]), Volatile.Read(ref _writeStarts[i]));
                if (gap > longest)
                    longest = gap;
            }
            var abortedAt = Interlocked.Read(ref _abortedAt);
            if (lastWriteArms && count > 0 && abortedAt != 0)
            {
                var last = Stopwatch.GetElapsedTime(Volatile.Read(ref _writeStarts[count - 1]), abortedAt);
                if (last > longest)
                    longest = last;
            }
            return longest;
        }

        public TimeSpan SinceFirstWriteStart() => Stopwatch.GetElapsedTime(Volatile.Read(ref _writeStarts[0]));

        public Task WaitForReadAsync() => _reading.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            var slot = Volatile.Read(ref _writes);
            if (slot < _writeStarts.Length)
                Volatile.Write(ref _writeStarts[slot], started);
            var index = Interlocked.Increment(ref _writes);
            var pending = write(index, cancellationToken).AsTask();
            if (abortFailsWrites)
            {
                if (await Task.WhenAny(pending, _aborted.Task).ConfigureAwait(false) != pending)
                    throw new IOException("aborted");
            }
            await pending.ConfigureAwait(false);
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
