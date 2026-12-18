# The console

LaraNet's console is Laravel's Artisan, inside your application's own binary: `dotnet Billing.dll migrate --force` runs a command, and `dotnet Billing.dll` (or any first argument that starts with `-`, such as `--port 8080`) starts the server. It works the same in a Native AOT binary. The [console parity table](../parity/console.md) compares it with Laravel 12 command by command; the [M22 decision record](../decisions/2026-12-17-m22-console.md) explains the differences.

```csharp
await using var app = Application.Configure()
    .WithRoutes(...)
    .Build(args);
await app.RunAsync(args);   // a command when args[0] names one, otherwise the server
```

```console
$ dotnet Billing.dll list
$ dotnet Billing.dll help route:list
$ dotnet Billing.dll route:list --except-vendor --json
```

A command runs only when the application's startup checks pass, as the server does. When a check fails (a missing `APP_KEY` in production, an unregistered middleware), a command prints the errors on standard error and exits with code 1. The framework's commands that inspect or repair a broken application still run: `list`, `help`, `about`, `env`, `route:list`, `key:generate`, `config:clear`, `down`, `up`, `stub:publish` and the `make:*` generators. Your own commands are always checked, even one named `make:invoices`. `--help` and `--version` (before `--`) print help or the version and run nothing, as in Laravel, so `migrate --force -V` does not migrate.

Before M22 the binary ignored a first argument that did not start with `-`; now that argument names a command, and an unknown one exits with code 1 and `Command "…" is not defined.`

## Writing commands

A command is a class with a `[Signature]`. The source generator parses the signature at build time, registers the command, and builds it with its constructor's services from DI; there is no reflection and no folder scan.

```csharp
[Signature("mail:send {user : The ID of the user} {--queue=default : The queue to use} {--dry-run}", Description = "Send a marketing email to a user")]
public sealed class SendEmails(MarketingMailer mailer, UserRepository users) : Command   // your services, from DI
{
    public override async Task<int> HandleAsync()
    {
        var user = await users.FindAsync(long.Parse(Argument("user")!), CancellationToken);
        if (user is null)
        {
            Error("No such user.");
            return Failure;
        }
        if (!Flag("dry-run"))
            await mailer.SendAsync(user, Option("queue")!, CancellationToken);
        Info($"Sent to {user.Email} on the {Option("queue")} queue.");
        return Success;
    }
}
```

Laravel's signature syntax works as written: `{user}`, `{user?}`, `{user=foo}`, `{user*}`, `{user?*}`, `{--queue}`, `{--queue=}`, `{--queue=default}`, `{--Q|queue}`, `{--id=*}`, and ` : description` after any of them. Mistakes are compiler errors rather than runtime exceptions:

| Diagnostic | Meaning |
|---|---|
| LN340 | The signature is invalid (Laravel's message: a required argument after an optional one, no command name, …) |
| LN341 | An option or shortcut is defined twice, or clashes with a global option (`--verbose`, `-q`, `--env`, …) |
| LN342 | The class is not a concrete `Command` |
| LN343 | Two commands have the same name |
| LN344 | The command has more than one public constructor |
| LN345 | `Argument`, `Option`, `Flag` or another accessor is called with a name the signature does not define |

For a one-off, register a closure on the builder; its signature is parsed at startup:

```csharp
builder.WithCommand("cache:warm {--tags=*}", command =>
{
    command.Info("Warming " + string.Join(", ", command.OptionValues("tags")));
    return Task.FromResult(0);
}, "Warm the cache");
```

A library adds commands by registering a `CommandDescriptor` in DI, as `AddStorage` does for `storage:link` and `AddMigrationCommands` for `migrate`:

```csharp
services.AddSingleton(CommandDescriptor.Parse("billing:sync {account}", static _ => new SyncCommand(), "Sync an account"));
```

### Input

`Argument(name)`, `ArgumentValues(name)` for arrays, `Arguments()`, `Option(name)`, `OptionValues(name)`, `Flag(name)` for options without a value, `Options()`, `HasArgument`, `HasOption` and `OptionGiven`. The command line is parsed as Symfony's `ArgvInput` parses it: `--queue=high`, `--queue high`, `-Q high`, `-Qhigh`, bundled short flags, and `--` before positional values that start with `-`.

### Output

`Line`, `Info`, `Comment`, `Question`, `Error`, `Warn`, `Alert` and `NewLine` write as Laravel's do, with the same verbosity rules (`-q`, `-v`, `-vv`, `-vvv`) and `<info>`, `<comment>`, `<error>` and `<fg=...;options=...>` tags. The components (`Components.Info`, `Error`, `Warn`, `Alert`, `Success`, `TwoColumnDetail`, `BulletList`, `TaskAsync`) draw Laravel's newer style:

```csharp
Table(["ID", "Email"], users.Select(u => new object?[] { u.Id, u.Email }));                       // also "compact", "borderless", "box", "box-double"
WithProgressBar(users, (user, bar) => Sync(user));                                                 // or CreateProgressBar(max) and Advance()
await Components.TaskAsync("Syncing invoices", async () => await SyncInvoicesAsync() ? TaskResult.Success : TaskResult.Failure);
Components.TwoColumnDetail("Cache", "<fg=green;options=bold>ENABLED</>");
```

Tables, progress bars and components are compared byte for byte with Laravel's output.

### Questions

`Ask(question, default, validator, attempts)`, `Secret`, `Confirm`, `Choice` (an index or a value), `Choices` (several, comma-separated) and `Anticipate` (no tab completion). With `-n` or redirected input, a question returns its default. `FrameworkCommands.ConfirmToProceed(this)` is Laravel's `ConfirmableTrait`: in production it asks first unless `--force` is given.

### Calling commands from code

```csharp
var code = await app.Artisan.CallAsync("mail:send", [new("user", 1), new("--queue", "high")]);
var output = app.Artisan.Output();
await app.Artisan.CallAsync("mail:send 1 --queue=high");   // a command line also works
```

Inside a command, `CallAsync` and `CallSilentlyAsync` run another command with this one's output. On the command line, an exception from a command is logged, drawn in Symfony's red box and ends with exit code 1, as Laravel's console kernel does; from `CallAsync` it propagates.

## Built-in commands

| Command | Notes |
|---|---|
| `list`, `help` | `--help` on any command is `help` |
| `about` | `--only=environment`, `--json`; shows LaraNet and .NET versions |
| `env` | The current environment (`--env` overrides `APP_ENV`) |
| `key:generate` | Writes `APP_KEY` to `.env` (needs `WithEnvironmentFile()`; without it, prints a key and exits 1); `--show`, `--force` |
| `config:cache`, `config:clear`, `config:show` | See [configuration](configuration.md#caching-the-configuration) |
| `down`, `up` | [Maintenance mode](#maintenance-mode) |
| `route:list` | Laravel's layout and filters: `--method`, `--name`, `--path`, `--except-path`, `--domain`, `--action`, `--middleware`, `--except-vendor`, `--only-vendor`, `--sort`, `-r`, `--json`, `-v` for middleware |
| `cache:clear`, `cache:forget` | `cache:clear redis --tags=a,b`; `cache:forget key [store]` |
| `queue:work`, `queue:failed`, `queue:retry`, `queue:forget`, `queue:flush`, `queue:prune-failed`, `queue:prune-batches`, `queue:retry-batch`, `queue:restart`, `queue:clear`, `queue:pause`, `queue:resume` | See [queues](queues.md) |
| `storage:link`, `storage:unlink` | Registered by `AddStorage`; see [storage](storage.md) |
| `migrate`, `migrate:fresh`, `migrate:rollback`, `migrate:status`, `db:seed` | Registered by `AddMigrationCommands<TContext>()`; see below |
| `schedule:run`, `schedule:work`, `schedule:list`, `schedule:test`, `schedule:interrupt`, `schedule:clear-cache` | See [scheduling](scheduling.md) |
| `make:controller`, `make:request`, `make:job`, `make:mail`, `make:notification`, `make:policy`, `make:test`, `stub:publish` | See below |

`route:list -vv` prints LaraNet's detailed listing instead of the table: each route's middleware, user check, `[Can]` checks, binders and the class and lifetime of each service ([Listing routes](routing.md#listing-routes)). `--routes` still works as a deprecated alias of `route:list -vv`: it prints a deprecation line on standard error, then exactly what `route:list -vv` prints. `route:list` runs even when startup checks fail, then prints the errors to standard error and exits with code 1.

### Migrations and seeders

LaraNet's migrations are EF Core migrations (create them with `dotnet ef migrations add`). Register the commands for your context, and your seeders by class name:

```csharp
builder.WithServices(services =>
{
    services.AddDbContext<BillingDbContext>(o => o.UseNpgsql(connectionString));
    services.AddMigrationCommands<BillingDbContext>();
    services.AddSeeder<DatabaseSeeder>();
    services.AddSeeder<InvoiceSeeder>();
});
```

`migrate` (`--seed`, `--seeder=`, `--force`), `migrate:status` (`--pending`), `db:seed [class]` and `--class=` behave as Laravel's. Because EF has no batches, `migrate:rollback` undoes one migration (or `--step=N`), and `migrate:fresh` migrates down to the empty database rather than dropping every table, so tables no migration created stay. In production each of them asks for confirmation unless `--force` is given.

### Generators

`make:*` writes C# from stubs into your project, in the namespace of its `<RootNamespace>` (else the project file's name) plus the folder:

| Command | Writes |
|---|---|
| `make:controller PhotoController` | `App/Http/Controllers/PhotoController.cs`; `--resource`, `--api`, `--invokable`, `--test` |
| `make:request StorePostRequest` | `App/Http/Requests/` |
| `make:job ProcessPodcast` | `App/Jobs/` (queued; `--sync` for a job that runs now) |
| `make:mail OrderShipped` | `App/Mail/` |
| `make:notification InvoicePaid` | `App/Notifications/` |
| `make:policy PostPolicy --model=Post` | `App/Policies/` |
| `make:test UserTest` | `Tests/Feature/` (`--unit` for `Tests/Unit/`) |

A path such as `Admin/PostController` adds a folder and a namespace segment. `--force` overwrites an existing file. The generated code assumes `ImplicitUsings`, which new SDK projects enable. `stub:publish` copies the stubs to `stubs/*.stub`; edit them, and `make:*` uses yours (`--existing` refreshes only the ones already published, `--force` overwrites).

## Maintenance mode

```console
$ dotnet Billing.dll down --secret=let-me-in --retry=60 --refresh=15
$ dotnet Billing.dll down --redirect=/ --status=503
$ dotnet Billing.dll up
```

The maintenance middleware is at the front of the global pipeline by default, so `down` works with no setup. Configure it, or leave it out:

```csharp
builder.WithMaintenanceMode(o => o.Except.AddRange(["/health", "status/*"]));   // paths that stay up
builder.WithoutMaintenanceMode();   // no middleware: down warns that requests are still served
```

While the application is down, every request gets a 503 (with `Retry-After` and `Refresh` when given), except the `Except` paths and visitors who opened `/{secret}` once: that redirects to `/` and sets the `laranet_maintenance` bypass cookie. `--with-secret` generates a secret, `--redirect` sends visitors to another path on the application (a protocol-relative target such as `/\evil.example` is refused), and `--render` uses your `IMaintenancePageRenderer` for the page. This works on raw Kestrel and on the ASP.NET Core adapter.

By default the state is the file `storage/framework/down`, which covers one server. For several servers, keep it in a shared cache with `APP_MAINTENANCE_DRIVER=cache` and `APP_MAINTENANCE_STORE=redis`. The file driver caches its answer for one second, so other processes see `down` and `up` within a second. Scheduled tasks do not run while the application is down unless they call `EvenInMaintenanceMode()`, and `queue:work` pauses until it is up again (`--force` keeps it working).

## Native AOT

The console has no reflection: commands and configuration files are registered by the generator, the configuration cache is JSON read with `Utf8JsonReader`, and `about --json`, `route:list --json` and `schedule:list --json` write with `Utf8JsonWriter`. The [console AOT proof](../../tests/aot/LaraNet.Console.AotProof) runs commands, `config:cache` and the scheduler in a native binary with no warnings.
