# Database conveniences: Eloquent habits on EF Core

EF Core stays LaraNet's ORM. This page covers the Eloquent habits LaraNet adds on top of it: `FindOrFail` and its 404, soft deletes, timestamps, global scopes, `DB::transaction` with deadlock retry, pruning, and the migration commands. They are extension methods on `IQueryable<T>` and `DbContext`, EF Core named query filters and EF Core interceptors, all in `LaraNet.Data` (namespace `LaraNet.Data.Eloquent`). The [parity table](../parity/database.md) lists every method and the test that proves it; the [decision record](../decisions/2026-12-18-m23-database.md) explains the differences. Pagination has [its own page](pagination.md).

## Setup

```csharp
using LaraNet.Data;
using LaraNet.Data.Eloquent;

services.AddDbContext<AppDb>((sp, o) => o.UseNpgsql(connectionString).AddLaraNetInterceptors(sp));
services.AddEfRouteModelBinder<AppDb, Post, int>();   // route model binding through AppDb, with WithTrashed
services.AddMigrationCommands<AppDb>();                // migrate, migrate:*, db:wipe, db:seed
services.AddPrunable<AppDb, Session>();                // model:prune
```

`AddLaraNetInterceptors` adds the after-commit callbacks, the model events (M16) and the Eloquent conventions below: soft deletes and timestamps. Configure the model at the end of `OnModelCreating`:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<Post>().AddGlobalScope("Tenant", p => p.TenantId == _tenant.Id);
    modelBuilder.UseTimestamps();   // every entity with CreatedAt or UpdatedAt
    modelBuilder.UseSoftDeletes();  // every entity that implements ISoftDeletes
}
```

## Find or fail

```csharp
var post = await db.Posts.FindOrFailAsync(id, ct);              // ModelNotFoundException when missing
var posts = await db.Posts.FindOrFailAsync([1, 2, 3], ct);      // every id or the exception
var many = await db.Posts.FindManyOrFailAsync(ids, ct);         // the same, for an array or list variable
var first = await db.Posts.Where(p => p.Published).FirstOrFailAsync(ct);
var only = await db.Posts.SoleAsync(p => p.Slug == slug, ct);   // MultipleRecordsFoundException for 2 or more
var some = await db.Posts.FindOrAsync(id, () => Post.Placeholder, ct);
```

They run on the query, so global scopes and soft deletes apply. The id is converted to the key's type: `"7"` finds post 7, and an id that cannot be a key (`"abc"` for an `int` key) is a `ModelNotFoundException`, a 404, on every database. Pass several ids as a collection expression, an `IEnumerable<TKey>` or through `FindManyOrFailAsync`: C# binds an array or list variable to the single-id `FindOrFailAsync`, which then throws an `ArgumentException` saying so. `ModelNotFoundException` (`LaraNet.Core.Queue`, the type M16's jobs throw) has Laravel's message, `No query results for model [App.Models.Post] 7`, with the CLR full name. The kernel and the web group answer it with 404: `{"message": "No query results for model [App.Models.Post] 7"}` when JSON is wanted, the 404 page otherwise. It is not reported.

## Soft deletes

```csharp
public sealed class Post : ISoftDeletes
{
    public int Id { get; set; }
    public DateTime? DeletedAt { get; set; }   // deleted_at
}
```

| Code | Laravel | What happens |
|---|---|---|
| `db.Remove(post); await db.SaveChangesAsync();` | `$post->delete()` | `DeletedAt` (and `UpdatedAt`) set; events `deleting`, `trashed`, `deleted` |
| `db.Posts` | `Post::query()` | Trashed rows left out by the `SoftDeletes` query filter |
| `db.Posts.WithTrashed()`, `.OnlyTrashed()`, `.WithoutTrashed()` | the same | Only the soft-delete filter of the query's own entity is lifted; other global scopes still apply, and included entities keep all their filters |
| `post.Trashed()` | `$post->trashed()` | `DeletedAt` is set |
| `await db.RestoreAsync(post)` | `$post->restore()` | `DeletedAt` cleared; `restoring` ... `restored`; false when a listener cancels |
| `await db.ForceDeleteAsync(post)` | `$post->forceDelete()` | The row deleted; `forceDeleting`, `deleting`, `deleted`, `forceDeleted` |
| `await db.Posts.Where(...).SoftDeleteAsync()` | builder `delete()` | One `UPDATE`, no events |
| `await db.Posts.OnlyTrashed().RestoreAsync()` | builder `restore()` | One `UPDATE`, no events |
| `await db.Posts.Where(...).ForceDeleteAsync()` | builder `forceDelete()` | One `DELETE` of trashed and untrashed rows; other global scopes still apply (Laravel's skips them) |

EF Core applies the filter to `Include`, so trashed children are left out of eager loads (also under `db.Posts.WithTrashed()`, as in Laravel), and to everything else built on the query: pagination, `FindOrFail`, route model binding and policies that load models (M17). Queued jobs that carry a model (M16) restore it without any filter, as Laravel's `newQueryForRestoration` does, so a job still gets a model trashed after it was dispatched. That lifts every global scope, tenant scopes included: a job restores the model its key names, whatever tenant the worker has. Carry the tenant in the job and check it in `Handle` when that matters ([queues](queues.md)).

Entities with EF owned types (`OwnsOne`, `OwnsMany`) keep their owned data when they are soft deleted.

EF Core's own `ExecuteDeleteAsync` still deletes rows: use `SoftDeleteAsync` for Laravel's builder `delete()`.

**Related rows are left alone.** A soft delete is Laravel's `runSoftDelete`: one `UPDATE` of the model's own row. Loaded children (however deep the `Include`), pivot rows of many-to-many links, owned and table-split data and optional foreign keys all stay as they were, also when EF Core would cascade the delete. EF cascades a delete as soon as `Remove` is called; LaraNet moves the context's `ChangeTracker.CascadeDeleteTiming` to `CascadeTiming.OnSaveChanges` the first time it sees the context (a query through `SoftDeleteCascadeInterceptor`, or a save), so the delete becomes an update before EF cascades anything. A force delete (`ForceDeleteAsync`) still cascades, at `SaveChanges`. A child you remove yourself is still deleted. `CascadeTiming.Never` is left as you set it. If you add `EloquentInterceptor` by hand rather than through `AddLaraNetInterceptors`, add `SoftDeleteCascadeInterceptor.Instance` too: without it, a delete EF has already cascaded is undone at the first save, and a child removed in that same save is kept as well.

**Route model binding.** `AddEfRouteModelBinder<AppDb, Post, int>()` binds `Post` route parameters by key, or by field (`{post:slug}`), through the context's filters. On a route or resource marked `.WithTrashed()` (`[Resource(..., WithTrashed = true)]`) it lifts only the soft-delete filter, as Laravel's `withTrashed()` binding does.

## Timestamps

`UseTimestamps()` gives every entity with a `CreatedAt` or `UpdatedAt` property (`DateTime` or `DateTimeOffset`, nullable or not) Laravel's timestamps: both set on insert unless the code set them, `UpdatedAt` set on every update unless the code changed it, in UTC, in whole seconds, from the registered `TimeProvider`. A disconnected update (`db.Update(entity)`, or `Attach` then `State = EntityState.Modified`) marks every property modified: `UpdatedAt` is still set unless the entity carries a new value, and a default `CreatedAt` is not written over the stored one.

```csharp
modelBuilder.Entity<Event>().HasTimestamps(createdAt: "OccurredAt", updatedAt: null); // other names, or none
modelBuilder.Entity<Tag>().WithoutTimestamps();                                     // $timestamps = false

await db.TouchAsync(post);                     // $post->touch()
using (Timestamps.Disable()) { ... }           // Model::withoutTimestamps(fn), in this async flow
```

## Global scopes

A global scope is an EF Core named query filter:

```csharp
modelBuilder.Entity<Post>().AddGlobalScope("Published", p => p.PublishedAt != null);

db.Posts.WithoutGlobalScope("Published");
db.Posts.WithoutGlobalScopes();                 // every filter of Post, soft deletes included
db.Posts.WithoutGlobalScopes("Published", "Tenant");
```

As in Laravel, a scope belongs to its model: lifting it from `db.Posts` leaves the filters of the entities you `Include`. EF Core keys a filter by entity type (`AddGlobalScope` names it `Published:Post`), so an `Include` of the root's own type, such as a post's parent post, loses the lifted filter too. Use `IgnoreQueryFilters()` to lift every filter of every entity in the query.

Name every filter of an entity that has soft deletes: EF Core does not combine an unnamed `HasQueryFilter` with named ones. Laravel's scope classes become expressions; for a filter applied per query, use M3's `IQueryScope<T>` ([database](database.md#query-scopes)).

## Transactions

```csharp
var order = await db.TransactionAsync(async ct =>
{
    var order = new Order { ... };
    db.Orders.Add(order);
    await db.SaveChangesAsync(ct);
    return order;
}, attempts: 3, ct);
```

`TransactionAsync` is Laravel's `DB::transaction`: it commits and returns the callback's value, or rolls back and rethrows. With `attempts` above 1 it retries **only** concurrency errors (`ConcurrencyErrors.CausedByConcurrencyError`): SQLSTATE `40001` (a serialization failure or PostgreSQL deadlock) or Laravel's list of deadlock and lock-wait messages, also when EF Core wraps them in `DbUpdateException`. PostgreSQL's deadlock, SQLSTATE `40P01`, counts too, in any server language. Any other exception is rethrown at once.

Before a retry, the change tracker is put back as it was when the transaction began: an entity you loaded and changed before it is saved again, entities the failed attempt added are dropped, and many-to-many links it added or removed are put back, so the retry adds or removes them again. Laravel's models are not put back, so a retried Laravel callback can silently save nothing; LaraNet does better here. When the tracker cannot be put back (an entity added before the transaction got a generated key that the rollback took away, or a key was changed), the retry is refused with `TransactionRetryException`, the change tracker is cleared, and nothing is saved: load or add those entities inside the callback. The snapshot costs one pass over the tracked entities, taken only when a retry is possible.

A `TransactionAsync` inside another one is a savepoint (`trans2`, `trans3`, ...): a failure rolls back to it and rethrows. A concurrency error in a nested transaction cannot be retried there, so it goes up as `DeadlockException` and the outermost transaction retries. `BeginTransactionLevelAsync`, `CommitTransactionLevelAsync`, `RollBackTransactionLevelAsync(toLevel)` and `TransactionLevel()` are Laravel's manual `beginTransaction`, `commit`, `rollBack` and `transactionLevel`. M16's after-commit callbacks follow these levels.

The outermost transaction runs inside the context's execution strategy, so it works with `EnableRetryOnFailure`: the strategy retries the whole transaction on a transient error, from the same tracker snapshot. `attempts` and the strategy do not multiply: once the attempts are spent, the concurrency error goes to the caller. A strategy cannot tell whether a commit whose acknowledgement was lost went through; pass `verifySucceeded` (`db.TransactionAsync(callback, attempts, verifySucceeded: ct => ..., ct)`) to check, so a committed transaction is not run twice.

`ITransactionRunner<T>` ([database](database.md#transactions)) is still there for code that returns `TransactionOutcome<T>`.

## Pruning

```csharp
public sealed class Session : IPrunable<Session>
{
    public static IQueryable<Session> Prunable(IQueryable<Session> query)
        => query.Where(s => s.LastSeenAt < DateTime.UtcNow.AddDays(-30));

    public ValueTask PruningAsync(CancellationToken ct) => default;   // optional, before each delete
}

services.AddPrunable<AppDb, Session>();
```

`model:prune` loads the selected models in chunks of 1000 (`static int? PrunableChunkSize`, or `--chunk`) and deletes each one with its model events; a soft-deleting model is force deleted, trashed rows included. `IMassPrunable<T>` with `AddMassPrunable` deletes each chunk with one `DELETE` and no events, as Laravel's `MassPrunable`. The command takes `--model` (repeatable), `--except`, `--chunk` and `--pretend` (count only) and prints Laravel's output. A model whose `PruningAsync` or delete fails is reported to the log (category `LaraNet.Data.Eloquent.Prunable`) and skipped; the command goes on with the others and counts only what it pruned, as Laravel's does. Models are registered, not found by scanning a folder, so `--path` is ignored with a warning.

Schedule it with M22's scheduler:

```csharp
schedule.Command("model:prune").Daily();
```

## Migrations and seeding

LaraNet's migrations are the EF Core migrations of one `DbContext`; write them with `dotnet ef migrations add`. `AddMigrationCommands<AppDb>()` registers Laravel's commands over EF's migrator:

| Command | Does |
|---|---|
| `migrate` (`--step`, `--pretend`, `--seed`, `--seeder`, `--force`, `--graceful`) | Applies pending migrations as one batch (`--step`: one batch each) |
| `migrate:install` | Creates EF's history table and LaraNet's batch table |
| `migrate:status` (`--pending`) | `Migration name ... Batch / Status`, `[1] Ran` or `Pending` |
| `migrate:rollback` (`--step`, `--batch`, `--pretend`) | Reverts the last batch, or the last N migrations |
| `migrate:reset` | Reverts every migration |
| `migrate:refresh` (`--step`, `--seed`, `--seeder`) | Rolls back and migrates again |
| `migrate:fresh` (`--seed`, `--seeder`, `--step`) | Drops every table, then migrates |
| `db:wipe` | Drops every table |
| `db:seed` (`class`, `--class`) | Runs the M19 seeders |

EF keeps its `__EFMigrationsHistory` table; LaraNet keeps Laravel's batch numbers in `laranet_migration_batches`. Migrations applied before that table existed count as one batch.

What differs from Laravel:

- EF reverts by migrating down to an earlier migration, so `migrate:rollback --batch=N` of a batch that is not the newest applied one is refused with an explanation.
- LaraNet migrates and rolls back to a target migration, and EF's migrator moves the database to a target in id order. A pending migration older than one already applied (a branch merged after a newer migration ran) would make `migrate` revert the newer ones, and `migrate:rollback` apply the older one, so both refuse, name the migrations and change nothing. (Laravel runs such a migration alone.) Roll back the newer migrations first, or give the pending ones newer ids.
- `migrate:fresh` and `db:wipe` drop tables on PostgreSQL (the tables of the connection's search path) and SQLite. On other providers `migrate:fresh` migrates down to nothing and `db:wipe` fails. Views and types are not dropped (`--drop-views`, `--drop-types`).
- `--path`, `--database`, `--realpath`, `--schema-path`, `--isolated`, `make:migration` and `schema:dump` are not there.
- `db:seed` lists the root seeder, not the seeders it calls.

In production every command that changes the database asks for confirmation unless `--force` is given (M22). `DatabaseCommands.ProhibitDestructiveCommands(app.Environment.IsProduction())` makes `migrate:fresh`, `migrate:refresh`, `migrate:reset`, `migrate:rollback` and `db:wipe` refuse to run, as Laravel's `DB::prohibitDestructiveCommands()` does. The flag is process-wide, as Laravel's is static.

## Native AOT

The paginators, cursors, links views and paginated resources are proven under Native AOT. The EF Core parts are as AOT-safe as EF Core itself: EF Core 10's Native AOT support (precompiled queries, compiled models) is experimental and reports its own warnings. LaraNet adds expression trees over EF's metadata, and no reflection on the query paths.
