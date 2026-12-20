using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Cli;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Core.Logging;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Events;
using LaraNet.Core.Scheduling;
using LaraNet.Core.Views;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using LaraNet.Telescope;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using TelescopeService = LaraNet.Telescope.Telescope;

namespace LaraNet.Tests.TelescopeM28;

public sealed class TelescopeSampleJob : Job
{
    public void Handle() { }
}

public sealed class TelescopeSampleNotifiable(string id) : INotifiable
{
    public string NotifiableKey => id;
    public string NotifiableType => nameof(TelescopeSampleNotifiable);
    public object? RouteNotificationFor(string channel, Notification notification) => "bob@example.com";
}

public sealed class TelescopeSampleNotification : Notification, IDatabaseNotification
{
    public override IReadOnlyList<string> Via(INotifiable notifiable) => ["database"];
    public JsonObject ToDatabase(INotifiable notifiable) => new() { ["msg"] = "hi" };
}

[Collection("TelescopeM28")]
public sealed class TelescopeWatchersTests
{
    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _keepAlive;
        public AdoNetEntriesRepository Repo { get; }
        public TelescopeBuffer Buffer { get; }
        public EventDispatcher Events { get; }
        public TelescopeService Telescope { get; }

        private Harness(SqliteConnection keepAlive, AdoNetEntriesRepository repo, TelescopeBuffer buffer, EventDispatcher events, TelescopeService telescope)
        {
            _keepAlive = keepAlive;
            Repo = repo;
            Buffer = buffer;
            Events = events;
            Telescope = telescope;
        }

        public static async Task<Harness> CreateAsync(Action<TelescopeOptions>? configure = null)
        {
            var dbName = $"telescope_watchers_{Guid.NewGuid():N}";
            var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
            var keepAlive = new SqliteConnection(cs);
            keepAlive.Open();

            var options = new TelescopeOptions
            {
                Enabled = true,
                FlushInterval = TimeSpan.FromMilliseconds(25),
            };
            options.Watchers.Log.Level = LogSeverity.Debug;
            configure?.Invoke(options);

            var repo = new AdoNetEntriesRepository(() => new SqliteConnection(cs));
            await repo.EnsureSchemaAsync();

            var buffer = new TelescopeBuffer(repo, options);
            await buffer.StartAsync(CancellationToken.None);

            var scrubber = new TelescopeScrubber(options);
            var telescope = new TelescopeService(options, buffer, scrubber, repo, enabled: true);
            var events = new EventDispatcher();
            TelescopeServiceCollectionExtensions.RegisterWatchers(telescope, events);

            return new Harness(keepAlive, repo, buffer, events, telescope);
        }

        public Task FlushAsync() => Telescope.FlushAsync();

        public async ValueTask DisposeAsync()
        {
            await Buffer.StopAsync(CancellationToken.None);
            Buffer.Dispose();
            _keepAlive.Dispose();
        }
    }

    [Fact]
    public async Task All_18_Watchers_Record_Expected_Entries()
    {
        await using var h = await Harness.CreateAsync();

        // 1. RequestWatcher
        var req = Request.Create("GET", "/api/widgets?password=secret&page=2");
        var resp = Response.Text("ok", 200);
        h.Events.Dispatch(new RequestStarting(req));
        h.Events.Dispatch(new RequestHandled(req, resp, TimeSpan.FromMilliseconds(12.5), "/api/widgets", "widgets.index", 0));

        // 2. QueryWatcher (slow + secret binding)
        h.Events.Dispatch(new QueryExecuted(
            "sqlite",
            "INSERT INTO users (email, password) VALUES (@p0, @p1)",
            [new QueryParameter("@p0", "alice@example.com"), new QueryParameter("@p1", "SuperSecret123")],
            TimeSpan.FromMilliseconds(155.4)));

        // 3. ModelWatcher
        h.Events.Dispatch(new ModelHydrated(typeof(CustomDomainEvent), "App.Models.User"));

        // 4. ExceptionWatcher
        h.Events.Dispatch(new ExceptionReported(new InvalidOperationException("Something went wrong"), LogLevel.Error, null, req));

        // 5. LogWatcher
        h.Events.Dispatch(new MessageLogged(
            LogSeverity.Error,
            "Order failed",
            new Dictionary<string, object?> { ["order_id"] = 99 },
            new Dictionary<string, object?>(),
            "single",
            DateTimeOffset.UtcNow));

        // 6. CommandWatcher
        var cmdDesc = CommandDescriptor.Parse("app:sync", static _ => throw new NotImplementedException());
        var cmdInput = CommandInput.Parse(cmdDesc.Definition, []);
        h.Events.Dispatch(new CommandStarting("app:sync", cmdInput));
        h.Events.Dispatch(new CommandFinished("app:sync", cmdInput, 0, TimeSpan.FromMilliseconds(42.0)));

        // 7. ScheduleWatcher
        var spBuilder = new ServiceCollection();
        spBuilder.AddSingleton<IEventDispatcher>(h.Events);
        using var emptySp = spBuilder.BuildServiceProvider();
        var schedule = new Schedule(emptySp);
        var scheduled = schedule.Call(() => { });
        h.Events.Dispatch(new ScheduledTaskFinished(scheduled, 8.2));

        // 8. JobWatcher
        h.Events.Dispatch(new JobQueued("redis", "default", "job-1", new TelescopeSampleJob(), "{\"job\":\"TelescopeSampleJob\"}", null));

        // 9. BatchWatcher
        var batchRepo = new InMemoryBatchRepository();
        var batch = await batchRepo.StoreAsync(new PendingBatch(emptySp, [new TelescopeSampleJob()]));
        h.Events.Dispatch(new BatchDispatched(batch));

        // 10. MailWatcher (send via ArrayTransport to produce a real SentMessage)
        var transport = new ArrayTransport();
        var mailer = new Mailer("array", transport, new MailOptions { From = new Address("no-reply@example.com", "App") }, emptySp);
        await mailer.HtmlAsync("<h1>Hello</h1>", m => m.To("bob@example.com", "Bob").Subject("Welcome!"));

        // 11. NotificationWatcher
        h.Events.Dispatch(new NotificationSent(new TelescopeSampleNotifiable("1"), new TelescopeSampleNotification(), "database", "ok"));

        // 12. GateWatcher
        h.Events.Dispatch(new GateEvaluated("User:1", "edit-post", PolicyResult.Allow(), ["Post:5"]));

        // 13. EventWatcher
        h.Events.Dispatch(new CustomDomainEvent("order.placed"));

        // 14. CacheWatcher
        h.Events.Dispatch(new CacheHit("redis", "users:1", "{\"id\":1}"));

        // 15. RedisWatcher
        RedisCommandObserver.Record("default", "GET users:1", TimeSpan.FromMilliseconds(1.2));

        // 16. ViewWatcher
        ViewRenderer.NotifyRendered("emails.welcome", "/views/emails/welcome.blade.html", ["user"]);

        // 17. ClientRequestWatcher
        var clientReq = new ClientRequest("GET", "https://api.example.com/v1/items", [], [], null, null, new Dictionary<string, object?>());
        var clientResp = new ClientResponse(200, "{\"ok\":true}"u8.ToArray(), null);
        h.Events.Dispatch(new RequestSending(clientReq));
        h.Events.Dispatch(new ResponseReceived(clientReq, clientResp));

        // 18. DumpWatcher
        h.Telescope.RecordDump("debug-payload-42");

        await h.FlushAsync();

        string[] expectedTypes =
        [
            EntryType.Request, EntryType.Query, EntryType.Model, EntryType.Exception,
            EntryType.Log, EntryType.Command, EntryType.Schedule, EntryType.Job,
            EntryType.Batch, EntryType.Mail, EntryType.Notification, EntryType.Gate,
            EntryType.Event, EntryType.Cache, EntryType.Redis, EntryType.View,
            EntryType.ClientRequest, EntryType.Dump,
        ];

        foreach (var type in expectedTypes)
        {
            var found = await h.Repo.GetAsync(type, new EntryQueryOptions { Limit = 10 });
            Assert.True(found.Count >= 1, $"Expected at least 1 entry for watcher type '{type}', found 0.");
        }

        // Verify query watcher marked slow & scrubbed password binding
        var queries = await h.Repo.GetAsync(EntryType.Query, new EntryQueryOptions());
        Assert.Contains("slow", queries[0].Tags);
        var bindings = queries[0].Content["bindings"]!.AsObject();
        Assert.Equal("alice@example.com", bindings["@p0"]?.GetValue<string>());
        Assert.Equal("********", bindings["@p1"]?.GetValue<string>());
    }

    [Fact]
    public async Task Filter_Tag_WithoutRecording_And_Pause_Resume_Work()
    {
        await using var h = await Harness.CreateAsync();

        h.Telescope.Filter(e => e.Content["message"]?.GetValue<string>() != "ignore-me");
        h.Telescope.Tag(e => ["env:test"]);

        static MessageLogged Log(string msg) => new(
            LogSeverity.Error, msg, new Dictionary<string, object?>(), new Dictionary<string, object?>(), "single", DateTimeOffset.UtcNow);

        h.Events.Dispatch(Log("ignore-me"));
        h.Events.Dispatch(Log("keep-me"));

        h.Telescope.WithoutRecording(() =>
        {
            h.Events.Dispatch(Log("suppressed"));
        });

        h.Telescope.StopRecording();
        h.Events.Dispatch(Log("while-paused"));
        h.Telescope.StartRecording();
        h.Events.Dispatch(Log("after-resume"));

        await h.FlushAsync();

        var logs = await h.Repo.GetAsync(EntryType.Log, new EntryQueryOptions());
        var messages = logs.Select(l => l.Content["message"]?.GetValue<string>()).ToList();
        Assert.Equal(2, messages.Count);
        Assert.Contains("keep-me", messages);
        Assert.Contains("after-resume", messages);
        Assert.All(logs, l => Assert.Contains("env:test", l.Tags));
    }

    private sealed record CustomDomainEvent(string Name);
}
