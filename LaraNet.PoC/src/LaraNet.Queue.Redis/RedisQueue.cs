using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace LaraNet.Queue.Redis;

/// <summary>The <c>redis</c> connection's options (config/queue.php).</summary>
public sealed class RedisQueueOptions
{
    /// <summary>The default queue.</summary>
    public string Queue { get; set; } = "default";

    /// <summary>Seconds after which a reserved job is handed out again (<c>retry_after</c>); null never.</summary>
    public int? RetryAfter { get; set; } = 90;

    /// <summary>The Redis database number; -1 is the connection's default.</summary>
    public int Database { get; set; } = -1;

    /// <summary>The key prefix (Laravel's Redis connection <c>prefix</c>); the keys are <c>{prefix}queues:{queue}</c>.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>How many delayed or expired jobs one pop moves back to the queue (<c>migration_batch_size</c>); -1 is all.</summary>
    public int MigrationBatchSize { get; set; } = -1;

    public bool AfterCommit { get; set; }
}

/// <summary>
/// Laravel's <c>RedisQueue</c>: a list per queue (<c>queues:{name}</c>), a sorted set of delayed jobs
/// (<c>:delayed</c>) and one of reserved jobs scored by when their reservation expires (<c>:reserved</c>), moved with
/// Laravel's Lua scripts so each step is atomic. The payload carries <c>id</c> and <c>attempts</c>; popping
/// increments <c>attempts</c> in the reserved copy. Deleting, releasing and renewing act on that exact reserved copy
/// and only if it is still reserved, so a worker whose reservation expired and was handed out again (the new copy
/// has a higher attempt count) can neither delete the new reservation nor put a second copy of the job back.
/// Laravel's release script is not fenced (it adds the job back even when the reservation is gone); this one is.
/// </summary>
public sealed class RedisQueue : QueueBase
{
    // Laravel's LuaScripts::push/later/clear/size/migrateExpiredJobs, unchanged.
    private const string PushScript = """
        redis.call('rpush', KEYS[1], ARGV[1])
        redis.call('rpush', KEYS[2], 1)
        """;

    private const string LaterScript = "redis.call('zadd', KEYS[1], ARGV[1], ARGV[2])";

    // Laravel's LuaScripts::release, fenced: the job goes back only if this reservation was still there. Laravel's
    // version adds it back unconditionally, so a stale worker's release duplicates a job another worker holds.
    // ARGV[3] is what goes back: the reserved copy, or the copy as popped when the attempt does not count.
    private const string ReleaseScript = """
        if redis.call('zrem', KEYS[2], ARGV[1]) == 1 then
            redis.call('zadd', KEYS[1], ARGV[2], ARGV[3])
            return 1
        end
        return 0
        """;

    // Pushes the reservation's expiry back, only while this reservation is still there.
    private const string RenewScript = """
        if redis.call('zscore', KEYS[1], ARGV[1]) then
            redis.call('zadd', KEYS[1], 'XX', ARGV[2], ARGV[1])
            return 1
        end
        return 0
        """;

    private const string SizeScript = "return redis.call('llen', KEYS[1]) + redis.call('zcard', KEYS[2]) + redis.call('zcard', KEYS[3])";

    private const string ClearScript = """
        local size = redis.call('llen', KEYS[1]) + redis.call('zcard', KEYS[2]) + redis.call('zcard', KEYS[3])
        redis.call('del', KEYS[1], KEYS[2], KEYS[3], KEYS[4])
        return size
        """;

    private const string MigrateScript = """
        local val = redis.call('zrangebyscore', KEYS[1], '-inf', ARGV[1], 'limit', 0, ARGV[2])
        if(next(val) ~= nil) then
            redis.call('zremrangebyrank', KEYS[1], 0, #val - 1)
            for i = 1, #val, 100 do
                redis.call('rpush', KEYS[2], unpack(val, i, math.min(i+99, #val)))
                for j = i, math.min(i+99, #val) do
                    redis.call('rpush', KEYS[3], 1)
                end
            end
        end
        return val
        """;

    // Laravel's LuaScripts::pop, except that the attempt count is incremented in place instead of through a
    // cjson.decode/encode round trip, which would rewrite the job's JSON (numbers past 14 digits, empty arrays).
    // The payload always starts {"id":"...","attempts":N, so the first match is the driver's own key.
    private const string PopScript = """
        local job = redis.call('lpop', KEYS[1])
        local reserved = false
        if(job ~= false) then
            reserved = string.gsub(job, '"attempts":(%d+)', function(n) return '"attempts":' .. (tonumber(n) + 1) end, 1)
            redis.call('zadd', KEYS[2], ARGV[1], reserved)
            redis.call('lpop', KEYS[3])
        end
        return {job, reserved}
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisQueueOptions _options;

    public RedisQueue(IServiceProvider services, IConnectionMultiplexer redis, RedisQueueOptions? options = null, TimeProvider? time = null)
        : base(services, (options ?? new RedisQueueOptions()).Queue, (options ?? new RedisQueueOptions()).AfterCommit, time)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _options = options ?? new RedisQueueOptions();
    }

    public IDatabase Database => _redis.GetDatabase(_options.Database);

    public int? RetryAfter => _options.RetryAfter;

    /// <summary>The list key of <paramref name="queue"/> (<c>getQueue()</c>): <c>{prefix}queues:{queue}</c>.</summary>
    public string Key(string? queue) => _options.Prefix + "queues:" + GetQueue(queue);

    public override async ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default)
    {
        var key = Key(queue);
        return (long)await Database.ScriptEvaluateAsync(SizeScript, [key, key + ":delayed", key + ":reserved"]).ConfigureAwait(false);
    }

    public override async ValueTask<long> PendingSizeAsync(string? queue = null, CancellationToken ct = default)
        => await Database.ListLengthAsync(Key(queue)).ConfigureAwait(false);

    public override async ValueTask<long> DelayedSizeAsync(string? queue = null, CancellationToken ct = default)
        => await Database.SortedSetLengthAsync(Key(queue) + ":delayed").ConfigureAwait(false);

    public override async ValueTask<long> ReservedSizeAsync(string? queue = null, CancellationToken ct = default)
        => await Database.SortedSetLengthAsync(Key(queue) + ":reserved").ConfigureAwait(false);

    public override async ValueTask<long?> CreationTimeOfOldestPendingJobAsync(string? queue = null, CancellationToken ct = default)
    {
        var payload = await Database.ListGetByIndexAsync(Key(queue), 0).ConfigureAwait(false);
        if (payload.IsNullOrEmpty)
            return null;
        using var doc = JsonDocument.Parse((string)payload!);
        return QueueJson.ReadNullableInt64(doc.RootElement, "createdAt");
    }

    public override async ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default)
    {
        payload = WithDriverKeys(payload, out var id);
        var key = Key(queue);
        if (delay is { } d && d > TimeSpan.Zero)
            await Database.ScriptEvaluateAsync(LaterScript, [key + ":delayed"], [AvailableAt(d), payload]).ConfigureAwait(false);
        else
            await Database.ScriptEvaluateAsync(PushScript, [key, key + ":notify"], [payload]).ConfigureAwait(false);
        Services.GetService<QueueSignal>()?.Notify(ConnectionName, GetQueue(queue));
        return id;
    }

    /// <summary>
    /// Puts <c>id</c> and <c>attempts</c> first in the payload (Laravel's <c>createPayloadArray</c> adds them), keeping
    /// an existing id and attempt count. The rest of the payload is kept byte for byte.
    /// </summary>
    public static string WithDriverKeys(string payload, out string id)
    {
        if (payload.StartsWith("{\"id\":\"", StringComparison.Ordinal))
        {
            var end = payload.IndexOf('"', 7);
            if (end > 7 && payload.AsSpan(end).StartsWith("\",\"attempts\":"))
            {
                id = payload[7..end];
                return payload;
            }
        }
        var node = JsonNode.Parse(payload)!.AsObject();
        id = node["id"]?.GetValue<string>() is { Length: > 0 } existing ? existing : RandomId();
        var attempts = node["attempts"] is JsonValue v && v.TryGetValue<long>(out var a) ? a : 0;
        node.Remove("id");
        node.Remove("attempts");
        var rest = node.ToJsonString(new JsonSerializerOptions { Encoder = QueueJson.WriterOptions.Encoder, TypeInfoResolver = QueueJsonContext.Default });
        var head = "{\"id\":" + JsonSerializer.Serialize(id, QueueJsonContext.Default.String) + ",\"attempts\":" + attempts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return rest == "{}" ? head + "}" : head + "," + rest[1..];
    }

    /// <summary>Laravel's <c>Str::random(32)</c>.</summary>
    private static string RandomId()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return RandomNumberGenerator.GetString(alphabet, 32);
    }

    public override async ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default)
    {
        var name = GetQueue(queue);
        var key = Key(name);
        await MigrateAsync(key).ConfigureAwait(false);
        var result = (RedisResult[]?)await Database.ScriptEvaluateAsync(PopScript, [key, key + ":reserved", key + ":notify"],
            [AvailableAt(_options.RetryAfter is { } r ? TimeSpan.FromSeconds(r) : null)]).ConfigureAwait(false);
        if (result is not { Length: 2 } || result[1].IsNull || result[0].IsNull)
            return null;
        var job = (string)result[0]!;
        var reserved = (string)result[1]!;
        if (string.IsNullOrEmpty(reserved))
            return null;
        return new RedisQueuedJob(this, Services, job, reserved, ConnectionName, name);
    }

    private async ValueTask MigrateAsync(string key)
    {
        var now = CurrentTime();
        await Database.ScriptEvaluateAsync(MigrateScript, [key + ":delayed", key, key + ":notify"], [now, _options.MigrationBatchSize]).ConfigureAwait(false);
        if (_options.RetryAfter is not null)
            await Database.ScriptEvaluateAsync(MigrateScript, [key + ":reserved", key, key + ":notify"], [now, _options.MigrationBatchSize]).ConfigureAwait(false);
    }

    internal async ValueTask<bool> DeleteReservedAsync(string queue, string reserved)
        => await Database.SortedSetRemoveAsync(Key(queue) + ":reserved", reserved).ConfigureAwait(false);

    internal async ValueTask<bool> DeleteAndReleaseAsync(string queue, string reserved, string back, int delaySeconds)
    {
        var key = Key(queue);
        var released = (long)await Database.ScriptEvaluateAsync(ReleaseScript, [key + ":delayed", key + ":reserved"],
            [reserved, AvailableAt(TimeSpan.FromSeconds(delaySeconds)), back]).ConfigureAwait(false) == 1;
        if (released)
            Services.GetService<QueueSignal>()?.Notify(ConnectionName, GetQueue(queue));
        return released;
    }

    internal async ValueTask<bool> RenewReservationAsync(string queue, string reserved)
    {
        if (_options.RetryAfter is not { } retryAfter)
            return true;
        return (long)await Database.ScriptEvaluateAsync(RenewScript, [Key(queue) + ":reserved"],
            [reserved, AvailableAt(TimeSpan.FromSeconds(retryAfter))]).ConfigureAwait(false) == 1;
    }

    public override async ValueTask<long> ClearAsync(string? queue = null, CancellationToken ct = default)
    {
        var key = Key(queue);
        return (long)await Database.ScriptEvaluateAsync(ClearScript, [key, key + ":delayed", key + ":reserved", key + ":notify"]).ConfigureAwait(false);
    }
}

/// <summary>A job reserved from Redis (Laravel's <c>RedisJob</c>).</summary>
public sealed class RedisQueuedJob : QueuedJob
{
    private readonly RedisQueue _queue;
    private readonly string _job;
    private readonly int _attempts;

    internal RedisQueuedJob(RedisQueue queue, IServiceProvider services, string job, string reserved, string connectionName, string queueName)
        : base(services, connectionName, queueName)
    {
        _queue = queue;
        _job = job;
        ReservedJob = reserved;
        using var doc = JsonDocument.Parse(job);
        _attempts = (int)QueueJson.ReadInt64(doc.RootElement, "attempts") + 1;
        JobId = QueueJson.ReadString(doc.RootElement, "id") ?? string.Empty;
    }

    public override string JobId { get; }

    /// <summary>The payload as it was queued.</summary>
    public override string RawBody => _job;

    /// <summary>The payload as reserved (attempts incremented): what delete and release act on.</summary>
    public string ReservedJob { get; }

    public override int Attempts => _attempts;

    /// <inheritdoc/>
    public override int? ReservationLifetime => _queue.RetryAfter;

    protected override ValueTask<bool> DeleteReservedAsync() => _queue.DeleteReservedAsync(Queue, ReservedJob);

    /// <summary>
    /// Fenced release: a counted attempt puts the reserved copy back (its attempts already incremented); an
    /// uncounted one puts back the copy as popped.
    /// </summary>
    protected override ValueTask<bool> ReleaseReservedAsync(int delaySeconds, bool countAttempt)
        => _queue.DeleteAndReleaseAsync(Queue, ReservedJob, countAttempt ? ReservedJob : _job, delaySeconds);

    public override ValueTask<bool> RenewReservationAsync() => _queue.RenewReservationAsync(Queue, ReservedJob);
}

public static class RedisQueueOptionsExtensions
{
    /// <summary>Adds a <c>redis</c> connection (config/queue.php's <c>redis</c> driver).</summary>
    public static QueueOptions AddRedis(this QueueOptions options, string name, Func<IServiceProvider, IConnectionMultiplexer> redis, Action<RedisQueueOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var queueOptions = new RedisQueueOptions();
        configure?.Invoke(queueOptions);
        return options.Add(name, sp => new RedisQueue(sp, redis(sp), queueOptions));
    }
}
