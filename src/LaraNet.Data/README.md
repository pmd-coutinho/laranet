# LaraNet.Data

Optional EF Core helpers for LaraNet.Core applications: query scopes, pagination, explicit transactions, database sessions, model events, factories and seeders. Referencing this package also brings in LaraNet.Core and its source generator. Everything is in the `LaraNet.Data` namespace.

```csharp
using LaraNet.Data;

services.AddDbContext<AppDb>(o => o.UseNpgsql(connectionString));
services.AddLaraNetData<AppDb>(); // registers ITransactionRunner<AppDb>
```

See [Database](../../docs/guide/database.md) in the guide.
