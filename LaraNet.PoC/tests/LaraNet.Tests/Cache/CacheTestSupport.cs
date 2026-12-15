using System.Text.Json.Serialization;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using Npgsql;
using PoC.Data;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.Cache;

/// <summary>
/// The test clock. A fake clock moves only when the test advances it. Redis expires keys on its own clock, so its
/// stores use a real clock that "advances" by waiting.
/// </summary>
public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now;

    private TestClock(bool real, DateTimeOffset start)
    {
        IsReal = real;
        _now = start;
    }

    public static TestClock Fake(DateTimeOffset? start = null) => new(false, start ?? new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

    public static TestClock Real() => new(true, default);

    public bool IsReal { get; }

    public override DateTimeOffset GetUtcNow() => IsReal ? base.GetUtcNow() : _now;

    /// <summary>Moves a fake clock, or waits a little longer than <paramref name="by"/> on a real one.</summary>
    public Task AdvanceAsync(TimeSpan by)
    {
        if (IsReal)
            return Task.Delay(by + TimeSpan.FromMilliseconds(150));
        _now += by;
        return Task.CompletedTask;
    }

    public Task AdvanceAsync(int seconds) => AdvanceAsync(TimeSpan.FromSeconds(seconds));
}

public sealed record CachedPost(string Slug, string Title, int Views, string[] Tags);

[JsonSerializable(typeof(CachedPost))]
[JsonSerializable(typeof(List<CachedPost>))]
public sealed partial class CacheTestJsonContext : JsonSerializerContext;

/// <summary>A PostgreSQL schema with the cache tables, and a Redis connection, shared by one test class.</summary>
public sealed class CacheStoreFixture : IAsyncLifetime
{
    public static string PostgresConnectionString =>
        Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";

    /// <summary>The <c>laranet-redis</c> container. Tests use their own database numbers.</summary>
    public static string RedisConfiguration =>
        Environment.GetEnvironmentVariable("LARANET_TEST_REDIS") ?? "127.0.0.1:6379";

    private PostTestSchema? _schema;
    private NpgsqlDataSource? _dataSource;
    private ConnectionMultiplexer? _redis;

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Not initialized.");

    /// <summary>The command that starts the Redis the tests expect (README, Build &amp; Test).</summary>
    public const string RedisDockerCommand = "docker run -d --name laranet-redis -p 127.0.0.1:6379:6379 redis:7";

    private static readonly Lazy<ConnectionMultiplexer> SharedRedis = new(ConnectRedis);

    /// <summary>
    /// One connection for every test class. If Redis is not reachable, the first use fails within seconds and every
    /// later use rethrows the same error at once, naming the command that starts the container.
    /// </summary>
    public ConnectionMultiplexer Redis => _redis ??= SharedRedis.Value;

    private static ConnectionMultiplexer ConnectRedis()
    {
        try
        {
            return ConnectionMultiplexer.Connect(RedisConfiguration + ",allowAdmin=true,connectTimeout=2000,connectRetry=1");
        }
        catch (RedisConnectionException e)
        {
            throw new InvalidOperationException(
                $"The cache tests need Redis at {RedisConfiguration} (LARANET_TEST_REDIS), and it is not reachable. Start it with: {RedisDockerCommand}", e);
        }
    }

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(PostgresConnectionString);
        _dataSource = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(_schema.ConnectionString) { Pooling = true }.ConnectionString).Build();
        await new DatabaseStore(_dataSource).EnsureTablesAsync();
    }

    public async Task DisposeAsync()
    {
        // The Redis connection is shared by every test class and closes with the test process.
        if (_dataSource is not null)
            await _dataSource.DisposeAsync();
        if (_schema is not null)
            await _schema.DisposeAsync();
    }
}

/// <summary>One store under test: its clock, the raw store, and a repository over it with events and refreshes.</summary>
public sealed class StoreUnderTest : IAsyncDisposable
{
    private readonly Action? _dispose;

    private StoreUnderTest(string kind, TestClock clock, ICacheStore store, EventDispatcher events, CacheRefreshes refreshes, Action? dispose)
    {
        Kind = kind;
        Clock = clock;
        Store = store;
        Events = events;
        Context = new CacheContext(clock, new CacheSerializer([CacheTestJsonContext.Default]), events, refreshes);
        Cache = new CacheRepository(store, kind, Context);
        _dispose = dispose;
    }

    /// <summary>The stores the contract suite runs against.</summary>
    public static readonly TheoryData<string> ContractStores = new() { "array", "file", "database", "redis", "failover" };

    public string Kind { get; }
    public TestClock Clock { get; }
    public ICacheStore Store { get; }
    public EventDispatcher Events { get; }
    public CacheContext Context { get; }
    public CacheRepository Cache { get; }

    public static async Task<StoreUnderTest> CreateAsync(string kind, CacheStoreFixture fixture, int redisDatabase, CacheRefreshes? refreshes = null)
    {
        var events = new EventDispatcher();
        refreshes ??= new CacheRefreshes();
        StoreUnderTest result;
        switch (kind)
        {
            case "array":
            {
                var clock = TestClock.Fake();
                result = new(kind, clock, new ArrayStore(clock), events, refreshes, null);
                break;
            }
            case "file":
            {
                var clock = TestClock.Fake();
                var directory = Path.Combine(Path.GetTempPath(), "laranet-cache-tests", Guid.NewGuid().ToString("N"));
                result = new(kind, clock, new FileStore(directory, time: clock), events, refreshes, () =>
                {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, recursive: true);
                });
                break;
            }
            case "database":
            {
                var clock = TestClock.Fake();
                result = new(kind, clock, new DatabaseStore(fixture.DataSource, prefix: "laranet_cache_", time: clock), events, refreshes, null);
                break;
            }
            case "redis":
            {
                var clock = TestClock.Real();
                result = new(kind, clock, new RedisStore(fixture.Redis, "laranet_cache_", redisDatabase, time: clock), events, refreshes, null);
                break;
            }
            case "failover":
            {
                // config/cache.php's failover: the first store that answers. Here the first one always does.
                var clock = TestClock.Fake();
                var context = new CacheContext(clock, new CacheSerializer([CacheTestJsonContext.Default]), null, refreshes);
                var primary = new CacheRepository(new ArrayStore(clock), "array", context);
                result = new(kind, clock, new FailoverStore(_ => primary, ["array"]), events, refreshes, null);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
        await result.Store.FlushAsync();
        return result;
    }

    /// <summary>Records every event the repository dispatches.</summary>
    public List<object> RecordEvents()
    {
        var recorded = new List<object>();
        Events.ListenToAll(e => { lock (recorded) recorded.Add(e); });
        return recorded;
    }

    public async ValueTask DisposeAsync()
    {
        await Context.Refreshes.WhenIdleAsync();
        _dispose?.Invoke();
    }
}
