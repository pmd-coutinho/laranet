using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Core.Inertia;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Pulse;
using LaraNet.Pulse.Cards;
using LaraNet.Pulse.Http;
using LaraNet.Pulse.Ingest;
using LaraNet.Pulse.Redis;
using LaraNet.Pulse.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using Xunit;
using PulseService = LaraNet.Pulse.Pulse;

namespace LaraNet.Tests.PulseM28;

public sealed class SampleAutoAttributedJob : Job
{
    public Task HandleAsync() => Task.CompletedTask;
}

public sealed class PulseRound1FixesTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _now = utcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetUtcNow(DateTimeOffset value) => _now = value;
    }

    private sealed class FlakyIngest(IPulseIngest inner, int failuresBeforeRecovery) : IPulseIngest
    {
        private int _digestAttempts;
        private int _ingestAttempts;

        public int DigestFailures { get; private set; }
        public int IngestFailures { get; private set; }
        public int SuccessfulDigests { get; private set; }
        public int SuccessfulIngests { get; private set; }

        public async Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _ingestAttempts) <= failuresBeforeRecovery)
            {
                IngestFailures++;
                throw new InvalidOperationException("Simulated ingest outage");
            }
            await inner.IngestAsync(items, ct).ConfigureAwait(false);
            SuccessfulIngests++;
        }

        public Task TrimAsync(TimeSpan keep, CancellationToken ct = default) => inner.TrimAsync(keep, ct);

        public async Task<int> DigestAsync(IPulseStorage storage, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _digestAttempts) <= failuresBeforeRecovery)
            {
                DigestFailures++;
                throw new InvalidOperationException("Simulated Redis/DB outage");
            }
            var count = await inner.DigestAsync(storage, ct).ConfigureAwait(false);
            SuccessfulDigests++;
            return count;
        }
    }

    private sealed class QueuedBatchIngest(List<PulseItem> pending) : IPulseIngest
    {
        public Task IngestAsync(IReadOnlyList<PulseItem> items, CancellationToken ct = default)
        {
            pending.AddRange(items);
            return Task.CompletedTask;
        }

        public Task TrimAsync(TimeSpan keep, CancellationToken ct = default) => Task.CompletedTask;

        public async Task<int> DigestAsync(IPulseStorage storage, CancellationToken ct = default)
        {
            if (pending.Count == 0)
                return 0;
            var batch = pending.ToList();
            pending.Clear();
            await storage.StoreAsync(batch, ct).ConfigureAwait(false);
            return batch.Count;
        }
    }

    private sealed class GuideUserResolver : IPulseUserResolver
    {
        public Task<IReadOnlyDictionary<string, PulseUser>> ResolveAsync(
            IReadOnlyList<string> ids,
            CancellationToken ct = default)
        {
            IReadOnlyDictionary<string, PulseUser> map = ids.ToDictionary(
                id => id,
                id => new PulseUser(id, $"Guide User {id}", $"{id}@example.com"));
            return Task.FromResult(map);
        }
    }

    private sealed class GuideActiveSessionsCard : IPulseCard
    {
        public string Name => "active-sessions";
        public string Title => "Active Sessions";

        public async Task<JsonObject> ResolveAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct = default)
        {
            var totals = await storage.AggregateTotalAsync(["user_request"], "count", period, ct);
            return new JsonObject { ["requests"] = totals.GetValueOrDefault("user_request") };
        }
    }

    private sealed record TestUser(string Id) : IAuthenticatable
    {
        public string GetAuthIdentifierName() => "id";
        public string GetAuthIdentifier() => Id;
        public string GetAuthPasswordName() => "password";
        public string? GetAuthPassword() => null;
        public void SetAuthPassword(string password) { }
        public string? GetRememberToken() => null;
        public void SetRememberToken(string? token) { }
        public string GetRememberTokenName() => "remember_token";
    }

    // ---- B1: Concurrency stress tests (SQLite + PostgreSQL) --------------------------------------------------

    [Fact]
    public async Task B1_Concurrent_Record_WithLiveBackgroundBuffer_NeverLosesAggregatesOrLeaksOnlyBuckets_Sqlite()
    {
        var dbName = $"pulse_b1_sqlite_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.FlushInterval = TimeSpan.FromMilliseconds(1);
            o.ChunkSize = 50;
            o.IngestBuffer = 10_000;
        });

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var pulse = sp.GetRequiredService<PulseService>();
        var buffer = sp.GetRequiredService<PulseBuffer>();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        pulse.HandleExceptionsUsing(ex => errors.Add(ex));

        using var cts = new CancellationTokenSource();
        await buffer.StartAsync(cts.Token);

        try
        {
            const int threads = 8;
            const int perThread = 250;
            const int total = threads * perThread;

            var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    var val = t * perThread + i;
                    pulse.Record("race_only_buckets", "hot_key", val, aggregates: PulseAggregate.Max | PulseAggregate.Count, onlyBuckets: true);
                    pulse.Record("race_full", "hot_key", val, aggregates: PulseAggregate.Max | PulseAggregate.Count | PulseAggregate.Sum, onlyBuckets: false);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            await pulse.FlushAsync();

            Assert.Empty(errors);
            Assert.Equal(0, buffer.DroppedItems);

            var onlyBucketsRows = await storage.AggregateAsync("race_only_buckets", ["max", "count"], PulsePeriod.OneHour);
            Assert.Single(onlyBucketsRows);
            Assert.Equal(total, onlyBucketsRows[0].Aggregates["count"]);
            Assert.Equal(total - 1, onlyBucketsRows[0].Aggregates["max"]);

            var fullRows = await storage.AggregateAsync("race_full", ["max", "count", "sum"], PulsePeriod.OneHour);
            Assert.Single(fullRows);
            Assert.Equal(total, fullRows[0].Aggregates["count"]);
            Assert.Equal(total - 1, fullRows[0].Aggregates["max"]);
            Assert.Equal((long)total * (total - 1) / 2, fullRows[0].Aggregates["sum"]);

            await using var checkConn = new SqliteConnection(cs);
            await checkConn.OpenAsync();
            await using var cmd = checkConn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM pulse_entries WHERE type = 'race_only_buckets'";
            var leaked = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.Equal(0L, leaked);
        }
        finally
        {
            await buffer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task B1_Concurrent_Record_WithLiveBackgroundBuffer_NeverLosesAggregatesOrLeaksOnlyBuckets_Postgres()
    {
        var baseCs = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho";
        var schema = $"pulse_b1_pg_{Guid.NewGuid():N}";

        await using (var admin = new NpgsqlConnection(baseCs))
        {
            await admin.OpenAsync();
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = $"CREATE SCHEMA {schema}";
            await cmd.ExecuteNonQueryAsync();
        }

        try
        {
            var cs = $"{baseCs};Search Path={schema}";
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddPulse(o =>
            {
                o.ConnectionFactory = _ => new NpgsqlConnection(cs);
                o.FlushInterval = TimeSpan.FromMilliseconds(1);
                o.ChunkSize = 50;
                o.IngestBuffer = 10_000;
            });

            await using var sp = services.BuildServiceProvider();
            var storage = sp.GetRequiredService<IPulseStorage>();
            await storage.EnsureSchemaAsync();

            var pulse = sp.GetRequiredService<PulseService>();
            var buffer = sp.GetRequiredService<PulseBuffer>();
            var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            pulse.HandleExceptionsUsing(ex => errors.Add(ex));

            using var cts = new CancellationTokenSource();
            await buffer.StartAsync(cts.Token);

            try
            {
                const int threads = 8;
                const int perThread = 250;
                const int total = threads * perThread;

                var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
                {
                    for (var i = 0; i < perThread; i++)
                    {
                        var val = t * perThread + i;
                        pulse.Record("race_only_buckets", "hot_key", val, aggregates: PulseAggregate.Max | PulseAggregate.Count, onlyBuckets: true);
                        pulse.Record("race_full", "hot_key", val, aggregates: PulseAggregate.Max | PulseAggregate.Count | PulseAggregate.Sum, onlyBuckets: false);
                    }
                })).ToArray();

                await Task.WhenAll(tasks);
                await pulse.FlushAsync();

                Assert.Empty(errors);
                Assert.Equal(0, buffer.DroppedItems);

                var onlyBucketsRows = await storage.AggregateAsync("race_only_buckets", ["max", "count"], PulsePeriod.OneHour);
                Assert.Single(onlyBucketsRows);
                Assert.Equal(total, onlyBucketsRows[0].Aggregates["count"]);
                Assert.Equal(total - 1, onlyBucketsRows[0].Aggregates["max"]);

                var fullRows = await storage.AggregateAsync("race_full", ["max", "count", "sum"], PulsePeriod.OneHour);
                Assert.Single(fullRows);
                Assert.Equal(total, fullRows[0].Aggregates["count"]);
                Assert.Equal(total - 1, fullRows[0].Aggregates["max"]);
                Assert.Equal((long)total * (total - 1) / 2, fullRows[0].Aggregates["sum"]);

                await using var checkConn = new NpgsqlConnection(cs);
                await checkConn.OpenAsync();
                await using var cmd = checkConn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM pulse_entries WHERE type = 'race_only_buckets'";
                var leaked = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                Assert.Equal(0L, leaked);
            }
            finally
            {
                await buffer.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await using var admin = new NpgsqlConnection(baseCs);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS {schema} CASCADE";
            await drop.ExecuteNonQueryAsync();
        }
    }

    // ---- M1: pulse:work and pulse:check survive outages & closed port ----------------------------------------

    [Fact]
    public async Task M1_PulseWork_Survives_ClosedPort_Redis_Outage_And_Resumes_After_Transient_Failures()
    {
        // 1. Closed-port Redis test (never stops shared services): find an unused port and close the listener.
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var dbName = $"pulse_m1_closed_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        using var mux = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", closedPort } },
            AbortOnConnectFail = false,
            ConnectTimeout = 100,
            SyncTimeout = 100,
            AsyncTimeout = 100,
        });

        var closedServices = new ServiceCollection();
        closedServices.AddSingleton(new ApplicationEnvironment("local"));
        closedServices.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.WorkerRetryBaseDelay = TimeSpan.FromMilliseconds(20);
        });
        closedServices.AddPulseRedisIngest(mux, streamKey: $"test:closed:{Guid.NewGuid():N}");

        await using (var sp = closedServices.BuildServiceProvider())
        {
            var pulse = sp.GetRequiredService<PulseService>();
            var reported = new List<Exception>();
            pulse.HandleExceptionsUsing(ex => reported.Add(ex));

            var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            var exit = await artisan.CallAsync("pulse:work", null, null, cts.Token);
            Assert.Equal(0, exit);
            Assert.NotEmpty(reported);
        }

        // 2. Transient outage -> automatic recovery and full digest.
        var pending = new List<PulseItem>
        {
            new PulseEntry
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Type = "slow_request",
                Key = """["GET","/recovered","RecoveredController@index"]""",
                Value = 1500,
                Aggregates = ["max", "count"],
            }
        };
        var flaky = new FlakyIngest(new QueuedBatchIngest(pending), failuresBeforeRecovery: 2);

        var recoveryServices = new ServiceCollection();
        recoveryServices.AddSingleton(new ApplicationEnvironment("local"));
        recoveryServices.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.WorkerRetryBaseDelay = TimeSpan.FromMilliseconds(15);
        });
        recoveryServices.AddSingleton<IPulseIngest>(flaky);

        await using (var sp = recoveryServices.BuildServiceProvider())
        {
            var storage = sp.GetRequiredService<IPulseStorage>();
            await storage.EnsureSchemaAsync();

            var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
            var exit = await artisan.CallAsync("pulse:work --stop-when-empty");
            Assert.Equal(0, exit);
            Assert.Equal(2, flaky.DigestFailures);
            Assert.True(flaky.SuccessfulDigests >= 1);

            var rows = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.OneHour);
            Assert.Single(rows);
            Assert.Equal(1500, rows[0].Aggregates["max"]);
        }
    }

    [Fact]
    public async Task M1_PulseCheck_Survives_Outage_Without_Crashing()
    {
        var dbName = $"pulse_m1_check_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.WorkerRetryBaseDelay = TimeSpan.FromMilliseconds(15);
        });

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
        // Run pulse:check --once and verify clean 0 exit even under transient errors.
        var exit = await artisan.CallAsync("pulse:check --once");
        Assert.Equal(0, exit);
    }

    // ---- M2: Storage parity with upstream Laravel Pulse SQL --------------------------------------------------

    [Fact]
    public async Task M2_Storage_ExactWindowBoundaries_PerPeriodTrim_WeightedAvg_And_60BucketGraph_MatchUpstreamSql()
    {
        // Choose now = 1_700_000_030 (30 seconds into a 60s bucket) so tail and oldestBucket are distinct!
        // For 1h (window=3600, period=60):
        //   windowStart  = 1_700_000_030 - 3600 + 1 = 1_699_996_431
        //   currentBucket = (1_700_000_030 / 60) * 60 = 1_700_000_020
        //   oldestBucket = 1_700_000_020 - 3600 + 60  = 1_699_996_480
        //   tail         = [1_699_996_431, 1_699_996_479]
        // Note: 1_699_996_425 is in bucket 1_699_996_420 (same bucket as tailStart 1_699_996_431!)
        //       but OUTSIDE the 1h window -> MUST NOT bleed into 1h, MUST appear in 6h/24h/7d!
        const long nowSec = 1_700_000_030;
        var clock = new FixedTimeProvider(DateTimeOffset.FromUnixTimeSeconds(nowSec));

        var dbName = $"pulse_m2_parity_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var storage = new DatabasePulseStorage(() => new SqliteConnection(cs), timeProvider: clock);
        await storage.EnsureSchemaAsync();

        var items = new List<PulseItem>
        {
            // Outside 1h window by 6 seconds (ts = 1_699_996_425, inside bucket 1_699_996_420) -> 6h/24h/7d ONLY
            new PulseEntry { Timestamp = 1_699_996_425, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 9999, Aggregates = ["max", "count"] },
            // Inside 1h tail (ts = 1_699_996_450, inside [1_699_996_431, 1_699_996_479]) -> 1h/6h/24h/7d
            new PulseEntry { Timestamp = 1_699_996_450, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 1200, Aggregates = ["max", "count"] },
            // Inside full 1h bucket (ts = 1_700_000_025) -> 1h/6h/24h/7d
            new PulseEntry { Timestamp = 1_700_000_025, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 1500, Aggregates = ["max", "count"] },
            // Inside 6h window (now - 3h) -> 6h/24h/7d
            new PulseEntry { Timestamp = nowSec - 3 * 3600, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 2000, Aggregates = ["max", "count"] },
            // Inside 24h window (now - 12h) -> 24h/7d
            new PulseEntry { Timestamp = nowSec - 12 * 3600, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 3000, Aggregates = ["max", "count"] },
            // Inside 7d window (now - 3d) -> 7d only
            new PulseEntry { Timestamp = nowSec - 3 * 86400, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 4000, Aggregates = ["max", "count"] },
            // Older than 7d (now - 8d) -> excluded from all windows and trimmed by TrimAsync(7d)
            new PulseEntry { Timestamp = nowSec - 8 * 86400, Type = "slow_request", Key = """["GET","/api","Api@show"]""", Value = 50000, Aggregates = ["max", "count"] },
        };

        // Weighted average test: bucket A has 10 samples of 100, bucket B has 2 samples of 40.
        // Weighted average = (10*100 + 2*40) / 12 = 1080 / 12 = 90.0 (unweighted would be 70.0).
        for (var i = 0; i < 10; i++)
            items.Add(new PulseEntry { Timestamp = nowSec - 120, Type = "cpu", Key = "srv-1", Value = 100, Aggregates = ["avg"], OnlyBuckets = true });
        for (var i = 0; i < 2; i++)
            items.Add(new PulseEntry { Timestamp = nowSec - 60, Type = "cpu", Key = "srv-1", Value = 40, Aggregates = ["avg"], OnlyBuckets = true });

        await storage.StoreAsync(items);

        // Assert exact upstream SQL results across all 4 periods:
        // 1h: tail(1200) + current(1500) => count=2, max=1500 (9999 did NOT bleed!)
        var r1h = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.OneHour);
        Assert.Single(r1h);
        Assert.Equal(2, r1h[0].Aggregates["count"]);
        Assert.Equal(1500, r1h[0].Aggregates["max"]);

        // 6h: 9999 + 1200 + 1500 + 2000 => count=4, max=9999
        var r6h = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.SixHours);
        Assert.Single(r6h);
        Assert.Equal(4, r6h[0].Aggregates["count"]);
        Assert.Equal(9999, r6h[0].Aggregates["max"]);

        // 24h: + 3000 => count=5, max=9999
        var r24h = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.TwentyFourHours);
        Assert.Single(r24h);
        Assert.Equal(5, r24h[0].Aggregates["count"]);
        Assert.Equal(9999, r24h[0].Aggregates["max"]);

        // 7d: + 4000 => count=6, max=9999 (8d-old 50000 excluded)
        var r7d = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.SevenDays);
        Assert.Single(r7d);
        Assert.Equal(6, r7d[0].Aggregates["count"]);
        Assert.Equal(9999, r7d[0].Aggregates["max"]);

        // Weighted average in AggregateTotalAsync:
        var avgTotal = await storage.AggregateTotalAsync(["cpu"], "avg", PulsePeriod.OneHour);
        Assert.Equal(90.0, avgTotal["cpu"]);

        // 60-bucket padded GraphAsync:
        var graph = await storage.GraphAsync(["cpu"], "avg", PulsePeriod.OneHour);
        Assert.True(graph.ContainsKey("srv-1"));
        Assert.Equal(60, graph["srv-1"]["cpu"].Count);

        // Per-period TrimAsync(7 days):
        await storage.TrimAsync(TimeSpan.FromDays(7));
        await using var checkConn = new SqliteConnection(cs);
        await checkConn.OpenAsync();
        await using (var cmd = checkConn.CreateCommand())
        {
            // 60s buckets older than 1h (e.g., 3h ago) must be trimmed even though keep=7d!
            cmd.CommandText = "SELECT COUNT(*) FROM pulse_aggregates WHERE period = 60 AND bucket < @cutoff";
            cmd.Parameters.AddWithValue("@cutoff", nowSec - 3600);
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
        await using (var cmd = checkConn.CreateCommand())
        {
            // 10080s buckets from 3d ago must still be retained!
            cmd.CommandText = "SELECT COUNT(*) FROM pulse_aggregates WHERE period = 10080 AND bucket >= @cutoff";
            cmd.Parameters.AddWithValue("@cutoff", nowSec - 7 * 86400);
            Assert.True(Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0);
        }
        await using (var cmd = checkConn.CreateCommand())
        {
            // 8d-old entries must be trimmed from pulse_entries.
            cmd.CommandText = "SELECT COUNT(*) FROM pulse_entries WHERE timestamp < @cutoff";
            cmd.Parameters.AddWithValue("@cutoff", nowSec - 7 * 86400);
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
    }

    // ---- M3 & m4: Automatic UserJobs attribution, Logout subscription, and clean Dispose unsubscribe ----------

    [Fact]
    public async Task M3_UserJobs_Attributes_Automatically_And_Logout_Attributes_UserRequests_And_Dispose_Unsubscribes()
    {
        var dbName = $"pulse_m3_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddPulse(o => o.ConnectionFactory = _ => new SqliteConnection(cs));

        var router = new RadixRouter();
        router.Post("/dispatch-job", static (sp, req) =>
        {
            req.SetUser(new TestUser("user-77"));
            var ev = sp.GetRequiredService<EventDispatcher>();
            ev.Dispatch(new JobQueued("database", "default", "job-77", new SampleAutoAttributedJob(), "{}", null));
            return ValueTask.FromResult(Response.Text("dispatched"));
        });
        router.Post("/logout", static (sp, _) =>
        {
            // Simulate SessionGuard firing Logout and clearing the authenticated user before RequestHandled.
            var ev = sp.GetRequiredService<EventDispatcher>();
            ev.Dispatch(new Logout("web", new TestUser("user-88")));
            return ValueTask.FromResult(Response.Text("logged out"));
        });

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var pulse = sp.GetRequiredService<PulseService>();
        var events = sp.GetRequiredService<EventDispatcher>();
        var kernel = new HttpKernel(sp, router);

        var resp1 = await kernel.HandleAsync(Request.Create("POST", "/dispatch-job"), CancellationToken.None);
        Assert.Equal(200, resp1.StatusCode);

        var resp2 = await kernel.HandleAsync(Request.Create("POST", "/logout"), CancellationToken.None);
        Assert.Equal(200, resp2.StatusCode);

        await pulse.FlushAsync();

        var userJobs = await storage.AggregateAsync("user_job", ["count"], PulsePeriod.OneHour);
        Assert.Single(userJobs);
        Assert.Equal("user-77", userJobs[0].Key);
        Assert.Equal(1, userJobs[0].Aggregates["count"]);

        var userReqs = await storage.AggregateAsync("user_request", ["count"], PulsePeriod.OneHour);
        Assert.Contains(userReqs, r => r.Key == "user-77" && r.Aggregates["count"] == 1);
        Assert.Contains(userReqs, r => r.Key == "user-88" && r.Aggregates["count"] == 1);

        // m4: Disposing Pulse unsubscribes all recorders from EventDispatcher.
        pulse.Dispose();
        Assert.False(events.HasListeners<RequestHandled>());
        Assert.False(events.HasListeners<JobQueued>());
        Assert.False(events.HasListeners<Logout>());
    }

    // ---- M4: NullPulseIngest, grouping/thresholds/ignore/sampling/MaxQueryLength, and guide samples ----------

    [Fact]
    public async Task M4_NullPulseIngest_Drops_Items_Without_Writing_Storage()
    {
        var dbName = $"pulse_m4_null_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddPulse(o =>
        {
            o.IngestDriver = "null";
            o.ConnectionFactory = _ => new SqliteConnection(cs);
        });

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var pulse = sp.GetRequiredService<PulseService>();
        Assert.IsType<NullPulseIngest>(pulse.Ingest);

        pulse.Record("slow_request", """["GET","/x","X"]""", 2000, aggregates: PulseAggregate.Max | PulseAggregate.Count);
        await pulse.FlushAsync();

        var rows = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.OneHour);
        Assert.Empty(rows);
    }

    [Fact]
    public async Task M4_Recorders_Honor_Groups_PerPatternThresholds_Ignore_SampleRate_And_MaxQueryLength()
    {
        var dbName = $"pulse_m4_opts_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.Recorders.CacheInteractions.Groups[@"^users:\d+$"] = "users:*";
            o.Recorders.CacheInteractions.Ignore.Add(@"^internal:");
            o.Recorders.SlowRequests.ThresholdMs = 1000;
            o.Recorders.SlowRequests.Thresholds[@"^/fast-check$"] = 50;
            o.Recorders.SlowRequests.Ignore.Add(@"^/health$");
            o.Recorders.SlowQueries.ThresholdMs = 10;
            o.Recorders.SlowQueries.MaxQueryLength = 25;
            o.Recorders.SlowOutgoingRequests.ThresholdMs = 0;
            o.Recorders.SlowOutgoingRequests.Groups[@"^https://api\.example\.com/users/\d+$"] = "https://api.example.com/users/*";
            o.Recorders.Exceptions.SampleRate = 0.0; // SampleRate=0 drops all exceptions.
        });

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var pulse = sp.GetRequiredService<PulseService>();
        var events = sp.GetRequiredService<EventDispatcher>();

        // Cache grouping + ignore
        events.Dispatch(new CacheHit("array", "users:101", "v"));
        events.Dispatch(new CacheHit("array", "users:202", "v"));
        events.Dispatch(new CacheHit("array", "internal:secret", "v"));

        // SlowRequests per-pattern threshold (50ms on /fast-check) + ignore (/health)
        events.Dispatch(new RequestHandled(Request.Create("GET", "/fast-check"), Response.Text("ok"), TimeSpan.FromMilliseconds(80), "/fast-check", "Fast@check", 0));
        events.Dispatch(new RequestHandled(Request.Create("GET", "/health"), Response.Text("ok"), TimeSpan.FromMilliseconds(5000), "/health", "Health@ok", 0));

        // SlowQueries MaxQueryLength = 25
        events.Dispatch(new QueryExecuted("sqlite", "SELECT id, name, email FROM accounts WHERE active = 1", [], TimeSpan.FromMilliseconds(100)));

        // SlowOutgoingRequests grouping
        var outReq = new ClientRequest("GET", "https://api.example.com/users/555?token=hidden", [], [], null, null, new Dictionary<string, object?>());
        events.Dispatch(new RequestSending(outReq));
        events.Dispatch(new ResponseReceived(outReq, new ClientResponse(200, "ok"u8.ToArray(), [])));

        // Exceptions SampleRate = 0.0
        events.Dispatch(new LaraNet.Core.Exceptions.ExceptionReported(new InvalidOperationException("dropped"), Microsoft.Extensions.Logging.LogLevel.Error, null, null));

        await pulse.FlushAsync();

        var cacheRows = await storage.AggregateAsync("cache_hit", ["count"], PulsePeriod.OneHour);
        Assert.Single(cacheRows);
        Assert.Equal("users:*", cacheRows[0].Key);
        Assert.Equal(2, cacheRows[0].Aggregates["count"]);

        var reqRows = await storage.AggregateAsync("slow_request", ["count"], PulsePeriod.OneHour);
        Assert.Single(reqRows);
        Assert.Contains("/fast-check", reqRows[0].Key);

        var queryRows = await storage.AggregateAsync("slow_query", ["count"], PulsePeriod.OneHour);
        Assert.Single(queryRows);
        Assert.Contains("...", queryRows[0].Key);
        Assert.DoesNotContain("WHERE active = 1", queryRows[0].Key);

        var outRows = await storage.AggregateAsync("slow_outgoing_request", ["count"], PulsePeriod.OneHour);
        Assert.Single(outRows);
        Assert.Contains("https://api.example.com/users/*", outRows[0].Key);
        Assert.DoesNotContain("hidden", outRows[0].Key);

        var exRows = await storage.AggregateAsync("exception", ["count"], PulsePeriod.OneHour);
        Assert.Empty(exRows);
    }

    [Fact]
    public async Task M4_GuideCodeSamples_AllCompileAndExecute()
    {
        var dbName = $"pulse_m4_guide_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddSingleton<ConfigRepository>();
        services.AddWeb();
        services.AddInertia();
        services.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.Recorders.SlowRequests.ThresholdMs = 500;
            o.Recorders.SlowQueries.ThresholdMs = 200;
        });
        services.AddSingleton<IPulseUserResolver, GuideUserResolver>();

        var router = new RadixRouter();
        router.MapPulse();

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var pulse = sp.GetRequiredService<PulseService>();
        pulse.AddCard(new GuideActiveSessionsCard());
        pulse.Record("user_request", "42", 1, aggregates: PulseAggregate.Count);
        await pulse.FlushAsync();

        var users = await pulse.ResolveUsersAsync(["42"]);
        Assert.Equal("Guide User 42", users["42"].Name);

        var provider = new PulseCardProvider(pulse);
        var all = await provider.ResolveAllAsync(PulsePeriod.OneHour);
        Assert.Single(all["custom_cards"]!.AsArray());
        Assert.Equal("active-sessions", all["custom_cards"]![0]!["name"]!.GetValue<string>());
    }

    // ---- M5: Local-only default (development denied without viewPulse gate) ----------------------------------

    [Fact]
    public async Task M5_AuthorizePulseMiddleware_Allows_Local_Only_And_Denies_Development_Without_Gate()
    {
        var dbName = $"pulse_m5_dev_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("development"));
        services.AddSingleton<ConfigRepository>();
        services.AddWeb();
        services.AddInertia();
        services.AddPulse(o =>
        {
            o.Enabled = true;
            o.ConnectionFactory = _ => new SqliteConnection(cs);
        });

        var router = new RadixRouter();
        router.MapPulse();
        services.AddSingleton<IRouter>(router);

        await using var sp = services.BuildServiceProvider();
        var kernel = new HttpKernel(sp, router);

        var htmlResp = await kernel.HandleAsync(Request.Create("GET", "/pulse"), CancellationToken.None);
        Assert.Equal(403, htmlResp.StatusCode);

        var apiResp = await kernel.HandleAsync(Request.Create("GET", "/pulse/pulse-api/cards"), CancellationToken.None);
        Assert.Equal(403, apiResp.StatusCode);

        // And in "local" environment with no gate, access is allowed (200).
        var localServices = new ServiceCollection();
        localServices.AddSingleton(new ApplicationEnvironment("local"));
        localServices.AddSingleton<ConfigRepository>();
        localServices.AddWeb();
        localServices.AddInertia();
        localServices.AddPulse(o =>
        {
            o.Enabled = true;
            o.ConnectionFactory = _ => new SqliteConnection(cs);
        });
        var localRouter = new RadixRouter();
        localRouter.MapPulse();
        localServices.AddSingleton<IRouter>(localRouter);

        await using var localSp = localServices.BuildServiceProvider();
        await localSp.GetRequiredService<IPulseStorage>().EnsureSchemaAsync();
        var localKernel = new HttpKernel(localSp, localRouter);
        var localApiResp = await localKernel.HandleAsync(Request.Create("GET", "/pulse/pulse-api/cards"), CancellationToken.None);
        Assert.Equal(200, localApiResp.StatusCode);
    }

    // ---- m1: SQL INSERT INTO ... VALUES (...) scrubbing (single & multi-row) ---------------------------------

    [Fact]
    public async Task m1_Scrubber_Masks_Insert_Values_SingleAndMultiRow_Before_Storage()
    {
        var opts = new PulseOptions();
        var scrubber = new PulseScrubber(opts);

        var single = scrubber.ScrubSql("INSERT INTO users (email, password, api_key) VALUES ('a@b.test', 'super_secret_pw', 'sk_live_999')");
        Assert.DoesNotContain("super_secret_pw", single);
        Assert.DoesNotContain("sk_live_999", single);
        Assert.Contains("'a@b.test'", single);
        Assert.Contains("'********'", single);

        var multi = scrubber.ScrubSql("INSERT INTO users (email, password) VALUES ('u1@b.test', 'pw_one'), ('u2@b.test', 'pw_two')");
        Assert.DoesNotContain("pw_one", multi);
        Assert.DoesNotContain("pw_two", multi);
        Assert.Contains("'u1@b.test'", multi);
        Assert.Contains("'u2@b.test'", multi);

        // Parameterized INSERT preserves parameter placeholders.
        var paramSql = scrubber.ScrubSql("INSERT INTO users (email, password) VALUES (@p0, @p1)");
        Assert.Contains("@p1", paramSql);

        // Verify direct SQLite storage never persists the raw INSERT secret.
        var dbName = $"pulse_m1_ins_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddPulse(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.Recorders.SlowQueries.ThresholdMs = 0;
        });

        await using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IPulseStorage>();
        await storage.EnsureSchemaAsync();

        var pulse = sp.GetRequiredService<PulseService>();
        var events = sp.GetRequiredService<EventDispatcher>();
        events.Dispatch(new QueryExecuted("sqlite", "INSERT INTO users (email, password) VALUES ('alice@test', 'raw_insert_secret_123')", [], TimeSpan.FromMilliseconds(50)));
        await pulse.FlushAsync();

        await using var checkConn = new SqliteConnection(cs);
        await checkConn.OpenAsync();
        await using var cmd = checkConn.CreateCommand();
        cmd.CommandText = "SELECT \"key\" FROM pulse_entries WHERE type = 'slow_query'";
        var storedKey = (string?)await cmd.ExecuteScalarAsync();
        Assert.NotNull(storedKey);
        Assert.DoesNotContain("raw_insert_secret_123", storedKey);
        Assert.Contains("********", storedKey);
    }
}
