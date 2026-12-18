using LaraNet.Core.Logging;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// M25 round 3: an allocation bound must not depend on which test ran first. Any read of <c>Context.Current</c> turns
/// the kernel's per-request context on for the rest of the process, and leaves a context in the reading flow; the
/// allocation tests' <c>MeasurePerOp</c> isolates itself from both.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class AllocationOrderM25Tests(ITestOutputHelper output)
{
    [ReleaseOnlyFact]
    public async Task TheAuthAllocationBoundHoldsAfterAnotherTestReadTheContext()
    {
        _ = Context.Current;
        Assert.True(Context.Used);
        await new P4AuthTests(output).Token_and_Sanctum_guards_read_the_bearer_token_in_place();
    }

    [Fact]
    public void TheIsolationHidesTheFlagAndTheAmbientContextAndGivesThemBack()
    {
        var before = Context.Current;
        using (Context.IsolateForTests())
        {
            Assert.False(Context.Used);
            Assert.Null(Context.Peek);
        }
        Assert.Same(before, Context.Peek);
        Assert.True(Context.Used);
    }

    /// <summary>
    /// M25 round 4 (F5): once any code has read <c>Context.Current</c>, every request pays for a context of its own, not
    /// isolated here. Measured: about 528 B for a warm request of a minimal application before any read, about 816 B
    /// after (+288 B). The bound keeps that cost from growing unnoticed; the decision record and the logging guide
    /// state it.
    /// </summary>
    [ReleaseOnlyFact]
    public async Task AWarmRequestAfterAContextReadInAnotherFlowStaysNearTheMeasuredCost()
    {
        await using var app = LaraNet.Core.Hosting.Application.Configure()
            .WithRoutes(static r => r.Map(static router => router.Get("/ok",
                static (_, _) => ValueTask.FromResult(LaraNet.Core.Http.Response.Text("ok")))))
            .Build();

        static long PerRequest(LaraNet.Core.Hosting.Application app)
        {
            static void One(LaraNet.Core.Hosting.Application app)
            {
                var response = app.Kernel.HandleAsync(LaraNet.Core.Http.Request.Create("GET", "/ok"), CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(200, response.StatusCode);
            }
            for (var i = 0; i < 500; i++)
                One(app);
            var best = long.MaxValue;
            for (var round = 0; round < 5; round++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 2000; i++)
                    One(app);
                best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / 2000);
            }
            return best;
        }

        long baseline;
        using (Context.IsolateForTests())
            baseline = PerRequest(app);
        await Task.Run(static () => _ = Context.Current);
        Assert.True(Context.Used);
        var perRequest = PerRequest(app);
        // The absolute figures depend on the host (528 B and 816 B for this app in the review's run); the cost of the read is
        // what this pins: a context per request, +288 B measured. It must stay near that.
        output.WriteLine($"warm request: {baseline} B before any Context read, {perRequest} B after one in another flow (+{perRequest - baseline} B; 288 B measured)");
        Assert.InRange(perRequest - baseline, 150, 420);
    }
}
