using LaraNet.Data.Factories;
using LaraNet.Data.Seeding;
using LaraNet.Testing;
using LaraNet.Testing.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Testing;

/// <summary>
/// M19: one migrated, seeded PostgreSQL schema per test class (<see cref="RefreshDatabase"/>), refreshed before each
/// test. xunit runs test classes in parallel, so each class has its own fixture and schema.
/// </summary>
public sealed class PublishingDatabase : IAsyncLifetime
{
    public RefreshDatabase Database { get; private set; } = null!;

    public static RefreshDatabaseOptions Options(bool seed = true) => new()
    {
        ConnectionString = M19Apps.ConnectionString,
        Provider = NpgsqlFactory.Instance,
        Migrate = static (cs, ct) => PostDatabaseInitializer.EnsureMigratedAsync(cs, ct),
        Seed = seed ? static (cs, ct) => PostDatabaseInitializer.SeedIdempotentAsync(cs, ct) : null,
    };

    public async Task InitializeAsync() => Database = await RefreshDatabase.CreateAsync(Options());

    public async Task DisposeAsync() => await Database.DisposeAsync();
}

/// <summary>M19: factories, seeders, database assertions and <see cref="RefreshDatabase"/> on the sample's entities.</summary>
public sealed class DatabaseM19Tests(PublishingDatabase fixture) : IClassFixture<PublishingDatabase>, IAsyncLifetime
{
    private static readonly int SeededPosts = PostDatabaseInitializer.CanonicalSeedPosts.Count;
    private static readonly int SeededAuthors = PostDatabaseInitializer.CanonicalSeedAuthors.Count;

    private RefreshDatabase Db => fixture.Database;

    public Task InitializeAsync() => Db.RefreshAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private TestApplication App() => TestApplication.Create(M19Apps.Sample(connectionString: Db.ConnectionString), M19Apps.Options);

    // ------------------------------------------------------------------ RefreshDatabase

    // These two tests each write, and each expects to start from the seed: whichever runs second proves the refresh.
    [Fact]
    public async Task Refresh_StartsEachTestFromTheSeed_A() => await WriteAfterCheckingTheSeed();

    [Fact]
    public async Task Refresh_StartsEachTestFromTheSeed_B() => await WriteAfterCheckingTheSeed();

    private async Task WriteAfterCheckingTheSeed()
    {
        await Db.AssertDatabaseCount("posts", SeededPosts);
        await Db.AssertDatabaseCount("authors", SeededAuthors);
        await Db.AssertDatabaseEmpty("post_events");
        await using var app = App();
        await PostFactory.New().Count(2).CreateAsync(app.Services);
        await Db.AssertDatabaseCount("posts", SeededPosts + 2);
        // Identity sequences restart with the truncate, so the seed's own IDs never collide.
        Assert.Equal(SeededAuthors + 2, await Db.Assertions.CountAsync("authors"));
    }

    [Fact]
    public async Task Schemas_AreIsolated_AndDroppedOnDispose()
    {
        string schema;
        await using (var other = await RefreshDatabase.CreateAsync(PublishingDatabase.Options(seed: false)))
        {
            schema = other.Schema;
            Assert.NotEqual(Db.Schema, other.Schema);
            Assert.StartsWith("laranet_test_", other.Schema);
            await other.AssertDatabaseEmpty("posts");
            await Db.AssertDatabaseCount("posts", SeededPosts);

            await using var otherContext = new PublishingDbContext(new DbContextOptionsBuilder<PublishingDbContext>().UseNpgsql(other.ConnectionString).Options);
            await AuthorFactory.New().HasPosts(2).CreateAsync(otherContext);
            await other.AssertDatabaseCount("posts", 2);
            await Db.AssertDatabaseCount("posts", SeededPosts);

            // A second refresh empties it: the first call after CreateAsync does nothing.
            await other.RefreshAsync();
            await other.AssertDatabaseCount("posts", 2);
            await other.RefreshAsync();
            await other.AssertDatabaseEmpty("posts");
        }

        await using var connection = new NpgsqlConnection(M19Apps.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM pg_namespace WHERE nspname = $1", connection) { Parameters = { new() { Value = schema } } };
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ParallelSchemas_DoNotSeeEachOther()
    {
        var databases = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RefreshDatabase.CreateAsync(PublishingDatabase.Options(seed: false))));
        try
        {
            await Task.WhenAll(databases.Select(async (database, i) =>
            {
                await using var db = new PublishingDbContext(new DbContextOptionsBuilder<PublishingDbContext>().UseNpgsql(database.ConnectionString).Options);
                await AuthorFactory.New().HasPosts(i + 1).CreateAsync(db);
            }));
            for (var i = 0; i < databases.Length; i++)
                await databases[i].AssertDatabaseCount("posts", i + 1);
        }
        finally
        {
            foreach (var database in databases)
                await database.DisposeAsync();
        }
    }

    [Fact]
    public async Task CreateAsync_DropsOrphanedSchemas_ButNotLiveOrForeignOnes()
    {
        // A prefix of its own, so test classes running in parallel do not sweep this test's schemas first.
        var prefix = $"laranet_orphan_{Guid.NewGuid():N}"[..28] + "_";
        RefreshDatabaseOptions Options() => new()
        {
            ConnectionString = M19Apps.ConnectionString,
            Provider = NpgsqlFactory.Instance,
            Migrate = static (_, _) => Task.CompletedTask,
            SchemaPrefix = prefix,
        };
        var orphan = prefix + "killed_run";
        var foreign = prefix + "other_code";
        await using var connection = new NpgsqlConnection(M19Apps.ConnectionString);
        await connection.OpenAsync();
        // What a killed run leaves: a marked schema with the prefix whose advisory lock no session holds and whose last
        // heartbeat is two hours old. Beside it, a schema that other code created with the same prefix and no lock, as
        // the M9 and cache tests do.
        var twoHoursAgo = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        await using (var create = new NpgsqlCommand(
            $"CREATE SCHEMA \"{orphan}\"; COMMENT ON SCHEMA \"{orphan}\" IS 'laranet.testing.RefreshDatabase;touched={twoHoursAgo}'; CREATE SCHEMA \"{foreign}\"", connection))
            await create.ExecuteNonQueryAsync();

        try
        {
            await using var live = await RefreshDatabase.CreateAsync(Options());
            Assert.False(await SchemaExists(connection, orphan));
            Assert.True(await SchemaExists(connection, foreign));

            // A live schema holds its lock: the next CreateAsync leaves it alone.
            await using var next = await RefreshDatabase.CreateAsync(Options());
            Assert.True(await SchemaExists(connection, live.Schema));
            Assert.True(await SchemaExists(connection, next.Schema));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{foreign}\"", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Verification 1, N4: a live schema whose lock connection dropped (a PostgreSQL restart, a network cut, an
    /// <c>idle_session_timeout</c>) is not swept while its heartbeat is recent, and its next refresh takes the lock again.
    /// </summary>
    [Fact]
    public async Task ASchemaThatLostItsLock_IsNotSwept_AndTakesTheLockAgain()
    {
        var prefix = $"laranet_lost_{Guid.NewGuid():N}"[..26] + "_";
        RefreshDatabaseOptions Options() => new()
        {
            ConnectionString = M19Apps.ConnectionString,
            Provider = NpgsqlFactory.Instance,
            Migrate = static (_, _) => Task.CompletedTask,
            SchemaPrefix = prefix,
        };
        await using var connection = new NpgsqlConnection(M19Apps.ConnectionString);
        await connection.OpenAsync();
        await using var live = await RefreshDatabase.CreateAsync(Options());
        Assert.Matches(@"^laranet\.testing\.RefreshDatabase;touched=\d+$", await SchemaComment(connection, live.Schema));

        // The lock connection drops, so the advisory lock is free. Closing the client's connection only sends the termination;
        // PostgreSQL ends the backend, and releases its session locks, a moment later (about 1 run in 60 checked too soon).
        await live.LockConnection.CloseAsync();
        Assert.True(await WaitUntilLockIsFree(connection, live.Schema), "the closed lock connection's session never released the advisory lock");

        // Another instance's sweep leaves the schema alone: its heartbeat is recent.
        await using (var next = await RefreshDatabase.CreateAsync(Options()))
            Assert.True(await SchemaExists(connection, live.Schema));

        // The next refresh reconnects and holds the lock again.
        await live.RefreshAsync();
        Assert.False(await TryLockAndRelease(connection, live.Schema));
        Assert.True(await SchemaExists(connection, live.Schema));
    }

    private static async Task<string?> SchemaComment(NpgsqlConnection connection, string schema)
    {
        await using var command = new NpgsqlCommand("SELECT obj_description(oid, 'pg_namespace') FROM pg_namespace WHERE nspname = $1", connection) { Parameters = { new() { Value = schema } } };
        return await command.ExecuteScalarAsync() as string;
    }

    /// <summary>
    /// Waits, up to a bound, for the server to end the session of a closed connection and release its lock: the lock is free
    /// at the first check that finds it so. This waits for the simulated loss to take effect; what the test asserts afterwards is unchanged.
    /// </summary>
    private static async Task<bool> WaitUntilLockIsFree(NpgsqlConnection connection, string schema)
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            if (await TryLockAndRelease(connection, schema))
                return true;
            if (Environment.TickCount64 >= deadline)
                return false;
            await Task.Delay(10);
        }
    }

    /// <summary>Whether the schema's advisory lock is free; when it is, takes it and gives it back at once.</summary>
    private static async Task<bool> TryLockAndRelease(NpgsqlConnection connection, string schema)
    {
        await using var take = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended($1, 0))", connection) { Parameters = { new() { Value = "laranet.testing.schema:" + schema } } };
        if (!(bool)(await take.ExecuteScalarAsync())!)
            return false;
        await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended($1, 0))", connection) { Parameters = { new() { Value = "laranet.testing.schema:" + schema } } };
        await release.ExecuteScalarAsync();
        return true;
    }

    private static async Task<bool> SchemaExists(NpgsqlConnection connection, string schema)
    {
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM pg_namespace WHERE nspname = $1", connection) { Parameters = { new() { Value = schema } } };
        return (long)(await command.ExecuteScalarAsync())! == 1;
    }

    [Fact]
    public async Task Truncate_RestartsStandaloneSequences()
    {
        await using var database = await RefreshDatabase.CreateAsync(PublishingDatabase.Options(seed: false));
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using (var create = new NpgsqlCommand("CREATE SEQUENCE invoice_numbers; SELECT nextval('invoice_numbers'); SELECT nextval('invoice_numbers');", connection))
            await create.ExecuteNonQueryAsync();

        await database.TruncateAsync();

        await using var next = new NpgsqlCommand("SELECT nextval('invoice_numbers')", connection);
        Assert.Equal(1L, (long)(await next.ExecuteScalarAsync())!);
    }

    // ------------------------------------------------------------------ database assertions

    [Fact]
    public async Task DatabaseAssertions_PassAndFail()
    {
        await Db.AssertDatabaseHas("posts", ("slug", "hello-laranet"), ("author_id", 1));
        await Db.AssertDatabaseMissing("posts", ("slug", "hello-laranet"), ("author_id", 2));
        await Db.AssertDatabaseMissing("posts", ("slug", "hello-laranet"), ("published_at_utc", null)); // published: not NULL
        await Db.AssertDatabaseMissing("posts", ("slug", "nope"));

        var has = await Assert.ThrowsAsync<AssertionFailedException>(() => Db.AssertDatabaseHas("posts", ("slug", "hello-laranet"), ("author_id", 2)));
        Assert.Contains("Failed asserting that a row in the table [posts] matches the attributes", has.Message);
        Assert.Contains("Found similar results", has.Message);
        Assert.Contains("\"slug\": \"hello-laranet\"", has.Message);
        var missing = await Assert.ThrowsAsync<AssertionFailedException>(() => Db.AssertDatabaseMissing("posts", ("slug", "hello-laranet")));
        Assert.Contains("Failed asserting that no row in the table [posts] matches the attributes", missing.Message);
        Assert.Contains(": 1 do.", missing.Message);
        var count = await Assert.ThrowsAsync<AssertionFailedException>(() => Db.AssertDatabaseCount("posts", 1));
        Assert.Contains($"Failed asserting that table [posts] matches expected entries count of 1. Entries found: {SeededPosts}.", count.Message);
        var empty = await Assert.ThrowsAsync<AssertionFailedException>(() => Db.AssertDatabaseEmpty("authors"));
        Assert.Contains($"matches expected entries count of 0. Entries found: {SeededAuthors}.", empty.Message);
    }

    /// <summary>The database assertions that <see cref="DatabaseAssertions_PassAndFail"/> makes fail and checks the message of.</summary>
    public static readonly string[] ProbedAssertions = ["AssertDatabaseHas", "AssertDatabaseMissing", "AssertDatabaseCount", "AssertDatabaseEmpty"];

    // ------------------------------------------------------------------ factories

    [Fact]
    public void Make_BuildsWithoutSaving_WithStatesSequencesAndCounts()
    {
        var post = PostFactory.New().Make();
        Assert.Equal(PostStatus.Draft, post.Status);
        Assert.NotEmpty(post.Slug);
        Assert.NotNull(post.Author); // the belongs-to parent is made too
        Assert.Equal(0, post.Id);

        var published = PostFactory.New().Published().Make(p => p.Title = "Fixed");
        Assert.Equal(PostStatus.Published, published.Status);
        Assert.Equal("Fixed", published.Title);
        Assert.Equal(published.CreatedAtUtc.AddHours(1), published.PublishedAtUtc);

        var many = PostFactory.New().Sequence(p => p.Status = PostStatus.Draft, p => p.Status = PostStatus.Published).Count(4).Make();
        Assert.Equal([PostStatus.Draft, PostStatus.Published, PostStatus.Draft, PostStatus.Published], many.Select(p => p.Status));
        Assert.Equal(4, many.Select(p => p.Slug).Distinct().Count());
        Assert.Equal([0, 1, 2, 3], many.Select(p => (int)(p.CreatedAtUtc - PostFactory.Epoch).TotalMinutes));

        // Laravel's Sequence: Index counts across the call, Count is the number of states in the sequence (1 for a closure).
        var titled = PostFactory.New().Sequence((p, s) => p.Title = $"Post {s.Index + 1} of {s.Count}").Times(2).Make();
        Assert.Equal(["Post 1 of 1", "Post 2 of 1"], titled.Select(p => p.Title));

        // Factories are immutable: a state returns a new factory.
        var drafts = PostFactory.New();
        _ = drafts.Published();
        Assert.Equal(PostStatus.Draft, drafts.Make().Status);

        var raw = PostFactory.New().Raw(p => p.Slug = "raw");
        Assert.Equal("raw", raw["Slug"]);
        Assert.False(raw.ContainsKey("Author"));
    }

    [Fact]
    public async Task Create_SavesTheModelAndItsParents()
    {
        await using var app = App();
        var post = await PostFactory.New().Published().CreateAsync(app.Services);
        Assert.True(post.Id > 0);
        Assert.True(post.AuthorId > SeededAuthors);
        await Db.AssertDatabaseHas("posts", ("id", post.Id), ("slug", post.Slug), ("status", PostStatus.Published), ("author_id", post.AuthorId));
        await Db.AssertDatabaseHas("authors", ("id", post.AuthorId), ("email", post.Author.Email));

        // For an existing parent: no new author.
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        var ada = await db.Authors.SingleAsync(a => a.Id == 1);
        var adas = await PostFactory.New().ForAuthor(ada).Count(3).CreateAsync(db);
        Assert.All(adas, p => Assert.Equal(1, p.AuthorId));
        await Db.AssertDatabaseCount("authors", SeededAuthors + 1);

        // For with a factory: one new parent shared by every model of the call, as Laravel's for() resolves its factory
        // once (Post::factory()->count(3)->for(User::factory()->state([...]))->create() is three posts by one user).
        var graces = await PostFactory.New().ForAuthor(AuthorFactory.New().State(a => a.Name = "Grace II")).Count(3).CreateAsync(db);
        Assert.Single(graces.Select(p => p.AuthorId).Distinct());
        await Db.AssertDatabaseCount("authors", SeededAuthors + 2);
        Assert.Equal(1, await Db.Assertions.CountAsync("authors", ("name", "Grace II")));

        // The Configure() default (Laravel's 'author_id' => Author::factory() in the definition): one author per post.
        var defaults = await PostFactory.New().Count(2).CreateAsync(db);
        Assert.Equal(2, defaults.Select(p => p.AuthorId).Distinct().Count());
        await Db.AssertDatabaseCount("authors", SeededAuthors + 4);
    }

    [Fact]
    public async Task Create_AStateThatSetsTheParent_CreatesNoOtherParent()
    {
        await using var app = App();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        var ada = await db.Authors.SingleAsync(a => a.Id == 1);

        // Laravel expands 'author_id' => Author::factory() after the states, so a state that sets the author wins and
        // no author is created for nothing. The same here, by navigation or by foreign key.
        var byNavigation = await PostFactory.New().State(p => p.Author = ada).CreateAsync(db);
        // (AuthorId starts at 1 on PostEntity, so the state sets 2: a state that sets a key to the value it already had
        // cannot be told apart from no state, and the default parent is created.)
        var byKey = await PostFactory.New().State(p => p.AuthorId = 2).Count(2).CreateAsync(db);
        Assert.Equal(1, byNavigation.AuthorId);
        Assert.All(byKey, p => Assert.Equal(2, p.AuthorId));
        await Db.AssertDatabaseCount("authors", SeededAuthors);
    }

    [Fact]
    public async Task Sequence_InANestedHas_CountsAcrossTheWholeCall()
    {
        await using var app = App();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();

        // Laravel: User::factory()->has(Post::factory()->count(3)->sequence(['title' => 'a'], ['title' => 'b']))->count(2)
        // gives a, b, a, b, a, b: one sequence for the call, not one per parent.
        var authors = await AuthorFactory.New()
            .HasPosts(PostFactory.New().Sequence(p => p.Title = "a", p => p.Title = "b").Count(3))
            .Count(2)
            .CreateAsync(db);
        var ids = authors.Select(a => a.Id).ToList();
        var titles = await db.Posts.Where(p => ids.Contains(p.AuthorId)).OrderBy(p => p.Id).Select(p => p.Title).ToListAsync();
        Assert.Equal(["a", "b", "a", "b", "a", "b"], titles);
    }

    [Fact]
    public void FakeData_Seed_MakesTheSameDataAgain()
    {
        IReadOnlyList<AuthorEntity> MakeSeeded()
        {
            using var _ = FakeData.Seed(1234);
            Assert.Equal(1234, FakeData.CurrentSeed);
            return AuthorFactory.New().Count(3).Make();
        }
        var first = MakeSeeded();
        var second = MakeSeeded();
        Assert.Null(FakeData.CurrentSeed);
        Assert.Equal(first.Select(a => (a.Name, a.Email)), second.Select(a => (a.Name, a.Email)));
        Assert.Equal(3, first.Select(a => a.Email).Distinct().Count());

        var random = AuthorFactory.New().Count(3).Make();
        Assert.NotEqual(first.Select(a => a.Email), random.Select(a => a.Email));
    }

    [Fact]
    public async Task Has_CreatesChildren_AndRecycleSharesParents()
    {
        await using var app = App();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();

        var author = await AuthorFactory.New().HasPosts(3, p => p.Status = PostStatus.Published).CreateAsync(db);
        Assert.Equal(3, await Db.Assertions.CountAsync("posts", ("author_id", author.Id), ("status", PostStatus.Published)));

        var nested = await AuthorFactory.New().HasPosts(PostFactory.New().HasPostEvents(2).Count(2)).CreateAsync(db);
        var postIds = await db.Posts.Where(p => p.AuthorId == nested.Id).Select(p => p.Id).ToListAsync();
        Assert.Equal(2, postIds.Count);
        Assert.Equal(4, await db.PostEvents.CountAsync(e => postIds.Contains(e.PostId)));

        // Recycle: every event's post (and so every post's author) is the one given, not a new one.
        var post = await PostFactory.New().CreateAsync(db);
        var authorsBefore = await Db.Assertions.CountAsync("authors");
        var events = await PostEventFactory.New().Recycle(post).Count(3).CreateAsync(db);
        Assert.All(events, e => Assert.Equal(post.Id, e.PostId));
        await Db.AssertDatabaseCount("authors", authorsBefore);

        // Make ignores Has, as Laravel's make does: nothing is saved.
        var made = AuthorFactory.New().HasPosts(5).Make();
        Assert.Equal(0, made.Id);
    }

    [Fact]
    public async Task Callbacks_RunAfterMakingAndAfterCreating()
    {
        await using var app = App();
        var made = new List<string>();
        var created = new List<int>();
        var factory = AuthorFactory.New().AfterMaking(a => made.Add(a.Email)).AfterCreating(a => created.Add(a.Id));
        factory.Count(2).Make();
        Assert.Equal(2, made.Count);
        Assert.Empty(created);
        var authors = await factory.Count(2).CreateAsync(app.Services);
        Assert.Equal(4, made.Count);
        Assert.Equal(authors.Select(a => a.Id), created);

        // An async callback with the DbContext, as Laravel's afterCreating can save related models.
        await AuthorFactory.New()
            .AfterCreating(async (a, db, ct) =>
            {
                ((PublishingDbContext)db).Posts.Add(PostFactory.New().ForAuthor(a).Make(p => p.Slug = $"welcome-{a.Id}"));
                await db.SaveChangesAsync(ct);
            })
            .CreateAsync(app.Services);
        await Db.AssertDatabaseCount("posts", SeededPosts + 1);
    }

    // ------------------------------------------------------------------ seeders

    [Fact]
    public async Task Seeders_RunAndCallOtherSeeders()
    {
        await using var empty = await RefreshDatabase.CreateAsync(PublishingDatabase.Options(seed: false));
        // The sample's migration inserts the canonical authors; start from empty tables. Not the sample app either: it
        // seeds its database when it starts.
        await empty.TruncateAsync();
        await empty.AssertDatabaseEmpty("authors");
        await using var services = new ServiceCollection().AddPublishingData(empty.ConnectionString).BuildServiceProvider();
        var ran = await Seeder.RunAsync<PublishingSeeder>(services);
        Assert.Equal([typeof(PublishingSeeder), typeof(AuthorSeeder), typeof(PostSeeder)], ran);
        await empty.AssertDatabaseCount("authors", SeededAuthors);
        await empty.AssertDatabaseCount("posts", 3);
        await empty.AssertDatabaseHas("authors", ("email", "ada@laranet.dev"));
    }

    // ------------------------------------------------------------------ HTTP against the database

    [Fact]
    public async Task DraftForm_CreatesARow_ThroughTheRealPipeline()
    {
        await using var app = App();
        var author = await AuthorFactory.New().CreateAsync(app.Services);
        app.ActingAs(new AuthenticatedAuthor(author.Id, author.Name, author.Email));

        (await app.GetAsync("/posts/create")).AssertOk().AssertViewIs("pages.posts.create");
        (await app.PostAsync("/posts", [new("slug", "m19-draft"), new("title", "From a test"), new("body", "Body")]))
            .AssertRedirect("/posts/m19-draft/edit")
            .AssertSessionHas("status");
        await Db.AssertDatabaseHas("posts", ("slug", "m19-draft"), ("author_id", author.Id), ("status", PostStatus.Draft));
    }
}
