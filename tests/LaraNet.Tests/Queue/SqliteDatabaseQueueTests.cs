using LaraNet.Core.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Queue;

public sealed class SqliteDatabaseQueueTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"laranet_q_{Guid.NewGuid():N}.sqlite");
    private readonly string _connStr;
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ServiceProvider _services;
    private readonly SqliteQueue _queue;
    private readonly SqliteFailedJobProvider _failed;

    public SqliteDatabaseQueueTests()
    {
        _connStr = $"Data Source={_dbPath}";
        var sc = new ServiceCollection();
        sc.AddSingleton<TimeProvider>(_clock);
        sc.AddQueue(q =>
        {
            q.AddSqliteDatabase("database", _ => new SqliteConnection(_connStr), o => o.RetryAfter = 30);
            q.UseSqliteFailedJobs(_ => new SqliteConnection(_connStr));
        });
        _services = sc.BuildServiceProvider();
        _queue = (SqliteQueue)_services.GetRequiredService<QueueManager>().Connection("database");
        _failed = (SqliteFailedJobProvider)_services.GetRequiredService<IFailedJobProvider>();
    }

    [Fact]
    public async Task Push_Pop_Delete_And_RetryAfter_Work_On_Sqlite()
    {
        await _queue.EnsureTableAsync();
        await _queue.PushRawAsync("{\"job\":\"A\"}", "default");
        await _queue.PushRawAsync("{\"job\":\"B\"}", "default", TimeSpan.FromSeconds(60));

        Assert.Equal(2, await _queue.SizeAsync("default"));
        Assert.Equal(1, await _queue.PendingSizeAsync("default"));
        Assert.Equal(1, await _queue.DelayedSizeAsync("default"));

        var job = await _queue.PopAsync("default");
        Assert.NotNull(job);
        Assert.Equal("{\"job\":\"A\"}", job!.RawBody);
        Assert.Equal(1, job.Attempts);
        Assert.Equal(1, await _queue.ReservedSizeAsync("default"));

        // Second pop sees nothing pending yet
        Assert.Null(await _queue.PopAsync("default"));

        // Advance past RetryAfter: reserved job becomes available again
        _clock.Advance(TimeSpan.FromSeconds(31));
        var retry = await _queue.PopAsync("default");
        Assert.NotNull(retry);
        Assert.Equal(2, retry!.Attempts);

        // Old reservation cannot delete new attempt
        await job.DeleteAsync();
        Assert.Equal(2, await _queue.SizeAsync("default"));

        // Current reservation deletes cleanly
        await retry.DeleteAsync();
        Assert.Equal(1, await _queue.SizeAsync("default"));

        // Delayed job becomes ready
        _clock.Advance(TimeSpan.FromSeconds(30));
        var delayed = await _queue.PopAsync("default");
        Assert.NotNull(delayed);
        Assert.Equal("{\"job\":\"B\"}", delayed!.RawBody);
        await delayed.ReleaseAsync(0);
        Assert.Equal(1, await _queue.PendingSizeAsync("default"));

        Assert.Equal(1, await _queue.ClearAsync("default"));
        Assert.Equal(0, await _queue.SizeAsync("default"));
    }

    [Fact]
    public async Task FailedJobs_Log_Find_All_Forget_Flush_Work_On_Sqlite()
    {
        await _failed.EnsureTableAsync();
        var id = await _failed.LogAsync("database", "default", "{\"uuid\":\"11111111-1111-1111-1111-111111111111\"}", new InvalidOperationException("boom"));
        Assert.Equal("11111111-1111-1111-1111-111111111111", id);

        var found = await _failed.FindAsync(id!);
        Assert.NotNull(found);
        Assert.Contains("boom", found!.Exception);
        Assert.Single(await _failed.AllAsync());

        Assert.True(await _failed.ForgetAsync(id!));
        Assert.Empty(await _failed.AllAsync());

        await _failed.LogAsync("database", "default", "{}", new Exception("old"));
        _clock.Advance(TimeSpan.FromHours(2));
        await _failed.LogAsync("database", "default", "{}", new Exception("new"));
        await _failed.FlushAsync(hours: 1);
        Assert.Single(await _failed.AllAsync());
        await _failed.FlushAsync();
        Assert.Empty(await _failed.AllAsync());
    }

    public ValueTask DisposeAsync()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal"); } catch { }
        try { if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm"); } catch { }
        return ValueTask.CompletedTask;
    }
}
