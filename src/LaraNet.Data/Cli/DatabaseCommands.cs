using LaraNet.Core.Cli;
using LaraNet.Data.Seeding;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Cli;

/// <summary>A seeder <c>db:seed</c> can run, by class name (registered with <c>AddSeeder</c>).</summary>
public sealed record SeederRegistration(string Name, Func<IServiceProvider, CancellationToken, Task> Run);

/// <summary>
/// M22: <c>migrate</c>, <c>migrate:fresh</c>, <c>migrate:rollback</c>, <c>migrate:status</c> and <c>db:seed</c> on the
/// console. LaraNet's migrations are EF Core migrations of one <c>DbContext</c>: the commands drive EF's migrator,
/// and report as Laravel's do.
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
            "migrate {--force : Force the operation to run when in production} {--seed : Indicates if the seed task should be re-run} {--seeder= : The class name of the root seeder} {--step : Force the migrations to be run so they can be rolled back individually}",
            static _ => new MigrateCommand(Context), "Run the database migrations"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:fresh {--force : Force the operation to run when in production} {--seed : Indicates if the seed task should be re-run} {--seeder= : The class name of the root seeder}",
            static _ => new FreshCommand(Context), "Drop all tables and re-run all migrations"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:rollback {--force : Force the operation to run when in production} {--step= : The number of migrations to be reverted}",
            static _ => new RollbackCommand(Context), "Rollback the last database migration"));
        services.AddSingleton(CommandDescriptor.Parse(
            "migrate:status {--pending : Only list pending migrations}",
            static _ => new StatusCommand(Context), "Show the status of each migration"));
        services.AddSingleton(DbSeedDescriptor());
        return services;
    }

    /// <summary>Lets <c>db:seed</c> run <typeparamref name="TSeeder"/> by its class name (<c>DatabaseSeeder</c> is the default).</summary>
    public static IServiceCollection AddSeeder<TSeeder>(this IServiceCollection services) where TSeeder : Seeder, new()
    {
        ArgumentNullException.ThrowIfNull(services);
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
        command.Components.Info("Seeding database.");
        await command.Components.TaskAsync(seeder.Name, async () =>
        {
            await seeder.Run(command.Services, command.CancellationToken).ConfigureAwait(false);
            return TaskResult.Success;
        }).ConfigureAwait(false);
        command.NewLine();
        return Command.Success;
    }

    private abstract class DatabaseCommand(Func<IServiceProvider, DbContext>? context) : Command
    {
        protected async Task<int> WithContextAsync(Func<DbContext, Task<int>> work)
        {
            await using var scope = Services.CreateAsyncScope();
            return await work(context!(scope.ServiceProvider)).ConfigureAwait(false);
        }

        protected async Task<bool> RunMigrationsAsync(DbContext db, bool reportNothing = true)
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(CancellationToken).ConfigureAwait(false)).ToList();
            if (pending.Count == 0)
            {
                if (reportNothing)
                    Components.Info("Nothing to migrate.");
                return false;
            }
            Components.Info("Running migrations.");
            var migrator = db.GetService<IMigrator>();
            foreach (var migration in pending)
            {
                await Components.TaskAsync(migration, async () =>
                {
                    await migrator.MigrateAsync(migration, CancellationToken).ConfigureAwait(false);
                    return TaskResult.Success;
                }).ConfigureAwait(false);
            }
            NewLine();
            return true;
        }
    }

    private sealed class MigrateCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (!FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            var code = await WithContextAsync(async db =>
            {
                await RunMigrationsAsync(db).ConfigureAwait(false);
                return Success;
            }).ConfigureAwait(false);
            if (code == Success && Flag("seed"))
                code = await SeedAsync(this, Option("seeder") ?? "DatabaseSeeder").ConfigureAwait(false);
            return code;
        }
    }

    private sealed class FreshCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (!FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            var code = await WithContextAsync(async db =>
            {
                // EF has no "drop every table" operation: migrating down to before the first migration drops what the
                // migrations created (Laravel drops every table, migrated or not).
                // Laravel says "Dropping all tables"; EF migrates down to the empty database instead, so the label says that.
                await Components.TaskAsync("Rolling back all migrations", async () =>
                {
                    await db.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, CancellationToken).ConfigureAwait(false);
                    return TaskResult.Success;
                }).ConfigureAwait(false);
                NewLine();
                await RunMigrationsAsync(db).ConfigureAwait(false);
                return Success;
            }).ConfigureAwait(false);
            if (code == Success && Flag("seed"))
                code = await SeedAsync(this, Option("seeder") ?? "DatabaseSeeder").ConfigureAwait(false);
            return code;
        }
    }

    private sealed class RollbackCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            if (!FrameworkCommands.ConfirmToProceed(this))
                return Failure;
            return await WithContextAsync(async db =>
            {
                var applied = (await db.Database.GetAppliedMigrationsAsync(CancellationToken).ConfigureAwait(false)).ToList();
                if (applied.Count == 0)
                {
                    Components.Info("Nothing to rollback.");
                    return Success;
                }
                // EF migrations have no batches: without --step one migration is rolled back.
                var steps = int.TryParse(Option("step"), out var n) && n > 0 ? n : 1;
                Components.Info("Rolling back migrations.");
                var migrator = db.GetService<IMigrator>();
                for (var i = 0; i < steps && applied.Count > 0; i++)
                {
                    var migration = applied[^1];
                    applied.RemoveAt(applied.Count - 1);
                    var target = applied.Count == 0 ? Migration.InitialDatabase : applied[^1];
                    await Components.TaskAsync(migration, async () =>
                    {
                        await migrator.MigrateAsync(target, CancellationToken).ConfigureAwait(false);
                        return TaskResult.Success;
                    }).ConfigureAwait(false);
                }
                NewLine();
                return Success;
            }).ConfigureAwait(false);
        }
    }

    private sealed class StatusCommand(Func<IServiceProvider, DbContext> context) : DatabaseCommand(context)
    {
        public override async Task<int> HandleAsync()
        {
            return await WithContextAsync(async db =>
            {
                var all = db.Database.GetMigrations().ToList();
                if (all.Count == 0)
                {
                    Components.Info("No migrations found.");
                    return Success;
                }
                var applied = (await db.Database.GetAppliedMigrationsAsync(CancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
                var rows = all.Where(m => !Flag("pending") || !applied.Contains(m)).ToList();
                if (rows.Count == 0)
                {
                    Components.Info("No pending migrations.");
                    return Success;
                }
                NewLine();
                Components.TwoColumnDetail("<fg=gray>Migration name</>", "<fg=gray>Status</>");
                foreach (var migration in rows)
                    Components.TwoColumnDetail(migration, applied.Contains(migration) ? "<fg=green;options=bold>Ran</>" : "<fg=yellow;options=bold>Pending</>");
                NewLine();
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
