using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests;

[Collection("PostgresM1")]
public sealed class PoolDiagnosticsTests
{
    private static ServiceProvider CreateProvider()
    {
        var connectionString = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";
        return new ServiceCollection()
            .AddPublishingData(connectionString, maxPoolSize: 1, timeoutSeconds: 5)
            .BuildServiceProvider();
    }

    [Fact]
    public async Task TracksOverlappingWaitsAndCancellationOnlyForTheOwningPool()
    {
        await using var provider = CreateProvider();
        await using var unrelated = CreateProvider();
        var tracker = provider.GetRequiredService<DbDiagnosticsTracker>();
        var other = unrelated.GetRequiredService<DbDiagnosticsTracker>();
        var pool = provider.GetRequiredService<NpgsqlDataSource>();

        await using var held = await pool.OpenConnectionAsync();
        using var cancel = new CancellationTokenSource();
        var first = pool.OpenConnectionAsync(cancel.Token);
        var second = pool.OpenConnectionAsync();
        try
        {
            Assert.Equal(2, tracker.Snapshot().PendingRequests);
            Assert.Equal(0, other.Snapshot().PendingRequests);
            await Task.Delay(30);
            var busy = tracker.Snapshot();
            Assert.Equal(2, busy.PoolWaits);
            Assert.True(busy.TotalPoolWaitDurationMs >= 40);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first);
            Assert.Equal(1, tracker.Snapshot().PendingRequests);
        }
        finally
        {
            cancel.Cancel();
            await held.CloseAsync();
            await using var acquired = await second;
        }

        var after = tracker.Snapshot();
        Assert.Equal(0, after.PendingRequests);
        Assert.Equal(2, after.PoolWaits);
        Assert.Equal(after.TotalPoolWaitDurationMs, tracker.Snapshot().TotalPoolWaitDurationMs);
        Assert.Equal(0, other.Snapshot().PoolWaits);
        Assert.Equal(1, after.IdleConnections);
    }

    [Fact]
    public async Task DisposingProviderClosesItsDataSource()
    {
        var provider = CreateProvider();
        var pool = provider.GetRequiredService<NpgsqlDataSource>();
        await provider.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await using var connection = await pool.OpenConnectionAsync();
        });
    }
}
