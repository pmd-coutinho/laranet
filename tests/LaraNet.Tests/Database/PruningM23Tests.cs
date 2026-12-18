using System.Text.Json.Nodes;
using LaraNet.Core.Cli;
using LaraNet.Core.Events;
using LaraNet.Data.Eloquent;
using LaraNet.Data.Events;
using LaraNet.Data.Queue;
using LaraNet.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Database;

public sealed class PrunablePost : IPrunable<PrunablePost>
{
    public int Id { get; set; }

    public static IQueryable<PrunablePost> Prunable(IQueryable<PrunablePost> query) => query.Where(static p => p.Id <= 5);

    public ValueTask PruningAsync(CancellationToken ct)
    {
        PruningM23Tests.Pruning.Add(Id);
        return default;
    }
}

public sealed class MassPrunablePost : IMassPrunable<MassPrunablePost>
{
    public int Id { get; set; }

    public static IQueryable<MassPrunablePost> Prunable(IQueryable<MassPrunablePost> query) => query.Where(static p => p.Id <= 5);

    public static int? PrunableChunkSize => 2;
}

public sealed class EmptyPrunable : IPrunable<EmptyPrunable>
{
    public int Id { get; set; }

    public static IQueryable<EmptyPrunable> Prunable(IQueryable<EmptyPrunable> query) => query.Where(static p => p.Id < 0);
}

/// <summary>A prunable model that soft deletes: pruning force deletes it, trashed rows included.</summary>
public sealed class PrunableSoftPost : IPrunable<PrunableSoftPost>, ISoftDeletes
{
    public int Id { get; set; }
    public DateTime? DeletedAt { get; set; }

    public static IQueryable<PrunableSoftPost> Prunable(IQueryable<PrunableSoftPost> query) => query.Where(static p => p.Id <= 2);
}

public sealed class M23PruneContext(DbContextOptions<M23PruneContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PrunablePost>().ToTable("prunable_posts").Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.Entity<MassPrunablePost>().ToTable("mass_prunable_posts").Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.Entity<EmptyPrunable>().ToTable("empty_prunables").Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.Entity<PrunableSoftPost>().ToTable("prunable_soft_posts").Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.UseSoftDeletes();
    }
}

/// <summary>
/// M23: <c>model:prune</c> diffed against Laravel's recorded output and remaining rows: pretend, prune, a chunk size,
/// a mass-prunable model's own chunk size and a model that is not prunable; the pruning events and soft deletes.
/// </summary>
[Collection(nameof(PruningM23Tests))]
public sealed class PruningM23Tests : IAsyncLifetime
{
    internal static readonly List<int> Pruning = [];

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly List<object> _events = [];
    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEvents(events =>
        {
            events.Listen<ModelPruningStarting>(e => _events.Add(e));
            events.Listen<ModelsPruned>(e => _events.Add(e));
            events.Listen<ModelPruningFinished>(e => _events.Add(e));
        });
        services.AddSingleton<ModelEventsInterceptor>();
        services.AddDbContext<M23PruneContext>((sp, o) => o.UseSqlite(_connection).AddLaraNetInterceptors(sp));
        services.AddPrunable<M23PruneContext, PrunablePost>();
        services.AddMassPrunable<M23PruneContext, MassPrunablePost>();
        services.AddPrunable<M23PruneContext, EmptyPrunable>();
        services.AddPrunable<M23PruneContext, PrunableSoftPost>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<M23PruneContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task Seed()
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM prunable_posts; DELETE FROM mass_prunable_posts; DELETE FROM prunable_soft_posts;"
            + string.Concat(Enumerable.Range(1, 8).Select(static i => $"INSERT INTO prunable_posts (Id) VALUES ({i}); INSERT INTO mass_prunable_posts (Id) VALUES ({i});"));
        await command.ExecuteNonQueryAsync();
        Pruning.Clear();
        _events.Clear();
    }

    private async Task<List<long>> Ids(string table)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT Id FROM {table} ORDER BY Id";
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    private async Task<(int Code, string Output)> Run(params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 80);
        var code = await _services.GetRequiredService<Artisan>().RunAsync(args, output, new StringReader(""));
        return (code, output.Fetch());
    }

    private static string[] Arguments(JsonObject arguments)
    {
        var args = new List<string> { "model:prune" };
        foreach (var (key, value) in arguments)
        {
            if (value is JsonArray list)
                args.AddRange(list.Select(m => key + "=" + (string)m!));
            else if (value is JsonValue flag && flag.GetValueKind() == System.Text.Json.JsonValueKind.True)
                args.Add(key);
            else
                args.Add(key + "=" + value!.ToJsonString());
        }
        return [.. args];
    }

    [Fact]
    public async Task Model_prune_answers_as_Laravels()
    {
        foreach (var record in M23Recording.Section("prune"))
        {
            await Seed();
            var name = (string)record!["name"]!;
            var (code, output) = await Run(Arguments(record["arguments"]!.AsObject()));
            Assert.True((string)record["output"]! == output, $"{name}\nexpected:\n{record["output"]}\nactual:\n{output}");
            Assert.Equal((int)record["code"]!, code);
            Assert.Equal(record["remaining"]!.AsArray().Select(static n => (long)n!), await Ids("prunable_posts"));
            Assert.Equal(record["massRemaining"]!.AsArray().Select(static n => (long)n!), await Ids("mass_prunable_posts"));
            if (name == "prune")
            {
                Assert.Equal([1, 2, 3, 4, 5], Pruning);
                Assert.Equal(["PrunablePost", "MassPrunablePost", "EmptyPrunable"], Assert.IsType<ModelPruningStarting>(_events[0]).Models);
                Assert.Equal([new ModelsPruned("PrunablePost", 5), new ModelsPruned("MassPrunablePost", 2), new ModelsPruned("MassPrunablePost", 4), new ModelsPruned("MassPrunablePost", 5)],
                    _events.OfType<ModelsPruned>());
                Assert.IsType<ModelPruningFinished>(_events[^1]);
            }
        }
    }

    [Fact]
    public async Task Without_model_every_registered_model_but_except_is_pruned_by_full_name()
    {
        await Seed();
        var (code, output) = await Run("model:prune", "--except=MassPrunablePost", "--except=PrunableSoftPost");
        Assert.Equal(0, code);
        Assert.Contains($"Pruning [{typeof(PrunablePost).FullName}] records.", output, StringComparison.Ordinal);
        Assert.Contains($"No prunable [{typeof(EmptyPrunable).FullName}] records found.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MassPrunablePost", output, StringComparison.Ordinal);
        Assert.Equal([6L, 7L, 8L], await Ids("prunable_posts"));
        Assert.Equal(8, (await Ids("mass_prunable_posts")).Count);

        (code, output) = await Run("model:prune", "--model=PrunablePost", "--except=EmptyPrunable");
        Assert.Equal(1, code);
        Assert.Contains("The --models and --except options cannot be combined.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Soft_deleted_models_are_pruned_and_force_deleted()
    {
        await Seed();
        await using (var scope = _services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<M23PruneContext>();
            db.AddRange(new PrunableSoftPost { Id = 1 }, new PrunableSoftPost { Id = 2 }, new PrunableSoftPost { Id = 3 });
            await db.SaveChangesAsync();
            db.Remove(await db.Set<PrunableSoftPost>().SingleAsync(p => p.Id == 1));
            await db.SaveChangesAsync();
        }
        Assert.Equal([1L, 2L, 3L], await Ids("prunable_soft_posts"));
        var (code, output) = await Run("model:prune", "--model=PrunableSoftPost", "--pretend");
        Assert.Equal(0, code);
        Assert.Contains("2 [PrunableSoftPost] records will be pruned.", output, StringComparison.Ordinal);
        (code, _) = await Run("model:prune", "--model=PrunableSoftPost");
        Assert.Equal(0, code);
        Assert.Equal([3L], await Ids("prunable_soft_posts"));
    }

    [Fact]
    public void Model_prune_is_schedulable()
    {
        // Laravel's $schedule->command('model:prune', ['--model' => [...]])->daily().
        var schedule = new Schedule(_services);
        var pruning = schedule.Command("model:prune", [new("--model", new[] { "PrunablePost", "MassPrunablePost" })]).Daily();
        Assert.Equal("0 0 * * *", pruning.Expression);
        Assert.Equal("artisan model:prune --model='PrunablePost' --model='MassPrunablePost'", pruning.Command);
    }
}
