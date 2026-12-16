using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Testing;
using LaraNet.Testing.Auth;
using LaraNet.Testing.Fakes;
using LaraNet.Tests.Auth;
using LaraNet.Tests.Queue;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

// Inside LaraNet.Tests, "Queue" is the LaraNet.Tests.Queue namespace; the aliases sit in this namespace to win.
using Bus = LaraNet.Testing.Fakes.Bus;
using Event = LaraNet.Testing.Fakes.Event;
using Queue = LaraNet.Testing.Fakes.Queue;

public class FakeBaseEvent(int id)
{
    public int Id { get; } = id;
}

public sealed class FakeDerivedEvent(int id) : FakeBaseEvent(id);

public class FakeBaseJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public void Handle(JobLedger ledger) => ledger.Add("base:" + Name);
}

public sealed class FakeDerivedJob(string name) : FakeBaseJob(name);

/// <summary>
/// M19 phase 2a review (docs/evidence/m19-review/findings-phase2a.md): one test per finding, each failing without its
/// fix. The after-commit test uses M16's database transactions on PostgreSQL.
/// </summary>
public sealed class FakesReviewM19Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>
{
    private const string Ns = "LaraNet.Tests.Testing.";

    private static QueueHost Host() => QueueHost.Create(null, static q => q.UseInMemoryBatches());

    private static void Fails(string message, Action assertion)
        => Assert.Equal(message, Assert.Throws<AssertionFailedException>(assertion).Message);

    // ------------------------------------------------------------------ major 1

    [Fact]
    public async Task Event_fake_records_an_after_commit_event_at_the_commit_and_drops_it_on_a_rollback()
    {
        await using var host = Host();
        using var events = Event.Fake(host.Services);

        // Outside a transaction, addCallback runs at once.
        await host.Events.DispatchAsync(new CommittedEvent("no transaction"), host.Scope.ServiceProvider);
        events.AssertDispatched<CommittedEvent>(e => e.Name == "no transaction");

        await AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            await host.Events.DispatchAsync(new CommittedEvent("committed"), new TransactionServices(host.Scope.ServiceProvider, transactions));
            events.AssertNotDispatched<CommittedEvent>(e => e.Name == "committed");
        });
        events.AssertDispatched<CommittedEvent>(e => e.Name == "committed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            await host.Events.DispatchAsync(new CommittedEvent("rolled back"), new TransactionServices(host.Scope.ServiceProvider, transactions));
            throw new InvalidOperationException("roll back");
        }).AsTask());
        events.AssertNotDispatched<CommittedEvent>(e => e.Name == "rolled back");
        events.AssertDispatchedTimes<CommittedEvent>(2);

        // An event that is not after-commit is recorded at once, inside the transaction too.
        await AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            await host.Events.DispatchAsync(new FakeShipped(1), new TransactionServices(host.Scope.ServiceProvider, transactions));
            events.AssertDispatched<FakeShipped>();
        });
    }

    // ------------------------------------------------------------------ major 2

    [Fact]
    public async Task Fakes_made_from_a_TestApplication_end_with_it_on_a_shared_application()
    {
        var auth = new AuthTestApp();
        await using var shared = auth.Build(services: static s =>
        {
            s.AddSingleton<JobLedger>();
            s.AddQueue(static q =>
            {
                q.AddSync();
                q.AddNull();
            });
        });

        // Test 1: bare fakes, as Laravel's Event::fake(); Queue::fake(); Bus::fake(); idiom, never disposed by hand.
        await using (var first = TestApplication.For(shared))
        {
            Event.Fake(first);
            Queue.Fake(first);
            Bus.FakeExcept(first, typeof(FakeInlineJob));
            shared.Services.GetRequiredService<EventDispatcher>().Dispatch(new FakeShipped(1));
            await using var scope = shared.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IBus>().Dispatch(new FakeReportJob(1));
            await shared.Services.GetRequiredService<QueueManager>().Connection("sync").PushAsync(new FakeMailJob("first"));
        }
        Assert.DoesNotContain(auth.Events, e => e is FakeShipped);
        Assert.Empty(shared.Services.GetRequiredService<JobLedger>().Entries);

        // Test 2, on the same application: real events, a real bus and real connections.
        await using (var second = TestApplication.For(shared))
        {
            shared.Services.GetRequiredService<EventDispatcher>().Dispatch(new FakeShipped(2));
            await using var scope = shared.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IBus>().Dispatch(new FakeReportJob(2));
            await shared.Services.GetRequiredService<QueueManager>().Connection("sync").PushAsync(new FakeMailJob("second"));
        }
        Assert.Contains(auth.Events, e => e is FakeShipped { Id: 2 });
        Assert.Equal(["report:2", "mail:second"], shared.Services.GetRequiredService<JobLedger>().Entries);
    }

    // ------------------------------------------------------------------ Verification 1, V4

    [Fact]
    public async Task A_second_TestApplication_cannot_fake_while_another_ones_fake_is_live_on_a_shared_application()
    {
        var auth = new AuthTestApp();
        await using var shared = auth.Build(services: static s =>
        {
            s.AddSingleton<JobLedger>();
            s.AddQueue(static q => q.AddSync());
        });
        var events = shared.Services.GetRequiredService<EventDispatcher>();

        await using (var first = TestApplication.For(shared))
        {
            var mine = Event.Fake(first);
            var nested = Event.Fake(first); // nested fakes of one TestApplication are fine
            Queue.Fake(first);
            await using var second = TestApplication.For(shared);
            var error = Assert.Throws<InvalidOperationException>(() => Event.Fake(second));
            Assert.StartsWith("Event.Fake: this application already has a live Event fake from another TestApplication.", error.Message);
            Assert.Contains("must not run in parallel", error.Message);
            Assert.StartsWith("Queue.Fake: this application already has a live Queue fake", Assert.Throws<InvalidOperationException>(() => Queue.Fake(second)).Message);
            Bus.Fake(second); // the bus slot is free

            // The refused fake was taken off again: the first test's fake still records.
            events.Dispatch(new FakeShipped(1));
            nested.AssertDispatched<FakeShipped>(e => e.Id == 1);
            Assert.Empty(mine.DispatchedEvents());
        }

        // Once the first TestApplication is disposed, the next one may fake.
        await using var third = TestApplication.For(shared);
        using var fake = Event.Fake(third);
        events.Dispatch(new FakeShipped(3));
        fake.AssertDispatched<FakeShipped>(e => e.Id == 3);
    }

    // ------------------------------------------------------------------ minor 3

    [Fact]
    public async Task Fakes_disposed_out_of_order_restore_the_real_dispatchers()
    {
        await using var host = Host();
        host.Events.Listen<FakeShipped>(e => host.Ledger.Add("listener:" + e.Id));

        var outerEvents = Event.Fake(host.Services);
        var innerEvents = Event.Fake(host.Services);
        var outerQueue = Queue.Fake(host.Services);
        var innerQueue = Queue.Fake(host.Services);
        var outerBus = Bus.Fake(host.Services);
        var innerBus = Bus.Fake(host.Services);
        outerEvents.Dispose();
        outerQueue.Dispose();
        outerBus.Dispose();
        innerEvents.Dispose();
        innerQueue.Dispose();
        innerBus.Dispose();

        host.Events.Dispatch(new FakeShipped(1));
        await host.Bus.Dispatch(new FakeReportJob(1));
        await host.Queue.Connection("sync").PushAsync(new FakeMailJob("real"));
        Assert.Equal(["listener:1", "report:1", "mail:real"], host.Ledger.Entries);
        outerEvents.AssertNothingDispatched();
        outerQueue.AssertNothingPushed();
        outerBus.AssertNothingDispatched();

        // Three deep, the middle one disposed first: the top one hands back to the bottom one, which is still live.
        using var bottom = Event.Fake(host.Services);
        var middle = Event.Fake(host.Services);
        var top = Event.Fake(host.Services);
        middle.Dispose();
        top.Dispose();
        host.Events.Dispatch(new FakeShipped(2));
        bottom.AssertDispatched<FakeShipped>(e => e.Id == 2);
        middle.AssertNothingDispatched();
    }

    // ------------------------------------------------------------------ minor 5

    [Fact]
    public async Task Queue_fake_records_raw_pushes_and_the_listeners_pushed()
    {
        await using var host = Host();
        host.Events.Listen(typeof(FakeQueuedCancelledListener));
        using var queue = Queue.Fake(host.Services, typeof(FakeMailJob));

        await host.Queue.Connection("sync").PushRawAsync("{\"raw\":1}", "raw-queue");
        await host.Queue.Connection("null").PushRawAsync("{\"raw\":2}", delay: TimeSpan.FromSeconds(5));
        Assert.Equal([new RawPush("{\"raw\":1}", "raw-queue", null), new RawPush("{\"raw\":2}", null, TimeSpan.FromSeconds(5))], queue.RawPushes());
        Assert.Equal(["{\"raw\":1}"], queue.PushedRaw((payload, q) => q == "raw-queue").Select(static p => p.Payload));
        Assert.Empty(queue.PushedRaw((payload, _) => payload.Contains("3", StringComparison.Ordinal)));
        Assert.Empty(host.Ledger.Entries);

        // Raw pushes are recorded whatever the filters, as Laravel's pushRaw ignores them. Listeners pushed:
        using var all = Queue.Fake(host.Services);
        await host.Events.DispatchAsync(new FakeCancelled(3), host.Scope.ServiceProvider);
        await host.Events.DispatchAsync(new FakeCancelled(4), host.Scope.ServiceProvider);
        var pushed = all.ListenersPushed<FakeQueuedCancelledListener>();
        Assert.Equal([3, 4], pushed.Select(static j => ((FakeCancelled)j.Event).Id));
        Assert.Single(all.ListenersPushed<FakeQueuedCancelledListener>((e, job, _) => e is FakeCancelled { Id: 4 } && job.Event == e));
        Assert.Empty(all.ListenersPushed<FakeShippedListener>());
        Assert.Empty(host.Ledger.Entries);
    }

    // ------------------------------------------------------------------ minor 6

    [Fact]
    public async Task Bus_AssertChained_compares_each_entry_like_Laravel()
    {
        await using var host = Host();
        using var bus = Bus.Fake(host.Services);
        await host.Bus.Chain([new FakeMailJob("first"), new FakeReportJob(2), new FakeMailJob("third")]).DispatchAsync();

        // Mixed chains (review probe P7), which Laravel's assertDispatchedWithChainOfObjects accepts.
        bus.AssertChained(typeof(FakeMailJob), typeof(FakeReportJob), new FakeMailJob("third"));
        bus.AssertChained(typeof(FakeMailJob), new FakeReportJob(2), typeof(FakeMailJob));
        bus.AssertChained(typeof(FakeMailJob), (Func<Job, bool>)(job => job is FakeReportJob { Number: 2 }), typeof(FakeMailJob));

        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob), typeof(FakeReportJob), new FakeMailJob("other")));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob), new FakeReportJob(3), typeof(FakeMailJob)));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob), (Func<Job, bool>)(job => job is FakeReportJob { Number: 3 }), typeof(FakeMailJob)));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob), typeof(FakeMailJob), typeof(FakeMailJob)));

        // Laravel's assertDispatched comes first, over all three lists: a synchronous dispatch is found, its chain is not.
        await host.Bus.DispatchSyncAsync(new FakeInlineJob("sync"));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeInlineJob)));
    }

    // ------------------------------------------------------------------ minor 7

    [Fact]
    public async Task Bus_assertNothingPlaced_assertNothingChained_assertBatched_with_jobs_and_dispatchedBatches()
    {
        await using var host = Host();
        using var bus = Bus.Fake(host.Services);
        bus.AssertNothingPlaced();
        bus.AssertNothingChained();
        Assert.Empty(bus.DispatchedBatches());

        await host.Bus.Batch([new FakeMailJob("a"), new FakeReportJob(1), new Job[] { new FakeReportJob(2), new FakeReportJob(3) }]).DispatchAsync();
        bus.AssertNothingDispatched();
        bus.AssertNothingChained();
        Fails($"The following batched jobs were dispatched unexpectedly:\n\n- {Ns}FakeMailJob\n- {Ns}FakeReportJob\n- {Ns}FakeReportJob\n- {Ns}FakeReportJob\n", bus.AssertNothingPlaced);

        var batch = Assert.Single(bus.DispatchedBatches());
        bus.AssertBatched(typeof(FakeMailJob), new FakeReportJob(1), new object[] { new FakeReportJob(2), new FakeReportJob(3) });
        bus.AssertBatched(new FakeMailJob("a"), (Func<Job, bool>)(job => job is FakeReportJob { Number: 1 }), new object[] { new FakeReportJob(2), new FakeReportJob(3) });
        Assert.True(batch.HasJobs(typeof(FakeMailJob), typeof(FakeReportJob), new object[] { new FakeReportJob(2), new FakeReportJob(3) }));
        Assert.False(batch.HasJobs(typeof(FakeMailJob), typeof(FakeReportJob)));
        Assert.False(batch.HasJobs(typeof(FakeReportJob), typeof(FakeReportJob), new object[] { new FakeReportJob(2), new FakeReportJob(3) }));
        Assert.False(batch.HasJobs(typeof(Job), typeof(FakeReportJob), new object[] { new FakeReportJob(2), new FakeReportJob(3) }));
        Assert.False(batch.HasJobs(new FakeMailJob("b"), typeof(FakeReportJob), new object[] { new FakeReportJob(2), new FakeReportJob(3) }));
        Assert.False(batch.HasJobs(typeof(FakeMailJob), typeof(FakeReportJob), new object[] { typeof(FakeReportJob), typeof(FakeReportJob) }));
        Assert.False(batch.HasJobs(typeof(FakeMailJob), typeof(FakeReportJob), typeof(FakeReportJob)));
        Fails("The expected batch was not dispatched.", () => bus.AssertBatched(typeof(FakeMailJob), new FakeReportJob(9), new object[] { new FakeReportJob(2), new FakeReportJob(3) }));

        await host.Bus.Dispatch(new FakeReportJob(5));
        Fails($"The following jobs were dispatched unexpectedly:\n\n- {Ns}FakeReportJob\n", bus.AssertNothingChained);
    }

    // ------------------------------------------------------------------ minor 9 (mutants X2 and X5)

    [Fact]
    public async Task Event_filters_and_queue_assertions_match_the_exact_class_not_a_subclass()
    {
        await using var host = Host();
        host.Events.Listen<FakeBaseEvent>(e => host.Ledger.Add("listener:" + e.Id));
        using (var events = Event.Fake(host.Services, typeof(FakeBaseEvent)))
        {
            host.Events.Dispatch(new FakeDerivedEvent(1));
            host.Events.Dispatch(new FakeBaseEvent(2));
            events.AssertNotDispatched<FakeDerivedEvent>();
            events.AssertDispatched<FakeBaseEvent>(e => e.Id == 2);
        }
        Assert.Equal(["listener:1"], host.Ledger.Entries);

        using var queue = Queue.Fake(host.Services);
        await host.Bus.Dispatch(new FakeDerivedJob("derived"));
        queue.AssertPushed<FakeDerivedJob>();
        queue.AssertNotPushed<FakeBaseJob>();
        Assert.Empty(queue.Pushed<FakeBaseJob>());
        Assert.False(queue.HasPushed<FakeBaseJob>());
        Fails($"The expected [{Ns}FakeBaseJob] job was not pushed.", () => queue.AssertPushed<FakeBaseJob>());
    }

    // ------------------------------------------------------------------ minor 8 and nit 10 (mutants X18 and X23)

    private static M17User User(AuthTestApp auth, string id) => auth.Users.Stored(id)!.Copy();

    [Fact]
    public async Task ActingAs_raises_Authenticated_once_when_called_as_Laravel_be_does()
    {
        var auth = new AuthTestApp();
        await using var app = TestApplication.For(auth.Build());
        var ada = User(auth, "1");

        app.ActingAs(ada);
        Assert.Single(auth.EventsOf<Authenticated>(), e => e.Guard == "web" && ReferenceEquals(e.User, ada));
        for (var i = 0; i < 3; i++)
            (await app.GetAsync("/dashboard")).AssertOk().AssertSeeText("dashboard:Ada");
        Assert.Single(auth.EventsOf<Authenticated>());

        // Laravel's order: a fake made after actingAs records none, and the requests raise none.
        using var events = Event.Fake(app);
        (await app.GetAsync("/dashboard")).AssertOk();
        events.AssertNotDispatched<Authenticated>();

        // The token and Sanctum guards raise nothing, as Laravel's TokenGuard and RequestGuard do not.
        app.ActingAs(ada, "api");
        Sanctum.ActingAs(app, ada, ["*"]);
        events.AssertNotDispatched<Authenticated>();
    }

    [Fact]
    public async Task ActingAs_stops_when_the_application_signs_another_user_in()
    {
        var auth = new AuthTestApp();
        await using var app = TestApplication.For(auth.Build());

        (await app.ActingAs(User(auth, "1")).GetAsync("/dashboard")).AssertSeeText("dashboard:Ada");
        (await app.PostAsync("/login", [new("email", "grace@example.com"), new("password", AuthTestApp.Password)])).AssertRedirect("/dashboard");
        Assert.Null(app.ActingAsUser);
        (await app.GetAsync("/dashboard")).AssertOk().AssertSeeText("dashboard:Grace");
    }

    [Fact]
    public async Task ActingAs_puts_the_user_on_a_request_that_never_builds_a_guard()
    {
        var auth = new AuthTestApp();
        await using var app = TestApplication.For(auth.Build(routes: static r =>
            r.Get("/plain-user", static (_, request) => ValueTask.FromResult(Response.Text("plain:" + (request.GetUser<M17User>()?.Name ?? "nobody"))))));

        (await app.GetAsync("/plain-user")).AssertSeeText("plain:nobody");
        (await app.ActingAs(User(auth, "1")).GetAsync("/plain-user")).AssertSeeText("plain:Ada");
    }

    private sealed class TransactionServices(IServiceProvider inner, IDatabaseTransactions transactions) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IDatabaseTransactions) ? transactions : inner.GetService(serviceType);
    }
}
