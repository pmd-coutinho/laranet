using System.Text;
using LaraNet.Core.Broadcasting.Server;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// The send queue has one reader, the writer loop. A slow-consumer close used to drain the queue from the broadcasting
/// thread while the writer loop was reading it: two consumers on a single-reader channel, which handed both the same
/// slot or a cleared (null) one, so <c>Send</c> threw a <see cref="NullReferenceException"/> and frames were lost,
/// repeated or reordered.
/// </summary>
public sealed class SendQueueRaceM12Tests
{
    private const int QueueBound = 4000;
    private const int Rounds = 300;

    [Fact]
    public async Task Overflowing_the_queue_while_the_writer_drains_it_drops_the_queue_once_and_in_order()
    {
        var app = new BroadcastApplication
        {
            Id = TestBroadcastServer.AppId,
            Key = TestBroadcastServer.Key,
            Secret = TestBroadcastServer.Secret,
            MaxSendQueueMessages = QueueBound,
            MaxSendQueueBytes = int.MaxValue,
        };
        var options = new BroadcastServerOptions();
        options.Apps.Add(app);
        await using var server = new BroadcastServer(options);
        var frames = Enumerable.Range(0, 1 << 16).Select(i => WebSocketProtocol.TextFrame(i.ToString())).ToArray();
        var expectedError = BroadcastServer.ErrorMessage(4100, "Over capacity");

        for (var round = 0; round < Rounds; round++)
        {
            var stream = new RecordingStream();
            var connection = new ServerConnection(server, app, null, stream, stream.Kill);

            // A full queue, then the writer starts draining it.
            var sent = 0;
            while (sent < QueueBound)
                Assert.True(connection.Send(frames[sent++]));
            var run = Task.Run(connection.RunAsync);

            // Once the writer is inside its drain loop, overflow the queue from this thread: the over-capacity close
            // happens while the writer is still reading thousands of queued frames. Each write costs a little more than
            // a Send (RecordingStream spins), so the queue overflows within a few frames, whatever the scheduling.
            while (stream.Writes < 10)
                Thread.SpinWait(20);
            Exception? thrown = null;
            try
            {
                while (sent < frames.Length && connection.Send(frames[sent]))
                    sent++;
            }
            catch (Exception error)
            {
                thrown = error;
            }
            Assert.Null(thrown);
            Assert.True(sent < frames.Length, $"round {round}: the queue never overflowed");
            Assert.True(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))) == run, $"round {round}: the connection did not finish");

            // On the wire: data frames in order, each once, then the 4100 error and the 4100 close, then nothing.
            var written = stream.Frames();
            Assert.True(written.Count >= 2, $"round {round}: {written.Count} frames written");
            var previous = -1;
            foreach (var frame in written.Take(written.Count - 2))
            {
                Assert.Equal(0x81, frame[0]);
                var index = int.Parse(Encoding.UTF8.GetString(frame, 2, frame[1]));
                Assert.True(index > previous && index < sent, $"round {round}: frame {index} after {previous} (sent {sent})");
                previous = index;
            }
            Assert.Equal(WebSocketProtocol.TextFrame(expectedError), written[^2]);
            Assert.Equal(WebSocketProtocol.CloseFrame(4100), written[^1]);
            Assert.Equal(0, connection.QueuedBytes);
        }
    }

    /// <summary>Records what the writer loop writes; reading ends once a close frame has been written.</summary>
    private sealed class RecordingStream : Stream
    {
        private readonly List<byte[]> _frames = [];
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public int Writes => Volatile.Read(ref _writes);

        public List<byte[]> Frames()
        {
            lock (_frames)
                return [.. _frames];
        }

        public void Kill() => _closed.TrySetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Thread.SpinWait(50);
            var frame = buffer.ToArray();
            lock (_frames)
                _frames.Add(frame);
            Interlocked.Increment(ref _writes);
            if (frame.Length > 0 && frame[0] == 0x88)
                _closed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _closed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
