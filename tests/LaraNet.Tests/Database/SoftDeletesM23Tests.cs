using System.Text.Json.Nodes;
using LaraNet.Data.Eloquent;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: soft deletes and timestamps diffed against Laravel's recorded steps (the result, the model events and every
/// row after each step), then how the soft-delete filter composes with other global scopes, Include and route binding.
/// </summary>
public sealed class SoftDeletesM23Tests
{
    private static JsonNode? Ids(IEnumerable<int> ids) => new JsonArray([.. ids.Select(static i => (JsonNode)JsonValue.Create(i))]);

    [Fact]
    public async Task Soft_deletes_match_Laravels_steps_events_and_rows()
    {
        await using var database = new M23PostsDatabase();
        var recorded = M23Recording.Section("softDeletes");
        var index = 0;

        async Task Step(string name, Func<M23PostsContext, Task<JsonNode?>> action)
        {
            var expected = recorded[index++]!;
            Assert.Equal((string)expected["step"]!, name);
            database.Log.Events.Clear();
            JsonNode? result;
            await using (var db = database.Create())
                result = await action(db);
            M23Http.AssertSameJson(expected["result"]!.ToJsonString(), result?.ToJsonString() ?? "null", name + " result");
            Assert.True(expected["events"]!.AsArray().Select(static e => (string)e!).SequenceEqual(database.Log.Events),
                $"{name} events: expected [{string.Join(", ", expected["events"]!.AsArray())}], got [{string.Join(", ", database.Log.Events)}]");
            M23Http.AssertSameJson(expected["rows"]!.ToJsonString(), database.Rows().ToJsonString(), name + " rows");
        }

        database.Clock.Set("2025-02-03 04:05:06");
        await Step("delete2", async db =>
        {
            db.Posts.Remove(await db.Posts.SingleAsync(p => p.Id == 2));
            await db.SaveChangesAsync();
            return true;
        });
        await Step("queries", async db =>
        {
            var find2 = await db.Posts.Where(p => p.Id == 2).Select(p => (int?)p.Id).FirstOrDefaultAsync();
            return new JsonObject
            {
                ["all"] = Ids(await db.Posts.OrderBy(p => p.Id).Select(p => p.Id).ToListAsync()),
                ["withTrashed"] = Ids(await db.Posts.WithTrashed().OrderBy(p => p.Id).Select(p => p.Id).ToListAsync()),
                ["onlyTrashed"] = Ids(await db.Posts.OnlyTrashed().OrderBy(p => p.Id).Select(p => p.Id).ToListAsync()),
                ["withoutTrashed"] = Ids(await db.Posts.WithTrashed().WithoutTrashed().OrderBy(p => p.Id).Select(p => p.Id).ToListAsync()),
                ["find2"] = find2 is { } id ? JsonValue.Create(id) : null,
                ["withTrashedFind2Trashed"] = (await db.Posts.WithTrashed().SingleAsync(p => p.Id == 2)).Trashed(),
                ["find1Trashed"] = (await db.Posts.SingleAsync(p => p.Id == 1)).Trashed(),
                ["count"] = await db.Posts.CountAsync(),
                ["withTrashedCount"] = await db.Posts.WithTrashed().CountAsync(),
            };
        });
        database.Clock.Set("2025-03-04 05:06:07");
        await Step("restore2", async db => await db.RestoreAsync(await db.Posts.WithTrashed().SingleAsync(p => p.Id == 2)));
        await Step("forceDelete3", async db => await db.ForceDeleteAsync(await db.Posts.SingleAsync(p => p.Id == 3)));
        await Step("deleteThenForceDelete4", async db =>
        {
            db.Posts.Remove(await db.Posts.SingleAsync(p => p.Id == 4));
            await db.SaveChangesAsync();
            await using var fresh = database.Create();
            return await fresh.ForceDeleteAsync(await fresh.Posts.WithTrashed().SingleAsync(p => p.Id == 4));
        });
        database.Clock.Set("2025-04-05 06:07:08");
        await Step("bulkDelete", async db => await db.Posts.Where(p => p.Id >= 5).SoftDeleteAsync(database.Clock));
        await Step("bulkRestore", async db => await db.Posts.OnlyTrashed().Where(p => p.Id == 5).RestoreAsync(database.Clock));
        await Step("bulkForceDelete", async db => await db.Posts.WithTrashed().Where(p => p.Id == 6).ForceDeleteAsync());
        await Step("bulkForceDeleteSkipsTrashed", async db =>
        {
            db.Posts.Remove(await db.Posts.SingleAsync(p => p.Id == 5));
            await db.SaveChangesAsync();
            return await db.Posts.Where(p => p.Id == 5).ForceDeleteAsync();
        });
        Assert.Equal(recorded.Count, index);
    }

    [Fact]
    public async Task A_cancelled_restore_or_force_delete_changes_nothing()
    {
        await using var database = new M23PostsDatabase(2);
        await using (var db = database.Create())
        {
            db.Posts.Remove(await db.Posts.SingleAsync(p => p.Id == 1));
            await db.SaveChangesAsync();
        }
        var before = database.Rows().ToJsonString();
        database.Log.Cancel.Add("restoring");
        await using (var db = database.Create())
        {
            var post = await db.Posts.WithTrashed().SingleAsync(p => p.Id == 1);
            Assert.False(await db.RestoreAsync(post));
            Assert.True(post.Trashed());
        }
        Assert.Equal(before, database.Rows().ToJsonString());

        database.Log.Cancel.Add("forceDeleting");
        await using (var db = database.Create())
        {
            Assert.False(await db.ForceDeleteAsync(await db.Posts.SingleAsync(p => p.Id == 2)));
            Assert.False(await db.ForceDeleteAsync(await db.Posts.WithTrashed().SingleAsync(p => p.Id == 1)));
        }
        Assert.Equal(before, database.Rows().ToJsonString());

        // Deleting cancelled: the soft delete does not happen either.
        database.Log.Cancel.Add("deleting");
        await using (var db = database.Create())
        {
            db.Posts.Remove(await db.Posts.SingleAsync(p => p.Id == 2));
            await db.SaveChangesAsync();
        }
        Assert.Equal(before, database.Rows().ToJsonString());
    }

    [Fact]
    public async Task Timestamps_are_set_on_insert_and_update_and_can_be_turned_off()
    {
        await using var database = new M23PostsDatabase(0);
        database.Clock.Set("2025-05-06 07:08:09");
        await using var db = database.Create();
        var post = new M23Post { Title = "New" };
        db.Posts.Add(post);
        db.Tags.Add(new M23Tag { Name = "untouched" });
        await db.SaveChangesAsync();
        Assert.Equal(new DateTime(2025, 5, 6, 7, 8, 9), post.CreatedAt);
        Assert.Equal(post.CreatedAt, post.UpdatedAt);
        Assert.Null((await db.Tags.SingleAsync()).CreatedAt);

        // Fractions of a second are dropped, as Laravel's freshTimestamp does.
        database.Clock.Now = new DateTimeOffset(2025, 5, 6, 8, 0, 0, TimeSpan.Zero).AddTicks(1234567);
        post.Title = "Changed";
        await db.SaveChangesAsync();
        Assert.Equal(new DateTime(2025, 5, 6, 8, 0, 0), post.UpdatedAt);
        Assert.Equal(new DateTime(2025, 5, 6, 7, 8, 9), post.CreatedAt);

        // An explicit value wins; nothing changed means nothing is written.
        database.Clock.Set("2025-05-07 00:00:00");
        post.Title = "Explicit";
        post.UpdatedAt = new DateTime(2000, 1, 1);
        await db.SaveChangesAsync();
        Assert.Equal(new DateTime(2000, 1, 1), post.UpdatedAt);

        using (Timestamps.Disable())
        {
            post.Title = "Quiet";
            await db.SaveChangesAsync();
        }
        Assert.Equal(new DateTime(2000, 1, 1), post.UpdatedAt);

        Assert.True(await db.TouchAsync(post, database.Clock));
        Assert.Equal(new DateTime(2025, 5, 7), post.UpdatedAt);
    }

    [Fact]
    public async Task The_soft_delete_filter_composes_with_other_global_scopes()
    {
        await using var database = new M23PostsDatabase(4);
        await using (var setup = database.Create())
        {
            foreach (var post in await setup.Posts.Where(p => p.Id >= 3).ToListAsync())
                post.TenantId = 2;
            await setup.SaveChangesAsync();
            setup.Posts.Remove(await setup.Posts.SingleAsync(p => p.Id == 1));
            setup.Posts.Remove(await setup.Posts.SingleAsync(p => p.Id == 3));
            await setup.SaveChangesAsync();
        }
        await using var db = database.Create();
        db.Tenant = 1;
        Assert.Equal([2], await db.Posts.Select(p => p.Id).ToListAsync());
        // WithTrashed lifts the soft-delete filter only: the tenant scope still applies.
        Assert.Equal([1, 2], await db.Posts.WithTrashed().OrderBy(p => p.Id).Select(p => p.Id).ToListAsync());
        Assert.Equal([1], await db.Posts.OnlyTrashed().Select(p => p.Id).ToListAsync());
        // WithoutGlobalScope lifts the tenant scope only: deleted posts stay hidden.
        Assert.Equal([2, 4], await db.Posts.WithoutGlobalScope("Tenant").OrderBy(p => p.Id).Select(p => p.Id).ToListAsync());
        Assert.Equal([1, 2, 3, 4], await db.Posts.WithoutGlobalScopes("Tenant", SoftDeletes.FilterName).OrderBy(p => p.Id).Select(p => p.Id).ToListAsync());
        db.Tenant = 2;
        Assert.Equal([4], await db.Posts.Select(p => p.Id).ToListAsync());
        // A soft-deleted model is not found by FindOrFail, as in Laravel.
        await Assert.ThrowsAsync<LaraNet.Core.Queue.ModelNotFoundException>(() => db.Posts.FindOrFailAsync(3));
        Assert.Equal(3, (await db.Posts.WithTrashed().FindOrFailAsync(3)).Id);
    }

    [Fact]
    public async Task Include_leaves_out_soft_deleted_children_unless_asked()
    {
        await using var database = new M23PostsDatabase(1);
        await using (var setup = database.Create())
        {
            setup.Comments.AddRange(new M23Comment { PostId = 1, Body = "kept" }, new M23Comment { PostId = 1, Body = "gone" });
            await setup.SaveChangesAsync();
            setup.Comments.Remove(await setup.Comments.SingleAsync(c => c.Body == "gone"));
            await setup.SaveChangesAsync();
            Assert.Equal(2, await setup.Comments.WithTrashed().CountAsync());
        }
        await using var db = database.Create();
        var post = await db.Posts.Include(p => p.Comments).SingleAsync();
        Assert.Equal(["kept"], post.Comments.Select(static c => c.Body));
        db.ChangeTracker.Clear();
        // Lifting the scope from the posts leaves the comments' own (Laravel's with() keeps the related scope).
        var unscoped = await db.Posts.WithoutGlobalScopes(SoftDeletes.FilterName).Include(p => p.Comments).SingleAsync();
        Assert.Equal(["kept"], unscoped.Comments.Select(static c => c.Body));
        db.ChangeTracker.Clear();
        // The comments' filter is lifted by its own key.
        var comments = SoftDeletes.FilterKey(db.Model.FindEntityType(typeof(M23Comment))!);
        var all = await db.Posts.IgnoreQueryFilters([comments]).Include(p => p.Comments).SingleAsync();
        Assert.Equal(["gone", "kept"], all.Comments.Select(static c => c.Body).Order());
    }

    [Fact]
    public async Task Route_binding_finds_a_soft_deleted_model_only_on_a_with_trashed_route()
    {
        await using var database = new M23PostsDatabase(3);
        await using (var setup = database.Create())
        {
            setup.Posts.Remove(await setup.Posts.SingleAsync(p => p.Id == 2));
            await setup.SaveChangesAsync();
        }
        await using var db = database.Create();
        var binder = new EfRouteModelBinder<M23PostsContext, M23Post, int>(db);
        Assert.Equal(1, (await binder.BindAsync(1))!.Id);
        Assert.Null(await binder.BindAsync(2));
        Assert.Null(await binder.BindAsync(2, "id"));
        Assert.Equal(2, (await binder.BindTrashedAsync(2))!.Id);
        Assert.Null(await binder.BindTrashedAsync(99));

        // WithTrashed lifts the soft-delete filter only: another scope still hides the model.
        db.Tenant = 5;
        Assert.Null(await binder.BindTrashedAsync(2));
        db.Tenant = null;

        // By another field, from the route definition.
        Assert.Equal(3, (await new EfRouteModelBinder<M23PostsContext, M23Post, string>(db).BindAsync("Post 3", "title"))!.Id);
        Assert.Null(await new EfRouteModelBinder<M23PostsContext, M23Post, string>(db).BindAsync("Post 2", "title"));
        Assert.Throws<InvalidOperationException>(() => new EfRouteModelBinder<M23PostsContext, M23Post, string>(db).BindAsync("x", "password").AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task Soft_deleting_a_principal_leaves_its_tracked_dependents_as_they_were()
    {
        await using var database = new M23PostsDatabase(2);
        await using (var setup = database.Create())
        {
            setup.Comments.AddRange(new M23Comment { PostId = 1, Body = "one" }, new M23Comment { PostId = 2, Body = "two" });
            await setup.SaveChangesAsync();
        }

        // Laravel's soft delete updates the model's own row and touches no relation: the loaded comments stay live.
        await using (var db = database.Create())
        {
            var post = await db.Posts.Include(p => p.Comments).SingleAsync(p => p.Id == 1);
            db.Posts.Remove(post);
            Assert.Equal(EntityState.Unchanged, db.Entry(post.Comments[0]).State); // EF's cascade waits for SaveChanges
            await db.SaveChangesAsync();
        }
        await using (var db = database.Create())
        {
            Assert.Equal([2], await db.Posts.Select(p => p.Id).ToListAsync());
            Assert.Equal(["one", "two"], await db.Comments.OrderBy(c => c.Body).Select(c => c.Body).ToListAsync());
        }

        // Cascades turned off by the application stay off, with the same result.
        await using (var db = database.Create())
        {
            db.ChangeTracker.CascadeDeleteTiming = Microsoft.EntityFrameworkCore.ChangeTracking.CascadeTiming.Never;
            var post = await db.Posts.Include(p => p.Comments).SingleAsync(p => p.Id == 2);
            db.Posts.Remove(post);
            await db.SaveChangesAsync();
            Assert.Equal(Microsoft.EntityFrameworkCore.ChangeTracking.CascadeTiming.Never, db.ChangeTracker.CascadeDeleteTiming);
        }
        await using (var db = database.Create())
        {
            Assert.Empty(await db.Posts.ToListAsync());
            Assert.Equal(["one", "two"], await db.Comments.OrderBy(c => c.Body).Select(c => c.Body).ToListAsync());
        }
    }
}
