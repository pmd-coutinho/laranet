extern alias Sample;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using FakeBus = LaraNet.Testing.Fakes.Bus;
using FakeQueue = LaraNet.Testing.Fakes.Queue;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using DeliverPublicationNotification = Sample::Publishing.App.App.Jobs.DeliverPublicationNotification;

namespace LaraNet.Tests.Queue;

/// <summary>
/// M16: M5's publication notifications as a queued job. The same durability guarantees as M5's outbox worker
/// (PublishNotifyM5Tests, which still run against M5's worker for the baselines): the job is inserted in the
/// publish transaction, survives restarts, retries the same event id after a failure between send and
/// acknowledgement with one visible effect, dead-letters after its tries (in failed_jobs and on the notification
/// row, inspectable over HTTP), and concurrent workers never deliver twice.
/// </summary>
[Collection("PostgresM1")]
public sealed class PublishNotifyQueueM16Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    private string ConnectionString => _schema.ConnectionString;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private Application BuildApp(
        IPublishFailureInjector? publishFaults = null,
        INotificationWorkerFailureInjector? workerFaults = null,
        INotificationReceiver? receiver = null,
        Action<IServiceCollection>? configure = null)
        => Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(ConnectionString, maxPoolSize: 16)))
            .WithServices(s =>
            {
                s.AddSingleton<ILogger<HttpKernel>>(Microsoft.Extensions.Logging.Abstractions.NullLogger<HttpKernel>.Instance);
                s.Replace(ServiceDescriptor.Singleton(new NotificationWorkerOptions { BaseRetryDelay = TimeSpan.Zero }));
                if (publishFaults is not null)
                    s.Replace(ServiceDescriptor.Singleton(publishFaults));
                if (workerFaults is not null)
                    s.Replace(ServiceDescriptor.Singleton(workerFaults));
                if (receiver is not null)
                    s.Replace(ServiceDescriptor.Singleton(receiver));
                configure?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, false)))
            .Build();

    private static Task<int> WorkAsync(Application app) => new QueueWorker(app.Services) { ExitOverride = _ => { } }
        .DaemonAsync("database", DeliverPublicationNotification.Queue, new WorkerOptions
        {
            StopWhenEmpty = true,
            Sleep = 0,
            MaxTries = NotificationDefaults.MaxAttempts,
            TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob,
            HandleSignals = false,
            Memory = 0,
        });

    private static async Task<long> JobsAsync(Application app)
        => await app.Services.GetRequiredService<QueueManager>().Connection("database").SizeAsync(DeliverPublicationNotification.Queue);

    private static async Task<PostNotificationEntity> RowAsync(Application app, Guid eventId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PublishingDbContext>().PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
    }

    private static async Task<(int Status, string Body)> SendAsync(Application app, string method, string path, Dictionary<string, string>? query = null)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        await app.Kernel.HandleAsync(Request.Create(method, path, query: query), CancellationToken.None, context.Response);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private static async Task<Guid> PublishAsync(Application app, string slug = "draft-welcome")
    {
        var (status, body) = await SendAsync(app, "POST", $"/api/v1/posts/{slug}/publish");
        Assert.Equal(200, status);
        return JsonSerializer.Deserialize(body, PublishingJsonContext.Default.PublishPostResponse)!.Notification!.EventId;
    }

    [Fact]
    public async Task A_failed_publish_queues_nothing_and_a_committed_one_queues_exactly_one_job()
    {
        var faults = new Faults();
        await using var app = BuildApp(publishFaults: faults);
        var receiver = app.Services.GetRequiredService<DeduplicatingNotificationReceiver>();

        foreach (var arm in new Action[] { () => faults.Post = true, () => faults.Event = true, () => faults.Notification = true })
        {
            faults.Post = faults.Event = faults.Notification = false;
            arm();
            Assert.Equal(500, (await SendAsync(app, "POST", "/api/v1/posts/draft-welcome/publish")).Status);
            Assert.Equal(0, await JobsAsync(app));
        }
        faults.Post = faults.Event = faults.Notification = false;

        var eventId = await PublishAsync(app);
        Assert.Equal(1, await JobsAsync(app));
        Assert.Equal(409, (await SendAsync(app, "POST", "/api/v1/posts/draft-welcome/publish")).Status);
        Assert.Equal(1, await JobsAsync(app));

        await WorkAsync(app);
        Assert.Equal(1, receiver.RawDeliveryCount);
        Assert.True(receiver.HasEffect(eventId));
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Delivered, row.Status);
        Assert.Equal(1, row.AttemptCount);
        Assert.NotNull(row.DeliveredAtUtc);
        Assert.Equal(0, await JobsAsync(app));
    }

    /// <summary>
    /// M19 phase 2a: the same publish, asserted with Laravel's fakes (<c>Queue::fake()</c>, <c>Bus::fake()</c>) through the
    /// test client: one notification job on the notifications queue for the event, none for the 409, and nothing in the
    /// real queue.
    /// </summary>
    [Fact]
    public async Task Publishing_queues_one_notification_job_asserted_with_the_queue_and_bus_fakes()
    {
        await using var app = BuildApp();
        await using var test = LaraNet.Testing.TestApplication.For(app);

        using (var queue = FakeQueue.Fake(test))
        {
            var response = (await test.PostAsync("/api/v1/posts/draft-welcome/publish")).AssertOk();
            var eventId = Guid.Parse(response.Json("notification.eventId")!.GetValue<string>());
            queue.AssertPushedOn<DeliverPublicationNotification>(DeliverPublicationNotification.Queue,
                job => job.EventId == eventId && job.MaxAttempts == NotificationDefaults.MaxAttempts && job.RetryBackoff is { Length: > 0 });
            queue.AssertPushedWithoutChain<DeliverPublicationNotification>();
            queue.AssertCount(1);

            (await test.PostAsync("/api/v1/posts/draft-welcome/publish")).AssertStatus(409);
            queue.AssertCount(1);
        }
        Assert.Equal(0, await JobsAsync(app));

        using var bus = FakeBus.Fake(test);
        await PostDatabaseInitializer.ResetAndSeedAsync(ConnectionString);
        (await test.PostAsync("/api/v1/posts/draft-welcome/publish")).AssertOk();
        bus.AssertDispatchedOnce<DeliverPublicationNotification>();
        bus.AssertDispatched<DeliverPublicationNotification>(job => job.QueueName == DeliverPublicationNotification.Queue);
        bus.AssertNotDispatchedSync<DeliverPublicationNotification>();
        Assert.Equal(0, await JobsAsync(app));
    }

    [Fact]
    public async Task Committed_jobs_survive_a_restart()
    {
        Guid eventId;
        await using (var first = BuildApp())
            eventId = await PublishAsync(first);

        await using var second = BuildApp();
        Assert.Equal(1, await JobsAsync(second));
        await WorkAsync(second);
        Assert.Equal(NotificationStatus.Delivered, (await RowAsync(second, eventId)).Status);
        Assert.True(second.Services.GetRequiredService<DeduplicatingNotificationReceiver>().HasEffect(eventId));
    }

    [Fact]
    public async Task A_failure_after_sending_before_acknowledging_retries_the_same_event_with_one_visible_effect()
    {
        await using var app = BuildApp(workerFaults: new FailFirstAck());
        var receiver = app.Services.GetRequiredService<DeduplicatingNotificationReceiver>();
        var eventId = await PublishAsync(app);

        await WorkAsync(app);
        Assert.Equal(2, receiver.RawDeliveryCount);
        Assert.Equal(2, receiver.GetDeliveryCount(eventId));
        Assert.Equal(1, receiver.DuplicateDeliveryCount);
        Assert.Equal(1, receiver.UniqueEffectCount);
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Delivered, row.Status);
        Assert.Equal(2, row.AttemptCount);
        Assert.Null(row.LastError);
    }

    [Fact]
    public async Task Exhausted_tries_dead_letter_the_notification_and_retry_brings_it_back()
    {
        var receiver = new SwitchableReceiver("downstream webhook 503");
        await using var app = BuildApp(receiver: receiver);
        var eventId = await PublishAsync(app);

        await WorkAsync(app);
        Assert.Equal(NotificationDefaults.MaxAttempts, receiver.Attempts);
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Failed, row.Status);
        Assert.Equal(NotificationDefaults.MaxAttempts, row.AttemptCount);
        Assert.Contains("downstream webhook 503", row.LastError);
        var failer = app.Services.GetRequiredService<IFailedJobProvider>();
        var failed = Assert.Single(await failer.AllAsync());
        Assert.Equal(DeliverPublicationNotification.Queue, failed.Queue);
        Assert.Contains(eventId.ToString(), failed.Payload);

        var (status, body) = await SendAsync(app, "GET", "/api/v1/notifications", new() { ["status"] = NotificationStatus.Failed });
        Assert.Equal(200, status);
        var item = Assert.Single(JsonSerializer.Deserialize(body, PublishingJsonContext.Default.NotificationListResponse)!.Items);
        Assert.Equal(eventId, item.EventId);

        // queue:retry: the job runs again from attempt 1 and, with the receiver back, delivers.
        receiver.Fail = false;
        await FailedJobRetry.RetryAsync(app.Services, failed.Id);
        await WorkAsync(app);
        Assert.Equal(NotificationStatus.Delivered, (await RowAsync(app, eventId)).Status);
        Assert.Empty(await failer.AllAsync());
    }

    [Fact]
    public async Task Concurrent_workers_deliver_each_notification_once()
    {
        const int drafts = 24;
        await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(ConnectionString, drafts, "queue-m16");
        await using var app = BuildApp();
        var receiver = app.Services.GetRequiredService<DeduplicatingNotificationReceiver>();
        for (var i = 1; i <= drafts; i++)
            await PublishAsync(app, $"queue-m16-{i:D6}");
        Assert.Equal(drafts, await JobsAsync(app));

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => WorkAsync(app))));
        Assert.Equal(drafts, receiver.RawDeliveryCount);
        Assert.Equal(drafts, receiver.UniqueEffectCount);
        Assert.Equal(0, receiver.DuplicateDeliveryCount);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        Assert.Equal(drafts, await db.PostNotifications.CountAsync(n => n.Status == NotificationStatus.Delivered && n.AttemptCount == 1));
    }

    [Fact]
    public async Task Live_Kestrel_publish_is_delivered_by_the_in_process_queue_worker()
    {
        await using var app = BuildApp(configure: s => s.AddQueueWorker(w =>
        {
            w.Queue = DeliverPublicationNotification.Queue;
            w.Options.Sleep = 0.05;
            w.Options.MaxTries = NotificationDefaults.MaxAttempts;
        }));
        using var cts = new CancellationTokenSource();
        var port = TestPorts.Free();
        var server = app.RunAsync(port, cts.Token);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            for (var i = 0; ; i++)
            {
                try
                {
                    if ((await client.GetAsync("/health")).IsSuccessStatusCode)
                        break;
                }
                catch (HttpRequestException) when (i < 100)
                {
                }
                await Task.Delay(50);
            }
            using var published = await client.PostAsync("/api/v1/posts/draft-welcome/publish", null);
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
            var eventId = (await published.Content.ReadFromJsonAsync(PublishingJsonContext.Default.PublishPostResponse))!.Notification!.EventId;

            NotificationRecord? record = null;
            for (var i = 0; i < 200 && record?.Status != NotificationStatus.Delivered; i++)
            {
                await Task.Delay(25);
                record = await client.GetFromJsonAsync($"/api/v1/notifications/{eventId}", PublishingJsonContext.Default.NotificationRecord);
            }
            Assert.Equal(NotificationStatus.Delivered, record!.Status);
            var diagnostics = await client.GetFromJsonAsync("/_diagnostics/notifications", PublishingJsonContext.Default.NotificationDiagnosticsSnapshot);
            Assert.True(diagnostics!.WorkerEnabled);
            Assert.Equal(1, diagnostics.UniqueEffects);
        }
        finally
        {
            cts.Cancel();
            await server;
        }
    }

    private sealed class Faults : IPublishFailureInjector
    {
        public bool Post, Event, Notification;

        public void AfterPostUpdated(int postId, string slug)
        {
            if (Post) throw new InvalidOperationException("injected after post");
        }

        public void AfterEventInserted(int postId, string slug)
        {
            if (Event) throw new InvalidOperationException("injected after event");
        }

        public void AfterNotificationInserted(int postId, string slug, Guid eventId)
        {
            if (Notification) throw new InvalidOperationException("injected after notification");
        }
    }

    private sealed class FailFirstAck : INotificationWorkerFailureInjector
    {
        public void BeforeAcknowledge(Guid eventId, int attempt)
        {
            if (attempt == 1)
                throw new IOException($"Simulated crash before ack for {eventId}.");
        }
    }

    private sealed class SwitchableReceiver(string message) : INotificationReceiver
    {
        private int _attempts;
        public volatile bool Fail = true;
        public int Attempts => Volatile.Read(ref _attempts);

        public ValueTask DeliverAsync(PublicationNotificationMessage notification, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _attempts);
            if (Fail)
                throw new InvalidOperationException(message);
            return ValueTask.CompletedTask;
        }
    }
}
