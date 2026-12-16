using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.Data;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>
/// M18 review fixes in notifications: an id set in advance with several notifiables (M5), Laravel's
/// <c>[email =&gt; name]</c> route on the queue (M6) and <c>initialDatabaseReadAtValue</c>.
/// </summary>
public sealed class NotificationsReviewM18Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _db = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        _db = new NpgsqlDataSourceBuilder(_schema.ConnectionString).Build();
        await new DatabaseNotifications(_db).EnsureTableAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private ServiceProvider Services(bool queue = false) => MailTestServices.Build(more: s =>
    {
        s.AddSingleton<System.Data.Common.DbDataSource>(_db);
        s.AddNotifications();
        if (queue)
        {
            s.AddQueue(q => q.AddSync());
            s.AddSingleton<IQueueModelResolver, TestUserResolver>();
        }
    });

    private async Task<long> RowsAsync()
    {
        await using var count = _db.CreateCommand("SELECT count(*) FROM notifications");
        return (long)(await count.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task M5_a_preset_id_gives_each_notifiable_its_own_row_and_a_retry_adds_none()
    {
        await using var services = Services();
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        var store = services.GetRequiredService<DatabaseNotifications>();
        var ana = new TestUser(1, "Ana", "ana@example.com");
        var bob = new TestUser(2, "Bob", "bob@example.com");
        var preset = Guid.NewGuid().ToString();

        await notifications.SendNowAsync([ana, bob], new PostPublishedNotice("Batch", "u") { Id = preset, Channels = ["database"] });
        var anaRow = Assert.Single(await store.ForAsync(ana));
        var bobRow = Assert.Single(await store.ForAsync(bob));
        Assert.NotEqual(anaRow.Id, bobRow.Id);
        Assert.True(Guid.TryParse(anaRow.Id, out _));

        // The same send again (a retried job, a second click): the ids come out the same, so nothing is added.
        await notifications.SendNowAsync([ana, bob], new PostPublishedNotice("Batch", "u") { Id = preset, Channels = ["database"] });
        Assert.Equal(2, await RowsAsync());
        Assert.Equal(anaRow.Id, Assert.Single(await store.ForAsync(ana)).Id);
        Assert.Equal(bobRow.Id, Assert.Single(await store.ForAsync(bob)).Id);
    }

    [Fact]
    public async Task M5_a_queued_notification_with_a_preset_id_stores_a_row_per_notifiable()
    {
        await using var services = Services(queue: true);
        var ana = new TestUser(41, "Ana", "ana@example.com");
        var bob = new TestUser(42, "Bob", "bob@example.com");
        TestUser.Table[ana.Id] = ana;
        TestUser.Table[bob.Id] = bob;
        await using var scope = services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
        var preset = Guid.NewGuid().ToString();
        await dispatcher.SendAsync([ana, bob], new QueuedPostPublishedNotice("Queued batch", "u") { Id = preset, Channels = ["database"] });
        await dispatcher.SendAsync([ana, bob], new QueuedPostPublishedNotice("Queued batch", "u") { Id = preset, Channels = ["database"] });
        Assert.Equal(2, await RowsAsync());
    }

    [Fact]
    public async Task M5_one_notifiable_keeps_the_preset_id_and_reusing_it_for_another_fails_loudly()
    {
        await using var services = Services();
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        var preset = Guid.NewGuid().ToString();
        await notifications.SendNowAsync([new TestUser(1, "Ana", "ana@example.com")], new PostPublishedNotice("One", "u") { Id = preset, Channels = ["database"] });
        Assert.NotNull(await services.GetRequiredService<DatabaseNotifications>().FindAsync(preset));

        // Laravel fails on the duplicate key here; silently dropping the row was the bug.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => notifications.SendNowAsync([new TestUser(2, "Bob", "bob@example.com")], new PostPublishedNotice("One", "u") { Id = preset, Channels = ["database"] }));
        Assert.Contains("another notifiable", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, await RowsAsync());
    }

    [Fact]
    public async Task V2_a_preset_id_reused_for_another_notification_type_fails_loudly()
    {
        await using var services = Services();
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        var ana = new TestUser(1, "Ana", "ana@example.com");
        var preset = Guid.NewGuid().ToString();
        await notifications.SendNowAsync([ana], new PostPublishedNotice("One", "u") { Id = preset, Channels = ["database"] });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => notifications.SendNowAsync([ana], new ReadNotice { Id = preset }));
        Assert.Contains("another notification type", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, await RowsAsync());
    }

    [Fact]
    public void M5_the_per_notifiable_ids_are_stable_and_distinct()
    {
        var preset = "9a0e5e1c-4a43-4cc1-9b5b-6bb0d8c9a7e1";
        var ana = new TestUser(1, "Ana", "a@example.com");
        var bob = new TestUser(2, "Bob", "b@example.com");
        Assert.Equal(preset, NotificationIds.For(preset, ana, 0, 1));
        var a = NotificationIds.For(preset, ana, 0, 2);
        Assert.Equal(a, NotificationIds.For(preset, ana, 1, 2));
        Assert.NotEqual(a, NotificationIds.For(preset, bob, 1, 2));
        Assert.Equal('5', a[14]);
        Assert.NotEqual(NotificationIds.For(null, ana, 0, 2), NotificationIds.For(null, ana, 0, 2));
    }

    [Fact]
    public async Task M6_a_queued_on_demand_notification_with_an_email_to_name_route_is_sent()
    {
        await using var services = Services(queue: true);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<INotificationDispatcher>()
            .Route("mail", new Dictionary<string, string> { ["ana@example.com"] = "Ana", ["bob@example.com"] = "Bob" })
            .NotifyAsync(new QueuedPostPublishedNotice("Queued map", "u"));
        var to = Assert.Single(((ArrayTransport)services.GetRequiredService<IMailManager>().Mailer().Transport).Messages).Original.To;
        Assert.Equal(["Ana <ana@example.com>", "Bob <bob@example.com>"], to.Select(static a => a.ToString()));
    }

    [Fact]
    public async Task M6_a_queued_route_that_cannot_be_written_to_the_payload_is_refused_at_dispatch()
    {
        await using var services = Services(queue: true);
        await using var scope = services.CreateAsyncScope();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<INotificationDispatcher>()
            .Route("custom", new Uri("https://example.com/hook"))
            .NotifyAsync(new QueuedPostPublishedNotice("Bad route", "u") { Channels = ["mail"] }));
        Assert.Contains("type Uri", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Initial_database_read_at_value_stores_the_row_as_read()
    {
        await using var services = Services();
        var ana = new TestUser(1, "Ana", "ana@example.com");
        await services.GetRequiredService<INotificationDispatcher>().SendNowAsync([ana], new ReadNotice());
        var row = Assert.Single(await services.GetRequiredService<DatabaseNotifications>().ForAsync(ana));
        Assert.True(row.IsRead);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), row.ReadAt!.Value);
    }

    private sealed class ReadNotice : PostPublishedNotice
    {
        public ReadNotice() : base("Already read", "u") => Channels = ["database"];

        public override DateTime? InitialDatabaseReadAtValue(INotifiable notifiable) => new(2026, 1, 2, 3, 4, 5);
    }
}
