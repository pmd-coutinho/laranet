using System.Security.Claims;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using Microsoft.Extensions.Logging;
using LaraNet.Pulse;
using LaraNet.Pulse.Cards;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Redis;
using LaraNet.Pulse.Storage;
using PulseService = LaraNet.Pulse.Pulse;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.PulseM28;

internal sealed class PulseTestDummyJob : Job
{
    public Task HandleAsync(CancellationToken ct = default) => Task.CompletedTask;
}

[Collection("PulseM28")]
public sealed class PulseRecordersAndIngestTests
{
    private sealed class DummyQueuedJob(IServiceProvider sp, string jobId, string queue = "default")
        : QueuedJob(sp, "database", queue)
    {
        public override string JobId { get; } = jobId;
        public override string RawBody => """{"displayName":"App\\Jobs\\SendInvoice"}""";
        public override int Attempts => 1;
    }

    private sealed class ThrowingStorage : IPulseStorage
    {
        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StoreAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default) =>
            throw new InvalidOperationException("Simulated DB outage");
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

    private sealed class CustomStatsCard : IPulseCard
    {
        public string Name => "custom-stats";
        public string Title => "Custom Stats";
        public Task<JsonObject> ResolveAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject { ["status"] = "ok", ["period"] = period.Slug });
    }

    private static (ServiceProvider Sp, string DbPath) BuildApp(Action<PulseOptions>? configure = null)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_rec_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddPulse(opts =>
        {
            opts.Enabled = true;
            opts.ConnectionFactory = _ =>
            {
                var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                return c;
            };
            opts.Recorders.SlowRequests.ThresholdMs = 50;
            opts.Recorders.SlowQueries.ThresholdMs = 50;
            opts.Recorders.SlowJobs.ThresholdMs = 1;
            opts.Recorders.SlowOutgoingRequests.ThresholdMs = 1;
            configure?.Invoke(opts);
        });
        var sp = services.BuildServiceProvider();
        _ = sp.GetRequiredService<PulseService>();
        return (sp, dbPath);
    }

    [Fact]
    public async Task AllTenRecorders_And_CustomCard_UserResolution_Filter_Ignore()
    {
        var (sp, dbPath) = BuildApp();
        try
        {
            var pulse = sp.GetRequiredService<PulseService>();
            var events = sp.GetRequiredService<EventDispatcher>();
            pulse.AddCard(new CustomStatsCard());
            pulse.Users((ids, _) => Task.FromResult<IReadOnlyDictionary<string, PulseUser>>(
                ids.ToDictionary(id => id, id => new PulseUser(id, $"User {id}", $"{id}@example.test"))));

            // 1. Servers
            events.Dispatch(new PulseSharedBeat(DateTimeOffset.UtcNow, "node-1"));

            // 2. SlowRequests + 9. UserRequests
            var req = Request.Create("GET", "/checkout?token=secret123");
            req.Services = sp;
            req.SetUser(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "42")])));
            events.Dispatch(new RequestHandled(req, Response.Text("ok"), TimeSpan.FromMilliseconds(250), "/checkout", "CheckoutController@show", 1024));

            // 3. SlowQueries
            events.Dispatch(new QueryExecuted("sqlite", "SELECT * FROM orders WHERE id = @p0", [new QueryParameter("@p0", "secret_val")], TimeSpan.FromMilliseconds(180)));

            // 4. SlowJobs + 7. Queues + 10. UserJobs
            pulse.RememberUser("42");
            var dummyJob = new PulseTestDummyJob();
            events.Dispatch(new JobQueued("database", "emails", "j-1", dummyJob, "{}", null));
            PulseService.ClearRememberedUser();

            var qj = new DummyQueuedJob(sp, "j-1", "emails");
            events.Dispatch(new JobProcessing("database", qj));
            await Task.Delay(15);
            events.Dispatch(new JobProcessed("database", qj));
            events.Dispatch(new JobReleasedAfterException("database", qj, 5));
            events.Dispatch(new JobFailed("database", qj, new InvalidOperationException("boom")));

            // 5. SlowOutgoingRequests
            var clientReq = new ClientRequest("POST", "https://payments.example.test/charge?api_key=leak", [], [], null, null, new Dictionary<string, object?>());
            events.Dispatch(new RequestSending(clientReq));
            await Task.Delay(15);
            events.Dispatch(new ResponseReceived(clientReq, new ClientResponse(200, [], [], null)));

            // 6. Exceptions
            events.Dispatch(new ExceptionReported(new InvalidOperationException("Payment failed"), LogLevel.Error, null, null));

            // 8. CacheInteractions
            events.Dispatch(new CacheHit("array", "users:42", "cached"));
            events.Dispatch(new CacheMissed("array", "users:99"));

            // Pulse.Ignore suppresses recording inside callback.
            pulse.Ignore(() => pulse.Record("ignored_type", "ignored_key", 1, aggregates: PulseAggregate.Count));

            // Pulse.Filter rejects filtered entries.
            pulse.Filter(item => item.Type != "filtered_type");
            pulse.Record("filtered_type", "k", 1, aggregates: PulseAggregate.Count);

            await pulse.FlushAsync();

            var provider = new PulseCardProvider(pulse);
            var all = await provider.ResolveAllAsync(PulsePeriod.OneHour);
            var cards = all["cards"]!.AsObject();

            Assert.NotEmpty(cards["servers"]!["servers"]!.AsArray());
            Assert.NotEmpty(cards["usage"]!["items"]!.AsArray());
            Assert.Equal("User 42", cards["usage"]!["items"]![0]!["name"]!.GetValue<string>());
            Assert.NotEmpty(cards["queues"]!["queues"]!.AsArray());
            Assert.Equal(1, cards["cache"]!["hits"]!.GetValue<long>());
            Assert.Equal(1, cards["cache"]!["misses"]!.GetValue<long>());
            Assert.NotEmpty(cards["slow-requests"]!["items"]!.AsArray());
            Assert.NotEmpty(cards["slow-queries"]!["items"]!.AsArray());
            Assert.NotEmpty(cards["exceptions"]!["items"]!.AsArray());
            Assert.NotEmpty(cards["slow-jobs"]!["items"]!.AsArray());
            Assert.NotEmpty(cards["slow-outgoing-requests"]!["items"]!.AsArray());
            Assert.Single(all["custom_cards"]!.AsArray());

            // Verify ignored & filtered entries never reached storage.
            Assert.Empty(await pulse.Storage.AggregateAsync("ignored_type", ["count"], PulsePeriod.OneHour));
            Assert.Empty(await pulse.Storage.AggregateAsync("filtered_type", ["count"], PulsePeriod.OneHour));

            // Verify user_job was recorded.
            var usageJobs = await provider.ResolveCardAsync("usage", PulsePeriod.OneHour, "jobs");
            Assert.NotEmpty(usageJobs!["items"]!.AsArray());
        }
        finally
        {
            await sp.DisposeAsync();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task BoundedBuffer_DropsWithCounter_And_StorageOutage_NeverFailsOrBlocks()
    {
        var opts = new PulseOptions { IngestBuffer = 10, Enabled = true };
        var throwingStorage = new ThrowingStorage();
        var ingest = new StoragePulseIngest(throwingStorage);
        var buffer = new PulseBuffer(ingest, opts);
        var pulse = new PulseService(opts, buffer, new PulseScrubber(opts), throwingStorage, ingest, enabled: true);

        // Enqueue 50 items into a buffer of capacity 10 — must never block or throw, must drop excess.
        for (var i = 0; i < 50; i++)
            pulse.Record("slow_request", $"/r/{i}", i, aggregates: PulseAggregate.Count);

        Assert.True(buffer.DroppedItems > 0);

        // Flushing against failing storage must not throw — increments IngestErrors instead.
        await pulse.FlushAsync();
        Assert.True(buffer.IngestErrors > 0);
        pulse.Dispose();
    }

    [Fact]
    public async Task MultipleApps_CreatedAndDisposed_NoLeakedSubscriptionsOrDoubleRecording()
    {
        var sharedEvents = new EventDispatcher();
        var dbPaths = new List<string>();
        try
        {
            for (var i = 0; i < 5; i++)
            {
                var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_disp_{i}_{Guid.NewGuid():N}.db");
                dbPaths.Add(dbPath);
                var services = new ServiceCollection();
                services.AddSingleton(sharedEvents);
                services.AddSingleton<IEventDispatcher>(sharedEvents);
                services.AddPulse(opts =>
                {
                    opts.Enabled = true;
                    opts.ConnectionFactory = _ =>
                    {
                        var c = new SqliteConnection($"Data Source={dbPath}");
                        c.Open();
                        return c;
                    };
                });
                using var sp = services.BuildServiceProvider();
                var pulse = sp.GetRequiredService<PulseService>();
                sharedEvents.Dispatch(new CacheHit("array", $"key-{i}", "v"));
                await pulse.FlushAsync();
                pulse.Dispose();
            }

            // Now create a 6th app on the same dispatcher and dispatch 1 event — must record exactly 1 hit.
            var lastDb = Path.Combine(Path.GetTempPath(), $"laranet_pulse_disp_final_{Guid.NewGuid():N}.db");
            dbPaths.Add(lastDb);
            var finalServices = new ServiceCollection();
            finalServices.AddSingleton(sharedEvents);
            finalServices.AddSingleton<IEventDispatcher>(sharedEvents);
            finalServices.AddPulse(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionFactory = _ =>
                {
                    var c = new SqliteConnection($"Data Source={lastDb}");
                    c.Open();
                    return c;
                };
            });
            using var finalSp = finalServices.BuildServiceProvider();
            var finalPulse = finalSp.GetRequiredService<PulseService>();
            sharedEvents.Dispatch(new CacheHit("array", "final-key", "v"));
            await finalPulse.FlushAsync();

            var rows = await finalPulse.Storage.AggregateAsync("cache_hit", ["count"], PulsePeriod.OneHour);
            Assert.Single(rows);
            Assert.Equal("final-key", rows[0].Key);
            Assert.Equal(1, rows[0].Aggregates["count"]);
        }
        finally
        {
            foreach (var p in dbPaths)
                if (File.Exists(p)) File.Delete(p);
        }
    }

    [Fact]
    public async Task RedisIngest_RoundTrip_And_OutageResilience()
    {
        // 1. Outage resilience: unreachable Redis never throws when buffering through PulseBuffer.
        var badMux = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=100");
        try
        {
            var badIngest = new RedisPulseIngest(badMux, streamKey: $"laranet:pulse:test:bad:{Guid.NewGuid():N}");
            var opts = new PulseOptions { Enabled = true };
            var buf = new PulseBuffer(badIngest, opts);
            var pulse = new PulseService(opts, buf, new PulseScrubber(opts), new ThrowingStorage(), badIngest, enabled: true);
            pulse.Record("cache_hit", "k1", aggregates: PulseAggregate.Count);
            await pulse.FlushAsync(); // Must not throw.
            Assert.True(buf.IngestErrors > 0);
            pulse.Dispose();
        }
        finally
        {
            await badMux.DisposeAsync();
        }

        // 2. Live Redis round-trip if local Redis is running.
        ConnectionMultiplexer? mux = null;
        try
        {
            mux = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:6379,connectTimeout=500");
        }
        catch
        {
            return;
        }

        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_redis_{Guid.NewGuid():N}.db");
        var streamKey = $"laranet:pulse:test:{Guid.NewGuid():N}";
        try
        {
            var redisIngest = new RedisPulseIngest(mux, streamKey: streamKey, maxStreamLength: 1000);
            var storage = new DatabasePulseStorage(() =>
            {
                var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                return c;
            });

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await redisIngest.IngestAsync(
            [
                new PulseEntry { Timestamp = now, Type = "cache_hit", Key = "redis-key", Value = null, Aggregates = ["count"] },
                new PulseValue { Timestamp = now, Type = "system", Key = "redis-srv", Value = """{"name":"redis-srv","cpu":25,"memory_used":128,"memory_total":512,"storage":[]}""" },
            ]);

            var digested = await redisIngest.DigestAsync(storage);
            Assert.Equal(2, digested);

            var hits = await storage.AggregateAsync("cache_hit", ["count"], PulsePeriod.OneHour);
            Assert.Single(hits);
            Assert.Equal("redis-key", hits[0].Key);
        }
        finally
        {
            try { await mux.GetDatabase().KeyDeleteAsync(streamKey); } catch { }
            await mux.DisposeAsync();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
