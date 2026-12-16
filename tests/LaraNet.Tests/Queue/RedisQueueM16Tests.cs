using System.Text.Json;
using LaraNet.Core.Queue;
using LaraNet.Queue.Redis;
using LaraNet.Tests.Cache;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>
/// M16: the redis driver against the laranet-redis container. Ports Laravel's QueueRedisQueueTest and
/// RedisQueueIntegrationTest: payload keys, delayed and reserved sorted sets, retry_after migration, release,
/// delete, clear and sizes. Each test uses its own key prefix in database 9.
/// </summary>
public sealed class RedisQueueM16Tests : IAsyncLifetime
{
    private const int Database = 9;
    private readonly string _prefix = "laranet_m16_" + Guid.NewGuid().ToString("N")[..8] + ":";
    private ConnectionMultiplexer _redis = null!;

    public async Task InitializeAsync() => _redis = await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration + ",allowAdmin=true,connectTimeout=2000");

    public async Task DisposeAsync()
    {
        var server = _redis.GetServer(_redis.GetEndPoints()[0]);
        var db = _redis.GetDatabase(Database);
        await foreach (var key in server.KeysAsync(Database, _prefix + "*"))
            await db.KeyDeleteAsync(key);
        await _redis.DisposeAsync();
    }

    private QueueHost Host(int? retryAfter = 90) => QueueHost.Create(null, configure: q =>
    {
        q.AddRedis("redis", _ => _redis, o =>
        {
            o.Database = Database;
            o.Prefix = _prefix;
            o.RetryAfter = retryAfter;
        });
        q.Default = "redis";
    });

    private IDatabase Db => _redis.GetDatabase(Database);

    [Fact]
    public async Task Push_adds_id_and_attempts_and_a_notification()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new RecordJob("r1"));
        var key = _prefix + "queues:default";
        Assert.Equal(1, await Db.ListLengthAsync(key));
        Assert.Equal(1, await Db.ListLengthAsync(key + ":notify"));
        var payload = (string)(await Db.ListGetByIndexAsync(key, 0))!;
        Assert.StartsWith("{\"id\":\"", payload);
        using var doc = JsonDocument.Parse(payload);
        Assert.Equal(32, doc.RootElement.GetProperty("id").GetString()!.Length);
        Assert.Equal(0, doc.RootElement.GetProperty("attempts").GetInt32());
        Assert.Equal(typeof(RecordJob).FullName, doc.RootElement.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Worker_runs_jobs_and_leaves_nothing_behind()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new RecordJob("a"));
        await host.Bus.Dispatch(new RecordJob("b"));
        await host.DrainAsync("redis");
        Assert.Equal(["a", "b"], host.Ledger.Entries);
        Assert.Equal(0, await host.Queue.Connection("redis").SizeAsync());
    }

    [Fact]
    public async Task Pop_moves_the_job_to_reserved_with_attempts_incremented_in_place()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new EverythingJob { Big = long.MaxValue, Huge = ulong.MaxValue, Ratio = 0.1 + 0.2, Tags = [] });
        var queue = host.Queue.Connection("redis");
        var job = (RedisQueuedJob)(await queue.PopAsync())!;
        Assert.Equal(1, job.Attempts);
        Assert.Equal(1, await queue.ReservedSizeAsync());
        Assert.Equal(0, await queue.PendingSizeAsync());
        Assert.Contains("\"attempts\":1", job.ReservedJob);
        // Only the attempt count changed: big numbers and empty arrays are untouched (cjson would rewrite them).
        Assert.Equal(job.RawBody.Replace("\"attempts\":0", "\"attempts\":1"), job.ReservedJob);
        Assert.Contains(long.MaxValue.ToString(), job.ReservedJob);
        Assert.Contains("18446744073709551615", job.ReservedJob);

        await job.DeleteAsync();
        Assert.Equal(0, await queue.SizeAsync());
    }

    [Fact]
    public async Task Release_puts_the_job_in_delayed_and_it_comes_back()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new RecordJob("rel"));
        var queue = host.Queue.Connection("redis");
        var job = (await queue.PopAsync())!;
        await job.ReleaseAsync(1);
        Assert.Equal(1, await queue.DelayedSizeAsync());
        Assert.Equal(0, await queue.ReservedSizeAsync());
        Assert.Null(await queue.PopAsync());
        await Task.Delay(2100);
        var again = (await queue.PopAsync())!;
        Assert.Equal(2, again.Attempts);
    }

    [Fact]
    public async Task Delayed_dispatch_waits()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new RecordJob("later")).Delay(1);
        var queue = host.Queue.Connection("redis");
        Assert.Equal(1, await queue.DelayedSizeAsync());
        Assert.Null(await queue.PopAsync());
        await Task.Delay(2100);
        Assert.NotNull(await queue.PopAsync());
    }

    [Fact]
    public async Task An_expired_reservation_is_handed_out_again_and_the_stale_delete_is_fenced()
    {
        await using var host = Host(retryAfter: 1);
        await host.Bus.Dispatch(new RecordJob("stale"));
        var queue = host.Queue.Connection("redis");
        var first = (await queue.PopAsync())!;
        Assert.Null(await queue.PopAsync());
        await Task.Delay(2100);
        var second = (await queue.PopAsync())!;
        Assert.Equal(2, second.Attempts);
        await first.DeleteAsync();
        Assert.Equal(1, await queue.ReservedSizeAsync());
        await second.DeleteAsync();
        Assert.Equal(0, await queue.SizeAsync());
    }

    [Fact]
    public async Task No_retry_after_never_hands_a_reservation_out_again()
    {
        await using var host = Host(retryAfter: null);
        await host.Bus.Dispatch(new RecordJob("held"));
        var queue = host.Queue.Connection("redis");
        Assert.NotNull(await queue.PopAsync());
        await Task.Delay(1100);
        Assert.Null(await queue.PopAsync());
        Assert.Equal(1, await queue.ReservedSizeAsync());
    }

    [Fact]
    public async Task Retries_and_failed_jobs_work_on_redis()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new FlakyJob("redis-flaky", succeedOn: 2) { TriesValue = 3 });
        await host.Bus.Dispatch(new FlakyJob("redis-poison", succeedOn: 99) { TriesValue = 2 });
        await host.DrainAsync("redis");
        Assert.Contains("redis-flaky:done", host.Ledger.Entries);
        Assert.Contains("redis-poison:failed:InvalidOperationException", host.Ledger.Entries);
        var failed = Assert.Single(await host.Failer.AllAsync());
        Assert.Equal("redis", failed.Connection);

        await FailedJobRetry.RetryAsync(host.Services, failed.Id);
        var queue = host.Queue.Connection("redis");
        var retried = (RedisQueuedJob)(await queue.PopAsync())!;
        // queue:retry resets the attempts.
        Assert.Equal(1, retried.Attempts);
    }

    [Fact]
    public async Task Clear_and_sizes()
    {
        await using var host = Host();
        await host.Bus.Dispatch(new RecordJob("x"));
        await host.Bus.Dispatch(new RecordJob("y")).Delay(60);
        var queue = host.Queue.Connection("redis");
        Assert.Equal(2, await queue.SizeAsync());
        Assert.Equal(1, await queue.PendingSizeAsync());
        Assert.Equal(1, await queue.DelayedSizeAsync());
        Assert.NotNull(await queue.CreationTimeOfOldestPendingJobAsync());
        Assert.Equal(2, await queue.ClearAsync());
        Assert.Equal(0, await queue.SizeAsync());
    }

    [Fact]
    public async Task Concurrent_workers_on_redis_never_run_a_job_twice()
    {
        await using var host = Host();
        for (var i = 0; i < 40; i++)
            await host.Bus.Dispatch(new RecordJob("r" + i));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => host.DrainAsync("redis"))));
        Assert.Equal(40, host.Ledger.Entries.Count);
        Assert.Equal(40, host.Ledger.Entries.Distinct().Count());
    }

    [Fact]
    public void Driver_keys_are_put_first_and_kept()
    {
        var withKeys = RedisQueue.WithDriverKeys("{\"uuid\":\"u\",\"attempts\":3,\"id\":\"abc\",\"data\":{\"n\":12345678901234567890}}", out var id);
        Assert.Equal("abc", id);
        Assert.Equal("{\"id\":\"abc\",\"attempts\":3,\"uuid\":\"u\",\"data\":{\"n\":12345678901234567890}}", withKeys);
        Assert.Same(withKeys, RedisQueue.WithDriverKeys(withKeys, out _));
    }
}
