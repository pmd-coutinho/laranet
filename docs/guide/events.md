# Events

## Events

The event dispatcher is in `LaraNet.Core.Events`: class listeners, subscribers, wildcards and queued listeners. Queued listeners run on the [queue](queues.md). The [parity table](../parity/queue.md) maps each Laravel method to its LaraNet equivalent.


```csharp
services.AddEvents(events =>
{
    events.AddDiscoveredListeners();                       // every IListener class the generator found
    events.Listen<OrderShipped>(e => log.LogInformation("shipped {Id}", e.OrderId));
    events.Listen("eloquent.*", (name, payload) => { });   // wildcard
});

public sealed class EmailCustomer : IListener, IShouldQueue   // a queued listener
{
    public Task Handle(OrderShipped e, IMailer mailer) => mailer.SendShippedAsync(e.OrderId);
}

await request.Events().DispatchAsync(new OrderShipped(order.Id));
```
