using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Queue;

public sealed class OrderShipped(int orderId, string customer)
{
    public int OrderId { get; } = orderId;
    public string Customer { get; } = customer;
}

public sealed class OrderCancelled(int orderId)
{
    public int OrderId { get; } = orderId;
}

public sealed class CommittedEvent(string name) : IShouldDispatchAfterCommit
{
    public string Name { get; } = name;
}

public interface IOrderEvent;

public sealed class OrderRefunded(int orderId) : IOrderEvent
{
    public int OrderId { get; } = orderId;
}

/// <summary>A plain listener with two Handle methods, created with its dependencies.</summary>
public sealed class SendShipmentNotification(JobLedger ledger) : IListener
{
    public void Handle(OrderShipped e) => ledger.Add($"notify:{e.OrderId}:{e.Customer}");

    public Task HandleCancelled(OrderCancelled e, CancellationToken ct) { ledger.Add($"cancelled:{e.OrderId}"); return Task.CompletedTask; }
}

/// <summary>A listener on an interface: every event that implements it.</summary>
public sealed class AuditOrderEvents(JobLedger ledger) : IListener
{
    public void Handle(IOrderEvent e) => ledger.Add("audit:" + e.GetType().Name);
}

/// <summary>A queued listener (ShouldQueue) with options.</summary>
public sealed class QueuedShipmentListener(JobLedger ledger) : IListener, IShouldQueue, IQueuedListenerOptions
{
    public string? ViaQueue(object @event) => "listeners";

    public int? Tries => 2;

    public bool ShouldQueue(object @event) => @event is not OrderShipped { Customer: "skip" };

    public void Handle(OrderShipped e, JobLedger fromJob) => ledger.Add($"queued:{e.OrderId}:{e.Customer}:{Same(fromJob)}");

    private bool Same(JobLedger other) => ReferenceEquals(other, ledger);

    public void Failed(OrderShipped e, Exception exception) => ledger.Add("queued-failed:" + e.OrderId);
}

/// <summary>A queued listener that always fails.</summary>
public sealed class FailingQueuedListener(JobLedger ledger) : IListener, IShouldQueue, IQueuedListenerOptions
{
    public string? ViaQueue(object @event) => "failing";

    public void Handle(OrderCancelled e) => throw new InvalidOperationException("listener broke " + e.OrderId);

    public void Failed(OrderCancelled e, Exception exception) => ledger.Add($"listener-failed:{e.OrderId}:{exception.Message}");
}

public sealed class OrderSubscriber(JobLedger ledger) : IEventSubscriber
{
    public void Subscribe(EventDispatcher events)
    {
        events.Listen<OrderShipped>(e => ledger.Add("subscriber:shipped:" + e.OrderId));
        events.Listen<OrderCancelled>(e => ledger.Add("subscriber:cancelled:" + e.OrderId));
    }
}

/// <summary>M16: the event dispatcher. Ports Laravel's EventsDispatcherTest, QueuedEventsTest and EventsSubscriberTest.</summary>
public sealed class EventsM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void Closures_run_in_order_and_a_false_return_stops_propagation()
    {
        var events = new EventDispatcher();
        var seen = new List<string>();
        events.Listen<OrderShipped>(e => seen.Add("first"));
        events.Listen<OrderShipped>(e => { seen.Add("second"); return false; });
        events.Listen<OrderShipped>(e => seen.Add("third"));
        events.Dispatch(new OrderShipped(1, "a"));
        Assert.Equal(["first", "second"], seen);
    }

    [Fact]
    public void Until_returns_the_first_non_null_response()
    {
        var events = new EventDispatcher();
        events.Listen<OrderShipped>(e => (object?)null);
        events.Listen<OrderShipped>(e => "answer");
        events.Listen<OrderShipped>(e => "later");
        Assert.Equal("answer", events.Until(new OrderShipped(1, "a")));
    }

    [Fact]
    public void String_events_wildcards_and_payloads()
    {
        var events = new EventDispatcher();
        var seen = new List<string>();
        events.Listen("user.*", (name, payload) => seen.Add($"wild:{name}:{payload[0]}"));
        events.Listen("user.login", (name, payload) => seen.Add($"exact:{payload[0]}"));
        events.Dispatch("user.login", "taylor");
        events.Dispatch("user.logout", "taylor");
        events.Dispatch("post.created", "x");
        Assert.Equal(["exact:taylor", "wild:user.login:taylor", "wild:user.logout:taylor"], seen);
        Assert.True(events.HasListeners("user.login"));
        Assert.True(events.HasWildcardListeners("user.anything"));
        Assert.False(events.HasListeners("post.created"));
    }

    [Fact]
    public void Wildcard_listeners_see_class_events_by_full_name()
    {
        var events = new EventDispatcher();
        var seen = new List<string>();
        events.Listen("LaraNet.Tests.Queue.Order*", (name, payload) => seen.Add(name + ":" + payload[0]!.GetType().Name));
        events.Dispatch(new OrderShipped(1, "a"));
        Assert.Equal(["LaraNet.Tests.Queue.OrderShipped:OrderShipped"], seen);
    }

    [Fact]
    public void Push_and_flush_deferred_events()
    {
        var events = new EventDispatcher();
        var seen = new List<string>();
        events.Listen("update", (name, payload) => seen.Add((string)payload[0]!));
        events.Push("update", "one");
        events.Push("update", "two");
        Assert.Empty(seen);
        events.Flush("update");
        Assert.Equal(["one", "two"], seen);
    }

    [Fact]
    public void Forget_removes_listeners()
    {
        var events = new EventDispatcher();
        var count = 0;
        events.Listen<OrderShipped>(_ => count++);
        events.Forget<OrderShipped>();
        events.Dispatch(new OrderShipped(1, "a"));
        Assert.Equal(0, count);
        Assert.False(events.HasListeners<OrderShipped>());
    }

    [Fact]
    public void Matches_is_Str_is()
    {
        Assert.True(EventDispatcher.Matches("*", "anything"));
        Assert.True(EventDispatcher.Matches("eloquent.*", "eloquent.created: App\\User"));
        Assert.True(EventDispatcher.Matches("a.*.c", "a.b.c"));
        Assert.False(EventDispatcher.Matches("a.*.c", "a.b.d"));
        Assert.True(EventDispatcher.Matches("a.b", "a.b"));
        Assert.False(EventDispatcher.Matches("a.b", "a.bc"));
    }

    [Fact]
    public async Task Subscribers_register_their_listeners()
    {
        await using var host = QueueHost.Create(db);
        host.Events.Subscribe(new OrderSubscriber(host.Ledger));
        await host.Events.DispatchAsync(new OrderShipped(5, "x"), host.Scope.ServiceProvider);
        await host.Events.DispatchAsync(new OrderCancelled(6), host.Scope.ServiceProvider);
        Assert.Equal(["subscriber:shipped:5", "subscriber:cancelled:6"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Class_listeners_get_their_dependencies_and_the_right_handle_method()
    {
        await using var host = QueueHost.Create(db);
        host.Events.Listen(typeof(SendShipmentNotification));
        host.Events.Listen(typeof(AuditOrderEvents));
        await host.Events.DispatchAsync(new OrderShipped(1, "ana"), host.Scope.ServiceProvider);
        await host.Events.DispatchAsync(new OrderCancelled(2), host.Scope.ServiceProvider);
        await host.Events.DispatchAsync(new OrderRefunded(3), host.Scope.ServiceProvider);
        Assert.Equal(["notify:1:ana", "cancelled:2", "audit:OrderRefunded"], host.Ledger.Entries);
    }

    [Fact]
    public async Task Discovered_listeners_are_registered_by_the_generator()
    {
        Assert.Contains(typeof(SendShipmentNotification), DiscoveredListeners.Types);
        Assert.Contains(typeof(QueuedShipmentListener), DiscoveredListeners.Types);
        await using var host = QueueHost.Create(db);
        var events = new EventDispatcher { ScopeFactory = host.Services.GetRequiredService<IServiceScopeFactory>() };
        events.AddDiscoveredListeners();
        Assert.True(events.HasListeners<OrderShipped>());
        Assert.True(events.HasListeners<OrderRefunded>());
    }

    [Fact]
    public async Task A_queued_listener_runs_on_the_worker_with_its_event_serialized()
    {
        await using var host = QueueHost.Create(db);
        host.Events.Listen(typeof(QueuedShipmentListener));
        await host.Events.DispatchAsync(new OrderShipped(7, "queued"), host.Scope.ServiceProvider);
        await host.Events.DispatchAsync(new OrderShipped(8, "skip"), host.Scope.ServiceProvider);
        Assert.Empty(host.Ledger.Entries);
        Assert.Equal(1, await host.Queue.Connection("database").SizeAsync("listeners"));

        await host.DrainAsync(queue: "listeners");
        Assert.Equal(["queued:7:queued:True"], host.Ledger.Entries);
    }

    [Fact]
    public async Task A_failing_queued_listener_gets_its_Failed_method_and_goes_to_failed_jobs()
    {
        await using var host = QueueHost.Create(db);
        host.Events.Listen(typeof(FailingQueuedListener));
        await host.Events.DispatchAsync(new OrderCancelled(9), host.Scope.ServiceProvider);
        await host.DrainAsync(queue: "failing");
        Assert.Equal(["listener-failed:9:listener broke 9"], host.Ledger.Entries);
        var record = Assert.Single(await host.Failer.AllAsync());
        Assert.Contains("FailingQueuedListener", record.Payload);
    }

    [Fact]
    public async Task ShouldDispatchAfterCommit_events_wait_for_the_commit()
    {
        await using var host = QueueHost.Create(db);
        var seen = new List<string>();
        host.Events.Listen<CommittedEvent>(e => seen.Add(e.Name));
        await AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            var services = new TransactionServices(host.Scope.ServiceProvider, transactions);
            await host.Events.DispatchAsync(new CommittedEvent("committed"), services);
            Assert.Empty(seen);
        });
        Assert.Equal(["committed"], seen);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AdoDatabaseTransactions.RunAsync(db.DataSource, async transactions =>
        {
            var services = new TransactionServices(host.Scope.ServiceProvider, transactions);
            await host.Events.DispatchAsync(new CommittedEvent("rolled back"), services);
            throw new InvalidOperationException("rollback");
        }).AsTask());
        Assert.Equal(["committed"], seen);
    }

    [Fact]
    public async Task Scoped_IEvents_dispatches_with_the_scope()
    {
        await using var host = QueueHost.Create(db);
        host.Events.Listen(typeof(SendShipmentNotification));
        var events = host.Scope.ServiceProvider.GetRequiredService<IEvents>();
        await events.DispatchAsync(new OrderShipped(11, "scoped"));
        Assert.Equal(["notify:11:scoped"], host.Ledger.Entries);
    }

    private sealed class TransactionServices(IServiceProvider inner, IDatabaseTransactions transactions) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IDatabaseTransactions) ? transactions : inner.GetService(serviceType);
    }
}
