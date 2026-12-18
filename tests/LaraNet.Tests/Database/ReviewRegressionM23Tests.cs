using System.Data.Common;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Pagination;
using LaraNet.Core.Queue;
using LaraNet.Data.Cli;
using LaraNet.Data.Eloquent;
using LaraNet.Data.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests.Database;

// The M23 review's findings as regression tests. Each one failed on the tree the review read (the review's probes
// asserted the defects); the fix report lists them.

public sealed class FixArticle : ISoftDeletes
{
    public int Id { get; set; }
    public int TenantId { get; set; }
    public DateTime? DeletedAt { get; set; }
    public List<FixNote> Notes { get; set; } = [];
}

public sealed class FixNote : ISoftDeletes
{
    public int Id { get; set; }
    public int ArticleId { get; set; }
    public int TenantId { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>Articles and notes, both tenant scoped and soft deleting.</summary>
public sealed class FixTenantContext(DbContextOptions<FixTenantContext> options) : DbContext(options)
{
    public int? Tenant { get; set; }

    public DbSet<FixArticle> Articles => Set<FixArticle>();
    public DbSet<FixNote> Notes => Set<FixNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FixArticle>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasMany(x => x.Notes).WithOne().HasForeignKey(n => n.ArticleId);
            e.AddGlobalScope("Tenant", a => Tenant == null || a.TenantId == Tenant);
        });
        modelBuilder.Entity<FixNote>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.AddGlobalScope("Tenant", n => Tenant == null || n.TenantId == Tenant);
        });
        modelBuilder.UseSoftDeletes();
    }
}

public sealed class FixOwner : ISoftDeletes
{
    public int Id { get; set; }
    public FixAddress Address { get; set; } = new();
    public DateTime? DeletedAt { get; set; }
}

public sealed class FixAddress
{
    public string City { get; set; } = "";
}

public sealed class FixOptionalOwner : ISoftDeletes
{
    public int Id { get; set; }
    public FixOptionalAddress? Address { get; set; }
    public DateTime? DeletedAt { get; set; }
}

public sealed class FixOptionalAddress
{
    public string? City { get; set; }
}

public sealed class FixOrder : ISoftDeletes
{
    public int Id { get; set; }
    public List<FixOrderLine> Lines { get; set; } = [];
    public DateTime? DeletedAt { get; set; }
}

public sealed class FixOrderLine
{
    public int Id { get; set; }
    public string Sku { get; set; } = "";
}

public sealed class FixOwnedContext(DbContextOptions<FixOwnedContext> options) : DbContext(options)
{
    public DbSet<FixOwner> Owners => Set<FixOwner>();
    public DbSet<FixOptionalOwner> OptionalOwners => Set<FixOptionalOwner>();
    public DbSet<FixOrder> Orders => Set<FixOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FixOwner>().OwnsOne(o => o.Address);
        modelBuilder.Entity<FixOptionalOwner>().OwnsOne(o => o.Address);
        // SQLite generates only single-column keys: the lines get their own.
        modelBuilder.Entity<FixOrder>().OwnsMany(o => o.Lines, l => l.HasKey(x => x.Id));
        modelBuilder.UseSoftDeletes();
    }
}

public sealed class FixMigrationsContext(DbContextOptions<FixMigrationsContext> options) : DbContext(options);

[DbContext(typeof(FixMigrationsContext))]
[Migration("20250201000000_A")]
public sealed class FixMigrationA : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("CREATE TABLE fa (id integer PRIMARY KEY)");
    protected override void Down(MigrationBuilder m) => m.Sql("DROP TABLE fa");
}

[DbContext(typeof(FixMigrationsContext))]
[Migration("20250202000000_B")]
public sealed class FixMigrationB : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("CREATE TABLE fb (id integer PRIMARY KEY)");
    protected override void Down(MigrationBuilder m) => m.Sql("DROP TABLE fb");
}

[DbContext(typeof(FixMigrationsContext))]
[Migration("20250203000000_C")]
public sealed class FixMigrationC : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("CREATE TABLE fc (id integer PRIMARY KEY)");
    protected override void Down(MigrationBuilder m) => m.Sql("DROP TABLE fc");
}

[DbContext(typeof(FixMigrationsContext))]
[Migration("20250204000000_D")]
public sealed class FixMigrationD : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("CREATE TABLE fd (id integer PRIMARY KEY)");
    protected override void Down(MigrationBuilder m) => m.Sql("DROP TABLE fd");
}

/// <summary>A prunable model whose pruning fails for one row.</summary>
public sealed class FixFailingPrunable : IPrunable<FixFailingPrunable>
{
    public int Id { get; set; }

    public static IQueryable<FixFailingPrunable> Prunable(IQueryable<FixFailingPrunable> query) => query.Where(static p => p.Id <= 4);

    public ValueTask PruningAsync(CancellationToken ct)
        => Id == 2 ? throw new InvalidOperationException("Cannot prune 2.") : default;
}

public sealed class FixPruneContext(DbContextOptions<FixPruneContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<FixFailingPrunable>().ToTable("fix_prunables").Property(p => p.Id).ValueGeneratedNever();
}

/// <summary>A retrying execution strategy for SQLite: retries concurrency errors and <see cref="FixTransientException"/>.</summary>
public sealed class FixRetryStrategy(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 5, TimeSpan.Zero)
{
    protected override bool ShouldRetryOn(Exception exception)
        => ConcurrencyErrors.CausedByConcurrencyError(exception) || exception is FixTransientException;
}

public sealed class FixTransientException() : Exception("A transient failure.");

/// <summary>Throws a concurrency error from the first commit(s) it sees.</summary>
public sealed class FixFailingCommits(int failures) : DbTransactionInterceptor
{
    public int Failures { get; private set; } = failures;

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Failures > 0)
        {
            Failures--;
            throw new InvalidOperationException("database is locked");
        }
        return new(result);
    }
}

/// <summary>Keeps the log lines a test reads.</summary>
public sealed class FixLogs : ILoggerProvider
{
    public List<string> Lines { get; } = [];

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(FixLogs logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (logs.Lines)
                logs.Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }
}

public sealed class ReviewRegressionM23Tests
{
    // ---- M1: a retried transaction keeps the changes to entities loaded before it ----

    [Fact]
    public async Task M1_a_retry_saves_again_a_change_to_an_entity_loaded_before_the_transaction()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        await using var db = database.Create();
        var post = await db.Posts.SingleAsync(p => p.Id == 1);
        var attempt = 0;
        await db.TransactionAsync(async ct =>
        {
            attempt++;
            post.Title = "Changed";
            await db.SaveChangesAsync(ct);
            if (attempt == 1)
                throw new InvalidOperationException("database is locked");
        }, attempts: 2);
        Assert.Equal(2, attempt);
        Assert.Equal(EntityState.Unchanged, db.Entry(post).State);
        await using var fresh = database.Create();
        Assert.Equal("Changed", (await fresh.Posts.SingleAsync(p => p.Id == 1)).Title);
    }

    [Fact]
    public async Task M1_a_retry_keeps_pending_changes_made_before_the_transaction_and_drops_the_failed_attempts_entities()
    {
        await using var database = new M23PostsDatabase(posts: 2);
        await using var db = database.Create();
        var first = await db.Posts.SingleAsync(p => p.Id == 1);
        var second = await db.Posts.SingleAsync(p => p.Id == 2);
        first.Title = "Pending"; // changed before the transaction, saved by it
        var attempt = 0;
        await db.TransactionAsync(async ct =>
        {
            attempt++;
            db.Posts.Add(new M23Post { Title = "Added in attempt " + attempt });
            second.Title = "Second, attempt " + attempt;
            await db.SaveChangesAsync(ct);
            if (attempt == 1)
                throw new InvalidOperationException("database is locked");
        }, attempts: 2);
        Assert.Equal(2, attempt);
        await using var fresh = database.Create();
        var titles = await fresh.Posts.OrderBy(p => p.Id).Select(p => p.Title).ToListAsync();
        Assert.Equal(["Pending", "Second, attempt 2", "Added in attempt 2"], titles);
        // The failed attempt's insert left the tracker: only the second attempt's post is tracked.
        Assert.Single(db.ChangeTracker.Entries<M23Post>(), e => e.Entity.Title.StartsWith("Added", StringComparison.Ordinal));
    }

    [Fact]
    public async Task M1_m7_a_commit_that_fails_with_a_concurrency_error_is_retried_from_the_snapshot()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        var commits = new FixFailingCommits(failures: 1);
        await using var db = new M23PostsContext(new DbContextOptionsBuilder<M23PostsContext>()
            .UseSqlite(database.Connection).AddInterceptors(EloquentInterceptor.Instance, commits).Options);
        var post = await db.Posts.SingleAsync();
        var attempt = 0;
        var result = await db.TransactionAsync(async ct =>
        {
            attempt++;
            post.Title = "Committed";
            db.Posts.Add(new M23Post { Title = "New" });
            await db.SaveChangesAsync(ct);
            return attempt;
        }, attempts: 2);
        Assert.Equal(2, result);
        Assert.Equal(0, commits.Failures);
        await using var fresh = database.Create();
        Assert.Equal(["Committed", "New"], await fresh.Posts.OrderBy(p => p.Id).Select(p => p.Title).ToListAsync());
    }

    // ---- m5: a retrying execution strategy does not multiply the attempts ----

    [Fact]
    public async Task M5m_a_retrying_strategy_and_attempts_do_not_multiply()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        await using var db = new M23PostsContext(new DbContextOptionsBuilder<M23PostsContext>()
            .UseSqlite(database.Connection, sqlite => sqlite.ExecutionStrategy(d => new FixRetryStrategy(d)))
            .AddInterceptors(EloquentInterceptor.Instance).Options);
        var runs = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.TransactionAsync(_ =>
        {
            runs++;
            throw new InvalidOperationException("database is locked");
        }, attempts: 3));
        Assert.Equal("database is locked", error.Message);
        Assert.Equal(3, runs); // not 3 x (5 + 1)
    }

    [Fact]
    public async Task M5m_a_retrying_strategy_retries_its_own_transient_errors_from_the_snapshot()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        await using var db = new M23PostsContext(new DbContextOptionsBuilder<M23PostsContext>()
            .UseSqlite(database.Connection, sqlite => sqlite.ExecutionStrategy(d => new FixRetryStrategy(d)))
            .AddInterceptors(EloquentInterceptor.Instance).Options);
        var post = await db.Posts.SingleAsync();
        var runs = 0;
        await db.TransactionAsync(async ct =>
        {
            runs++;
            post.Title = "Strategy";
            await db.SaveChangesAsync(ct);
            if (runs == 1)
                throw new FixTransientException();
        });
        Assert.Equal(2, runs);
        await using var fresh = database.Create();
        Assert.Equal("Strategy", (await fresh.Posts.SingleAsync()).Title);
    }

    // ---- M2: WithTrashed and WithoutGlobalScope lift the filter from the root entity type only ----

    [Fact]
    public async Task M2_with_trashed_on_the_root_keeps_trashed_children_out_of_include()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        await using (var db = database.Create())
        {
            db.Comments.Add(new M23Comment { PostId = 1, Body = "hidden" });
            db.Comments.Add(new M23Comment { PostId = 1, Body = "shown" });
            await db.SaveChangesAsync();
            db.Remove(await db.Comments.SingleAsync(c => c.Body == "hidden"));
            await db.SaveChangesAsync();
        }
        // A context that does not track the comments, so EF Core's cascade does not reach them.
        await using (var db = database.Create())
        {
            db.Remove(await db.Posts.SingleAsync());
            await db.SaveChangesAsync();
        }
        await using var read = database.Create();
        var post = await read.Posts.WithTrashed().Include(p => p.Comments).SingleAsync();
        Assert.NotNull(post.DeletedAt);
        Assert.Equal(["shown"], post.Comments.Select(c => c.Body));
        var trashed = await read.Posts.OnlyTrashed().Include(p => p.Comments).SingleAsync();
        Assert.Equal(["shown"], trashed.Comments.Select(c => c.Body));
        var unscoped = await read.Posts.WithoutGlobalScopes().Include(p => p.Comments).SingleAsync();
        Assert.Equal(["shown"], unscoped.Comments.Select(c => c.Body));
    }

    private static async Task<(SqliteConnection Connection, Func<int?, FixTenantContext> Create)> Tenants()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        FixTenantContext Create(int? tenant) => new(new DbContextOptionsBuilder<FixTenantContext>()
            .UseSqlite(connection).AddInterceptors(EloquentInterceptor.Instance).Options) { Tenant = tenant };
        await using var db = Create(null);
        await db.Database.EnsureCreatedAsync();
        // Article 1 is tenant 1's, article 2 tenant 2's. Each has a note of either tenant (a shared key space).
        db.Articles.AddRange(new FixArticle { Id = 1, TenantId = 1 }, new FixArticle { Id = 2, TenantId = 2 });
        db.Notes.AddRange(
            new FixNote { Id = 1, ArticleId = 1, TenantId = 1 }, new FixNote { Id = 2, ArticleId = 1, TenantId = 2 },
            new FixNote { Id = 3, ArticleId = 2, TenantId = 1 }, new FixNote { Id = 4, ArticleId = 2, TenantId = 2 });
        await db.SaveChangesAsync();
        return (connection, Create);
    }

    [Fact]
    public async Task M2_without_global_scope_on_the_root_keeps_the_tenant_scope_of_included_entities()
    {
        var (connection, create) = await Tenants();
        await using var _ = connection;
        await using var db = create(1);
        var articles = await db.Articles.WithoutGlobalScope("Tenant").Include(a => a.Notes).OrderBy(a => a.Id).ToListAsync();
        Assert.Equal([1, 2], articles.Select(a => a.Id));
        // Tenant 1 sees only its own notes, whatever the article.
        Assert.All(articles.SelectMany(a => a.Notes), n => Assert.Equal(1, n.TenantId));
        Assert.Equal([1, 3], articles.SelectMany(a => a.Notes).Select(n => n.Id).Order());
        var all = await db.Articles.WithoutGlobalScopes("Tenant", SoftDeletes.FilterName).Include(a => a.Notes).ToListAsync();
        Assert.All(all.SelectMany(a => a.Notes), n => Assert.Equal(1, n.TenantId));
        var everything = await db.Articles.WithoutGlobalScopes().Include(a => a.Notes).ToListAsync();
        Assert.Equal(2, everything.Count);
        Assert.All(everything.SelectMany(a => a.Notes), n => Assert.Equal(1, n.TenantId));
    }

    [Fact]
    public async Task M2_with_trashed_keeps_the_tenant_scope_and_the_childrens_soft_delete_filter()
    {
        var (connection, create) = await Tenants();
        await using var _ = connection;
        await using (var db = create(null))
        {
            db.Remove(await db.Notes.SingleAsync(n => n.Id == 1));
            await db.SaveChangesAsync();
            db.Remove(await db.Articles.SingleAsync(a => a.Id == 1));
            await db.SaveChangesAsync();
        }
        await using var tenant = create(1);
        var article = await tenant.Articles.WithTrashed().Include(a => a.Notes).SingleAsync();
        Assert.Equal(1, article.Id);
        Assert.Empty(article.Notes); // note 1 is trashed, note 2 is tenant 2's
        await using var other = create(2);
        Assert.Equal([2], await other.Articles.WithTrashed().Select(a => a.Id).ToListAsync());
    }

    // ---- M3: soft deletes keep owned data ----

    private static async Task<(SqliteConnection Connection, Func<FixOwnedContext> Create)> Owned()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        FixOwnedContext Create() => new(new DbContextOptionsBuilder<FixOwnedContext>()
            .UseSqlite(connection).AddInterceptors(EloquentInterceptor.Instance).Options);
        await using var db = Create();
        await db.Database.EnsureCreatedAsync();
        db.Owners.Add(new FixOwner { Address = new FixAddress { City = "Lisbon" } });
        db.OptionalOwners.Add(new FixOptionalOwner { Address = new FixOptionalAddress { City = "Porto" } });
        db.Orders.Add(new FixOrder { Lines = [new FixOrderLine { Sku = "a" }, new FixOrderLine { Sku = "b" }] });
        await db.SaveChangesAsync();
        return (connection, Create);
    }

    [Fact]
    public async Task M3_soft_deleting_an_entity_with_owned_types_keeps_the_owned_data()
    {
        var (connection, create) = await Owned();
        await using var _ = connection;
        await using (var db = create())
        {
            db.Remove(await db.Owners.SingleAsync());
            db.Remove(await db.OptionalOwners.SingleAsync());
            db.Remove(await db.Orders.SingleAsync());
            await db.SaveChangesAsync();
        }
        await using (var read = create())
        {
            Assert.Empty(await read.Owners.ToListAsync());
            var owner = await read.Owners.WithTrashed().SingleAsync();
            Assert.NotNull(owner.DeletedAt);
            Assert.Equal("Lisbon", owner.Address.City);
            Assert.Equal("Porto", (await read.OptionalOwners.WithTrashed().SingleAsync()).Address?.City);
            Assert.Equal(["a", "b"], (await read.Orders.WithTrashed().SingleAsync()).Lines.Select(l => l.Sku).Order());
            Assert.True(await read.RestoreAsync(owner));
        }
        await using (var read = create())
        {
            Assert.Equal("Lisbon", (await read.Owners.SingleAsync()).Address.City);
            Assert.True(await read.ForceDeleteAsync(await read.Orders.WithTrashed().SingleAsync()));
            Assert.Empty(await read.Orders.WithTrashed().ToListAsync());
        }
    }

    // ---- M4: out-of-order migrations never revert newer ones, and a rollback never applies pending ones ----

    private static (ServiceProvider Services, Artisan Artisan) Migrations(SqliteConnection connection, string env = "local")
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["env"] = env } }));
        services.AddDbContext<FixMigrationsContext>(o => o.UseSqlite(connection));
        services.AddMigrationCommands<FixMigrationsContext>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        var provider = services.BuildServiceProvider();
        return (provider, provider.GetRequiredService<Artisan>());
    }

    private static async Task<(int Code, string Output)> Run(Artisan artisan, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await artisan.RunAsync(args, output, new StringReader(""));
        return (code, output.Fetch());
    }

    private static List<string> Tables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('fa','fb','fc','fd') ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // B arrives after C and D were applied (a branch merged later).
    private static void UnapplyB(SqliteConnection connection)
        => Exec(connection, "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '20250202000000_B'; DELETE FROM laranet_migration_batches WHERE migration_id = '20250202000000_B'; DROP TABLE fb;");

    [Fact]
    public async Task M4_migrate_refuses_a_pending_migration_older_than_an_applied_one_and_reverts_nothing()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var (services, artisan) = Migrations(connection);
        await using var _ = services;
        Assert.Equal(0, (await Run(artisan, "migrate")).Code);
        UnapplyB(connection);
        var (code, text) = await Run(artisan, "migrate");
        Assert.Equal(1, code);
        Assert.Contains("20250202000000_B", text, StringComparison.Ordinal);
        Assert.Equal(["fa", "fc", "fd"], Tables(connection));
        Assert.Equal(1, (await Run(artisan, "migrate", "--graceful")).Code);
        Assert.Equal(["fa", "fc", "fd"], Tables(connection));
    }

    [Fact]
    public async Task M4_rollback_refuses_to_apply_a_pending_migration_older_than_its_target()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var (services, artisan) = Migrations(connection);
        await using var _ = services;
        Assert.Equal(0, (await Run(artisan, "migrate", "--step")).Code);
        UnapplyB(connection);
        var (code, text) = await Run(artisan, "migrate:rollback");
        Assert.Equal(1, code);
        Assert.Contains("20250202000000_B", text, StringComparison.Ordinal);
        Assert.Equal(["fa", "fc", "fd"], Tables(connection));
        Assert.Equal(1, (await Run(artisan, "migrate:reset")).Code);
        Assert.Equal(["fa", "fc", "fd"], Tables(connection));
    }

    [Fact]
    public async Task M4_rollback_with_a_pending_migration_newer_than_its_target_reverts_only_the_batch()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var (services, artisan) = Migrations(connection);
        await using var _ = services;
        Assert.Equal(0, (await Run(artisan, "migrate", "--step")).Code);
        // D pending again: rolling back C (now the newest applied) goes back to B, before D.
        Exec(connection, "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '20250204000000_D'; DELETE FROM laranet_migration_batches WHERE migration_id = '20250204000000_D'; DROP TABLE fd;");
        Assert.Equal(0, (await Run(artisan, "migrate:rollback")).Code);
        Assert.Equal(["fa", "fb"], Tables(connection));
    }

    // ---- m6: production confirmation of every destructive command ----

    [Fact]
    public async Task M6m_destructive_commands_ask_in_production_and_no_changes_nothing()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var (services, artisan) = Migrations(connection, "production");
        await using var _ = services;
        Assert.Equal(0, (await Run(artisan, "migrate", "--force")).Code);
        foreach (var command in new[] { "migrate", "db:wipe", "migrate:fresh", "migrate:reset", "migrate:refresh", "migrate:rollback", "db:seed" })
        {
            var console = ConsoleOutput.Buffered(width: 80);
            var code = await artisan.RunAsync([command], console, new StringReader("no\n"));
            var text = console.Fetch();
            Assert.True(code == 1, command);
            Assert.Contains("APPLICATION IN PRODUCTION", text, StringComparison.Ordinal);
        }
        Assert.Equal(["fa", "fb", "fc", "fd"], Tables(connection));
    }

    // ---- M5: a queued job restores a soft-deleted model ----

    [Fact]
    public async Task M5_a_queued_job_restores_a_trashed_model_and_one_a_scope_hides()
    {
        await using var database = new M23PostsDatabase(posts: 2);
        await using (var db = database.Create())
        {
            db.Remove(await db.Posts.SingleAsync(p => p.Id == 1));
            (await db.Posts.SingleAsync(p => p.Id == 2)).TenantId = 7;
            await db.SaveChangesAsync();
        }
        await using var read = database.Create();
        read.Tenant = 1;
        var resolver = new EfQueueModelResolver<M23PostsContext>(read);
        Assert.NotNull(await resolver.FindAsync<M23Post, int>(1, default));
        Assert.NotNull(await resolver.FindAsync<M23Post, int>(2, default));
        Assert.Null(await resolver.FindAsync<M23Post, int>(99, default));
        Assert.NotNull(await resolver.FindAsync<M23Post, long>(1L, default));
    }

    // ---- m1, m2: FindOrFail with another key type ----

    [Fact]
    public async Task M1m_find_or_fail_with_an_id_that_cannot_be_the_key_is_a_404()
    {
        await using var database = new M23PostsDatabase(posts: 7);
        await using var db = database.Create();
        var error = await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Posts.FindOrFailAsync("abc"));
        Assert.Equal($"No query results for model [{typeof(M23Post).FullName}] abc", error.Message);
        await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Posts.FindOrFailAsync(long.MaxValue));
        Assert.Equal(7, (await db.Posts.FindOrFailAsync(7L)).Id);
        Assert.Equal(7, (await db.Posts.FindOrFailAsync("7")).Id);
        var many = await Assert.ThrowsAsync<ModelNotFoundException>(() => db.Posts.FindOrFailAsync(new[] { "1", "x" }.AsEnumerable()));
        Assert.Equal($"No query results for model [{typeof(M23Post).FullName}] x", many.Message);
    }

    [Fact]
    public async Task M2m_find_or_fail_with_an_array_variable_says_how_to_pass_several_ids()
    {
        await using var database = new M23PostsDatabase(posts: 2);
        await using var db = database.Create();
        int[] ids = [1, 2];
        var error = await Assert.ThrowsAsync<ArgumentException>(() => db.Posts.FindOrFailAsync(ids));
        Assert.Contains("FindManyOrFailAsync", error.Message, StringComparison.Ordinal);
        List<int> list = [1, 2];
        await Assert.ThrowsAsync<ArgumentException>(() => db.Posts.FindOrFailAsync(list));
        Assert.Equal(2, (await db.Posts.FindOrFailAsync(list.AsEnumerable())).Count);
    }

    // ---- m3: timestamps under EF Core's disconnected updates ----

    [Fact]
    public async Task M3m_a_disconnected_update_keeps_created_at_and_sets_updated_at()
    {
        await using var database = new M23PostsDatabase(posts: 1);
        var created = database.Rows()[0]!["created_at"]!.GetValue<string>();
        database.Clock.Set("2025-06-01 10:00:00");
        await using (var db = database.Create())
        {
            db.Update(new M23Post { Id = 1, Title = "Edited" });
            await db.SaveChangesAsync();
        }
        database.Clock.Set("2025-06-02 10:00:00");
        await using (var db = database.Create())
        {
            var attached = new M23Post { Id = 1, Title = "Attached" };
            db.Attach(attached).State = EntityState.Modified;
            await db.SaveChangesAsync();
        }
        var row = database.Rows()[0]!;
        Assert.Equal("Attached", row["title"]!.GetValue<string>());
        Assert.Equal(created, row["created_at"]!.GetValue<string>());
        Assert.StartsWith("2025-06-02 10:00:00", row["updated_at"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ---- m4: model:prune reports a failing model and goes on ----

    [Fact]
    public async Task M4m_model_prune_reports_a_model_that_fails_and_prunes_the_others()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var logs = new FixLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs));
        services.AddDbContext<FixPruneContext>(o => o.UseSqlite(connection));
        services.AddPrunable<FixPruneContext, FixFailingPrunable>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FixPruneContext>();
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("INSERT INTO fix_prunables (Id) VALUES (1), (2), (3), (4), (5)");
        }
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await provider.GetRequiredService<Artisan>().RunAsync(["model:prune", "--chunk=2"], output, new StringReader(""));
        Assert.Equal(0, code);
        var text = output.Fetch();
        Assert.Contains(typeof(FixFailingPrunable).FullName!, text, StringComparison.Ordinal);
        Assert.Contains("3 records", text, StringComparison.Ordinal);
        Assert.Contains(logs.Lines, l => l.Contains("Cannot prune 2.", StringComparison.Ordinal));
        await using var check = provider.CreateAsyncScope();
        var ids = await check.ServiceProvider.GetRequiredService<FixPruneContext>().Set<FixFailingPrunable>().Select(p => p.Id).OrderBy(i => i).ToListAsync();
        Assert.Equal([2, 5], ids);
    }

    // ---- n2: a page size of int.MaxValue does not overflow ----

    [Fact]
    public async Task N2_a_page_size_of_int_max_value_reads_with_a_positive_limit()
    {
        using var database = new M23ItemsDatabase();
        var limits = new FixParameterRecorder();
        await using var db = database.Create(limits);
        var page = await db.Items.SimplePaginateAsync(null, perPage: int.MaxValue);
        Assert.Equal(47, page.Count);
        Assert.False(page.HasMorePages());
        var cursor = await db.Items.OrderBy(i => i.Id).CursorPaginateAsync(null, perPage: int.MaxValue);
        Assert.Equal(47, cursor.Count);
        Assert.Null(cursor.NextCursor());
        // The LIMIT is a parameter: int.MaxValue + 1 overflowed to a negative one, which SQLite reads as "no limit".
        Assert.NotEmpty(limits.Integers);
        Assert.All(limits.Integers, value => Assert.True(value >= 0, $"a negative parameter {value} was sent"));
    }

    private sealed class FixParameterRecorder : DbCommandInterceptor
    {
        private readonly List<long> _integers = [];

        public IReadOnlyList<long> Integers
        {
            get { lock (_integers) return [.. _integers]; }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (_integers)
            {
                foreach (DbParameter parameter in command.Parameters)
                {
                    if (parameter.Value is int or long)
                    {
                        _integers.Add(Convert.ToInt64(parameter.Value, System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // ---- n5: PostgreSQL's deadlock by SQLSTATE, whatever the message language ----

    [Fact]
    public void N5_sqlstate_40P01_is_a_concurrency_error_in_any_language()
    {
        Assert.True(ConcurrencyErrors.CausedByConcurrencyError(new FixDbException("Verklemmung (Deadlock) entdeckt", "40P01")));
        Assert.True(ConcurrencyErrors.CausedByConcurrencyError(new DbUpdateException("wrapped", new FixDbException("impasse détectée", "40P01"))));
        Assert.False(ConcurrencyErrors.CausedByConcurrencyError(new FixDbException("unique_violation", "23505")));
    }

    private sealed class FixDbException(string message, string sqlState) : DbException(message)
    {
        public override string SqlState { get; } = sqlState;
    }

    // ---- n6: resolving a paginated resource leaves the paginator's query alone ----

    [Fact]
    public async Task N6_resolving_a_paginated_collection_does_not_change_the_paginator()
    {
        var paginator = new LengthAwarePaginator<int>([1, 2], total: 4, perPage: 2, currentPage: 1, PaginatorOptions.For(M23Http.RequestFor("http://localhost/items")));
        var collection = new LaraNet.Core.Http.Resources.ResourceCollection(paginator, []).PreserveQuery();
        var first = await Body(collection, M23Http.RequestFor("http://localhost/items?sort=votes"));
        var second = await Body(collection, M23Http.RequestFor("http://localhost/items?filter=new"));
        Assert.Contains("sort=votes", first, StringComparison.Ordinal);
        Assert.Contains("filter=new", second, StringComparison.Ordinal);
        Assert.DoesNotContain("sort=votes", second, StringComparison.Ordinal);
        Assert.Equal(0, paginator.GetQuery().Count);
    }

    private static async Task<string> Body(LaraNet.Core.Http.Resources.ResourceCollection resource, LaraNet.Core.Http.Request request)
    {
        var response = resource.ToResponse(request);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    }
}
