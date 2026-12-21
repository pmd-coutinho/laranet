using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Logging;
using LaraNet.Core.Routing;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
using LaraNet.Data;
using LaraNet.Telescope;
using LaraNet.Telescope.Http;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using TelescopeService = LaraNet.Telescope.Telescope;

namespace LaraNet.Tests.TelescopeM28;

[Collection("TelescopeM28")]
public sealed class TelescopeRound1FixesTests
{
    [Fact]
    public async Task Direct_storage_scrubs_uri_query_strings_json_bodies_and_complex_sql_bindings()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-scrub-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddWeb();
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
                o.FlushInterval = TimeSpan.FromMilliseconds(20);
                o.SecretsToScrub.Add("base64:TOP_SECRET_APP_KEY_12345");
            });

            var router = new RadixRouter();
            router.Get("/reset", static (_, _) => ValueTask.FromResult(Response.Text("ok")));
            router.Post("/api/login", static (_, _) => ValueTask.FromResult(Response.Json(new { ok = true, token = "jwt_secret_abc" })));
            services.AddSingleton<IRouter>(router);

            await using var sp = services.BuildServiceProvider();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var kernel = new HttpKernel(sp, router);
            var events = sp.GetRequiredService<EventDispatcher>();

            // 1. Query-string secrets in URI (including password first to ensure '&' is not eaten).
            var ctx1 = new DefaultHttpContext();
            ctx1.Request.Method = "GET";
            ctx1.Request.Path = "/reset";
            ctx1.Request.QueryString = new QueryString("?password=SecretPass123&_token=CsrfTok999&password_confirmation=ConfirmPass999&api_key=SkLiveKey999&normal=hello");
            await kernel.HandleAsync(new Request(ctx1.Request), CancellationToken.None);

            // 2. JSON POST request body & JSON response body.
            var ctx2 = new DefaultHttpContext();
            ctx2.Request.Method = "POST";
            ctx2.Request.Path = "/api/login";
            var jsonBytes = Encoding.UTF8.GetBytes("{\"email\":\"alice@example.com\",\"password\":\"MyJsonPassword\"}");
            ctx2.Request.Body = new MemoryStream(jsonBytes);
            ctx2.Request.ContentType = "application/json";
            ctx2.Request.ContentLength = jsonBytes.Length;
            await kernel.HandleAsync(new Request(ctx2.Request), CancellationToken.None);

            // 3. Multi-row INSERT, LIKE, IN, and BETWEEN query bindings.
            events.Dispatch(new QueryExecuted(
                "sqlite",
                "INSERT INTO users (email, password) VALUES (@p0, @p1), (@p2, @p3)",
                [
                    new QueryParameter("@p0", "a@example.com"),
                    new QueryParameter("@p1", "Row1Pass!"),
                    new QueryParameter("@p2", "b@example.com"),
                    new QueryParameter("@p3", "Row2Pass!"),
                ],
                TimeSpan.FromMilliseconds(5)));

            events.Dispatch(new QueryExecuted(
                "sqlite",
                "SELECT * FROM users WHERE password LIKE @p0 OR api_token IN (@p1, @p2) OR secret BETWEEN @p3 AND @p4",
                [
                    new QueryParameter("@p0", "%LikeSecret%"),
                    new QueryParameter("@p1", "InToken1"),
                    new QueryParameter("@p2", "InToken2"),
                    new QueryParameter("@p3", "BetweenSecretA"),
                    new QueryParameter("@p4", "BetweenSecretB"),
                ],
                TimeSpan.FromMilliseconds(5)));

            await telescope.FlushAsync();

            // Direct SQLite storage inspection (no repository helpers).
            var rows = new List<(string Type, string Content)>();
            await using var conn = new SqliteConnection(cs);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT type, content FROM telescope_entries WHERE type IN ('request', 'query') ORDER BY sequence ASC";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add((reader.GetString(0), reader.GetString(1)));

            Assert.Equal(4, rows.Count);

            var allStored = string.Join("\n", rows.Select(r => r.Content));
            string[] forbidden =
            [
                "SecretPass123", "CsrfTok999", "ConfirmPass999", "SkLiveKey999",
                "MyJsonPassword", "jwt_secret_abc",
                "Row1Pass!", "Row2Pass!", "LikeSecret", "InToken1", "InToken2",
                "BetweenSecretA", "BetweenSecretB",
            ];
            foreach (var secret in forbidden)
                Assert.DoesNotContain(secret, allStored, StringComparison.Ordinal);

            // Safe values were preserved.
            Assert.Contains("normal=hello", rows[0].Content, StringComparison.Ordinal);
            Assert.Contains("alice@example.com", rows[1].Content, StringComparison.Ordinal);
            Assert.Contains("\"ok\":true", rows[1].Content, StringComparison.Ordinal);
            Assert.Contains("a@example.com", rows[2].Content, StringComparison.Ordinal);
            Assert.Contains("b@example.com", rows[2].Content, StringComparison.Ordinal);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task HideQueryBindings_masks_every_binding_unconditionally()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-hidebind-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.HideQueryBindings = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });
            await using var sp = services.BuildServiceProvider();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var events = sp.GetRequiredService<EventDispatcher>();

            events.Dispatch(new QueryExecuted(
                "sqlite",
                "CALL custom_proc(@p0, @p1)",
                [new QueryParameter("@p0", "opaque-arg-1"), new QueryParameter("@p1", "opaque-arg-2")],
                TimeSpan.FromMilliseconds(2)));

            await telescope.FlushAsync();
            var entries = await sp.GetRequiredService<IEntriesRepository>().GetAsync(EntryType.Query, new EntryQueryOptions());
            var entry = Assert.Single(entries);
            Assert.Equal(TelescopeScrubber.Mask, entry.Content["bindings"]?["@p0"]?.GetValue<string>());
            Assert.Equal(TelescopeScrubber.Mask, entry.Content["bindings"]?["@p1"]?.GetValue<string>());
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task FilterBatch_evaluates_complete_batch_and_telescope_pause_syncs_across_instances()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-batch-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var sharedCache = new ArrayStore();
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddSingleton<ICacheStore>(sharedCache);
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });

            await using var sp = services.BuildServiceProvider();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var events = sp.GetRequiredService<EventDispatcher>();
            var repo = sp.GetRequiredService<IEntriesRepository>();

            telescope.FilterBatch(entries => entries.Any(e => e.Type == EntryType.Exception));

            // Batch 1: query + exception -> BOTH must be recorded.
            using (TelescopeBatchContext.BeginBatch())
            {
                events.Dispatch(new QueryExecuted("sqlite", "SELECT 1", [], TimeSpan.FromMilliseconds(2)));
                events.Dispatch(new ExceptionReported(new InvalidOperationException("boom"), Microsoft.Extensions.Logging.LogLevel.Error, null, null));
            }

            // Batch 2: query only -> entire batch must be dropped.
            using (TelescopeBatchContext.BeginBatch())
            {
                events.Dispatch(new QueryExecuted("sqlite", "SELECT 2", [], TimeSpan.FromMilliseconds(2)));
            }

            await telescope.FlushAsync();

            var queries = await repo.GetAsync(EntryType.Query, new EntryQueryOptions());
            var exceptions = await repo.GetAsync(EntryType.Exception, new EntryQueryOptions());
            Assert.Single(queries);
            Assert.Equal("SELECT 1", queries[0].Content["sql"]?.GetValue<string>());
            Assert.Single(exceptions);

            // Pause via Artisan command in process 1; verify process 2 sees paused immediately.
            var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());
            await artisan.CallAsync("telescope:pause");
            Assert.True(telescope.IsPaused);

            var services2 = new ServiceCollection();
            services2.AddSingleton(new ApplicationEnvironment("local"));
            services2.AddSingleton<ConfigRepository>();
            services2.AddSingleton<ICacheStore>(sharedCache);
            services2.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });
            await using var sp2 = services2.BuildServiceProvider();
            var telescope2 = sp2.GetRequiredService<TelescopeService>();
            Assert.True(telescope2.IsPaused);
            Assert.False(telescope2.IsRecording);

            // Resume via Artisan command in process 1; verify process 3 sees resumed immediately.
            await artisan.CallAsync("telescope:resume");
            var services3 = new ServiceCollection();
            services3.AddSingleton(new ApplicationEnvironment("local"));
            services3.AddSingleton<ConfigRepository>();
            services3.AddSingleton<ICacheStore>(sharedCache);
            services3.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });
            await using var sp3 = services3.BuildServiceProvider();
            var telescope3 = sp3.GetRequiredService<TelescopeService>();
            Assert.False(telescope3.IsPaused);
            Assert.True(telescope3.IsRecording);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task Disposing_apps_unsubscribes_static_view_and_redis_observers_without_double_recording()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-dispose-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var services = new ServiceCollection();
                services.AddSingleton(new ApplicationEnvironment("local"));
                services.AddSingleton<ConfigRepository>();
                services.AddTelescope(o =>
                {
                    o.Enabled = true;
                    o.ConnectionFactory = _ => new SqliteConnection(cs);
                });
                await using var sp = services.BuildServiceProvider();
                _ = sp.GetRequiredService<TelescopeService>();
                Assert.True(ViewRenderer.HasObservers);
                Assert.True(RedisCommandObserver.HasObservers);
            }

            Assert.False(ViewRenderer.HasObservers);
            Assert.False(RedisCommandObserver.HasObservers);

            // Fresh 4th app records each event exactly once.
            var finalServices = new ServiceCollection();
            finalServices.AddSingleton(new ApplicationEnvironment("local"));
            finalServices.AddSingleton<ConfigRepository>();
            finalServices.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });
            await using var finalSp = finalServices.BuildServiceProvider();
            var telescope = finalSp.GetRequiredService<TelescopeService>();
            // Ignore unrelated static ViewRenderer/Redis events fired by other parallel tests in the full suite.
            telescope.Filter(entry =>
                (entry.Type == EntryType.View && entry.Content["name"]?.GetValue<string>() == "disposal.check.view")
                || (entry.Type == EntryType.Redis && entry.Content["command"]?.GetValue<string>() == "GET disposal:check:key"));
            var repo = finalSp.GetRequiredService<IEntriesRepository>();

            ViewRenderer.NotifyRendered("disposal.check.view", "Views/disposal/check.blade.html", ["title"]);
            RedisCommandObserver.Record("default", "GET disposal:check:key", TimeSpan.FromMilliseconds(1));
            await telescope.FlushAsync();

            var views = (await repo.GetAsync(EntryType.View, new EntryQueryOptions { Limit = 500 }))
                .Where(e => e.Content["name"]?.GetValue<string>() == "disposal.check.view").ToList();
            var redis = (await repo.GetAsync(EntryType.Redis, new EntryQueryOptions { Limit = 500 }))
                .Where(e => e.Content["command"]?.GetValue<string>() == "GET disposal:check:key").ToList();
            Assert.Single(views);
            Assert.Single(redis);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task ModelWatcher_aggregates_hydrations_per_batch_and_CommandWatcher_records_args_and_options()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-model-cmd-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });
            await using var sp = services.BuildServiceProvider();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var events = sp.GetRequiredService<EventDispatcher>();
            var repo = sp.GetRequiredService<IEntriesRepository>();

            // 50 hydrations of same model in one batch -> 1 aggregated entry with count=50.
            using (TelescopeBatchContext.BeginBatch())
            {
                for (var i = 0; i < 50; i++)
                    events.Dispatch(new ModelHydrated(typeof(DocSampleUser), "App.Models.Order"));
            }

            // CommandWatcher records scrubbed arguments & options.
            var definition = new CommandDefinition(SignatureParser.Parse("app:sync {target} {--password=} {--force}"));
            var input = CommandInput.Parse(definition, ["users", "--password=SuperSecretCmdPass", "--force"]);
            events.Dispatch(new CommandStarting("app:sync", input));
            events.Dispatch(new CommandFinished("app:sync", input, 0, TimeSpan.FromMilliseconds(12)));

            await telescope.FlushAsync();

            var models = await repo.GetAsync(EntryType.Model, new EntryQueryOptions());
            var modelEntry = Assert.Single(models);
            Assert.Equal(50, modelEntry.Content["count"]?.GetValue<int>());
            Assert.Equal("App.Models.Order", modelEntry.Content["model"]?.GetValue<string>());

            var commands = await repo.GetAsync(EntryType.Command, new EntryQueryOptions());
            var cmdEntry = Assert.Single(commands);
            Assert.Equal("users", cmdEntry.Content["arguments"]?["target"]?.GetValue<string>());
            Assert.Equal(TelescopeScrubber.Mask, cmdEntry.Content["options"]?["password"]?.GetValue<string>());
            Assert.True(cmdEntry.Content["options"]?["force"]?.GetValue<bool>());
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task Config_binding_screen_type_validation_and_multi_chunk_buffer_drain_work()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-cfg-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var config = new ConfigRepository();
            config.Set("telescope.path", "debug-scope");
            config.Set("telescope.watchers.query.slow_ms", 42);
            config.Set("telescope.watchers.request.size_limit_kb", 32);
            config.Set("telescope.watchers.log.level", "Warning");
            config.Set("telescope.hide_query_bindings", true);

            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton(config);
            services.AddWeb();
            services.AddInertia();
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ChunkSize = 10;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });

            var router = new RadixRouter();
            services.AddSingleton<IRouter>(router);

            await using var sp = services.BuildServiceProvider();
            var opts = sp.GetRequiredService<TelescopeOptions>();
            Assert.Equal("debug-scope", opts.Path);
            Assert.Equal(42, opts.Watchers.Query.SlowMs);
            Assert.Equal(32, opts.Watchers.Request.SizeLimitKb);
            Assert.Equal(LogSeverity.Warning, opts.Watchers.Log.Level);
            Assert.True(opts.HideQueryBindings);

            // Multi-chunk FlushAsync drains > ChunkSize (25 entries with ChunkSize=10).
            var telescope = sp.GetRequiredService<TelescopeService>();
            var repo = sp.GetRequiredService<IEntriesRepository>();
            for (var i = 0; i < 25; i++)
                telescope.Record(IncomingEntry.Make(EntryType.Log, new JsonObject { ["message"] = $"msg-{i}" }));
            var mailEntry = IncomingEntry.Make(EntryType.Mail, new JsonObject { ["subject"] = "hi" });
            telescope.Record(mailEntry);
            await telescope.FlushAsync();

            var logs = await repo.GetAsync(EntryType.Log, new EntryQueryOptions { Limit = 50 });
            Assert.Equal(25, logs.Count);

            // GET /telescope-api/requests/{mailUuid} must return 404 (type mismatch).
            router.MapTelescope(opts);
            var kernel = new HttpKernel(sp, router);
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ctx.Request.Path = $"/debug-scope/telescope-api/requests/{mailEntry.Uuid:D}";
            var resp = await kernel.HandleAsync(new Request(ctx.Request), CancellationToken.None);
            Assert.Equal(404, resp.StatusCode);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task Guide_code_samples_compile_and_run()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"telescope-r1-docs-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddWeb();

            // Sample 1 from docs/guide/telescope.md
            services.AddTelescope(options =>
            {
                options.ConnectionFactory = _ => new SqliteConnection(connectionString);
                options.Watchers.Query.SlowMs = 100;
            });

            // Sample 2 from docs/guide/telescope.md
            services.AddDbContext<DocSampleDbContext>((sp, db) =>
            {
                db.UseSqlite(connectionString)
                  .AddLaraNetObservability(sp);
            });

            // Sample 3 from docs/guide/telescope.md
            services.AddGate<DocSampleUser>(gate =>
            {
                gate.Define("viewTelescope", user => user.Email == "admin@example.com");
            });

            await using var sp = services.BuildServiceProvider();
            var router = new RadixRouter();
            router.MapTelescope(sp.GetRequiredService<TelescopeOptions>());

            // Sample 4 from docs/guide/telescope.md
            var telescope = sp.GetRequiredService<TelescopeService>();
            telescope.Filter(entry =>
                entry.Type == EntryType.Exception ||
                entry.Type == EntryType.Request ||
                entry.Type == EntryType.Dump ||
                entry.Tags.Contains("slow"));
            telescope.FilterBatch(entries => entries.Any(e => e.Type == EntryType.Exception));
            telescope.Tag(entry => entry.Type == EntryType.Request ? [$"status:{entry.Content["response_status"]}"] : []);
            telescope.WithoutRecording(() => { });
            TelescopeService.Dump(new { orderId = 1 });

            await telescope.FlushAsync();
            Assert.True(telescope.IsEnabled);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task Sql_scrubber_masks_npgsql_any_reversed_predicates_and_sqlite_json_each_shapes()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"r1-sql-any-je-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });

            await using var sp = services.BuildServiceProvider();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var repo = sp.GetRequiredService<IEntriesRepository>();
            await repo.EnsureSchemaAsync();
            var events = sp.GetRequiredService<EventDispatcher>();

            // PostgreSQL (Npgsql) shapes with opaque parameter names and array values
            events.Dispatch(new QueryExecuted(
                "postgres",
                "SELECT * FROM users u WHERE u.api_token = ANY (@p0) AND u.password <> ALL ($1::text[]) AND @p2 = u.secret_key AND u.api_tokens @> @p3 AND u.name = @p4",
                [
                    new QueryParameter("@p0", "[\"PgAnySecret1\",\"PgAnySecret2\"]"),
                    new QueryParameter("$1", new[] { "PgAllPass1", "PgAllPass2" }),
                    new QueryParameter("@p2", "ReversedSecretVal"),
                    new QueryParameter("@p3", "{PgArrayOpSecret}"),
                    new QueryParameter("@p4", "safe-pg-user"),
                ],
                TimeSpan.FromMilliseconds(3)));

            // SQLite EF Core Contains shapes (`json_each` in IN and EXISTS) + reversed predicate
            events.Dispatch(new QueryExecuted(
                "sqlite",
                "SELECT \"u\".\"id\" FROM \"users\" AS \"u\" WHERE \"u\".\"api_token\" IN (SELECT \"t\".\"value\" FROM json_each(@p0) AS \"t\") OR EXISTS (SELECT 1 FROM json_each(@p1) AS \"t\" WHERE \"t\".\"value\" = \"u\".\"refresh_token\") OR @p2 = \"u\".\"password\" OR \"u\".\"email\" = @p3",
                [
                    new QueryParameter("@p0", "[\"SqliteJsonEachTok1\",\"SqliteJsonEachTok2\"]"),
                    new QueryParameter("@p1", "[\"SqliteExistsRefresh1\"]"),
                    new QueryParameter("@p2", "SqliteReversedPass"),
                    new QueryParameter("@p3", "safe@sqlite.test"),
                ],
                TimeSpan.FromMilliseconds(2)));

            await telescope.FlushAsync();

            var rows = new List<string>();
            await using var conn = new SqliteConnection(cs);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT content FROM telescope_entries WHERE type = 'query' ORDER BY sequence ASC";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0));

            Assert.Equal(2, rows.Count);
            var combined = string.Join("\n", rows);

            string[] forbidden =
            [
                "PgAnySecret1", "PgAnySecret2", "PgAllPass1", "PgAllPass2",
                "ReversedSecretVal", "PgArrayOpSecret",
                "SqliteJsonEachTok1", "SqliteJsonEachTok2",
                "SqliteExistsRefresh1", "SqliteReversedPass",
            ];
            foreach (var secret in forbidden)
                Assert.DoesNotContain(secret, combined, StringComparison.Ordinal);

            Assert.Contains("safe-pg-user", rows[0], StringComparison.Ordinal);
            Assert.Contains("safe@sqlite.test", rows[1], StringComparison.Ordinal);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task Slow_or_failing_cache_never_delays_requests_during_pause_polling()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"r1-slow-cache-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        try
        {
            var slowCache = new SlowOrFailingCacheStore(delayMs: 400, throwOnGet: false, pausedBytes: [1]);
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddSingleton<ICacheStore>(slowCache);
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });

            var router = new RadixRouter();
            router.Get("/fast", static (_, _) => ValueTask.FromResult(Response.Text("ok")));
            services.AddSingleton<IRouter>(router);

            await using var sp = services.BuildServiceProvider();
            var repo = sp.GetRequiredService<IEntriesRepository>();
            await repo.EnsureSchemaAsync();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var kernel = new HttpKernel(sp, router);

            // 20 requests must complete far faster than a single 400ms cache read.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++)
            {
                var resp = await kernel.HandleAsync(Request.Create("GET", "/fast"), CancellationToken.None);
                Assert.Equal(200, resp.StatusCode);
            }
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 250, $"Requests blocked on slow cache: {sw.ElapsedMilliseconds}ms");

            // Once the background read completes (~400ms), IsPaused reflects the cached state.
            await Task.Delay(500);
            Assert.True(telescope.IsPaused);

            // Failing cache must also never throw or delay requests.
            var failCache = new SlowOrFailingCacheStore(delayMs: 0, throwOnGet: true, pausedBytes: null);
            var services2 = new ServiceCollection();
            services2.AddSingleton(new ApplicationEnvironment("local"));
            services2.AddSingleton<ConfigRepository>();
            services2.AddSingleton<ICacheStore>(failCache);
            services2.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection(cs);
            });
            var router2 = new RadixRouter();
            router2.Get("/fast", static (_, _) => ValueTask.FromResult(Response.Text("ok")));
            services2.AddSingleton<IRouter>(router2);
            await using var sp2 = services2.BuildServiceProvider();
            var kernel2 = new HttpKernel(sp2, router2);
            var failResp = await kernel2.HandleAsync(Request.Create("GET", "/fast"), CancellationToken.None);
            Assert.Equal(200, failResp.StatusCode);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    private sealed class SlowOrFailingCacheStore(int delayMs, bool throwOnGet, byte[]? pausedBytes) : ICacheStore
    {
        public string Prefix => "slow:";

        public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            if (throwOnGet)
                throw new TimeoutException("Simulated cache timeout");
            return key == TelescopeService.PauseCacheKey ? pausedBytes : null;
        }

        public ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
            => ValueTask.FromResult(new byte[]?[keys.Count]);
        public ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default) => ValueTask.FromResult<long?>(value);
        public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => ValueTask.FromResult<long?>(-value);
        public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<bool> FlushAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
    }

    private sealed class DocSampleUser
    {
        public string Email { get; init; } = string.Empty;
    }

    private sealed class DocSampleDbContext(DbContextOptions<DocSampleDbContext> options) : DbContext(options);
}
