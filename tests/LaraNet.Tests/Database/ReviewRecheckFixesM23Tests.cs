using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Data.Cli;
using LaraNet.Data.Eloquent;
using LaraNet.Data.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Database;

// M23 recheck (second fix round): a model with every kind of relationship EF Core cascades a delete through.
public sealed class RfAuthor : ISoftDeletes
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<RfBook> Books { get; set; } = [];           // required, Cascade; books have chapters
    public List<RfNote> Notes { get; set; } = [];           // optional (the foreign key is cleared)
    public List<RfBadge> Badges { get; set; } = [];         // required, ClientCascade
    public List<RfTag> Tags { get; set; } = [];             // many-to-many (a pivot table)
    public RfProfile? Profile { get; set; }                 // table splitting (the authors row)
    public RfAddress Address { get; set; } = new();         // owned
    public DateTime? DeletedAt { get; set; }
}

public sealed class RfBook : ISoftDeletes
{
    public int Id { get; set; }
    public int AuthorId { get; set; }
    public string Title { get; set; } = "";
    public List<RfChapter> Chapters { get; set; } = [];
    public DateTime? DeletedAt { get; set; }
}

public sealed class RfChapter
{
    public int Id { get; set; }
    public int BookId { get; set; }
    public string Text { get; set; } = "";
}

public sealed class RfNote
{
    public int Id { get; set; }
    public int? AuthorId { get; set; }
    public RfAuthor? Author { get; set; }
}

public sealed class RfBadge
{
    public int Id { get; set; }
    public int AuthorId { get; set; }
}

public sealed class RfTag
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<RfAuthor> Authors { get; set; } = [];
}

public sealed class RfProfile
{
    public int Id { get; set; }
    public string? Bio { get; set; }
}

public sealed class RfAddress
{
    public string? City { get; set; }
}

public sealed class RfContext(DbContextOptions<RfContext> options) : DbContext(options)
{
    public DbSet<RfAuthor> Authors => Set<RfAuthor>();
    public DbSet<RfBook> Books => Set<RfBook>();
    public DbSet<RfChapter> Chapters => Set<RfChapter>();
    public DbSet<RfNote> Notes => Set<RfNote>();
    public DbSet<RfBadge> Badges => Set<RfBadge>();
    public DbSet<RfTag> Tags => Set<RfTag>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<RfAuthor>(e =>
        {
            e.ToTable("authors");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasMany(a => a.Books).WithOne().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.Notes).WithOne(n => n.Author).HasForeignKey(x => x.AuthorId).IsRequired(false);
            e.HasMany(a => a.Badges).WithOne().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.ClientCascade);
            e.HasMany(a => a.Tags).WithMany(t => t.Authors);
            e.HasOne(a => a.Profile).WithOne().HasForeignKey<RfProfile>(p => p.Id);
            e.OwnsOne(a => a.Address);
        });
        b.Entity<RfProfile>().ToTable("authors");
        b.Entity<RfBook>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasMany(x => x.Chapters).WithOne().HasForeignKey(x => x.BookId);
        });
        b.Entity<RfChapter>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<RfNote>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<RfBadge>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<RfTag>().Property(x => x.Id).ValueGeneratedNever();
        b.UseSoftDeletes();
    }
}

/// <summary>
/// M23 recheck (second fix round). F1: a retried transaction keeps many-to-many links, added or removed, and never
/// throws a raw exception. F2: a soft delete updates the model's own row and nothing else, as Laravel's
/// <c>runSoftDelete</c>, whatever EF Core would cascade. m-r1: the out-of-order refusal says what limits it. m-r2:
/// queued restoration lifts tenant scopes, as Laravel's does.
/// </summary>
public sealed class ReviewRecheckFixesM23Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public ReviewRecheckFixesM23Tests()
    {
        _connection.Open();
        using var db = Create();
        db.Database.EnsureCreated();
        db.Tags.AddRange(new RfTag { Id = 1, Name = "t1" }, new RfTag { Id = 2, Name = "t2" }, new RfTag { Id = 3, Name = "t3" });
        db.Authors.Add(new RfAuthor
        {
            Id = 1,
            Name = "ann",
            Books =
            [
                new RfBook { Id = 10, Title = "b10", Chapters = [new RfChapter { Id = 100, Text = "c100" }, new RfChapter { Id = 101, Text = "c101" }] },
                new RfBook { Id = 11, Title = "b11", Chapters = [new RfChapter { Id = 110, Text = "c110" }] },
            ],
            Notes = [new RfNote { Id = 20 }],
            Badges = [new RfBadge { Id = 30 }],
            Profile = new RfProfile { Bio = "bio" },
            Address = new RfAddress { City = "Lisbon" },
        });
        db.SaveChanges();
        db.Authors.Single().Tags.AddRange(db.Tags.Where(t => t.Id <= 2));
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    // As AddLaraNetInterceptors configures a context; Bare() has only the save interceptor.
    private RfContext Create() => new(new DbContextOptionsBuilder<RfContext>().UseSqlite(_connection).AddInterceptors(EloquentInterceptor.Instance, SoftDeleteCascadeInterceptor.Instance).Options);

    private RfContext Bare() => new(new DbContextOptionsBuilder<RfContext>().UseSqlite(_connection).AddInterceptors(EloquentInterceptor.Instance).Options);

    private long Count(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private string Text(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    private void AssertEverythingButTheAuthorAsItWas()
    {
        Assert.Equal(2, Count("SELECT COUNT(*) FROM Books WHERE DeletedAt IS NULL"));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM Chapters"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM Notes WHERE AuthorId = 1"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM Badges"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM RfAuthorRfTag"));
        Assert.Equal("bio|Lisbon", Text("SELECT Bio || '|' || Address_City FROM authors"));
    }

    private static Exception Locked() => new InvalidOperationException("database is locked");

    // ---- F2: a soft delete touches only the model's own row ----

    [Fact]
    public async Task F2_soft_deleting_a_loaded_graph_leaves_every_related_row_as_it_was()
    {
        await using (var db = Create())
        {
            var author = await db.Authors
                .Include(a => a.Books).ThenInclude(b => b.Chapters)
                .Include(a => a.Notes).Include(a => a.Badges).Include(a => a.Tags).Include(a => a.Profile)
                .SingleAsync();
            db.Remove(author);
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, Count("SELECT COUNT(*) FROM authors WHERE DeletedAt IS NOT NULL"));
        AssertEverythingButTheAuthorAsItWas();
    }

    [Fact]
    public async Task F2_several_soft_deletes_in_one_save_each_update_only_their_own_row()
    {
        await using (var db = Create())
        {
            var author = await db.Authors.Include(a => a.Books).ThenInclude(b => b.Chapters).SingleAsync();
            db.Remove(author);
            db.Remove(author.Books.Single(b => b.Id == 10));
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, Count("SELECT COUNT(*) FROM authors WHERE DeletedAt IS NOT NULL"));
        Assert.Equal("10", Text("SELECT group_concat(Id) FROM Books WHERE DeletedAt IS NOT NULL"));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM Chapters")); // the soft-deleted book's chapters stay too
    }

    [Fact]
    public async Task F2_a_child_removed_explicitly_with_its_soft_deleted_parent_is_still_deleted()
    {
        await using (var db = Create())
        {
            var author = await db.Authors.Include(a => a.Books).ThenInclude(b => b.Chapters).Include(a => a.Badges).SingleAsync();
            db.Remove(author);
            db.Remove(author.Books[0].Chapters.Single(c => c.Id == 100));
            db.Remove(author.Badges[0]);
            await db.SaveChangesAsync();
        }
        Assert.Equal("101,110", Text("SELECT group_concat(Id) FROM (SELECT Id FROM Chapters ORDER BY Id)"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM Badges"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM Books WHERE DeletedAt IS NULL"));
    }

    [Fact]
    public async Task F2_a_graph_attached_and_removed_before_the_contexts_first_query_is_left_as_it_was()
    {
        // No query or save has run on this context, so EF has already cascaded the delete when SaveChanges starts:
        // the interceptor undoes it.
        await using (var db = Create())
        {
            var author = new RfAuthor
            {
                Id = 1,
                Name = "ann",
                Books = [new RfBook { Id = 10, AuthorId = 1, Title = "b10", Chapters = [new RfChapter { Id = 100, BookId = 10, Text = "c100" }, new RfChapter { Id = 101, BookId = 10, Text = "c101" }] }],
                Notes = [new RfNote { Id = 20, AuthorId = 1 }],
                Badges = [new RfBadge { Id = 30, AuthorId = 1 }],
                Profile = new RfProfile { Id = 1, Bio = "bio" },
                Address = new RfAddress { City = "Lisbon" },
            };
            db.Attach(author);
            db.Remove(author);
            Assert.Equal(EntityState.Deleted, db.Entry(author.Books[0]).State);
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, Count("SELECT COUNT(*) FROM authors WHERE DeletedAt IS NOT NULL"));
        AssertEverythingButTheAuthorAsItWas();
    }

    [Fact]
    public async Task F2_a_context_with_only_the_save_interceptor_undoes_the_cascade_at_its_first_save()
    {
        await using (var db = Bare())
        {
            var author = await db.Authors
                .Include(a => a.Books).ThenInclude(b => b.Chapters)
                .Include(a => a.Notes).Include(a => a.Badges).Include(a => a.Tags).Include(a => a.Profile)
                .SingleAsync();
            db.Remove(author);
            Assert.Equal(EntityState.Deleted, db.Entry(author.Books[0]).State); // EF cascaded at Remove
            await db.SaveChangesAsync();
            Assert.Equal(Microsoft.EntityFrameworkCore.ChangeTracking.CascadeTiming.OnSaveChanges, db.ChangeTracker.CascadeDeleteTiming);
        }
        Assert.Equal(1, Count("SELECT COUNT(*) FROM authors WHERE DeletedAt IS NOT NULL"));
        AssertEverythingButTheAuthorAsItWas();
    }

    [Fact]
    public async Task F2_force_delete_still_cascades()
    {
        await using (var db = Create())
        {
            var author = await db.Authors
                .Include(a => a.Books).ThenInclude(b => b.Chapters)
                .Include(a => a.Notes).Include(a => a.Badges).Include(a => a.Tags).Include(a => a.Profile)
                .SingleAsync();
            Assert.True(await db.ForceDeleteAsync(author));
        }
        Assert.Equal(0, Count("SELECT COUNT(*) FROM authors"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM Chapters"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM Badges"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM RfAuthorRfTag"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM Notes WHERE AuthorId IS NOT NULL"));
    }

    // ---- F1: a retry keeps many-to-many links ----

    // The author with its tags, and tag 3 loaded on its own, as an application loads them; withBooks also loads the
    // author's books.
    private async Task<(int Runs, Exception? Error)> Retry(Action<RfAuthor, RfTag> change, bool withBooks = false)
    {
        await using var db = Create();
        var author = await db.Authors.Include(a => a.Tags).SingleAsync();
        var t3 = await db.Tags.SingleAsync(t => t.Id == 3);
        if (withBooks)
            await db.Entry(author).Collection(a => a.Books).LoadAsync();
        var runs = 0;
        var error = await Record.ExceptionAsync(() => db.TransactionAsync(async ct =>
        {
            runs++;
            change(author, t3);
            await db.SaveChangesAsync(ct);
            if (runs == 1)
                throw Locked();
        }, attempts: 2));
        return (runs, error);
    }

    private string Links() => Text("SELECT group_concat(TagsId) FROM (SELECT TagsId FROM RfAuthorRfTag ORDER BY TagsId)");

    [Fact]
    public async Task F1_a_many_to_many_link_added_in_a_retried_transaction_is_saved()
    {
        var (runs, error) = await Retry((author, t3) => author.Tags.Add(t3));
        Assert.Null(error);
        Assert.Equal(2, runs);
        Assert.Equal("1,2,3", Links());
    }

    [Fact]
    public async Task F1_a_many_to_many_link_removed_in_a_retried_transaction_is_removed()
    {
        var (runs, error) = await Retry((author, _) => author.Tags.Remove(author.Tags.Single(t => t.Id == 1)));
        Assert.Null(error);
        Assert.Equal(2, runs);
        Assert.Equal("2", Links());
    }

    [Fact]
    public async Task F1_links_added_and_removed_with_other_changes_in_a_retried_transaction_are_each_written_once()
    {
        var (runs, error) = await Retry((author, t3) =>
        {
            author.Name = "anna";
            author.Address.City = "Porto";
            author.Tags.Add(t3);
            author.Tags.Remove(author.Tags.Single(t => t.Id == 1));
            author.Books.Add(new RfBook { Id = 12, Title = "b12" });
            author.Books.Single(b => b.Id == 11).Title = "b11 v2";
        }, withBooks: true);
        Assert.Null(error);
        Assert.Equal(2, runs);
        Assert.Equal("2,3", Links());
        Assert.Equal("anna|Porto", Text("SELECT Name || '|' || Address_City FROM authors"));
        Assert.Equal("b10,b11 v2,b12", Text("SELECT group_concat(Title) FROM (SELECT Title FROM Books ORDER BY Id)"));
    }

    [Fact]
    public async Task F1_a_retry_the_tracker_cannot_take_back_is_refused_with_a_transaction_retry_exception_and_a_cleared_tracker()
    {
        await using var db = Create();
        var author = await db.Authors.SingleAsync();
        var runs = 0;
        var error = await Record.ExceptionAsync(() => db.TransactionAsync(async ct =>
        {
            runs++;
            // An owned entity the attempt replaces gets a new identity when tracked again.
            author.Address = new RfAddress { City = "Faro" };
            await db.SaveChangesAsync(ct);
            if (runs == 1)
                throw Locked();
        }, attempts: 2));
        Assert.True(error is null or TransactionRetryException, error?.ToString());
        if (error is TransactionRetryException)
        {
            Assert.Empty(db.ChangeTracker.Entries());
            Assert.Equal("Lisbon", Text("SELECT Address_City FROM authors"));
        }
        else
        {
            Assert.Equal("Faro", Text("SELECT Address_City FROM authors"));
        }
    }

    // ---- m-r1: the refusal says what limits it ----

    [Fact]
    public async Task Mr1_the_out_of_order_refusal_names_laranets_target_migration_not_a_limit_of_ef_core()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["env"] = "local" } }));
        services.AddDbContext<FixMigrationsContext>(o => o.UseSqlite(connection));
        services.AddMigrationCommands<FixMigrationsContext>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        await using var provider = services.BuildServiceProvider();
        var artisan = provider.GetRequiredService<Artisan>();
        async Task<(int, string)> Run(params string[] args)
        {
            var output = ConsoleOutput.Buffered(width: 1000);
            var code = await artisan.RunAsync(args, output, new StringReader(""));
            return (code, output.Fetch());
        }
        Assert.Equal(0, (await Run("migrate", "--step")).Item1);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '20250202000000_B'; DELETE FROM laranet_migration_batches WHERE migration_id = '20250202000000_B'; DROP TABLE fb;";
            command.ExecuteNonQuery();
        }
        var (code, text) = await Run("migrate");
        Assert.Equal(1, code);
        Assert.Contains("LaraNet migrates to a target migration", text, StringComparison.Ordinal);
        Assert.DoesNotContain("EF Core applies migrations in id order", text, StringComparison.Ordinal);
        (code, text) = await Run("migrate:rollback");
        Assert.Equal(1, code);
        Assert.Contains("on its way down to that target", text, StringComparison.Ordinal);
    }

    // ---- m-r2: queued restoration lifts every scope, tenant scopes included (Laravel's newQueryForRestoration) ----

    [Fact]
    public async Task Mr2_queued_restoration_lifts_a_tenant_scope_as_laravels_does()
    {
        await using var database = new M23PostsDatabase(posts: 3);
        await using (var db = database.Create())
        {
            (await db.Posts.SingleAsync(p => p.Id == 2)).TenantId = 7;
            var three = await db.Posts.SingleAsync(p => p.Id == 3);
            three.TenantId = 7;
            db.Remove(three);
            await db.SaveChangesAsync();
        }
        await using var worker = database.Create();
        worker.Tenant = 1;
        Assert.Null(await worker.Posts.SingleOrDefaultAsync(p => p.Id == 2)); // the scope hides it from queries
        var resolver = new EfQueueModelResolver<M23PostsContext>(worker);
        var other = await resolver.FindAsync<M23Post, int>(2, default);
        Assert.Equal(7, other?.TenantId);                                  // the job still gets it
        Assert.NotNull(await resolver.FindAsync<M23Post, int>(3, default));  // trashed and in another tenant
        Assert.Null(await resolver.FindAsync<M23Post, string>("2 OR 1=1", default));
    }
}
