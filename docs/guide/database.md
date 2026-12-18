# Database: EF Core helpers, factories and seeders

The `LaraNet.Data` package has optional EF Core helpers for LaraNet applications. Referencing it also brings in LaraNet.Core and its source generator. Everything is in the `LaraNet.Data` namespace.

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

For Laravel's paginators (`PaginateAsync`, `SimplePaginateAsync`, `CursorPaginateAsync`) with Laravel's JSON, URLs and `links()` views, see [pagination](pagination.md). `FindOrFail`, soft deletes, timestamps, global scopes, `TransactionAsync` with deadlock retry, pruning and the migration commands are in [database conveniences](database-conveniences.md).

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

`PostgresSessionStore` keeps [web sessions](browser.md#sessions) in PostgreSQL, one row per session, with plain SQL on a `DbDataSource` (no EF Core context per request). Register it after `AddWeb()`:

```csharp
services.AddWeb();
services.AddPostgresSessions(sp => sp.GetRequiredService<NpgsqlDataSource>());
```

Without the argument it uses the registered `DbDataSource`. Create the table with a migration (`PostgresSessionStore.CreateTableSqlFormat` holds the SQL; the sample's is [AddWebSessions](../../samples/Publishing/Publishing.Data/Migrations/20261214120000_AddWebSessions.cs)) or call `EnsureTableAsync()` at startup. The table name defaults to `laranet_sessions` and must be a plain identifier.

Unlike the cookie store, it can revoke sessions. Logout and session ID regeneration delete the old row, so a copied cookie stops working. A save inserts only a new or regenerated ID and otherwise runs `UPDATE … WHERE id = @id`, never an upsert. A request that loaded the session before the logout therefore cannot write the row back: its update changes nothing, and it sends no session cookie. The cookie holds only the encrypted session ID. An ID the server never issued is never adopted: the browser gets a fresh session instead. Rows expire with the idle timeout. About one request in 100 deletes expired rows (`pruneOneIn`), or call `PruneAsync()` from a worker.

## Model events and the queue

EF Core gets Eloquent's model events and the queue's transaction support from two interceptors; a third adds
[soft deletes and timestamps](database-conveniences.md). `AddLaraNetInterceptors` adds all three. Add them to the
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

## Factories

A model factory makes entities for tests and seeders, like Laravel's [Eloquent factories](https://laravel.com/docs/12.x/eloquent-factories). Declare a `partial` class with a `Definition` and any states. A source generator writes the rest from the EF Core model: `New()`, a `For{Navigation}` method for each reference navigation, a `Has{Navigation}` method for each collection navigation, and the `DbContext` lookup that `CreateAsync(services)` uses.

```csharp
public sealed partial class PostFactory : Factory<PostEntity, PostFactory>
{
    protected override PostFactory Configure() => ForAuthor();   // 'author_id' => Author::factory()

    protected override void Definition(PostEntity post, FactoryContext f)
    {
        post.Title = f.Fake.Sentence(4);
        post.Slug = f.Fake.Slug();
    }

    public PostFactory Published() => State(post => post.Status = PostStatus.Published);
}

var draft = PostFactory.New().Make();                                     // not saved
var posts = await PostFactory.New().Published().Count(3).CreateAsync(services);
var mine = await PostFactory.New().ForAuthor(ada).CreateAsync(db);        // an existing parent
var author = await AuthorFactory.New().HasPosts(2, p => p.Published()).CreateAsync(db);
```

- **States and sequences.** `State(...)` changes attributes. `Sequence(a, b)` gives the models `a`, `b`, `a`, ... in turn, counting across the whole `Make` or `CreateAsync` call, nested `Has` batches included, as Laravel's does. `Sequence((model, s) => ...)` exposes the index and the number of items in the sequence; the model's position in its batch is `FactoryContext.Index`.
- **Relations.** `For{Navigation}()` creates a parent with its factory; `For{Navigation}(factory)` and `For{Navigation}(parent)` use another factory or an existing entity. As Laravel's `for()` does, a `For` creates one parent that every model of the call shares: `ForAuthor().Count(3)` gives three posts by one author. A `For` in `Configure` works like a factory-valued attribute in a Laravel definition, and gives each model its own parent. `CreateAsync` creates a parent after the states run, and only when no state set the navigation or its foreign key, so a state that sets the parent leaves no unused row. A later `For` replaces an earlier one for the same navigation, including the one in `Configure`. `Has{Navigation}(count)` creates children after the model. `Recycle(models)` uses existing entities for every matching parent, in turn.
- **Make and Create.** `Make` builds the model and its `For` parents without saving them. This differs from Laravel on purpose: Laravel's `make()` saves the parents, and `Make` here needs no database. `Has` children are only created by `CreateAsync`. `Raw()` returns the attributes as a dictionary.
- **Callbacks and fake data.** `AfterMaking` and `AfterCreating` run per model. `FactoryContext.Fake` is a small stand-in for Faker: random names, words, sentences, numbers and dates, and e-mail addresses, slugs and `Unique()` values that never repeat in a test run. `using var _ = FakeData.Seed(1234);` (Faker's `seed(1234)`) makes the data repeatable for the rest of the test, and `FakeData.CurrentSeed` reports the seed.

The generator reports diagnostics LN260 to LN268: a factory that is not `partial` (LN260), whose second type argument is not itself (LN261), whose model cannot be created (LN262), or that is not a top-level class with a parameterless constructor (LN268); two factories for one model (LN263); a model that is not an EF Core entity (LN264, which still gets `New()` and `Make`); several navigations back to the model (LN265); a member the factory already declares (LN266); and a model in several `DbContext` types (LN267).

## Seeders

A `Seeder` fills the database, like Laravel's [seeders](https://laravel.com/docs/12.x/seeding). `RunAsync` can use factories, `Db<TContext>()`, and `CallAsync<TSeeder>()` or `CallOnceAsync<TSeeder>()` to run other seeders.

```csharp
public sealed class DatabaseSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        await CallAsync<AuthorSeeder>(ct);
        await PostFactory.New().Count(10).CreateAsync(Db<AppDb>(), ct: ct);
    }
}

await Seeder.RunAsync<DatabaseSeeder>(scope.ServiceProvider, ct);
```
