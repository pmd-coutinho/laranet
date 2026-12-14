using System.Runtime;

namespace IssueTracker.Domain;

/// <summary>
/// Benchmark hook, not part of the contract. When <c>ISSUES_BENCH_DIAGNOSTICS=1</c>, each sample maps
/// <c>GET /_diagnostics/gc</c> so the load runner can read allocations and GC counts from the server process.
/// </summary>
public static class BenchmarkDiagnostics
{
    public const string Path = "/_diagnostics/gc";

    public static bool Enabled => Environment.GetEnvironmentVariable("ISSUES_BENCH_DIAGNOSTICS") == "1";

    public static string GcSnapshotJson() =>
        $"{{\"processId\":{Environment.ProcessId},\"isServerGC\":{(GCSettings.IsServerGC ? "true" : "false")}," +
        $"\"totalAllocatedBytes\":{GC.GetTotalAllocatedBytes(precise: true)},\"gen0\":{GC.CollectionCount(0)}," +
        $"\"gen1\":{GC.CollectionCount(1)},\"gen2\":{GC.CollectionCount(2)},\"pauseTicks\":{GC.GetTotalPauseDuration().Ticks}," +
        $"\"heapBytes\":{GC.GetTotalMemory(false)},\"threadCount\":{ThreadPool.ThreadCount},\"pendingWorkItems\":{ThreadPool.PendingWorkItemCount}}}";
}
