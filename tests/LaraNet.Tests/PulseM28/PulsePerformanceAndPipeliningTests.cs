using System.Data.Common;
using System.Security.Claims;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using LaraNet.Core.Routing;
using LaraNet.Data.Diagnostics;
using LaraNet.Pulse;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Recorders;
using LaraNet.Pulse.Redis;
using LaraNet.Pulse.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;
using PulseService = LaraNet.Pulse.Pulse;

namespace LaraNet.Tests.PulseM28;

[Collection("PulseM28")]
public sealed class PulsePerformanceAndPipeliningTests
{
    private sealed class CapturingIngest : IPulseIngest
    {
        public List<PulseItem> Items { get; } = [];
        public Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default)
        {
            lock (Items) Items.AddRange(items);
            return Task.CompletedTask;
        }
        public Task TrimAsync(TimeSpan keep, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DigestAsync(IPulseStorage storage, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class MiniDbContext(DbContextOptions<MiniDbContext> options) : DbContext(options)
    {
        public DbSet<MiniRow> Rows => Set<MiniRow>();
    }

    private sealed class MiniRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class NullStorage : IPulseStorage
    {
        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StoreAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default) => Task.CompletedTask;
        public Task TrimAsync(TimeSpan keep, CancellationToken ct = default) => Task.CompletedTask;
        public Task PurgeAsync(IReadOnlyList<string>? types = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<string, PulseStoredValue>> ValuesAsync(string type, IReadOnlyList<string>? keys = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, PulseStoredValue>>(new Dictionary<string, PulseStoredValue>());
        public Task<IReadOnlyDictionary<string, Dictionary<string, SortedDictionary<long, double?>>>> GraphAsync(IReadOnlyList<string> types, string aggregate, PulsePeriod period, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, Dictionary<string, SortedDictionary<long, double?>>>>(new Dictionary<string, Dictionary<string, SortedDictionary<long, double?>>>());
        public Task<IReadOnlyList<PulseAggregateRow>> AggregateAsync(string type, IReadOnlyList<string> aggregates, PulsePeriod period, string? orderBy = null, string direction = "desc", int limit = 101, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PulseAggregateRow>>([]);
        public Task<IReadOnlyList<PulseAggregateRow>> AggregateTypesAsync(IReadOnlyList<string> types, string aggregate, PulsePeriod period, string? orderBy = null, string direction = "desc", int limit = 101, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PulseAggregateRow>>([]);
        public Task<IReadOnlyDictionary<string, double>> AggregateTotalAsync(IReadOnlyList<string> types, string aggregate, PulsePeriod period, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());
    }

    private static PulseService CreatePulse(PulseOptions options, IPulseIngest ingest)
    {
        var buffer = new PulseBuffer(ingest, options);
        var scrubber = new PulseScrubber(options);
        return new PulseService(options, buffer, scrubber, new NullStorage(), ingest, enabled: true);
    }

    [Fact]
    public async Task FormatJsonArrayKey_Matches_JsonArray_Escaping_And_Recorders_Produce_Identical_Keys()
    {
        var events = new EventDispatcher();
        var ingest = new CapturingIngest();
        var options = new PulseOptions
        {
            Enabled = true,
            Recorders =
            {
                SlowRequests = { ThresholdMs = 0, SampleRate = 1.0 },
                SlowQueries = { ThresholdMs = 0, SampleRate = 1.0 },
                Exceptions = { SampleRate = 1.0 },
            },
        };
        var pulse = CreatePulse(options, ingest);
        new SlowRequestsRecorder().Register(pulse, events);
        new SlowQueriesRecorder().Register(pulse, events);
        new ExceptionsRecorder().Register(pulse, events);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "post";
        httpCtx.Request.Path = "/api/v1/items/\"quoted\"";
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);

        events.Dispatch(new RequestHandled(req, Response.Text("ok", 200), TimeSpan.FromMilliseconds(42), "/api/v1/items/\"quoted\"", "App\\Http\\ItemController@store", 0));
        events.Dispatch(new QueryExecuted("pgsql", "SELECT * FROM \"items\" WHERE name = @p0", [], TimeSpan.FromMilliseconds(15), null));

        await pulse.FlushAsync();

        var slowReq = ingest.Items.OfType<PulseEntry>().Single(e => e.Type == "slow_request");
        var expectedReqKey = new JsonArray("POST", "/api/v1/items/\"quoted\"", "App\\Http\\ItemController@store").ToJsonString();
        Assert.Equal(expectedReqKey, slowReq.Key);

        var slowQuery = ingest.Items.OfType<PulseEntry>().Single(e => e.Type == "slow_query");
        var expectedQueryKey = new JsonArray("SELECT * FROM \"items\" WHERE name = @p0", "pgsql").ToJsonString();
        Assert.Equal(expectedQueryKey, slowQuery.Key);
    }

    [Fact]
    public async Task SlowRequestsRecorder_Respects_PerPattern_Thresholds_Lower_Than_Default()
    {
        var events = new EventDispatcher();
        var ingest = new CapturingIngest();
        var options = new PulseOptions
        {
            Enabled = true,
            Recorders =
            {
                SlowRequests =
                {
                    ThresholdMs = 1000,
                    SampleRate = 1.0,
                    Thresholds = { ["^/api/fast-slo"] = 50 },
                },
            },
        };
        var pulse = CreatePulse(options, ingest);
        new SlowRequestsRecorder().Register(pulse, events);

        var fastCtx = new DefaultHttpContext();
        fastCtx.Request.Method = "GET";
        fastCtx.Request.Path = "/api/fast-slo";
        var fastReq = new Request();
        fastReq.Initialize(fastCtx.Request, CancellationToken.None);

        // 80ms is below default 1000ms, but above per-pattern 50ms -> MUST be recorded!
        events.Dispatch(new RequestHandled(fastReq, Response.Text("ok", 200), TimeSpan.FromMilliseconds(80), "/api/fast-slo", null, 0));
        // 10ms is below both -> MUST NOT be recorded.
        events.Dispatch(new RequestHandled(fastReq, Response.Text("ok", 200), TimeSpan.FromMilliseconds(10), "/api/fast-slo", null, 0));

        await pulse.FlushAsync();

        var entry = Assert.Single(ingest.Items.OfType<PulseEntry>(), e => e.Type == "slow_request");
        Assert.Equal(80, entry.Value);
    }

    [Fact]
    public async Task QueryEventsInterceptor_Skips_Parameter_Capture_When_Only_Pulse_Listens_But_Captures_For_Telescope()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        // 1) Only Pulse SlowQueriesRecorder subscribed -> parameters are NOT captured.
        var pulseEvents = new EventDispatcher();
        IReadOnlyList<QueryParameter>? observedWithoutDetails = null;
        pulseEvents.SubscribeWithoutDetails<QueryExecuted>(e => observedWithoutDetails = e.Parameters);

        var pulseOpts = new DbContextOptionsBuilder<MiniDbContext>()
            .UseSqlite(conn)
            .AddInterceptors(new QueryEventsInterceptor(pulseEvents, "sqlite"))
            .Options;

        var filterVal = "secret-val";
        await using (var db = new MiniDbContext(pulseOpts))
        {
            await db.Database.EnsureCreatedAsync();
            db.Rows.Add(new MiniRow { Name = filterVal });
            await db.SaveChangesAsync();
            _ = await db.Rows.Where(r => r.Name == filterVal).ToListAsync();
        }

        Assert.NotNull(observedWithoutDetails);
        Assert.Empty(observedWithoutDetails!);

        // 2) Add a standard listener (like Telescope QueryWatcher) -> parameters ARE captured.
        IReadOnlyList<QueryParameter>? observedWithDetails = null;
        pulseEvents.Listen<QueryExecuted>(e => observedWithDetails = e.Parameters);

        await using (var db = new MiniDbContext(pulseOpts))
        {
            _ = await db.Rows.Where(r => r.Name == filterVal).ToListAsync();
        }

        Assert.NotNull(observedWithDetails);
        Assert.NotEmpty(observedWithDetails!);
    }

    [Fact]
    public async Task UserJobsRecorder_Does_Not_Subscribe_To_RequestStarting_And_Attributes_Via_RequestContext()
    {
        var events = new EventDispatcher();
        var ingest = new CapturingIngest();
        var options = new PulseOptions { Enabled = true };
        var pulse = CreatePulse(options, ingest);
        using var userJobs = new UserJobsRecorder();
        userJobs.Register(pulse, events);

        // UserJobsRecorder must NOT force HttpKernel to allocate RequestStarting or RequestHandled!
        Assert.False(events.HasListeners<RequestStarting>());
        Assert.False(events.HasListeners<RequestHandled>());

        var services = new ServiceCollection();
        services.AddSingleton<IEventDispatcher>(events);
        services.AddSingleton(events);
        await using var sp = services.BuildServiceProvider();

        var router = new RadixRouter();
        router.Get("/dispatch-job", (_, req) =>
        {
            req.SetUser(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "99")])));
            events.Dispatch(new JobQueued("sync", "default", "job-1", new PulseTestDummyJob(), "{}", null));
            return ValueTask.FromResult(Response.Text("dispatched"));
        });
        var kernel = new HttpKernel(sp, router);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "GET";
        httpCtx.Request.Path = "/dispatch-job";
        var request = new Request();
        request.Initialize(httpCtx.Request, CancellationToken.None);

        var response = await kernel.HandleAsync(request, CancellationToken.None);
        Assert.Equal(200, response.StatusCode);

        // RequestContext must be cleared after HandleAsync completes.
        Assert.Null(RequestContext.Current);

        await pulse.FlushAsync();
        var userJob = Assert.Single(ingest.Items.OfType<PulseEntry>(), e => e.Type == "user_job");
        Assert.Equal("99", userJob.Key);
    }

    [Fact]
    public async Task RedisPulseIngest_Pipelined_Ingest_Preserves_Order_Chunks_And_Digests_All_Items()
    {
        IConnectionMultiplexer mux;
        try
        {
            mux = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:6379,defaultDatabase=11,connectTimeout=1500");
        }
        catch
        {
            return;
        }

        var streamKey = $"pulse:test:pipe:{Guid.NewGuid():N}";
        try
        {
            var ingest = new RedisPulseIngest(mux, streamKey: streamKey, chunkSize: 500, maxStreamLength: 5000);

            var items = new List<PulseItem>(1250);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (var i = 0; i < 1250; i++)
            {
                items.Add(new PulseEntry
                {
                    Timestamp = now,
                    Type = "slow_request",
                    Key = $"key-{i:D4}",
                    Value = i,
                    Aggregates = ["count"],
                });
            }

            await ingest.IngestAsync(items);

            var db = mux.GetDatabase();
            Assert.Equal(1250, await db.StreamLengthAsync(streamKey));

            // Verify FIFO order in the Redis stream.
            var first = await db.StreamRangeAsync(streamKey, count: 1);
            var last = await db.StreamRangeAsync(streamKey, count: 1, messageOrder: Order.Descending);
            Assert.Contains("key-0000", first[0].Values[0].Value.ToString());
            Assert.Contains("key-1249", last[0].Values[0].Value.ToString());

            // Digest into an in-memory SQLite storage and verify all 1,250 items are drained.
            var dbName = $"pulse_pipe_{Guid.NewGuid():N}";
            var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
            using var keepAlive = new SqliteConnection(cs);
            keepAlive.Open();
            var storage = new DatabasePulseStorage(() => new SqliteConnection(cs));
            await storage.EnsureSchemaAsync();

            var digested = 0;
            while (true)
            {
                var n = await ingest.DigestAsync(storage);
                if (n == 0) break;
                digested += n;
            }
            Assert.Equal(1250, digested);
            Assert.Equal(0, await db.StreamLengthAsync(streamKey));
        }
        finally
        {
            await mux.GetDatabase().KeyDeleteAsync(streamKey);
            await mux.DisposeAsync();
        }
    }

    [Fact]
    public async Task Pulse_Default_Recorders_Never_Read_RequestHandled_MemoryBytes_And_Explicit_Or_Lazy_Values_Work()
    {
        var events = new EventDispatcher();
        var ingest = new CapturingIngest();
        var options = new PulseOptions
        {
            Enabled = true,
            Recorders = { SlowRequests = { ThresholdMs = 0, SampleRate = 1.0 } },
        };
        var pulse = CreatePulse(options, ingest);
        using var slowRequests = new SlowRequestsRecorder();
        using var userRequests = new UserRequestsRecorder();
        using var userJobs = new UserJobsRecorder();
        slowRequests.Register(pulse, events);
        userRequests.Register(pulse, events);
        userJobs.Register(pulse, events);

        RequestHandled? observed = null;
        using var spy = events.Subscribe<RequestHandled>(e => observed = e);

        var services = new ServiceCollection();
        services.AddSingleton<IEventDispatcher>(events);
        services.AddSingleton(events);
        await using var sp = services.BuildServiceProvider();

        var router = new RadixRouter();
        router.Get("/api/ping", (_, _) => ValueTask.FromResult(Response.Text("pong")));
        var kernel = new HttpKernel(sp, router);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "GET";
        httpCtx.Request.Path = "/api/ping";
        var request = new Request();
        request.Initialize(httpCtx.Request, CancellationToken.None);

        var response = await kernel.HandleAsync(request, CancellationToken.None);
        Assert.Equal(200, response.StatusCode);
        Assert.NotNull(observed);
        Assert.False(observed!.HasReadMemory);

        // First read lazily computes and caches MemoryBytes.
        var firstRead = observed.MemoryBytes;
        Assert.True(firstRead > 0);
        Assert.True(observed.HasReadMemory);
        var allocated = new byte[256 * 1024];
        GC.KeepAlive(allocated);
        Assert.Equal(firstRead, observed.MemoryBytes);

        // Explicit constructor values (including 0) are preserved verbatim.
        var explicitZero = new RequestHandled(request, response, TimeSpan.FromMilliseconds(1), "/api/ping", null, 0);
        Assert.True(explicitZero.HasReadMemory);
        Assert.Equal(0, explicitZero.MemoryBytes);

        const long explicitFiveMb = 5L * 1024 * 1024;
        var explicitValue = new RequestHandled(request, response, TimeSpan.FromMilliseconds(1), "/api/ping", null, explicitFiveMb);
        Assert.True(explicitValue.HasReadMemory);
        Assert.Equal(explicitFiveMb, explicitValue.MemoryBytes);
        var (_, _, _, _, _, deconstructedMemory) = explicitValue;
        Assert.Equal(explicitFiveMb, deconstructedMemory);

        // Event.Fake assertions inspecting RequestHandled still see a lazily populated MemoryBytes value.
        using var eventFake = LaraNet.Testing.Fakes.Event.Fake(sp);
        events.Dispatch(new RequestHandled(request, response, TimeSpan.FromMilliseconds(1), "/api/ping", "Ping@index"));
        eventFake.AssertDispatched<RequestHandled>(e => e.MemoryBytes > 0);
    }

    [Fact]
    public void RequestHandled_Record_Semantics_BinaryCompat_And_ToString_Are_Stable_Across_Lazy_Reads()
    {
        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "GET";
        httpCtx.Request.Path = "/api/test";
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        var resp = Response.Text("ok", 200);
        var dur = TimeSpan.FromMilliseconds(12);

        // 1) Equality, GetHashCode, and HashSet lookup stay stable across a lazy MemoryBytes read.
        var a = new RequestHandled(req, resp, dur, "/api/test", "Test@index");
        var b = new RequestHandled(req, resp, dur, "/api/test", "Test@index");
        var hashBefore = a.GetHashCode();
        var set = new HashSet<RequestHandled> { a };
        Assert.Equal(a, b);
        Assert.Contains(a, set);

        var memA = a.MemoryBytes;
        Assert.True(memA > 0);
        Assert.Equal(hashBefore, a.GetHashCode());
        Assert.Equal(a, b);
        Assert.Contains(a, set);
        Assert.False(b.HasReadMemory);

        // 2) ToString() never triggers GC.GetTotalMemory(false) or mutates hash/equality.
        var c = new RequestHandled(req, resp, dur, "/api/test", "Test@index");
        var hashCBefore = c.GetHashCode();
        var unreadText = c.ToString();
        Assert.False(c.HasReadMemory);
        Assert.Equal(hashCBefore, c.GetHashCode());
        Assert.Contains("MemoryBytes = <not read>", unreadText);

        var memC = c.MemoryBytes;
        var readText = c.ToString();
        Assert.Contains($"MemoryBytes = {memC}", readText);

        // 3) 'with' copies keep consistent equality even when read at different times.
        var origUnread = new RequestHandled(req, resp, dur, "/api/test", "Test@index");
        var copyUnread = origUnread with { };
        Assert.False(origUnread.HasReadMemory);
        Assert.False(copyUnread.HasReadMemory);
        Assert.Equal(origUnread, copyUnread);
        _ = origUnread.MemoryBytes;
        var junk = new byte[256 * 1024];
        GC.KeepAlive(junk);
        _ = copyUnread.MemoryBytes;
        Assert.Equal(origUnread, copyUnread);
        Assert.Equal(origUnread.GetHashCode(), copyUnread.GetHashCode());

        // 4) Binary & source compatibility: exact 6-arg long ctor and 5-arg lazy ctor both exist.
        var pos6 = new RequestHandled(req, resp, dur, "/api/test", "Test@index", 12345L);
        var named6 = new RequestHandled(req, resp, dur, "/api/test", "Test@index", MemoryBytes: 67890L);
        Assert.Equal(12345L, pos6.MemoryBytes);
        Assert.Equal(67890L, named6.MemoryBytes);
        var ctors = typeof(RequestHandled).GetConstructors();
        Assert.Contains(ctors, ctor => ctor.GetParameters() is [_, _, _, _, _, { ParameterType: var t }] && t == typeof(long));
        Assert.Contains(ctors, ctor => ctor.GetParameters().Length == 5);
        Assert.DoesNotContain(ctors, ctor => ctor.GetParameters() is [_, _, _, _, _, { ParameterType: var t }] && t == typeof(long?));
    }

    [ReleaseOnlyFact]
    public async Task Pulse_Default_Fast_Guest_Request_And_Fast_Query_Stay_Within_Allocation_Budget()
    {
        var events = new EventDispatcher();
        var ingest = new CapturingIngest();
        var options = new PulseOptions { Enabled = true };
        var pulse = CreatePulse(options, ingest);
        using var slowRequests = new SlowRequestsRecorder();
        using var userRequests = new UserRequestsRecorder();
        using var slowQueries = new SlowQueriesRecorder();
        using var userJobs = new UserJobsRecorder();
        slowRequests.Register(pulse, events);
        userRequests.Register(pulse, events);
        slowQueries.Register(pulse, events);
        userJobs.Register(pulse, events);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "GET";
        httpCtx.Request.Path = "/api/v1/users/42";
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        var resp = Response.Text("ok", 200);
        var fastDuration = TimeSpan.FromMilliseconds(1);

        // Warmup
        for (var i = 0; i < 200; i++)
        {
            events.Dispatch(new RequestHandled(req, resp, fastDuration, "/api/v1/users/{id}", "UserController@show"));
            events.Dispatch(new QueryExecuted("pgsql", "SELECT 1", [], fastDuration, null));
        }

        const int iterations = 2000;
        var minReqBytes = long.MaxValue;
        var minQueryBytes = long.MaxValue;
        for (var round = 0; round < 3; round++)
        {
            var beforeReq = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
                events.Dispatch(new RequestHandled(req, resp, fastDuration, "/api/v1/users/{id}", "UserController@show"));
            minReqBytes = Math.Min(minReqBytes, (GC.GetAllocatedBytesForCurrentThread() - beforeReq) / iterations);

            var beforeQ = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
                events.Dispatch(new QueryExecuted("pgsql", "SELECT 1", [], fastDuration, null));
            minQueryBytes = Math.Min(minQueryBytes, (GC.GetAllocatedBytesForCurrentThread() - beforeQ) / iterations);
        }

        Assert.True(minReqBytes <= 128, $"Expected fast guest RequestHandled <= 128 B/op, got {minReqBytes} B/op");
        Assert.True(minQueryBytes <= 128, $"Expected fast QueryExecuted <= 128 B/op, got {minQueryBytes} B/op");
    }
}
