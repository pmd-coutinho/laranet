using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LaraNet.Core.Events;
using LaraNet.Core.Localization;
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

/// <summary>A notifiable user: mail route from its e-mail, queued as its key, with a locale preference.</summary>
public sealed class TestUser(int id, string name, string email) : INotifiable, IMailRecipient, IQueueableEntity<int>, IHasLocalePreference
{
    public int Id { get; } = id;

    public string Name { get; } = name;

    public string Email { get; } = email;

    public string? Locale { get; set; }

    public string? NotifiableKey => Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public int QueueableId => Id;

    public string? PreferredLocale() => Locale;

    /// <summary>The users a queued notification's worker fetches again (the test's database).</summary>
    public static readonly ConcurrentDictionary<int, TestUser> Table = new();
}

public sealed class TestUserResolver : IQueueModelResolver
{
    public ValueTask<TModel?> FindAsync<TModel, TKey>(TKey id, CancellationToken ct) where TModel : class
        => ValueTask.FromResult(typeof(TModel) == typeof(TestUser) && id is int key && TestUser.Table.TryGetValue(key, out var user) ? (TModel?)(object)user : null);
}

/// <summary>A notification on any channels, for the tests.</summary>
public class PostPublishedNotice : Notification, IMailNotification, IDatabaseNotification, IBroadcastableNotification
{
    public PostPublishedNotice(string title, string url)
    {
        Title = title;
        Url = url;
    }

    public string Title { get; set; }

    public string Url { get; set; }

    public string[] Channels { get; set; } = [NotificationChannels.Mail];

    public bool Skip { get; set; }

    public override IReadOnlyList<string> Via(INotifiable notifiable) => Channels;

    public override bool ShouldSend(INotifiable notifiable, string channel) => !Skip;

    public MailMessage ToMail(INotifiable notifiable) => new MailMessage()
        .Subject("Post published: " + Title)
        .Greet($"Hello {(notifiable as TestUser)?.Name ?? "there"}!")
        .Line($"\"{Title}\" is live.")
        .Action("Read it", Url);

    public JsonObject ToDatabase(INotifiable notifiable) => new() { ["title"] = Title, ["url"] = Url };

    public BroadcastMessage ToBroadcast(INotifiable notifiable) => new(new JsonObject { ["title"] = Title });
}

/// <summary>The same notification, sent from the queue.</summary>
public sealed class QueuedPostPublishedNotice : PostPublishedNotice, IShouldQueue
{
    public QueuedPostPublishedNotice(string title, string url) : base(title, url)
    {
    }
}

/// <summary>No greeting of its own: the view's, translated; and a line from the notification's Lang.</summary>
public sealed class LocalizedNotice : Notification, IMailNotification
{
    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

    public MailMessage ToMail(INotifiable notifiable) => new MailMessage().Line(Lang.Get("Hello :name", ("name", "Ana")));
}

/// <summary>A channel the app registers (Laravel's Notification::extend).</summary>
public sealed class RecordingChannel : INotificationChannel
{
    public List<(INotifiable Notifiable, Notification Notification)> Sent { get; } = [];

    public Task<object?> SendAsync(INotifiable notifiable, Notification notification, CancellationToken cancellationToken)
    {
        if (notification is PostPublishedNotice { Title: "explode" })
            throw new InvalidOperationException("boom");
        Sent.Add((notifiable, notification));
        return Task.FromResult<object?>("recorded");
    }
}

public sealed class NotificationsM18Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _db = null!;
    private readonly RecordingChannel _custom = new();
    private readonly List<object> _events = [];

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

    private ServiceProvider Services(bool queue = false, Func<NotificationSending, bool>? sending = null) => MailTestServices.Build(more: s =>
    {
        s.AddSingleton<System.Data.Common.DbDataSource>(_db);
        s.AddNotifications(o => o.Extend("custom", _ => _custom));
        s.AddEvents(events =>
        {
            events.Listen<NotificationSent>(e => _events.Add(e));
            events.Listen<NotificationFailed>(e => _events.Add(e));
            if (sending is not null)
                events.Listen<NotificationSending>(e => (object?)sending(e));
        });
        if (queue)
        {
            s.AddQueue(q => q.AddSync());
            s.AddSingleton<IQueueModelResolver, TestUserResolver>();
        }
    });

    private static ArrayTransport Array(IServiceProvider services) => (ArrayTransport)services.GetRequiredService<IMailManager>().Mailer().Transport;

    [Fact]
    public async Task The_mail_channel_sends_to_the_notifiables_email_with_the_subject_and_view()
    {
        await using var services = Services();
        var user = new TestUser(1, "Ana", "ana@example.com");
        await services.GetRequiredService<INotificationDispatcher>().SendAsync(user, new PostPublishedNotice("First", "https://example.com/p/1"));
        var message = Assert.Single(Array(services).Messages).Original;
        Assert.Equal("Post published: First", message.Subject);
        Assert.Equal("ana@example.com", Assert.Single(message.To).Email);
        Assert.Null(message.To[0].Name);
        Assert.Contains("# Hello Ana!", message.TextBody);
        Assert.Contains("Read it: https://example.com/p/1", message.TextBody);
        var sent = Assert.IsType<NotificationSent>(Assert.Single(_events));
        Assert.Equal("mail", sent.Channel);
        Assert.IsType<SentMessage>(sent.Response);
    }

    [Fact]
    public async Task A_notification_without_a_subject_gets_the_class_name_as_subject()
    {
        await using var services = Services();
        await services.GetRequiredService<INotificationDispatcher>().SendAsync(new TestUser(1, "Ana", "ana@example.com"), new LocalizedNotice());
        Assert.Equal("Localized Notice", Assert.Single(Array(services).Messages).Original.Subject);
    }

    [Fact]
    public async Task The_locale_comes_from_the_notification_then_the_sender_then_the_notifiables_preference()
    {
        await using var services = Services();
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        var user = new TestUser(1, "Ana", "ana@example.com") { Locale = "pt" };
        await notifications.SendAsync(user, new LocalizedNotice());
        await notifications.SendAsync(user, new LocalizedNotice().Locale("en"));
        await notifications.Locale("en").SendAsync(user, new LocalizedNotice());
        var messages = Array(services).Messages;
        Assert.Contains("# Olá!", messages[0].Original.TextBody);
        Assert.Contains("Olá Ana", messages[0].Original.TextBody);
        Assert.Contains("lang=\"pt\"", messages[0].Original.HtmlBody);
        Assert.Contains("Todos os direitos reservados.", messages[0].Original.TextBody);
        Assert.Contains("# Hello!", messages[1].Original.TextBody);
        Assert.Contains("Hello Ana", messages[1].Original.TextBody);
        Assert.Contains("# Hello!", messages[2].Original.TextBody);
    }

    [Fact]
    public async Task The_database_channel_stores_laravels_row_and_reads_it_back_read_and_unread()
    {
        await using var services = Services();
        var user = new TestUser(7, "Ana", "ana@example.com");
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        await notifications.SendAsync(user, new PostPublishedNotice("Olá/ação", "https://example.com/p/7") { Channels = ["database"] });
        await notifications.SendAsync(user, new PostPublishedNotice("Second", "https://example.com/p/8") { Channels = ["database"] });

        var store = services.GetRequiredService<DatabaseNotifications>();
        var all = await store.ForAsync(user);
        Assert.Equal(2, all.Count);
        var first = all.Single(n => (string)n.Data["title"]! == "Olá/ação");
        Assert.Equal(@"LaraNet\Tests\Mail\PostPublishedNotice", first.Type);
        Assert.Equal("LaraNet.Tests.Mail.TestUser", first.NotifiableType);
        Assert.Equal("7", first.NotifiableId);
        Assert.True(first.IsUnread);
        Assert.True(Guid.TryParse(first.Id, out _));

        // The data column is PHP's json_encode, as Laravel's array cast writes it.
        await using (var command = _db.CreateCommand("SELECT data FROM notifications WHERE id = $1"))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = Guid.Parse(first.Id) });
            Assert.Equal("{\"title\":\"Ol\\u00e1\\/a\\u00e7\\u00e3o\",\"url\":\"https:\\/\\/example.com\\/p\\/7\"}", (string)(await command.ExecuteScalarAsync())!);
        }

        Assert.Equal(1, await store.MarkAsReadAsync(first.Id));
        Assert.Equal(0, await store.MarkAsReadAsync(first.Id));
        Assert.Single(await store.UnreadAsync(user));
        Assert.Single(await store.ReadAsync(user));
        Assert.Equal(1, await store.MarkAsUnreadAsync(first.Id));
        Assert.Equal(2, await store.MarkAllAsReadAsync(user));
        Assert.Empty(await store.UnreadAsync(user));
        Assert.NotNull((await store.FindAsync(first.Id))!.ReadAt);
        Assert.Empty(await store.ForAsync(new TestUser(8, "Bob", "bob@example.com")));
        Assert.Equal(2, await store.DeleteAllAsync(user));
    }

    [Fact]
    public async Task One_notifiables_channels_share_an_id_and_each_notifiable_gets_its_own()
    {
        await using var services = Services();
        var ana = new TestUser(1, "Ana", "ana@example.com");
        var bob = new TestUser(2, "Bob", "bob@example.com");
        await services.GetRequiredService<INotificationDispatcher>()
            .SendAsync([ana, bob], new PostPublishedNotice("Ids", "https://example.com") { Channels = ["database", "custom"] });
        var anaRow = Assert.Single(await services.GetRequiredService<DatabaseNotifications>().ForAsync(ana));
        var bobRow = Assert.Single(await services.GetRequiredService<DatabaseNotifications>().ForAsync(bob));
        Assert.NotEqual(anaRow.Id, bobRow.Id);
        Assert.Equal(2, _custom.Sent.Count);
        Assert.Equal(anaRow.Id, _custom.Sent[0].Notification.Id);
        Assert.Equal(bobRow.Id, _custom.Sent[1].Notification.Id);
    }

    [Fact]
    public async Task Should_send_and_a_sending_listener_can_stop_a_channel()
    {
        await using var services = Services(sending: e => e.Channel != "custom");
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        var user = new TestUser(1, "Ana", "ana@example.com");
        await notifications.SendAsync(user, new PostPublishedNotice("Skipped", "u") { Skip = true });
        await notifications.SendAsync(user, new PostPublishedNotice("Vetoed", "u") { Channels = ["custom", "mail"] });
        Assert.Empty(_custom.Sent);
        Assert.Equal("Post published: Vetoed", Assert.Single(Array(services).Messages).Original.Subject);
    }

    [Fact]
    public async Task A_failing_channel_dispatches_notification_failed_and_throws()
    {
        await using var services = Services();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<INotificationDispatcher>()
            .SendAsync(new TestUser(1, "Ana", "a@example.com"), new PostPublishedNotice("explode", "u") { Channels = ["custom"] }));
        Assert.Equal("boom", e.Message);
        var failed = Assert.IsType<NotificationFailed>(Assert.Single(_events));
        Assert.Equal("custom", failed.Channel);
        Assert.Same(e, failed.Exception);
    }

    [Fact]
    public async Task An_unknown_channel_is_an_error()
    {
        await using var services = Services();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<INotificationDispatcher>()
            .SendAsync(new TestUser(1, "Ana", "a@example.com"), new PostPublishedNotice("x", "u") { Channels = ["nexmo"] }));
        Assert.Equal("Driver [nexmo] not supported.", e.Message);
    }

    [Fact]
    public async Task On_demand_notifications_skip_the_database_channel_and_cannot_route_it()
    {
        await using var services = Services();
        var notifications = services.GetRequiredService<INotificationDispatcher>();
        Assert.Throws<InvalidOperationException>(() => notifications.Route("database", "x"));
        await notifications.Route("mail", "guest@example.com")
            .NotifyAsync(new PostPublishedNotice("Guest", "u") { Channels = ["mail", "database"] });
        Assert.Equal("guest@example.com", Assert.Single(Array(services).Messages).Original.To[0].Email);
        await using var count = _db.CreateCommand("SELECT count(*) FROM notifications");
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task A_notifiable_without_a_mail_route_gets_no_mail()
    {
        await using var services = Services();
        await services.GetRequiredService<INotificationDispatcher>().SendAsync(new NoMailUser(), new PostPublishedNotice("x", "u"));
        Assert.Empty(Array(services).Messages);
    }

    [Fact]
    public async Task A_queued_notification_is_one_job_per_channel_and_keeps_its_id_and_notifiable()
    {
        await using var services = Services(queue: true);
        var user = new TestUser(31, "Ana", "ana@example.com") { Locale = "pt" };
        TestUser.Table[user.Id] = user;
        await using var scope = services.CreateAsyncScope();
        var notification = new QueuedPostPublishedNotice("Queued", "https://example.com/q") { Channels = ["mail", "database", "custom"] };
        await scope.ServiceProvider.GetRequiredService<INotificationDispatcher>().SendAsync(user, notification);

        var message = Assert.Single(Array(services).Messages).Original;
        Assert.Equal("Post published: Queued", message.Subject);
        Assert.Contains("lang=\"pt\"", message.HtmlBody);
        var row = Assert.Single(await services.GetRequiredService<DatabaseNotifications>().ForAsync(user));
        var custom = Assert.Single(_custom.Sent);
        Assert.Equal(row.Id, custom.Notification.Id);
        Assert.NotSame(notification, custom.Notification);
        Assert.Same(user, custom.Notifiable);
        Assert.Equal("https://example.com/q", ((PostPublishedNotice)custom.Notification).Url);
    }

    [Fact]
    public async Task A_queued_on_demand_notification_keeps_its_routes()
    {
        await using var services = Services(queue: true);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<INotificationDispatcher>()
            .Route("mail", new Address("guest@example.com", "Guest"))
            .NotifyAsync(new QueuedPostPublishedNotice("Queued guest", "u"));
        var to = Assert.Single(Assert.Single(Array(services).Messages).Original.To);
        Assert.Equal("Guest", to.Name);
    }

    [Fact]
    public void Php_json_encode_escapes_as_php_does()
    {
        var data = new JsonObject
        {
            ["a"] = "x/y \"q\" \\ é 😀 \u007f",
            ["n"] = 5,
            ["f"] = 1.5,
            ["whole"] = 2.0,
            ["b"] = true,
            ["nil"] = null,
            ["list"] = new JsonArray(1, "two"),
            ["empty"] = new JsonObject(),
        };
        Assert.Equal("{\"a\":\"x\\/y \\\"q\\\" \\\\ \\u00e9 \\ud83d\\ude00 \u007f\",\"n\":5,\"f\":1.5,\"whole\":2.0,\"b\":true,\"nil\":null,\"list\":[1,\"two\"],\"empty\":[]}", PhpJson.Encode(data));
    }

    private sealed class NoMailUser : INotifiable
    {
        public string? NotifiableKey => "1";
    }
}
