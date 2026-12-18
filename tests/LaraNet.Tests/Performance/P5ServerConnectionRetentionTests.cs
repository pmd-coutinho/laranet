using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// P5 (M12 memory): managed bytes a settled <see cref="ServerConnection"/> keeps on its own, without Kestrel. Each
/// connection runs over a stream whose writes complete at once and whose reads wait, as an idle upgraded socket does,
/// and has sent one frame (Pusher's <c>connection_established</c>). Without Kestrel's share (about 10 KB per
/// connection, and what makes the end-to-end figure in <see cref="P4BroadcastFanOutAllocationTests"/> move by a few
/// hundred bytes between rounds), the connection's own state is measured to a few bytes.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P5ServerConnectionRetentionTests(ITestOutputHelper output)
{
    private const int Connections = 1000;
    private static readonly byte[] Frame = WebSocketProtocol.TextFrame("{\"event\":\"pusher:connection_established\"}");

    [ReleaseOnlyFact]
    public async Task Settled_Connection_Keeps_No_Send_Timer_Or_Task_Run_Wrapper()
    {
        var app = new BroadcastApplication { Id = "p5", Key = "p5-key", Secret = "p5-secret" };
        var options = new BroadcastServerOptions();
        options.Apps.Add(app);
        await using var server = new BroadcastServer(options);

        await RoundAsync(server, app, 100);
        var best = double.MaxValue;
        for (var round = 0; round < 3; round++)
            best = Math.Min(best, await RoundAsync(server, app, Connections));
        output.WriteLine($"retained: {best:F0} B per settled ServerConnection (best of 3 rounds)");
        // Before P5, 1,674-1,681 B: each connection also kept a linked CancellationTokenSource for the send timeout, with
        // its registration on the connection's token and a timer-queue entry, and Task.Run's wrapper around the writer
        // loop. 1,360-1,361 B after.
        Assert.True(best < 1_520, $"{best:F0} B per connection (bound 1,520)");
    }

    private static async Task<double> RoundAsync(BroadcastServer server, BroadcastApplication app, int count)
    {
        var streams = new IdleStream[count];
        var connections = new ServerConnection[count];
        var runs = new Task[count];
        var before = SettledHeap();
        for (var i = 0; i < count; i++)
        {
            streams[i] = new IdleStream();
            connections[i] = new ServerConnection(server, app, null, streams[i], streams[i].AbortTransport);
            connections[i].Send(Frame);
            runs[i] = connections[i].RunAsync();
        }
        var deadline = Environment.TickCount64 + 10_000;
        foreach (var stream in streams)
        {
            while (stream.Writes == 0 || !stream.Reading)
            {
                Assert.True(Environment.TickCount64 < deadline, "A connection did not start.");
                await Task.Delay(5);
            }
        }
        await Task.Delay(100);
        var after = SettledHeap();
        GC.KeepAlive(connections);

        foreach (var connection in connections)
            connection.Abort();
        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(10));
        return (after - before) / (double)count;
    }

    private static long SettledHeap()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>An idle upgraded socket: writes complete at once, a read waits until the transport is aborted.</summary>
    private sealed class IdleStream : Stream
    {
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;
        private volatile bool _reading;

        public int Writes => Volatile.Read(ref _writes);

        public bool Reading => _reading;

        public void AbortTransport() => _aborted.TrySetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writes);
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading = true;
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
