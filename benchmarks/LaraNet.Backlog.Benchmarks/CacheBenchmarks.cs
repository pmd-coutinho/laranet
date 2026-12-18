using Community.Microsoft.Extensions.Caching.PostgreSql;
using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

namespace Backlog.M13;

public sealed record BenchPost(int Id, string Slug, string Title, string Author);

[JsonSerializable(typeof(BenchPost))]
public sealed partial class BenchCacheJson : JsonSerializerContext;

/// <summary>Source-generated JSON for HybridCache too, so every implementation serializes the same way.</summary>
public sealed class StjHybridSerializer : IHybridCacheSerializer<BenchPost>
{
    public BenchPost Deserialize(System.Buffers.ReadOnlySequence<byte> source)
    {
        var reader = new Utf8JsonReader(source);
        return JsonSerializer.Deserialize(ref reader, BenchCacheJson.Default.BenchPost)!;
    }

    public void Serialize(BenchPost value, System.Buffers.IBufferWriter<byte> target)
    {
        using var writer = new Utf8JsonWriter(target);
        JsonSerializer.Serialize(writer, value, BenchCacheJson.Default.BenchPost);
    }
}

/// <summary>
/// M13: <c>get</c>, <c>put</c> and <c>remember</c> on one store, three ways: LaraNet's <c>CacheRepository</c>, the
/// store's <c>IDistributedCache</c> (the caller serializes, with the same source-generated JSON), and
/// <c>HybridCache</c> with that <c>IDistributedCache</c> as its L2. HybridCache serves hits from its in-process L1;
/// the <c>HybridL2</c> rows disable L1 (<c>HybridCacheEntryFlags.DisableLocalCache</c>), so every call goes to the
/// store like LaraNet's. A hit of <c>remember</c> is a read, so for the others it is the same call as <c>get</c>; the
/// miss rows (forget, then remember) show the write path. No event dispatcher is registered, like HybridCache.
/// </summary>
[MemoryDiagnoser]
public abstract class CacheBenchmarksBase
{
    private static readonly BenchPost Value = new(42, "hello-world", "Hello world, a cached post", "Ada Lovelace");
    private static readonly HybridCacheEntryOptions L2Only = new() { Flags = HybridCacheEntryFlags.DisableLocalCache, Expiration = TimeSpan.FromMinutes(10) };
    private static readonly HybridCacheEntryOptions Default = new() { Expiration = TimeSpan.FromMinutes(10) };
    private static readonly DistributedCacheEntryOptions DistributedTtl = new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) };

    private ServiceProvider _services = null!;
    protected CacheRepository LaraNet = null!;
    protected IDistributedCache? Distributed;
    protected HybridCache? Hybrid;
    private readonly string _hitKey = Bench.Prefix + "hit:" + Guid.NewGuid().ToString("N");
    private readonly string _putKey = Bench.Prefix + "put:" + Guid.NewGuid().ToString("N");
    private readonly string _missKey = Bench.Prefix + "miss:" + Guid.NewGuid().ToString("N");

    protected abstract void Configure(IServiceCollection services, CacheOptions cache);

    protected abstract string StoreName { get; }

    [GlobalSetup]
    public void Setup()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCache(cache =>
        {
            cache.Prefix = "";
            cache.AddJsonContext(BenchCacheJson.Default);
            Configure(services, cache);
        });
        if (services.Any(static d => d.ServiceType == typeof(IDistributedCache)))
            services.AddHybridCache().AddSerializer<BenchPost, StjHybridSerializer>();
        _services = services.BuildServiceProvider();
        LaraNet = _services.GetRequiredService<CacheManager>().Store(StoreName);
        Distributed = _services.GetService<IDistributedCache>();
        Hybrid = Distributed is null ? null : _services.GetRequiredService<HybridCache>();
        LaraNet.PutAsync(_hitKey, Value, 600).AsTask().GetAwaiter().GetResult();
        Distributed?.Set(_hitKey + ":d", JsonSerializer.SerializeToUtf8Bytes(Value, BenchCacheJson.Default.BenchPost), DistributedTtl);
        Hybrid?.SetAsync(_hitKey + ":h", Value, Default).AsTask().GetAwaiter().GetResult();
        Hybrid?.SetAsync(_hitKey + ":h2", Value, L2Only).AsTask().GetAwaiter().GetResult();
        if (LaraNetGet().AsTask().Result != Value)
            throw new InvalidOperationException("LaraNet miss on the hit key.");
    }

    [GlobalCleanup]
    public void Cleanup() => _services.Dispose();

    [Benchmark] public ValueTask<BenchPost?> LaraNetGet() => LaraNet.GetAsync<BenchPost>(_hitKey);

    [Benchmark] public ValueTask<bool> LaraNetPut() => LaraNet.PutAsync(_putKey, Value, 600);

    [Benchmark] public ValueTask<BenchPost> LaraNetRememberHit() => LaraNet.RememberAsync(_hitKey, 600, static () => Value);

    [Benchmark]
    public async ValueTask<BenchPost> LaraNetRememberMiss()
    {
        await LaraNet.ForgetAsync(_missKey);
        return await LaraNet.RememberAsync(_missKey, 600, static () => Value);
    }

    [Benchmark]
    public async ValueTask<BenchPost?> DistributedGet()
    {
        var bytes = await Distributed!.GetAsync(_hitKey + ":d");
        return bytes is null ? null : JsonSerializer.Deserialize(bytes, BenchCacheJson.Default.BenchPost);
    }

    [Benchmark] public Task DistributedPut() => Distributed!.SetAsync(_putKey + ":d", JsonSerializer.SerializeToUtf8Bytes(Value, BenchCacheJson.Default.BenchPost), DistributedTtl);

    /// <summary>
    /// The reference for a LaraNet <c>remember</c> miss (owner's decision, 2026-12-18): forget first, as
    /// <see cref="LaraNetRememberMiss"/> does, then get, compute and await the set, as Laravel's <c>remember</c> does.
    /// </summary>
    [Benchmark]
    public async ValueTask<BenchPost> DistributedRememberMiss()
    {
        await Distributed!.RemoveAsync(_missKey + ":d");
        var bytes = await Distributed.GetAsync(_missKey + ":d");
        if (bytes is not null)
            return JsonSerializer.Deserialize(bytes, BenchCacheJson.Default.BenchPost)!;
        await Distributed.SetAsync(_missKey + ":d", JsonSerializer.SerializeToUtf8Bytes(Value, BenchCacheJson.Default.BenchPost), DistributedTtl);
        return Value;
    }

    [Benchmark] public ValueTask<BenchPost> HybridGet() => Hybrid!.GetOrCreateAsync(_hitKey + ":h", static _ => ValueTask.FromResult(Value), Default);

    [Benchmark] public ValueTask HybridPut() => Hybrid!.SetAsync(_putKey + ":h", Value, Default);

    [Benchmark]
    public async ValueTask<BenchPost> HybridRememberMiss()
    {
        await Hybrid!.RemoveAsync(_missKey + ":h");
        return await Hybrid.GetOrCreateAsync(_missKey + ":h", static _ => ValueTask.FromResult(Value), Default);
    }

    [Benchmark] public ValueTask<BenchPost> HybridL2Get() => Hybrid!.GetOrCreateAsync(_hitKey + ":h2", static _ => ValueTask.FromResult(Value), L2Only);

    [Benchmark] public ValueTask HybridL2Put() => Hybrid!.SetAsync(_putKey + ":h2", Value, L2Only);

    [Benchmark]
    public async ValueTask<BenchPost> HybridL2RememberMiss()
    {
        await Hybrid!.RemoveAsync(_missKey + ":h2");
        return await Hybrid.GetOrCreateAsync(_missKey + ":h2", static _ => ValueTask.FromResult(Value), L2Only);
    }
}

/// <summary>The array store against <c>MemoryDistributedCache</c> (both serialize; neither leaves the process).</summary>
public class CacheArrayBenchmarks : CacheBenchmarksBase
{
    protected override string StoreName => "array";

    protected override void Configure(IServiceCollection services, CacheOptions cache)
    {
        cache.AddArray();
        services.AddDistributedMemoryCache();
    }
}

/// <summary>The redis store against <c>RedisCache</c> on the same server and database.</summary>
public class CacheRedisBenchmarks : CacheBenchmarksBase
{
    protected override string StoreName => "redis";

    protected override void Configure(IServiceCollection services, CacheOptions cache)
    {
        var mux = ConnectionMultiplexer.Connect(Bench.Redis);
        services.AddSingleton<IConnectionMultiplexer>(mux);
        cache.AddRedis("redis", database: Bench.RedisDatabase);
        services.AddStackExchangeRedisCache(o =>
        {
            o.ConnectionMultiplexerFactory = () => Task.FromResult<IConnectionMultiplexer>(mux);
            o.InstanceName = Bench.Prefix + "dc:";
        });
    }
}

/// <summary>The database store against the PostgreSQL <c>IDistributedCache</c> (Community.Microsoft.Extensions.Caching.PostgreSql) on the same database.</summary>
public class CacheDatabaseBenchmarks : CacheBenchmarksBase
{
    protected override string StoreName => "database";

    protected override void Configure(IServiceCollection services, CacheOptions cache)
    {
        var dataSource = NpgsqlDataSource.Create(Bench.Postgres);
        services.AddSingleton(dataSource);
        new DatabaseStore(dataSource).EnsureTablesAsync().GetAwaiter().GetResult();
        cache.AddDatabase("database", static sp => sp.GetRequiredService<NpgsqlDataSource>());
        services.AddDistributedPostgreSqlCache(o =>
        {
            o.ConnectionString = Bench.Postgres;
            o.SchemaName = "public";
            o.TableName = "bench_distributed_cache";
            o.CreateInfrastructure = true;
        });
    }
}

/// <summary>The file store alone: .NET has no file <c>IDistributedCache</c>.</summary>
public class CacheFileBenchmarks : CacheBenchmarksBase
{
    protected override string StoreName => "file";

    protected override void Configure(IServiceCollection services, CacheOptions cache)
        => cache.AddFile("file", Path.Combine(Path.GetTempPath(), "laranet-bench-backlog-cache"));
}
