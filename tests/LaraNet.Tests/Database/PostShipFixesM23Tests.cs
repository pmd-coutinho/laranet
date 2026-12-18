using LaraNet.Data.Eloquent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23 post-ship verification: the soft-delete cascade undo (F2) where EF Core has already cascaded the delete
/// (a context with only the save interceptor, or a graph removed before the context's first query). A retried
/// transaction must not save the cascade it put back, and a child force deleted in the same save stays deleted.
/// </summary>
public sealed class PostShipFixesM23Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public PostShipFixesM23Tests()
    {
        _connection.Open();
        using var db = Create();
        db.Database.EnsureCreated();
        db.Tags.AddRange(new RfTag { Id = 1, Name = "t1" }, new RfTag { Id = 2, Name = "t2" });
        db.Authors.Add(Graph());
        db.SaveChanges();
        db.Authors.Single().Tags.AddRange(db.Tags);
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    private static RfAuthor Graph() => new()
    {
        Id = 1,
        Name = "ann",
        Books =
        [
            new RfBook { Id = 10, AuthorId = 1, Title = "b10", Chapters = [new RfChapter { Id = 100, BookId = 10, Text = "c100" }, new RfChapter { Id = 101, BookId = 10, Text = "c101" }] },
            new RfBook { Id = 11, AuthorId = 1, Title = "b11", Chapters = [new RfChapter { Id = 110, BookId = 11, Text = "c110" }] },
        ],
        Notes = [new RfNote { Id = 20, AuthorId = 1 }],
        Badges = [new RfBadge { Id = 30, AuthorId = 1 }],
        Profile = new RfProfile { Id = 1, Bio = "bio" },
        Address = new RfAddress { City = "Lisbon" },
    };

    private RfContext Create() => new(new DbContextOptionsBuilder<RfContext>().UseSqlite(_connection).AddInterceptors(EloquentInterceptor.Instance, SoftDeleteCascadeInterceptor.Instance).Options);

    private RfContext Bare() => new(new DbContextOptionsBuilder<RfContext>().UseSqlite(_connection).AddInterceptors(EloquentInterceptor.Instance).Options);

    // Both ways EF Core has cascaded the delete by the time SaveChanges starts.
    private async Task<(RfContext Db, RfAuthor Author)> CascadedAsync(string context)
    {
        if (context == "bare")
        {
            var bare = Bare();
            var loaded = await bare.Authors
                .Include(a => a.Books).ThenInclude(b => b.Chapters)
                .Include(a => a.Notes).Include(a => a.Badges).Include(a => a.Tags).Include(a => a.Profile)
                .SingleAsync();
            return (bare, loaded);
        }
        // No tags: attaching many-to-many links creates join entities, which already moves the timing.
        var db = Create();
        var author = Graph();
        db.Attach(author);
        return (db, author);
    }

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

    [Theory]
    [InlineData("bare")]
    [InlineData("attached")]
    public async Task A_soft_delete_removed_before_a_retried_transaction_leaves_every_related_row_as_it_was(string context)
    {
        var (db, author) = await CascadedAsync(context);
        await using (db)
        {
            db.Remove(author);
            Assert.Equal(EntityState.Deleted, db.Entry(author.Books[0]).State); // EF cascaded at Remove
            var runs = 0;
            await db.TransactionAsync(async ct =>
            {
                runs++;
                await db.SaveChangesAsync(ct);
                if (runs == 1)
                    throw new InvalidOperationException("database is locked");
            }, attempts: 2);
            Assert.Equal(2, runs);
        }
        Assert.Equal(1, Count("SELECT COUNT(*) FROM authors WHERE DeletedAt IS NOT NULL"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM Books WHERE DeletedAt IS NULL"));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM Chapters"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM Notes WHERE AuthorId = 1"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM Badges"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM RfAuthorRfTag"));
        Assert.Equal("bio|Lisbon", Text("SELECT Bio || '|' || Address_City FROM authors"));
    }

    [Theory]
    [InlineData("bare")]
    [InlineData("attached")]
    public async Task A_child_force_deleted_in_the_same_save_as_its_soft_deleted_parent_is_deleted(string context)
    {
        var (db, author) = await CascadedAsync(context);
        await using (db)
        {
            db.Remove(author);
            Assert.True(await db.ForceDeleteAsync(author.Books.Single(b => b.Id == 10)));
        }
        Assert.Equal(1, Count("SELECT COUNT(*) FROM authors WHERE DeletedAt IS NOT NULL"));
        Assert.Equal("11", Text("SELECT group_concat(Id) FROM Books"));
        Assert.Equal("110", Text("SELECT group_concat(Id) FROM Chapters"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM Badges"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM RfAuthorRfTag"));
    }
}
