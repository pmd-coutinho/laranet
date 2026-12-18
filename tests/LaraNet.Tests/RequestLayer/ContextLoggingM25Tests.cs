using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Logging;
using LaraNet.Core.Queue;
using LaraNet.Core.Routing;
using LaraNet.Tests.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>A queued job that records the Context it runs with.</summary>
public sealed class ContextProbeJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public void Handle(JobLedger ledger)
    {
        ledger.Add($"{Name}:{LineFormatter.Json(Context.All())}:{LineFormatter.Json(Context.AllHidden())}");
        Context.Add("added_in_job", true);
    }
}

/// <summary>M25: Laravel's <c>Context</c> per request and per job, and the log channels.</summary>
[Collection(ContextCollection.Name)]
public sealed class ContextLoggingM25Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime, IDisposable
{
    private readonly string _logs = Path.Combine(Path.GetTempPath(), "laranet-m25-logs-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        Context.ClearCallbacks();
        if (Directory.Exists(_logs))
            Directory.Delete(_logs, recursive: true);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Requests
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ContextFromOneRequestNeverReachesAnother()
    {
        using var app = Application.Configure()
            .WithRoutes(r => r.Map(static router =>
            {
                router.Get("/set", static async (_, request) =>
                {
                    Context.Add("value", request.Query("v"));
                    Context.AddHidden("secret", "s-" + request.Query("v"));
                    await Task.Yield();
                    return Response.Text($"{Context.Get("value")}:{Context.All().Count}:{Context.AllHidden().Count}");
                });
                router.Get("/read", static (_, _) => ValueTask.FromResult(Response.Text($"{Context.All().Count}:{Context.AllHidden().Count}")));
            }))
            .Build();

        using var outer = Context.BeginScope();
        Context.Add("test_flow", "outside");

        var answers = await Task.WhenAll(Enumerable.Range(0, 32).Select(async i =>
            (i, (await app.Kernel.HandleAsync(M25Http.Create("GET", "/set?v=" + i), default)).TextBody)));
        foreach (var (i, body) in answers)
            Assert.Equal($"{i}:1:1", body);
        Assert.Equal("0:0", (await app.Kernel.HandleAsync(M25Http.Create("GET", "/read"), default)).TextBody);
        // The caller's own context is untouched.
        Assert.Equal(["test_flow"], Context.All().Keys);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Jobs and broadcasts
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AQueuedJobRunsWithTheDispatchingContextAndNothingElse()
    {
        await using var host = QueueHost.Create(db);
        using (Context.BeginScope())
        {
            Context.Add("trace", "abc");
            Context.Add("user", 7);
            Context.Push("crumbs", "a", "b");
            Context.AddHidden("token", "t0k3n");
            await host.Bus.Dispatch(new ContextProbeJob("first"));
        }
        using (Context.BeginScope())
        {
            await host.Bus.Dispatch(new ContextProbeJob("second"));
        }

        Context.Add("worker_flow", "not for jobs");
        await host.DrainAsync();
        Assert.Equal(
            [
                """first:{"trace":"abc","user":7,"crumbs":["a","b"]}:{"token":"t0k3n"}""",
                "second:{}:{}",
            ],
            host.Ledger.Entries);
        // What the job added stayed in the job.
        Assert.False(Context.Has("added_in_job"));
    }

    [Fact]
    public async Task TheSyncQueueRunsTheJobInItsOwnContext()
    {
        await using var host = QueueHost.Create(null);
        using var scope = Context.BeginScope();
        Context.Add("trace", "sync");
        Context.AddHidden("token", "h");
        await host.Queue.Connection("sync").PushAsync(new ContextProbeJob("sync"));
        Assert.Equal(["""sync:{"trace":"sync"}:{"token":"h"}"""], host.Ledger.Entries);
        Assert.False(Context.Has("added_in_job"));
        Assert.Equal("sync", Context.Get("trace"));
    }

    [Fact]
    public async Task AJobPayloadCarriesTheContextUnderLaravelsKeyOnlyWhenThereIsSome()
    {
        await using var host = QueueHost.Create(null);
        var queue = (QueueBase)host.Queue.Connection("null");
        using var scope = Context.BeginScope();
        Assert.False(JsonNode.Parse(queue.CreatePayload(new ContextProbeJob("x"), "default"))!.AsObject().ContainsKey(ContextPayload.Key));

        Context.Add("trace", "abc");
        Context.AddHidden("token", "h");
        // A queued broadcast is an ordinary job: it carries the context too.
        var broadcast = JsonNode.Parse(queue.CreatePayload(new BroadcastEventJob { EventName = "Shipped", Channels = ["orders"] }, "default"))!;
        Assert.Equal("""{"data":{"trace":"abc"},"hidden":{"token":"h"}}""", broadcast[ContextPayload.Key]!.ToJsonString());

        // Dehydrating callbacks change a copy, not the request's context.
        Context.Dehydrating(static c => c.AddHidden("added", 1));
        var payload = JsonNode.Parse(queue.CreatePayload(new ContextProbeJob("x"), "default"))!;
        Assert.Equal(1, payload[ContextPayload.Key]!["hidden"]!["added"]!.GetValue<long>());
        Assert.False(Context.Current.HasHidden("added"));
    }

    private sealed class ContextBroadcaster : IBroadcaster
    {
        public List<string> Seen { get; } = [];

        public Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
        {
            lock (Seen)
                Seen.Add($"{eventName}:{LineFormatter.Json(Context.All())}:{LineFormatter.Json(Context.AllHidden())}");
            return Task.CompletedTask;
        }
    }

    // M25 review: a queued broadcast is not only serialized with the context; the worker runs it with that context.
    [Fact]
    public async Task AQueuedBroadcastRunsWithTheDispatchingContext()
    {
        var broadcaster = new ContextBroadcaster();
        await using var host = QueueHost.Create(db, services: s => s.AddBroadcasting(o =>
        {
            o.Extend("context", _ => broadcaster);
            o.Default = "context";
        }));
        using (Context.BeginScope())
        {
            Context.Add("trace", "abc");
            Context.AddHidden("token", "h");
            await host.Bus.Dispatch(new BroadcastEventJob { EventName = "Shipped", Channels = ["orders"] });
        }
        using (Context.BeginScope())
            await host.Bus.Dispatch(new BroadcastEventJob { EventName = "Plain", Channels = ["orders"] });

        Context.Add("worker_flow", "not for jobs");
        try
        {
            await host.DrainAsync();
        }
        finally
        {
            Context.Forget("worker_flow");
        }
        Assert.Equal(["""Shipped:{"trace":"abc"}:{"token":"h"}""", "Plain:{}:{}"], broadcaster.Seen);
    }

    [Fact]
    public void HydrationReadsOnlyTheSafeSubset()
    {
        var hydrated = new ContextRepository().Hydrate("""{"data":{"a":{"$type":"System.IO.FileInfo, System.IO","FileName":"/etc/passwd"},"n":1,"f":1.5,"l":[true,null]},"hidden":[]}""");
        var a = Assert.IsType<Dictionary<string, object?>>(hydrated.Get("a"));
        Assert.Equal("/etc/passwd", a["FileName"]);
        Assert.IsType<long>(hydrated.Get("n"));
        Assert.IsType<double>(hydrated.Get("f"));
        Assert.IsType<List<object?>>(hydrated.Get("l"));
        Assert.Empty(hydrated.AllHidden());

        var deep = new string('[', 40) + new string(']', 40);
        Assert.ThrowsAny<JsonException>(() => new ContextRepository().Hydrate("{\"data\":{\"d\":" + deep + "}}"));
        // Only values of the subset go in.
        Assert.Throws<ArgumentException>(() => new ContextRepository().Add("file", new FileInfo("/tmp/x")));
    }

    [Fact]
    public async Task AJobWhosePayloadContextCannotBeReadFailsInsteadOfStoppingTheWorker()
    {
        await using var host = QueueHost.Create(db);
        using (Context.BeginScope())
        {
            Context.Add("trace", "ok");
            await host.Bus.Dispatch(new ContextProbeJob("broken"));
        }
        var deep = new string('[', 40) + new string(']', 40);
        await using (var command = db.DataSource.CreateCommand($$"""UPDATE jobs SET payload = jsonb_set(payload::jsonb, '{illuminate:log:context,data,trace}', '{{deep}}'::jsonb)::text"""))
            await command.ExecuteNonQueryAsync();
        using (Context.BeginScope())
            await host.Bus.Dispatch(new ContextProbeJob("fine"));

        await host.DrainAsync(configure: o => o.MaxTries = 1);
        Assert.Equal(["fine:{}:{}"], host.Ledger.Entries);
        Assert.Equal(1, await host.Failer.CountAsync());
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Logging
    // ---------------------------------------------------------------------------------------------------------------

    private sealed class Capture : ILogHandler
    {
        public List<LogRecord> Records { get; } = [];

        public LogSeverity Level { get; init; } = LogSeverity.Debug;

        public void Write(LogRecord record)
        {
            lock (Records)
                Records.Add(record);
        }
    }

    private LogManager Manager(Dictionary<string, object?> channels, string @default = "main")
        => new(new ConfigRepository(new Dictionary<string, object?>
        {
            ["logging"] = new Dictionary<string, object?> { ["default"] = @default, ["channels"] = channels },
        }), environment: "testing", storagePath: _logs);

    [Fact]
    public void WithContextAndShareContextLastForOneRequestOrJob()
    {
        var capture = new Capture();
        using var manager = Manager(new() { ["main"] = new Dictionary<string, object?> { ["driver"] = "capture" } });
        manager.Extend("capture", _ => [capture]);

        using (Context.BeginScope())
        {
            manager.ShareContext(new Dictionary<string, object?> { ["shared"] = "s" });
            manager.WithContext(new Dictionary<string, object?> { ["request"] = "r1" });
            manager.Channel().Info("first", new Dictionary<string, object?> { ["call"] = 1 });
            Context.AddHidden("token", "never-logged");
            manager.Channel().WithoutContext("shared");
            manager.Channel().Info("second");
        }
        using (Context.BeginScope())
            manager.Channel().Info("other request");

        Assert.Equal("""{"shared":"s","request":"r1","call":1}""", LineFormatter.Json(capture.Records[0].Context));
        Assert.Equal("""{"request":"r1"}""", LineFormatter.Json(capture.Records[1].Context));
        Assert.Empty(capture.Records[2].Context);
        Assert.All(capture.Records, static r => Assert.DoesNotContain("never-logged", LineFormatter.Format(r), StringComparison.Ordinal));
    }

    [Fact]
    public void SingleDailyStackAndNullChannelsWriteWhereLaravelsDo()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var single = Path.Combine(_logs, "laravel.log");
        var daily = Path.Combine(_logs, "daily.log");
        using var manager = new LogManager(new ConfigRepository(new Dictionary<string, object?>
        {
            ["logging"] = new Dictionary<string, object?>
            {
                ["default"] = "stack",
                ["channels"] = new Dictionary<string, object?>
                {
                    ["stack"] = new Dictionary<string, object?> { ["driver"] = "stack", ["channels"] = new List<object?> { "single", "daily", "quiet" } },
                    ["single"] = new Dictionary<string, object?> { ["driver"] = "single", ["path"] = single, ["level"] = "debug", ["replace_placeholders"] = true },
                    ["daily"] = new Dictionary<string, object?> { ["driver"] = "daily", ["path"] = daily, ["level"] = "warning", ["days"] = 2L },
                    ["quiet"] = new Dictionary<string, object?> { ["driver"] = "monolog", ["handler"] = "Monolog\\Handler\\NullHandler" },
                    ["slack"] = new Dictionary<string, object?> { ["driver"] = "slack", ["url"] = "https://hooks.invalid" },
                    ["emergency"] = new Dictionary<string, object?> { ["path"] = Path.Combine(_logs, "emergency.log") },
                },
            },
        }), environment: "production", storagePath: _logs, time: time);

        manager.Channel().Info("Hello {name}", new Dictionary<string, object?> { ["name"] = "Ada" });
        manager.Channel().Warning("Careful");
        Assert.Equal(
            "[2026-12-18 10:00:00] production.INFO: Hello Ada {\"name\":\"Ada\"} \n[2026-12-18 10:00:00] production.WARNING: Careful  \n",
            File.ReadAllText(single));
        var todays = Path.Combine(_logs, "daily-2026-12-18.log");
        Assert.Equal("[2026-12-18 10:00:00] production.WARNING: Careful  \n", File.ReadAllText(todays));

        // Daily rotation keeps `days` files.
        foreach (var day in new[] { 19, 20, 21 })
        {
            time.Advance(TimeSpan.FromDays(1));
            manager.Channel("daily").Error("Day " + day);
        }
        Assert.Equal(["daily-2026-12-20.log", "daily-2026-12-21.log"],
            Directory.EnumerateFiles(_logs, "daily-*.log").Select(Path.GetFileName).Order());

        // A driver LaraNet documents only falls back to the emergency logger, as Laravel does when a channel fails.
        manager.Channel("slack").Critical("Down");
        var emergency = File.ReadAllText(Path.Combine(_logs, "emergency.log"));
        Assert.Contains("laravel.EMERGENCY: Unable to create configured logger. Using emergency logger.", emergency, StringComparison.Ordinal);
        Assert.Contains("CRITICAL: Down", emergency, StringComparison.Ordinal);
    }

    [Fact]
    public void MicrosoftLoggingWritesToTheDefaultChannelWithContextAndNeverHiddenContext()
    {
        var capture = new Capture { Level = LogSeverity.Info };
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?>
        {
            ["logging"] = new Dictionary<string, object?>
            {
                ["default"] = "main",
                ["channels"] = new Dictionary<string, object?> { ["main"] = new Dictionary<string, object?> { ["driver"] = "capture", ["level"] = "info" } },
            },
        }));
        services.AddLogChannels(m => m.Extend("capture", _ => [capture]));
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<ContextLoggingM25Tests>>();

        using var scope = Context.BeginScope();
        Context.Add("request_id", "r-9");
        Context.AddHidden("token", "never-logged");
        logger.LogDebug("dropped below the channel's level");
        logger.LogInformation("Order {OrderId} shipped", 42);
        logger.LogError(new InvalidOperationException("boom"), "Failed");

        Assert.Equal(2, capture.Records.Count);
        Assert.Equal("Order 42 shipped", capture.Records[0].Message);
        Assert.Equal(42, capture.Records[0].Context["OrderId"]);
        Assert.Equal("r-9", capture.Records[0].Extra["request_id"]);
        Assert.IsType<InvalidOperationException>(capture.Records[1].Context["exception"]);
        Assert.All(capture.Records, static r => Assert.DoesNotContain("never-logged", LineFormatter.Format(r), StringComparison.Ordinal));
    }
}
