# LaraNet.Data

Optional EF Core helpers for LaraNet.Core applications: query scopes, pagination, explicit transactions, database sessions, model events, factories and seeders, and (in `LaraNet.Data.Eloquent`) Laravel's paginators over queries, `FindOrFail`, soft deletes, timestamps, global scopes, transactions with deadlock retry, pruning and the `migrate` commands. Referencing this package also brings in LaraNet.Core and its source generator. The helpers are in the `LaraNet.Data` namespace; the Eloquent-style conveniences are in `LaraNet.Data.Eloquent`.

```csharp
using LaraNet.Data;

services.AddDbContext<AppDb>(o => o.UseNpgsql(connectionString));
services.AddLaraNetData<AppDb>(); // registers ITransactionRunner<AppDb>
```

See [Database](../../docs/guide/database.md), [Pagination](../../docs/guide/pagination.md) and [Database conveniences](../../docs/guide/database-conveniences.md) in the guide.
