using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Data;
using LaraNet.Data.Events;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// dotnet run -c Release -- --filter '*Hydration*'
BenchmarkSwitcher.FromAssembly(typeof(HydrationBenchmarks).Assembly).Run(args, ManualConfig.Create(DefaultConfig.Instance).AddJob(Job.ShortRun));

public sealed class Row
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
}

public sealed class RowContext(DbContextOptions<RowContext> options) : DbContext(options)
{
    public DbSet<Row> Rows => Set<Row>();
}

/// <summary>Materializes 1,000 rows (AsNoTracking would skip the interceptor path's entity creation, so tracking is off only for identity resolution cost).</summary>
[MemoryDiagnoser]
public class HydrationBenchmarks
{
    private const int RowCount = 1000;

    /// <summary>How many rows each query returns: the per-query cost shows at 1, the per-row cost at 1000.</summary>
    [Params(1, 1000)]
    public int Take { get; set; }
    private SqliteConnection _connection = null!;
    private ServiceProvider _plain = null!;
    private ServiceProvider _observed = null!;
    private ServiceProvider _listening = null!;
    private ServiceProvider _noop = null!;
    private ServiceProvider _always = null!;
    private IDisposable? _subscription;
    public static int Hydrated;

    [GlobalSetup]
    public void Setup()
    {
        _connection = new SqliteConnection("Data Source=hydration;Mode=Memory;Cache=Shared");
        _connection.Open();
        using (var seed = new RowContext(new DbContextOptionsBuilder<RowContext>().UseSqlite(_connection).Options))
        {
            seed.Database.EnsureCreated();
            for (var i = 0; i < RowCount; i++)
                seed.Rows.Add(new Row { Title = "row " + i });
            seed.SaveChanges();
        }
        _plain = Build(observe: false, listen: false);
        _observed = Build(observe: true, listen: false);
        _listening = Build(observe: true, listen: true);
        {
            var always = new ServiceCollection();
            var dispatcher = new EventDispatcher();
            always.AddSingleton(dispatcher);
            always.AddSingleton<IEventDispatcher>(dispatcher);
            always.AddDbContext<RowContext>((sp, o) => o.UseSqlite(_connection).AddLaraNetObservability(sp, alwaysTrackHydration: true));
            _always = always.BuildServiceProvider();
        }
        var services = new ServiceCollection();
        var noop = new NoopInterceptor();
        services.AddDbContext<RowContext>(o => o.UseSqlite(_connection).AddInterceptors(noop));
        _noop = services.BuildServiceProvider();
    }

    private sealed class NoopInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.IMaterializationInterceptor
    {
        public object InitializedInstance(Microsoft.EntityFrameworkCore.Diagnostics.MaterializationInterceptionData materializationData, object entity) => entity;
    }

    private ServiceProvider Build(bool observe, bool listen)
    {
        var services = new ServiceCollection();
        var events = new EventDispatcher();
        services.AddSingleton(events);
        services.AddSingleton<IEventDispatcher>(events);
        services.AddDbContext<RowContext>((sp, o) =>
        {
            o.UseSqlite(_connection);
            if (observe)
                o.AddLaraNetObservability(sp);
        });
        if (listen)
            _subscription = events.Subscribe<ModelHydrated>(_ => Interlocked.Increment(ref Hydrated));
        return services.BuildServiceProvider();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _subscription?.Dispose();
        _plain.Dispose();
        _observed.Dispose();
        _listening.Dispose();
        _noop.Dispose();
        _always.Dispose();
        _connection.Dispose();
    }

    private static int Read(ServiceProvider provider, int take)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RowContext>();
        return db.Rows.AsNoTracking().Take(take).ToList().Count;
    }

    [Benchmark(Baseline = true, Description = "Hydration: no observability")]
    public int NoInterceptor() => Read(_plain, Take);

    [Benchmark(Description = "Hydration: observability, no listener")]
    public int InterceptorNoListener() => Read(_observed, Take);

    [Benchmark(Description = "Hydration: alwaysTrackHydration, no listener")]
    public int AlwaysTrackNoListener() => Read(_always, Take);

    [Benchmark(Description = "Hydration: empty materialization interceptor only")]
    public int EmptyInterceptor() => Read(_noop, Take);

    [Benchmark(Description = "Hydration: observability, ModelHydrated listener")]
    public int InterceptorWithListener() => Read(_listening, Take);
}
