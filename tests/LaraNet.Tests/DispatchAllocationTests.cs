using LaraNet.Core.Events;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// Pulse's default Health tail (M28 Round 4) pointed at a fixed per-request allocation: every <c>Dispatch</c> allocated the
/// display class of a closure that only the after-commit branch uses. Dispatching an event to a synchronous listener must
/// allocate nothing beyond the event.
/// </summary>
public sealed class DispatchAllocationTests
{
    private sealed record Ping(int N);

    private sealed record AfterCommitPing(int N) : IShouldDispatchAfterCommit;

    [Fact]
    public void Dispatching_to_a_synchronous_listener_allocates_nothing_per_call()
    {
        var events = new EventDispatcher();
        var seen = 0;
        events.Listen<Ping>(_ => { seen++; });
        events.Listen<AfterCommitPing>(_ => { seen++; });
        var ping = new Ping(1);
        var afterCommit = new AfterCommitPing(1);

        for (var i = 0; i < 1000; i++)
        {
            events.Dispatch(ping);
            events.Dispatch(afterCommit);
        }

        const int calls = 10_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < calls; i++)
            events.Dispatch(ping);
        var plain = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < calls; i++)
            events.Dispatch(afterCommit);
        var outsideTransaction = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(2 * 1000 + 2 * calls, seen);
        Assert.True(plain <= 1024, $"{plain} B for {calls} dispatches (was 56 B each).");
        Assert.True(outsideTransaction <= 1024, $"{outsideTransaction} B for {calls} after-commit dispatches.");
    }
}
