extern alias Sample;

using System.Collections.Concurrent;
using System.Text.Json;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;
using DeliverPublicationNotification = Sample::Publishing.App.App.Jobs.DeliverPublicationNotification;

namespace LaraNet.Tests.Queue;

/// <summary>
/// Review finding 9: the M5 worker tests that the first M16 port dropped, ported to the queued notification job
/// (<see cref="DeliverPublicationNotification"/>) and the database queue. Each names the M5 test it ports. The queue's
/// reservation (<c>retry_after</c>) plays M5's lease; a fake clock moves it on.
/// </summary>
[Collection("PostgresM1")]
public sealed class PublishNotifyM5PortM16Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private Application BuildApp(INotificationReceiver? receiver = null, TimeProvider? clock = null, Action<IServiceCollection>? configure = null)
        => Application.Configure()
            .WithProviders(p => p.Add(new AppServiceProvider(_schema.ConnectionString, maxPoolSize: 16)))
            .WithServices(s =>
            {
                s.AddSingleton<ILogger<HttpKernel>>(Microsoft.Extensions.Logging.Abstractions.NullLogger<HttpKernel>.Instance);
                s.Replace(ServiceDescriptor.Singleton(new NotificationWorkerOptions { BaseRetryDelay = TimeSpan.Zero }));
                if (receiver is not null)
                    s.Replace(ServiceDescriptor.Singleton(receiver));
                if (clock is not null)
                    s.Replace(ServiceDescriptor.Singleton(clock));
                configure?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, false)))
            .Build();

    private static WorkerOptions Options(int timeout = 60) => new()
    {
        StopWhenEmpty = true,
        Sleep = 0,
        MaxTries = NotificationDefaults.MaxAttempts,
        Timeout = timeout,
        TimeoutBehavior = WorkerTimeoutBehavior.AbandonJob,
        HandleSignals = false,
        Memory = 0,
    };

    private static Task<int> WorkAsync(Application app, WorkerOptions? options = null, CancellationToken graceful = default, CancellationToken hard = default)
        => new QueueWorker(app.Services) { ExitOverride = _ => { } }
            .DaemonAsync("database", DeliverPublicationNotification.Queue, options ?? Options(), graceful, hard);

    private static IQueue Queue(Application app) => app.Services.GetRequiredService<QueueManager>().Connection("database");

    private static async Task<PostNotificationEntity> RowAsync(Application app, Guid eventId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PublishingDbContext>().PostNotifications.AsNoTracking().SingleAsync(n => n.EventId == eventId);
    }

    private static async Task<long> ScalarAsync(Application app, string sql)
    {
        await using var command = app.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(Application app, string sql)
    {
        await using var command = app.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> PublishAsync(Application app, string slug = "draft-welcome")
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        await app.Kernel.HandleAsync(Request.Create("POST", $"/api/v1/posts/{slug}/publish"), CancellationToken.None, context.Response);
        Assert.Equal(200, context.Response.StatusCode);
        return JsonSerializer.Deserialize(body.ToArray(), PublishingJsonContext.Default.PublishPostResponse)!.Notification!.EventId;
    }

    /// <summary>Ports <c>Worker_CommittedNotificationsSurviveRestartAndExpiredLeaseRecovery</c>.</summary>
    [Fact]
    public async Task M5_a_job_reserved_by_a_crashed_worker_is_not_taken_before_retry_after_and_is_recovered_after_it()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var receiver = new DeduplicatingNotificationReceiver();
        await using var app = BuildApp(receiver, clock);
        var eventId = await PublishAsync(app);

        // A worker reserves the job, claims the row as its attempt 1, and dies.
        var crashed = await Queue(app).PopAsync(DeliverPublicationNotification.Queue);
        Assert.Equal(1, crashed!.Attempts);
        await ExecuteAsync(app, $"UPDATE post_notifications SET status = '{NotificationStatus.Processing}', attempt_count = 1");

        // Within retry_after nothing is taken.
        await WorkAsync(app);
        Assert.Equal(0, receiver.RawDeliveryCount);
        Assert.Equal(1, await ScalarAsync(app, "SELECT count(*) FROM jobs"));

        // After it, the next worker recovers the job as attempt 2 and delivers once.
        clock.Advance(TimeSpan.FromSeconds(91));
        await WorkAsync(app);
        Assert.Equal(1, receiver.RawDeliveryCount);
        Assert.True(receiver.HasEffect(eventId));
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Delivered, row.Status);
        Assert.Equal(2, row.AttemptCount);
        Assert.NotNull(row.DeliveredAtUtc);
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM jobs"));
    }

    /// <summary>
    /// Ports <c>Worker_StaleLeaseFencing_SlowAttemptDoesNotOverwriteDeliveredRow</c> (failure) and
    /// <c>Worker_DoesNotOverwriteAReplacedLeaseWithTheSameAttemptNumber</c> (both outcomes): a slow attempt whose
    /// reservation was handed to another worker writes nothing when it comes back. The queue never gives two live
    /// runs the same attempt number (each reservation increments it, and a run put back without counting its attempt
    /// has returned first), so M5's same-number case becomes this one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M5_a_slow_attempt_whose_reservation_was_taken_over_does_not_overwrite_the_row(bool lateFailure)
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 15, 13, 0, 0, TimeSpan.Zero));
        var receiver = new StallFirstAttemptReceiver();
        await using var app = BuildApp(receiver, clock);
        var eventId = await PublishAsync(app);

        // Worker 1 (no timeout, as M5's slow attempt) stalls inside the delivery of attempt 1.
        var slow = Task.Run(() => WorkAsync(app, Options(timeout: 0)));
        await receiver.FirstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // retry_after passes; worker 2 reserves attempt 2 and delivers.
        clock.Advance(TimeSpan.FromSeconds(91));
        await WorkAsync(app);
        var delivered = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Delivered, delivered.Status);
        Assert.Equal(2, delivered.AttemptCount);

        // Attempt 1 comes back, failing or succeeding late: the row stays attempt 2's, and no copy of the job returns.
        receiver.ReleaseFirstAttempt(lateFailure ? new InvalidOperationException("late timeout from attempt 1") : null);
        await slow;
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Delivered, row.Status);
        Assert.Equal(2, row.AttemptCount);
        Assert.Null(row.LastError);
        Assert.Equal(delivered.DeliveredAtUtc, row.DeliveredAtUtc);
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM jobs"));
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM failed_jobs"));
    }

    /// <summary>Ports <c>Worker_LeaseExpiryOnFinalAttempt_DeadLettersWithoutExtraDelivery</c>.</summary>
    [Fact]
    public async Task M5_a_crash_on_the_final_attempt_dead_letters_after_retry_after_without_another_delivery()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero));
        var receiver = new DeduplicatingNotificationReceiver();
        await using var app = BuildApp(receiver, clock);
        var eventId = await PublishAsync(app);

        // A worker reserved the final attempt, claimed the row, and died.
        Assert.NotNull(await Queue(app).PopAsync(DeliverPublicationNotification.Queue));
        await ExecuteAsync(app, $"UPDATE jobs SET attempts = {NotificationDefaults.MaxAttempts}");
        await ExecuteAsync(app, $"UPDATE post_notifications SET status = '{NotificationStatus.Processing}', attempt_count = {NotificationDefaults.MaxAttempts}");

        await WorkAsync(app);
        Assert.Equal(1, await ScalarAsync(app, "SELECT count(*) FROM jobs"));

        clock.Advance(TimeSpan.FromSeconds(91));
        await WorkAsync(app);
        Assert.Equal(0, receiver.RawDeliveryCount);
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Failed, row.Status);
        Assert.Equal(NotificationDefaults.MaxAttempts, row.AttemptCount);
        Assert.Null(row.DeliveredAtUtc);
        Assert.Contains("attempted too many times", row.LastError, StringComparison.Ordinal);
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM jobs"));
        Assert.Equal(1, await ScalarAsync(app, "SELECT count(*) FROM failed_jobs"));
    }

    /// <summary>
    /// Ports <c>Worker_CancellationReturnsUnstartedFinalAttemptsToQueue</c>: a shutdown that cancels a job on its only
    /// try puts it back without using the attempt, instead of dead-lettering it.
    /// </summary>
    [Fact]
    public async Task M5_a_shutdown_on_a_final_attempt_returns_the_job_to_the_queue_instead_of_dead_lettering_it()
    {
        var receiver = new HangOnSecondReceiver();
        await using var app = BuildApp(receiver);
        var first = await PublishAsync(app, "draft-welcome");
        var second = await PublishAsync(app, "draft-roadmap");
        await ExecuteAsync(app, """UPDATE jobs SET payload = replace(payload, '"maxTries":5', '"maxTries":1')""");

        using var graceful = new CancellationTokenSource();
        using var hard = new CancellationTokenSource();
        var options = Options(timeout: 0);
        options.StopWhenEmpty = false;
        options.Sleep = 0.05;
        var worker = WorkAsync(app, options, graceful.Token, hard.Token);
        await receiver.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        graceful.Cancel();
        hard.Cancel();
        await worker;

        Assert.Equal(NotificationStatus.Delivered, (await RowAsync(app, first)).Status);
        var cancelled = await RowAsync(app, second);
        Assert.NotEqual(NotificationStatus.Failed, cancelled.Status);
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM failed_jobs"));
        Assert.Equal(0, await ScalarAsync(app, "SELECT attempts FROM jobs WHERE reserved_at IS NULL"));

        receiver.Hang = false;
        await WorkAsync(app);
        Assert.Equal(NotificationStatus.Delivered, (await RowAsync(app, second)).Status);
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM failed_jobs"));
    }

    /// <summary>
    /// Ports <c>Worker_NonShutdownOperationCanceledExceptionFromReceiver_RetriesNormally</c>: a cancellation the
    /// worker did not cause is an ordinary failure, so the attempt counts and the job is retried.
    /// </summary>
    [Fact]
    public async Task M5_a_cancellation_the_worker_did_not_cause_is_retried_like_any_failure()
    {
        var receiver = new CancelFirstAttemptReceiver();
        await using var app = BuildApp(receiver);
        var eventId = await PublishAsync(app);

        await WorkAsync(app);

        Assert.Equal(2, receiver.Calls);
        var row = await RowAsync(app, eventId);
        Assert.Equal(NotificationStatus.Delivered, row.Status);
        Assert.Equal(2, row.AttemptCount);
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM jobs"));
        Assert.Equal(0, await ScalarAsync(app, "SELECT count(*) FROM failed_jobs"));
    }

    /// <summary>Ports <c>Worker_ProcessesEachNotificationInOwnIsolatedAndDisposedScope</c>.</summary>
    [Fact]
    public async Task M5_each_job_runs_in_its_own_scope_which_is_disposed()
    {
        var tracker = new ScopeTracker();
        await using var app = BuildApp(configure: s =>
        {
            s.AddSingleton(tracker);
            s.AddScoped<ScopeProbe>();
            s.Replace(ServiceDescriptor.Scoped<INotificationReceiver, ScopeRecordingReceiver>());
        });
        await PublishAsync(app, "draft-welcome");
        await PublishAsync(app, "draft-roadmap");
        await WorkAsync(app);

        Assert.Equal(2, tracker.Deliveries.Count);
        var scopes = tracker.Deliveries.Select(static d => d.ScopeId).Distinct().ToArray();
        Assert.Equal(2, scopes.Length);
        Assert.All(scopes, id => Assert.Contains(id, tracker.Disposed));
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class StallFirstAttemptReceiver : INotificationReceiver
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _failure;

        public TaskCompletionSource FirstAttemptStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseFirstAttempt(Exception? failure)
        {
            _failure = failure;
            _release.TrySetResult();
        }

        public async ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            if (message.Attempt != 1)
                return;
            FirstAttemptStarted.TrySetResult();
            await _release.Task;
            if (_failure is not null)
                throw _failure;
        }
    }

    private sealed class HangOnSecondReceiver : INotificationReceiver
    {
        private int _calls;
        public volatile bool Hang = true;

        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 2 && Hang)
            {
                SecondStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        }
    }

    private sealed class CancelFirstAttemptReceiver : INotificationReceiver
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
            => Interlocked.Increment(ref _calls) == 1
                ? throw new OperationCanceledException("cancelled by the receiver's own client")
                : ValueTask.CompletedTask;
    }

    private sealed class ScopeTracker
    {
        public ConcurrentQueue<(Guid EventId, Guid ScopeId)> Deliveries { get; } = new();
        public ConcurrentQueue<Guid> Disposed { get; } = new();
    }

    private sealed class ScopeProbe(ScopeTracker tracker) : IAsyncDisposable
    {
        public Guid ScopeId { get; } = Guid.NewGuid();

        public ValueTask DisposeAsync()
        {
            tracker.Disposed.Enqueue(ScopeId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopeRecordingReceiver(ScopeProbe probe, ScopeTracker tracker) : INotificationReceiver
    {
        public ValueTask DeliverAsync(PublicationNotificationMessage message, CancellationToken ct = default)
        {
            tracker.Deliveries.Enqueue((message.EventId, probe.ScopeId));
            return ValueTask.CompletedTask;
        }
    }
}
