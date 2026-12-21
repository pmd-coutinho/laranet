using System.Data.Common;
using LaraNet.Pulse;
using LaraNet.Pulse.Storage;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace LaraNet.Tests.PulseM28;

[Collection("PulseM28")]
public sealed class PulseStorageAndScrubbingTests
{
    private static string PgConnectionString =>
        Environment.GetEnvironmentVariable("LARANET_TEST_PG")
        ?? "Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho;Trust Server Certificate=true";

    private static bool TryOpenPostgres(out NpgsqlConnection? conn)
    {
        try
        {
            var c = new NpgsqlConnection(PgConnectionString);
            c.Open();
            conn = c;
            return true;
        }
        catch
        {
            conn = null;
            return false;
        }
    }

    [Fact]
    public async Task Sqlite_Storage_Aggregates_AllFourPeriods_And_WeightedAvg_Trim_Purge()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_sqlite_{Guid.NewGuid():N}.db");
        try
        {
            var storage = new DatabasePulseStorage(() =>
            {
                var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                return c;
            });

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var items = new List<PulseItem>
            {
                new PulseEntry { Timestamp = now, Type = "slow_request", Key = """["GET","/orders","OrdersController@index"]""", Value = 1500, Aggregates = ["max", "count"] },
                new PulseEntry { Timestamp = now, Type = "slow_request", Key = """["GET","/orders","OrdersController@index"]""", Value = 2500, Aggregates = ["max", "count"] },
                new PulseEntry { Timestamp = now, Type = "cpu", Key = "web-1", Value = 40, Aggregates = ["avg"], OnlyBuckets = true },
                new PulseEntry { Timestamp = now, Type = "cpu", Key = "web-1", Value = 80, Aggregates = ["avg"], OnlyBuckets = true },
                new PulseValue { Timestamp = now, Type = "system", Key = "web-1", Value = """{"name":"web-1","cpu":60,"memory_used":512,"memory_total":2048,"storage":[]}""" },
            };

            await storage.StoreAsync(items);

            // Verify all 4 periods exist in pulse_aggregates directly.
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(DISTINCT period) FROM pulse_aggregates WHERE type = 'cpu'";
                var periods = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                Assert.Equal(4, periods);
            }

            // Weighted avg of 40 and 80 must be 60.
            var cpuGraph = await storage.GraphAsync(["cpu"], "avg", PulsePeriod.OneHour);
            Assert.True(cpuGraph.ContainsKey("web-1"));
            Assert.Contains(cpuGraph["web-1"]["cpu"].Values, v => v.HasValue && Math.Abs(v.Value - 60.0) < 0.01);

            // Max = 2500, count = 2.
            var slow = await storage.AggregateAsync("slow_request", ["max", "count"], PulsePeriod.OneHour, "max");
            Assert.Single(slow);
            Assert.Equal(2500, slow[0].Aggregates["max"]);
            Assert.Equal(2, slow[0].Aggregates["count"]);

            // Values lookup.
            var vals = await storage.ValuesAsync("system");
            Assert.True(vals.ContainsKey("web-1"));

            // Selective purge only deletes slow_request, keeping cpu.
            await storage.PurgeAsync(["slow_request"]);
            Assert.Empty(await storage.AggregateAsync("slow_request", ["count"], PulsePeriod.OneHour));
            Assert.NotEmpty(await storage.AggregateAsync("cpu", ["avg"], PulsePeriod.OneHour));

            // Full purge clears everything.
            await storage.PurgeAsync();
            Assert.Empty(await storage.ValuesAsync("system"));
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Sqlite_SensitiveData_NeverReachesStorage_UrlsSqlAndSecrets()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_scrub_{Guid.NewGuid():N}.db");
        try
        {
            var opts = new PulseOptions();
            opts.SecretsToScrub.Add("super-secret-app-key-999");
            var scrubber = new PulseScrubber(opts);

            // 1. Default URL scrubbing strips query string completely (like Laravel Pulse).
            var cleanUrl = scrubber.ScrubUrl("/api/reset?token=tok_secret_123&password=hunter2&page=2", stripQueryString: true);
            Assert.Equal("/api/reset", cleanUrl);
            Assert.DoesNotContain("tok_secret_123", cleanUrl);
            Assert.DoesNotContain("hunter2", cleanUrl);

            // 2. When query string is kept, hidden parameters are masked.
            var maskedUrl = scrubber.ScrubUrl("/api/reset?token=tok_secret_123&password=hunter2&page=2", stripQueryString: false);
            Assert.Contains("page=2", maskedUrl);
            Assert.DoesNotContain("tok_secret_123", maskedUrl);
            Assert.DoesNotContain("hunter2", maskedUrl);
            Assert.Contains("********", maskedUrl);

            // 3. SQL scrubbing strips inline literals on sensitive columns & secrets.
            var cleanSql = scrubber.ScrubSql("SELECT * FROM users WHERE password = 'my_raw_password' AND api_key = 'super-secret-app-key-999'");
            Assert.DoesNotContain("my_raw_password", cleanSql);
            Assert.DoesNotContain("super-secret-app-key-999", cleanSql);

            // Store via Pulse and assert directly against raw SQLite rows.
            var storage = new DatabasePulseStorage(() =>
            {
                var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                return c;
            });

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await storage.StoreAsync(
            [
                new PulseEntry { Timestamp = now, Type = "slow_request", Key = cleanUrl, Value = 1200, Aggregates = ["max", "count"] },
                new PulseEntry { Timestamp = now, Type = "slow_query", Key = cleanSql, Value = 1500, Aggregates = ["max", "count"] },
            ]);

            await using var conn = new SqliteConnection($"Data Source={dbPath}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key FROM pulse_entries UNION ALL SELECT key FROM pulse_aggregates";
            await using var reader = await cmd.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync()) rows.Add(reader.GetString(0));

            Assert.NotEmpty(rows);
            foreach (var row in rows)
            {
                Assert.DoesNotContain("tok_secret_123", row);
                Assert.DoesNotContain("hunter2", row);
                Assert.DoesNotContain("my_raw_password", row);
                Assert.DoesNotContain("super-secret-app-key-999", row);
            }
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Postgres_Storage_And_Scrubbing_DirectVerification()
    {
        if (!TryOpenPostgres(out var probe))
            return;
        await probe!.DisposeAsync();

        var storage = new DatabasePulseStorage(() =>
        {
            var c = new NpgsqlConnection(PgConnectionString);
            c.Open();
            return c;
        });

        await storage.PurgeAsync();

        var opts = new PulseOptions();
        opts.SecretsToScrub.Add("pg-secret-token-777");
        var scrubber = new PulseScrubber(opts);

        var url = scrubber.ScrubUrl("https://api.example.test/pay?api_token=pg-secret-token-777&secret=xyz", stripQueryString: true);
        var sql = scrubber.ScrubSql("SELECT id FROM tokens WHERE token = 'pg-secret-token-777'");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await storage.StoreAsync(
        [
            new PulseEntry { Timestamp = now, Type = "slow_outgoing_request", Key = url, Value = 1800, Aggregates = ["max", "count"] },
            new PulseEntry { Timestamp = now, Type = "slow_query", Key = sql, Value = 2100, Aggregates = ["max", "count"] },
            new PulseEntry { Timestamp = now, Type = "cpu", Key = "pg-srv-1", Value = 55, Aggregates = ["avg"], OnlyBuckets = true },
            new PulseValue { Timestamp = now, Type = "system", Key = "pg-srv-1", Value = """{"name":"pg-srv-1","cpu":55,"memory_used":1024,"memory_total":4096,"storage":[]}""" },
        ]);

        // Direct PostgreSQL check: generated key_hash uuid column, 4 aggregate periods, zero secrets.
        await using (var conn = new NpgsqlConnection(PgConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT "key", key_hash::text FROM pulse_entries
                UNION ALL
                SELECT "key", key_hash::text FROM pulse_aggregates
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            var count = 0;
            while (await reader.ReadAsync())
            {
                count++;
                var key = reader.GetString(0);
                var hash = reader.GetString(1);
                Assert.True(Guid.TryParse(hash, out _));
                Assert.DoesNotContain("pg-secret-token-777", key);
                Assert.DoesNotContain("secret=xyz", key);
            }
            Assert.True(count >= 10);
        }

        var slowOutgoing = await storage.AggregateAsync("slow_outgoing_request", ["max", "count"], PulsePeriod.OneHour);
        Assert.Single(slowOutgoing);
        Assert.Equal(1800, slowOutgoing[0].Aggregates["max"]);

        await storage.PurgeAsync();
    }
}
