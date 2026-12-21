using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Telescope;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using LaraNet.Telescope.Watchers;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace LaraNet.Tests.TelescopeM28;

[Collection("TelescopeM28")]
public sealed class TelescopePerformanceAndBatchingTests
{
    private sealed class CapturingRepository : IEntriesRepository
    {
        public List<IncomingEntry> Stored { get; } = [];
        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StoreAsync(IReadOnlyList<IncomingEntry> entries, CancellationToken ct = default)
        {
            lock (Stored) Stored.AddRange(entries);
            return Task.CompletedTask;
        }
        public Task UpdateAsync(IReadOnlyList<EntryUpdate> updates, CancellationToken ct = default) => Task.CompletedTask;
        public Task<EntryResult?> FindAsync(Guid uuid, CancellationToken ct = default) => Task.FromResult<EntryResult?>(null);
        public Task<IReadOnlyList<EntryResult>> GetAsync(string? type, EntryQueryOptions options, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EntryResult>>([]);
        public Task<IReadOnlyList<EntryResult>> GetBatchAsync(Guid batchId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EntryResult>>([]);
        public Task<IReadOnlyList<string>> GetMonitoredTagsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task MonitorTagAsync(string tag, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopMonitoringTagAsync(string tag, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> IsMonitoringAsync(IEnumerable<string> tags, CancellationToken ct = default) => Task.FromResult(false);
        public Task<int> PruneAsync(DateTimeOffset before, bool keepExceptions, CancellationToken ct = default) => Task.FromResult(0);
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ResolveExceptionAsync(Guid uuid, DateTimeOffset resolvedAt, CancellationToken ct = default) => Task.FromResult(false);
    }

    private static LaraNet.Telescope.Telescope CreateTelescope(TelescopeOptions options, IEntriesRepository repo)
    {
        var buffer = new TelescopeBuffer(repo, options);
        var scrubber = new TelescopeScrubber(options);
        return new LaraNet.Telescope.Telescope(options, buffer, scrubber, repo, enabled: true);
    }

    [Fact]
    public async Task OffThread_RequestSnapshot_Produces_Identical_Scrubbing_To_Synchronous_Path()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions
        {
            Enabled = true,
            Watchers = { Request = { Enabled = true, SizeLimitKb = 64 } },
        };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "POST";
        httpCtx.Request.Path = "/api/v1/auth/login";
        httpCtx.Request.QueryString = new QueryString("?token=supersecret&page=2");
        httpCtx.Request.ContentType = "application/json";
        httpCtx.Request.Headers["Authorization"] = "Bearer eyJhbGciOiJIUzI1NiJ9.secret.sig";
        httpCtx.Request.Headers["Cookie"] = "session=secret-cookie";
        httpCtx.Request.Headers["X-Custom"] = "ok-value";
        var reqJson = """{"email":"alice@example.com","password":"my-secret-password","nested":{"secret":"s3cr3t","note":"Bearer my-inline-token"}}""";
        httpCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(reqJson));

        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);

        var respObj = new JsonObject
        {
            ["id"] = 42,
            ["access_token"] = "tok-12345",
            ["profile"] = new JsonObject { ["name"] = "Alice", ["password"] = "hidden" },
        };
        var resp = Response.Json(respObj, 200)
            .WithHeader("Set-Cookie", "sid=secret-resp-cookie")
            .WithHeader("X-Trace", "trace-1");

        events.Dispatch(new RequestStarting(req));
        events.Dispatch(new RequestHandled(req, resp, TimeSpan.FromMilliseconds(12.34), "/api/v1/auth/login", "AuthController@login", 1024 * 1024));

        await telescope.FlushAsync();

        var entry = Assert.Single(repo.Stored);
        Assert.Equal(EntryType.Request, entry.Type);

        var json = entry.GetContentJson();
        Assert.DoesNotContain("my-secret-password", json);
        Assert.DoesNotContain("s3cr3t", json);
        Assert.DoesNotContain("my-inline-token", json);
        Assert.DoesNotContain("tok-12345", json);
        Assert.DoesNotContain("supersecret", json);
        Assert.DoesNotContain("secret-cookie", json);
        Assert.DoesNotContain("secret-resp-cookie", json);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", json);

        var parsed = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("POST", parsed["method"]!.GetValue<string>());
        Assert.Equal(200, parsed["response_status"]!.GetValue<int>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["headers"]!["authorization"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["headers"]!["cookie"]!.GetValue<string>());
        Assert.Equal("ok-value", parsed["headers"]!["x-custom"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["response_headers"]!["set-cookie"]!.GetValue<string>());
        Assert.Equal("trace-1", parsed["response_headers"]!["x-trace"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["payload"]!["password"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["payload"]!["nested"]!["secret"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["response"]!["access_token"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, parsed["response"]!["profile"]!["password"]!.GetValue<string>());
        Assert.Equal("Alice", parsed["response"]!["profile"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task OffThread_QuerySnapshot_Scrubs_Any_All_Some_PgArrays_And_Sqlite_JsonEach()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions
        {
            Enabled = true,
            Watchers = { Query = { Enabled = true, SlowMs = 50 } },
        };
        var telescope = CreateTelescope(options, repo);
        new QueryWatcher().Register(telescope, events);

        events.Dispatch(new QueryExecuted(
            "pgsql",
            "SELECT * FROM users WHERE password = ANY(@p0) AND token = SOME(@p1) AND api_key = ALL(@p2) AND name = @p3",
            [
                new QueryParameter("@p0", "secret-any", "String"),
                new QueryParameter("@p1", "secret-some", "String"),
                new QueryParameter("@p2", "secret-all", "String"),
                new QueryParameter("@p3", "Alice", "String"),
            ],
            TimeSpan.FromMilliseconds(75),
            Exception: null));

        events.Dispatch(new QueryExecuted(
            "sqlite",
            "SELECT * FROM users WHERE secret_key IN (SELECT value FROM json_each(@p0))",
            [new QueryParameter("@p0", "[\"top-secret\"]", "String")],
            TimeSpan.FromMilliseconds(5),
            Exception: null));

        await telescope.FlushAsync();

        Assert.Equal(2, repo.Stored.Count);

        var pgJson = repo.Stored[0].GetContentJson();
        Assert.DoesNotContain("secret-any", pgJson);
        Assert.DoesNotContain("secret-some", pgJson);
        Assert.DoesNotContain("secret-all", pgJson);
        Assert.Contains("Alice", pgJson);
        Assert.Contains("slow", repo.Stored[0].Tags);

        var sqliteJson = repo.Stored[1].GetContentJson();
        Assert.DoesNotContain("top-secret", sqliteJson);
        Assert.DoesNotContain("slow", repo.Stored[1].Tags);
    }

    [Fact]
    public async Task Full_Buffer_Drops_Before_Capturing_Request_Or_Query()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions
        {
            Enabled = true,
            BufferCapacity = 2,
            FlushInterval = TimeSpan.FromMinutes(10),
        };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);
        new QueryWatcher().Register(telescope, events);

        // Fill the 2-slot buffer.
        telescope.Record(IncomingEntry.Make(EntryType.Log, new JsonObject { ["message"] = "1" }));
        telescope.Record(IncomingEntry.Make(EntryType.Log, new JsonObject { ["message"] = "2" }));
        Assert.True(telescope.Buffer.IsFull);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "GET";
        httpCtx.Request.Path = "/api/v1/posts";
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        var bigBody = new string('x', 32 * 1024);
        var resp = Response.Text(bigBody, 200).WithHeader("Content-Type", "application/json");

        events.Dispatch(new RequestHandled(req, resp, TimeSpan.FromMilliseconds(1), "/api/v1/posts", "PostController@index", 0));
        events.Dispatch(new QueryExecuted("pgsql", "SELECT 1", [], TimeSpan.FromMilliseconds(1), null));

        Assert.Equal(2, telescope.Buffer.DroppedEntries);
        await telescope.FlushAsync();
        Assert.Equal(2, repo.Stored.Count);
    }

    [Fact]
    public async Task Batched_StoreAsync_Sqlite_Stores_Large_Chunk_Tags_And_Exception_Deduplication()
    {
        var dbName = $"telescope_batch_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var repo = new AdoNetEntriesRepository(() => new SqliteConnection(cs));
        await repo.EnsureSchemaAsync();

        var batchId = Guid.NewGuid();
        var entries = new List<IncomingEntry>(350);
        for (var i = 0; i < 347; i++)
        {
            var e = IncomingEntry.Make(EntryType.Request, new JsonObject { ["uri"] = $"/item/{i}", ["method"] = "GET" })
                .WithTag("batch-test")
                .WithTag("batch-test") // duplicate tag on same entry
                .WithTag($"idx:{i}");
            e.BatchId = batchId;
            entries.Add(e);
        }

        // Three duplicate exceptions in the same batch: only the last should display on index.
        const string exHash = "dup-ex-family-01";
        for (var i = 0; i < 3; i++)
        {
            var ex = IncomingEntry.Make(EntryType.Exception, new JsonObject { ["message"] = $"boom-{i}" })
                .WithFamilyHash(exHash);
            ex.BatchId = batchId;
            entries.Add(ex);
        }

        await repo.StoreAsync(entries);

        await using (var countCmd = keepAlive.CreateCommand())
        {
            countCmd.CommandText = "SELECT COUNT(*) FROM telescope_entries WHERE batch_id = @bid";
            countCmd.Parameters.AddWithValue("@bid", batchId.ToString("D"));
            Assert.Equal(350L, Convert.ToInt64(await countCmd.ExecuteScalarAsync()));
        }

        var indexExceptions = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions { Limit = 10 });
        var shown = Assert.Single(indexExceptions);
        Assert.Equal("boom-2", shown.Content["message"]!.GetValue<string>());

        var tagged = await repo.GetAsync(EntryType.Request, new EntryQueryOptions { Tag = "idx:346", Limit = 5 });
        var lastReq = Assert.Single(tagged);
        Assert.Contains("batch-test", lastReq.Tags);
        Assert.Equal(2, lastReq.Tags.Count);

        // Storing a 4th exception in a subsequent batch hides the previous one too.
        var ex4 = IncomingEntry.Make(EntryType.Exception, new JsonObject { ["message"] = "boom-3" })
            .WithFamilyHash(exHash);
        await repo.StoreAsync([ex4]);

        var indexAfter = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions { Limit = 10 });
        var shownAfter = Assert.Single(indexAfter);
        Assert.Equal("boom-3", shownAfter.Content["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Batched_StoreAsync_Postgres_Stores_MultiChunk_Entries_Tags_And_Exception_Deduplication()
    {
        var cs = "Host=127.0.0.1;Port=5432;Username=pedrocoutinho;Database=laranet_test";
        try
        {
            await using var probe = new NpgsqlConnection(cs);
            await probe.OpenAsync();
        }
        catch
        {
            return;
        }

        var repo = new AdoNetEntriesRepository(() => new NpgsqlConnection(cs));
        await repo.EnsureSchemaAsync();

        var batchId = Guid.NewGuid();
        var exHash = $"pg-dup-{Guid.NewGuid():N}"[..16];
        var uniqueTag = $"pgbatch:{batchId:N}";
        var entries = new List<IncomingEntry>(255);
        for (var i = 0; i < 253; i++)
        {
            var e = IncomingEntry.Make(EntryType.Request, new JsonObject { ["uri"] = $"/pg/{i}", ["method"] = "GET" })
                .WithTag(uniqueTag)
                .WithTag(uniqueTag);
            e.BatchId = batchId;
            entries.Add(e);
        }
        for (var i = 0; i < 2; i++)
        {
            var ex = IncomingEntry.Make(EntryType.Exception, new JsonObject { ["message"] = $"pg-boom-{i}" })
                .WithFamilyHash(exHash);
            ex.BatchId = batchId;
            entries.Add(ex);
        }

        try
        {
            await repo.StoreAsync(entries);

            await using (var countConn = new NpgsqlConnection(cs))
            {
                await countConn.OpenAsync();
                await using var countCmd = countConn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM telescope_entries WHERE batch_id = @bid";
                countCmd.Parameters.AddWithValue("@bid", batchId.ToString("D"));
                Assert.Equal(255L, Convert.ToInt64(await countCmd.ExecuteScalarAsync()));

                await using var tagCountCmd = countConn.CreateCommand();
                tagCountCmd.CommandText = "SELECT COUNT(*) FROM telescope_entries_tags WHERE tag = @tag";
                tagCountCmd.Parameters.AddWithValue("@tag", uniqueTag);
                Assert.Equal(253L, Convert.ToInt64(await tagCountCmd.ExecuteScalarAsync()));
            }

            var shownEx = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions { Limit = 50 });
            var matching = shownEx.Where(x => x.BatchId == batchId && x.ShouldDisplayOnIndex).ToList();
            var only = Assert.Single(matching);
            Assert.Equal("pg-boom-1", only.Content["message"]!.GetValue<string>());
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(cs);
            await cleanup.OpenAsync();
            await using var cmd = cleanup.CreateCommand();
            cmd.CommandText = "DELETE FROM telescope_entries WHERE batch_id = @bid";
            cmd.Parameters.AddWithValue("@bid", batchId.ToString("D"));
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task EventWatcher_IgnoreFrameworkEvents_Default_Does_Not_Activate_Framework_Event_FastPaths()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions
        {
            Enabled = true,
            IgnoreFrameworkEvents = true,
        };
        var telescope = CreateTelescope(options, repo);
        new EventWatcher().Register(telescope, events);

        // Framework events should NOT report HasListeners=true just because EventWatcher is registered.
        Assert.False(events.HasListeners<RequestStarting>());
        Assert.False(events.HasListeners<RequestHandled>());
        Assert.False(events.HasListeners<ModelHydrated>());

        // User/app events ARE still observed.
        events.Dispatch(new CustomDomainEvent("order-placed"));
        await telescope.FlushAsync();

        var entry = Assert.Single(repo.Stored);
        Assert.Equal(EntryType.Event, entry.Type);
        Assert.Contains(nameof(CustomDomainEvent), entry.Content["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Invalid_Utf8_Json_Does_Not_Drop_Batch_Or_Throw_On_Flush_Or_Shutdown_And_Scrubs_Secrets()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions { Enabled = true, BufferCapacity = 64, ChunkSize = 64 };
        options.SecretsToScrub.Add("literal-utf8-secret");
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        // First: a valid request in the same batch.
        var validCtx = new DefaultHttpContext();
        validCtx.Request.Method = "POST";
        validCtx.Request.Path = "/api/valid";
        validCtx.Request.ContentType = "application/json";
        validCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"ok":true}"""));
        var validReq = new Request();
        validReq.Initialize(validCtx.Request, CancellationToken.None);
        events.Dispatch(new RequestHandled(validReq, Response.Json(new { status = "ok" }, 200), TimeSpan.FromMilliseconds(1), "/api/valid", "C@valid", 0));

        // Second: invalid UTF-8 bytes inside a JSON string alongside secrets.
        var badBytes = new List<byte>();
        badBytes.AddRange(Encoding.UTF8.GetBytes("""{"a":"""));
        badBytes.Add((byte)'"');
        badBytes.Add(0xFF);
        badBytes.Add(0xFE);
        badBytes.Add((byte)'"');
        badBytes.AddRange(Encoding.UTF8.GetBytes(""","password":"super-secret-utf8","note":"Bearer tok-utf8 literal-utf8-secret"}"""));

        var badCtx = new DefaultHttpContext();
        badCtx.Request.Method = "POST";
        badCtx.Request.Path = "/api/bad-utf8";
        badCtx.Request.ContentType = "application/json";
        badCtx.Request.Body = new MemoryStream(badBytes.ToArray());
        var badReq = new Request();
        badReq.Initialize(badCtx.Request, CancellationToken.None);
        events.Dispatch(new RequestHandled(badReq, Response.Text("ok", 200), TimeSpan.FromMilliseconds(1), "/api/bad-utf8", "C@bad", 0));

        // Direct flush must not throw and must store BOTH entries.
        await telescope.FlushAsync();

        Assert.Equal(2, repo.Stored.Count);
        var badEntry = repo.Stored[1];
        var badJson = badEntry.GetContentJson();
        Assert.DoesNotContain("super-secret-utf8", badJson);
        Assert.DoesNotContain("tok-utf8", badJson);
        Assert.DoesNotContain("literal-utf8-secret", badJson);
        Assert.Equal(JsonValueKind.String, badEntry.Content["payload"]!.GetValueKind());

        // Background service shutdown with an invalid-UTF-8 item queued must also never throw.
        await telescope.Buffer.StartAsync(CancellationToken.None);
        events.Dispatch(new RequestHandled(badReq, Response.Text("ok", 200), TimeSpan.FromMilliseconds(1), "/api/bad-utf8", "C@bad", 0));
        await telescope.Buffer.StopAsync(CancellationToken.None);
        Assert.Equal(3, repo.Stored.Count);
    }

    [Fact]
    public async Task Pooled_Response_Buffer_And_Request_Bytes_Are_Cleared_After_Scrubbing_And_Drop()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions { Enabled = true, BufferCapacity = 16, ChunkSize = 16 };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        const string secretMarker = "POOL_SECRET_MARKER_9f8e7d6c5b4a";
        var respJson = $"{{\"password\":\"{secretMarker}\",\"ok\":true}}";
        var byteCount = Encoding.UTF8.GetByteCount(respJson);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "POST";
        httpCtx.Request.Path = "/api/pool-check";
        httpCtx.Request.ContentType = "application/json";
        httpCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"password\":\"{secretMarker}\"}}"));
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        var resp = Response.Utf8(Encoding.UTF8.GetBytes(respJson), "application/json", 200);

        events.Dispatch(new RequestHandled(req, resp, TimeSpan.FromMilliseconds(1), "/api/pool-check", "C@pool", 0));
        await telescope.FlushAsync();

        var markerBytes = Encoding.UTF8.GetBytes(secretMarker);
        var rentedBuffers = new List<byte[]>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount);
                rentedBuffers.Add(buf);
                Assert.True(buf.AsSpan().IndexOf(markerBytes) < 0, "ArrayPool<byte>.Shared retained unscrubbed response secret bytes.");
            }
        }
        finally
        {
            foreach (var buf in rentedBuffers)
                System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }

        // Verify RequestJsonBytes is also zeroed when a snapshot is dropped under backpressure.
        var fullRepo = new CapturingRepository();
        var tinyOptions = new TelescopeOptions { Enabled = true, BufferCapacity = 1, ChunkSize = 1 };
        var tinyBuffer = new TelescopeBuffer(fullRepo, tinyOptions);
        Assert.True(tinyBuffer.TryEnqueue(IncomingEntry.Make(EntryType.Log, new JsonObject { ["m"] = "fill" })));
        var rawBytes = Encoding.UTF8.GetBytes($"{{\"password\":\"{secretMarker}\"}}");
        var snap = new RawRequestSnapshot
        {
            Uuid = Guid.NewGuid(),
            BatchId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Method = "POST",
            RawUri = "/drop",
            IpAddress = "",
            ControllerAction = "Closure",
            ResponseStatus = 200,
            DurationMs = 1,
            MemoryMb = 1,
            MaxBytes = 65536,
            RequestHeaders = [],
            RequestJsonBytes = rawBytes,
            ResponseHeaders = [],
            ResponseContentType = "application/json",
        };
        Assert.False(tinyBuffer.TryEnqueueRawRequest(snap));
        Assert.All(rawBytes, b => Assert.Equal((byte)0, b));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(61)]
    [InlineData(64)]
    [InlineData(70)]
    public async Task Json_Scrubbing_Works_At_All_Depths_And_Safely_Redacts_Beyond_MaxDepth(int depth)
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions { Enabled = true, BufferCapacity = 16, ChunkSize = 16 };
        options.SecretsToScrub.Add("DEEP_LITERAL_SECRET");
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        var pwSecret = $"deep-pw-{depth}";
        var bearerSecret = $"deep-bearer-{depth}";
        var sb = new StringBuilder();
        for (var i = 0; i < depth; i++)
            sb.Append("{\"n\":");
        sb.Append($"{{\"password\":\"{pwSecret}\",\"auth\":\"Bearer {bearerSecret}\",\"lit\":\"DEEP_LITERAL_SECRET\"}}");
        for (var i = 0; i < depth; i++)
            sb.Append('}');
        var nestedJson = sb.ToString();

        // 1) Sync ScrubJsonPayload path
        var syncNode = telescope.Scrubber.ScrubJsonPayload(nestedJson, 65536, isResponse: false);
        var syncText = syncNode!.ToJsonString();
        Assert.DoesNotContain(pwSecret, syncText);
        Assert.DoesNotContain(bearerSecret, syncText);
        Assert.DoesNotContain("DEEP_LITERAL_SECRET", syncText);

        // 2) Off-thread RawRequestSnapshot path (both request payload and response body)
        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "POST";
        httpCtx.Request.Path = $"/api/depth/{depth}";
        httpCtx.Request.ContentType = "application/json";
        httpCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(nestedJson));
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        var resp = Response.Utf8(Encoding.UTF8.GetBytes(nestedJson), "application/json", 200);

        events.Dispatch(new RequestHandled(req, resp, TimeSpan.FromMilliseconds(1), "/api/depth/{d}", "C@depth", 0));
        await telescope.FlushAsync();

        var entry = Assert.Single(repo.Stored);
        var storedJson = entry.GetContentJson();
        Assert.DoesNotContain(pwSecret, storedJson);
        Assert.DoesNotContain(bearerSecret, storedJson);
        Assert.DoesNotContain("DEEP_LITERAL_SECRET", storedJson);

        // Entry Content must always parse cleanly with default System.Text.Json MaxDepth (64).
        if (depth <= 61)
        {
            Assert.Equal(JsonValueKind.Object, entry.Content["payload"]!.GetValueKind());
            Assert.Equal(JsonValueKind.Object, entry.Content["response"]!.GetValueKind());
        }
        else
        {
            Assert.Contains("maximum JSON depth", entry.Content["payload"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("maximum JSON depth", entry.Content["response"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Duplicate_Json_Keys_Use_Last_Value_Wins_Read_Back_Cleanly_And_Never_Leak_Secrets()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions { Enabled = true, BufferCapacity = 16, ChunkSize = 16 };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        const string body1 = """{"user":"alice","user":"bob","password":"dup-secret"}""";
        const string body2 = """{"password":"first-pw","password":"second-pw","token":"Bearer a","token":"Bearer b"}""";

        foreach (var body in new[] { body1, body2 })
        {
            var httpCtx = new DefaultHttpContext();
            httpCtx.Request.Method = "POST";
            httpCtx.Request.Path = "/api/dup";
            httpCtx.Request.ContentType = "application/json";
            httpCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            var req = new Request();
            req.Initialize(httpCtx.Request, CancellationToken.None);
            events.Dispatch(new RequestHandled(req, Response.Utf8(Encoding.UTF8.GetBytes(body), "application/json", 200), TimeSpan.FromMilliseconds(1), "/api/dup", "C@dup", 0));
        }

        await telescope.FlushAsync();

        Assert.Equal(2, repo.Stored.Count);

        var p1 = repo.Stored[0].Content["payload"]!.AsObject();
        var r1 = repo.Stored[0].Content["response"]!.AsObject();
        Assert.Equal("bob", p1["user"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, p1["password"]!.GetValue<string>());
        Assert.Equal("bob", r1["user"]!.GetValue<string>());
        Assert.Equal(TelescopeScrubber.Mask, r1["password"]!.GetValue<string>());
        Assert.DoesNotContain("dup-secret", repo.Stored[0].GetContentJson());

        var p2 = repo.Stored[1].Content["payload"]!.AsObject();
        Assert.Equal(TelescopeScrubber.Mask, p2["password"]!.GetValue<string>());
        Assert.DoesNotContain("first-pw", repo.Stored[1].GetContentJson());
        Assert.DoesNotContain("second-pw", repo.Stored[1].GetContentJson());
        Assert.DoesNotContain("Bearer a", repo.Stored[1].GetContentJson());
        Assert.DoesNotContain("Bearer b", repo.Stored[1].GetContentJson());
    }

    [Fact]
    public async Task Trailing_Json_Tokens_Match_Unparseable_Fallback_And_Scrub_Secrets()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions { Enabled = true, BufferCapacity = 16, ChunkSize = 16 };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        const string trailing = """{"ok":1} {"password":"trailing-secret"}""";
        var syncNode = telescope.Scrubber.ScrubJsonPayload(trailing, 65536, isResponse: false);
        Assert.Equal(JsonValueKind.String, syncNode!.GetValueKind());
        Assert.DoesNotContain("trailing-secret", syncNode.GetValue<string>());

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "POST";
        httpCtx.Request.Path = "/api/trailing";
        httpCtx.Request.ContentType = "application/json";
        httpCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(trailing));
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        events.Dispatch(new RequestHandled(req, Response.Text("ok", 200), TimeSpan.FromMilliseconds(1), "/api/trailing", "C@trailing", 0));
        await telescope.FlushAsync();

        var entry = Assert.Single(repo.Stored);
        Assert.Equal(JsonValueKind.String, entry.Content["payload"]!.GetValueKind());
        Assert.Equal(syncNode.GetValue<string>(), entry.Content["payload"]!.GetValue<string>());
        Assert.DoesNotContain("trailing-secret", entry.GetContentJson());
    }

    [Theory]
    [InlineData("{\"password\":\"unterminated secret with spaces", "{\"password\":\"********\"", "secret")]
    [InlineData("{\"password\":\"part1 \\\"quoted\\\" secret part2", "{\"password\":\"********\"", "part2")]
    [InlineData("{\"password\":\"line1\nline2\r\nsecret line3\n", "{\"password\":\"********\"", "line3")]
    [InlineData("{\"password\":\"sec\\u0022ret \\u0041bc def", "{\"password\":\"********\"", "def")]
    [InlineData("{\"password\":\"secret trailing\\", "{\"password\":\"********\"", "trailing")]
    [InlineData("{\"password\":\"my \\\"quoted\\\" secret\",\"user\":\"alice", "{\"password\":\"********\",\"user\":\"alice", "quoted")]
    public async Task Unterminated_Hidden_Json_String_Values_Are_Masked_To_End_Of_Body(string truncatedJson, string expected, string forbiddenFragment)
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions { Enabled = true, BufferCapacity = 16, ChunkSize = 16 };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        // Sync ScrubJsonPayload path
        var syncNode = telescope.Scrubber.ScrubJsonPayload(truncatedJson, 65536, isResponse: false);
        Assert.Equal(JsonValueKind.String, syncNode!.GetValueKind());
        var syncResult = syncNode.GetValue<string>();
        Assert.Equal(expected, syncResult);
        Assert.DoesNotContain(forbiddenFragment, syncResult);

        // Off-thread RawRequestSnapshot path (both request payload and response body)
        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "POST";
        httpCtx.Request.Path = "/api/truncated";
        httpCtx.Request.ContentType = "application/json";
        httpCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(truncatedJson));
        var req = new Request();
        req.Initialize(httpCtx.Request, CancellationToken.None);
        var resp = Response.Utf8(Encoding.UTF8.GetBytes(truncatedJson), "application/json", 200);

        events.Dispatch(new RequestHandled(req, resp, TimeSpan.FromMilliseconds(1), "/api/truncated", "C@trunc", 0));
        await telescope.FlushAsync();

        var entry = Assert.Single(repo.Stored);
        Assert.Equal(expected, entry.Content["payload"]!.GetValue<string>());
        Assert.Equal(expected, entry.Content["response"]!.GetValue<string>());
        Assert.DoesNotContain(forbiddenFragment, entry.GetContentJson());
    }

    [Fact]
    public async Task AdoNetEntriesRepository_Chunks_HidePreviousExceptionFamilies_Over_500_Distinct_Hashes()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope_exc_chunk_{Guid.NewGuid():N}.db");
        try
        {
            var repo = new AdoNetEntriesRepository(() => new SqliteConnection($"Data Source={dbPath}"), chunkSize: 1200);
            await repo.EnsureSchemaAsync();

            var firstBatch = new List<IncomingEntry>(1050);
            var secondBatch = new List<IncomingEntry>(1050);
            for (var i = 0; i < 1050; i++)
            {
                var hash = $"fam-{i:D4}";
                firstBatch.Add(IncomingEntry.Make(EntryType.Exception, new JsonObject { ["message"] = $"first-{i}" }).WithFamilyHash(hash));
                secondBatch.Add(IncomingEntry.Make(EntryType.Exception, new JsonObject { ["message"] = $"second-{i}" }).WithFamilyHash(hash));
            }

            await repo.StoreAsync(firstBatch);
            await repo.StoreAsync(secondBatch);

            await using var checkConn = new SqliteConnection($"Data Source={dbPath}");
            await checkConn.OpenAsync();
            await using var shownCmd = checkConn.CreateCommand();
            shownCmd.CommandText = "SELECT COUNT(*) FROM telescope_entries WHERE should_display_on_index = 1";
            Assert.Equal(1050L, Convert.ToInt64(await shownCmd.ExecuteScalarAsync()));

            await using var hiddenCmd = checkConn.CreateCommand();
            hiddenCmd.CommandText = "SELECT COUNT(*) FROM telescope_entries WHERE should_display_on_index = 0";
            Assert.Equal(1050L, Convert.ToInt64(await hiddenCmd.ExecuteScalarAsync()));

            var page = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions { Limit = 50 });
            Assert.Equal(50, page.Count);
            Assert.All(page, e => Assert.StartsWith("second-", e.Content["message"]!.GetValue<string>()));
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task RequestWatcher_Reads_MemoryBytes_Synchronously_Only_After_Ignore_And_Backpressure_Guards()
    {
        var events = new EventDispatcher();
        var repo = new CapturingRepository();
        var options = new TelescopeOptions
        {
            Enabled = true,
            BufferCapacity = 2,
            FlushInterval = TimeSpan.FromMinutes(10),
            IgnorePaths = { "ignored/*" },
            Watchers =
            {
                Request =
                {
                    Enabled = true,
                    IgnoreHttpMethods = { "OPTIONS" },
                    IgnoreStatusCodes = { 304 },
                },
            },
        };
        var telescope = CreateTelescope(options, repo);
        new RequestWatcher().Register(telescope, events);

        static Request MakeReq(string method, string path)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            var r = new Request();
            r.Initialize(ctx.Request, CancellationToken.None);
            return r;
        }

        // 1) Ignored requests must NOT read MemoryBytes.
        var ignoredPathEv = new RequestHandled(MakeReq("GET", "/ignored/health"), Response.Text("ok", 200), TimeSpan.FromMilliseconds(1), "/ignored/health", null);
        events.Dispatch(ignoredPathEv);
        Assert.False(ignoredPathEv.HasReadMemory);

        var telescopeOwnEv = new RequestHandled(MakeReq("GET", "/telescope/api/requests"), Response.Text("ok", 200), TimeSpan.FromMilliseconds(1), "/telescope/api/requests", null);
        events.Dispatch(telescopeOwnEv);
        Assert.False(telescopeOwnEv.HasReadMemory);

        var ignoredMethodEv = new RequestHandled(MakeReq("OPTIONS", "/api/items"), Response.Empty(200), TimeSpan.FromMilliseconds(1), "/api/items", null);
        events.Dispatch(ignoredMethodEv);
        Assert.False(ignoredMethodEv.HasReadMemory);

        var ignoredStatusEv = new RequestHandled(MakeReq("GET", "/api/items"), Response.Empty(304), TimeSpan.FromMilliseconds(1), "/api/items", null);
        events.Dispatch(ignoredStatusEv);
        Assert.False(ignoredStatusEv.HasReadMemory);

        // 2) Active off-thread RawRequestSnapshot path reads MemoryBytes synchronously on the request thread.
        var recordedEv = new RequestHandled(MakeReq("GET", "/api/items"), Response.Text("ok", 200), TimeSpan.FromMilliseconds(2), "/api/items", "Items@index");
        events.Dispatch(recordedEv);
        Assert.True(recordedEv.HasReadMemory);
        Assert.True(recordedEv.MemoryBytes > 0);

        // 3) Explicit MemoryBytes is preserved through Telescope's recorded memory field.
        var explicitEv = new RequestHandled(MakeReq("GET", "/api/explicit"), Response.Text("ok", 200), TimeSpan.FromMilliseconds(2), "/api/explicit", "Items@show", 4L * 1024 * 1024);
        events.Dispatch(explicitEv);

        // 4) Full buffer drops BEFORE reading MemoryBytes.
        Assert.True(telescope.Buffer.IsFull);
        var droppedEv = new RequestHandled(MakeReq("GET", "/api/dropped"), Response.Text("ok", 200), TimeSpan.FromMilliseconds(2), "/api/dropped", "Items@drop");
        events.Dispatch(droppedEv);
        Assert.False(droppedEv.HasReadMemory);

        await telescope.FlushAsync();
        Assert.Equal(2, repo.Stored.Count);
        Assert.Equal(Math.Round(recordedEv.MemoryBytes / (1024.0 * 1024.0), 2), repo.Stored[0].Content["memory"]!.GetValue<double>());
        Assert.Equal(4.0, repo.Stored[1].Content["memory"]!.GetValue<double>());

        // 5) Synchronous RecordHandledRequest path (with Filter callback) also reads MemoryBytes synchronously.
        repo.Stored.Clear();
        telescope.Filter(_ => true);
        var syncEv = new RequestHandled(MakeReq("GET", "/api/sync"), Response.Text("ok", 200), TimeSpan.FromMilliseconds(3), "/api/sync", "Items@sync");
        events.Dispatch(syncEv);
        Assert.True(syncEv.HasReadMemory);
        await telescope.FlushAsync();

        var syncEntry = Assert.Single(repo.Stored);
        Assert.Equal(Math.Round(syncEv.MemoryBytes / (1024.0 * 1024.0), 2), syncEntry.Content["memory"]!.GetValue<double>());
    }

    private sealed record CustomDomainEvent(string Name);
}
