using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using LaraNet.Tests.Mail;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

using Notification = LaraNet.Testing.Fakes.Notification;

/// <summary>A notifiable of another class with the same key as a <see cref="TestUser"/>: Laravel keys by class and key.</summary>
public sealed class FakeTeam(int id) : INotifiable
{
    public string? NotifiableKey { get; } = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// M19 phase 2b: <c>Notification.Fake</c> against Laravel 12's <c>NotificationFake</c>: what is recorded (per notifiable
/// class and key, by exact notification class, with channels and locale), and each assertion's passing case and failure
/// message.
/// </summary>
public sealed class NotificationFakesM19Tests
{
    private static ServiceProvider Services() => MailTestServices.Build(more: s =>
    {
        s.AddNotifications();
        s.AddQueue(q => q.AddSync());
        s.AddSingleton<IQueueModelResolver, TestUserResolver>();
    });

    private static ArrayTransport Transport(IServiceProvider services) => (ArrayTransport)services.GetRequiredService<IMailManager>().Mailer().Transport;

    private static string Fails(Action assertion) => Assert.Throws<AssertionFailedException>(assertion).Message;

    private static readonly TestUser Ana = new(1, "Ana", "ana@example.com");
    private static readonly TestUser Bob = new(2, "Bob", "bob@example.com");

    private static PostPublishedNotice Notice(string title = "First", params string[] channels)
        => new(title, "https://example.com/p/1") { Channels = channels.Length == 0 ? [NotificationChannels.Mail] : channels };

    // ------------------------------------------------------------------ recording

    [Fact]
    public async Task The_fake_records_sent_queued_and_on_demand_notifications_and_sends_nothing()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);

        await dispatcher.SendAsync(Ana, Notice("one", NotificationChannels.Mail, NotificationChannels.Database));
        await dispatcher.SendAsync([Ana, Bob], new QueuedPostPublishedNotice("queued", "https://example.com/q"));
        await Bob.NotifyNowAsync(dispatcher, Notice("now"), [NotificationChannels.Broadcast]);
        await dispatcher.Route(NotificationChannels.Mail, "guest@example.com").NotifyAsync(Notice("guest"));
        // shouldSend refusing every channel: not recorded, as in Laravel.
        await dispatcher.SendAsync(Ana, new PostPublishedNotice("skipped", "u") { Skip = true });

        Assert.Empty(Transport(services).Messages);
        fake.AssertCount(5);
        fake.AssertSentTo<PostPublishedNotice>(Ana, (n, channels) => n.Title == "one" && channels.SequenceEqual(["mail", "database"]));
        fake.AssertSentTo<QueuedPostPublishedNotice>([Ana, Bob]);
        fake.AssertSentTo<PostPublishedNotice>(Bob, (n, channels, notifiable) => n.Title == "now" && channels.SequenceEqual(["broadcast"]) && ReferenceEquals(notifiable, Bob));
        fake.AssertSentOnDemand<PostPublishedNotice>((n, channels, notifiable) => n.Title == "guest" && ((AnonymousNotifiable)notifiable).Routes["mail"] is "guest@example.com");
        fake.AssertNotSentTo<PostPublishedNotice>(Ana, n => n.Title == "skipped");
        // One id per notification, kept across its notifiables, as Laravel's fake sets it once.
        var queued = fake.SentNotifications().Where(s => s.Notification is QueuedPostPublishedNotice).ToArray();
        Assert.Equal(2, queued.Length);
        Assert.NotNull(queued[0].Notification.Id);
        Assert.Same(queued[0].Notification, queued[1].Notification);
        Assert.True(fake.HasSent<PostPublishedNotice>(Ana));
        Assert.False(fake.HasSent<PostPublishedNotice>(new TestUser(3, "Cy", "cy@example.com")));
        Assert.Equal(["one"], fake.Sent<PostPublishedNotice>(Ana).Select(n => n.Title));
    }

    [Fact]
    public async Task Notifications_are_matched_by_exact_class_and_notifiables_by_class_and_key()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        await dispatcher.SendAsync(Ana, new QueuedPostPublishedNotice("derived", "u"));

        Assert.Equal("The expected [LaraNet.Tests.Mail.PostPublishedNotice] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>(Ana)));
        fake.AssertSentTimes<PostPublishedNotice>(0);
        // The same key but another class, and a new instance with the same class and key.
        fake.AssertNothingSentTo(new FakeTeam(1));
        fake.AssertSentTo<QueuedPostPublishedNotice>(new TestUser(1, "Someone else", "x@example.com"));
    }

    [Fact]
    public async Task The_locale_is_the_notifications_then_the_dispatchers_then_the_fakes_then_the_notifiables()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        var preferring = new TestUser(5, "Pia", "pia@example.com") { Locale = "pt" };

        await dispatcher.SendAsync(preferring, Notice("own").Locale("es"));
        await dispatcher.Locale("fr").SendAsync(preferring, Notice("dispatcher"));
        await dispatcher.SendAsync(preferring, Notice("preferred"));
        await dispatcher.SendAsync(Ana, Notice("none"));
        fake.Locale("de");
        await dispatcher.SendAsync(preferring, Notice("fake"));

        string? LocaleOf(string title) => fake.SentNotifications().Single(s => ((PostPublishedNotice)s.Notification).Title == title).Locale;
        Assert.Equal("es", LocaleOf("own"));
        Assert.Equal("fr", LocaleOf("dispatcher"));
        Assert.Equal("pt", LocaleOf("preferred"));
        Assert.Null(LocaleOf("none"));
        Assert.Equal("de", LocaleOf("fake"));
        fake.AssertSentTo<PostPublishedNotice>(preferring, (n, _, _, locale) => n.Title == "dispatcher" && locale == "fr");
        Assert.Single(fake.Sent<PostPublishedNotice>(preferring, (n, _, _, locale) => locale == "es"));
    }

    [Fact]
    public async Task A_queued_after_commit_notification_is_recorded_at_once_and_never_queued()
    {
        await using var services = Services();
        using var fake = Notification.Fake(services);
        var notice = new QueuedPostPublishedNotice("after", "u");
        notice.AfterCommit();
        await services.GetRequiredService<INotificationDispatcher>().SendAsync(Ana, notice);

        fake.AssertSentTo<QueuedPostPublishedNotice>(Ana, n => n.QueueAfterCommit == true);
        // The sync queue would have run the job and sent the mail.
        Assert.Empty(Transport(services).Messages);
    }

    [Fact]
    public async Task Disposing_the_fake_sends_again()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        var fake = Notification.Fake(services);
        await dispatcher.Locale("es").SendAsync(Ana, Notice("faked"));
        fake.Dispose();
        await dispatcher.SendAsync(Ana, Notice("real"));

        fake.AssertCount(1);
        Assert.Single(Transport(services).Messages);
    }

    [Fact]
    public async Task On_demand_keeps_the_database_channel_and_channel_returns_the_real_one()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        // As Laravel's fake, the database channel is kept for an on-demand notifiable (the real sender skips it).
        await dispatcher.Route(NotificationChannels.Mail, "d@example.com").NotifyAsync(Notice("both", NotificationChannels.Mail, NotificationChannels.Database));

        fake.AssertSentOnDemand<PostPublishedNotice>((n, channels, _) => n.Title == "both" && channels.SequenceEqual(["mail", "database"]));
        // Notification::channel() under the fake: LaraNet returns the real channel, where Laravel's fake returns null.
        Assert.IsType<MailChannel>(dispatcher.Channel(NotificationChannels.Mail));
    }

    // ------------------------------------------------------------------ the sent-to family

    [Fact]
    public async Task The_sent_to_assertions_fail_with_laravels_messages()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        await dispatcher.SendAsync(Ana, Notice("one"));
        await dispatcher.SendAsync(Ana, Notice("two", NotificationChannels.Database));

        fake.AssertSentTo<PostPublishedNotice>(Ana);
        fake.AssertSentTo<PostPublishedNotice>(Ana, 2);
        fake.AssertSentToTimes<PostPublishedNotice>(Ana, 2);
        fake.AssertSentTo<PostPublishedNotice>(Ana, (n, channels, notifiable, locale) => channels.SequenceEqual(["database"]) && locale is null);
        fake.AssertNotSentTo<PostPublishedNotice>(Bob);
        fake.AssertNotSentTo<PostPublishedNotice>(Ana, (n, channels) => channels.Contains("broadcast"));

        const string Name = "LaraNet.Tests.Mail.PostPublishedNotice";
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>(Bob)));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>(Ana, n => n.Title == "three")));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>(Ana, (n, channels) => channels.Contains("broadcast"))));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>(Ana, (n, channels, notifiable) => notifiable is FakeTeam)));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>([Ana, Bob])));
        // Laravel's message says "times" whatever the count.
        Assert.Equal($"Expected [{Name}] to be sent 1 times, but was sent 2 times.", Fails(() => fake.AssertSentToTimes<PostPublishedNotice>(Ana, 1)));
        Assert.Equal($"Expected [{Name}] to be sent 3 times, but was sent 2 times.", Fails(() => fake.AssertSentTo<PostPublishedNotice>(Ana, 3)));
        Assert.Equal($"Expected [{Name}] to be sent 2 times, but was sent 0 times.", Fails(() => fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], 2)));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>(Ana)));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>(Ana, n => n.Title == "two")));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>(Ana, (n, channels) => channels.Contains("mail"))));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>([Bob, Ana])));
        Assert.Equal("No notifiable given.", Assert.Throws<InvalidOperationException>(() => fake.AssertSentTo<PostPublishedNotice>(Array.Empty<INotifiable>())).Message);
        Assert.Equal("No notifiable given.", Assert.Throws<InvalidOperationException>(() => fake.AssertNotSentTo<PostPublishedNotice>(Array.Empty<INotifiable>())).Message);
        Assert.Equal("No notifiable given.", Assert.Throws<InvalidOperationException>(() => fake.AssertNothingSentTo(Array.Empty<INotifiable>())).Message);
    }

    [Fact]
    public async Task The_nothing_sent_assertions_fail_with_laravels_messages()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        fake.AssertNothingSent();
        fake.AssertNothingSentTo(Ana);
        fake.AssertNothingSentTo([Ana, Bob]);
        fake.AssertCount(0);

        await dispatcher.SendAsync(Ana, Notice("one"));
        await dispatcher.SendAsync(Ana, Notice("two"));
        await dispatcher.SendAsync(Bob, new QueuedPostPublishedNotice("q", "u"));
        await dispatcher.SendAsync(new FakeTeam(1), Notice("team"));

        fake.AssertNothingSentTo(new TestUser(3, "Cy", "cy@example.com"));
        Assert.Equal("Notifications were sent unexpectedly.", Fails(() => fake.AssertNothingSentTo(Ana)));
        Assert.Equal("Notifications were sent unexpectedly.", Fails(() => fake.AssertNothingSentTo([new TestUser(3, "Cy", "cy@example.com"), Bob])));
        // Laravel lists each notification class once per notifiable.
        Assert.Equal("The following notifications were sent unexpectedly:\n\n- LaraNet.Tests.Mail.PostPublishedNotice\n- LaraNet.Tests.Mail.QueuedPostPublishedNotice\n- LaraNet.Tests.Mail.PostPublishedNotice\n",
            Fails(fake.AssertNothingSent));
    }

    // ------------------------------------------------------------------ totals and on demand

    [Fact]
    public async Task The_count_and_on_demand_assertions_fail_with_laravels_messages()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        await dispatcher.Route(NotificationChannels.Mail, "a@example.com").NotifyAsync(Notice("guest"));
        await dispatcher.SendAsync(new AnonymousNotifiable().Route(NotificationChannels.Mail, "b@example.com"), Notice("guest 2"));
        await dispatcher.SendAsync(Ana, Notice("user"));

        fake.AssertSentOnDemand<PostPublishedNotice>();
        fake.AssertSentOnDemand<PostPublishedNotice>(2);
        fake.AssertSentOnDemandTimes<PostPublishedNotice>(2);
        fake.AssertSentOnDemand<PostPublishedNotice>(n => n.Title == "guest 2");
        fake.AssertSentTimes<PostPublishedNotice>(3);
        fake.AssertCount(3);

        const string Name = "LaraNet.Tests.Mail.PostPublishedNotice";
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentOnDemand<PostPublishedNotice>(n => n.Title == "user")));
        Assert.Equal($"The expected [{Name}] notification was not sent.",
            Fails(() => fake.AssertSentOnDemand<PostPublishedNotice>((n, channels, notifiable) => ((AnonymousNotifiable)notifiable).Routes["mail"] is "c@example.com")));
        Assert.Equal($"Expected [{Name}] to be sent 1 times, but was sent 2 times.", Fails(() => fake.AssertSentOnDemandTimes<PostPublishedNotice>(1)));
        Assert.Equal($"Expected [{Name}] to be sent 3 times, but was sent 2 times.", Fails(() => fake.AssertSentOnDemand<PostPublishedNotice>(3)));
        Assert.Equal($"Expected [{Name}] to be sent 1 time, but was sent 3 times.", Fails(() => fake.AssertSentTimes<PostPublishedNotice>(1)));
        Assert.Equal("Expected [LaraNet.Tests.Mail.QueuedPostPublishedNotice] to be sent 2 times, but was sent 0 times.", Fails(() => fake.AssertSentTimes<QueuedPostPublishedNotice>(2)));
        Assert.Equal("Expected 4 notifications to be sent, but 3 were sent.", Fails(() => fake.AssertCount(4)));
    }
}
