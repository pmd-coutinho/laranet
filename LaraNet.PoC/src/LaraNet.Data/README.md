# LaraNet.Data

Optional EF Core helpers for [LaraNet.Core](https://www.nuget.org/packages/LaraNet.Core) applications. Referencing this package also brings in LaraNet.Core and its source generator. Everything is in the `LaraNet.Data` namespace.

```csharp
using LaraNet.Data;

services.AddDbContext<AppDb>(o => o.UseNpgsql(connectionString));
services.AddLaraNetData<AppDb>(); // registers ITransactionRunner<AppDb>
```

## Query scopes

`IQueryScope<TEntity>` is a reusable filter applied to an `IQueryable<TEntity>`. The query stays a normal EF Core query: projections, SQL translation and change tracking are unchanged.

```csharp
public sealed class Published : IQueryScope<Post>
{
    public IQueryable<Post> Apply(IQueryable<Post> query) => query.Where(p => p.PublishedAt != null);
}

var posts = db.Posts.Apply(new Published()).WhereIf(authorId is not null, p => p.AuthorId == authorId);
```

## Pagination

`PageRequest.FromQuery(request.Query("page"), request.Query("pageSize"))` parses and clamps the values (default size 20, maximum 100). `ToPageAsync` runs a count query and a page query on an **ordered** query and returns `PagedResult<TDto>` (`Items`, `Page`, `PageSize`, `TotalCount`, `TotalPages`, `HasPrevious`, `HasNext`). Include a unique tie-breaker in the ordering.

```csharp
var page = await db.Posts.OrderByDescending(p => p.Id)
    .ToPageAsync(p => new PostSummary(p.Id, p.Title), PageRequest.FromQuery(request.Query("page"), request.Query("pageSize")), ct);
```

## Transactions

`ITransactionRunner<TDbContext>` owns one transaction on the scoped context. The callback saves its own changes. Return `TransactionOutcome<T>.Rollback(value)` to roll back (tracked entities are detached), or `Commit(value)`; the overload that returns a plain value commits. The context must have no pending edits when it starts.

```csharp
var result = await transactions.ExecuteAsync(async (db, ct) =>
{
    db.Posts.Add(post);
    await db.SaveChangesAsync(ct);
    return TransactionOutcome<int>.Commit(post.Id);
}, ct);
```

## Responses

`query.FirstOrNotFoundAsync(AppJsonContext.Default.Post, ct)` returns a 200 JSON `Response` for the first row, or a shared plain-text 404.

## Sessions

`PostgresSessionStore` keeps [web sessions](../LaraNet.Core/README.md#sessions) in PostgreSQL, one row per session, with plain SQL on a `DbDataSource` (no EF Core context per request). Register it after `AddWeb()`:

```csharp
services.AddWeb();
services.AddPostgresSessions(sp => sp.GetRequiredService<NpgsqlDataSource>());
```

Without the argument it uses the registered `DbDataSource`. Create the table with a migration (`PostgresSessionStore.CreateTableSqlFormat` holds the SQL; the sample's is [AddWebSessions](../PoC.Data/Migrations/20261214120000_AddWebSessions.cs)) or call `EnsureTableAsync()` at startup. The table name defaults to `laranet_sessions` and must be a plain identifier.

Unlike the cookie store, it can revoke sessions. Logout and session ID regeneration delete the old row, so a copied cookie stops working. A save inserts only a new or regenerated ID and otherwise runs `UPDATE … WHERE id = @id`, never an upsert. A request that loaded the session before the logout therefore cannot write the row back: its update changes nothing, and it sends no session cookie. The cookie holds only the encrypted session ID. An ID the server never issued is never adopted: the browser gets a fresh session instead. Rows expire with the idle timeout. About one request in 100 deletes expired rows (`pruneOneIn`), or call `PruneAsync()` from a worker.

## Model events and the queue

EF Core gets Eloquent's model events and the queue's transaction support from two interceptors. Add them to the
context and register the queue's EF services:

```csharp
services.AddDbContextPool<AppDbContext>((sp, options) => options.UseNpgsql(dataSource).AddLaraNetInterceptors(sp));
services.AddQueueData<AppDbContext>();                         // transactions and model refetching for jobs
services.AddModelObserver<Order, OrderObserver>();             // Model::observe(OrderObserver::class)

public sealed class OrderObserver : ModelObserver<Order>
{
    public override ValueTask<bool> Creating(Order order, CancellationToken ct) => new(order.Total > 0); // false cancels
    public override async ValueTask Created(Order order, CancellationToken ct)
        => await Services.GetRequiredService<IBus>().Dispatch(new SendInvoice(order.Id)).WithCancellation(ct);
}
```

`SaveChanges` fires `saving`, `creating`, `updating` and `deleting` for each changed entity before the write (a
`false` cancels that entity's write), then `created`, `updated`, `saved` or `deleted`. Each goes to the entity's own
event (`IDispatchesModelEvents`), to its observers, and to `eloquent.{event}: {Type}` string listeners. Observers get
a fresh DI scope per `SaveChanges`, whose bus sees the context's open transaction, however the observer obtained it: a
job dispatched to the database queue there is inserted in that transaction and commits or rolls back with it. A
rolled-back savepoint drops the after-commit work queued inside it. `context.CancelledModels()` lists the models a
listener cancelled (Laravel's `save()` returning false). When another model of the same save points to a cancelled
insert, `SaveChanges` throws `ModelSaveCancelledException` and saves nothing. Entities that implement
`IBroadcastsEvents` are broadcast after the commit. `retrieved` and the soft-delete events do not exist.
