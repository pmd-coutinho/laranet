using LaraNet.Core.Configuration;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: reading configuration on the hot path allocates nothing.</summary>
public sealed class ConfigAllocationM22Tests
{
    private static long Measure(Action action)
    {
        const int count = 1000;
        // Warm up first: tiered compilation and the runtime's own first-call allocations differ between patch releases.
        for (var i = 0; i < count * 4; i++)
            action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
            action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void Typed_and_untyped_reads_do_not_allocate()
    {
        var config = new ConfigRepository(new Dictionary<string, object?>
        {
            ["app"] = new ConfigTree { ["name"] = "Shop", ["debug"] = true, ["timezone"] = "UTC" },
            ["queue"] = new ConfigTree { ["connections"] = new ConfigTree { ["redis"] = new ConfigTree { ["retry_after"] = 90, ["block_for"] = 1.5 } } },
        });
        var sink = 0L;

        Assert.Equal(0, Measure(() => sink += config.Get("app.name") is null ? 0 : 1));
        Assert.Equal(0, Measure(() => sink += config.Get("app.missing", "fallback") is null ? 0 : 1));
        Assert.Equal(0, Measure(() => sink += config.Has("queue.connections.redis") ? 1 : 0));
        Assert.Equal(0, Measure(() => sink += config.String("app.timezone").Length));
        Assert.Equal(0, Measure(() => sink += config.Boolean("app.debug") ? 1 : 0));
        Assert.Equal(0, Measure(() => sink += config.Integer("queue.connections.redis.retry_after")));
        Assert.Equal(0, Measure(() => sink += (long)config.Float("queue.connections.redis.block_for")));
        Assert.Equal(0, Measure(() => sink += config.Tree("queue.connections").Count));
        Assert.True(sink > 0);
    }
}
