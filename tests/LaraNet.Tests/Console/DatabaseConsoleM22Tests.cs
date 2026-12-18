using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Data.Cli;
using LaraNet.Data.Seeding;
using LaraNet.Tests.Cache;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>A context with two hand-written migrations, for the migration commands.</summary>
public sealed class ConsoleM22DbContext(DbContextOptions<ConsoleM22DbContext> options) : DbContext(options)
{
    public DbSet<ConsoleM22Flight> Flights => Set<ConsoleM22Flight>();
}

public sealed class ConsoleM22Flight
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

[DbContext(typeof(ConsoleM22DbContext))]
[Migration("20250101000000_CreateFlights")]
public sealed class ConsoleM22CreateFlights : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("CREATE TABLE \"Flights\" (\"Id\" bigserial PRIMARY KEY, \"Name\" text NOT NULL)");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE \"Flights\"");
}

[DbContext(typeof(ConsoleM22DbContext))]
[Migration("20250102000000_CreateAirports")]
public sealed class ConsoleM22CreateAirports : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("CREATE TABLE airports (id bigserial PRIMARY KEY)");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP TABLE airports");
}

public sealed class DatabaseSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        Db<ConsoleM22DbContext>().Flights.Add(new ConsoleM22Flight { Name = "LN-1" });
        await Db<ConsoleM22DbContext>().SaveChangesAsync(ct);
    }
}

public sealed class FlightSeeder : Seeder
{
    public override async Task RunAsync(CancellationToken ct)
    {
        Db<ConsoleM22DbContext>().Flights.Add(new ConsoleM22Flight { Name = "LN-2" });
        await Db<ConsoleM22DbContext>().SaveChangesAsync(ct);
    }
}

/// <summary>M22: <c>migrate</c>, <c>migrate:status</c>, <c>migrate:rollback</c>, <c>migrate:fresh</c> and <c>db:seed</c> on PostgreSQL.</summary>
[Collection("PostgresM1")]
public sealed class DatabaseConsoleM22Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private ServiceProvider _services = null!;
    private Artisan _artisan = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        _services = Build("local");
        _artisan = _services.GetRequiredService<Artisan>();
    }

    private ServiceProvider Build(string environment)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["env"] = environment } }));
        services.AddDbContext<ConsoleM22DbContext>(o => o.UseNpgsql(_schema.ConnectionString));
        services.AddMigrationCommands<ConsoleM22DbContext>();
        services.AddSeeder<DatabaseSeeder>();
        services.AddSeeder<FlightSeeder>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        return services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private async Task<(int Code, string Output)> Run(params string[] args) => await Run(_artisan, "", args);

    private static async Task<(int Code, string Output)> Run(Artisan artisan, string input, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 80);
        var code = await artisan.RunAsync(args, output, new StringReader(input));
        return (code, System.Text.RegularExpressions.Regex.Replace(output.Fetch(), @" \.+ \d+(\.\d+)?ms DONE", " DONE"));
    }

    private async Task<List<string>> FlightsAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ConsoleM22DbContext>().Flights.OrderBy(static f => f.Id).Select(static f => f.Name).ToListAsync();
    }

    [Fact]
    public async Task Migrate_status_rollback_fresh_and_seed()
    {
        // M23: as Laravel's, status needs the migration table.
        var (code, output) = await Run("migrate:status");
        Assert.Equal(1, code);
        Assert.Equal("\n   ERROR  Migration table not found.  \n\n", output);
        Assert.Equal(0, (await Run("migrate:install")).Code);
        (code, output) = await Run("migrate:status");
        Assert.Equal(0, code);
        Assert.Matches(@"20250101000000_CreateFlights \.+ Pending", output);

        (code, output) = await Run("migrate");
        Assert.Equal(0, code);
        Assert.Equal("\n   INFO  Running migrations.  \n\n  20250101000000_CreateFlights DONE\n  20250102000000_CreateAirports DONE\n\n", output);

        (code, output) = await Run("migrate");
        Assert.Equal("\n   INFO  Nothing to migrate.  \n\n", output);

        (code, output) = await Run("migrate:status");
        Assert.Matches(@"20250102000000_CreateAirports \.+ \[1\] Ran", output);
        Assert.Equal("\n   INFO  No pending migrations.  \n\n", (await Run("migrate:status", "--pending")).Output);

        // M23: as Laravel's, rollback reverts the last batch (both migrations ran in batch 1).
        (code, output) = await Run("migrate:rollback");
        Assert.Equal(0, code);
        Assert.Equal("\n   INFO  Rolling back migrations.  \n\n  20250102000000_CreateAirports DONE\n  20250101000000_CreateFlights DONE\n\n", output);
        Assert.Matches(@"20250101000000_CreateFlights \.+ Pending", (await Run("migrate:status")).Output);

        (code, output) = await Run("migrate", "--seed");
        Assert.Equal(0, code);
        Assert.Contains("Seeding database.", output, StringComparison.Ordinal);
        Assert.Equal(["LN-1"], await FlightsAsync());

        Assert.Equal(0, (await Run("db:seed", "FlightSeeder")).Code);
        Assert.Equal(0, (await Run("db:seed", "--class=FlightSeeder")).Code);
        Assert.Equal(["LN-1", "LN-2", "LN-2"], await FlightsAsync());
        (code, output) = await Run("db:seed", "NopeSeeder");
        Assert.Equal(1, code);
        Assert.Contains("Target class [NopeSeeder] does not exist.", output, StringComparison.Ordinal);

        (code, output) = await Run("migrate:fresh", "--seed", "--seeder=FlightSeeder");
        Assert.Equal(0, code);
        // M23: fresh drops every table of the schema, as Laravel's db:wipe does.
        Assert.StartsWith("\n  Dropping all tables DONE\n\n   INFO  Preparing database.", output, StringComparison.Ordinal);
        Assert.Equal(["LN-2"], await FlightsAsync());

        (code, output) = await Run("migrate:rollback", "--step=2");
        Assert.Equal(0, code);
        Assert.Contains("20250101000000_CreateFlights DONE", output, StringComparison.Ordinal);
        Assert.Equal("\n   INFO  Nothing to rollback.  \n\n", (await Run("migrate:rollback")).Output);
    }

    [Fact]
    public async Task Production_asks_for_confirmation_unless_forced()
    {
        await using var production = Build("production");
        var artisan = production.GetRequiredService<Artisan>();

        var (code, output) = await Run(artisan, "no\n", "migrate");
        Assert.Equal(1, code);
        Assert.Contains("APPLICATION IN PRODUCTION.", output, StringComparison.Ordinal);
        Assert.Contains("Command cancelled.", output, StringComparison.Ordinal);

        (code, output) = await Run(artisan, "", "migrate", "--force");
        Assert.Equal(0, code);
        Assert.Contains("Running migrations.", output, StringComparison.Ordinal);
    }
}
