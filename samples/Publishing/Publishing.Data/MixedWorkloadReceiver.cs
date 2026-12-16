using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Publishing.Data;

/// <summary>Local M7 sink. Simulate transit, then persist an idempotent effect outside the outbox transaction.</summary>
public sealed class MixedWorkloadReceiver(NpgsqlDataSource data) : INotificationReceiver
{
    // The runner creates this table only in a fresh PostTestSchema.
    public const string CreateTable = """
        CREATE TABLE receiver_effects (
            event_id uuid PRIMARY KEY,
            post_id integer NOT NULL,
            slug text NOT NULL,
            title text NOT NULL,
            received_at timestamptz NOT NULL DEFAULT clock_timestamp()
        )
        """;

    public async ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
    {
        await Task.Delay(5, ct);
        await using var cmd = data.CreateCommand("""
            INSERT INTO receiver_effects (event_id, post_id, slug, title)
            VALUES ($1, $2, $3, $4) ON CONFLICT (event_id) DO NOTHING
            """);
        cmd.Parameters.AddWithValue(message.EventId);
        cmd.Parameters.AddWithValue(message.PostId);
        cmd.Parameters.AddWithValue(message.PostSlug);
        cmd.Parameters.AddWithValue(message.PostTitle);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public static class MixedWorkload
{
    public static void Configure(IServiceCollection services)
    {
        var mode = Environment.GetEnvironmentVariable("LARANET_MIXED_BENCHMARK");
        if (mode is not ("pair" or "soak"))
            return;

        services.Replace(ServiceDescriptor.Singleton<INotificationReceiver, MixedWorkloadReceiver>());
        if (mode == "soak")
            services.AddHostedService<HeapSampler>();
    }

    // Only the endurance run forces collections. There is no HTTP switch for triggering them.
    private sealed class HeapSampler : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(stoppingToken))
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        }
    }

    public static string GcSnapshot()
    {
        var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        return $$"""
            {"processId":{{Environment.ProcessId}},"isServerGC":{{(System.Runtime.GCSettings.IsServerGC ? "true" : "false")}},"totalAllocatedBytes":{{GC.GetTotalAllocatedBytes(true)}},"gen0":{{GC.CollectionCount(0)}},"gen1":{{GC.CollectionCount(1)}},"gen2":{{GC.CollectionCount(2)}},"pauseTicks":{{GC.GetTotalPauseDuration().Ticks}},"heapBytes":{{GC.GetTotalMemory(false)}},"fullGcIndex":{{full.Index}},"liveBytes":{{full.HeapSizeBytes - full.FragmentedBytes}},"threadCount":{{ThreadPool.ThreadCount}},"pendingWorkItems":{{ThreadPool.PendingWorkItemCount}}}
            """;
    }
}
