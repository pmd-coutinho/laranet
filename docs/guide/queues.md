# Queues and jobs

## Queues, jobs and events

`LaraNet.Core.Queue` is Laravel's queue with C# names: jobs, the `sync`, `database` (PostgreSQL) and `null`
connections (`redis` is in the `LaraNet.Queue.Redis` package), a worker with `queue:work`'s options, `failed_jobs`,
unique jobs, job middleware, chains and batches. `LaraNet.Core.Events` is the event dispatcher, with class listeners,
subscribers, wildcards and queued listeners. The [parity table](../parity/queue.md) maps each Laravel method to
its LaraNet equivalent; the [M16 decision](../decisions/2026-12-15-m16-queues.md) explains the differences.

```csharp
// config/queue.php
services.AddQueue(queue =>
{
    queue.Default = "database";
    queue.AddDatabase("database", sp => sp.GetRequiredService<NpgsqlDataSource>(), o => o.RetryAfter = 90); // table: jobs
    queue.AddRedis("redis", sp => redis);                         // LaraNet.Queue.Redis package
    queue.AddSync();
    queue.UseDatabaseFailedJobs(sp => sp.GetRequiredService<NpgsqlDataSource>()); // failed_jobs
    queue.UseDatabaseBatches(sp => sp.GetRequiredService<NpgsqlDataSource>());    // job_batches
});
services.AddCache(...);   // unique jobs, WithoutOverlapping, RateLimited, maxExceptions and queue:restart use it
```

A job is a class deriving from `Job`; `IShouldQueue` queues it. The generator writes its payload and its `Handle` call,
whose parameters come from DI. Constructor parameters need a property of the same name (LN226):

```csharp
public sealed class SendInvoice(int orderId) : Job, IShouldQueue
{
    public int OrderId { get; } = orderId;

    public override int? Tries => 5;
    public override int[]? Backoff => [10, 60, 300];
    public override IEnumerable<IJobMiddleware> Middleware() => [new WithoutOverlapping(OrderId.ToString())];

    public async Task Handle(IMailer mailer, CancellationToken ct) => await mailer.SendInvoiceAsync(OrderId, ct);

    public void Failed(Exception error, ILogger<SendInvoice> log) => log.LogError(error, "Invoice {Id} failed", OrderId);
}

await request.Dispatch(new SendInvoice(order.Id)).OnQueue("mail").Delay(30);   // SendInvoice::dispatch(...)
await bus.DispatchSyncAsync(new SendInvoice(order.Id));                        // dispatchSync
await bus.Chain([new Charge(id), new SendInvoice(id)]).Catch(new NotifyFailure(id));
var batch = await bus.Batch([new Import(1), new Import(2)]).Then(new ImportDone()).AllowFailures().DispatchAsync();
```

A property whose type implements `IQueueableEntity<TKey>` is stored by key and fetched again before `Handle` runs,
as `SerializesModels` does (`services.AddQueueData<TDbContext>()` from `LaraNet.Data` fetches it with EF Core).

The model is fetched without any query filter or global scope, as Laravel's `newQueryForRestoration` does. A model
soft deleted after dispatch is still found, and **so is a model a tenant scope would hide in the worker**: the key came
from a model the dispatching code could see, and the payload is server-side data. In a multi-tenant app the job
therefore runs with whatever model the key names. When the job must not act across tenants, carry the tenant with
the job and check it in `Handle`:

```csharp
public sealed class SendInvoice(Order order, int tenantId) : Job, IShouldQueue
{
    public Order Order { get; } = order;          // Order : IQueueableEntity<int>, fetched again by key
    public int TenantId { get; } = tenantId;      // the tenant at dispatch

    public async Task Handle(IMailer mailer, CancellationToken ct)
    {
        if (Order.TenantId != TenantId)
        {
            await FailAsync("The order belongs to another tenant.");   // never act on another tenant's order
            return;
        }
        await mailer.SendInvoiceAsync(Order.Id, ct);
    }
}
```

Run a worker as a separate process, as Laravel does: route the command line to `QueueCommands.RunAsync` (the
`Application` host does it for arguments starting with `queue:`), then `app queue:work database --queue=high,default
--tries=3 --timeout=60`. `queue:restart`, `queue:failed`, `queue:retry all`, `queue:forget`, `queue:flush`,
`queue:prune-failed`, `queue:prune-batches`, `queue:clear`, `queue:pause` and `queue:resume` work as in Laravel. Or run
workers inside the app with `services.AddQueueWorker(w => w.Queue = "default")`, for development and small apps
(`queue:work` is the production default). There, a timed-out job is abandoned instead of ending the process: its
token is cancelled, it keeps its reservation and DI scope until it returns, and the worker takes no new job while
`MaxAbandonedJobs` (default 1) such jobs are still running.
