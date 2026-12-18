using System.Collections.Immutable;
using System.Runtime.Loader;
using System.Text.Json;
using LaraNet.Core.Views;
using System.Text.Json.Nodes;
using LaraNet.Core.Inertia;
using LaraNet.Core.Pagination;
using LaraNet.Data.Eloquent;
using LaraNet.Data.Queue;
using LaraNet.Tests.Cache;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Storage;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23 review: tests for parity rows that were only weakly backed. These are the paginator's collection surface,
/// cursor dates with fractions, a paginator as an Inertia prop, and after-commit callbacks through nested
/// transaction levels.
/// </summary>
public sealed class ParityBackingM23Tests
{
    private static readonly PaginatorOptions Options = new() { Path = "http://localhost/items" };

    [Fact]
    public void Paginators_index_enumerate_and_count_their_items_and_are_a_json_object()
    {
        M23ItemRow[] rows = [new(1, "a"), new(2, "b"), new(3, "c")];
        var page = new LengthAwarePaginator<M23ItemRow>(rows, 30, 3, 1, Options);
        Assert.Equal(3, page.Count);
        Assert.Equal("b", page[1].Title);
        var seen = new List<int>();
        foreach (var row in page)
            seen.Add(row.Id);
        Assert.Equal([1, 2, 3], seen);
        Assert.False(typeof(System.Collections.IEnumerable).IsAssignableFrom(page.GetType()), "a paginator must not be IEnumerable, or System.Text.Json writes it as an array");
        var json = JsonNode.Parse(M23Http.Serialize(page))!.AsObject();
        Assert.Equal(3, json["data"]!.AsArray().Count);
        Assert.Equal(30, json["total"]!.GetValue<int>());
    }

    [Fact]
    public void An_app_pagination_view_replaces_the_packages_view_of_the_same_name()
    {
        // As the build passes them: the app's Views/ folder and the package's laranet-defaults/Views/ folder.
        ImmutableArray<AdditionalText> templates =
        [
            new BladeGeneratorHarness.InMemoryText("/nuget/laranet.core/laranet-defaults/Views/vendor/pagination/simple-default.blade.html", "PACKAGE"),
            new BladeGeneratorHarness.InMemoryText("/nuget/laranet.core/laranet-defaults/Views/vendor/pagination/default.blade.html", "PACKAGE DEFAULT"),
            new BladeGeneratorHarness.InMemoryText(BladeGeneratorHarness.Root + "vendor/pagination/simple-default.blade.html", "APP"),
        ];
        BladeGeneratorHarness.Driver(templates).RunGeneratorsAndUpdateCompilation(BladeGeneratorHarness.Compilation(), out var output, out var diagnostics);
        Assert.Empty(diagnostics);
        using var stream = new MemoryStream();
        Assert.True(output.Emit(stream).Success);
        stream.Position = 0;
        var assembly = new AssemblyLoadContext("m23-pagination-views", isCollectible: true).LoadFromStream(stream);
        Assert.Equal("APP", ViewRenderer.RenderToString(BladeGeneratorHarness.View(assembly, "Views_Vendor_Pagination_SimpleDefault", null)));
        Assert.Equal("PACKAGE DEFAULT", ViewRenderer.RenderToString(BladeGeneratorHarness.View(assembly, "Views_Vendor_Pagination_Default", null)));
    }

    [Fact]
    public void Cursor_dates_keep_a_fraction_and_write_whole_seconds_as_laravel_does()
    {
        var whole = new Cursor([new("at", new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc))]);
        Assert.Equal("2025-01-02 03:04:05", Cursor.Decode(whole.Encode()).Parameter("at"));
        var fraction = new Cursor([new("at", new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234560))]);
        Assert.Equal("2025-01-02 03:04:05.123456", Cursor.Decode(fraction.Encode()).Parameter("at"));
    }

    [Fact]
    public async Task A_cursor_walk_stops_with_an_error_at_a_null_in_an_order_column_as_laravels_does()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new BackingRankedContext(new DbContextOptionsBuilder<BackingRankedContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Ranked.AddRange(new BackingRanked { Id = 1 }, new BackingRanked { Id = 2 }, new BackingRanked { Id = 3 },
            new BackingRanked { Id = 4, Rank = 10 }, new BackingRanked { Id = 5, Rank = 20 }, new BackingRanked { Id = 6, Rank = 30 });
        await db.SaveChangesAsync();
        IQueryable<BackingRanked> Ordered() => db.Ranked.OrderBy(r => r.Rank).ThenBy(r => r.Id);
        var first = await Ordered().CursorPaginateAsync(null, 2);
        Assert.Equal([1, 2], first.Items.Select(r => r.Id));
        // Laravel 12 (recorded by hand): page 1 is 1,2 with the cursor {"rank":null,"id":2}; page 2 throws
        // InvalidArgumentException "Illegal operator and value combination." Paging on would skip rows 3 to 6.
        var error = await Assert.ThrowsAsync<CursorPaginationException>(() => Ordered().CursorPaginateAsync(null, 2, cursor: first.NextCursor()));
        Assert.Contains("[rank] is null", error.Message, StringComparison.Ordinal);
        // A null for a column that cannot hold one is a cursor a client changed: 400, not 500.
        await Assert.ThrowsAsync<InvalidCursorException>(() => db.Ranked.OrderBy(r => r.Id).CursorPaginateAsync(null, 2, cursor: new Cursor([new("id", null)])));
    }

    [Fact]
    public void A_paginator_prop_is_written_by_inertias_serializer_with_the_paginators_own_json()
    {
        M23ItemRow[] rows = [new(6, "Item 6"), new(7, "Item 7")];
        var page = new LengthAwarePaginator<M23ItemRow>(rows, 47, 2, 3, Options);
        // Inertia writes props with web defaults (camelCase) through the app's resolver: the paginator's keys must stay
        // Laravel's snake_case keys.
        var inertia = new InertiaOptions { JsonTypeInfoResolver = M23PaginationJsonContext.Default }.JsonOptions;
        var prop = JsonSerializer.Serialize(page, inertia.GetTypeInfo(typeof(LengthAwarePaginator<M23ItemRow>)));
        M23Http.AssertSameJson(M23Http.Serialize(page), prop);
        Assert.Contains("\"current_page\":3", prop, StringComparison.Ordinal);
        var cursor = new CursorPaginator<M23ItemRow>(rows, 2, new Cursor([new("id", 5L)]), ["id"], static (row, _) => row.Id, Options);
        var cursorProp = JsonSerializer.Serialize(cursor, inertia.GetTypeInfo(typeof(CursorPaginator<M23ItemRow>)));
        M23Http.AssertSameJson(M23Http.Serialize(cursor), cursorProp);
    }

    [Fact]
    public async Task After_commit_callbacks_follow_nested_transaction_levels()
    {
        using var database = new M23ItemsDatabase();
        await using var db = database.Create(TransactionCallbacksInterceptor.Instance);
        var ran = new List<string>();
        void After(string name)
            => TransactionCallbacksInterceptor.AfterCommit(db.Database.CurrentTransaction!.GetDbTransaction(), () =>
            {
                ran.Add(name);
                return ValueTask.CompletedTask;
            });

        await db.TransactionAsync(async _ =>
        {
            After("outer");
            await db.TransactionAsync(_ =>
            {
                After("nested-committed");
                return Task.CompletedTask;
            });
            Assert.Empty(ran); // a nested commit only ends its level
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync(_ =>
            {
                After("nested-rolled-back");
                throw new InvalidOperationException("no");
            }));
            After("after");
        });
        Assert.Equal(["outer", "nested-committed", "after"], ran);

        // The levels API: a nested commit hands its callbacks up; rolling the whole transaction back drops them all.
        ran.Clear();
        await db.BeginTransactionLevelAsync();
        await db.BeginTransactionLevelAsync();
        After("level-2");
        await db.CommitTransactionLevelAsync();
        Assert.Equal(1, db.TransactionLevel());
        await db.RollBackTransactionLevelAsync(0);
        Assert.Empty(ran);
    }
}

public sealed class BackingRanked
{
    public int Id { get; set; }
    public int? Rank { get; set; }
}

public sealed class BackingRankedContext(DbContextOptions<BackingRankedContext> options) : DbContext(options)
{
    public DbSet<BackingRanked> Ranked => Set<BackingRanked>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<BackingRanked>(e =>
        {
            e.ToTable("ranked");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Rank).HasColumnName("rank");
        });
}

public sealed class BackingPgEvent
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public int Score { get; set; }
}

public sealed class BackingPgContext(DbContextOptions<BackingPgContext> options) : DbContext(options)
{
    public DbSet<BackingPgEvent> Events => Set<BackingPgEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<BackingPgEvent>(e =>
        {
            e.ToTable("backing_events");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.At).HasColumnName("at");
            e.Property(x => x.Score).HasColumnName("score");
        });
}

/// <summary>The cursor walks of parity row 63 on PostgreSQL: sub-second <c>timestamptz</c> values, duplicates, mixed directions.</summary>
[Collection("PostgresM1")]
public sealed class ParityBackingPostgresM23Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        await using var db = Create();
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= 37; i++)
            db.Events.Add(new BackingPgEvent { Id = i, At = start.AddSeconds(i % 5).AddTicks(i % 3 * 1234560), Score = i % 4 });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _schema.DisposeAsync();

    private BackingPgContext Create()
        => new(new DbContextOptionsBuilder<BackingPgContext>().UseNpgsql(_schema.ConnectionString).Options);

    [Fact]
    public async Task Cursor_walks_over_sub_second_timestamps_visit_every_row_once_both_ways()
    {
        await using var db = Create();
        IQueryable<BackingPgEvent> Ordered() => db.Events.OrderByDescending(e => e.At).ThenBy(e => e.Score).ThenByDescending(e => e.Id);
        var expected = await Ordered().Select(e => e.Id).ToListAsync();
        var forward = new List<int>();
        var pages = new List<CursorPaginator<BackingPgEvent>>();
        Cursor? cursor = null;
        while (true)
        {
            var page = await Ordered().CursorPaginateAsync(null, 4, cursor: cursor);
            pages.Add(page);
            forward.AddRange(page.Items.Select(e => e.Id));
            cursor = page.NextCursor();
            if (cursor is null)
                break;
            cursor = Cursor.Decode(cursor.Encode()); // the cursor survives its text form
        }
        Assert.Equal(expected, forward);
        var backward = new List<int>();
        cursor = pages[^1].PreviousCursor();
        while (cursor is not null)
        {
            var page = await Ordered().CursorPaginateAsync(null, 4, cursor: Cursor.Decode(cursor.Encode()));
            backward.InsertRange(0, page.Items.Select(e => e.Id));
            cursor = page.PreviousCursor();
        }
        backward.AddRange(pages[^1].Items.Select(e => e.Id));
        Assert.Equal(expected, backward);
    }
}
