extern alias Sample;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;

namespace LaraNet.Tests;

public sealed class PublishNotifyM5UnitTests
{
    [Fact]
    public async Task DeduplicatingNotificationReceiver_DeduplicatesDuplicateDeliveriesByEventId()
    {
        var receiver = new DeduplicatingNotificationReceiver();
        var firstEventId = Guid.NewGuid();
        var secondEventId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await receiver.DeliverAsync(new PublicationNotificationMessage(firstEventId, 1, "post-1", "Post 1", PostEventTypes.Published, now, 1));
        await receiver.DeliverAsync(new PublicationNotificationMessage(firstEventId, 1, "post-1", "Post 1", PostEventTypes.Published, now, 2));
        await receiver.DeliverAsync(new PublicationNotificationMessage(firstEventId, 1, "post-1", "Post 1", PostEventTypes.Published, now, 3));
        await receiver.DeliverAsync(new PublicationNotificationMessage(secondEventId, 2, "post-2", "Post 2", PostEventTypes.Published, now, 1));

        Assert.Equal(4, receiver.RawDeliveryCount);
        Assert.Equal(2, receiver.UniqueEffectCount);
        Assert.Equal(2, receiver.DuplicateDeliveryCount);
        Assert.Equal(3, receiver.GetDeliveryCount(firstEventId));
        Assert.Equal(1, receiver.GetDeliveryCount(secondEventId));
        Assert.True(receiver.HasEffect(firstEventId));
        Assert.True(receiver.HasEffect(secondEventId));
    }

    [Fact]
    public async Task ApplicationRunAsync_StartsAndGracefullyStopsHostedWorkersInOrder()
    {
        var events = new ConcurrentQueue<string>();

        await using var app = Application.Configure()
            .WithServices(s => s.AddSingleton(events))
            .WithWorker(sp => new LifecycleProbeWorker("first", sp.GetRequiredService<ConcurrentQueue<string>>()))
            .WithWorker(sp => new LifecycleProbeWorker("second", sp.GetRequiredService<ConcurrentQueue<string>>()))
            .WithRoutes(routes => routes.Map(r => r.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("OK")))))
            .Build();

        using var cts = new CancellationTokenSource();
        var port = TestPorts.Free();
        var serverTask = app.RunAsync(port, cts.Token);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var ready = false;
            for (var i = 0; i < 50; i++)
            {
                if (serverTask.IsFaulted)
                    await serverTask;
                try
                {
                    using var resp = await client.GetAsync("/health");
                    if (resp.IsSuccessStatusCode)
                    {
                        ready = true;
                        break;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(50);
            }

            if (!ready)
                throw new TimeoutException($"Server on port {port} did not become ready.");
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }

        Assert.Equal(["start:first", "start:second", "stop:second", "stop:first"], events.ToArray());
    }

    [Fact]
    public async Task ApplicationRunAsync_PreCanceledToken_ReturnsImmediatelyWithoutStartingWorkers()
    {
        var events = new ConcurrentQueue<string>();

        await using var app = Application.Configure()
            .WithServices(s => s.AddSingleton(events))
            .WithWorker(sp => new LifecycleProbeWorker("only", sp.GetRequiredService<ConcurrentQueue<string>>()))
            .Build();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await app.RunAsync(TestPorts.Free(), cts.Token);
        Assert.Empty(events);
    }

    [Fact]
    public async Task ApplicationRunAsync_WhenSecondWorkerFailsToStart_StopsFirstWorkerAndPreservesException()
    {
        var events = new ConcurrentQueue<string>();

        await using var app = Application.Configure()
            .WithServices(s => s.AddSingleton(events))
            .WithWorker(sp => new LifecycleProbeWorker("first", sp.GetRequiredService<ConcurrentQueue<string>>()))
            .WithWorker(_ => new FailingStartWorker("second worker startup failed"))
            .Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(TestPorts.Free(), CancellationToken.None));
        Assert.Equal("second worker startup failed", ex.Message);
        Assert.Equal(["start:first", "stop:first"], events.ToArray());
    }

    [Fact]
    public async Task NotificationWorkerSignal_TimeoutAndConcurrentNotify_NeverThrowsSemaphoreFull()
    {
        using var signal = new NotificationWorkerSignal();
        using var cts = new CancellationTokenSource();

        var notifierTask = Task.Run(async () =>
        {
            for (var i = 0; i < 500 && !cts.IsCancellationRequested; i++)
            {
                signal.Notify();
                if ((i & 7) == 0)
                    await Task.Yield();
            }
        });

        for (var i = 0; i < 60; i++)
        {
            await signal.WaitAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);
            signal.Notify();
            signal.Notify();
        }

        cts.Cancel();
        await notifierTask;

        // Drain any pending coalesced signal cleanly.
        await signal.WaitAsync(TimeSpan.FromMilliseconds(1), CancellationToken.None);
        signal.Notify();
        await signal.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    [Fact]
    public async Task InMemoryHostDoesNotExposeNotificationEndpoints()
    {
        await using var app = Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(null)))
            .WithRoutes(routes => routes.Load<ApiRoutes>())
            .Build();

        var list = await app.Kernel.HandleAsync(Request.Create("GET", "/api/v1/notifications"), default);
        Assert.Equal(404, list.StatusCode);

        var show = await app.Kernel.HandleAsync(Request.Create("GET", $"/api/v1/notifications/{Guid.NewGuid()}"), default);
        Assert.Equal(404, show.StatusCode);
    }

    private sealed class LifecycleProbeWorker(string name, ConcurrentQueue<string> events) : IHostedService
    {
        private CancellationToken _startup;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _startup = cancellationToken;
            events.Enqueue($"start:{name}");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Assert.False(_startup.IsCancellationRequested, "Worker was canceled before its StopAsync turn.");
            events.Enqueue($"stop:{name}");
            return Task.CompletedTask;
        }
    }

    private sealed class FailingStartWorker(string message) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
            => Task.FromException(new InvalidOperationException(message));

        public Task StopAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}

[Collection("PostgresM1")]
public sealed class PublishNotifyM5Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private string TestConnectionString => _schema.ConnectionString;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private Application BuildApp(
        bool useDataHelpers = false,
        IPublishFailureInjector? publishFaults = null,
        INotificationWorkerFailureInjector? workerFaults = null,
        INotificationReceiver? receiver = null,
        NotificationWorkerOptions? workerOptions = null,
        TimeProvider? timeProvider = null,
        bool enableHostedWorker = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(TestConnectionString, maxPoolSize: 16)))
            .WithServices(s =>
            {
                s.AddSingleton<ILogger<HttpKernel>>(NullKernelLogger.Instance);
                if (publishFaults is not null)
                    s.Replace(ServiceDescriptor.Singleton(publishFaults));
                if (workerFaults is not null)
                    s.Replace(ServiceDescriptor.Singleton(workerFaults));
                if (receiver is not null)
                    s.Replace(ServiceDescriptor.Singleton(receiver));
                if (workerOptions is not null)
                    s.Replace(ServiceDescriptor.Singleton(workerOptions));
                if (timeProvider is not null)
                    s.Replace(ServiceDescriptor.Singleton(timeProvider));
                configureServices?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, useDataHelpers)));

        if (enableHostedWorker)
            builder.WithWorker<PublicationNotificationWorker>();

        return builder.Build();
    }

    [Fact]
    public async Task MigrationHasNoPendingChangesAndCreatesPostNotificationsIndexes()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var options = new DbContextOptionsBuilder<PublishingDbContext>()
            .UseNpgsql(TestConnectionString)
            .Options;

        await using (var db = new PublishingDbContext(options))
        {
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(0, await db.PostNotifications.CountAsync());
        }

        await using var conn = new NpgsqlConnection(TestConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT indexname, indexdef
            FROM pg_indexes
            WHERE schemaname = current_schema()
              AND tablename = 'post_notifications';
            """, conn);

        var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            indexes[reader.GetString(0)] = reader.GetString(1);

        Assert.Contains("ix_post_notifications_event_id", indexes.Keys);
        Assert.Contains("UNIQUE INDEX", indexes["ix_post_notifications_event_id"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ix_post_notifications_post_id_notification_type", indexes.Keys);
        Assert.Contains("UNIQUE INDEX", indexes["ix_post_notifications_post_id_notification_type"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ix_post_notifications_status_next_attempt_id", indexes.Keys);
        Assert.Contains("ix_post_notifications_status_locked_until", indexes.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_RollsBackNeverNotifies_AndCommitsPendingNotificationAtomically(bool useDataHelpers)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var faults = new ConfigurablePublishFaults();
        await using var app = BuildApp(useDataHelpers: useDataHelpers, publishFaults: faults);
        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        var receiver = app.Services.GetRequiredService<DeduplicatingNotificationReceiver>();

        // 1. Failure after UPDATE posts -> rolled back, 0 notifications, 0 deliveries
        faults.FailAfterPostUpdated = true;
        var res1 = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(500, res1.StatusCode);
        Assert.Equal(0, await worker.DrainAsync());
        Assert.Equal(0, receiver.RawDeliveryCount);
        await AssertDraftCleanAsync(app, "draft-welcome");

        // 2. Failure after INSERT post_events -> rolled back, 0 notifications, 0 deliveries
        faults.FailAfterPostUpdated = false;
        faults.FailAfterEventInserted = true;
        var res2 = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(500, res2.StatusCode);
        Assert.Equal(0, await worker.DrainAsync());
        Assert.Equal(0, receiver.RawDeliveryCount);
        await AssertDraftCleanAsync(app, "draft-welcome");

        // 3. Failure after INSERT post_notifications -> rolled back, 0 notifications, 0 deliveries
        faults.FailAfterEventInserted = false;
        faults.FailAfterNotificationInserted = true;
        var res3 = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(500, res3.StatusCode);
        Assert.Equal(0, await worker.DrainAsync());
        Assert.Equal(0, receiver.RawDeliveryCount);
        await AssertDraftCleanAsync(app, "draft-welcome");

        // 4. Clean publish commits post + event + pending notification in one transaction
        faults.FailAfterNotificationInserted = false;
        var okRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, okRes.StatusCode);

        var payload = JsonSerializer.Deserialize<PublishPostResponse>(okRes.Body, PublishingJsonContext.Default.PublishPostResponse);
        Assert.NotNull(payload);
        Assert.NotNull(payload!.Notification);
        Assert.NotEqual(Guid.Empty, payload.Notification!.EventId);
        Assert.Equal(NotificationStatus.Pending, payload.Notification.Status);
        Assert.Equal(PostEventTypes.Published, payload.Notification.NotificationType);
        Assert.Equal(payload.Post.Id, payload.Notification.PostId);

        // Re-publishing returns 409 and does not enqueue a second notification
        var conflict = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(409, conflict.StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync();
            Assert.Equal(payload.Notification.EventId, row.EventId);
            Assert.Equal(NotificationStatus.Pending, row.Status);
            Assert.Equal(0, row.AttemptCount);
        }

        // Worker delivers the committed notification once
        Assert.Equal(1, await worker.DrainAsync());
        Assert.Equal(1, receiver.RawDeliveryCount);
        Assert.Equal(1, receiver.UniqueEffectCount);
        Assert.True(receiver.HasEffect(payload.Notification.EventId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_WaitsForEditingTransactionAndUsesCommittedContent(bool useDataHelpers)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        await using var app = BuildApp(useDataHelpers);
        await using var editor = new NpgsqlConnection(TestConnectionString);
        await editor.OpenAsync();
        await using var transaction = await editor.BeginTransactionAsync();
        await using var edit = new NpgsqlCommand(
            "UPDATE posts SET title = 'Final edit', body = 'Final body' WHERE slug = 'draft-welcome'", editor, transaction);
        Assert.Equal(1, await edit.ExecuteNonQueryAsync());

        var publish = HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        // Wait for the publisher to reach the row lock before committing the edit.
        await using var blocked = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))",
            editor, transaction);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!Equals(true, await blocked.ExecuteScalarAsync(timeout.Token)))
            await Task.Delay(10, timeout.Token);
        await transaction.CommitAsync();

        var response = await publish;
        Assert.Equal(200, response.StatusCode);
        var payload = JsonSerializer.Deserialize(response.Body, PublishingJsonContext.Default.PublishPostResponse)!;
        Assert.Equal("Final edit", payload.Post.Title);
        Assert.Equal("Final body", payload.Post.Body);
        Assert.Equal(1, await app.Services.GetRequiredService<PublicationNotificationWorker>().DrainAsync());
        var effect = Assert.Single(app.Services.GetRequiredService<DeduplicatingNotificationReceiver>().Effects);
        Assert.Equal(payload.Notification!.EventId, effect.EventId);
        Assert.Equal(payload.Post.Title, effect.PostTitle);
    }

    [Fact]
    public async Task Worker_CancellationReturnsUnstartedFinalAttemptsToQueue()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        using var stop = new CancellationTokenSource();
        var receiver = new StopAfterFirstReceiver(stop);
        await using var app = BuildApp(receiver: receiver);
        foreach (var slug in new[] { "draft-welcome", "draft-roadmap" })
            Assert.Equal(200, (await HandleHttpAsync(app, "POST", $"/api/v1/posts/{slug}/publish")).StatusCode);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        await db.PostNotifications.ExecuteUpdateAsync(s => s.SetProperty(n => n.MaxAttempts, 1));
        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.ProcessBatchAsync(stop.Token));

        var untouched = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId != receiver.First);
        Assert.Equal(NotificationStatus.Pending, untouched.Status);
        Assert.Equal(0, untouched.AttemptCount);
        Assert.Null(untouched.LockedUntilUtc);
        Assert.Equal(1, await worker.DrainAsync());
        Assert.Equal(2, await db.PostNotifications.CountAsync(n => n.Status == NotificationStatus.Delivered));
    }

    private sealed class StopAfterFirstReceiver(CancellationTokenSource stop) : INotificationReceiver
    {
        public Guid? First { get; private set; }

        public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            First ??= message.EventId;
            stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Worker_ProcessesEachNotificationInOwnIsolatedAndDisposedScope()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var tracker = new ScopeAuditTracker();
        await using var app = BuildApp(configureServices: s =>
        {
            s.AddSingleton(tracker);
            s.AddScoped<ScopedProbe>();
            s.Replace(ServiceDescriptor.Scoped<INotificationReceiver, ScopeAuditingReceiver>());
        });

        var p1 = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        var p2 = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-roadmap/publish");
        Assert.Equal(200, p1.StatusCode);
        Assert.Equal(200, p2.StatusCode);

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        var processed = await worker.DrainAsync();
        Assert.Equal(2, processed);

        Assert.Equal(2, tracker.Deliveries.Count);
        var distinctScopes = tracker.Deliveries.Select(static d => d.ScopeId).Distinct().ToArray();
        Assert.Equal(2, distinctScopes.Length);
        Assert.Equal(2, tracker.DisposedScopes.Count);
        Assert.All(distinctScopes, id => Assert.Contains(id, tracker.DisposedScopes));
    }

    [Fact]
    public async Task Worker_CommittedNotificationsSurviveRestartAndExpiredLeaseRecovery()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var sharedReceiver = new DeduplicatingNotificationReceiver();
        var workerOptions = new NotificationWorkerOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(20),
            LeaseDuration = TimeSpan.FromSeconds(30),
            BaseRetryDelay = TimeSpan.FromSeconds(5)
        };

        Guid firstEventId;
        Guid secondEventId;

        // Phase 1: Publish while NO worker is running -> committed notification persists
        await using (var publisherApp = BuildApp(timeProvider: fakeTime))
        {
            var res = await HandleHttpAsync(publisherApp, "POST", "/api/v1/posts/draft-welcome/publish");
            Assert.Equal(200, res.StatusCode);
            firstEventId = JsonSerializer.Deserialize<PublishPostResponse>(res.Body, PublishingJsonContext.Default.PublishPostResponse)!
                .Notification!.EventId;
        }

        // Phase 2: Worker #1 starts up after restart and delivers pending notification
        await using (var workerApp1 = BuildApp(receiver: sharedReceiver, workerOptions: workerOptions, timeProvider: fakeTime))
        {
            var worker1 = workerApp1.Services.GetRequiredService<PublicationNotificationWorker>();
            Assert.Equal(1, await worker1.DrainAsync());
            Assert.True(sharedReceiver.HasEffect(firstEventId));
            Assert.Equal(1, sharedReceiver.UniqueEffectCount);
        }

        // Phase 3: Publish another draft while worker is stopped, then simulate a crashed worker holding an active lease
        await using (var publisherApp2 = BuildApp(timeProvider: fakeTime))
        {
            var res = await HandleHttpAsync(publisherApp2, "POST", "/api/v1/posts/draft-roadmap/publish");
            Assert.Equal(200, res.StatusCode);
            secondEventId = JsonSerializer.Deserialize<PublishPostResponse>(res.Body, PublishingJsonContext.Default.PublishPostResponse)!
                .Notification!.EventId;

            await using var scope = publisherApp2.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            await db.PostNotifications
                .Where(n => n.EventId == secondEventId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.Status, NotificationStatus.Processing)
                    .SetProperty(n => n.AttemptCount, 1)
                    .SetProperty(n => n.LockedUntilUtc, fakeTime.GetUtcNow().AddSeconds(30)));
        }

        // Phase 4: Worker #2 starts up; before lease expires it must NOT steal the row; after lease expires it recovers it
        await using (var workerApp2 = BuildApp(receiver: sharedReceiver, workerOptions: workerOptions, timeProvider: fakeTime))
        {
            var worker2 = workerApp2.Services.GetRequiredService<PublicationNotificationWorker>();
            Assert.Equal(0, await worker2.ProcessBatchAsync());
            Assert.False(sharedReceiver.HasEffect(secondEventId));

            fakeTime.Advance(TimeSpan.FromSeconds(31));

            Assert.Equal(1, await worker2.ProcessBatchAsync());
            Assert.True(sharedReceiver.HasEffect(secondEventId));
            Assert.Equal(2, sharedReceiver.UniqueEffectCount);
            Assert.Equal(0, sharedReceiver.DuplicateDeliveryCount);

            await using var scope = workerApp2.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == secondEventId);
            Assert.Equal(NotificationStatus.Delivered, row.Status);
            Assert.Equal(2, row.AttemptCount);
            Assert.Null(row.LockedUntilUtc);
            Assert.NotNull(row.DeliveredAtUtc);
        }
    }

    [Fact]
    public async Task Worker_FailureAfterSendBeforeAck_RetriesSameEventIdAndProducesOneVisibleEffect()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 13, 0, 0, TimeSpan.Zero));
        var ackFaults = new FailFirstAckInjector();
        var workerOptions = new NotificationWorkerOptions
        {
            BaseRetryDelay = TimeSpan.FromSeconds(10),
            LeaseDuration = TimeSpan.FromSeconds(30)
        };

        await using var app = BuildApp(
            workerFaults: ackFaults,
            workerOptions: workerOptions,
            timeProvider: fakeTime);

        var pubRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, pubRes.StatusCode);
        var eventId = JsonSerializer.Deserialize<PublishPostResponse>(pubRes.Body, PublishingJsonContext.Default.PublishPostResponse)!
            .Notification!.EventId;

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        var receiver = app.Services.GetRequiredService<DeduplicatingNotificationReceiver>();

        // Attempt 1: receiver gets the notification, then ack fails before DB commit
        Assert.Equal(1, await worker.ProcessBatchAsync());
        Assert.Equal(1, receiver.RawDeliveryCount);
        Assert.Equal(1, receiver.UniqueEffectCount);
        Assert.Equal(0, receiver.DuplicateDeliveryCount);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
            Assert.Equal(NotificationStatus.Pending, row.Status);
            Assert.Equal(1, row.AttemptCount);
            Assert.Null(row.LockedUntilUtc);
            Assert.Contains("Simulated crash before ack", row.LastError);
            Assert.True(row.NextAttemptAtUtc > fakeTime.GetUtcNow());
        }

        // Before backoff elapses, worker does not retry prematurely
        Assert.Equal(0, await worker.ProcessBatchAsync());

        // Advance past backoff -> Attempt 2 retries with the exact same EventId and succeeds
        fakeTime.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(1, await worker.ProcessBatchAsync());

        Assert.Equal(2, receiver.RawDeliveryCount);
        Assert.Equal(2, receiver.GetDeliveryCount(eventId));
        Assert.Equal(1, receiver.DuplicateDeliveryCount);
        Assert.Equal(1, receiver.UniqueEffectCount);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
            Assert.Equal(NotificationStatus.Delivered, row.Status);
            Assert.Equal(2, row.AttemptCount);
            Assert.Null(row.LastError);
            Assert.Null(row.LockedUntilUtc);
            Assert.NotNull(row.DeliveredAtUtc);
        }
    }

    [Fact]
    public async Task Worker_ExhaustedRetries_AreDeadLetteredAndInspectableOverHttp()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 14, 0, 0, TimeSpan.Zero));
        var alwaysFails = new AlwaysFailingReceiver("downstream webhook 503");
        var workerOptions = new NotificationWorkerOptions
        {
            BaseRetryDelay = TimeSpan.FromSeconds(5),
            LeaseDuration = TimeSpan.FromSeconds(30)
        };

        await using var app = BuildApp(
            receiver: alwaysFails,
            workerOptions: workerOptions,
            timeProvider: fakeTime);

        var pubRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, pubRes.StatusCode);
        var eventId = JsonSerializer.Deserialize<PublishPostResponse>(pubRes.Body, PublishingJsonContext.Default.PublishPostResponse)!
            .Notification!.EventId;

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();

        for (var attempt = 1; attempt <= NotificationDefaults.MaxAttempts; attempt++)
        {
            Assert.Equal(1, await worker.ProcessBatchAsync());
            fakeTime.Advance(TimeSpan.FromMinutes(5));
        }

        Assert.Equal(NotificationDefaults.MaxAttempts, alwaysFails.AttemptCount);
        Assert.All(alwaysFails.SeenEventIds, id => Assert.Equal(eventId, id));

        // Exhausted dead-letter row must never be claimed again
        fakeTime.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await worker.ProcessBatchAsync());

        // Inspect via GET /api/v1/notifications?status=failed
        var failedListRes = await HandleHttpAsync(app, "GET", "/api/v1/notifications", new Dictionary<string, string>
        {
            ["status"] = NotificationStatus.Failed
        });
        Assert.Equal(200, failedListRes.StatusCode);
        var failedList = JsonSerializer.Deserialize<NotificationListResponse>(failedListRes.Body, PublishingJsonContext.Default.NotificationListResponse);
        Assert.NotNull(failedList);
        Assert.Equal(1, failedList!.Count);
        var item = Assert.Single(failedList.Items);
        Assert.Equal(eventId, item.EventId);
        Assert.Equal("draft-welcome", item.PostSlug);
        Assert.Equal(NotificationStatus.Failed, item.Status);
        Assert.Equal(NotificationDefaults.MaxAttempts, item.AttemptCount);
        Assert.Equal(NotificationDefaults.MaxAttempts, item.MaxAttempts);
        Assert.Null(item.DeliveredAtUtc);
        Assert.Null(item.LockedUntilUtc);
        Assert.Contains("downstream webhook 503", item.LastError);

        // Inspect via GET /api/v1/notifications/{eventId}
        var singleRes = await HandleHttpAsync(app, "GET", $"/api/v1/notifications/{eventId}");
        Assert.Equal(200, singleRes.StatusCode);
        var single = JsonSerializer.Deserialize<NotificationRecord>(singleRes.Body, PublishingJsonContext.Default.NotificationRecord);
        Assert.Equal(item, single);

        // Delivered filter is empty
        var deliveredRes = await HandleHttpAsync(app, "GET", "/api/v1/notifications", new Dictionary<string, string>
        {
            ["status"] = NotificationStatus.Delivered
        });
        Assert.Equal(200, deliveredRes.StatusCode);
        var deliveredList = JsonSerializer.Deserialize<NotificationListResponse>(deliveredRes.Body, PublishingJsonContext.Default.NotificationListResponse);
        Assert.Equal(0, deliveredList!.Count);

        // Invalid status filter -> 400; bad/missing eventId -> 404
        var badFilter = await HandleHttpAsync(app, "GET", "/api/v1/notifications", new Dictionary<string, string>
        {
            ["status"] = "bogus"
        });
        Assert.Equal(400, badFilter.StatusCode);

        var badId = await HandleHttpAsync(app, "GET", "/api/v1/notifications/not-a-guid");
        Assert.Equal(404, badId.StatusCode);

        var missingId = await HandleHttpAsync(app, "GET", $"/api/v1/notifications/{Guid.NewGuid()}");
        Assert.Equal(404, missingId.StatusCode);
    }

    [Fact]
    public async Task LiveKestrel_PublishAndBackgroundWorkerDeliverAndInspectEndToEnd()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var workerOptions = new NotificationWorkerOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(25)
        };

        await using var app = BuildApp(workerOptions: workerOptions, enableHostedWorker: true);
        using var cts = new CancellationTokenSource();
        var port = TestPorts.Free();
        var serverTask = app.RunAsync(port, cts.Token);

        try
        {
            await WaitForHealthAsync(port, serverTask);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Publish draft-welcome over live HTTP
            using var pubResp = await client.PostAsync("/api/v1/posts/draft-welcome/publish", content: null);
            Assert.Equal(HttpStatusCode.OK, pubResp.StatusCode);
            var published = await pubResp.Content.ReadFromJsonAsync<PublishPostResponse>(PublishingJsonContext.Default.PublishPostResponse);
            Assert.NotNull(published?.Notification);
            var eventId = published!.Notification!.EventId;

            // Poll inspection endpoint until background worker delivers it
            NotificationRecord? record = null;
            for (var i = 0; i < 100; i++)
            {
                record = await client.GetFromJsonAsync<NotificationRecord>(
                    $"/api/v1/notifications/{eventId}",
                    PublishingJsonContext.Default.NotificationRecord);
                if (record?.Status == NotificationStatus.Delivered)
                    break;
                await Task.Delay(25);
            }

            Assert.NotNull(record);
            Assert.Equal(NotificationStatus.Delivered, record!.Status);
            Assert.Equal(1, record.AttemptCount);
            Assert.NotNull(record.DeliveredAtUtc);

            // Check diagnostics endpoint
            var diag = await client.GetFromJsonAsync<NotificationDiagnosticsSnapshot>(
                "/_diagnostics/notifications",
                PublishingJsonContext.Default.NotificationDiagnosticsSnapshot);
            Assert.NotNull(diag);
            Assert.True(diag!.WorkerEnabled);
            Assert.Equal(1, diag.RawDeliveries);
            Assert.Equal(1, diag.UniqueEffects);
            Assert.Equal(0, diag.DuplicateDeliveries);
        }
        finally
        {
            cts.Cancel();
            await serverTask;
        }
    }

    [Fact]
    public async Task Worker_ConcurrentWorkers_ClaimWithSkipLockedAndDeliverWithoutDuplicates()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        const int draftCount = 24;
        await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(TestConnectionString, draftCount, "concurrent-m5");

        var receiver = new DeduplicatingNotificationReceiver();
        var workerOptions = new NotificationWorkerOptions
        {
            BatchSize = 3,
            LeaseDuration = TimeSpan.FromSeconds(30)
        };

        await using var app = BuildApp(receiver: receiver, workerOptions: workerOptions);

        for (var i = 1; i <= draftCount; i++)
        {
            var res = await HandleHttpAsync(app, "POST", $"/api/v1/posts/concurrent-m5-{i:D6}/publish");
            Assert.Equal(200, res.StatusCode);
        }

        var scopeFactory = app.Services.GetRequiredService<IServiceScopeFactory>();
        var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
        var signal = app.Services.GetRequiredService<NotificationWorkerSignal>();

        var workers = Enumerable.Range(0, 4)
            .Select(_ => new PublicationNotificationWorker(scopeFactory, dataSource, signal, workerOptions))
            .ToArray();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = workers.Select(async w =>
        {
            await gate.Task;
            return await w.DrainAsync();
        }).ToArray();

        gate.SetResult();
        var counts = await Task.WhenAll(tasks);

        Assert.Equal(draftCount, counts.Sum());
        Assert.Equal(draftCount, receiver.RawDeliveryCount);
        Assert.Equal(draftCount, receiver.UniqueEffectCount);
        Assert.Equal(0, receiver.DuplicateDeliveryCount);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        Assert.Equal(draftCount, await db.PostNotifications.CountAsync(n => n.Status == NotificationStatus.Delivered && n.AttemptCount == 1));
    }

    [Fact]
    public async Task Worker_LeaseExpiryOnFinalAttempt_DeadLettersWithoutExtraDelivery()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero));
        var receiver = new DeduplicatingNotificationReceiver();
        await using var app = BuildApp(receiver: receiver, timeProvider: fakeTime);

        var pubRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, pubRes.StatusCode);
        var eventId = JsonSerializer.Deserialize<PublishPostResponse>(pubRes.Body, PublishingJsonContext.Default.PublishPostResponse)!
            .Notification!.EventId;

        // Simulate a worker that crashed while processing the final allowed attempt.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            await db.PostNotifications
                .Where(n => n.EventId == eventId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.Status, NotificationStatus.Processing)
                    .SetProperty(n => n.AttemptCount, NotificationDefaults.MaxAttempts)
                    .SetProperty(n => n.LockedUntilUtc, fakeTime.GetUtcNow().AddSeconds(30)));
        }

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();

        // Lease still active -> nothing claimed or dead-lettered yet.
        Assert.Equal(0, await worker.ProcessBatchAsync());

        // Advance past lease expiry -> row transitions to failed with 0 additional DeliverAsync calls.
        fakeTime.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(0, await worker.ProcessBatchAsync());
        Assert.Equal(0, receiver.RawDeliveryCount);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
            Assert.Equal(NotificationStatus.Failed, row.Status);
            Assert.Equal(NotificationDefaults.MaxAttempts, row.AttemptCount);
            Assert.Null(row.LockedUntilUtc);
            Assert.Null(row.DeliveredAtUtc);
            Assert.Contains("lease expired", row.LastError, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Worker_StaleLeaseFencing_SlowAttemptDoesNotOverwriteDeliveredRow()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var slowReceiver = new StallFirstAttemptReceiver();
        var workerOptions = new NotificationWorkerOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            BaseRetryDelay = TimeSpan.FromSeconds(5)
        };

        await using var app = BuildApp(
            receiver: slowReceiver,
            workerOptions: workerOptions,
            timeProvider: fakeTime);

        var pubRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, pubRes.StatusCode);
        var eventId = JsonSerializer.Deserialize<PublishPostResponse>(pubRes.Body, PublishingJsonContext.Default.PublishPostResponse)!
            .Notification!.EventId;

        var scopeFactory = app.Services.GetRequiredService<IServiceScopeFactory>();
        var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
        var signal = app.Services.GetRequiredService<NotificationWorkerSignal>();

        var worker1 = new PublicationNotificationWorker(scopeFactory, dataSource, signal, workerOptions, fakeTime);
        var worker2 = new PublicationNotificationWorker(scopeFactory, dataSource, signal, workerOptions, fakeTime);

        // Worker 1 claims attempt 1 and stalls inside DeliverAsync.
        var worker1Task = worker1.ProcessBatchAsync();
        await slowReceiver.FirstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Lease expires -> Worker 2 recovers attempt 2 and marks the row delivered.
        fakeTime.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await worker2.ProcessBatchAsync());

        // Now release Worker 1 with a failure; stale attempt 1 must NOT revert the delivered row.
        slowReceiver.ReleaseFirstAttempt(new InvalidOperationException("late timeout from attempt 1"));
        Assert.Equal(1, await worker1Task);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
        Assert.Equal(NotificationStatus.Delivered, row.Status);
        Assert.Equal(2, row.AttemptCount);
        Assert.Null(row.LastError);
        Assert.NotNull(row.DeliveredAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_DoesNotOverwriteAReplacedLeaseWithTheSameAttemptNumber(bool failure)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        var receiver = new StallFirstAttemptReceiver();
        await using var app = BuildApp(receiver: receiver);
        Assert.Equal(200, (await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish")).StatusCode);

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        var stalled = worker.ProcessBatchAsync();
        await receiver.FirstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        try
        {
            // A released reservation can reuse an attempt number with a new deadline.
            var replacement = DateTimeOffset.UtcNow.AddMinutes(2);
            Assert.Equal(1, await db.PostNotifications.ExecuteUpdateAsync(
                s => s.SetProperty(n => n.LockedUntilUtc, replacement)));
        }
        finally
        {
            receiver.ReleaseFirstAttempt(failure ? new IOException("late error") : null);
        }

        Assert.Equal(1, await stalled);
        var row = await db.PostNotifications.AsNoTracking().SingleAsync();
        Assert.Equal(NotificationStatus.Processing, row.Status);
        Assert.Null(row.DeliveredAtUtc);
        Assert.Null(row.LastError);
        Assert.NotNull(row.LockedUntilUtc);
    }

    [Fact]
    public async Task Worker_ExpiredBatchDoesNotSendItemsAlreadyRecoveredByAnotherWorker()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var receiver = new StallFirstAttemptReceiver();
        await using var app = BuildApp(receiver: receiver, timeProvider: clock);
        foreach (var slug in new[] { "draft-welcome", "draft-roadmap" })
            Assert.Equal(200, (await HandleHttpAsync(app, "POST", $"/api/v1/posts/{slug}/publish")).StatusCode);

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        var stalled = worker.ProcessBatchAsync();
        await receiver.FirstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            using var recovery = ActivatorUtilities.CreateInstance<PublicationNotificationWorker>(app.Services);
            Assert.Equal(2, await recovery.ProcessBatchAsync());
        }
        finally
        {
            receiver.ReleaseFirstAttempt();
        }

        Assert.Equal(1, await stalled);
        Assert.Equal(3, receiver.Calls);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        Assert.Equal(2, await db.PostNotifications.CountAsync(
            n => n.Status == NotificationStatus.Delivered && n.AttemptCount == 2));
    }

    [Fact]
    public async Task Worker_MixedBatchOnlyAcknowledgesSuccessfulDeliveries()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var app = BuildApp(receiver: new FailOneReceiver(), timeProvider: clock);
        foreach (var slug in new[] { "draft-welcome", "draft-roadmap" })
            Assert.Equal(200, (await HandleHttpAsync(app, "POST", $"/api/v1/posts/{slug}/publish")).StatusCode);

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();
        Assert.Equal(2, await worker.ProcessBatchAsync());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        var rows = await db.PostNotifications.AsNoTracking().ToDictionaryAsync(n => n.PostSlug);
        Assert.Equal(NotificationStatus.Delivered, rows["draft-welcome"].Status);
        Assert.Equal(NotificationStatus.Pending, rows["draft-roadmap"].Status);
        Assert.Null(rows["draft-roadmap"].DeliveredAtUtc);
        Assert.Contains("try again", rows["draft-roadmap"].LastError);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await worker.ProcessBatchAsync());
        Assert.Equal(2, await db.PostNotifications.CountAsync(n => n.Status == NotificationStatus.Delivered));
    }

    private sealed class FailOneReceiver : INotificationReceiver
    {
        public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            if (message.PostSlug == "draft-roadmap" && message.Attempt == 1)
                throw new IOException("try again");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Worker_NonShutdownOperationCanceledExceptionFromReceiver_RetriesNormally()
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(TestConnectionString);

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 17, 0, 0, TimeSpan.Zero));
        var receiver = new CancelFirstAttemptReceiver();
        var workerOptions = new NotificationWorkerOptions
        {
            BaseRetryDelay = TimeSpan.FromSeconds(5),
            LeaseDuration = TimeSpan.FromSeconds(30)
        };

        await using var app = BuildApp(
            receiver: receiver,
            workerOptions: workerOptions,
            timeProvider: fakeTime);

        var pubRes = await HandleHttpAsync(app, "POST", "/api/v1/posts/draft-welcome/publish");
        Assert.Equal(200, pubRes.StatusCode);
        var eventId = JsonSerializer.Deserialize<PublishPostResponse>(pubRes.Body, PublishingJsonContext.Default.PublishPostResponse)!
            .Notification!.EventId;

        var worker = app.Services.GetRequiredService<PublicationNotificationWorker>();

        // Attempt 1 throws a receiver-originated OperationCanceledException (e.g. HttpClient timeout) while host ct is NOT canceled.
        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
            Assert.Equal(NotificationStatus.Pending, row.Status);
            Assert.Equal(1, row.AttemptCount);
            Assert.Contains("Receiver HTTP timeout", row.LastError);
            Assert.DoesNotContain("\0", row.LastError!, StringComparison.Ordinal);
        }

        // Advance past backoff -> Attempt 2 succeeds cleanly.
        fakeTime.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
            var row = await db.PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
            Assert.Equal(NotificationStatus.Delivered, row.Status);
            Assert.Equal(2, row.AttemptCount);
            Assert.Null(row.LastError);
        }
    }

    private static async Task AssertDraftCleanAsync(Application app, string slug)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        var post = await db.Posts.AsNoTracking().SingleAsync(p => p.Slug == slug);
        Assert.Equal(PostStatus.Draft, post.Status);
        Assert.Null(post.PublishedAtUtc);
        Assert.Equal(0, await db.PostEvents.CountAsync(e => e.PostId == post.Id));
        Assert.Equal(0, await db.PostNotifications.CountAsync(n => n.PostId == post.Id));
    }

    private static async Task<(int StatusCode, string ContentType, string Body)> HandleHttpAsync(
        Application app,
        string method,
        string path,
        Dictionary<string, string>? query = null)
    {
        var req = Request.Create(method, path, query: query);
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var bodyStream = new MemoryStream();
        httpContext.Response.Body = bodyStream;

        await app.Kernel.HandleAsync(req, CancellationToken.None, httpContext.Response);
        bodyStream.Position = 0;
        using var reader = new StreamReader(bodyStream);
        var body = await reader.ReadToEndAsync();
        return (httpContext.Response.StatusCode, httpContext.Response.ContentType ?? string.Empty, body);
    }

    private static async Task WaitForHealthAsync(int port, Task serverTask)
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (serverTask.IsFaulted)
                await serverTask;
            try
            {
                using var resp = await client.GetAsync("/health");
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(50);
        }
        throw new TimeoutException($"Server on port {port} did not become ready.");
    }

    private sealed class ConfigurablePublishFaults : IPublishFailureInjector
    {
        public bool FailAfterPostUpdated { get; set; }
        public bool FailAfterEventInserted { get; set; }
        public bool FailAfterNotificationInserted { get; set; }

        public void AfterPostUpdated(int postId, string slug)
        {
            if (FailAfterPostUpdated)
                throw new InvalidOperationException($"Injected failure after updating post {slug} ({postId}).");
        }

        public void AfterEventInserted(int postId, string slug)
        {
            if (FailAfterEventInserted)
                throw new InvalidOperationException($"Injected failure after inserting event for post {slug} ({postId}).");
        }

        public void AfterNotificationInserted(int postId, string slug, Guid eventId)
        {
            if (FailAfterNotificationInserted)
                throw new InvalidOperationException($"Injected failure after inserting notification {eventId} for post {slug} ({postId}).");
        }
    }

    private sealed class FailFirstAckInjector : INotificationWorkerFailureInjector
    {
        public void BeforeAcknowledge(Guid eventId, int attempt)
        {
            if (attempt == 1)
                throw new IOException($"Simulated crash before ack for {eventId} on attempt {attempt}.");
        }
    }

    private sealed class AlwaysFailingReceiver(string message) : INotificationReceiver
    {
        private readonly ConcurrentQueue<Guid> _seen = new();
        public int AttemptCount => _seen.Count;
        public IReadOnlyList<Guid> SeenEventIds => _seen.ToArray();

        public ValueTask DeliverAsync(PublicationNotificationMessage notification, CancellationToken ct = default)
        {
            _seen.Enqueue(notification.EventId);
            throw new InvalidOperationException(message);
        }
    }

    private sealed class StallFirstAttemptReceiver : INotificationReceiver
    {
        private readonly TaskCompletionSource _releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _firstFailure;
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public TaskCompletionSource FirstAttemptStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseFirstAttempt(Exception? ex = null)
        {
            _firstFailure = ex;
            _releaseFirst.TrySetResult();
        }

        public async ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            if (message.Attempt == 1)
            {
                FirstAttemptStarted.TrySetResult();
                await _releaseFirst.Task.WaitAsync(ct);
                if (_firstFailure is not null)
                    throw _firstFailure;
            }
        }
    }

    private sealed class CancelFirstAttemptReceiver : INotificationReceiver
    {
        public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            if (message.Attempt == 1)
                throw new OperationCanceledException("Receiver HTTP timeout\0with-null-byte");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopeAuditTracker
    {
        public ConcurrentQueue<(Guid EventId, Guid ScopeId)> Deliveries { get; } = new();
        public ConcurrentQueue<Guid> DisposedScopes { get; } = new();
    }

    private sealed class ScopedProbe(ScopeAuditTracker tracker) : IAsyncDisposable
    {
        public Guid ScopeId { get; } = Guid.NewGuid();

        public ValueTask DisposeAsync()
        {
            tracker.DisposedScopes.Enqueue(ScopeId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopeAuditingReceiver(ScopedProbe probe, ScopeAuditTracker tracker) : INotificationReceiver
    {
        public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            tracker.Deliveries.Enqueue((message.EventId, probe.ScopeId));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _utcTicks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    private sealed class NullKernelLogger : ILogger<HttpKernel>
    {
        public static readonly NullKernelLogger Instance = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
