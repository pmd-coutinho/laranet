using System.Text.RegularExpressions;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Data.Cli;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using LaraNet.Tests.Cache;
using LaraNet.Tests.Console;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>A context with the recording's three migrations, on SQLite.</summary>
public sealed class M23MigrationsContext(DbContextOptions<M23MigrationsContext> options) : DbContext(options);

[DbContext(typeof(M23MigrationsContext))]
[Migration("20250101000000_create_flights_table")]
public sealed class M23CreateFlights : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("CREATE TABLE flights (id INTEGER PRIMARY KEY)");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE flights");
}

[DbContext(typeof(M23MigrationsContext))]
[Migration("20250102000000_create_airports_table")]
public sealed class M23CreateAirports : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("CREATE TABLE airports (id INTEGER PRIMARY KEY)");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE airports");
}

[DbContext(typeof(M23MigrationsContext))]
[Migration("20250103000000_create_gates_table")]
public sealed class M23CreateGates : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("CREATE TABLE gates (id INTEGER PRIMARY KEY)");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE gates");
}

/// <summary>
/// M23: the migration commands over EF Core migrations, diffed against Laravel's recorded output for the same three
/// migrations (Laravel's file names <c>2025_01_01_000000_x</c> are EF Core's ids <c>20250101000000_x</c>). Batches,
/// rollback of the last batch, <c>--step</c>, <c>--batch</c>, <c>--pending</c>, reset, fresh, wipe and the
/// prohibition of destructive commands. In the PostgreSQL collection with the M22 tests, which share the prohibition.
/// </summary>
[Collection("PostgresM1")]
public sealed class MigrationCommandsM23Tests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ServiceProvider _services = null!;
    private Artisan _artisan = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["env"] = "local" } }));
        services.AddDbContext<M23MigrationsContext>(o => o.UseSqlite(_connection));
        services.AddMigrationCommands<M23MigrationsContext>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        _services = services.BuildServiceProvider();
        _artisan = _services.GetRequiredService<Artisan>();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task<(int Code, string Output)> Run(params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 80);
        var code = await _artisan.RunAsync(args, output, new StringReader(""));
        return (code, Regex.Replace(output.Fetch(), @" \.+ \d+(\.\d+)?ms DONE", " DONE"));
    }

    // Laravel's migration file names as EF Core ids, keeping each line's width (the dots absorb the difference).
    private static string Ef(string laravel)
    {
        var lines = laravel.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = Regex.Match(lines[i], @"^  (\d{4})_(\d{2})_(\d{2})_(\d{6})_(\w+)( \.+ )(.*)$");
            if (match.Success)
            {
                var id = match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value + match.Groups[4].Value + "_" + match.Groups[5].Value;
                lines[i] = "  " + id + " " + new string('.', match.Groups[6].Value.Length - 2 + 3) + " " + match.Groups[7].Value;
            }
            else
            {
                lines[i] = Regex.Replace(lines[i], @"(\d{4})_(\d{2})_(\d{2})_(\d{6})_", "$1$2$3$4_");
            }
        }
        return string.Join('\n', lines);
    }

    private static (int Code, string Output) Laravel(string name)
    {
        var record = M23Recording.Section("migrations").Single(r => (string)r!["name"]! == name)!;
        return ((int)record["code"]!, Ef((string)record["output"]!));
    }

    private async Task Same(string name, params string[] args)
    {
        var expected = Laravel(name);
        var actual = await Run(args);
        Assert.True(expected.Output == actual.Output, $"{name}\nexpected:\n{expected.Output}\nactual:\n{actual.Output}");
        Assert.True(expected.Code == actual.Code, $"{name}: exit {actual.Code}, Laravel {expected.Code}");
    }

    [Fact]
    public async Task The_migration_commands_answer_as_Laravels()
    {
        await Same("statusWithoutTable", "migrate:status");
        await Same("install", "migrate:install");
        await Same("statusAllPending", "migrate:status");
        // Laravel's --pending exit code is the option's value: 1 for --pending=1, 0 for a bare --pending on the
        // command line (Laravel's recording passed true through Artisan::call, which casts to 1).
        Assert.Equal(Laravel("statusPendingFlag").Output, (await Run("migrate:status", "--pending")).Output);
        Assert.Equal(0, (await Run("migrate:status", "--pending")).Code);

        // Laravel's --path ran the first migration alone (batch 1); EF Core migrates to a target instead.
        await using (var scope = _services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<M23MigrationsContext>().GetService<IMigrator>().MigrateAsync("20250101000000_create_flights_table");
        await Same("migrateRest", "migrate", "--force");
        await Same("migrateNothing", "migrate", "--force");
        await Same("statusAllRan", "migrate:status");
        await Same("statusPendingNone", "migrate:status", "--pending");
        await Same("rollback", "migrate:rollback", "--force");
        await Same("statusAfterRollback", "migrate:status");
        await Same("statusPendingCode", "migrate:status", "--pending=1");
        await Same("migrateStep", "migrate", "--step", "--force");
        await Same("statusAfterStep", "migrate:status");
        await Same("rollbackStep", "migrate:rollback", "--step=2", "--force");
        await Same("rollbackBatch", "migrate:rollback", "--batch=1", "--force");
        await Same("rollbackNothing", "migrate:rollback", "--force");
        await Same("migrateAgain", "migrate", "--force");
        await Same("reset", "migrate:reset", "--force");
        await Same("resetNothing", "migrate:reset", "--force");
    }

    private async Task<List<string>> Tables()
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new List<string>();
        while (await reader.ReadAsync())
            tables.Add(reader.GetString(0));
        return tables;
    }

    [Fact]
    public async Task Fresh_drops_every_table_and_migrates_and_refresh_rolls_back_and_migrates()
    {
        Assert.Equal(0, (await Run("migrate", "--force")).Code);
        await using (var command = _connection.CreateCommand())
        {
            // A table no migration knows about: fresh drops it too, as Laravel's db:wipe does.
            command.CommandText = "CREATE TABLE stray (id INTEGER)";
            await command.ExecuteNonQueryAsync();
        }
        var (code, output) = await Run("migrate:fresh", "--force");
        Assert.Equal(0, code);
        Assert.Equal(
            "\n  Dropping all tables DONE\n\n   INFO  Preparing database.  \n\n  Creating migration table DONE\n\n   INFO  Running migrations.  \n\n"
            + "  20250101000000_create_flights_table DONE\n  20250102000000_create_airports_table DONE\n  20250103000000_create_gates_table DONE\n\n",
            output);
        Assert.DoesNotContain("stray", await Tables());
        Assert.Contains("gates", await Tables());

        (code, output) = await Run("migrate:refresh", "--step=1", "--force");
        Assert.Equal(0, code);
        Assert.Contains("Rolling back migrations.", output, StringComparison.Ordinal);
        Assert.Contains("20250103000000_create_gates_table DONE", output, StringComparison.Ordinal);
        Assert.Matches(@"20250103000000_create_gates_table \.+ \[2\] Ran", (await Run("migrate:status")).Output);

        (code, output) = await Run("db:wipe", "--force");
        Assert.Equal(0, code);
        Assert.Contains("Dropped all tables successfully.", output, StringComparison.Ordinal);
        Assert.Empty(await Tables());
    }

    [Fact]
    public async Task Pretend_prints_the_sql_without_running_it()
    {
        var (code, output) = await Run("migrate", "--pretend", "--force");
        Assert.Equal(0, code);
        Assert.Contains("CREATE TABLE flights", output, StringComparison.Ordinal);
        Assert.DoesNotContain("flights", await Tables());

        Assert.Equal(0, (await Run("migrate", "--force")).Code);
        (code, output) = await Run("migrate:rollback", "--pretend", "--force");
        Assert.Equal(0, code);
        Assert.Contains("DROP TABLE gates", output, StringComparison.Ordinal);
        Assert.Contains("gates", await Tables());
    }

    [Fact]
    public async Task Rolling_back_a_batch_that_is_not_the_newest_is_refused()
    {
        Assert.Equal(0, (await Run("migrate", "--step", "--force")).Code);
        var (code, output) = await Run("migrate:rollback", "--batch=1", "--force");
        Assert.Equal(1, code);
        Assert.Contains("EF Core migrations are reverted newest first", output, StringComparison.Ordinal);
        Assert.Contains("flights", await Tables());
    }

    [Fact]
    public async Task Destructive_commands_can_be_prohibited()
    {
        Assert.Equal(0, (await Run("migrate", "--force")).Code);
        DatabaseCommands.ProhibitDestructiveCommands(true);
        try
        {
            foreach (var command in new[] { "migrate:fresh", "migrate:refresh", "migrate:reset", "migrate:rollback", "db:wipe" })
            {
                var (code, output) = await Run(command, "--force");
                Assert.Equal(1, code);
                Assert.Equal("\n   WARN  This command is prohibited from running in this environment.  \n\n", output);
            }
            // Migrating forward is not destructive.
            Assert.Equal(0, (await Run("migrate", "--force")).Code);
        }
        finally
        {
            DatabaseCommands.ProhibitDestructiveCommands(false);
        }
        Assert.Contains("gates", await Tables());
    }

    [Fact]
    public async Task On_PostgreSQL_status_needs_the_migration_table_and_fresh_drops_only_the_current_schema()
    {
        await using var schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["env"] = "local" } }));
        services.AddDbContext<ConsoleM22DbContext>(o => o.UseNpgsql(schema.ConnectionString));
        services.AddMigrationCommands<ConsoleM22DbContext>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        await using var provider = services.BuildServiceProvider();
        var artisan = provider.GetRequiredService<Artisan>();

        async Task<(int Code, string Output)> Pg(params string[] args)
        {
            var output = ConsoleOutput.Buffered(width: 80);
            var code = await artisan.RunAsync(args, output, new StringReader(""));
            return (code, Regex.Replace(output.Fetch(), @" \.+ \d+(\.\d+)?ms DONE", " DONE"));
        }

        Assert.Equal((1, "\n   ERROR  Migration table not found.  \n\n"), await Pg("migrate:status"));
        Assert.Equal(0, (await Pg("migrate", "--force")).Code);
        Assert.Matches(@"20250102000000_CreateAirports \.+ \[1\] Ran", (await Pg("migrate:status")).Output);
        var (code, output) = await Pg("migrate:fresh", "--force");
        Assert.Equal(0, code);
        Assert.StartsWith("\n  Dropping all tables DONE\n", output, StringComparison.Ordinal);
        Assert.Matches(@"20250102000000_CreateAirports \.+ \[1\] Ran", (await Pg("migrate:status")).Output);
    }
}
