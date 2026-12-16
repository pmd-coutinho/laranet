using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Publishing.Data;

// One host at a time, in a throwaway schema. Each output line is an independently readable JSON record.
internal sealed class MixedRun(HttpClient http, NpgsqlConnection audit)
{
    private const string Posts = "/api/v1/posts";
    private readonly Dictionary<string, List<double>> _samples = new();
    private int _published;
    private int _cancelled;

    public static async Task RunAsync(string[] args, Func<HttpClient, string, string, Task> cancelLookup)
    {
        var adapter = args is [_, _, _, _, "--aspnet-host"];
        if ((!adapter && args.Length != 4) || args is not [_, var dll, "pair" or "soak", var duration, ..] ||
            !int.TryParse(duration, out var seconds) || seconds < 1 || !File.Exists(dll))
            throw new ArgumentException("Usage: --mixed host.dll pair|soak seconds [--aspnet-host]");

        var soak = args[2] == "soak";
        var connection = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Database=laranet_test";
        await using var schema = await PostTestSchema.CreateAsync(connection);
        await PostDatabaseInitializer.MigrateAndSeedAsync(schema.ConnectionString);
        await using var db = new NpgsqlConnection(schema.ConnectionString);
        await db.OpenAsync();
        await using (var setup = new NpgsqlCommand(MixedWorkloadReceiver.CreateTable, db))
            await setup.ExecuteNonQueryAsync();

        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18083"), Timeout = TimeSpan.FromSeconds(10) };
        var run = new MixedRun(http, db);
        var host = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { dll, "--port", "18083", "--enable-worker", "--worker-poll-ms", "25", "--db-max-pool-size", "32" },
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        if (adapter) host.ArgumentList.Add("--aspnet-host");
        host.Environment["LARANET_CONNECTION_STRING"] = schema.ConnectionString;
        host.Environment["LARANET_AUTH_SIGNING_KEY"] = PolicyTokens.SigningKey;
        host.Environment["LARANET_DATA_MODE"] = "direct";
        host.Environment["LARANET_MIXED_BENCHMARK"] = args[2];
        Write(new { phase = "start", host = Path.GetFileName(dll), adapter, mode = args[2], seconds, utc = DateTimeOffset.UtcNow });
        using var process = Start(host);
        try
        {
            await run.ReadyAsync(process);
            await run.LoadAsync(8, "warmup", null);
            await run.DrainAsync();
            var before = await run.SnapshotAsync();
            Write(new { phase = "baseline", before, published = run._published });
            await run.LoadAsync(seconds, "load", () => cancelLookup(http, "mixed", schema.ConnectionString));
            await run.DrainAsync();
            await run.VerifyAsync();
            if (soak)
                await run.RestartAsync(host, process, schema.ConnectionString);
            else
                await StopAsync(process);
            Write(new { phase = "pass", published = run._published, cancellations = run._cancelled, errors = 0 });
        }
        finally
        {
            await CleanupAsync(process);
        }
    }

    private static void Write(object value) => Console.WriteLine(JsonSerializer.Serialize(value));

    private static Process Start(ProcessStartInfo host)
    {
        var process = Process.Start(host) ?? throw new InvalidOperationException("Failed to start host.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        process.BeginOutputReadLine();
        return process;
    }

    private async Task ReadyAsync(Process process)
    {
        for (var i = 0; i < 200 && !process.HasExited; i++)
        {
            try
            {
                var info = await http.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db");
                if (info?.ProcessId != process.Id || !info.Enabled || info.MaxPoolSize != 32)
                    throw new InvalidOperationException("Unexpected host or pool configuration.");
                if (await http.GetFromJsonAsync<NotificationDiagnosticsSnapshot>("/_diagnostics/notifications")
                    is not { WorkerEnabled: true })
                    throw new InvalidOperationException("Worker is not running.");
                return;
            }
            catch (HttpRequestException) { await Task.Delay(100); }
        }
        throw new InvalidOperationException("Host did not become ready.");
    }

    private static async Task CleanupAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    private static async Task StopAsync(Process process)
    {
        var start = Stopwatch.GetTimestamp();
        using var signal = Process.Start("kill", $"-TERM {process.Id}")!;
        await signal.WaitForExitAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        if (signal.ExitCode != 0 || process.ExitCode != 0)
            throw new InvalidOperationException($"SIGTERM failed or host exited with {process.ExitCode}.");
        Write(new { phase = "stop", process.Id, process.ExitCode, stopMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds });
    }

    private async Task LoadAsync(int seconds, string phase, Func<Task>? cancel)
    {
        // One concurrent batch per tick. No unbounded queue or catch-up burst if the host falls behind.
        _samples.Clear();
        var totals = new Dictionary<string, List<double>>();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        var clock = Stopwatch.StartNew();
        var next = 10;
        var last = 0d;
        while (true)
        {
            await timer.WaitForNextTickAsync();
            var slug = $"mix-{_published + 1}";
            var existing = $"post-{_published % 100 + 1:D3}";
            await Task.WhenAll(
                SendAsync("read", HttpMethod.Get, $"{Posts}/{existing}", 200, slug: existing),
                SendAsync("read", HttpMethod.Get, $"{Posts}/hello-laranet", 200, slug: "hello-laranet"),
                SendAsync("miss", HttpMethod.Get, $"{Posts}/absent-m7", 404),
                SendAsync("invalid", HttpMethod.Post, Posts, 422, new { slug = "bad", title = "", body = "" }),
                PublishAsync(slug));
            if (clock.Elapsed.TotalSeconds < Math.Min(next, seconds))
                continue;

            if (cancel is not null)
            {
                // With this batch complete, only the deliberately cancelled read can be waiting on posts.
                await cancel();
                _cancelled++;
                await SendAsync("recovery", HttpMethod.Get, $"{Posts}/phase-2", 200, slug: "phase-2");
            }
            var now = clock.Elapsed.TotalSeconds;
            foreach (var (key, samples) in _samples)
            {
                if (!totals.TryGetValue(key, out var all))
                    totals.Add(key, all = []);
                all.AddRange(samples);
            }
            var routes = _samples.ToDictionary(kv => kv.Key, kv => Summary(kv.Value));
            Write(new { phase, seconds = now, window = now - last, routes, published = _published, cancellations = _cancelled,
                snapshot = await SnapshotAsync() });
            last = now;
            _samples.Clear();
            if (now >= seconds)
                break;
            next += 10;
        }
        Write(new { phase = phase + "-total", seconds = last, routes = totals.ToDictionary(kv => kv.Key, kv => Summary(kv.Value)) });
    }

    private static object Summary(List<double> values)
    {
        values.Sort();
        return new { count = values.Count, p99Ms = values[(int)Math.Ceiling(values.Count * .99) - 1], maxMs = values[^1] };
    }

    private async Task PublishAsync(string slug)
    {
        await SendAsync("create", HttpMethod.Post, Posts, 201, new { slug, title = "Draft", body = "Original" }, slug);
        await SendAsync("edit", HttpMethod.Put, $"{Posts}/{slug}", 200, new { title = "Edited", body = "Final" }, slug);
        await SendAsync("publish", HttpMethod.Post, $"{Posts}/{slug}/publish", 200, slug: slug);
        _published++;
    }

    private readonly object _sampleLock = new();

    private async Task SendAsync(string operation, HttpMethod method, string path, int status, object? body = null, string? slug = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (operation == "edit")
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PolicyTokens.ByAuthorId[1]);
        var start = Stopwatch.GetTimestamp();
        using var response = await http.SendAsync(request);
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (operation == "edit" && (!response.Headers.TryGetValues("X-Author-Id", out var ids) || ids.Single() != "1"))
            throw new InvalidOperationException("Author header missing or incorrect.");
        if ((int)response.StatusCode != status)
            throw new InvalidOperationException($"{operation}: expected {status}, received {(int)response.StatusCode}");
        if (status != 404)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (operation == "publish")
            {
                if (json.GetProperty("notification").GetProperty("eventId").GetGuid() == Guid.Empty)
                    throw new InvalidOperationException("Missing event ID.");
                json = json.GetProperty("post");
                if (json.GetProperty("status").GetString() != "published" || json.GetProperty("title").GetString() != "Edited")
                    throw new InvalidOperationException("Incorrect publication.");
            }
            if (slug is not null && json.GetProperty("slug").GetString() != slug)
                throw new InvalidOperationException("Unexpected post.");
            if (status == 422 && json.GetProperty("errors").GetProperty("title")[0].GetString() != "A title is required.")
                throw new InvalidOperationException("Incorrect validation error.");
        }
        lock (_sampleLock)
        {
            if (!_samples.TryGetValue(operation, out var samples))
                _samples.Add(operation, samples = []);
            samples.Add(elapsed);
        }
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, audit);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private Task<long> BacklogAsync() => CountAsync("SELECT count(*) FROM post_notifications WHERE status IN ('pending','processing','failed')");

    private async Task<object> SnapshotAsync()
    {
        var gc = await http.GetFromJsonAsync<JsonElement>("/_diagnostics/gc");
        if (!gc.GetProperty("isServerGC").GetBoolean())
            throw new InvalidOperationException("Expected Server GC for both hosts.");
        var db = (await http.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db"))!;
        if (db.ConnectionTimeouts != 0)
            throw new InvalidOperationException("Database pool timeout.");
        return new { gc, db.PoolWaits, db.TotalPoolWaitDurationMs, db.ConnectionTimeouts, db.PendingRequests,
            db.ActiveConnections, db.IdleConnections, db.CommandsExecuted, backlog = await BacklogAsync() };
    }

    private async Task DrainAsync()
    {
        var timer = Stopwatch.StartNew();
        var initial = await BacklogAsync();
        while (await BacklogAsync() > 0)
        {
            if (timer.Elapsed.TotalSeconds > 45)
                throw new TimeoutException("Notifications did not drain within 45 seconds.");
            await Task.Delay(25);
        }
        Write(new { phase = "drain", initial, drainMs = timer.Elapsed.TotalMilliseconds });
    }

    private async Task VerifyAsync()
    {
        var matches = await CountAsync("""
            SELECT count(*) FROM posts p
            JOIN post_events e ON e.post_id = p.id AND e.event_type = 'post.published'
            JOIN post_notifications n ON n.post_id = p.id AND n.status = 'delivered'
            JOIN receiver_effects r ON r.event_id = n.event_id AND r.post_id = p.id AND r.slug = p.slug AND r.title = p.title
            WHERE p.status = 'published' AND p.title = 'Edited' AND p.body = 'Final' AND p.slug LIKE 'mix-%'
            """);
        foreach (var table in new[] { "post_events", "post_notifications", "receiver_effects" })
            if (await CountAsync($"SELECT count(*) FROM {table}") != _published)
                throw new InvalidOperationException($"Incorrect row count in {table}.");
        if (matches != _published || await CountAsync("SELECT count(*) FROM posts WHERE slug LIKE 'mix-%' OR slug = 'bad'") != _published)
            throw new InvalidOperationException("Publication, event and receiver effect do not agree.");
        Write(new { phase = "verified", matches, retries = await CountAsync("SELECT count(*) FROM post_notifications WHERE attempt_count > 1") });
    }

    private async Task RestartAsync(ProcessStartInfo host, Process process, string connectionString)
    {
        // Keep a committed delivery outstanding and an HTTP read in flight at SIGTERM.
        await using var receiverLock = await audit.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("LOCK TABLE receiver_effects IN ACCESS EXCLUSIVE MODE", audit, receiverLock))
            await command.ExecuteNonQueryAsync();
        await PublishAsync("mix-restart");
        var wait = Stopwatch.StartNew();
        while (await CountAsync("SELECT count(*) FROM post_notifications WHERE status = 'processing'") != 1)
        {
            if (wait.Elapsed.TotalSeconds > 5)
                throw new TimeoutException("Worker never claimed the restart probe.");
            await Task.Delay(10);
        }

        await using var blocker = new NpgsqlConnection(connectionString);
        await blocker.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("LOCK TABLE posts IN ACCESS EXCLUSIVE MODE", blocker, tx))
            await command.ExecuteNonQueryAsync();
        var read = SendAsync("shutdown", HttpMethod.Get, $"{Posts}/mix-restart", 200, slug: "mix-restart");
        await PostDatabaseInitializer.WaitForPostReaderAsync(tx, true);
        var stop = StopAsync(process);
        await Task.Delay(150);
        await tx.RollbackAsync();
        await Task.WhenAll(read, stop);
        await receiverLock.RollbackAsync();
        var backlog = await BacklogAsync();
        if (backlog != 1)
            throw new InvalidOperationException($"Expected one recoverable notification at shutdown, found {backlog}.");
        Write(new { phase = "restart", backlog, inFlightRead = 200 });
        using var restarted = Start(host);
        try
        {
            await ReadyAsync(restarted);
            await DrainAsync();
            await VerifyAsync();
            await SendAsync("restarted", HttpMethod.Get, $"{Posts}/mix-restart", 200, slug: "mix-restart");
            await StopAsync(restarted);
        }
        finally
        {
            await CleanupAsync(restarted);
        }
    }
}
