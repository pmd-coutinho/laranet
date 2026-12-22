using LaraNet.Core.Configuration;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Data;
using LaraNet.Data.Diagnostics;
using LaraNet.Data.Events;
using LaraNet.Pulse;
using LaraNet.Telescope;
using LaraNet.Telescope.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using PulseService = LaraNet.Pulse.Pulse;
using TelescopeService = LaraNet.Telescope.Telescope;

namespace LaraNet.Tests.Database;

/// <summary>
/// The documented pattern <c>AddDbContext&lt;T&gt;((sp, o) =&gt; o.UseX(cs).AddLaraNetObservability(sp))</c> builds the options
/// in every scope. A new interceptor instance per scope made EF Core build a new internal service provider per request and
/// throw <c>ManyServiceProvidersCreatedWarning</c> after 20, failing every later query.
/// </summary>
[Collection("PostgresM1")]
public sealed class ObservabilityScopedContextTests
{
    private const int Scopes = 60;

    public sealed class ObservedItem
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
    }

    private sealed class ObservedDbContext(DbContextOptions<ObservedDbContext> options) : DbContext(options)
    {
        public DbSet<ObservedItem> Items => Set<ObservedItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ObservedItem>().ToTable("observed_items");
    }

    [Fact]
    public async Task Scoped_sqlite_context_with_observability_survives_many_scopes_and_Telescope_and_Pulse_still_record_queries()
    {
        var appDb = Path.Combine(Path.GetTempPath(), $"laranet_obs_app_{Guid.NewGuid():N}.db");
        var telescopeDb = Path.Combine(Path.GetTempPath(), $"laranet_obs_telescope_{Guid.NewGuid():N}.db");
        var pulseDb = Path.Combine(Path.GetTempPath(), $"laranet_obs_pulse_{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddTelescope(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ => new SqliteConnection($"Data Source={telescopeDb}");
            });
            services.AddPulse(o =>
            {
                o.Enabled = true;
                o.ConnectionFactory = _ =>
                {
                    var c = new SqliteConnection($"Data Source={pulseDb}");
                    c.Open();
                    return c;
                };
                o.Recorders.SlowQueries.ThresholdMs = 0;
            });
            // The documented scoped pattern (docs/guide/telescope.md, docs/guide/pulse.md).
            services.AddDbContext<ObservedDbContext>((sp, db) => db.UseSqlite($"Data Source={appDb}").AddLaraNetObservability(sp));

            await using var sp = services.BuildServiceProvider();
            var telescope = sp.GetRequiredService<TelescopeService>();
            var pulse = sp.GetRequiredService<PulseService>();
            var repo = sp.GetRequiredService<IEntriesRepository>();
            await repo.EnsureSchemaAsync();
            var events = sp.GetRequiredService<EventDispatcher>();
            var queries = 0;
            var hydrated = 0;
            using var queryListener = events.Subscribe<QueryExecuted>(_ => Interlocked.Increment(ref queries));
            using var hydrationListener = events.Subscribe<ModelHydrated>(_ => Interlocked.Increment(ref hydrated));

            await using (var scope = sp.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ObservedDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.Items.Add(new ObservedItem { Title = "first" });
                await db.SaveChangesAsync();
            }

            var before = Volatile.Read(ref queries);
            for (var i = 0; i < Scopes; i++)
            {
                await using var scope = sp.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ObservedDbContext>();
                var items = await db.Items.Where(x => x.Title == "first").ToListAsync();
                Assert.Single(items);
            }

            Assert.True(Volatile.Read(ref queries) - before >= Scopes, $"Expected a QueryExecuted per scope, got {queries - before}.");
            Assert.True(Volatile.Read(ref hydrated) >= Scopes, $"Expected a ModelHydrated per scope, got {hydrated}.");

            await telescope.FlushAsync();
            var recorded = await repo.GetAsync(EntryType.Query, new EntryQueryOptions { Limit = 200 });
            Assert.Contains(recorded, e => e.Content["sql"]?.ToString().Contains("observed_items", StringComparison.Ordinal) == true);

            await pulse.FlushAsync();
            var slowQueries = await pulse.Storage.AggregateAsync("slow_query", ["count"], PulsePeriod.OneHour);
            Assert.Contains(slowQueries, row => row.Key.Contains("observed_items", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { appDb, telescopeDb, pulseDb })
                try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task Scoped_postgres_context_with_observability_survives_many_scopes()
    {
        var cs = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";
        var services = new ServiceCollection();
        services.AddEvents();
        services.AddDbContext<ObservedDbContext>((sp, db) => db.UseNpgsql(cs).AddLaraNetObservability(sp));

        await using var sp = services.BuildServiceProvider();
        var events = sp.GetRequiredService<EventDispatcher>();
        var queries = 0;
        using var listener = events.Subscribe<QueryExecuted>(_ => Interlocked.Increment(ref queries));

        for (var i = 0; i < Scopes; i++)
        {
            await using var scope = sp.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ObservedDbContext>();
            var one = await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").ToListAsync();
            Assert.Equal([1], one);
        }

        Assert.True(Volatile.Read(ref queries) >= Scopes, $"Expected a QueryExecuted per scope, got {queries}.");
    }

    [Fact]
    public async Task Many_applications_in_one_process_share_one_internal_provider_and_each_gets_its_own_events()
    {
        // A test suite builds one application per test; each has its own dispatcher.
        for (var i = 0; i < 30; i++)
        {
            var services = new ServiceCollection();
            services.AddEvents();
            services.AddDbContext<ObservedDbContext>((sp, db) => db.UseSqlite("Data Source=:memory:").AddLaraNetObservability(sp));
            await using var sp = services.BuildServiceProvider();
            var hydrated = 0;
            using var listener = sp.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => hydrated++);

            await using var scope = sp.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ObservedDbContext>();
            await db.Database.OpenConnectionAsync();
            await db.Database.EnsureCreatedAsync();
            db.Items.Add(new ObservedItem { Title = $"app {i}" });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var items = await db.Items.ToListAsync();
            Assert.Equal($"app {i}", Assert.Single(items).Title);
            Assert.Equal(1, hydrated);
        }
    }

    [Fact]
    public void Same_dispatcher_and_connection_reuse_interceptors_while_other_providers_and_names_get_their_own()
    {
        static (QueryEventsInterceptor Query, ModelHydrationInterceptor Hydration) Attach(IServiceProvider sp, string? name)
        {
            // alwaysTrackHydration: without a ModelHydrated listener the hydration interceptor is not attached (ModelHydrationGateTests).
            var builder = new DbContextOptionsBuilder().AddLaraNetObservability(sp, name, alwaysTrackHydration: true);
            var interceptors = builder.Options.FindExtension<CoreOptionsExtension>()!.Interceptors!;
            return (interceptors.OfType<QueryEventsInterceptor>().Single(), interceptors.OfType<ModelHydrationInterceptor>().Single());
        }

        using var first = new ServiceCollection().AddEvents().BuildServiceProvider();
        using var second = new ServiceCollection().AddEvents().BuildServiceProvider();

        var a = Attach(first, null);
        var b = Attach(first, null);
        Assert.Same(a.Query, b.Query);
        Assert.Same(a.Hydration, b.Hydration);

        var named = Attach(first, "reporting");
        Assert.NotSame(a.Query, named.Query);
        Assert.Same(named.Query, Attach(first, "reporting").Query);
        // EF Core keys its internal provider on the materialization interceptor, so every application shares one.
        Assert.Same(a.Hydration, named.Hydration);

        var other = Attach(second, null);
        Assert.NotSame(a.Query, other.Query);
        Assert.Same(a.Hydration, other.Hydration);

        // Without a dispatcher nothing is attached.
        using var bare = new ServiceCollection().BuildServiceProvider();
        var bareBuilder = new DbContextOptionsBuilder().AddLaraNetObservability(bare);
        Assert.Empty(bareBuilder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors ?? []);
    }
}
