using LaraNet.Core.Configuration;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Data;
using LaraNet.Data.Diagnostics;
using LaraNet.Data.Events;
using LaraNet.Telescope;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// Any EF Core materialization interceptor, even an empty one, makes every row go through EF's interception path (about
/// 1.2 µs and 670 B a row, measured in benchmarks/LaraNet.Hydration.Benchmarks), and EF decides that when a context's options
/// are built. <c>AddLaraNetObservability</c> therefore attaches <see cref="ModelHydrationInterceptor"/> only when a
/// <see cref="ModelHydrated"/> listener exists (or is expected) at that moment: an application without one pays nothing per row.
/// </summary>
[Collection("PostgresM1")]
public sealed class ModelHydrationGateTests : IDisposable
{
    public sealed class GateRow
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
    }

    private sealed class GateContext(DbContextOptions<GateContext> options) : DbContext(options)
    {
        public DbSet<GateRow> Rows => Set<GateRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<GateRow>().ToTable("gate_rows");
    }

    private readonly List<SqliteConnection> _keepAlive = [];

    public void Dispose()
    {
        foreach (var connection in _keepAlive)
            connection.Dispose();
    }

    /// <summary>A shared in-memory database with <paramref name="rows"/> rows; the returned string connects to it.</summary>
    private string Database(int rows)
    {
        var connectionString = $"Data Source=gate_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keep = new SqliteConnection(connectionString);
        keep.Open();
        _keepAlive.Add(keep);
        using var seed = new GateContext(new DbContextOptionsBuilder<GateContext>().UseSqlite(keep).Options);
        seed.Database.EnsureCreated();
        for (var i = 0; i < rows; i++)
            seed.Rows.Add(new GateRow { Title = "row " + i });
        seed.SaveChanges();
        return connectionString;
    }

    private static ServiceProvider App(string connectionString, bool alwaysTrackHydration = false, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddEvents();
        configure?.Invoke(services);
        services.AddDbContext<GateContext>((sp, o) => o.UseSqlite(connectionString).AddLaraNetObservability(sp, alwaysTrackHydration: alwaysTrackHydration));
        return services.BuildServiceProvider();
    }

    private static bool HasHydrationInterceptor(GateContext db) =>
        db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors!.OfType<ModelHydrationInterceptor>().Any();

    private static int Read(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<GateContext>().Rows.AsNoTracking().ToList().Count;
    }

    private static long AllocatedBy(Func<int> read, int expectedRows)
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(expectedRows, read());
        var best = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(expectedRows, read());
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return best;
    }

    [Fact]
    public void Without_a_listener_no_hydration_interceptor_is_attached_and_rows_cost_what_they_cost_without_observability()
    {
        const int rows = 1000;
        var connection = Database(rows);
        using var plain = new ServiceCollection().AddDbContext<GateContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var observed = App(connection);
        using var always = App(connection, alwaysTrackHydration: true);

        using (var scope = observed.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GateContext>();
            Assert.False(HasHydrationInterceptor(db));
            // The query interceptor is still there.
            Assert.Contains(db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.Interceptors!, i => i is QueryEventsInterceptor);
        }

        var withoutObservability = AllocatedBy(() => Read(plain), rows);
        var withObservability = AllocatedBy(() => Read(observed), rows);
        var forced = AllocatedBy(() => Read(always), rows);

        // The query interceptor costs a few KB per query, not per row: 1,000 rows add less than 8 B each.
        Assert.True(withObservability - withoutObservability < 8 * rows, $"observability added {withObservability - withoutObservability} B for {rows} rows.");
        // The test can tell the difference: EF's interception path costs hundreds of bytes per row.
        Assert.True(forced - withoutObservability > 300 * rows, $"alwaysTrackHydration added {forced - withoutObservability} B for {rows} rows.");
    }

    [Fact]
    public void A_listener_makes_the_next_context_report_every_row_and_removing_it_stops_the_cost_again()
    {
        var connection = Database(5);
        using var app = App(connection);
        var events = app.GetRequiredService<EventDispatcher>();
        var hydrated = 0;

        Assert.Equal(5, Read(app));
        Assert.Equal(0, hydrated);

        var listener = events.Subscribe<ModelHydrated>(e =>
        {
            Assert.Equal(typeof(GateRow), e.ModelType);
            hydrated++;
        });
        using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GateContext>();
            Assert.True(HasHydrationInterceptor(db));
            Assert.Equal(5, db.Rows.ToList().Count);
        }
        Assert.Equal(5, hydrated);

        listener.Dispose();
        using (var scope = app.CreateScope())
            Assert.False(HasHydrationInterceptor(scope.ServiceProvider.GetRequiredService<GateContext>()));
        Assert.Equal(5, Read(app));
        Assert.Equal(5, hydrated);
    }

    [Fact]
    public void A_context_built_before_the_listener_stays_silent_unless_alwaysTrackHydration_is_set()
    {
        var connection = Database(3);
        using var app = App(connection);
        using var tracked = App(connection, alwaysTrackHydration: true);
        var plainEvents = 0;
        var trackedEvents = 0;

        using var plainScope = app.CreateScope();
        using var trackedScope = tracked.CreateScope();
        var plainDb = plainScope.ServiceProvider.GetRequiredService<GateContext>();
        var trackedDb = trackedScope.ServiceProvider.GetRequiredService<GateContext>();

        // The listeners arrive after the contexts exist.
        using var a = app.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => plainEvents++);
        using var b = tracked.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => trackedEvents++);
        Assert.Equal(3, plainDb.Rows.ToList().Count);
        Assert.Equal(3, trackedDb.Rows.ToList().Count);

        Assert.Equal(0, plainEvents);
        Assert.Equal(3, trackedEvents);
    }

    [Fact]
    public async Task Applications_in_one_process_see_only_their_own_events_and_pay_only_when_they_listen()
    {
        var connection = Database(4);
        await using var listening = App(connection);
        await using var otherListening = App(connection);
        await using var quiet = App(connection);
        // The listeners run on the reading threads, 24 at a time: the counters must be thread-safe.
        var mine = new System.Collections.Concurrent.ConcurrentBag<string>();
        var others = 0;
        using var a = listening.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(e => mine.Add(e.ModelName));
        using var b = otherListening.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => Interlocked.Increment(ref others));

        // The three applications read in parallel from many threads.
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => Read(i % 3 == 0 ? listening : i % 3 == 1 ? otherListening : quiet))));

        Assert.Equal(8 * 4, mine.Count);
        Assert.All(mine, name => Assert.EndsWith(nameof(GateRow), name, StringComparison.Ordinal));
        Assert.Equal(8 * 4, Volatile.Read(ref others));
        using var scope = quiet.CreateScope();
        Assert.False(HasHydrationInterceptor(scope.ServiceProvider.GetRequiredService<GateContext>()));
    }

    [Fact]
    public async Task Toggling_the_listener_across_many_scopes_stays_on_two_internal_providers()
    {
        var connection = Database(2);
        await using var app = App(connection);
        var events = app.GetRequiredService<EventDispatcher>();
        // ManyServiceProvidersCreatedWarning throws after 20 internal providers; the interceptor is the one instance, so there are two.
        for (var i = 0; i < 60; i++)
        {
            using var listener = i % 2 == 0 ? events.Subscribe<ModelHydrated>(_ => { }) : null;
            Assert.Equal(2, Read(app));
        }
    }

    [Fact]
    public void Telescope_asks_for_the_hydration_interceptor_before_it_has_subscribed_and_production_pays_nothing()
    {
        var connection = Database(3);
        static void Telescope(IServiceCollection services, bool enabled, Action<TelescopeOptions>? more = null)
        {
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton<ConfigRepository>();
            services.AddTelescope(o =>
            {
                o.Enabled = enabled;
                o.ConnectionFactory = _ => new SqliteConnection("Data Source=:memory:");
                more?.Invoke(o);
            });
        }

        using var on = App(connection, configure: s => Telescope(s, enabled: true));
        using (var scope = on.CreateScope())
        {
            // No listener yet: Telescope's model watcher subscribes when Telescope is first resolved, after this context.
            var db = scope.ServiceProvider.GetRequiredService<GateContext>();
            Assert.True(HasHydrationInterceptor(db));
            var hydrated = 0;
            using var late = on.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => hydrated++);
            Assert.Equal(3, db.Rows.ToList().Count);
            Assert.Equal(3, hydrated);
        }

        using var off = App(connection, configure: s => Telescope(s, enabled: false));
        using (var scope = off.CreateScope())
            Assert.False(HasHydrationInterceptor(scope.ServiceProvider.GetRequiredService<GateContext>()));

        using var noHydrations = App(connection, configure: s => Telescope(s, enabled: true, o => o.Watchers.Model.Hydrations = false));
        using (var scope = noHydrations.CreateScope())
            Assert.False(HasHydrationInterceptor(scope.ServiceProvider.GetRequiredService<GateContext>()));

        using var noModelWatcher = App(connection, configure: s => Telescope(s, enabled: true, o => o.Watchers.Model.Enabled = false));
        using (var scope = noModelWatcher.CreateScope())
            Assert.False(HasHydrationInterceptor(scope.ServiceProvider.GetRequiredService<GateContext>()));
    }

    [Fact]
    public void An_interceptor_made_for_one_dispatcher_still_reports_to_that_dispatcher_only()
    {
        // The explicit-instance constructor is for options built once; it never consults the options extension.
        var connection = Database(2);
        var events = new EventDispatcher();
        var seen = 0;
        using var listener = events.Subscribe<ModelHydrated>(_ => seen++);
        using var db = new GateContext(new DbContextOptionsBuilder<GateContext>().UseSqlite(connection).AddInterceptors(new ModelHydrationInterceptor(events)).Options);
        Assert.Equal(2, db.Rows.ToList().Count);
        Assert.Equal(2, seen);
    }

    private sealed class CountingDemand(bool wanted) : IModelHydrationDemand
    {
        public int Asked;

        public bool Wanted
        {
            get
            {
                Interlocked.Increment(ref Asked);
                return wanted;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_demand_is_asked_once_per_application_not_in_every_scope(bool wanted)
    {
        var connection = Database(1);
        var demand = new CountingDemand(wanted);
        using var app = App(connection, configure: s => s.AddSingleton<IModelHydrationDemand>(demand));
        for (var i = 0; i < 25; i++)
        {
            using var scope = app.CreateScope();
            Assert.Equal(wanted, HasHydrationInterceptor(scope.ServiceProvider.GetRequiredService<GateContext>()));
        }
        Assert.Equal(1, demand.Asked);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public async Task A_pooled_context_factory_builds_its_options_once_so_a_listener_added_later_is_seen_only_when_asked_for(bool alwaysTrackHydration, int expected)
    {
        var connection = Database(2);
        var services = new ServiceCollection();
        services.AddEvents();
        services.AddPooledDbContextFactory<GateContext>((sp, o) => o.UseSqlite(connection).AddLaraNetObservability(sp, alwaysTrackHydration: alwaysTrackHydration));
        await using var app = services.BuildServiceProvider();
        // The factory exists (and its options are built) before the listener does.
        var factory = app.GetRequiredService<IDbContextFactory<GateContext>>();
        var seen = 0;
        using var late = app.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => Interlocked.Increment(ref seen));
        for (var i = 0; i < 3; i++)
        {
            await using var context = await factory.CreateDbContextAsync();
            Assert.Equal(2, context.Rows.AsNoTracking().ToList().Count);
        }
        Assert.Equal(expected * 3, Volatile.Read(ref seen));
    }

    [Fact]
    public async Task A_plain_context_factory_builds_its_options_every_time_so_it_sees_a_listener_added_later()
    {
        var connection = Database(2);
        var services = new ServiceCollection();
        services.AddEvents();
        services.AddDbContextFactory<GateContext>((sp, o) => o.UseSqlite(connection).AddLaraNetObservability(sp), ServiceLifetime.Scoped);
        await using var app = services.BuildServiceProvider();
        var seen = 0;
        using var scope = app.CreateScope();
        using var late = app.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => Interlocked.Increment(ref seen));
        await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<GateContext>>().CreateDbContextAsync();
        Assert.Equal(2, context.Rows.AsNoTracking().ToList().Count);
        Assert.Equal(2, Volatile.Read(ref seen));
    }

    [Fact]
    public async Task A_context_factory_with_the_default_singleton_options_builds_them_once_and_misses_a_listener_added_later()
    {
        var connection = Database(2);
        var services = new ServiceCollection();
        services.AddEvents();
        services.AddDbContextFactory<GateContext>((sp, o) => o.UseSqlite(connection).AddLaraNetObservability(sp));
        await using var app = services.BuildServiceProvider();
        var factory = app.GetRequiredService<IDbContextFactory<GateContext>>();
        await using (var warm = await factory.CreateDbContextAsync())
            Assert.Equal(2, warm.Rows.AsNoTracking().ToList().Count);
        var seen = 0;
        using var late = app.GetRequiredService<EventDispatcher>().Subscribe<ModelHydrated>(_ => Interlocked.Increment(ref seen));
        await using var context = await factory.CreateDbContextAsync();
        Assert.Equal(2, context.Rows.AsNoTracking().ToList().Count);
        Assert.Equal(0, Volatile.Read(ref seen));
    }
}
