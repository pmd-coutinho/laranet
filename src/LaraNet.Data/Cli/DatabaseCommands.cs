using LaraNet.Core.Cli;
using LaraNet.Data.Seeding;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Data.Cli;

/// <summary>A seeder <c>db:seed</c> can run, by class name (registered with <c>AddSeeder</c>).</summary>
public sealed record SeederRegistration(string Name, Func<IServiceProvider, CancellationToken, Task> Run);

/// <summary>
/// M22 and M23: Laravel's migration commands (<c>migrate</c>, <c>migrate:install</c>, <c>migrate:status</c>,
/// <c>migrate:rollback</c>, <c>migrate:reset</c>, <c>migrate:refresh</c>, <c>migrate:fresh</c>, <c>db:wipe</c>) and
/// <c>db:seed</c> on the console. LaraNet's migrations are the EF Core migrations of one <c>DbContext</c>: the commands
/// drive EF's migrator and history table, keep Laravel's batches in a table of their own
/// (<see cref="MigrationBatches.TableName"/>), and report as Laravel's do.
/// </summary>
public static class DatabaseCommandServiceCollectionExtensions
{
    /// <summary>
    /// Registers the migration commands for <typeparamref name="TContext"/> (resolved from a scope) and <c>db:seed</c>.
    /// </summary>
    public static IServiceCollection AddMigrationCommands<TContext>(this IServiceCollection services) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        static DbContext Context(IServiceProvider sp) => sp.GetRequiredService<TContext>();
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate {--force : Force the operation to run when in production} {--pretend : Dump the SQL queries that would be run} {--seed : Indicates if the seed task should be re-run} {--seeder= : The class name of the root seeder} {--step : Force the migrations to be run so they can be rolled back individually} {--graceful : Return a successful exit code even if an error occurs}",
            static _ => new MigrateCommand(Context), "Run the database migrations"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:install",
            static _ => new InstallCommand(Context), "Create the migration repository"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:fresh {--force : Force the operation to run when in production} {--seed : Indicates if the seed task should be re-run} {--seeder= : The class name of the root seeder} {--step : Force the migrations to be run so they can be rolled back individually}",
            static _ => new FreshCommand(Context), "Drop all tables and re-run all migrations"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:refresh {--force : Force the operation to run when in production} {--seed : Indicates if the seed task should be re-run} {--seeder= : The class name of the root seeder} {--step= : The number of migrations to be reverted & re-run}",
            static _ => new RefreshCommand(), "Reset and re-run all migrations"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:reset {--force : Force the operation to run when in production} {--pretend : Dump the SQL queries that would be run}",
            static _ => new ResetCommand(Context), "Rollback all database migrations"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:rollback {--force : Force the operation to run when in production} {--pretend : Dump the SQL queries that would be run} {--step= : The number of migrations to be reverted} {--batch= : The batch of migrations (identified by their batch number) to be reverted}",
            static _ => new RollbackCommand(Context), "Rollback the last database migration"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:status {--pending= : Only list pending migrations}",
            static _ => new StatusCommand(Context), "Show the status of each migration"));
        services.AddSingleton(CommandDescriptor.Parse(
            "db:wipe {--force : Force the operation to run when in production}",
            static _ => new WipeCommand(Context), "Drop all tables, views, and types"));
        services.AddSingleton(DbSeedDescriptor());
        return services;
    }

    /// <summary>Lets <c>db:seed</c> run <typeparamref name="TSeeder"/> by its class name (<c>DatabaseSeeder</c> is the default).</summary>
    public static IServiceCollection AddSeeder<TSeeder>(this IServiceCollection services) where TSeeder : Seeder, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<SeedNotices>();
        services.AddSingleton(new SeederRegistration(typeof(TSeeder).Name, static (sp, ct) => Seeder.RunAsync<TSeeder>(sp, ct)));
        if (!services.Any(static d => d.ServiceType == typeof(CommandDescriptor) && d.ImplementationInstance is CommandDescriptor { Name: "db:seed" }))
            services.AddSingleton(DbSeedDescriptor());
        return services;
    }

    private static CommandDescriptor DbSeedDescriptor() => CommandDescriptor.Parse(
        "db:seed {class? : The class name of the root seeder} {--class=DatabaseSeeder : The class name of the root seeder} {--force : Force the operation to run when in production}",
        static _ => new SeedCommand(), "Seed the database with records");

    internal static async Task<int> SeedAsync(Command command, string name)
    {
        var seeder = command.Services.GetServices<SeederRegistration>().LastOrDefault(s => s.Name == name || name.EndsWith("." + s.Name, StringComparison.Ordinal));
        if (seeder is null)
        {
            command.Components.Error($"Target class [{name}] does not exist.");
            return Command.Failure;
        }
        var notices = command.Services.GetService<SeedNotices>();
        notices?.Take();
        command.Components.Info("Seeding database.");
        await command.Components.TaskAsync(seeder.Name, async () =>
        {
            await seeder.Run(command.Services, command.CancellationToken).ConfigureAwait(false);
            return TaskResult.Success;
        }).ConfigureAwait(false);
        command.NewLine();
        foreach (var notice in notices?.Take() ?? [])
            command.Components.Warn(notice);
        return Command.Success;
    }

    // Laravel's Prohibitable: DB::prohibitDestructiveCommands() stops db:wipe and the migrate commands that drop data.
    private static bool IsProhibited(Command command)
    {
        if (!DatabaseCommands.DestructiveCommandsProhibited)
            return false;
        command.Components.Warn("This command is prohibited from running in this environment.");
        return true;
    }

    private abstract class DatabaseCommand(Func<IServiceProvider, DbContext>? context) : Command
    {
        protected async Task<int> WithContextAsync(Func<DbContext, Task<int>> work)
        {
            await using var scope = Services.CreateAsyncScope();
            return await work(context!(scope.ServiceProvider)).ConfigureAwait(false);
        }

        // Laravel's Migrator::run: the pending migrations, in one batch (or one batch each with --step).
        protected async Task RunMigrationsAsync(DbContext db, bool pretend, bool step)
        {
            var repository = new MigrationBatches(db);
            if (!pretend && !await repository.ExistsAsync(CancellationToken).ConfigureAwait(false))
            {
                // Laravel's prepareDatabase.
                Components.Info("Preparing database.");
                await Components.TaskAsync("Creating migration table", async () =>
                {
                    await repository.CreateAsync(CancellationToken).ConfigureAwait(false);
                    return TaskResult.Success;
                }).ConfigureAwait(false);
                NewLine();
            }
            var applied = pretend && !await repository.ExistsAsync(CancellationToken).ConfigureAwait(false)
                ? []
                : (await db.Database.GetAppliedMigrationsAsync(CancellationToken).ConfigureAwait(false)).ToList();
            var appliedSet = applied.ToHashSet(StringComparer.Ordinal);
            var pending = db.Database.GetMigrations().Where(m => !appliedSet.Contains(m)).ToList();
            if (pending.Count == 0)
            {
                Components.Info("Nothing to migrate.");
                return;
            }
            // LaraNet migrates to a target migration (one batch per run, --step, --pretend's script), and EF Core's
            // migrator moves the database to a target in id order: reaching a pending migration older than the newest
            // applied one would revert every applied migration after it. Laravel runs such a migration alone, and so
            // would EF's MigrateAsync() without a target; LaraNet refuses instead (see the M23 decision record).
            if (applied.Count > 0 && pending.Where(m => string.CompareOrdinal(m, applied[^1]) < 0).ToList() is { Count: > 0 } older)
            {
                Components.Error($"Migrations [{string.Join(", ", older)}] are older than the newest applied migration [{applied[^1]}]. LaraNet migrates to a target migration, and EF Core's migrator would revert the newer migrations to reach it, so nothing was migrated. Roll back the newer migrations first (migrate:rollback), or give these migrations newer ids.");
                throw new MigrationOrderException();
            }
            Components.Info("Running migrations.");
            var migrator = db.GetService<IMigrator>();
            if (pretend)
            {
                var from = applied.Count == 0 ? Migration.InitialDatabase : applied[^1];
                foreach (var migration in pending)
                {
                    Components.TwoColumnDetail(migration);
                    Components.BulletList(MigrationBatches.Statements(migrator.GenerateScript(from, migration, MigrationsSqlGenerationOptions.NoTransactions)));
                    from = migration;
                }
                NewLine();
                return;
            }
            var batch = await repository.NextBatchAsync(CancellationToken).ConfigureAwait(false);
            foreach (var migration in pending)
            {
                await Components.TaskAsync(migration, async () =>
                {
                    await migrator.MigrateAsync(migration, CancellationToken).ConfigureAwait(false);
                    return TaskResult.Success;
                }).ConfigureAwait(false);
                await repository.LogAsync(migration, batch, CancellationToken).ConfigureAwait(false);
                if (step)
                    batch++;
            }
            NewLine();
        }

        // Laravel's Migrator::rollbackMigrations: each migration in the given (newest first) order. EF Core reverts
        // migrations in order only, so they must be the newest applied ones.
        protected async Task<int> RollbackAsync(DbContext db, IReadOnlyList<string> migrations, bool pretend)
        {
            if (migrations.Count == 0)
            {
                Components.Info("Nothing to rollback.");
                return Success;
            }
            var applied = (await db.Database.GetAppliedMigrationsAsync(CancellationToken).ConfigureAwait(false)).ToList();
            var suffix = applied.Skip(applied.Count - migrations.Count).Reverse().ToList();
            if (migrations.Count > applied.Count || !suffix.SequenceEqual(migrations, StringComparer.Ordinal))
            {
                Components.Error("EF Core migrations are reverted newest first: roll back the later migrations before these.");
                return Failure;
            }
            // Reverting to a target also applies every pending migration at or before it: refuse rather than apply
            // migrations during a rollback.
            // The first step goes back to the second newest applied migration, the latest target of all the steps.
            var firstTarget = applied.Count < 2 ? null : applied[^2];
            var appliedSet = applied.ToHashSet(StringComparer.Ordinal);
            if (firstTarget is not null && db.Database.GetMigrations().Where(m => !appliedSet.Contains(m) && string.CompareOrdinal(m, firstTarget) <= 0).ToList() is { Count: > 0 } pending)
            {
                Components.Error($"Migrations [{string.Join(", ", pending)}] are pending and older than [{firstTarget}], a migration this rollback goes back to. EF Core's migrator would apply them on its way down to that target, so nothing was rolled back. Run migrate:status, and roll back further or give these migrations newer ids.");
                return Failure;
            }
            Components.Info("Rolling back migrations.");
            var migrator = db.GetService<IMigrator>();
            var repository = new MigrationBatches(db);
            foreach (var migration in migrations)
            {
                applied.RemoveAt(applied.Count - 1);
                var target = applied.Count == 0 ? Migration.InitialDatabase : applied[^1];
                if (pretend)
                {
                    Components.TwoColumnDetail(migration);
                    Components.BulletList(MigrationBatches.Statements(migrator.GenerateScript(migration, target, MigrationsSqlGenerationOptions.NoTransactions)));
                    continue;
                }
                await Components.TaskAsync(migration, async () =>
                {
                    await migrator.MigrateAsync(target, CancellationToken).ConfigureAwait(false);
                    return TaskResult.Success;
                }).ConfigureAwait(false);
                await repository.DeleteAsync(migration, CancellationToken).ConfigureAwait(false);
            }
            NewLine();
            return Success;
        }
    }

    private sealed class MigrateCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (!FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            int code;
            try
            {
                code = await WithContextAsync(async db =>
                {
                    await RunMigrationsAsync(db, Flag("pretend"), Flag("step")).ConfigureAwait(false);
                    return Success;
                }).ConfigureAwait(false);
            }
            catch (MigrationOrderException)
            {
                return Failure;
            }
            catch (Exception error) when (Flag("graceful") && error is not OperationCanceledException)
            {
                Components.Warn(error.Message);
                return Success;
            }
            if (code == Success && Flag("seed") && !Flag("pretend"))
                code = await SeedAsync(this, Option("seeder") ?? "DatabaseSeeder").ConfigureAwait(false);
            return code;
        }
    }

    private sealed class InstallCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override Task<int> HandleAsync() => WithContextAsync(async db =>
        {
            var repository = new MigrationBatches(db);
            await repository.CreateAsync(CancellationToken).ConfigureAwait(false);
            Components.Info("Migration table created successfully.");
            return Success;
        });
    }

    private sealed class FreshCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (IsProhibited(this) || !FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            var code = await WithContextAsync(async db =>
            {
                var repository = new MigrationBatches(db);
                bool exists;
                try
                {
                    exists = await repository.ExistsAsync(CancellationToken).ConfigureAwait(false);
                }
                catch (System.Data.Common.DbException)
                {
                    exists = false;
                }
                if (exists)
                {
                    NewLine();
                    if (DatabaseWiper.Supports(db))
                    {
                        await Components.TaskAsync("Dropping all tables", async () =>
                        {
                            await DatabaseWiper.DropAllTablesAsync(db, CancellationToken).ConfigureAwait(false);
                            return TaskResult.Success;
                        }).ConfigureAwait(false);
                    }
                    else
                    {
                        // A provider db:wipe cannot drop every table of: migrate down to the empty database instead,
                        // which drops what the migrations created.
                        await Components.TaskAsync("Rolling back all migrations", async () =>
                        {
                            await db.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, CancellationToken).ConfigureAwait(false);
                            await repository.ClearAsync(CancellationToken).ConfigureAwait(false);
                            return TaskResult.Success;
                        }).ConfigureAwait(false);
                    }
                }
                NewLine();
                try
                {
                    await RunMigrationsAsync(db, pretend: false, Flag("step")).ConfigureAwait(false);
                }
                catch (MigrationOrderException)
                {
                    return Failure;
                }
                return Success;
            }).ConfigureAwait(false);
            if (code == Success && Flag("seed"))
                code = await SeedAsync(this, Option("seeder") ?? "DatabaseSeeder").ConfigureAwait(false);
            return code;
        }
    }

    private sealed class RefreshCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            if (IsProhibited(this) || !FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            var step = int.TryParse(Option("step"), out var steps) && steps > 0 ? steps : 0;
            var code = step > 0
                ? await CallAsync("migrate:rollback", [new("--step", step.ToString(System.Globalization.CultureInfo.InvariantCulture)), new("--force", true)]).ConfigureAwait(false)
                : await CallAsync("migrate:reset", [new("--force", true)]).ConfigureAwait(false);
            if (code != Success)
                return code;
            code = await CallAsync("migrate", [new("--force", true)]).ConfigureAwait(false);
            if (code == Success && Flag("seed"))
                code = await SeedAsync(this, Option("seeder") ?? "DatabaseSeeder").ConfigureAwait(false);
            return code;
        }
    }

    private sealed class ResetCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (IsProhibited(this) || !FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            return await WithContextAsync(async db =>
            {
                var repository = new MigrationBatches(db);
                if (!await repository.ExistsAsync(CancellationToken).ConfigureAwait(false))
                {
                    Components.Warn("Migration table not found.");
                    return Success;
                }
                var ran = (await repository.RanAsync(CancellationToken).ConfigureAwait(false)).Select(static r => r.Migration).Reverse().ToList();
                return await RollbackAsync(db, ran, Flag("pretend")).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    private sealed class RollbackCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (IsProhibited(this) || !FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            return await WithContextAsync(async db =>
            {
                var repository = new MigrationBatches(db);
                var ran = await repository.ExistsAsync(CancellationToken).ConfigureAwait(false)
                    ? await repository.RanAsync(CancellationToken).ConfigureAwait(false)
                    : [];
                var step = int.TryParse(Option("step"), out var steps) ? steps : 0;
                var batch = int.TryParse(Option("batch"), out var number) ? number : 0;
                // Laravel's getMigrationsForRollback: the last N migrations, a given batch, or the last batch.
                List<string> migrations;
                if (step > 0)
                    migrations = [.. ran.Reverse().Take(step).Select(static r => r.Migration)];
                else if (batch > 0)
                    migrations = [.. ran.Where(r => r.Batch == batch).Reverse().Select(static r => r.Migration)];
                else
                    migrations = ran.Count == 0 ? [] : [.. ran.Where(r => r.Batch == ran.Max(static x => x.Batch)).Reverse().Select(static r => r.Migration)];
                return await RollbackAsync(db, migrations, Flag("pretend")).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    private sealed class StatusCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            return await WithContextAsync(async db =>
            {
                var repository = new MigrationBatches(db);
                if (!await repository.ExistsAsync(CancellationToken).ConfigureAwait(false))
                {
                    Components.Error("Migration table not found.");
                    return Failure;
                }
                var batches = (await repository.RanAsync(CancellationToken).ConfigureAwait(false)).ToDictionary(static r => r.Migration, static r => r.Batch, StringComparer.Ordinal);
                var pendingOnly = OptionGiven("pending");
                var rows = db.Database.GetMigrations()
                    .Select(m => (Name: m, Status: batches.TryGetValue(m, out var batch) ? $"[{batch}] <fg=green;options=bold>Ran</>" : "<fg=yellow;options=bold>Pending</>", Pending: !batches.ContainsKey(m)))
                    .Where(r => !pendingOnly || r.Pending)
                    .ToList();
                if (rows.Count > 0)
                {
                    NewLine();
                    Components.TwoColumnDetail("<fg=gray>Migration name</>", "<fg=gray>Batch / Status</>");
                    foreach (var (name, status, _) in rows)
                        Components.TwoColumnDetail(name, status);
                    NewLine();
                }
                else if (pendingOnly)
                {
                    Components.Info("No pending migrations");
                }
                else
                {
                    Components.Info("No migrations found");
                }
                // Laravel returns the --pending value as the exit code when migrations are pending (CI's
                // "migrate:status --pending=1" fails the build); a bare --pending exits with 0.
                if (pendingOnly && rows.Count > 0 && int.TryParse(Option("pending"), out var exit))
                    return exit;
                return Success;
            }).ConfigureAwait(false);
        }
    }

    private sealed class WipeCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (IsProhibited(this) || !FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            return await WithContextAsync(async db =>
            {
                if (!DatabaseWiper.Supports(db))
                {
                    Components.Error($"db:wipe drops tables on PostgreSQL and SQLite; {db.Database.ProviderName} is not supported.");
                    return Failure;
                }
                await DatabaseWiper.DropAllTablesAsync(db, CancellationToken).ConfigureAwait(false);
                Components.Info("Dropped all tables successfully.");
                return Success;
            }).ConfigureAwait(false);
        }
    }

    private sealed class SeedCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            if (!FrameworkCommands.ConfirmToProceed(this))
                return Task.FromResult(Failure);
            return SeedAsync(this, Argument("class") ?? Option("class") ?? "DatabaseSeeder");
        }
    }
}

// Thrown after the error is printed: the command exits with 1, --graceful or not, and nothing was migrated.
internal sealed class MigrationOrderException() : Exception("Pending migrations are older than the newest applied one.");

/// <summary>Switches for the database commands.</summary>
public static class DatabaseCommands
{
    private static volatile bool s_prohibited;

    /// <summary>
    /// Stops <c>db:wipe</c>, <c>migrate:fresh</c>, <c>migrate:refresh</c>, <c>migrate:reset</c> and
    /// <c>migrate:rollback</c> from running (Laravel's <c>DB::prohibitDestructiveCommands()</c>), for example in
    /// production: <c>DatabaseCommands.ProhibitDestructiveCommands(app.Environment.IsProduction())</c>. The flag is
    /// process-wide, as Laravel's is static: every service provider and host in the process shares it.
    /// </summary>
    public static void ProhibitDestructiveCommands(bool prohibit = true) => s_prohibited = prohibit;

    internal static bool DestructiveCommandsProhibited => s_prohibited;
}
