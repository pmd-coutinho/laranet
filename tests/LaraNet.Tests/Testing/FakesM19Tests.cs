using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using LaraNet.Tests.Queue;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

// Inside LaraNet.Tests, "Queue" is the LaraNet.Tests.Queue namespace; the aliases sit in this namespace to win.
using Bus = LaraNet.Testing.Fakes.Bus;
using Event = LaraNet.Testing.Fakes.Event;
using Queue = LaraNet.Testing.Fakes.Queue;

public sealed class FakeShipped(int id)
{
    public int Id { get; } = id;
}

public sealed class FakeCancelled(int id)
{
    public int Id { get; } = id;
}

public sealed class FakeShippedListener(JobLedger ledger) : IListener
{
    public void Handle(FakeShipped e) => ledger.Add("listener:" + e.Id);
}

/// <summary>A queued listener: on the null connection for ids from 100, else on the default (sync) connection.</summary>
public sealed class FakeQueuedCancelledListener(JobLedger ledger) : IListener, IShouldQueue, IQueuedListenerOptions
{
    public string? ViaConnection(object @event) => @event is FakeCancelled { Id: >= 100 } ? "null" : null;

    public void Handle(FakeCancelled e) => ledger.Add("queued-listener:" + e.Id);
}

public sealed class FakeMailJob(string to) : Job, IShouldQueue
{
    public string To { get; } = to;

    public void Handle(JobLedger ledger) => ledger.Add("mail:" + To);
}

public sealed class FakeReportJob(int number) : Job, IShouldQueue
{
    public int Number { get; } = number;

    public void Handle(JobLedger ledger) => ledger.Add("report:" + Number);
}

/// <summary>Not queued: dispatching runs it at once.</summary>
public sealed class FakeInlineJob(string name) : Job
{
    public string Name { get; } = name;

    public void Handle(JobLedger ledger) => ledger.Add("inline:" + Name);
}

/// <summary>
/// M19 phase 2a: the Event, Queue and Bus fakes against M16's real dispatchers, with Laravel 12's failure messages
/// (EventFake, QueueFake, BusFake). Each assertion is checked passing and failing, so a lenient assertion fails a test.
/// </summary>
public sealed class FakesM19Tests
{
    private const string Ns = "LaraNet.Tests.Testing.";

    private static QueueHost Host() => QueueHost.Create(null, static q => q.UseInMemoryBatches());

    private static void Fails(string message, Action assertion)
        => Assert.Equal(message, Assert.Throws<AssertionFailedException>(assertion).Message);

    // ================================================================== Event

    [Fact]
    public async Task Event_fake_records_events_runs_no_listener_and_asserts_like_Laravel()
    {
        await using var host = Host();
        host.Events.Listen<FakeShipped>(e => host.Ledger.Add("closure:" + e.Id));
        using var events = Event.Fake(host.Services);

        host.Events.Dispatch(new FakeShipped(1));
        await host.Events.DispatchAsync(new FakeShipped(2), host.Scope.ServiceProvider);
        Assert.Null(host.Events.Until(new FakeShipped(3)));
        host.Events.Dispatch("order.placed", 42);
        Assert.Empty(host.Ledger.Entries);

        events.AssertDispatched<FakeShipped>();
        events.AssertDispatched<FakeShipped>(e => e.Id == 2);
        events.AssertDispatched<FakeShipped>(3);
        events.AssertDispatchedTimes<FakeShipped>(3);
        events.AssertNotDispatched<FakeCancelled>();
        events.AssertNotDispatched<FakeShipped>(e => e.Id == 9);
        events.AssertDispatched("order.placed", payload => (int)payload[0]! == 42);
        events.AssertDispatchedTimes("order.placed", 1);
        events.AssertNotDispatched("order.cancelled");
        Assert.Equal(new[] { 1, 2, 3 }, events.Dispatched<FakeShipped>().Select(e => e.Id));

        Fails($"The expected [{Ns}FakeCancelled] event was not dispatched.", () => events.AssertDispatched<FakeCancelled>());
        Fails($"The expected [{Ns}FakeShipped] event was not dispatched.", () => events.AssertDispatched<FakeShipped>(e => e.Id == 9));
        Fails($"The expected [{Ns}FakeShipped] event was dispatched 3 times instead of 2 times.", () => events.AssertDispatched<FakeShipped>(2));
        Fails($"The expected [{Ns}FakeShipped] event was dispatched 3 times instead of 1 time.", () => events.AssertDispatchedOnce<FakeShipped>());
        Fails($"The unexpected [{Ns}FakeShipped] event was dispatched.", () => events.AssertNotDispatched<FakeShipped>());
        Fails($"The unexpected [{Ns}FakeShipped] event was dispatched.", () => events.AssertNotDispatched<FakeShipped>(e => e.Id == 1));
        Fails("The expected [order.placed] event was not dispatched.", () => events.AssertDispatched("order.placed", payload => (int)payload[0]! == 7));
        Fails("The expected [order.placed] event was dispatched 1 time instead of 2 times.", () => events.AssertDispatchedTimes("order.placed", 2));
        Fails("The unexpected [order.placed] event was dispatched.", () => events.AssertNotDispatched("order.placed"));
        Fails($"4 unexpected events were dispatched:\n\n- {Ns}FakeShipped dispatched 3 times\n- order.placed dispatched 1 time\n", events.AssertNothingDispatched);

        events.Dispose();
        host.Events.Dispatch(new FakeShipped(4));
        Assert.Equal(["closure:4"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Event_fake_with_nothing_dispatched_passes_and_HasListeners_answers_for_faked_events()
    {
        await using var host = Host();
        using var events = Event.Fake(host.Services, typeof(FakeShipped));
        events.AssertNothingDispatched();
        // DispatchIfListened (LaraNet's shortcut for Laravel's unconditional dispatch) still reaches the fake.
        Assert.True(host.Events.HasListeners<FakeShipped>());
        Assert.False(host.Events.HasListeners<FakeCancelled>());
        host.Events.DispatchIfListened(new FakeShipped(5));
        events.AssertDispatchedOnce<FakeShipped>();
    }

    [Fact]
    public async Task Event_fake_only_except_fakeExcept_and_fakeFor()
    {
        await using var host = Host();
        host.Events.Listen<FakeShipped>(e => host.Ledger.Add("shipped:" + e.Id));
        host.Events.Listen<FakeCancelled>(e => host.Ledger.Add("cancelled:" + e.Id));

        using (var only = Event.Fake(host.Services, typeof(FakeShipped)))
        {
            host.Events.Dispatch(new FakeShipped(1));
            host.Events.Dispatch(new FakeCancelled(2));
            only.AssertDispatched<FakeShipped>();
            only.AssertNotDispatched<FakeCancelled>();
        }
        Assert.Equal(["cancelled:2"], host.Ledger.Entries);

        using (var except = Event.FakeExcept(host.Services, typeof(FakeShipped)))
        {
            host.Events.Dispatch(new FakeShipped(3));
            host.Events.Dispatch(new FakeCancelled(4));
            except.AssertNotDispatched<FakeShipped>();
            except.AssertDispatched<FakeCancelled>();
        }
        Assert.Equal(["cancelled:2", "shipped:3"], host.Ledger.Entries);

        using (var chained = Event.Fake(host.Services).Except(FakeFilter.When(e => e is FakeCancelled { Id: 6 })))
        {
            host.Events.Dispatch(new FakeCancelled(5));
            host.Events.Dispatch(new FakeCancelled(6));
            chained.AssertDispatched<FakeCancelled>(e => e.Id == 5);
            chained.AssertNotDispatched<FakeCancelled>(e => e.Id == 6);
        }
        Assert.Equal(["cancelled:2", "shipped:3", "cancelled:6"], host.Ledger.Entries);

        var result = await Event.FakeFor(host.Services, fake =>
        {
            host.Events.Dispatch(new FakeShipped(7));
            fake.AssertDispatched<FakeShipped>();
            return Task.FromResult("done");
        });
        Assert.Equal("done", result);
        host.Events.Dispatch(new FakeShipped(8));
        Assert.Equal(["cancelled:2", "shipped:3", "cancelled:6", "shipped:8"], host.Ledger.Entries);

        await Event.FakeExceptFor(host.Services, fake =>
        {
            host.Events.Dispatch(new FakeShipped(9));
            host.Events.Dispatch(new FakeCancelled(10));
            fake.AssertDispatched<FakeCancelled>();
            fake.AssertNotDispatched<FakeShipped>();
            return Task.FromResult(0);
        }, typeof(FakeShipped));
        Assert.Equal(["cancelled:2", "shipped:3", "cancelled:6", "shipped:8", "shipped:9"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Event_fake_assertListening()
    {
        await using var host = Host();
        host.Events.Listen(typeof(FakeShippedListener));
        host.Events.Listen<FakeCancelled>(_ => { });
        host.Events.Listen("order.*", (_, _) => { });
        using var events = Event.Fake(host.Services);

        events.AssertListening<FakeShipped, FakeShippedListener>();
        events.AssertListening<FakeCancelled, Delegate>();
        events.AssertListening("order.placed", typeof(Delegate));
        Fails($"Event [{Ns}FakeCancelled] does not have the [{Ns}FakeShippedListener] listener attached to it",
            () => events.AssertListening<FakeCancelled, FakeShippedListener>());
        Fails($"Event [{Ns}FakeShipped] does not have the [System.Delegate] listener attached to it",
            () => events.AssertListening<FakeShipped, Delegate>());
        Fails($"Event [user.login] does not have the [System.Delegate] listener attached to it",
            () => events.AssertListening("user.login", typeof(Delegate)));
    }

    // ================================================================== Queue

    [Fact]
    public async Task Queue_fake_records_pushes_and_asserts_like_Laravel()
    {
        await using var host = Host();
        using var queue = Queue.Fake(host.Services);

        await host.Bus.Dispatch(new FakeMailJob("ada")).OnQueue("high");
        await host.Bus.Dispatch(new FakeMailJob("grace")).Delay(30);
        await host.Queue.Connection("sync").BulkAsync([new FakeReportJob(1)]);
        Assert.Empty(host.Ledger.Entries);

        queue.AssertPushed<FakeMailJob>();
        queue.AssertPushed<FakeMailJob>(job => job.To == "grace");
        queue.AssertPushed<FakeMailJob>((job, q) => job.To == "ada" && q == "high");
        queue.AssertPushed<FakeMailJob>(2);
        queue.AssertPushedTimes<FakeReportJob>(1);
        queue.AssertPushedOn<FakeMailJob>("high");
        queue.AssertPushedOn<FakeMailJob>("high", job => job.To == "ada");
        queue.AssertPushedOn<FakeMailJob>(null, job => job.To == "grace");
        queue.AssertNotPushed<FakeInlineJob>();
        queue.AssertNotPushed<FakeMailJob>(job => job.To == "nobody");
        queue.AssertCount(3);
        Assert.Equal(1, await host.Queue.Connection().SizeAsync("high"));
        Assert.Equal(2, await host.Queue.Connection().SizeAsync());

        Fails($"The expected [{Ns}FakeReportJob] job was not pushed.", () => queue.AssertPushed<FakeReportJob>(job => job.Number == 2));
        Fails($"The expected [{Ns}FakeInlineJob] job was not pushed.", () => queue.AssertPushed<FakeInlineJob>());
        Fails($"The expected [{Ns}FakeMailJob] job was pushed 2 times instead of 1 time.", () => queue.AssertPushed<FakeMailJob>(1));
        Fails($"The expected [{Ns}FakeMailJob] job was not pushed.", () => queue.AssertPushedOn<FakeMailJob>("low"));
        Fails($"The expected [{Ns}FakeMailJob] job was not pushed.", () => queue.AssertPushedOn<FakeMailJob>("high", job => job.To == "grace"));
        Fails($"The unexpected [{Ns}FakeMailJob] job was pushed.", () => queue.AssertNotPushed<FakeMailJob>());
        Fails($"The unexpected [{Ns}FakeMailJob] job was pushed.", () => queue.AssertNotPushed<FakeMailJob>(job => job.To == "ada"));
        Fails("Expected 2 jobs to be pushed, but found 3 instead.", () => queue.AssertCount(2));
        Fails($"The following jobs were pushed unexpectedly:\n\n- {Ns}FakeMailJob\n- {Ns}FakeReportJob\n", queue.AssertNothingPushed);

        queue.Dispose();
        await host.Bus.Dispatch(new FakeMailJob("after"));
        Assert.Equal(["mail:after"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Queue_fake_nothing_pushed_passes()
    {
        await using var host = Host();
        using var queue = Queue.Fake(host.Services);
        queue.AssertNothingPushed();
        queue.AssertCount(0);
    }

    [Fact]
    public async Task Queue_fake_chains()
    {
        await using var host = Host();
        using var queue = Queue.Fake(host.Services);
        await host.Bus.Chain([new FakeMailJob("first"), new FakeReportJob(2), new FakeMailJob("third")]).DispatchAsync();
        await host.Bus.Dispatch(new FakeReportJob(9));

        queue.AssertPushedWithChain<FakeMailJob>([typeof(FakeReportJob), typeof(FakeMailJob)]);
        queue.AssertPushedWithChain<FakeMailJob>([new FakeReportJob(2), new FakeMailJob("third")], job => job.To == "first");
        queue.AssertPushedWithoutChain<FakeReportJob>();

        Fails($"The expected [{Ns}FakeInlineJob] job was not pushed.", () => queue.AssertPushedWithChain<FakeInlineJob>([typeof(FakeMailJob)]));
        Fails("The expected chain can not be empty.", () => queue.AssertPushedWithChain<FakeMailJob>([]));
        Fails("The expected chain was not pushed.", () => queue.AssertPushedWithChain<FakeMailJob>([typeof(FakeReportJob)]));
        Fails("The expected chain was not pushed.", () => queue.AssertPushedWithChain<FakeMailJob>([typeof(FakeMailJob), typeof(FakeReportJob)]));
        Fails("The expected chain was not pushed.", () => queue.AssertPushedWithChain<FakeMailJob>([new FakeReportJob(3), new FakeMailJob("third")]));
        // A job in a chain of classes matches nothing, as in Laravel.
        Fails("The expected chain was not pushed.", () => queue.AssertPushedWithChain<FakeMailJob>([typeof(FakeReportJob), new FakeMailJob("third")]));
        Fails($"The expected [{Ns}FakeInlineJob] job was not pushed.", () => queue.AssertPushedWithoutChain<FakeInlineJob>());
        Fails("The expected chain was not pushed.", () => queue.AssertPushedWithoutChain<FakeMailJob>());
    }

    [Fact]
    public async Task Queue_fake_only_except_and_fakeFor_send_the_other_jobs_to_their_connection()
    {
        await using var host = Host();
        using (var only = Queue.Fake(host.Services, typeof(FakeMailJob)))
        {
            await host.Bus.Dispatch(new FakeMailJob("faked"));
            await host.Bus.Dispatch(new FakeReportJob(1));
            only.AssertPushed<FakeMailJob>();
            only.AssertNotPushed<FakeReportJob>();
        }
        Assert.Equal(["report:1"], host.Ledger.Entries);

        // instanceof: a filter on Job fakes every job.
        using (var all = Queue.Fake(host.Services, typeof(Job)).Except(typeof(FakeReportJob)))
        {
            await host.Bus.Dispatch(new FakeMailJob("faked"));
            await host.Bus.Dispatch(new FakeReportJob(2));
            all.AssertPushed<FakeMailJob>();
            all.AssertNothingPushedExcept<FakeMailJob>();
        }
        Assert.Equal(["report:1", "report:2"], host.Ledger.Entries);

        using (var except = Queue.FakeExcept(host.Services, FakeFilter.When(job => job is FakeMailJob { To: "real" })))
        {
            await host.Bus.Dispatch(new FakeMailJob("real"));
            await host.Bus.Dispatch(new FakeMailJob("faked"));
            except.AssertPushed<FakeMailJob>(job => job.To == "faked");
            except.AssertNotPushed<FakeMailJob>(job => job.To == "real");
        }
        Assert.Equal(["report:1", "report:2", "mail:real"], host.Ledger.Entries);

        var count = await Queue.FakeFor(host.Services, async fake =>
        {
            await host.Bus.Dispatch(new FakeReportJob(3));
            return fake.Pushed<FakeReportJob>().Count;
        });
        Assert.Equal(1, count);
        await Queue.FakeExceptFor(host.Services, async fake =>
        {
            await host.Bus.Dispatch(new FakeReportJob(4));
            await host.Bus.Dispatch(new FakeMailJob("faked"));
            fake.AssertCount(1);
            return 0;
        }, typeof(FakeReportJob));
        Assert.Equal(["report:1", "report:2", "mail:real", "report:4"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Queued_listeners_are_pushed_onto_the_queue_not_dispatched_through_the_bus()
    {
        await using var host = Host();
        host.Events.Listen(typeof(FakeQueuedCancelledListener));
        using (var bus = Bus.Fake(host.Services))
        {
            // Laravel pushes a queued listener onto the queue, which the bus fake does not see...
            await host.Events.DispatchAsync(new FakeCancelled(100), host.Scope.ServiceProvider);
            bus.AssertNothingDispatched();
            // ...but the sync queue runs it through the bus's dispatchNow (CallQueuedHandler), which the fake records.
            await host.Events.DispatchAsync(new FakeCancelled(1), host.Scope.ServiceProvider);
            bus.AssertDispatched<CallQueuedListener>(job => job.Event is FakeCancelled { Id: 1 });
            Fails($"The following jobs were dispatched unexpectedly:\n\n- {typeof(CallQueuedListener).FullName}\n", bus.AssertNothingDispatched);
        }
        Assert.Empty(host.Ledger.Entries);

        using var queue = Queue.Fake(host.Services);
        await host.Events.DispatchAsync(new FakeCancelled(2), host.Scope.ServiceProvider);
        queue.AssertPushed<CallQueuedListener>(job => job.ListenerClass.Contains(nameof(FakeQueuedCancelledListener)) && job.Event is FakeCancelled { Id: 2 });
        Assert.Empty(host.Ledger.Entries);
    }

    // ================================================================== Bus

    [Fact]
    public async Task Bus_fake_records_each_kind_of_dispatch_and_asserts_like_Laravel()
    {
        await using var host = Host();
        using var bus = Bus.Fake(host.Services);

        await host.Bus.Dispatch(new FakeMailJob("queued"));
        await host.Bus.DispatchNowAsync(new FakeInlineJob("now"));
        await host.Bus.DispatchToQueueAsync(new FakeMailJob("to-queue"));
        await host.Bus.DispatchSyncAsync(new FakeReportJob(1));
        await host.Bus.Dispatch(new FakeReportJob(2)).AfterResponse();
        Assert.Empty(host.Ledger.Entries);

        bus.AssertDispatched<FakeMailJob>();
        bus.AssertDispatched<FakeMailJob>(job => job.To == "to-queue");
        bus.AssertDispatched<FakeInlineJob>();
        bus.AssertDispatched<FakeReportJob>(job => job.Number == 1); // the sync list counts
        bus.AssertDispatched<FakeReportJob>(job => job.Number == 2); // the after-response list counts
        bus.AssertDispatched<FakeMailJob>(2);
        bus.AssertDispatchedTimes<FakeReportJob>(2);
        bus.AssertDispatchedOnce<FakeInlineJob>();
        bus.AssertNotDispatched<FakeMailJob>(job => job.To == "nobody");
        Assert.Equal(new[] { "queued", "to-queue" }, bus.Dispatched<FakeMailJob>().Select(j => j.To));

        Fails($"The expected [{Ns}FakeMailJob] job was not dispatched.", () => bus.AssertDispatched<FakeMailJob>(job => job.To == "nobody"));
        Fails($"The expected [{Ns}FakeReportJob] job was pushed 2 times instead of 3 times.", () => bus.AssertDispatched<FakeReportJob>(3));
        Fails($"The expected [{Ns}FakeMailJob] job was pushed 2 times instead of 1 time.", () => bus.AssertDispatchedOnce<FakeMailJob>());
        Fails($"The unexpected [{Ns}FakeMailJob] job was dispatched.", () => bus.AssertNotDispatched<FakeMailJob>());
        Fails($"The unexpected [{Ns}FakeReportJob] job was dispatched.", () => bus.AssertNotDispatched<FakeReportJob>(job => job.Number == 1));
        Fails($"The unexpected [{Ns}FakeReportJob] job was dispatched.", () => bus.AssertNotDispatched<FakeReportJob>(job => job.Number == 2));
        // Laravel's assertNothingDispatched lists only the dispatched list, not the sync and after-response ones.
        Fails($"The following jobs were dispatched unexpectedly:\n\n- {Ns}FakeMailJob\n- {Ns}FakeInlineJob\n", bus.AssertNothingDispatched);

        bus.AssertDispatchedSync<FakeReportJob>();
        bus.AssertDispatchedSync<FakeReportJob>(job => job.Number == 1);
        bus.AssertDispatchedSync<FakeReportJob>(1);
        bus.AssertDispatchedSyncTimes<FakeReportJob>(1);
        bus.AssertNotDispatchedSync<FakeMailJob>();
        bus.AssertNotDispatchedSync<FakeReportJob>(job => job.Number == 2);
        Fails($"The expected [{Ns}FakeMailJob] job was not dispatched synchronously.", () => bus.AssertDispatchedSync<FakeMailJob>());
        Fails($"The expected [{Ns}FakeReportJob] job was not dispatched synchronously.", () => bus.AssertDispatchedSync<FakeReportJob>(job => job.Number == 2));
        Fails($"The expected [{Ns}FakeReportJob] job was synchronously pushed 1 time instead of 2 times.", () => bus.AssertDispatchedSync<FakeReportJob>(2));
        Fails($"The unexpected [{Ns}FakeReportJob] job was dispatched synchronously.", () => bus.AssertNotDispatchedSync<FakeReportJob>());

        bus.AssertDispatchedAfterResponse<FakeReportJob>();
        bus.AssertDispatchedAfterResponse<FakeReportJob>(job => job.Number == 2);
        bus.AssertDispatchedAfterResponse<FakeReportJob>(1);
        bus.AssertDispatchedAfterResponseTimes<FakeReportJob>(1);
        bus.AssertNotDispatchedAfterResponse<FakeMailJob>();
        Fails($"The expected [{Ns}FakeMailJob] job was not dispatched after sending the response.", () => bus.AssertDispatchedAfterResponse<FakeMailJob>());
        Fails($"The expected [{Ns}FakeReportJob] job was pushed 1 time instead of 2 times.", () => bus.AssertDispatchedAfterResponseTimes<FakeReportJob>(2));
        Fails($"The unexpected [{Ns}FakeReportJob] job was dispatched after sending the response.", () => bus.AssertNotDispatchedAfterResponse<FakeReportJob>());

        bus.Dispose();
        await host.Bus.DispatchSyncAsync(new FakeReportJob(3));
        Assert.Equal(["report:3"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Bus_fake_nothing_dispatched_passes_even_with_sync_dispatches()
    {
        await using var host = Host();
        using var bus = Bus.Fake(host.Services);
        bus.AssertNothingDispatched();
        await host.Bus.DispatchSyncAsync(new FakeReportJob(1));
        bus.AssertNothingDispatched();
        bus.AssertNothingBatched();
        bus.AssertBatchCount(0);
    }

    [Fact]
    public async Task Bus_fake_chains()
    {
        await using var host = Host();
        using var bus = Bus.Fake(host.Services);
        await host.Bus.Chain([new FakeMailJob("first"), new FakeReportJob(2), new FakeMailJob("third")]).OnQueue("chains").DispatchAsync();
        await host.Bus.Dispatch(new FakeReportJob(9));

        bus.AssertChained(typeof(FakeMailJob), typeof(FakeReportJob), typeof(FakeMailJob));
        bus.AssertChained(new FakeMailJob("first") { QueueName = "chains" }, new FakeReportJob(2), new FakeMailJob("third"));
        bus.AssertChained(typeof(FakeReportJob));
        bus.AssertDispatchedWithoutChain<FakeReportJob>();
        bus.AssertDispatchedWithoutChain<FakeReportJob>(job => job.Number == 9);

        Fails($"The expected [{Ns}FakeInlineJob] job was not dispatched.", () => bus.AssertChained(typeof(FakeInlineJob), typeof(FakeMailJob)));
        Fails($"The expected [{Ns}FakeMailJob] job was not dispatched.", () => bus.AssertChained(new FakeMailJob("other"), new FakeReportJob(2)));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob), typeof(FakeReportJob)));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob), new FakeReportJob(3), new FakeMailJob("third")));
        Fails("The expected chain was not dispatched.", () => bus.AssertChained(typeof(FakeMailJob)));
        Fails($"The expected [{Ns}FakeInlineJob] job was not dispatched.", () => bus.AssertDispatchedWithoutChain<FakeInlineJob>());
        Fails("The expected chain was not dispatched.", () => bus.AssertDispatchedWithoutChain<FakeMailJob>());
    }

    [Fact]
    public async Task Bus_fake_batches_are_recorded_and_inspected()
    {
        await using var host = Host();
        using var bus = Bus.Fake(host.Services);
        var batch = await host.Bus.Batch([new FakeMailJob("a"), new Job[] { new FakeReportJob(1), new FakeReportJob(2) }])
            .Then(new LedgerCallback("then"))
            .Finally(new LedgerCallback("finally"))
            .AllowFailures()
            .WithName("import")
            .OnConnection("sync")
            .OnQueue("batches")
            .DispatchAsync();
        await host.Bus.Batch([new FakeReportJob(3)]).DispatchAsync();

        Assert.Empty(host.Ledger.Entries);
        Assert.Equal(2, batch.TotalJobs);
        Assert.Equal("import", batch.Name);
        Assert.Equal("import", (await host.Bus.FindBatchAsync(batch.Id))!.Name);

        bus.AssertBatched(b => b.Name == "import" && b.Jobs.Count == 2 && b.HasThenCallbacks() && b.HasFinallyCallbacks()
                               && !b.HasCatchCallbacks() && !b.HasProgressCallbacks() && b.AllowsFailures()
                               && b.Options.Connection == "sync" && b.Options.Queue == "batches");
        bus.AssertBatched(b => b.Jobs.Count == 1 && !b.AllowsFailures() && !b.HasThenCallbacks());
        bus.AssertBatchCount(2);
        bus.AssertNothingDispatched();

        Fails("The expected batch was not dispatched.", () => bus.AssertBatched(b => b.Name == "export"));
        Fails("Failed asserting that actual size 2 matches expected size 1.", () => bus.AssertBatchCount(1));
        Fails($"The following batched jobs were dispatched unexpectedly:\n\n- {Ns}FakeMailJob\n- {Ns}FakeReportJob\n- {Ns}FakeReportJob\n- {Ns}FakeReportJob\n",
            bus.AssertNothingBatched);
    }

    [Fact]
    public async Task Bus_fake_only_except_fakeExcept_and_unique_locks()
    {
        await using var host = Host();
        using (var only = Bus.Fake(host.Services, typeof(FakeMailJob)))
        {
            await host.Bus.Dispatch(new FakeMailJob("faked"));
            await host.Bus.Dispatch(new FakeReportJob(1));
            only.AssertDispatched<FakeMailJob>();
            only.AssertNotDispatched<FakeReportJob>();
        }
        Assert.Equal(["report:1"], host.Ledger.Entries);

        // Exact class: a filter on Job fakes no job (Laravel compares get_class($command)).
        using (var exact = Bus.Fake(host.Services, typeof(Job)))
        {
            await host.Bus.Dispatch(new FakeReportJob(2));
            exact.AssertNotDispatched<FakeReportJob>();
        }
        Assert.Equal(["report:1", "report:2"], host.Ledger.Entries);

        using (var except = Bus.Fake(host.Services).Except(FakeFilter.When(job => job is FakeReportJob { Number: 3 })))
        {
            await host.Bus.Dispatch(new FakeReportJob(3));
            await host.Bus.Dispatch(new FakeReportJob(4));
            except.AssertDispatched<FakeReportJob>(job => job.Number == 4);
            except.AssertNotDispatched<FakeReportJob>(job => job.Number == 3);
        }
        Assert.Equal(["report:1", "report:2", "report:3"], host.Ledger.Entries);

        using (var fakeExcept = Bus.FakeExcept(host.Services, typeof(FakeReportJob)))
        {
            await host.Bus.Dispatch(new FakeReportJob(5));
            await host.Bus.Dispatch(new FakeMailJob("faked"));
            fakeExcept.AssertDispatched<FakeMailJob>();
            fakeExcept.AssertNotDispatched<FakeReportJob>();
        }
        Assert.Equal(["report:1", "report:2", "report:3", "report:5"], host.Ledger.Entries);

        // As in Laravel, a unique job takes its lock under the fake: the second dispatch is dropped.
        using var bus = Bus.Fake(host.Services);
        Assert.True(await host.Bus.Dispatch(new UniqueRecordJob("k")));
        Assert.False(await host.Bus.Dispatch(new UniqueRecordJob("k")));
        bus.AssertDispatchedOnce<UniqueRecordJob>();
    }

    [Fact]
    public async Task Fakes_restore_the_previous_fake_and_leave_other_applications_alone()
    {
        await using var first = Host();
        await using var second = Host();
        using var outer = Queue.Fake(first.Services);
        using (var inner = Queue.Fake(first.Services))
        {
            await first.Bus.Dispatch(new FakeMailJob("inner"));
            inner.AssertPushed<FakeMailJob>();
        }
        await first.Bus.Dispatch(new FakeMailJob("outer"));
        outer.AssertPushed<FakeMailJob>(job => job.To == "outer");
        outer.AssertNotPushed<FakeMailJob>(job => job.To == "inner");

        await second.Bus.Dispatch(new FakeMailJob("second"));
        Assert.Equal(["mail:second"], second.Ledger.Entries);
        outer.AssertCount(1);
    }
}

internal static class QueueFakeTestExtensions
{
    /// <summary>Everything pushed was a <typeparamref name="TJob"/>.</summary>
    public static void AssertNothingPushedExcept<TJob>(this QueueFake queue) where TJob : Job
        => Assert.Equal(new[] { typeof(TJob) }, queue.PushedJobs().Keys);
}
