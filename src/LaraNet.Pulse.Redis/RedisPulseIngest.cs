using System.Text.Json;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace LaraNet.Pulse.Redis;

/// <summary>
/// Redis Streams ingest driver for <c>LaraNet.Pulse</c> (mirroring <c>Laravel\Pulse\Ingests\RedisIngest</c>).
/// Appends items via <c>XADD MAXLEN ~</c> and drains them into <see cref="IPulseStorage"/> via <c>pulse:work</c>.
/// </summary>
public sealed class RedisPulseIngest : IPulseIngest
{
    public const string DefaultStreamKey = "laravel:pulse:ingest";

    private readonly IConnectionMultiplexer _redis;
    private readonly string _streamKey;
    private readonly int _chunkSize;
    private readonly int _maxStreamLength;

    public RedisPulseIngest(
        IConnectionMultiplexer redis,
        string streamKey = DefaultStreamKey,
        int chunkSize = 1000,
        int maxStreamLength = 100_000)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _streamKey = string.IsNullOrWhiteSpace(streamKey) ? DefaultStreamKey : streamKey;
        _chunkSize = Math.Max(1, chunkSize);
        _maxStreamLength = Math.Max(100, maxStreamLength);
    }

    public async Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0)
            return;

        ct.ThrowIfCancellationRequested();
        var db = _redis.GetDatabase();

        if (items.Count == 1)
        {
            var wire = ToWire(items[0]);
            var utf8 = JsonSerializer.SerializeToUtf8Bytes(wire, PulseJsonContext.Default.PulseWireItem);
            await db.StreamAddAsync(
                _streamKey,
                "data",
                utf8,
                maxLength: _maxStreamLength,
                useApproximateMaxLength: true).ConfigureAwait(false);
            return;
        }

        // Pipeline each chunk in exact submission order using StackExchange.Redis IBatch
        // (preserving FIFO stream IDs, MAXLEN ~ trimming, and outage exception propagation).
        for (var offset = 0; offset < items.Count; offset += _chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(_chunkSize, items.Count - offset);
            var batch = db.CreateBatch();
            var tasks = new Task<RedisValue>[count];
            for (var i = 0; i < count; i++)
            {
                var wire = ToWire(items[offset + i]);
                var utf8 = JsonSerializer.SerializeToUtf8Bytes(wire, PulseJsonContext.Default.PulseWireItem);
                tasks[i] = batch.StreamAddAsync(
                    _streamKey,
                    "data",
                    utf8,
                    maxLength: _maxStreamLength,
                    useApproximateMaxLength: true);
            }
            batch.Execute();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    public Task TrimAsync(TimeSpan keep, CancellationToken ct = default)
    {
        // Stream length is bounded via MAXLEN ~ on XADD; storage trimming happens during pulse:work.
        return Task.CompletedTask;
    }

    public async Task<int> DigestAsync(IPulseStorage storage, CancellationToken ct = default)
    {
        var db = _redis.GetDatabase();
        var entries = await db.StreamRangeAsync(_streamKey, minId: "-", maxId: "+", count: _chunkSize).ConfigureAwait(false);
        if (entries.Length == 0)
            return 0;

        var items = new List<PulseItem>(entries.Length);
        var ids = new RedisValue[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            ids[i] = entries[i].Id;
            var raw = entries[i]["data"];
            if (raw.IsNullOrEmpty)
                continue;

            var wire = JsonSerializer.Deserialize(raw.ToString(), PulseJsonContext.Default.PulseWireItem);
            if (wire is not null)
                items.Add(FromWire(wire));
        }

        if (items.Count > 0)
            await storage.StoreAsync(items, ct).ConfigureAwait(false);

        await db.StreamDeleteAsync(_streamKey, ids).ConfigureAwait(false);
        return entries.Length;
    }

    private static PulseWireItem ToWire(PulseItem item) => item switch
    {
        PulseValue v => new PulseWireItem("value", v.Timestamp, v.Type, v.Key, null, v.Value, null, false),
        PulseEntry e => new PulseWireItem("entry", e.Timestamp, e.Type, e.Key, e.Value, null, [.. e.Aggregates], e.OnlyBuckets),
        _ => throw new InvalidOperationException($"Unsupported PulseItem: {item.GetType().Name}"),
    };

    private static PulseItem FromWire(PulseWireItem w)
    {
        if (string.Equals(w.Kind, "value", StringComparison.Ordinal))
        {
            return new PulseValue
            {
                Timestamp = w.Timestamp,
                Type = w.Type,
                Key = w.Key,
                Value = w.StringValue ?? string.Empty,
            };
        }

        return new PulseEntry
        {
            Timestamp = w.Timestamp,
            Type = w.Type,
            Key = w.Key,
            Value = w.NumericValue,
            OnlyBuckets = w.OnlyBuckets,
            Aggregates = w.Aggregates is { Length: > 0 } ? [.. w.Aggregates.Distinct(StringComparer.Ordinal)] : [],
        };
    }
}

public static class PulseRedisServiceCollectionExtensions
{
    /// <summary>Configures <c>LaraNet.Pulse</c> to ingest telemetry into Redis Streams (processed by <c>pulse:work</c>).</summary>
    public static IServiceCollection AddPulseRedisIngest(
        this IServiceCollection services,
        IConnectionMultiplexer? redis = null,
        string streamKey = RedisPulseIngest.DefaultStreamKey,
        int chunkSize = 1000,
        int maxStreamLength = 100_000)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (redis is not null)
            services.TryAddSingleton(redis);

        services.RemoveAll<IPulseIngest>();
        services.AddSingleton<IPulseIngest>(sp =>
            new RedisPulseIngest(
                redis ?? sp.GetRequiredService<IConnectionMultiplexer>(),
                streamKey,
                chunkSize,
                maxStreamLength));
        return services;
    }
}
