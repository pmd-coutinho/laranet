using System.Text.Json.Nodes;
using LaraNet.Core.Events;
using LaraNet.Data.Eloquent;
using LaraNet.Data.Events;
using LaraNet.Data.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Tests.Database;

/// <summary>The recording's <c>posts</c>: soft deletes and timestamps.</summary>
public sealed class M23Post : ISoftDeletes
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public int TenantId { get; set; } = 1;
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public List<M23Comment> Comments { get; set; } = [];
}

/// <summary>A soft-deleting child, for Include.</summary>
public sealed class M23Comment : ISoftDeletes
{
    public int Id { get; set; }
    public int PostId { get; set; }
    public string Body { get; set; } = "";
    public DateTime? DeletedAt { get; set; }
}

/// <summary>A model without timestamps or soft deletes.</summary>
public sealed class M23Tag
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class M23PostsContext(DbContextOptions<M23PostsContext> options) : DbContext(options)
{
    /// <summary>The tenant the "Tenant" global scope shows; null shows every tenant.</summary>
    public int? Tenant { get; set; }

    public DbSet<M23Post> Posts => Set<M23Post>();
    public DbSet<M23Comment> Comments => Set<M23Comment>();
    public DbSet<M23Tag> Tags => Set<M23Tag>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<M23Post>(e =>
        {
            e.ToTable("posts");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Title).HasColumnName("title");
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            e.HasMany(x => x.Comments).WithOne().HasForeignKey(c => c.PostId);
            e.AddGlobalScope("Tenant", p => Tenant == null || p.TenantId == Tenant);
        });
        modelBuilder.Entity<M23Comment>(e =>
        {
            e.ToTable("comments");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PostId).HasColumnName("post_id");
            e.Property(x => x.Body).HasColumnName("body");
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
        });
        modelBuilder.Entity<M23Tag>(e =>
        {
            e.ToTable("tags");
            e.WithoutTimestamps();
        });
        modelBuilder.UseTimestamps();
        modelBuilder.UseSoftDeletes();
    }
}

/// <summary>A clock the test sets.</summary>
public sealed class M23Clock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Set(string time) => Now = DateTimeOffset.Parse(time + "Z", global::System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>The model events Laravel's RecordingObserver records.</summary>
public sealed class M23EventLog
{
    public List<string> Events { get; } = [];

    /// <summary>The cancellable events that return false.</summary>
    public HashSet<string> Cancel { get; } = [];
}

public sealed class M23PostObserver(M23EventLog log) : ModelObserver<M23Post>
{
    private ValueTask<bool> Yes(string name)
    {
        log.Events.Add(name);
        return new(!log.Cancel.Contains(name));
    }

    private ValueTask Record(string name)
    {
        log.Events.Add(name);
        return default;
    }

    public override ValueTask<bool> Creating(M23Post model, CancellationToken ct) => Yes("creating");
    public override ValueTask Created(M23Post model, CancellationToken ct) => Record("created");
    public override ValueTask<bool> Updating(M23Post model, CancellationToken ct) => Yes("updating");
    public override ValueTask Updated(M23Post model, CancellationToken ct) => Record("updated");
    public override ValueTask<bool> Saving(M23Post model, CancellationToken ct) => Yes("saving");
    public override ValueTask Saved(M23Post model, CancellationToken ct) => Record("saved");
    public override ValueTask<bool> Deleting(M23Post model, CancellationToken ct) => Yes("deleting");
    public override ValueTask Deleted(M23Post model, CancellationToken ct) => Record("deleted");
    public override ValueTask Trashed(M23Post model, CancellationToken ct) => Record("trashed");
    public override ValueTask<bool> Restoring(M23Post model, CancellationToken ct) => Yes("restoring");
    public override ValueTask Restored(M23Post model, CancellationToken ct) => Record("restored");
    public override ValueTask<bool> ForceDeleting(M23Post model, CancellationToken ct) => Yes("forceDeleting");
    public override ValueTask ForceDeleted(M23Post model, CancellationToken ct) => Record("forceDeleted");
}

/// <summary>An in-memory SQLite database of posts with LaraNet's interceptors, a fixed clock and the recording observer.</summary>
public sealed class M23PostsDatabase : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _services;

    public M23Clock Clock { get; } = new();
    public M23EventLog Log { get; } = new();

    public M23PostsDatabase(int posts = 6)
    {
        _connection.Open();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddEvents();
        collection.AddSingleton<TimeProvider>(Clock);
        collection.AddSingleton(Log);
        collection.AddSingleton<ModelEventsInterceptor>();
        collection.AddModelObserver<M23Post, M23PostObserver>();
        collection.AddDbContext<M23PostsContext>((sp, o) => o.UseSqlite(_connection).AddLaraNetInterceptors(sp), ServiceLifetime.Transient);
        collection.AddEfRouteModelBinder<M23PostsContext, M23Post, int>();
        _services = collection.BuildServiceProvider();
        using var db = Create();
        db.Database.EnsureCreated();
        for (var i = 1; i <= posts; i++)
            db.Posts.Add(new M23Post { Title = "Post " + i });
        db.SaveChanges();
        Log.Events.Clear();
    }

    public IServiceProvider Services => _services;

    public M23PostsContext Create() => _services.GetRequiredService<M23PostsContext>();

    /// <summary>The posts table as Laravel's <c>DB::table('posts')-&gt;get()</c> read it.</summary>
    public JsonArray Rows()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id, title, created_at, updated_at, deleted_at FROM posts ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new JsonArray();
        while (reader.Read())
        {
            var row = new JsonObject();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i) switch
                {
                    long l => JsonValue.Create(l),
                    string s => JsonValue.Create(s),
                    var other => throw new InvalidOperationException(other.GetType().Name),
                };
            }
            rows.Add(row);
        }
        return rows;
    }

    public SqliteConnection Connection => _connection;

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
