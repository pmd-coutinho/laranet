using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Queue;
using LaraNet.Data.Events;
using LaraNet.Data.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Queue;

public sealed class Article : IQueueableEntity<int>, IBroadcastsEvents
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public bool Locked { get; set; }

    public int QueueableId => Id;

    public string BroadcastChannel() => "articles." + Id;

    public string BroadcastChannelRoute() => "articles.{article}";

    public JsonObject ToBroadcastArray() => new() { ["id"] = Id, ["title"] = Title };
}

/// <summary>A model with Laravel's $dispatchesEvents.</summary>
public sealed class Comment : IDispatchesModelEvents
{
    public int Id { get; set; }
    public string Body { get; set; } = string.Empty;

    public object? ModelEvent(string @event) => @event == ModelEventNames.Created ? new CommentPosted(this) : null;
}

public sealed class CommentPosted(Comment comment)
{
    public Comment Comment { get; } = comment;
}

public sealed class ModelEventsDbContext(DbContextOptions<ModelEventsDbContext> options) : DbContext(options)
{
    public DbSet<Article> Articles => Set<Article>();
    public DbSet<Comment> Comments => Set<Comment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Article>(e =>
        {
            e.ToTable("articles");
            e.Property(a => a.Id).HasColumnName("id");
            e.Property(a => a.Title).HasColumnName("title");
            e.Property(a => a.Slug).HasColumnName("slug");
            e.Property(a => a.Locked).HasColumnName("locked");
        });
        modelBuilder.Entity<Comment>(e =>
        {
            e.ToTable("comments");
            e.Property(c => c.Id).HasColumnName("id");
            e.Property(c => c.Body).HasColumnName("body");
        });
    }
}

public sealed class ArticleObserver(JobLedger ledger) : ModelObserver<Article>
{
    public override ValueTask<bool> Saving(Article model, CancellationToken ct)
    {
        ledger.Add("saving:" + model.Title);
        if (string.IsNullOrEmpty(model.Slug))
            model.Slug = model.Title.ToLowerInvariant().Replace(' ', '-');
        return new(!model.Locked);
    }

    public override ValueTask<bool> Creating(Article model, CancellationToken ct) { ledger.Add("creating:" + model.Title); return new(true); }
    public override ValueTask Created(Article model, CancellationToken ct) { ledger.Add($"created:{model.Title}:{model.Id > 0}"); return default; }
    public override ValueTask<bool> Updating(Article model, CancellationToken ct) { ledger.Add("updating:" + model.Title); return new(true); }
    public override ValueTask Updated(Article model, CancellationToken ct) { ledger.Add("updated:" + model.Title); return default; }
    public override ValueTask Saved(Article model, CancellationToken ct) { ledger.Add("saved:" + model.Title); return default; }
    public override ValueTask<bool> Deleting(Article model, CancellationToken ct) { ledger.Add("deleting:" + model.Title); return new(model.Title != "keep"); }
    public override ValueTask Deleted(Article model, CancellationToken ct) { ledger.Add("deleted:" + model.Title); return default; }
}

/// <summary>An observer that queues a job from created, inside the save's transaction.</summary>
public sealed class ArticleJobObserver : ModelObserver<Article>
{
    public override async ValueTask Created(Article model, CancellationToken ct)
        => await Services.GetRequiredService<IBus>().Dispatch(new IndexArticle(model));
}

/// <summary>A job carrying a model: serialized as class and key, fetched again when it runs.</summary>
[DeleteWhenMissingModels]
public sealed class IndexArticle(Article article) : Job, IShouldQueue
{
    public Article Article { get; } = article;

    public void Handle(JobLedger ledger) => ledger.Add("indexed:" + Article.Title);
}

/// <summary>A job whose model must exist.</summary>
public sealed class StrictArticleJob(Article article) : Job, IShouldQueue
{
    public Article Article { get; } = article;

    public void Handle(JobLedger ledger) => ledger.Add("strict:" + Article.Title);
}

public sealed class RecordingBroadcaster : IBroadcaster
{
    public readonly ConcurrentQueue<(string[] Channels, string Event, JsonObject Payload)> Sent = new();

    public Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
    {
        Sent.Enqueue(([.. channels], eventName, payload));
        return Task.CompletedTask;
    }
}

/// <summary>
/// M16: Eloquent model events from EF Core (creating/created/updating/updated/saving/saved/deleting/deleted),
/// observers, $dispatchesEvents, cancelling a save, jobs dispatched inside the save's transaction, models
/// serialized by key and fetched again, and automatic model broadcasting (BroadcastsEvents) on the queue.
/// </summary>
public sealed class ModelEventsM16Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await db.ResetAsync();
        await using var command = db.DataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS articles (id serial PRIMARY KEY, title text NOT NULL, slug text NOT NULL, locked boolean NOT NULL);
            CREATE TABLE IF NOT EXISTS comments (id serial PRIMARY KEY, body text NOT NULL);
            TRUNCATE articles, comments RESTART IDENTITY;
            """);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private QueueHost Host(Action<IServiceCollection>? configure = null, RecordingBroadcaster? broadcaster = null) => QueueHost.Create(db, services: s =>
    {
        s.AddDbContext<ModelEventsDbContext>((sp, o) => o.UseNpgsql(db.DataSource).AddLaraNetInterceptors(sp));
        s.AddQueueData<ModelEventsDbContext>();
        if (broadcaster is not null)
        {
            s.AddBroadcasting(o =>
            {
                o.Extend("record", _ => broadcaster);
                o.Default = "record";
            });
        }
        configure?.Invoke(s);
    });

    private static async Task<long> JobCountAsync(QueueDatabaseFixture db)
    {
        await using var command = db.DataSource.CreateCommand("SELECT count(*) FROM jobs");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Observer_events_fire_in_Eloquent_order()
    {
        await using var host = Host(s => s.AddModelObserver<Article, ArticleObserver>());
        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();
        var article = new Article { Title = "First Post" };
        context.Articles.Add(article);
        await context.SaveChangesAsync();
        Assert.Equal("first-post", article.Slug);

        article.Title = "Renamed";
        await context.SaveChangesAsync();
        context.Articles.Remove(article);
        await context.SaveChangesAsync();

        Assert.Equal([
            "saving:First Post", "creating:First Post", "created:First Post:True", "saved:First Post",
            "saving:Renamed", "updating:Renamed", "updated:Renamed", "saved:Renamed",
            "deleting:Renamed", "deleted:Renamed",
        ], host.Ledger.Entries);
    }

    [Fact]
    public async Task False_from_a_halting_event_cancels_that_model_only()
    {
        await using var host = Host(s => s.AddModelObserver<Article, ArticleObserver>());
        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();
        context.Articles.Add(new Article { Title = "locked", Locked = true });
        context.Articles.Add(new Article { Title = "open" });
        await context.SaveChangesAsync();
        Assert.Equal(["open"], await context.Articles.AsNoTracking().Select(a => a.Title).ToListAsync());

        var keep = new Article { Title = "keep" };
        context.Articles.Add(keep);
        await context.SaveChangesAsync();
        context.Articles.Remove(keep);
        await context.SaveChangesAsync();
        Assert.Equal(2, await context.Articles.CountAsync());
        Assert.DoesNotContain("deleted:keep", host.Ledger.Entries);
    }

    [Fact]
    public async Task String_events_and_wildcards_see_the_model()
    {
        await using var host = Host();
        var seen = new List<string>();
        host.Events.Listen($"eloquent.created: {typeof(Article).FullName}", (name, payload) => seen.Add("exact:" + ((Article)payload[0]!).Title));
        host.Events.Listen("eloquent.*", (name, payload) => seen.Add(name.Split(':')[0]));
        host.Events.Listen($"eloquent.creating: {typeof(Article).FullName}", (name, payload) => ((Article)payload[0]!).Title == "veto" ? false : null);

        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();
        context.Articles.Add(new Article { Title = "hello", Slug = "h" });
        context.Articles.Add(new Article { Title = "veto", Slug = "v" });
        await context.SaveChangesAsync();

        Assert.Contains("exact:hello", seen);
        Assert.Equal(1, await context.Articles.CountAsync());
        // Exact listeners run before wildcard ones (Laravel's getListeners), so the veto on "veto" stops the wildcard.
        Assert.Equal(["eloquent.saving", "eloquent.creating", "eloquent.saving", "exact:hello", "eloquent.created", "eloquent.saved"], seen);
    }

    [Fact]
    public async Task DispatchesEvents_maps_a_model_event_to_an_event_class()
    {
        await using var host = Host();
        var posted = new List<string>();
        host.Events.Listen<CommentPosted>(e => posted.Add(e.Comment.Body));
        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();
        context.Comments.Add(new Comment { Body = "nice" });
        await context.SaveChangesAsync();
        Assert.Equal(["nice"], posted);
    }

    [Fact]
    public async Task A_job_dispatched_from_created_joins_the_transaction()
    {
        await using var host = Host(s => s.AddModelObserver<Article, ArticleJobObserver>());
        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Articles.Add(new Article { Title = "rolled back", Slug = "r" });
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        }
        context.ChangeTracker.Clear();
        Assert.Equal(0, await JobCountAsync(db));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Articles.Add(new Article { Title = "committed", Slug = "c" });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await JobCountAsync(db));
        await host.DrainAsync();
        Assert.Equal(["indexed:committed"], host.Ledger.Entries);
    }

    [Fact]
    public async Task A_queued_model_is_fetched_again_and_a_deleted_one_is_skipped_or_failed()
    {
        await using var host = Host();
        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();
        var article = new Article { Title = "Original", Slug = "o" };
        context.Articles.Add(article);
        await context.SaveChangesAsync();

        await host.Bus.Dispatch(new IndexArticle(article));
        // The job carries only the key: a later change is what the job sees.
        await context.Articles.Where(a => a.Id == article.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Title, "Changed"));
        await host.DrainAsync();
        Assert.Equal(["indexed:Changed"], host.Ledger.Entries);

        await host.Bus.Dispatch(new IndexArticle(article));
        await host.Bus.Dispatch(new StrictArticleJob(article));
        await context.Articles.Where(a => a.Id == article.Id).ExecuteDeleteAsync();
        await host.DrainAsync();
        // deleteWhenMissingModels: deleted quietly; otherwise the job fails.
        Assert.Equal(["indexed:Changed"], host.Ledger.Entries);
        var failed = Assert.Single(await host.Failer.AllAsync());
        Assert.Contains("ModelNotFoundException", failed.Exception);
    }

    [Fact]
    public async Task BroadcastsEvents_models_are_broadcast_through_the_queue_after_commit()
    {
        var broadcaster = new RecordingBroadcaster();
        await using var host = Host(broadcaster: broadcaster);
        var context = host.Scope.ServiceProvider.GetRequiredService<ModelEventsDbContext>();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Articles.Add(new Article { Title = "live", Slug = "l" });
            await context.SaveChangesAsync();
            Assert.Equal(0, await JobCountAsync(db));
            await transaction.CommitAsync();
        }
        // Queued on the database connection, durable until a worker runs it.
        Assert.Equal(1, await JobCountAsync(db));
        Assert.Empty(broadcaster.Sent);
        await host.DrainAsync();

        var (channels, name, payload) = Assert.Single(broadcaster.Sent);
        Assert.Equal(["private-articles.1"], channels);
        Assert.Equal("ArticleCreated", name);
        Assert.Equal("live", payload["model"]!["title"]!.GetValue<string>());

        var article = await context.Articles.SingleAsync();
        article.Title = "edited";
        await context.SaveChangesAsync();
        context.Articles.Remove(article);
        await context.SaveChangesAsync();
        await host.DrainAsync();
        Assert.Equal(["ArticleCreated", "ArticleUpdated", "ArticleDeleted"], broadcaster.Sent.Select(s => s.Event));
    }

    [Fact]
    public async Task Queued_broadcasts_use_the_queue_and_no_in_memory_warning_applies()
    {
        var broadcaster = new RecordingBroadcaster();
        await using var host = Host(broadcaster: broadcaster);
        Assert.IsType<QueueBroadcastQueue>(host.Services.GetRequiredService<IBroadcastQueue>());
        var manager = host.Services.GetRequiredService<IBroadcastManager>();
        await manager.Event(new TestBroadcast("hello")).SendAsync();
        Assert.Empty(broadcaster.Sent);
        await host.DrainAsync(queue: "broadcasts");
        var sent = Assert.Single(broadcaster.Sent);
        Assert.Equal("TestBroadcast", sent.Event);
        Assert.Equal("hello", sent.Payload["text"]!.GetValue<string>());
    }

    private sealed class TestBroadcast(string text) : IShouldBroadcast
    {
        public IReadOnlyList<Channel> BroadcastOn() => [new Channel("public")];

        public string? BroadcastAs() => "TestBroadcast";

        public JsonObject? BroadcastWith() => new() { ["text"] = text };

        public string? BroadcastQueue => "broadcasts";
    }
}
